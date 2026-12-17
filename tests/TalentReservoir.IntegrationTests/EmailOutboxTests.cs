using Microsoft.Extensions.Logging.Abstractions;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Messaging;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Time;
using Microsoft.EntityFrameworkCore;

namespace TalentReservoir.IntegrationTests;

[Collection(PostgresGroup.Name)]
public sealed class EmailOutboxTests(PostgresFixture pg)
{
    private sealed class ThrowingSender(string poisonTo) : IEmailSender
    {
        public List<string> Sent { get; } = [];
        public string Transport => "smtp";
        public Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken)
        {
            if (email.To == poisonTo) throw new FormatException("unexpected parser failure");
            Sent.Add(email.To);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task An_unexpected_failure_counts_as_an_attempt_and_does_not_block_or_resend_the_rest()
    {
        var poison = $"poison-{Guid.NewGuid():N}@example.test";
        var good = $"good-{Guid.NewGuid():N}@example.test";
        var poisonId = await EnqueueAsync(poison);
        var goodId = await EnqueueAsync(good);
        var sender = new ThrowingSender(poison);
        for (var i = 0; i < 2; i++)
        {
            await using var db = PostgresFixture.CreateContext(pg.AppConnectionString);
            await new OutboxEmailDispatcher(db, new FixedEmailSenderResolver(sender), new SystemClock(TimeProvider.System), NullLogger<OutboxEmailDispatcher>.Instance).DispatchDueAsync(default);
        }
        Assert.Single(sender.Sent, to => to == good); // sent once, not again
        Assert.Equal(SystemEmailStatus.Sent, (await LoadAsync(goodId)).Status);
        var bad = await LoadAsync(poisonId);
        Assert.Equal(1, bad.Attempts);
        Assert.Equal("FormatException", bad.LastError);
    }

    [Fact]
    public async Task Unsent_messages_older_than_a_day_lose_their_bodies()
    {
        var to = $"old-{Guid.NewGuid():N}@example.test";
        var id = await EnqueueAsync(to);
        await using (var db = PostgresFixture.CreateContext(pg.AppConnectionString))
        {
            await db.SystemEmails.Where(e => e.Id == id).ExecuteUpdateAsync(u => u.SetProperty(e => e.CreatedAt, DateTimeOffset.UtcNow.AddHours(-25)));
            await new OutboxEmailDispatcher(db, new FixedEmailSenderResolver(new DisabledEmailSender()), new SystemClock(TimeProvider.System), NullLogger<OutboxEmailDispatcher>.Instance).DispatchDueAsync(default);
        }
        var row = await LoadAsync(id);
        Assert.Equal(SystemEmailStatus.Failed, row.Status);
        Assert.Null(row.TextBody);
        Assert.Null(row.HtmlBody);
    }

    private sealed class DownSender : IEmailSender
    {
        public int Attempts { get; private set; }
        public string Transport => "smtp";
        public Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken)
        {
            Attempts++;
            throw new EmailSendException("The SMTP server did not answer.", serverDown: true);
        }
    }

    [Fact]
    public async Task When_the_server_is_down_the_rest_of_the_pass_does_not_try_it_again()
    {
        var first = await EnqueueAsync($"down1-{Guid.NewGuid():N}@example.test");
        var second = await EnqueueAsync($"down2-{Guid.NewGuid():N}@example.test");
        var sender = new DownSender();
        await using (var db = PostgresFixture.CreateContext(pg.AppConnectionString))
            await new OutboxEmailDispatcher(db, new FixedEmailSenderResolver(sender), new SystemClock(TimeProvider.System),
                NullLogger<OutboxEmailDispatcher>.Instance).DispatchDueAsync(default);
        Assert.Equal(1, sender.Attempts);
        var rows = new[] { await LoadAsync(first), await LoadAsync(second) };
        Assert.True(rows.Sum(r => r.Attempts) <= 1); // after the first failure, the rest wait without using up an attempt
        Assert.All(rows, r => Assert.Equal(SystemEmailStatus.Pending, r.Status));
    }

