# 0030 Private AI provider hosts

Status: accepted (2026-12-22)

## Context

An AI provider's base URL is typed by an admin on Admin → AI, and the Worker sends CV text there. To stop the setting
from reaching internal services (review L7), it had to be a public `https://` DNS name; IP addresses, single-label and
`.local`/`.internal` names were refused. That check only looked at how the URL was written: a public-looking name that
resolves to a private address still passed. An office may also run its own model server on the LAN (Ollama, vLLM), which
the rule made impossible to use, though keeping CV text in-house is the strongest data policy there is.

## Decision

1. `TALENT_RESERVOIR_LLM_PRIVATE_HOSTS` (server `.env`, as `TALENT_RESERVOIR_IMAP_PRIVATE_HOSTS` and `_SMTP_PRIVATE_HOSTS`)
   lists `host:port` entries an admin may use although private. A host listed without a port is allowed on the scheme's
   default port. Only the server owner can change the list.
2. A listed host may use plain `http://` (local model servers rarely have TLS). The CV text then crosses the LAN
   unencrypted; the `.env` comment and the help say to list only servers on a trusted network.
3. Every other base URL keeps the public-https rule. The API checks it on save; the Worker checks it again before each
   use (the list may have changed).
4. **Connect-time check** (`LlmEndpointGuard`): the Worker's LLM HTTP client resolves the host once, refuses any
   non-public address unless the host is listed, and connects to the checked address (no second lookup). No proxy, no
   redirects. This closes the gap of a public name resolving to a private address, for every provider.

## Consequences

- An office model server can be used as a provider ("No training", cost 0); redaction (doc 04 §3) still runs.
- Plain http costs integrity as well as confidentiality: a device on the LAN can read the key and alter answers
  (extraction, scores). Schema validation and "AI output is advisory" (rule 5) limit the damage; TLS in front of the
  model server is preferred.
- The in-app guard is the only SSRF control: the Worker's egress network has no network-level allow-list. A
  DOCKER-USER rule dropping traffic from the egress network to private ranges (with explicit accepts for listed hosts)
  would add defence in depth; not done here. Internal servers with global IPv6 addresses count as public to the guard.
- A refused destination is a configuration error (shown by the provider test with the hint), not an outage to retry.
- The form's message now names the setting instead of the misleading "use an https:// URL".
- Gemini batch mode is unaffected (public host).
