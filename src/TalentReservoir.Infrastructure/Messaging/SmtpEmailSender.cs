using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>SMTP with STARTTLS (or implicit TLS). "None" (no TLS) is refused outside Development.</summary>
public sealed class SmtpEmailSender(SmtpSettings settings) : IEmailSender
{
    public string Transport => "smtp";

    public async Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(settings.From));
        message.To.Add(MailboxAddress.Parse(email.To));
        message.Subject = email.Subject;
        var body = new BodyBuilder { TextBody = email.TextBody, HtmlBody = email.HtmlBody };
        message.Body = body.ToMessageBody();

        var security = settings.Security.ToUpperInvariant() switch
        {
            "SSLONCONNECT" => SecureSocketOptions.SslOnConnect,
            "NONE" => SecureSocketOptions.None,
            _ => SecureSocketOptions.StartTls,
        };
        using var client = new SmtpClient { Timeout = 30_000 };
        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, security, cancellationToken);
            if (settings.User is not null)
                await client.AuthenticateAsync(settings.User, settings.Password ?? "", cancellationToken);
            await client.SendAsync(new MailKit.SendRequest(message), cancellationToken);
            await client.DisconnectAsync(true, cancellationToken);
        }
        catch (Exception e) when (e is SmtpCommandException or SmtpProtocolException or IOException
                                      or System.Net.Sockets.SocketException or AuthenticationException or SslHandshakeException)
        {
            // Server replies can echo the recipient address: keep only the type and status code.
            var code = e is SmtpCommandException c ? $" ({(int)c.StatusCode})" : "";
            throw new EmailSendException($"SMTP {e.GetType().Name}{code}", e);
        }
    }
}
