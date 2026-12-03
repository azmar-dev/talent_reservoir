using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>Server-side sessions (doc 06 §4). All session access goes through here (ADR 0006).</summary>
public sealed class SessionService(AppDbContext db, IClock clock, IIdGenerator ids)
{
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ManualLockThreshold = TimeSpan.FromDays(1);

    public async Task<UserSession> CreateAsync(AppUser user, string? ip, string? userAgent, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var session = new UserSession
        {
            Id = ids.NewId(),
            OrgId = user.OrgId,
            UserId = user.Id,
            CreatedAt = now,
            LastSeenAt = now,
            Ip = Truncate(ip, 64),
            UserAgent = Truncate(userAgent, 300),
        };
        db.UserSessions.Add(session);
        await db.SaveChangesAsync(ct);
        return session;
    }

    public Task<UserSession?> FindAsync(Guid sessionId, CancellationToken ct = default) =>
        db.UserSessions.SingleOrDefaultAsync(s => s.Id == sessionId, ct);

    /// <summary>Returns the session if it is still usable for <paramref name="userId"/>, updating last-seen at most once a minute.</summary>
    public async Task<UserSession?> ValidateAsync(Guid sessionId, Guid userId, CancellationToken ct = default)
    {
        var session = await FindAsync(sessionId, ct);
        var now = clock.UtcNow;
        if (session is null || session.UserId != userId || !session.IsActiveAt(now))
            return null;
        // Deactivated or locked "until an administrator unlocks" (lock link): no session survives.
        // A temporary lockout from failed attempts does not end live sessions (that would let anyone
        // sign a user out by guessing passwords).
        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new { u.IsActive, u.LockoutEnd }).SingleOrDefaultAsync(ct);
        if (user is null || !user.IsActive || user.LockoutEnd > now + ManualLockThreshold)
            return null;
        if (now - session.LastSeenAt > TouchInterval)
        {
            session.LastSeenAt = now;
            await db.SaveChangesAsync(ct);
        }
        return session;
    }

    public async Task<IReadOnlyList<UserSession>> ListActiveAsync(Guid userId, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var sessions = await db.UserSessions.Where(s => s.UserId == userId && s.RevokedAt == null)
            .OrderByDescending(s => s.LastSeenAt).ToListAsync(ct);
        return sessions.Where(s => s.IsActiveAt(now)).ToList();
    }

    public async Task<bool> RevokeAsync(Guid userId, Guid sessionId, string reason, CancellationToken ct = default)
    {
        var session = await db.UserSessions.SingleOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId, ct);
        if (session is null || session.RevokedAt is not null) return false;
        session.Revoke(clock.UtcNow, reason);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Revokes every active session of the user except <paramref name="keep"/>. Returns how many.</summary>
    public async Task<int> RevokeAllAsync(Guid userId, Guid? keep, string reason, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var sessions = await db.UserSessions.Where(s => s.UserId == userId && s.RevokedAt == null && s.Id != keep).ToListAsync(ct);
        foreach (var s in sessions) s.Revoke(now, reason);
        await db.SaveChangesAsync(ct);
        return sessions.Count;
    }

    public async Task MarkSteppedUpAsync(Guid sessionId, CancellationToken ct = default)
    {
        var session = await db.UserSessions.SingleAsync(s => s.Id == sessionId, ct);
        session.StepUpAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
