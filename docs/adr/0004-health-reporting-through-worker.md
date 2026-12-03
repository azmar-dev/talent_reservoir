# ADR 0004 — Sandbox and LLM health is reported by the Worker

- Status: Accepted
- Date: 2026-12-03

## Context

Doc 01 §5 says `/health/ready` covers DB, Meilisearch, S3, clamd, extractor and LLM reachability. But the API is not on the `sandbox` network (clamd, extractor) and has no internet egress (ADR 0003), so it cannot probe clamd, the extractor or an LLM provider itself.

## Decision

1. The Worker probes clamd (`PING`/`VERSION`), the extractor (`GET /health`, which also checks that LibreOffice and Tesseract are installed) and the LLM provider every 15 s. It writes the results, plus its own heartbeat, into the system table `service_health` (no `org_id`; not business data).
2. The API's `/health/ready` checks Postgres, Meilisearch and object storage directly, and reads `worker`, `clamd`, `extractor` and `llm` from `service_health`. A row older than `TALENT_RESERVOIR_HEALTH_STALE_SECONDS` (default 90) counts as Unhealthy.
3. Status codes: Healthy and Degraded → 200, Unhealthy → 503. The JSON body lists every dependency with status, description and check duration. Exception details are never written to the response.
4. Until Phase 6 configures a provider, `llm` is reported as **Degraded** ("No LLM provider configured yet"), never as Healthy.
5. Container health checks: the API image runs `TalentReservoir.Api.dll healthcheck` (GET `/health/live`); the Worker image checks that its heartbeat file is under 60 s old.

## Consequences

- One status page (the web app's home page in Phase 0) shows the whole system, including services the API cannot reach.
- If the Worker stops, its dependencies turn Unhealthy within 90 s, which is the right signal.
- `/health/ready` is anonymous on the internal network. Phase 1 must decide whether its details are limited to admins (the `/health/live` probe stays anonymous).
