/**
 * Passkeys in the browser (ADR 0021). The server sends WebAuthn options as JSON (binary fields base64url) and
 * expects the credential back as JSON; these helpers convert both ways without needing the newer
 * PublicKeyCredential.parse…FromJSON / toJSON APIs, which not every supported browser has.
 */

type Json = Record<string, unknown>;

export function toBase64Url(buffer: ArrayBuffer | ArrayBufferView): string {
  const bytes = buffer instanceof ArrayBuffer ? new Uint8Array(buffer) : new Uint8Array(buffer.buffer, buffer.byteOffset, buffer.byteLength);
  let binary = "";
  for (const b of bytes) binary += String.fromCharCode(b);
  return btoa(binary).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

export function fromBase64Url(value: string): ArrayBuffer {
  const base64 = value.replace(/-/g, "+").replace(/_/g, "/");
  const binary = atob(base64 + "=".repeat((4 - (base64.length % 4)) % 4));
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
  return bytes.buffer;
}

/** A WebAuthn relying party must be a host name: the app opened at an IP address cannot use passkeys. */
export function passkeysSupported(hostname: string = window.location.hostname): boolean {
  if (typeof window === "undefined" || typeof window.PublicKeyCredential === "undefined" || !window.isSecureContext) return false;
  const isIp = /^\d{1,3}(\.\d{1,3}){3}$/.test(hostname) || hostname.includes(":");
  return !isIp;
}

function descriptors(list: unknown): PublicKeyCredentialDescriptor[] | undefined {
  if (!Array.isArray(list)) return undefined;
  return list.map((d: Json) => ({ ...(d as object), id: fromBase64Url(d.id as string) }) as PublicKeyCredentialDescriptor);
}

export function creationOptions(json: Json): PublicKeyCredentialCreationOptions {
  const user = json.user as Json;
  return {
    ...(json as object),
    challenge: fromBase64Url(json.challenge as string),
    user: { ...(user as object), id: fromBase64Url(user.id as string) },
    excludeCredentials: descriptors(json.excludeCredentials),
  } as PublicKeyCredentialCreationOptions;
}

export function requestOptions(json: Json): PublicKeyCredentialRequestOptions {
  return {
    ...(json as object),
    challenge: fromBase64Url(json.challenge as string),
    allowCredentials: descriptors(json.allowCredentials),
  } as PublicKeyCredentialRequestOptions;
}

/** The credential as the JSON the server reads (the shape of PublicKeyCredential.toJSON()). */
export function credentialJson(credential: PublicKeyCredential): Json {
  const response = credential.response;
  const out: Json = { clientDataJSON: toBase64Url(response.clientDataJSON) };
  if ("attestationObject" in response) {
    const attestation = response as AuthenticatorAttestationResponse;
    out.attestationObject = toBase64Url(attestation.attestationObject);
    out.transports = typeof attestation.getTransports === "function" ? attestation.getTransports() : [];
  } else {
    const assertion = response as AuthenticatorAssertionResponse;
    out.authenticatorData = toBase64Url(assertion.authenticatorData);
    out.signature = toBase64Url(assertion.signature);
    if (assertion.userHandle) out.userHandle = toBase64Url(assertion.userHandle);
  }
  return {
    id: credential.id,
    rawId: toBase64Url(credential.rawId),
    type: credential.type,
    authenticatorAttachment: credential.authenticatorAttachment ?? undefined,
    response: out,
    clientExtensionResults: credential.getClientExtensionResults(),
  };
}

/** Thrown when the person cancels or the browser refuses (NotAllowedError and similar): not worth an error message. */
export class PasskeyCancelled extends Error {}

async function run(action: () => Promise<Credential | null>): Promise<Json> {
  let credential: Credential | null;
  try {
    credential = await action();
  } catch (e) {
    if (e instanceof DOMException && (e.name === "NotAllowedError" || e.name === "AbortError")) throw new PasskeyCancelled(e.message);
    throw e;
  }
  if (!credential) throw new PasskeyCancelled("No passkey was chosen.");
  return credentialJson(credential as PublicKeyCredential);
}

export const createPasskey = (options: Json) => run(() => navigator.credentials.create({ publicKey: creationOptions(options) }));
export const getPasskey = (options: Json) => run(() => navigator.credentials.get({ publicKey: requestOptions(options) }));
