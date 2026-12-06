using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// A real IMAP server (GreenMail, Apache-2.0) for the Phase 13 tests (ADR 0022). It serves IMAPS with a self-signed
/// certificate, as Proton Mail Bridge does. Messages are put in with APPEND by this test helper only: the product
/// code never writes to a mailbox (rule 6). All mail is synthetic (rule 8).
/// </summary>
public sealed class GreenMailFixture : IAsyncLifetime
{
    private const string Image = "greenmail/standalone:2.1.5@sha256:8a2024725c7b1ce8f720644bccb6f237781992a8cbf283023446eb7d29326ad0";
    public const string Login = "cv";
    public const string Address = "cv@example.test";
    public const string Password = "Synthetic-Pass-42";

    private IContainer? _container;
    public const string Host = "127.0.0.1";
    public int ImapsPort { get; private set; }
    public int ImapPort { get; private set; }

    public async Task InitializeAsync()
    {
        _container = new ContainerBuilder(Image)
            .WithEnvironment("GREENMAIL_OPTS",
                $"-Dgreenmail.setup.test.all -Dgreenmail.hostname=0.0.0.0 -Dgreenmail.users={Login}:{Password}@example.test")
            .WithPortBinding(3993, true)
            .WithPortBinding(3143, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(3993))
            .Build();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await _container.StartAsync(cts.Token);
        ImapsPort = _container.GetMappedPublicPort(3993);
        ImapPort = _container.GetMappedPublicPort(3143);
        // The port opens before the IMAP service is ready: wait for a login.
        for (var i = 0; ; i++)
        {
            try
            {
                using var c = await ConnectAsync();
                break;
            }
            catch (Exception) when (i < 60)
            {
                await Task.Delay(500);
            }
        }
    }

    public async Task DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }

    /// <summary>A test-side client (it trusts GreenMail's self-signed certificate; the product code never does unless pinned).</summary>
    public async Task<ImapClient> ConnectAsync()
    {
#pragma warning disable CA5359 // test helper only: GreenMail's throwaway self-signed certificate
        var c = new ImapClient { ServerCertificateValidationCallback = (_, _, _, _) => true };
#pragma warning restore CA5359
        await c.ConnectAsync(Host, ImapsPort, SecureSocketOptions.SslOnConnect);
        await c.AuthenticateAsync(Login, Password);
        return c;
    }

    public static async Task<IMailFolder> FolderAsync(ImapClient c, string name)
    {
        if (string.Equals(name, "INBOX", StringComparison.OrdinalIgnoreCase)) return c.Inbox;
        var root = c.GetFolder(c.PersonalNamespaces[0]);
        try
        {
            return (await root.GetSubfolderAsync(name))!;
        }
        catch (FolderNotFoundException)
        {
            return (await root.CreateAsync(name, isMessageFolder: true))!;
        }
    }

    public sealed record File(string Name, string ContentType, byte[] Bytes);

    /// <summary>Adds an unread synthetic message; returns its Message-ID (with brackets).</summary>
    public async Task<string> AppendAsync(string folder, string subject, DateTimeOffset received, string body = "Please find my CV attached",
        File[]? files = null, File[]? nested = null, string? messageId = null, string from = "applicant@example.test")
    {
        var message = Build(subject, received, body, files, nested, messageId, from);
        using var c = await ConnectAsync();
        var f = await FolderAsync(c, folder);
        await f.AppendAsync(message, MessageFlags.None, received);
        return "<" + message.MessageId + ">";
    }

    public static MimeMessage Build(string subject, DateTimeOffset date, string body, File[]? files, File[]? nested, string? messageId, string from)
    {
        var message = new MimeMessage { Subject = subject, Date = date, MessageId = messageId ?? MimeKit.Utils.MimeUtils.GenerateMessageId("mail.example.test") };
        message.From.Add(new MailboxAddress("Sample Applicant", from));
        message.To.Add(new MailboxAddress("CVs", Address));
        var builder = new BodyBuilder { TextBody = body };
        foreach (var f in files ?? []) builder.Attachments.Add(f.Name, f.Bytes, ContentType.Parse(f.ContentType));
        if (nested is { Length: > 0 })
        {
            var inner = Build("Fwd inner", date, "inner", nested, null, null, from);
            builder.Attachments.Add(new MessagePart { Message = inner, ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = "forwarded.eml" } });
        }
        message.Body = builder.ToMessageBody();
        return message;
    }

    /// <summary>Flags of every message in the folder, read with EXAMINE.</summary>
    public async Task<Dictionary<uint, MessageFlags>> FlagsAsync(string folder)
    {
        using var c = await ConnectAsync();
        var f = await FolderAsync(c, folder);
        await f.OpenAsync(FolderAccess.ReadOnly);
        var all = await f.FetchAsync(0, -1, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags));
        return all.ToDictionary(s => s.UniqueId.Id, s => s.Flags ?? MessageFlags.None);
    }

    /// <summary>Deletes and re-creates a folder with the same messages: the server gives it a new UIDVALIDITY.</summary>
    public async Task RenumberAsync(string folder)
    {
        var messages = new List<(MimeMessage, DateTimeOffset)>();
        using (var c = await ConnectAsync())
        {
            var f = await FolderAsync(c, folder);
            await f.OpenAsync(FolderAccess.ReadOnly);
            foreach (var s in await f.FetchAsync(0, -1, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.InternalDate)))
                messages.Add((await f.GetMessageAsync(s.UniqueId), s.InternalDate ?? DateTimeOffset.UtcNow));
        }
        using (var c = await ConnectAsync()) // GreenMail drops the connection on DELETE: move the old folder aside instead
        {
            var old = await FolderAsync(c, folder);
            await old.RenameAsync(old.ParentFolder!, folder + "-old");
        }
        using (var c = await ConnectAsync())
        {
            var again = await FolderAsync(c, folder);
            foreach (var (m, date) in messages) await again.AppendAsync(m, MessageFlags.None, date);
        }
    }
}
