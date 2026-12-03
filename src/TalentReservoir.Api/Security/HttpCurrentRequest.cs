using System.Security.Claims;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Identity;

namespace TalentReservoir.Api.Security;

public sealed class HttpCurrentRequest(IHttpContextAccessor accessor) : ICurrentRequest
{
    private HttpContext? Http => accessor.HttpContext;
    private ClaimsPrincipal? User => Http?.User.Identity?.IsAuthenticated == true ? Http.User : null;

    public Guid? UserId => Guid.TryParse(User?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
    public Guid? OrgId => Guid.TryParse(User?.FindFirstValue(AppClaims.OrgId), out var id) ? id : null;
    public Guid? SessionId => User is { } u ? SessionBinding.CurrentId(u) : null;
    public string? Ip => Http?.Connection.RemoteIpAddress?.ToString();
    public string? UserAgent => Http?.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua[..Math.Min(ua.Length, 300)] : null;
}
