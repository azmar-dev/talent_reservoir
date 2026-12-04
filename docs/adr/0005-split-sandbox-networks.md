# ADR 0005 — Two sandbox networks: AV and extraction

- Status: Accepted (amended by ADR 0010: Garage left `sandbox-extract`; the extractor now reaches only the worker)
- Date: 2026-12-03

## Context

Doc 09 §2 put the worker, extractor, clamd and Garage on one internal `sandbox` network. The extractor and clamd are the two processes that parse attacker-supplied bytes, so they are the most likely to be compromised. On one shared network, a compromised extractor could send `SHUTDOWN` to clamd over its TCP protocol (disabling scanning for the whole pipeline), and a compromised clamd could reach Garage's S3, admin and RPC ports. The Phase 0 security review raised this as M5.

## Decision

- `sandbox-av` (internal): worker and clamd only.
- `sandbox-extract` (internal): worker, extractor and Garage (the extractor uses presigned S3 URLs only).
- Garage requires a metrics token (`metrics_token_file`), so `/metrics` is not anonymous on these networks.
- Phase 4 requirement: if clamd is unreachable or errors, the file stays in quarantine and the job is retried. It never moves on unscanned (fail closed).

## Consequences

- Neither parsing process can reach the other (verified: the extractor cannot resolve `clamd`).
- Garage's admin and RPC ports are still reachable from `sandbox-extract`, protected by their tokens. A dedicated S3-only listener in front of Garage can be added in Phase 11 if wanted.
