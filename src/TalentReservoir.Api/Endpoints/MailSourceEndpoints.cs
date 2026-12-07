using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Mail;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Admin → Mail sources (doc 03 §1, doc 08 /admin/sources, ADR 0009). Credentials are encrypted here and never
/// returned. The API never contacts the provider: connection tests run in the Worker (ADR 0003).
/// </summary>
public static partial class MailSourceEndpoints
{
    public const long MaxBodyBytes = 128 * 1024; // a PKCS#12 certificate in base64 is a few KB

    public static IEndpointRouteBuilder MapMailSourceEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/mail-sources").WithTags("Mail sources").RequireAuthorization(Policies.Admin)
            .WithMetadata(new BodySizeLimit(MaxBodyBytes));
        g.MapGet("/", ListAsync).Produces<List<MailSourceView>>().WithName("ListMailSources");
        g.MapGet("/{id:guid}", GetAsync).Produces<MailSourceView>().WithName("GetMailSource");
        g.MapPost("/", CreateAsync).Validate<CreateMailSourceRequest>().Produces<MailSourceView>().WithName("CreateMailSource");
        g.MapPut("/{id:guid}", UpdateAsync).Validate<UpdateMailSourceRequest>().Produces<MailSourceView>().WithName("UpdateMailSource");
        g.MapPost("/{id:guid}/test", RequestTestAsync).Produces<MailSourceView>(StatusCodes.Status202Accepted).WithName("TestMailSource");
        g.MapPost("/{id:guid}/enable", (Guid id, AppDbContext db, IClock clock, AuditLog audit, CancellationToken ct) => SetEnabledAsync(id, true, db, clock, audit, ct))
            .Produces<MailSourceView>().WithName("EnableMailSource");
        g.MapPost("/{id:guid}/disable", (Guid id, AppDbContext db, IClock clock, AuditLog audit, CancellationToken ct) => SetEnabledAsync(id, false, db, clock, audit, ct))
            .Produces<MailSourceView>().WithName("DisableMailSource");
        g.MapPost("/{id:guid}/resync", ResyncAsync).Produces<MailSourceView>().WithName("ResyncMailSource");
        g.MapPost("/{id:guid}/sync-now", SyncNowAsync).Produces<MailSourceView>().Produces(StatusCodes.Status409Conflict).WithName("SyncMailSourceNow");
        g.MapPost("/{id:guid}/google/connect", GoogleConnectAsync).Produces<GoogleConnectStart>().WithName("ConnectGoogleMailSource");
        g.MapPost("/{id:guid}/google/complete", GoogleCompleteAsync).Validate<GoogleCompleteRequest>().Produces<MailSourceView>(StatusCodes.Status202Accepted)
            .WithName("CompleteGoogleMailSource");
        g.MapGet("/{id:guid}/messages", ListMessagesAsync).Produces<List<MailMessageRow>>().WithName("ListMailSourceMessages");
        return app;
    }

    // ---- handlers --------------------------------------------------------------------------------

    private static async Task<IResult> ListAsync(AppDbContext db, CancellationToken ct)
    {
        var sources = await db.MailSources.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct);
        var stats = await StatsAsync(db, sources.Select(s => s.Id).ToList(), ct);
        return TypedResults.Ok(sources.Select(s => View(s, stats.GetValueOrDefault(s.Id))).ToList());
    }

    private static async Task<IResult> GetAsync(Guid id, AppDbContext db, CancellationToken ct)
    {
        var source = await db.MailSources.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct);
        return source is null ? TypedResults.NotFound() : TypedResults.Ok(await ViewAsync(db, source, ct));
    }

    private static async Task<IResult> CreateAsync(CreateMailSourceRequest req, AppDbContext db, ITenantContext tenant, IIdGenerator ids,
        IClock clock, AuditLog audit, MailSourceSecrets secrets, TalentReservoirSettings settings, HttpContext http, CancellationToken ct)
    {
        if (AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;
        if (await NameTakenAsync(db, req.Name, null, ct)) return Invalid("name", "Another mail source has this name.");
        if (req.Kind == MailSourceKind.Imap && ImapServerError(req.Imap!, settings) is { } serverError) return Invalid(serverError.Field, serverError.Message);
        var secret = req.Kind switch
        {
            MailSourceKind.Gmail => GmailSecret(req.Gmail!, null, clock.UtcNow),
            MailSourceKind.Imap => ImapSecret(req.Imap!, required: true, clock.UtcNow),
            _ => Secret(req.Credentials!, required: true, clock.UtcNow),
        };
        if (secret.Error is { } error) return Invalid(error.Field, error.Message);

        var source = new MailSource
        {
            Id = ids.NewId(),
            OrgId = tenant.OrgId,
            Name = req.Name.Trim(),
            Kind = req.Kind,
            Address = req.Address.Trim(),
            Folder = req.Folder.Trim(),
            Mode = req.Mode,
            TenantId = req.Kind == MailSourceKind.Graph ? req.Credentials!.TenantId.Trim() : null,
            ClientId = req.Kind switch { MailSourceKind.Gmail => secret.ClientId, MailSourceKind.Graph => req.Credentials!.ClientId.Trim(), _ => null },
            AuthMethod = req.Kind switch { MailSourceKind.Gmail => req.Gmail!.Method, MailSourceKind.Imap => MailAuthMethod.Password, _ => MailAuthMethod.AppCredentials },
            CredentialSummary = secret.Summary,
        };
        if (req.Kind == MailSourceKind.Imap) ApplyImapServer(source, req.Imap!);
        source.ConfigEncrypted = secrets.Protect(source.OrgId, source.Id, secret.Value!);
        db.MailSources.Add(source);
        audit.Record(AuditActions.MailSourceCreated, "mail_source", source.Id.ToString(), new { kind = source.Kind.ToString(), mode = source.Mode.ToString() });
        if (source.ImapCertificatePin is not null)
            audit.Record(AuditActions.MailSourceCertificateTrusted, "mail_source", source.Id.ToString(), new { fingerprint = source.ImapCertificatePin });
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(await ViewAsync(db, source, ct));
    }

    private static async Task<IResult> UpdateAsync(Guid id, UpdateMailSourceRequest req, AppDbContext db, IClock clock, AuditLog audit,
        MailSourceSecrets secrets, TalentReservoirSettings settings, HttpContext http, CancellationToken ct)
    {
        var source = await db.MailSources.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (source is null) return TypedResults.NotFound();
        var mailboxChanged = !string.Equals(source.Address, req.Address.Trim(), StringComparison.OrdinalIgnoreCase)
                             || !string.Equals(source.Folder, req.Folder.Trim(), StringComparison.Ordinal);
        var imap = source.Kind == MailSourceKind.Imap ? req.Imap : null;
        var imapChanged = imap is not null && (ImapServerChanged(source, imap) || NonEmpty(imap.Password) is not null);
        // Another server or account is another mailbox: start from scratch, as for a new address (review M2).
        var imapMailboxChanged = imap is not null
            && (!string.Equals(source.ImapHost, imap.Host.Trim(), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(source.ImapUsername, Username(source, imap), StringComparison.OrdinalIgnoreCase));
        // Pointing the credential at another mailbox is as sensitive as changing the credential (review M2).
        if ((req.Credentials is not null || req.Gmail is not null || mailboxChanged || imapChanged) && AdminEndpoints.StepUpMissing(http, clock) is { } stepUp)
            return stepUp;
        if (await NameTakenAsync(db, req.Name, id, ct)) return Invalid("name", "Another mail source has this name.");
        var credentialsChanged = false;
        if (imap is not null && imapChanged)
        {
            if (ImapServerError(imap, settings) is { } serverError) return Invalid(serverError.Field, serverError.Message);
            var secret = ImapSecret(imap, required: false, clock.UtcNow);
            if (secret.Error is { } error) return Invalid(error.Field, error.Message);
            var pinBefore = source.ImapCertificatePin;
            ApplyImapServer(source, imap);
            if (secret.Value is not null)
            {
                source.ConfigEncrypted = secrets.Protect(source.OrgId, source.Id, secret.Value);
                source.CredentialSummary = secret.Summary;
            }
            if (source.ImapCertificatePin != pinBefore)
                audit.Record(AuditActions.MailSourceCertificateTrusted, "mail_source", source.Id.ToString(),
                    new { fingerprint = source.ImapCertificatePin, previous = pinBefore }); // null: the pin was removed
            credentialsChanged = true;
            audit.Record(AuditActions.MailSourceCredentialsChanged, "mail_source", source.Id.ToString());
        }
        if (source.Kind == MailSourceKind.Gmail && req.Gmail is { } gc)
        {
            var secret = GmailSecret(gc, source, clock.UtcNow);
            if (secret.Error is { } error) return Invalid(error.Field, error.Message);
            if (secret.Value is not null)
            {
                source.ConfigEncrypted = secrets.Protect(source.OrgId, source.Id, secret.Value);
                source.CredentialSummary = secret.Summary;
                source.ClientId = secret.ClientId;
                source.AuthMethod = gc.Method;
                source.AuthPendingEncrypted = null;
                source.AuthStateHash = null;
                credentialsChanged = true;
                audit.Record(AuditActions.MailSourceCredentialsChanged, "mail_source", source.Id.ToString());
            }
        }
        else if (source.Kind == MailSourceKind.Graph && req.Credentials is { } c)
        {
            // An empty secret and certificate keep the stored one: the API never decrypts it (ADR 0003).
            var secret = Secret(c, required: false, clock.UtcNow);
            if (secret.Error is { } error) return Invalid(error.Field, error.Message);
            if (secret.Value is not null)
            {
                source.ConfigEncrypted = secrets.Protect(source.OrgId, source.Id, secret.Value);
                source.CredentialSummary = secret.Summary;
                credentialsChanged = true;
            }
            if (!string.Equals(source.TenantId, c.TenantId.Trim(), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(source.ClientId, c.ClientId.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                source.TenantId = c.TenantId.Trim();
                source.ClientId = c.ClientId.Trim();
                credentialsChanged = true;
            }
            if (credentialsChanged) audit.Record(AuditActions.MailSourceCredentialsChanged, "mail_source", source.Id.ToString());
        }

        source.Name = req.Name.Trim();
        if (imapMailboxChanged)
        {
            source.SyncState = null;
            source.BackfillBefore = null;
        }
        if (source.Mode != req.Mode && !mailboxChanged)
        {
            // Messages skipped under the old mode may be wanted now: read the folder again (stored ones are skipped,
            // review L8). config_version stops a running pass from writing its old position back.
            source.Mode = req.Mode;
            source.SyncState = null;
            source.ConfigVersion++;
            source.NextSyncAt = clock.UtcNow;
        }
        source.Mode = req.Mode;
        if (mailboxChanged || credentialsChanged)
        {
            // New settings must be tested again before the source runs; another mailbox starts from scratch.
            source.ConfigVersion++;
            source.Enabled = false;
            source.TestStatus = MailSourceTestStatus.None;
            source.TestMessage = null;
            source.LastError = null;
            source.ConsecutiveFailures = 0;
        }
        if (mailboxChanged)
        {
            source.Address = req.Address.Trim();
            source.Folder = req.Folder.Trim();
            source.SyncState = null;
            source.BackfillBefore = null;
        }
        audit.Record(AuditActions.MailSourceUpdated, "mail_source", source.Id.ToString(),
            new { mailboxChanged, credentialsChanged, mode = source.Mode.ToString() });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Problem(StatusCodes.Status409Conflict, "changed", "The mail source was changed meanwhile. Reload and try again.");
        }
        return TypedResults.Ok(await ViewAsync(db, source, ct));
    }

    private static async Task<IResult> RequestTestAsync(Guid id, AppDbContext db, IClock clock, AuditLog audit, CancellationToken ct)
    {
        var source = await db.MailSources.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (source is null) return TypedResults.NotFound();
        source.TestStatus = MailSourceTestStatus.Pending;
        source.TestRequestedAt = clock.UtcNow;
        source.TestCompletedAt = null;
        source.TestMessage = null;
        source.TestLeaseUntil = null;
        audit.Record(AuditActions.MailSourceTestRequested, "mail_source", source.Id.ToString());
        await db.SaveChangesAsync(ct);
        return TypedResults.Json(await ViewAsync(db, source, ct), statusCode: StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> SetEnabledAsync(Guid id, bool enabled, AppDbContext db, IClock clock, AuditLog audit, CancellationToken ct)
    {
        var source = await db.MailSources.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (source is null) return TypedResults.NotFound();
        if (source.Enabled != enabled)
        {
            if (enabled && !source.CanEnable)
                return Problem(StatusCodes.Status409Conflict, "test_required", "Run a successful connection test before enabling the source.");
            var now = clock.UtcNow;
            source.Enabled = enabled;
            if (enabled)
            {
                source.BackfillBefore ??= now; // the moment it was first connected (doc 03 §1.1)
                source.NextSyncAt = now;
                source.ConsecutiveFailures = 0;
            }
            audit.Record(enabled ? AuditActions.MailSourceEnabled : AuditActions.MailSourceDisabled, "mail_source", source.Id.ToString());
            await db.SaveChangesAsync(ct);
        }
        return TypedResults.Ok(await ViewAsync(db, source, ct));
    }

    /// <summary>
    /// Starts the Google consent (ADR 0019): a single-use state bound to this admin, and a PKCE verifier kept
    /// encrypted. Returns the link the admin opens; Google then sends the browser to the loopback address, which the
    /// admin pastes back into <see cref="GoogleCompleteAsync"/>.
    /// </summary>
    private static async Task<IResult> GoogleConnectAsync(Guid id, AppDbContext db, IClock clock, AuditLog audit, MailSourceSecrets secrets,
        ICurrentRequest current, TalentReservoirSettings settings, HttpContext http, CancellationToken ct)
    {
        if (AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;
        var source = await db.MailSources.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (source is null) return TypedResults.NotFound();
        if (source is not { Kind: MailSourceKind.Gmail, AuthMethod: MailAuthMethod.OAuthConsent, ClientId: { Length: > 0 } clientId })
            return Problem(StatusCodes.Status409Conflict, "not_oauth", "Only Gmail sources that sign in with Google consent can be connected.");
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        source.AuthStateHash = SHA256.HashData(Encoding.ASCII.GetBytes(state));
        source.AuthStateExpiresAt = clock.UtcNow + MailSource.AuthorizeLifetime;
        source.AuthStateUserId = current.UserId;
        source.AuthPendingEncrypted = secrets.ProtectPending(source.OrgId, source.Id, new MailAuthPending { Verifier = verifier });
        audit.Record(AuditActions.MailSourceConsentStarted, "mail_source", source.Id.ToString());
        await db.SaveChangesAsync(ct);
        var url = GoogleConsent.AuthorizeUrl(settings.Google, clientId, source.Address, state, challenge);
        return TypedResults.Ok(new GoogleConnectStart(url.AbsoluteUri, settings.Google.RedirectUri));
    }

    /// <summary>
    /// The admin pasted the address Google sent the browser to. The state must be this admin's, unexpired and
    /// unused; the code is kept encrypted and the Worker trades it for a refresh token during the connection test,
    /// which starts now (the API never contacts Google, ADR 0003).
    /// </summary>
    private static async Task<IResult> GoogleCompleteAsync(Guid id, GoogleCompleteRequest req, AppDbContext db, IClock clock, AuditLog audit,
        MailSourceSecrets secrets, ICurrentRequest current, HttpContext http, CancellationToken ct)
    {
        // Step-up is per session: the consent finishes in a session that confirmed recently (review A-L4).
        if (AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;
        var source = await db.MailSources.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (source is null) return TypedResults.NotFound();
        var query = ParseReturn(req.ReturnUrl);
        var given = SHA256.HashData(Encoding.ASCII.GetBytes(query.GetValueOrDefault("state") ?? ""));
        if (source is not { AuthStateHash: { } expected } || !CryptographicOperations.FixedTimeEquals(given, expected)
            || source.AuthStateUserId != current.UserId
            || source.AuthStateExpiresAt is not { } expires || expires < clock.UtcNow)
            return Problem(StatusCodes.Status400BadRequest, "invalid_state",
                "This address does not belong to the consent started here, has expired or was already used. Click \"Connect Google account\" again.");

        // Single use, whatever happens next.
        source.AuthStateHash = null;
        source.AuthStateExpiresAt = null;
        if (query.GetValueOrDefault("code") is not { Length: > 0 and <= 2048 } code)
        {
            source.AuthPendingEncrypted = null;
            audit.Record(AuditActions.MailSourceConsentFailed, "mail_source", source.Id.ToString());
            await db.SaveChangesAsync(ct);
            return Problem(StatusCodes.Status400BadRequest, "consent_failed", query.GetValueOrDefault("error") == "access_denied"
                ? "The consent was cancelled or permission was not given."
                : "The address has no authorization code. Copy the whole address from the browser after allowing access.");
        }
        var pending = secrets.UnprotectPending(source.OrgId, source.Id, source.AuthPendingEncrypted);
        if (pending.Verifier is null)
            return Problem(StatusCodes.Status400BadRequest, "invalid_state", "The consent could not be resumed. Click \"Connect Google account\" again.");
        source.AuthPendingEncrypted = secrets.ProtectPending(source.OrgId, source.Id, pending with { Code = code });
        // A new consent is a credential change: it must pass a test before the source runs (ADR 0009 §6).
        source.ConfigVersion++;
        source.Enabled = false;
        source.LastError = null;
        source.ConsecutiveFailures = 0;
        source.TestStatus = MailSourceTestStatus.Pending;
        source.TestRequestedAt = clock.UtcNow;
        source.TestCompletedAt = null;
        source.TestMessage = null;
        source.TestLeaseUntil = null;
        audit.Record(AuditActions.MailSourceCredentialsChanged, "mail_source", source.Id.ToString(), new { consent = true });
        await db.SaveChangesAsync(ct);
        return TypedResults.Json(await ViewAsync(db, source, ct), statusCode: StatusCodes.Status202Accepted);
    }

    /// <summary>The query of the pasted loopback address (only its query is used; the host is not trusted).</summary>
    private static Dictionary<string, string> ParseReturn(string url)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var q = url.Trim();
        var i = q.IndexOf('?', StringComparison.Ordinal);
        if (i >= 0) q = q[(i + 1)..];
        var hash = q.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0) q = q[..hash];
        foreach (var pair in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0) continue;
            try
            {
                result.TryAdd(Uri.UnescapeDataString(pair[..eq].Replace('+', ' ')), Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')));
            }
            catch (UriFormatException)
            {
                // ignore a malformed pair
            }
        }
        return result;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Reads the whole folder again; messages already stored are skipped (unique keys), so nothing is duplicated.</summary>
    private static async Task<IResult> ResyncAsync(Guid id, AppDbContext db, IClock clock, AuditLog audit, CancellationToken ct)
    {
        var source = await db.MailSources.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (source is null) return TypedResults.NotFound();
        source.SyncState = null;
        source.ConfigVersion++; // a pass that is running now must not write its old position back
        source.NextSyncAt = clock.UtcNow;
        audit.Record(AuditActions.MailSourceResynced, "mail_source", source.Id.ToString());
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(await ViewAsync(db, source, ct));
    }

    /// <summary>
    /// Checks for new mail now instead of at the next poll: the usual incremental pass from the stored position, so
    /// nothing already read is read again. A source waiting out a failure backoff is tried now too.
    /// </summary>
    private static async Task<IResult> SyncNowAsync(Guid id, AppDbContext db, IClock clock, CancellationToken ct)
    {
        var source = await db.MailSources.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (source is null) return TypedResults.NotFound();
        if (!source.Enabled) return Problem(StatusCodes.Status409Conflict, "source_disabled", "Enable the source first: a disabled source is never read.");
        source.NextSyncAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(await ViewAsync(db, source, ct));
    }

    private static async Task<IResult> ListMessagesAsync(Guid id, AppDbContext db, int? limit, CancellationToken ct)
    {
        if (!await db.MailSources.AnyAsync(s => s.Id == id, ct)) return TypedResults.NotFound();
        var take = Math.Clamp(limit ?? 50, 1, 200);
        var rows = await db.MailMessages.AsNoTracking().Where(m => m.SourceId == id)
            .OrderByDescending(m => m.ReceivedAt).ThenByDescending(m => m.Id).Take(take)
            .Select(m => new MailMessageRow(m.Id, m.ReceivedAt, m.FromAddress, m.FromName, m.Subject, m.JobId,
                db.Jobs.Where(j => j.Id == m.JobId).Select(j => j.Code).FirstOrDefault(), m.JobMatch, m.IsBacklog, m.AttachmentCount,
                m.DuplicateOfId))
            .ToListAsync(ct);
        return TypedResults.Ok(rows);
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private sealed record Stats(int Messages, DateTimeOffset? LastReceivedAt);

    private static async Task<Dictionary<Guid, Stats>> StatsAsync(AppDbContext db, List<Guid> ids, CancellationToken ct) =>
        (await db.MailMessages.AsNoTracking().Where(m => ids.Contains(m.SourceId))
            .GroupBy(m => m.SourceId)
            .Select(g => new { g.Key, Count = g.Count(), Last = g.Max(m => (DateTimeOffset?)m.ReceivedAt) })
            .ToListAsync(ct))
        .ToDictionary(x => x.Key, x => new Stats(x.Count, x.Last));

    private static async Task<MailSourceView> ViewAsync(AppDbContext db, MailSource s, CancellationToken ct) =>
        View(s, (await StatsAsync(db, [s.Id], ct)).GetValueOrDefault(s.Id));

    private static MailSourceView View(MailSource s, Stats? stats) => new(
        s.Id, s.Name, s.Kind, s.Address, s.Folder, s.Mode, s.Enabled, s.CanEnable, s.TenantId, s.ClientId, s.AuthMethod, s.CredentialSummary, s.BackfillBefore,
        s.LastSyncAt, s.LastSuccessAt, s.LastError, s.ConsecutiveFailures, s.NextSyncAt,
        s.TestStatus, s.TestMessage, s.TestRequestedAt, s.TestCompletedAt,
        stats?.Messages ?? 0, stats?.LastReceivedAt, s.CreatedAt, s.UpdatedAt,
        s.Kind == MailSourceKind.Imap ? new ImapView(s.ImapHost ?? "", s.ImapPort ?? 0, s.ImapSecurity ?? ImapSecurity.Tls, s.ImapUsername,
            s.ImapCertificatePin, s.ImapSeenCertificate) : null);

    // ---- IMAP (ADR 0022) ---------------------------------------------------------------------------

    private static string? Pin(string? value) =>
        Blank(value)?.Replace(":", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();

    private static string? Username(MailSource source, ImapSettingsRequest req) => Blank(req.Username) is { } u && !string.Equals(u, source.Address, StringComparison.OrdinalIgnoreCase) ? u : null;

    private static bool ImapServerChanged(MailSource source, ImapSettingsRequest req) =>
        !string.Equals(source.ImapHost, req.Host.Trim(), StringComparison.OrdinalIgnoreCase)
        || source.ImapPort != req.Port || source.ImapSecurity != req.Security
        || !string.Equals(source.ImapUsername, Username(source, req), StringComparison.Ordinal)
        || !string.Equals(source.ImapCertificatePin, Pin(req.CertificatePin), StringComparison.Ordinal);

    private static void ApplyImapServer(MailSource source, ImapSettingsRequest req)
    {
        source.ImapHost = req.Host.Trim().ToLowerInvariant();
        source.ImapPort = req.Port;
        source.ImapSecurity = req.Security;
        source.ImapUsername = Username(source, req);
        source.ImapCertificatePin = Pin(req.CertificatePin);
        source.ImapSeenCertificate = null;
        source.AuthMethod = MailAuthMethod.Password;
    }

    /// <summary>
    /// What the API can check without contacting the server (ADR 0003): ports, and private address literals. The Worker
    /// checks the resolved addresses again before every connection (<see cref="ImapEndpointGuard"/>).
    /// </summary>
    private static (string Field, string Message)? ImapServerError(ImapSettingsRequest req, TalentReservoirSettings settings)
    {
        var host = req.Host.Trim();
        if (settings.Imap.IsListed(host, req.Port)) return null;
        if (!ImapEndpointGuard.PublicPorts.Contains(req.Port))
            return ("imap.port", "Use port 993 (TLS) or 143 (STARTTLS). Other ports need the server owner to list this host with its port.");
        if (System.Net.IPAddress.TryParse(host, out var ip) && !ImapEndpointGuard.IsPublic(ip))
            return ("imap.host", "This is a private or internal address. The server owner must list it (TALENT_RESERVOIR_IMAP_PRIVATE_HOSTS).");
        if (!host.Contains('.', StringComparison.Ordinal) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            return ("imap.host", "This looks like an internal host name. The server owner must list it (TALENT_RESERVOIR_IMAP_PRIVATE_HOSTS).");
        return null;
    }

    private static SecretResult ImapSecret(ImapSettingsRequest req, bool required, DateTimeOffset now) =>
        NonEmpty(req.Password) is { } password
            ? new(new MailSecret { Password = password }, $"App password, saved {now:yyyy-MM-dd}", null)
            : required ? new(null, null, ("imap.password", "Enter the mailbox's app password.")) : new(null, null, null);

    private static Task<bool> NameTakenAsync(AppDbContext db, string name, Guid? except, CancellationToken ct)
    {
        var n = name.Trim();
        return db.MailSources.AnyAsync(s => s.Name == n && s.Id != except, ct);
    }

    private sealed record SecretResult(MailSecret? Value, string? Summary, (string Field, string Message)? Error, string? ClientId = null);

    /// <summary>
    /// The Gmail credential from the request (ADR 0019). A service account needs its JSON key; an OAuth client needs
    /// its ID and secret, and is connected afterwards. On update, everything empty with the same method keeps the
    /// stored credential (the API cannot decrypt it to merge, ADR 0003).
    /// </summary>
    private static SecretResult GmailSecret(GmailCredentialsRequest req, MailSource? existing, DateTimeOffset now)
    {
        var keep = existing is not null && existing.AuthMethod == req.Method;
        if (req.Method == MailAuthMethod.ServiceAccount)
        {
            if (Blank(req.ServiceAccountJson) is not { } json)
                return keep ? new(null, null, null) : new(null, null, ("gmail.serviceAccountJson", "Upload the service account's JSON key."));
            try
            {
                var key = GoogleKeyInspector.Read(json);
                return new(new MailSecret { PrivateKeyPem = key.PrivateKeyPem, PrivateKeyId = key.PrivateKeyId },
                    $"Service account key {key.PrivateKeyId[..Math.Min(8, key.PrivateKeyId.Length)]}…, saved {now:yyyy-MM-dd}", null, key.ClientEmail);
            }
            catch (MailSourceException e)
            {
                return new(null, null, ("gmail.serviceAccountJson", e.Message));
            }
        }
        var clientId = Blank(req.ClientId);
        var clientSecret = Blank(req.ClientSecret);
        if (clientSecret is null)
        {
            if (keep && (clientId is null || string.Equals(clientId, existing!.ClientId, StringComparison.Ordinal))) return new(null, null, null);
            return new(null, null, ("gmail.clientSecret", "Enter the OAuth client secret."));
        }
        if (clientId is null) return new(null, null, ("gmail.clientId", "Enter the OAuth client ID."));
        // A new client means a new consent: the stored refresh token belonged to the old one.
        return new(new MailSecret { ClientSecret = clientSecret }, "OAuth client saved; Google account not connected", null, clientId);
    }

    /// <summary>The new secret from the request (null Value: none given), checked and described for the UI.</summary>
    private static SecretResult Secret(GraphCredentialsRequest req, bool required, DateTimeOffset now)
    {
        var certificate = Blank(req.CertificatePfxBase64);
        var clientSecret = Blank(req.ClientSecret);
        if (certificate is not null && clientSecret is not null)
            return new(null, null, ("credentials", "Give either a certificate or a client secret, not both."));
        if (certificate is null && clientSecret is null)
            return required ? new(null, null, ("credentials.certificatePfxBase64", "A certificate (preferred) or a client secret is required.")) : new(null, null, null);
        if (clientSecret is not null)
            return new(new MailSecret { ClientSecret = clientSecret }, $"Client secret, saved {now:yyyy-MM-dd}", null);
        try
        {
            var password = Blank(req.CertificatePassword);
            var (thumbprint, notAfter) = CertificateInspector.Describe(certificate!, password);
            if (notAfter < now) return new(null, null, ("credentials.certificatePfxBase64", "The certificate has expired."));
            return new(new MailSecret { CertificatePfxBase64 = certificate, CertificatePassword = password },
                $"Certificate {thumbprint[..8]}…, expires {notAfter:yyyy-MM-dd}", null);
        }
        catch (MailSourceException e)
        {
            return new(null, null, ("credentials.certificatePfxBase64", e.Message));
        }
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>A password as typed: spaces at either end are part of it (review L9).</summary>
    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    // ---- contracts -------------------------------------------------------------------------------

    public sealed record MailSourceView(
        Guid Id, string Name, MailSourceKind Kind, string Address, string Folder, MailSourceMode Mode, bool Enabled, bool CanEnable,
        string? TenantId, string? ClientId, MailAuthMethod AuthMethod, string? CredentialSummary, DateTimeOffset? BackfillBefore,
        DateTimeOffset? LastSyncAt, DateTimeOffset? LastSuccessAt, string? LastError, int ConsecutiveFailures, DateTimeOffset? NextSyncAt,
        MailSourceTestStatus TestStatus, string? TestMessage, DateTimeOffset? TestRequestedAt, DateTimeOffset? TestCompletedAt,
        int MessageCount, DateTimeOffset? LastMessageAt, DateTimeOffset CreatedAt, DateTimeOffset? UpdatedAt, ImapView? Imap = null);

    /// <param name="Username">Null: the source's address signs in.</param>
    /// <param name="CertificatePin">SHA-256 (hex) of the one server certificate trusted for this source, or null (system trust).</param>
    /// <param name="SeenCertificate">SHA-256 of an untrusted certificate the last test met, offered to pin.</param>
    public sealed record ImapView(string Host, int Port, ImapSecurity Security, string? Username, string? CertificatePin, string? SeenCertificate);

    /// <param name="Username">Sign-in name when it is not the address (leave empty to use the address).</param>
    /// <param name="Password">Write-only (app) password. On update, leave it empty to keep the stored one.</param>
    /// <param name="CertificatePin">SHA-256 of a server certificate to trust instead of the system's trust (self-signed, internal CA).</param>
    public sealed record ImapSettingsRequest(string Host, int Port, ImapSecurity Security, string? Username, string? Password, string? CertificatePin)
    {
        public override string ToString() => $"ImapSettingsRequest {{ Host = {Host}, Port = {Port} }}";
    }

    public sealed record MailMessageRow(
        Guid Id, DateTimeOffset ReceivedAt, string? FromAddress, string? FromName, string? Subject, Guid? JobId, string? JobCode,
        JobMatch JobMatch, bool IsBacklog, int AttachmentCount, Guid? DuplicateOfId);

    /// <param name="ClientSecret">Write-only. On update, leave it and the certificate empty to keep the stored secret.</param>
    /// <param name="CertificatePfxBase64">Write-only: a PKCS#12 (.pfx) file with the private key, base64-encoded.</param>
    public sealed record GraphCredentialsRequest(string TenantId, string ClientId, string? ClientSecret, string? CertificatePfxBase64, string? CertificatePassword)
    {
        public override string ToString() => $"GraphCredentialsRequest {{ TenantId = {TenantId}, ClientId = {ClientId} }}";
    }

    /// <param name="Method">ServiceAccount (Google Workspace, domain-wide delegation) or OAuthConsent.</param>
    /// <param name="ServiceAccountJson">Write-only: the service account's JSON key file.</param>
    /// <param name="ClientId">OAuth consent: the "Desktop app" OAuth client ID.</param>
    /// <param name="ClientSecret">Write-only: the OAuth client secret.</param>
    public sealed record GmailCredentialsRequest(MailAuthMethod Method, string? ServiceAccountJson, string? ClientId, string? ClientSecret)
    {
        public override string ToString() => $"GmailCredentialsRequest {{ Method = {Method}, ClientId = {ClientId} }}";
    }

    /// <param name="Credentials">Microsoft 365 (Graph) sources.</param>
    /// <param name="Gmail">Gmail sources.</param>
    /// <param name="Imap">IMAP sources (ADR 0022).</param>
    public sealed record CreateMailSourceRequest(string Name, MailSourceKind Kind, string Address, string Folder, MailSourceMode Mode,
        GraphCredentialsRequest? Credentials, GmailCredentialsRequest? Gmail = null, ImapSettingsRequest? Imap = null);

    /// <param name="Credentials">Graph: null keeps the stored credentials. Changing them needs step-up.</param>
    /// <param name="Gmail">Gmail: null keeps the stored credential. Changing it needs step-up.</param>
    /// <param name="Imap">IMAP: the server settings (a changed server, password or trusted certificate needs step-up).</param>
    public sealed record UpdateMailSourceRequest(string Name, string Address, string Folder, MailSourceMode Mode,
        GraphCredentialsRequest? Credentials, GmailCredentialsRequest? Gmail = null, ImapSettingsRequest? Imap = null);

    /// <param name="Url">Open this in the browser and sign in with the mailbox's Google account.</param>
    /// <param name="RedirectUri">Where Google sends the browser afterwards; paste that whole address back.</param>
    public sealed record GoogleConnectStart(string Url, string RedirectUri);

    /// <param name="ReturnUrl">The whole address the browser landed on after the consent.</param>
    public sealed record GoogleCompleteRequest(string ReturnUrl)
    {
        public override string ToString() => "GoogleCompleteRequest { *** }";
    }

    // ---- validation ------------------------------------------------------------------------------

    [GeneratedRegex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex GuidPattern();

    [GeneratedRegex(@"^(?=.{1,253}$)[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}[A-Za-z0-9])?)+$")]
    private static partial Regex DomainPattern();

    [GeneratedRegex(@"^[A-Za-z0-9+/]+={0,2}$")]
    private static partial Regex Base64Pattern();

    private static bool NoControlChars(string? s) => s is null || !s.Any(char.IsControl);

    public sealed class GraphCredentialsValidator : AbstractValidator<GraphCredentialsRequest>
    {
        public GraphCredentialsValidator()
        {
            RuleFor(x => x.TenantId).NotEmpty().Must(t => GuidPattern().IsMatch(t.Trim()) || DomainPattern().IsMatch(t.Trim()))
                .WithMessage("Enter the directory (tenant) ID or the tenant's domain name.");
            RuleFor(x => x.ClientId).NotEmpty().Must(c => GuidPattern().IsMatch(c.Trim())).WithMessage("Enter the application (client) ID.");
            RuleFor(x => x.ClientSecret).MaximumLength(1024).Must(NoControlChars).WithMessage("The client secret contains invalid characters.");
            RuleFor(x => x.CertificatePfxBase64).MaximumLength(64 * 1024)
                .Must(c => string.IsNullOrWhiteSpace(c) || Base64Pattern().IsMatch(c.Trim())).WithMessage("The certificate must be a base64-encoded .pfx file.");
            RuleFor(x => x.CertificatePassword).MaximumLength(256);
        }
    }

    private static void Common<T>(AbstractValidator<T> v, Func<T, string> name, Func<T, string> address, Func<T, string> folder, Func<T, MailSourceMode> mode)
    {
        v.RuleFor(x => name(x)).NotEmpty().MaximumLength(MailSource.MaxNameLength).Must(NoControlChars).OverridePropertyName("name");
        v.RuleFor(x => address(x)).NotEmpty().ValidEmail().OverridePropertyName("address");
        v.RuleFor(x => folder(x)).NotEmpty().MaximumLength(MailSource.MaxFolderLength).Must(NoControlChars).OverridePropertyName("folder");
        v.RuleFor(x => mode(x)).IsInEnum().OverridePropertyName("mode");
    }

    public sealed class CreateMailSourceValidator : AbstractValidator<CreateMailSourceRequest>
    {
        public CreateMailSourceValidator()
        {
            Common(this, x => x.Name, x => x.Address, x => x.Folder, x => x.Mode);
            RuleFor(x => x.Kind).IsInEnum();
            RuleFor(x => x.Imap).NotNull().SetValidator(new ImapSettingsValidator()!).When(x => x.Kind == MailSourceKind.Imap);
            RuleFor(x => x.Credentials).NotNull().SetValidator(new GraphCredentialsValidator()!).When(x => x.Kind == MailSourceKind.Graph);
            RuleFor(x => x.Gmail).NotNull().SetValidator(new GmailCredentialsValidator()!).When(x => x.Kind == MailSourceKind.Gmail);
        }
    }

    public sealed class UpdateMailSourceValidator : AbstractValidator<UpdateMailSourceRequest>
    {
        public UpdateMailSourceValidator()
        {
            Common(this, x => x.Name, x => x.Address, x => x.Folder, x => x.Mode);
            RuleFor(x => x.Credentials).SetValidator(new GraphCredentialsValidator()!).When(x => x.Credentials is not null);
            RuleFor(x => x.Gmail).SetValidator(new GmailCredentialsValidator()!).When(x => x.Gmail is not null);
            RuleFor(x => x.Imap).SetValidator(new ImapSettingsValidator()!).When(x => x.Imap is not null);
        }
    }

    [GeneratedRegex(@"^(?=.{1,253}$)[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}[A-Za-z0-9])?)*$")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"^[0-9A-Fa-f]{64}$")]
    private static partial Regex Sha256Hex();

    public sealed class ImapSettingsValidator : AbstractValidator<ImapSettingsRequest>
    {
        public ImapSettingsValidator()
        {
            RuleFor(x => x.Host).NotEmpty().MaximumLength(MailSource.MaxHostLength)
                .Must(h => HostPattern().IsMatch(h.Trim()) || System.Net.IPAddress.TryParse(h.Trim(), out _))
                .WithMessage("Enter the server's host name, for example imap.example.com.");
            RuleFor(x => x.Port).InclusiveBetween(1, 65535);
            RuleFor(x => x.Security).IsInEnum();
            RuleFor(x => x.Username).MaximumLength(MailSource.MaxUsernameLength).Must(NoControlChars).WithMessage("The user name contains invalid characters.");
            RuleFor(x => x.Password).MaximumLength(1024).Must(NoControlChars).WithMessage("The password contains invalid characters.");
            RuleFor(x => x.CertificatePin).Must(p => Pin(p) is null || Sha256Hex().IsMatch(Pin(p)!))
                .WithMessage("Paste the certificate's SHA-256 fingerprint (64 hexadecimal characters, colons allowed).");
        }
    }

    public sealed class GmailCredentialsValidator : AbstractValidator<GmailCredentialsRequest>
    {
        public GmailCredentialsValidator()
        {
            RuleFor(x => x.Method).Must(m => m is MailAuthMethod.ServiceAccount or MailAuthMethod.OAuthConsent)
                .WithMessage("Choose a service account or Google consent.");
            RuleFor(x => x.ServiceAccountJson).MaximumLength(GoogleKeyInspector.MaxJsonLength);
            RuleFor(x => x.ClientId).MaximumLength(255).Must(c => string.IsNullOrWhiteSpace(c) || GoogleClientId().IsMatch(c.Trim()))
                .WithMessage("Enter the OAuth client ID (it ends with .apps.googleusercontent.com).");
            RuleFor(x => x.ClientSecret).MaximumLength(256).Must(NoControlChars).WithMessage("The client secret contains invalid characters.");
        }
    }

    public sealed class GoogleCompleteValidator : AbstractValidator<GoogleCompleteRequest>
    {
        public GoogleCompleteValidator() => RuleFor(x => x.ReturnUrl).NotEmpty().MaximumLength(4096).Must(NoControlChars);
    }

    [GeneratedRegex(@"^[0-9]{6,20}-[a-z0-9]{10,64}\.apps\.googleusercontent\.com$")]
    private static partial Regex GoogleClientId();
}
