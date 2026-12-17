using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>
/// SMTP with STARTTLS (or implicit TLS). "None" (no TLS) is refused outside Development. With <paramref name="guard"/>
/// (a host an admin typed in, ADR 0029) the host is checked by <see cref="SmtpEndpointGuard"/> and the connection goes to
/// the checked address; without it (the server's own default from .env) the host is trusted.
/// </summary>
public sealed class SmtpEmailSender(SmtpSettings settings, IReadOnlyList<Mail.ImapPrivateHost>? guard = null) : IEmailSender
{
    public string Transport => "smtp";

    public async Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken)
    {
        var security = settings.Security.ToUpperInvariant() switch
        {
            "SSLONCONNECT" => SecureSocketOptions.SslOnConnect,
            "NONE" => SecureSocketOptions.None,
            _ => SecureSocketOptions.StartTls,
        };
        // As the IMAP source (ADR 0022): revocation hosts are outside the egress allow-list.
        using var client = new SmtpClient { Timeout = 30_000, CheckCertificateRevocation = false };
        try
        {
            var message = new MimeMessage();
            message.From.Add(MailboxAddress.Parse(settings.From));
            message.To.Add(MailboxAddress.Parse(email.To));
            message.Subject = email.Subject;
            var body = new BodyBuilder { TextBody = email.TextBody, HtmlBody = email.HtmlBody };
            message.Body = body.ToMessageBody();

            if (guard is null)
                await client.ConnectAsync(settings.Host, settings.Port, security, cancellationToken);
            else
            {
                var socket = await SmtpEndpointGuard.ConnectAsync(guard, settings.Host, settings.Port, cancellationToken);
                await client.ConnectAsync(socket, settings.Host, settings.Port, security, cancellationToken);
            }
            if (security != SecureSocketOptions.None && !client.IsSecure)
                throw new EmailSendException("The SMTP connection is not encrypted.", serverDown: true);
            if (settings.User is not null)
            {
                // A password only (review L3): never offer it as an OAuth token or NTLM.
                client.AuthenticationMechanisms.Remove("XOAUTH2");
                client.AuthenticationMechanisms.Remove("OAUTHBEARER");
                client.AuthenticationMechanisms.Remove("NTLM");
                await client.AuthenticateAsync(settings.User, settings.Password ?? "", cancellationToken);
            }
            await client.SendAsync(new MailKit.SendRequest(message), cancellationToken);
            await client.DisconnectAsync(true, cancellationToken);
        }
        catch (Exception e) when (e is SmtpCommandException or SmtpProtocolException or IOException
                                      or System.Net.Sockets.SocketException or AuthenticationException or SslHandshakeException
                                      or NotSupportedException or ParseException)
        {
            // Server replies can echo the recipient address: keep only the type and status code.
            var code = e is SmtpCommandException c ? $" ({(int)c.StatusCode})" : "";
            var hint = e switch
            {
                AuthenticationException => ": the server refused the user name or password",
                SslHandshakeException => ": the TLS handshake failed (check the security setting and port)",
                NotSupportedException => ": the server does not offer STARTTLS (check the security setting and port)",
                ParseException => ": an address could not be read (check the From address)",
                System.Net.Sockets.SocketException or IOException => ": the server could not be reached",
                _ => "",
            };
            var serverDown = e is not (SmtpCommandException or ParseException); // a refused recipient is about one message only
            throw new EmailSendException($"SMTP {e.GetType().Name}{code}{hint}", e, serverDown);
        }
    }
}
