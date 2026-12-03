namespace TalentReservoir.Application.Abstractions;

/// <summary>The only source of "now" in the app, so time can be controlled in tests. Always UTC.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}
