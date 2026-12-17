using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Messaging;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>Which sender an org's system email goes through (ADR 0029).</summary>
public interface IEmailSenderResolver
{
    /// <exception cref="EmailSendException">The org's saved settings cannot be used (e.g. the secret no longer decrypts).</exception>
    Task<IEmailSender> ForOrgAsync(Guid? orgId, CancellationToken ct);
}

/// <summary>One sender for every org (tests, and the CLI-less fallback).</summary>
public sealed class FixedEmailSenderResolver(IEmailSender sender) : IEmailSenderResolver
{
    public Task<IEmailSender> ForOrgAsync(Guid? orgId, CancellationToken ct) => Task.FromResult(sender);
}

/// <summary>
/// Worker only. Builds each org's sender from its row on Admin → System email, under that org's tenant (rule 14), and
/// decrypts the secret here, never in the API (ADR 0003). An org without its own settings uses the server default.
/// Senders are cached per org until the row changes, so a Graph token is reused between passes.
/// </summary>
public sealed class OrgEmailSenders(
    IServiceScopeFactory scopes, IEmailSender serverDefault, EmailSettingsSecrets secrets, IHttpClientFactory http,
    TimeProvider time, TalentReservoirSettings settings, IHostEnvironment env) : IEmailSenderResolver
{
    private readonly ConcurrentDictionary<Guid, (DateTimeOffset Stamp, IEmailSender Sender)> _cache = new();
    private static readonly IEmailSender Disabled = new DisabledEmailSender();

    public IEmailSender ServerDefault => serverDefault;

    public async Task<IEmailSender> ForOrgAsync(Guid? orgId, CancellationToken ct)
    {
        if (settings.EmailSendingDisabled) return Disabled; // the server owner's off switch wins over the database
        if (orgId is not { } org) return serverDefault;
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(org);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.EmailSettings.AsNoTracking().SingleOrDefaultAsync(ct);
        if (row is null || row.Transport == EmailTransport.ServerDefault)
        {
            _cache.TryRemove(org, out _);
            return serverDefault;
        }
        if (_cache.TryGetValue(org, out var hit) && hit.Stamp == row.UpdatedAt) return hit.Sender;
        var sender = Build(row);
        _cache[org] = (row.UpdatedAt, sender);
        return sender;
    }

    /// <summary>A sender for these settings. The API validated them; this re-checks what matters for safety.</summary>
    public IEmailSender Build(EmailSettings row)
    {
        var secret = row.SecretEncrypted is { Length: > 0 } cipher ? secrets.Unprotect(row.OrgId, row.Id, cipher) : null;
        switch (row.Transport)
        {
            case EmailTransport.Graph:
                if (row.GraphTenantId is not { Length: > 0 } tenant || row.GraphClientId is not { Length: > 0 } client
                    || row.FromAddress is not { Length: > 0 } sender || secret is null)
                    throw new EmailSendException("Microsoft 365 settings are incomplete. Complete them on Admin → System email.");
                return new GraphEmailSender(new GraphMailSettings(tenant, client, secret, sender),
                    http.CreateClient(nameof(GraphEmailSender)), time, settings.GraphApiUrl, settings.GraphLoginUrl);
            case EmailTransport.Smtp:
                if (row.SmtpHost is not { Length: > 0 } host || row.SmtpPort is not { } port || row.FromAddress is not { Length: > 0 } from)
                    throw new EmailSendException("SMTP settings are incomplete. Complete them on Admin → System email.");
                if (row.SmtpSecurity == SmtpSecurity.None && !env.IsDevelopment() && !env.IsEnvironment("Testing"))
                    throw new EmailSendException("SMTP without TLS is allowed in development only.");
                return new SmtpEmailSender(new SmtpSettings(host, port, row.SmtpSecurity.ToString(), row.SmtpUsername, secret, from),
                    settings.SmtpPrivateHosts);
            default:
                return serverDefault;
        }
    }
}

/// <summary>Stands in for an org whose settings cannot be used: every send fails with the reason (no addresses in it).</summary>
internal sealed class BrokenEmailSender(string reason) : IEmailSender
{
    public string Transport => "broken";
    public Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken) => throw new EmailSendException(reason, serverDown: true);
}
