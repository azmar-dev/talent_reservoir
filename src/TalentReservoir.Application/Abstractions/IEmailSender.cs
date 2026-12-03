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
public sealed class EmailSendException(string message, Exception? inner = null) : Exception(message, inner);
