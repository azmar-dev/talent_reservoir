using TalentReservoir.Application.Abstractions;

namespace TalentReservoir.Infrastructure.Ids;

/// <summary>UUIDv7 (RFC 9562) from the injected clock, so ids sort by creation time.</summary>
public sealed class UuidV7Generator(IClock clock) : IIdGenerator
{
    public Guid NewId() => Guid.CreateVersion7(clock.UtcNow);
}
