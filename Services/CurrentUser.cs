using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace SimpleBudget.Services;

public class CurrentUser(AuthenticationStateProvider auth)
{
    public async Task<string> Id() => (await auth.GetAuthenticationStateAsync()).User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? throw new UnauthorizedAccessException();
}
