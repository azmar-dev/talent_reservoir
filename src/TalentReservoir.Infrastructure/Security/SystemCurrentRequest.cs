using TalentReservoir.Application.Abstractions;

namespace TalentReservoir.Infrastructure.Security;

/// <summary>For the Worker and CLI: no user, no IP. The API replaces it with the HTTP implementation.</summary>
public sealed class SystemCurrentRequest : ICurrentRequest
{
    public Guid? UserId => null;
    public Guid? OrgId => null;
    public Guid? SessionId => null;
    public string? Ip => null;
    public string? UserAgent => null;
}
