# ADR 0003 — The API has no internet egress; outbound calls run in the Worker

- Status: Accepted
- Date: 2026-12-03

## Context

The `edge` network cannot be Docker-`internal`, because Docker does not publish ports from internal networks. Without extra rules the API container could reach the internet. The API is the process users talk to (LAN/VPN users, sessions, uploads), so it is the most valuable process to deny outbound access, which limits SSRF and data exfiltration.

Several specified features made outbound calls from the API: system email (doc 06 §1), mail-source and AI-provider "Test connection", OAuth code exchange for Facebook/LinkedIn (doc 07), "Suggest rubric from job description" and on-demand LLM scoring (doc 04), and the optional Have I Been Pwned check (doc 06 §2).

## Decision

1. The API has **no internet egress**, enforced by DOCKER-USER rules on the fixed `edge` subnet (doc 09 §1).
2. Every outbound call runs in the **Worker**:
   - System email: the API writes a `system_emails` row in the same transaction as the triggering change; the Worker sends it (Graph `sendMail` or SMTP) with retries.
   - Test connection, OAuth code-for-token exchange, rubric suggestion, on-demand scoring: the API enqueues a `pipeline_jobs` row (high-priority lane) and returns `202` with a job id; the SPA polls `GET /api/jobs/{id}` (TanStack Query) until done. OAuth callbacks validate `state`/PKCE in the API, then hand the code to the Worker.
   - The HIBP k-anonymity check is dropped from the login/password path; the local top-100k list stays. (It could later run as a Worker job that flags weak passwords after the fact.)
3. Local-only work stays in the API: query embeddings (ONNX, doc 05 §6), file streaming from Garage, search through Meilisearch.

## Consequences

- Small UX latency (≈1 s queue pickup) for test/OAuth/suggest actions; acceptable for admin actions.
- All third-party credentials are only ever decrypted in the Worker, except the API's own Data Protection use for cookies.
