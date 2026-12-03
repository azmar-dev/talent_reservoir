namespace TalentReservoir.Application.Abstractions;

/// <summary>Creates time-ordered UUIDv7 primary keys (doc 01 §5).</summary>
public interface IIdGenerator
{
    Guid NewId();
}