    [Fact]
    public async Task Without_a_configured_transport_messages_wait_without_using_up_attempts()
    {
        var to = $"wait-{Guid.NewGuid():N}@example.test";
        var id = await EnqueueAsync(to);
        await using (var db = PostgresFixture.CreateContext(pg.AppConnectionString))
            await new OutboxEmailDispatcher(db, new FixedEmailSenderResolver(new DisabledEmailSender()), new SystemClock(TimeProvider.System),
                NullLogger<OutboxEmailDispatcher>.Instance).DispatchDueAsync(default);
        var row = await LoadAsync(id);
        Assert.Equal(SystemEmailStatus.Pending, row.Status);
        Assert.Equal(0, row.Attempts);
        Assert.NotNull(row.TextBody);
        Assert.True(row.NextAttemptAt > DateTimeOffset.UtcNow.AddSeconds(30));
    }

    private sealed class FakeSender(Func<OutgoingEmail, bool> succeed) : IEmailSender
    {
        public List<OutgoingEmail> Sent { get; } = [];
        public string Transport => "smtp";
        public Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken)
        {
            if (!succeed(email)) throw new EmailSendException("SMTP SmtpCommandException (550)");
            Sent.Add(email);
            return Task.CompletedTask;
        }
    }

    private async Task<Guid> EnqueueAsync(string to)
    {
        await using var db = PostgresFixture.CreateContext(pg.AppConnectionString);
        var id = Guid.CreateVersion7();
        db.SystemEmails.Add(new SystemEmail
        {
            Id = id, Kind = "test", ToAddress = to, Subject = "s", TextBody = "secret link", HtmlBody = "<p>secret link</p>",
            CreatedAt = DateTimeOffset.UtcNow, NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1),
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<SystemEmail> LoadAsync(Guid id)
    {
        await using var db = PostgresFixture.CreateContext(pg.AppConnectionString);
        return await db.SystemEmails.AsNoTracking().SingleAsync(e => e.Id == id);
    }

    [Fact]
    public async Task Sent_messages_are_marked_sent_with_bodies_cleared_and_never_resent()
    {
        var to = $"ok-{Guid.NewGuid():N}@example.test";
        var id = await EnqueueAsync(to);
        var sender = new FakeSender(_ => true);
        await using (var db = PostgresFixture.CreateContext(pg.AppConnectionString))
            await new OutboxEmailDispatcher(db, new FixedEmailSenderResolver(sender), new SystemClock(TimeProvider.System), NullLogger<OutboxEmailDispatcher>.Instance).DispatchDueAsync(default);
        await using (var db = PostgresFixture.CreateContext(pg.AppConnectionString))
            await new OutboxEmailDispatcher(db, new FixedEmailSenderResolver(sender), new SystemClock(TimeProvider.System), NullLogger<OutboxEmailDispatcher>.Instance).DispatchDueAsync(default);

        Assert.Single(sender.Sent, e => e.To == to);
        var row = await LoadAsync(id);
        Assert.Equal(SystemEmailStatus.Sent, row.Status);
        Assert.Null(row.TextBody);
        Assert.Null(row.HtmlBody);
    }

    [Fact]
    public async Task Failures_back_off_then_give_up_and_clear_the_body()
    {
        var to = $"fail-{Guid.NewGuid():N}@example.test";
        var id = await EnqueueAsync(to);
        var sender = new FakeSender(e => e.To != to);
        await using (var db = PostgresFixture.CreateContext(pg.AppConnectionString))
            await new OutboxEmailDispatcher(db, new FixedEmailSenderResolver(sender), new SystemClock(TimeProvider.System), NullLogger<OutboxEmailDispatcher>.Instance).DispatchDueAsync(default);
        var row = await LoadAsync(id);
        Assert.Equal(SystemEmailStatus.Pending, row.Status);
        Assert.Equal(1, row.Attempts);
        Assert.True(row.NextAttemptAt > DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.DoesNotContain(to, row.LastError!, StringComparison.Ordinal);

        await using (var db = PostgresFixture.CreateContext(pg.AppConnectionString))
        {
            await db.SystemEmails.Where(e => e.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(e => e.Attempts, SystemEmail.MaxAttempts - 1)
                .SetProperty(e => e.NextAttemptAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
            await new OutboxEmailDispatcher(db, new FixedEmailSenderResolver(sender), new SystemClock(TimeProvider.System), NullLogger<OutboxEmailDispatcher>.Instance).DispatchDueAsync(default);
        }
        row = await LoadAsync(id);
        Assert.Equal(SystemEmailStatus.Failed, row.Status);
        Assert.Null(row.TextBody);
    }
}
