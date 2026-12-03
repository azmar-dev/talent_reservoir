import { execFileSync } from "node:child_process";
import { createHmac } from "node:crypto";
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
  await page.getByRole("button", { name: "Sign in" }).click();
  await expect(page.getByRole("heading", { name: "Two-factor sign-in" })).toBeVisible();
  await page.getByLabel("Authenticator code").fill(totp(secret));
  await page.getByRole("button", { name: "Verify" }).click();
  await expect(page.getByRole("heading", { name: /^Welcome/ })).toBeVisible();
}
