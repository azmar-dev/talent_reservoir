# ADR 0002 — Tenant context for API requests and background work

- Status: Accepted
- Date: 2026-12-03

## Context

CLAUDE.md rule 14 requires every business query to be filtered by `org_id` through an EF Core global query filter. Doc 01 §5 feeds that filter "from the authenticated user's org". The Worker (mail polling, pipeline stages, outbox indexer, schedulers) has no authenticated user, so the filter has no value to use.

## Decision

1. A scoped `ITenantContext { Guid OrgId; bool IsSet; }` lives in Application. `AppDbContext` reads it for the global filter. **If it is not set, any query on a business table throws** (fail closed). It never falls back to "all orgs".
2. **API:** set from the `org_id` claim of the authenticated user by middleware, before endpoint code runs.
3. **Worker, per item:** each `pipeline_jobs`, `search_outbox` and `system_emails` row carries `org_id`. The dispatcher creates a DI scope per item and sets the tenant from that row before invoking the handler. Polling a mail source uses `mail_sources.org_id`.
4. **System jobs that must see several orgs** (claiming from the queue, the outbox poller, the nightly lifecycle scan, the scheduler) use a separate `SystemDbContext` or `IgnoreQueryFilters()` only inside classes listed in `SystemJobs.AllowList`. They only read the routing columns they need (`id`, `org_id`, `kind`, `status`, timestamps) and hand each item to a tenant-scoped handler.
5. An architecture test (NetArchTest + a Roslyn/source scan) fails the build if `IgnoreQueryFilters` appears outside the allow-listed classes.
6. CLI commands (`init-org`, `create-admin`, `reindex`) take `--org` or explicitly iterate orgs as system jobs.

## Consequences

- A forgotten tenant setup fails loudly in tests instead of leaking data.
- Handlers are always single-tenant, which keeps business logic simple.
