import { execFileSync } from "node:child_process";
import { createHmac } from "node:crypto";
import zlib from "node:zlib";
import path from "node:path";
import { expect, type Page } from "@playwright/test";

const repoRoot = path.resolve(import.meta.dirname, "../../..");
const mailpit = process.env.E2E_MAILPIT_URL ?? "http://127.0.0.1:8025";
export const ORG = process.env.E2E_ORG ?? "e2e";

/** Runs a talent-reservoir CLI command in the local API container. */
export function cli(...args: string[]): string {
  return execFileSync(path.join(repoRoot, "deploy/scripts/dev-cli.sh"), args, { encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] });
}

export function ensureOrg() {
  try {
    cli("init-org", "--name", "E2E Test Org", "--slug", ORG, "--time-zone", "UTC");
  } catch (e) {
    if (!String((e as { stderr?: string }).stderr ?? e).includes("already exists")) throw e;
  }
}

export function adminInviteLink(email: string): string {
  const out = cli("create-admin", "--org", ORG, "--email", email);
  const link = out.split("\n").map((l) => l.trim()).find((l) => l.includes("/accept-invite#token="));
  if (!link) throw new Error("No invite link in CLI output");
  return link;
}

/** RFC 6238 TOTP (SHA-1, 30 s, 6 digits) from a base32 secret. */
export function totp(secret: string, at = Date.now()): string {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  let bits = "";
  for (const c of secret.replace(/[\s=]/g, "").toUpperCase()) bits += alphabet.indexOf(c).toString(2).padStart(5, "0");
  const key = Buffer.from(bits.match(/.{8}/g)!.map((b) => parseInt(b, 2)));
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(at / 1000 / 30)));
  const h = createHmac("sha1", key).update(counter).digest();
  const o = h[h.length - 1]! & 0x0f;
  const n = ((h[o]! & 0x7f) << 24) | (h[o + 1]! << 16) | (h[o + 2]! << 8) | h[o + 3]!;
  return (n % 1_000_000).toString().padStart(6, "0");
}

/** Waits for an email to arrive in Mailpit and returns the first link in its text body. */
export async function linkFromMail(to: string, subjectContains: string): Promise<string> {
  for (let i = 0; i < 60; i++) {
    const res = await fetch(`${mailpit}/api/v1/search?query=${encodeURIComponent(`to:"${to}"`)}`);
    const list = (await res.json()) as { messages: { ID: string; Subject: string }[] };
    const msg = list.messages.find((m) => m.Subject.includes(subjectContains));
    if (msg) {
      const full = (await (await fetch(`${mailpit}/api/v1/message/${msg.ID}`)).json()) as { Text: string };
      const link = full.Text.split("\n").map((l) => l.trim()).find((l) => /^https?:\/\//.test(l));
      if (link) return link;
    }
    await new Promise((r) => setTimeout(r, 1000));
  }
  throw new Error(`No email "${subjectContains}" for ${to} within 60 s`);
}

export async function signIn(page: Page, email: string, password: string, secret: string) {
  await page.goto("/login");
  await page.getByLabel("Email").fill(email);
  await page.getByLabel("Password").fill(password);
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Two-factor sign-in" })).toBeVisible();
  await page.getByLabel("Authenticator code").fill(totp(secret));
  await page.getByRole("button", { name: "Verify" }).click();
  await expect(page.getByRole("heading", { name: /^Welcome/ })).toBeVisible();
}

/** Accepts an admin invite for a new user and finishes TOTP enrolment; returns the TOTP secret. */
export async function onboardAdmin(page: Page, email: string, password: string): Promise<string> {
  await page.goto(adminInviteLink(email));
  await page.getByLabel("Password", { exact: true }).fill(password);
  await page.getByLabel("Confirm password").fill(password);
  await page.getByRole("button", { name: "Create account" }).click();
  const secret = (await page.getByTestId("totp-secret").textContent())!.trim();
  await page.getByLabel("Authenticator code").fill(totp(secret));
  await page.getByRole("button", { name: "Verify and finish" }).click();
  await page.getByRole("button", { name: "I have saved these codes" }).click();
  await expect(page.getByRole("heading", { name: /^Welcome/ })).toBeVisible();
  return secret;
}

/** A solid-colour RGBA PNG built in memory (synthetic test image). */
export function solidPng(width: number, height: number, [r, g, b]: [number, number, number]): Buffer {
  const crc = (buf: Buffer) => zlib.crc32(buf);
  const chunk = (type: string, data: Buffer) => {
    const len = Buffer.alloc(4);
    len.writeUInt32BE(data.length);
    const body = Buffer.concat([Buffer.from(type, "ascii"), data]);
    const sum = Buffer.alloc(4);
    sum.writeUInt32BE(crc(body));
    return Buffer.concat([len, body, sum]);
  };
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(width, 0);
  ihdr.writeUInt32BE(height, 4);
  ihdr.set([8, 6, 0, 0, 0], 8);
  const row = Buffer.concat([Buffer.from([0]), Buffer.alloc(width * 4, Buffer.from([r, g, b, 255]))]);
  const raw = Buffer.concat(Array.from({ length: height }, () => row));
  return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk("IHDR", ihdr), chunk("IDAT", zlib.deflateSync(raw)), chunk("IEND", Buffer.alloc(0))]);
}
