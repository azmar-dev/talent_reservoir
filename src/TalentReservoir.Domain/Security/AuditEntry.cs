namespace TalentReservoir.Domain.Security;

/// <summary>
/// Append-only audit record (doc 06 §7). The app DB role has INSERT and SELECT only. Details never hold
/// passwords, codes or tokens. OrgId is null only for events with no known org (e.g. a failed login for
/// an unknown account).
/// </summary>
public sealed class AuditEntry
{
    public Guid Id { get; set; }
    public Guid? OrgId { get; set; }
    public Guid? UserId { get; set; }
    public required string Action { get; set; }
    public string? EntityType { get; set; }
    public string? EntityId { get; set; }
    public string? Ip { get; set; }
    public DateTimeOffset At { get; set; }
    public string? DetailsJson { get; set; }
}

/// <summary>Audit action names. Stable strings: they are stored and filtered on.</summary>
public static class AuditActions
{
    public const string LoginSucceeded = "auth.login.succeeded";
    public const string LoginFailed = "auth.login.failed";
    public const string LoginLockedOut = "auth.login.locked_out";
    public const string TwoFactorSucceeded = "auth.2fa.succeeded";
    public const string PasskeyAdded = "user.passkey.added";
    public const string PasskeyRemoved = "user.passkey.removed";
    public const string PasskeyRenamed = "user.passkey.renamed";
    public const string TwoFactorFailed = "auth.2fa.failed";
    public const string RecoveryCodeUsed = "auth.2fa.recovery_code_used";
    public const string Logout = "auth.logout";
    public const string StepUpSucceeded = "auth.step_up.succeeded";
    public const string StepUpFailed = "auth.step_up.failed";
    public const string InviteCreated = "user.invite.created";
    public const string InviteRevoked = "user.invite.revoked";
    public const string InviteAccepted = "user.invite.accepted";
    public const string TwoFactorEnrolled = "user.2fa.enrolled";
    public const string TwoFactorReenrolled = "user.2fa.reenrolled";
    public const string RecoveryCodesRegenerated = "user.2fa.recovery_codes_regenerated";
    public const string TwoFactorResetByAdmin = "user.2fa.reset_by_admin";
    public const string PasswordChanged = "user.password.changed";
    public const string PasswordResetRequested = "user.password.reset_requested";
    public const string PasswordReset = "user.password.reset";
    public const string EmailChangeRequested = "user.email.change_requested";
    public const string EmailChanged = "user.email.changed";
    public const string AccountLockedByUser = "user.account.locked_by_user";
    public const string AccountUnlocked = "user.account.unlocked";
    public const string ProfileUpdated = "user.profile.updated";
    public const string SessionRevoked = "user.session.revoked";
    public const string OtherSessionsRevoked = "user.session.others_revoked";
    public const string RoleChanged = "user.role.changed";
    public const string UserDeactivated = "user.deactivated";
    public const string UserActivated = "user.activated";
    public const string OrganizationCreated = "org.created";
    public const string OrganizationSettingsChanged = "org.settings.changed";
    public const string BrandingImageUploaded = "org.branding_image.uploaded";
    public const string BrandingImageReady = "org.branding_image.ready";
    public const string BrandingImageRejected = "org.branding_image.rejected";
    public const string BrandingImageRemoved = "org.branding_image.removed";
    public const string JobCreated = "job.created";
    public const string JobUpdated = "job.updated";
    public const string JobStatusChanged = "job.status_changed";
    public const string JobRubricChanged = "job.rubric_changed";
    public const string JobAccessChanged = "job.access_changed";
    public const string JobAccessRevoked = "user.job_access.revoked";
    public const string MailSourceCreated = "mail_source.created";
    public const string MailSourceUpdated = "mail_source.updated";
    public const string MailSourceCredentialsChanged = "mail_source.credentials_changed";
    public const string MailSourceCertificateTrusted = "mail_source.certificate_trusted";
    public const string MailSourceTestRequested = "mail_source.test_requested";
    public const string MailSourceEnabled = "mail_source.enabled";
    public const string MailSourceDisabled = "mail_source.disabled";
    public const string MailSourceResynced = "mail_source.resync_requested";
    public const string MailSourceConsentStarted = "mail_source.consent_started";
    public const string MailSourceConsentFailed = "mail_source.consent_failed";
    public const string FileInfected = "file.infected";
    public const string FileInfectedAcknowledged = "file.infected_acknowledged";
    public const string PipelineRetried = "pipeline.retried";
    public const string DocumentTreatedAsCv = "document.treated_as_cv";
    public const string AttachmentPlacedAgain = "attachment.placed_again";
    public const string CandidateMerged = "candidate.merged";
    public const string CandidateSplit = "candidate.split";
    public const string CandidateConflictDismissed = "candidate.conflict_dismissed";
    public const string CandidateUpdated = "candidate.updated";
    public const string CandidateNoteAdded = "candidate.note_added";
    public const string CandidateNoteDeleted = "candidate.note_deleted";
    public const string CvViewed = "candidate.cv_viewed";
    public const string CandidatesExported = "candidate.exported";
    public const string ApplicationStageChanged = "application.stage_changed";
    public const string ApplicationStageSuggested = "application.stage_suggested";
    public const string ApplicationAdded = "application.added";
    public const string ApplicationAssigned = "application.assigned";
    public const string AiProviderCreated = "ai.provider_created";
    public const string AiProviderUpdated = "ai.provider_updated";
    public const string AiProviderKeyChanged = "ai.provider_key_changed";
    public const string AiProviderDeleted = "ai.provider_deleted";
    public const string AiProviderTestRequested = "ai.provider_test_requested";
    public const string AiRoutesChanged = "ai.routes_changed";
    public const string AiSettingsChanged = "ai.settings_changed";
    public const string SkillsMerged = "skills.merged";
    public const string SearchReindexRequested = "search.reindex_requested";
    public const string FitCriterionOverridden = "application.fit_overridden";
    public const string BacklogStarted = "backlog.started";
    public const string BacklogPaused = "backlog.paused";
    public const string BacklogMapped = "backlog.mapped";
    public const string BacklogAttributionRequested = "backlog.attribution_requested";
    public const string ApplicationAttributed = "application.attributed";
    public const string CompanyCreated = "company.created";
    public const string CompanyUpdated = "company.updated";
    public const string CompanyDeleted = "company.deleted";
    public const string SocialSettingsChanged = "social.settings_changed";
    public const string SocialConnectStarted = "social.connect_started";
    public const string SocialConnected = "social.connected";
    public const string SocialConnectFailed = "social.connect_failed";
    public const string SocialDisconnected = "social.disconnected";
    public const string SocialCheckFailed = "social.check_failed";
    public const string JobPostCreated = "job_post.created";
    public const string JobPostPublishRequested = "job_post.publish_requested";
    public const string JobPostScheduled = "job_post.scheduled";
    public const string JobPostPublished = "job_post.published";
    public const string JobPostFailed = "job_post.failed";
    public const string JobPostMarkedPosted = "job_post.marked_posted";
    public const string JobPostDeleted = "job_post.deleted";
    public const string JobPostCancelled = "job_post.cancelled";
    public const string SocialPageChosen = "social.page_chosen";
    public const string FilesLifecycleRun = "files.lifecycle_run";
    public const string FilesOrphansRemoved = "files.orphans_removed";
    public const string CandidateErased = "candidate.erased";
    public const string SenderBlocked = "mail.sender_blocked";
    public const string SenderUnblocked = "mail.sender_unblocked";
    public const string ErasureReapplied = "candidate.erasure_reapplied";
    public const string FileLifecycleChanged = "files.lifecycle_changed";
    public const string EmailSettingsChanged = "email_settings.changed";
    public const string EmailTestRequested = "email_settings.test_requested";
}
