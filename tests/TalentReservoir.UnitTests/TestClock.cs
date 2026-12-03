using TalentReservoir.Application.Abstractions;

namespace TalentReservoir.UnitTests;

internal sealed class TestClock(DateTimeOffset start) : IClock
{
    public DateTimeOffset UtcNow { get; private set; } = start;
    public void Advance(TimeSpan by) => UtcNow += by;
}
