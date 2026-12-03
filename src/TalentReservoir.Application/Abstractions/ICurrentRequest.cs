namespace TalentReservoir.Application.Abstractions;

/// <summary>Who and where the current request comes from (for audit and sessions). Never holds secrets.</summary>
public interface ICurrentRequest
{
    Guid? UserId { get; }
    Guid? OrgId { get; }
    Guid? SessionId { get; }
    string? Ip { get; }
    string? UserAgent { get; }
}
