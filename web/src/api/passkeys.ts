import { queryOptions } from "@tanstack/react-query";
import { createPasskey, getPasskey } from "@/lib/webauthn";
import { api, call, type Schemas } from "./client";

export type Passkey = Schemas["PasskeyView"];
type Json = Record<string, unknown>;

export const passkeysQuery = queryOptions({
  queryKey: ["passkeys"],
  queryFn: () => call(() => api.GET("/api/account/passkeys")),
});

/** Asks the browser for a new passkey and stores it (needs a recent step-up). */
export async function addPasskey(name: string): Promise<Passkey> {
  const options = (await call(() => api.POST("/api/account/passkeys/options"))) as Json;
  const credential = await createPasskey(options);
  return call(() => api.POST("/api/account/passkeys", { body: { credential, name } }));
}

export const renamePasskey = (id: string, name: string) =>
  call(() => api.PUT("/api/account/passkeys/{id}", { params: { path: { id } }, body: { name } }));

export const removePasskey = (id: string) => call(() => api.DELETE("/api/account/passkeys/{id}", { params: { path: { id } } }));

/** Passwordless sign-in: the browser offers the passkeys it has for this site. */
export async function signInWithPasskey() {
  const options = (await call(() => api.POST("/api/auth/passkey/options"))) as Json;
  const credential = await getPasskey(options);
  return call(() => api.POST("/api/auth/passkey", { body: { credential } }));
}

/** The second step after the password, with one of the user's own passkeys. */
export async function secondStepWithPasskey() {
  const options = (await call(() => api.POST("/api/auth/login/2fa/passkey/options"))) as Json;
  const credential = await getPasskey(options);
  return call(() => api.POST("/api/auth/login/2fa/passkey", { body: { credential } }));
}
