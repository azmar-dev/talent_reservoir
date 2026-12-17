using System.Text.RegularExpressions;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Messaging;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Admin → System email (ADR 0029): how this org's invites, password resets and security notices are sent. The secret
/// (Graph client secret or SMTP password) is encrypted here and never returned. The API never sends mail or contacts the
/// server: "Send test email" is run by the Worker (ADR 0003). Saving needs step-up, because security notices go out
/// this way.
/// </summary>
public static partial class EmailSettingsEndpoints
{
    /// <summary>A new test is not queued while one asked for within this time is still waiting.</summary>
    public static readonly TimeSpan TestDebounce = TimeSpan.FromMinutes(2);

    /// <summary>At most one test per this time, whatever the last result (review L2: no mail flood from the org's mailbox).</summary>
    public static readonly TimeSpan TestMinGap = TimeSpan.FromSeconds(30);

    public static IEndpointRouteBuilder MapEmailSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/email").WithTags("System email").RequireAuthorization(Policies.Admin);
        g.MapGet("", GetAsync).Produces<EmailSettingsView>().WithName("GetEmailSettings");
        g.MapPut("", UpdateAsync).Validate<EmailSettingsRequest>().Produces<EmailSettingsView>().WithName("UpdateEmailSettings");
        g.MapPost("/test", RequestTestAsync).Produces<EmailSettingsView>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status429TooManyRequests)
            .WithName("TestEmailSettings");
        return app;
    }

    private static async Task<IResult> GetAsync(AppDbContext db, IClock clock, IHostEnvironment env, CancellationToken ct) =>
        TypedResults.Ok(View(await db.EmailSettings.AsNoTracking().SingleOrDefaultAsync(ct), env, clock.UtcNow));

    private static async Task<IResult> UpdateAsync(EmailSettingsRequest req, AppDbContext db, ITenantContext tenant, IIdGenerator ids,
        IClock clock, ICurrentRequest current, AuditLog audit, EmailSettingsSecrets secrets, TalentReservoirSettings settings,
        IHostEnvironment env, HttpContext http, CancellationToken ct)
    {
        if (AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;

        var row = await db.EmailSettings.SingleOrDefaultAsync(ct);
        var isNew = row is null;
        row ??= new EmailSettings { Id = ids.NewId(), OrgId = tenant.OrgId };

        var from = Blank(req.FromAddress);
        var graphTenant = Blank(req.GraphTenantId);
        var graphClient = Blank(req.GraphClientId)?.ToLowerInvariant();
        var host = Blank(req.SmtpHost)?.ToLowerInvariant();
        var port = req.SmtpPort;
        var security = req.SmtpSecurity ?? SmtpSecurity.StartTls;
        var username = Blank(req.SmtpUsername);
        var secret = string.IsNullOrEmpty(req.Secret) ? null : req.Secret;

        if (req.Transport == EmailTransport.Smtp)
        {
            if (SmtpEndpointGuard.FormError(settings.SmtpPrivateHosts, host!, port!.Value, out var field) is { } error)
                return Invalid(field, error);
            if (security == SmtpSecurity.None && !env.IsDevelopment())
                return Invalid("smtpSecurity", "SMTP without TLS is allowed in development only.");
        }

        // A stored secret only ever goes back to the account it was entered for: changing where it is sent needs it again,
        // so a saved password cannot be redirected to another server.
        var accountChanged = req.Transport != row.Transport || req.Transport switch
        {
            // The sending mailbox too: the Exchange scope should limit it, but a wider grant would let it be any mailbox.
            EmailTransport.Graph => graphTenant != row.GraphTenantId || graphClient != row.GraphClientId
                                    || !string.Equals(from, row.FromAddress, StringComparison.OrdinalIgnoreCase),
            EmailTransport.Smtp => host != row.SmtpHost || port != row.SmtpPort || security != row.SmtpSecurity || username != row.SmtpUsername,
            _ => false,
        };
        var hasStored = row.SecretEncrypted is { Length: > 0 } && !accountChanged;
        var needsSecret = req.Transport == EmailTransport.Graph || (req.Transport == EmailTransport.Smtp && username is not null);
        if (needsSecret && secret is null && !hasStored)
            return Invalid("secret", row.SecretEncrypted is { Length: > 0 } && accountChanged
                ? "Enter the secret again: it is needed whenever the transport, the server or the account changes."
                : req.Transport == EmailTransport.Graph ? "Enter the app's client secret." : "Enter the SMTP password.");

        var before = Summary(row);
        row.Transport = req.Transport;
        row.FromAddress = req.Transport == EmailTransport.ServerDefault ? null : from;
        row.GraphTenantId = req.Transport == EmailTransport.Graph ? graphTenant : null;
        row.GraphClientId = req.Transport == EmailTransport.Graph ? graphClient : null;
        row.SmtpHost = req.Transport == EmailTransport.Smtp ? host : null;
        row.SmtpPort = req.Transport == EmailTransport.Smtp ? port : null;
        row.SmtpSecurity = req.Transport == EmailTransport.Smtp ? security : SmtpSecurity.StartTls;
        row.SmtpUsername = req.Transport == EmailTransport.Smtp ? username : null;

        var now = clock.UtcNow;
        var secretChanged = false;
        if (!needsSecret)
        {
            secretChanged = row.SecretEncrypted is not null;
            row.SecretEncrypted = null;
            row.SecretUpdatedAt = null;
        }
        else if (secret is not null)
        {
            row.SecretEncrypted = secrets.Protect(row.OrgId, row.Id, secret);
            row.SecretUpdatedAt = now;
            secretChanged = true;
        }

        var after = Summary(row);
        if (!isNew && before == after && !secretChanged) return TypedResults.Ok(View(row, env, clock.UtcNow));

        row.UpdatedAt = now;
        row.UpdatedBy = current.UserId;
        ResetTest(row);
        if (isNew) db.EmailSettings.Add(row);
        audit.Record(AuditActions.EmailSettingsChanged, "email_settings", row.Id.ToString(), new { before, after, secretChanged });
        if (!await SavedAsync(db, ct)) return ConcurrentFirstSave();
        return TypedResults.Ok(View(row, env, clock.UtcNow));
    }

    private static async Task<IResult> RequestTestAsync(AppDbContext db, ITenantContext tenant, IIdGenerator ids, IClock clock,
        ICurrentRequest current, AuditLog audit, IHostEnvironment env, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var row = await db.EmailSettings.SingleOrDefaultAsync(ct);
        if (row is null)
        {
            row = new EmailSettings { Id = ids.NewId(), OrgId = tenant.OrgId, UpdatedAt = now };
            db.EmailSettings.Add(row);
        }
        else if (row.TestStatus == EmailTestStatus.Pending && row.TestRequestedAt > now - TestDebounce)
        {
            return TypedResults.Accepted((string?)null, View(row, env, clock.UtcNow)); // one is already on its way
        }
        else if (row.TestRequestedAt > now - TestMinGap)
        {
            return Problem(StatusCodes.Status429TooManyRequests, "test_too_soon", "Wait half a minute before sending another test email.");
        }
        row.TestStatus = EmailTestStatus.Pending;
        row.TestRequestedAt = now;
        row.TestRequestedBy = current.UserId;
        row.TestCompletedAt = null;
        row.TestMessage = null;
        row.TestLeaseUntil = null;
        audit.Record(AuditActions.EmailTestRequested, "email_settings", row.Id.ToString());
        if (!await SavedAsync(db, ct)) return ConcurrentFirstSave();
        return TypedResults.Accepted((string?)null, View(row, env, clock.UtcNow));
    }

    /// <summary>False when another request created this org's row at the same moment (unique org_id).</summary>
    private static async Task<bool> SavedAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    private static IResult ConcurrentFirstSave() =>
        Problem(StatusCodes.Status409Conflict, "concurrent_change", "The settings were changed at the same moment. Reload the page and try again.");

    private static void ResetTest(EmailSettings row)
    {
        row.TestStatus = EmailTestStatus.None;
        row.TestRequestedAt = null;
        row.TestRequestedBy = null;
        row.TestCompletedAt = null;
        row.TestMessage = null;
        row.TestLeaseUntil = null;
    }

    /// <summary>The non-secret settings, for the audit log.</summary>
    private static SettingsSummary Summary(EmailSettings r) =>
        new(r.Transport, r.FromAddress, r.GraphTenantId, r.GraphClientId, r.SmtpHost, r.SmtpPort, r.SmtpSecurity, r.SmtpUsername);

    private static EmailSettingsView View(EmailSettings? r, IHostEnvironment env, DateTimeOffset now) => r is null
        ? new(EmailTransport.ServerDefault, null, null, null, null, null, SmtpSecurity.StartTls, null, false, null, null,
            EmailTestStatus.None, null, null, null, false, env.IsDevelopment())
        : new(r.Transport, r.FromAddress, r.GraphTenantId, r.GraphClientId, r.SmtpHost, r.SmtpPort, r.SmtpSecurity, r.SmtpUsername,
            r.SecretEncrypted is { Length: > 0 }, r.SecretUpdatedAt, r.Transport == EmailTransport.ServerDefault && r.UpdatedBy is null ? null : r.UpdatedAt,
            r.TestStatus, r.TestMessage, r.TestRequestedAt, r.TestCompletedAt,
            r.TestStatus == EmailTestStatus.Pending && r.TestRequestedAt <= now - TestDebounce, env.IsDevelopment());

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // ---- contracts -------------------------------------------------------------------------------

    private sealed record SettingsSummary(EmailTransport Transport, string? FromAddress, string? GraphTenantId, string? GraphClientId,
        string? SmtpHost, int? SmtpPort, SmtpSecurity SmtpSecurity, string? SmtpUsername);

    /// <param name="SecretSet">Whether a secret is saved. The secret itself is never returned.</param>
    /// <param name="TestStalled">The test has waited longer than any send takes: no Worker has picked it up. Asking again is allowed.</param>
    /// <param name="InsecureSmtpAllowed">SMTP without TLS may be chosen (Development only).</param>
    public sealed record EmailSettingsView(
        EmailTransport Transport, string? FromAddress, string? GraphTenantId, string? GraphClientId, string? SmtpHost, int? SmtpPort,
        SmtpSecurity SmtpSecurity, string? SmtpUsername, bool SecretSet, DateTimeOffset? SecretUpdatedAt, DateTimeOffset? UpdatedAt,
        EmailTestStatus TestStatus, string? TestMessage, DateTimeOffset? TestRequestedAt, DateTimeOffset? TestCompletedAt, bool TestStalled,
        bool InsecureSmtpAllowed);

    /// <param name="Secret">The Graph client secret or the SMTP password. Empty keeps the saved one (while the account is unchanged).</param>
    public sealed record EmailSettingsRequest(
        EmailTransport Transport, string? FromAddress, string? GraphTenantId, string? GraphClientId, string? SmtpHost, int? SmtpPort,
        SmtpSecurity? SmtpSecurity, string? SmtpUsername, string? Secret)
    {
        public override string ToString() => $"EmailSettingsRequest {{ Transport = {Transport}, SmtpHost = {SmtpHost} }}"; // never the secret
    }

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}\.)*[A-Za-z0-9-]{1,63}$")]
    private static partial Regex DomainName();

    [GeneratedRegex(@"^(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}\.)*[A-Za-z0-9-]{1,63}|\[[0-9A-Fa-f:.]+\]|[0-9A-Fa-f:]+)$")]
    private static partial Regex HostName();

    public sealed class EmailSettingsValidator : AbstractValidator<EmailSettingsRequest>
    {
        public EmailSettingsValidator()
        {
            RuleFor(x => x.Transport).IsInEnum();
            When(x => x.Transport != EmailTransport.ServerDefault, () =>
            {
                RuleFor(x => x.FromAddress!).NotEmpty().WithMessage("Enter the address mail is sent from.").ValidEmail();
            });
            When(x => x.Transport == EmailTransport.Graph, () =>
            {
                RuleFor(x => x.GraphTenantId).NotEmpty().MaximumLength(EmailSettings.MaxIdLength)
                    .Must(t => Guid.TryParse(t?.Trim(), out _) || DomainName().IsMatch(t?.Trim() ?? ""))
                    .WithMessage("The directory (tenant) ID: a GUID, or the tenant's domain.");
                RuleFor(x => x.GraphClientId).NotEmpty().Must(c => Guid.TryParse(c?.Trim(), out _))
                    .WithMessage("The application (client) ID: a GUID.");
            });
            When(x => x.Transport == EmailTransport.Smtp, () =>
            {
                RuleFor(x => x.SmtpHost).NotEmpty().MaximumLength(EmailSettings.MaxHostLength)
                    .Must(h => HostName().IsMatch(h?.Trim() ?? "")).WithMessage("Enter the SMTP server's host name.");
                RuleFor(x => x.SmtpPort).NotNull().InclusiveBetween(1, 65535);
                RuleFor(x => x.SmtpSecurity).IsInEnum();
                RuleFor(x => x.SmtpUsername).MaximumLength(EmailSettings.MaxUsernameLength)
                    .Must(u => u is null || !u.Any(char.IsControl)).WithMessage("The user name cannot contain line breaks or control characters.");
            });
            RuleFor(x => x.Secret).MaximumLength(EmailSettings.MaxSecretLength)
                .Must(s => s is null || !s.Any(char.IsControl)).WithMessage("The secret cannot contain line breaks or control characters.");
        }
    }
}
