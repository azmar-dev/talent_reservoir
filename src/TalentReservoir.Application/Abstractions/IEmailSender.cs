namespace TalentReservoir.Application.Abstractions;

/// <summary>Sends one system email (doc 06 §1). Implemented by Graph sendMail and SMTP; used by the Worker only.</summary>
public interface IEmailSender
{
    /// <summary>"smtp", "graph" or "none".</summary>
    string Transport { get; }

    Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken);
}

public sealed record OutgoingEmail(string To, string Subject, string TextBody, string? HtmlBody);

/// <summary>A failure worth retrying later (network, 4xx/5xx from the server). Message holds no addresses.</summary>
/// <param name="serverDown">The server itself failed (unreachable, TLS, sign-in, timeout), not this one message: the
/// outbox stops trying the same server for that org's other messages in this pass.</param>
public sealed class EmailSendException(string message, Exception? inner = null, bool serverDown = false) : Exception(message, inner)
{
    public bool ServerDown { get; } = serverDown;
}
