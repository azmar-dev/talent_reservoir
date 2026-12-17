namespace TalentReservoir.Infrastructure.Tenancy;

/// <summary>
/// The only types allowed to read across orgs (IgnoreQueryFilters / SystemDbContext), ADR 0002.
/// An architecture test fails the build if IgnoreQueryFilters appears in any other source file.
/// Add entries here only with a review: each one must read routing columns only and hand each item
/// to a tenant-scoped handler.
/// </summary>
public static class SystemJobs
{
    /// <summary>Repo-relative paths allowed to call IgnoreQueryFilters.</summary>
    public static readonly IReadOnlySet<string> AllowList = new HashSet<string>(StringComparer.Ordinal)
    {
        // Filled from Phase 3 on, e.g. "src/TalentReservoir.Worker/Pipeline/PipelineJobClaimer.cs".
        "src/TalentReservoir.Infrastructure/Llm/LlmBatchOrgs.cs", // org ids with batch work only; each org is then processed under its tenant (ADR 0015)
        "src/TalentReservoir.Infrastructure/Social/SocialDue.cs", // org ids with due scheduled posts or channel checks only; each org is then handled under its tenant (ADR 0017)
        "src/TalentReservoir.Infrastructure/Search/SavedSearchDigestDue.cs", // org ids with alerting saved searches only; each org's digest runs under its tenant (ADR 0020)
        "src/TalentReservoir.Infrastructure/Messaging/EmailTestDue.cs", // org ids with a pending "Send test email" only; each test runs under its tenant (ADR 0029)
    };

    /// <summary>
    /// Repo-relative paths allowed to use raw SQL (FromSql*, SqlQuery*, ExecuteSql*), which bypasses the
    /// tenant filter. Interpolated/parameterised forms only; each entry must filter by org itself or touch
    /// only system tables.
    /// </summary>
    public static readonly IReadOnlySet<string> RawSqlAllowList = new HashSet<string>(StringComparer.Ordinal)
    {
        "src/TalentReservoir.Worker/DependencyReporter.cs", // service_health: system table, no org
        "src/TalentReservoir.Infrastructure/Messaging/OutboxEmailDispatcher.cs", // system_emails: system table, claims due rows
        "src/TalentReservoir.Infrastructure/Media/MediaAssetProcessor.cs", // claims due media_assets: returns id + org_id only
        "src/TalentReservoir.Infrastructure/Jobs/JobCodeAllocator.cs", // job_code_sequences upsert: org_id comes from the tenant context
        "src/TalentReservoir.Infrastructure/Mail/MailSourceClaimer.cs", // claims due mail_sources: returns id + org_id only
        "src/TalentReservoir.Infrastructure/Pipeline/PipelineScheduler.cs", // claims due pipeline_jobs (routing columns only); enqueue uses the tenant's org_id
        "src/TalentReservoir.Infrastructure/Candidates/CandidateLocks.cs", // per-org advisory lock and candidate_code_sequences upsert: org_id from the tenant context
        "src/TalentReservoir.Infrastructure/Health/LlmHealth.cs", // counts across orgs for the system health page: no rows, no content
        "src/TalentReservoir.Infrastructure/Candidates/SkillCatalog.cs", // trigram lookup and insert-if-absent on skills: org_id from the tenant context
        "src/TalentReservoir.Infrastructure/Llm/LlmBatches.cs", // llm_batch_items insert: org_id from the tenant-checked provider row; per-org advisory lock (ADR 0015)
        "src/TalentReservoir.Infrastructure/Social/CardPreviewLock.cs", // per-person advisory lock for card previews: no rows read or written
        "src/TalentReservoir.Infrastructure/Jobs/JobTextDraftLock.cs", // per-person advisory lock for "Write with AI" requests: no rows read or written
        "src/TalentReservoir.Infrastructure/Search/SearchIndexer.cs", // search_outbox claim (routing columns + ids) and skill names for index synonyms; each org indexed under its tenant
    };
}
