using TalentReservoir.Infrastructure.Ids;

namespace TalentReservoir.UnitTests;

public class UuidV7GeneratorTests
{
    [Fact]
    public void Generates_version_7_rfc_variant_ids()
    {
        var gen = new UuidV7Generator(new TestClock(DateTimeOffset.UtcNow));
        var id = gen.NewId();
        Assert.Equal(7, id.Version);
        Assert.Equal(0b10, id.ToByteArray(bigEndian: true)[8] >> 6); // RFC 9562 variant
    }

    [Fact]
    public void Ids_sort_by_creation_time()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var gen = new UuidV7Generator(clock);
        var ids = new List<Guid>();
        for (var i = 0; i < 50; i++)
        {
            ids.Add(gen.NewId());
            clock.Advance(TimeSpan.FromMilliseconds(1));
        }
        var sorted = ids.OrderBy(g => g.ToString("N"), StringComparer.Ordinal).ToList();
        Assert.Equal(ids, sorted);
    }

    [Fact]
    public void Embeds_the_clock_time_in_the_first_48_bits()
    {
        var at = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var bytes = new UuidV7Generator(new TestClock(at)).NewId().ToByteArray(bigEndian: true);
        long ms = 0;
        for (var i = 0; i < 6; i++) ms = (ms << 8) | bytes[i];
        Assert.Equal(at.ToUnixTimeMilliseconds(), ms);
    }
}
