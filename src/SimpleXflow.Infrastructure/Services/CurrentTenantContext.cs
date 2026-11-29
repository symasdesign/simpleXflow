using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using SimpleXflow.Application.Abstractions;
using SimpleXflow.Infrastructure.Identity;

namespace SimpleXflow.Infrastructure.Services;

public sealed class CurrentTenantContext(IHttpContextAccessor httpContextAccessor) : ITenantContext
{
    private volatile Func<ClaimsPrincipal?>? circuitUser;
    private ClaimsPrincipal? User => circuitUser is { } getUser ? getUser() : httpContextAccessor.HttpContext?.User;

    public void UseCircuitUser(Func<ClaimsPrincipal?> getUser) => circuitUser = getUser;

    public string? UserId => User?.FindFirstValue(ClaimTypes.NameIdentifier);

    public bool IsAvailable => TryGetTenantId(out _);

    public Guid TenantId => TryGetTenantId(out var tenantId)
        ? tenantId
        : throw new InvalidOperationException("No tenant is available for the current request.");

    private bool TryGetTenantId(out Guid tenantId)
    {
        var value = User?.FindFirstValue(TenantClaimTypes.TenantId);
        return Guid.TryParse(value, out tenantId);
    }
}
