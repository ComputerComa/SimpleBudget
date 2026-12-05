using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SimpleBudget.Data;

namespace SimpleBudget.Services;

public class McpAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, IDbContextFactory<ApplicationDbContext> factory)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var raw = header[7..].Trim();
        if (raw.Length != 67) return AuthenticateResult.Fail("Invalid token.");
        await using var db = await factory.CreateDbContextAsync();
        var hash = TokenService.Hash(raw);
        var token = await db.ApiTokens.AsNoTracking().SingleOrDefaultAsync(x => x.Hash == hash && x.ExpiresAt > DateTimeOffset.UtcNow);
        if (token is null || !await db.Users.AnyAsync(x => x.Id == token.UserId && (x.LockoutEnd == null || x.LockoutEnd <= DateTimeOffset.UtcNow)))
            return AuthenticateResult.Fail("Invalid or expired token.");
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, token.UserId), new("mcp:access", token.CanWrite ? "write" : "read") };
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name));
    }
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    { Response.StatusCode = 401; Response.Headers.WWWAuthenticate = "Bearer"; return Task.CompletedTask; }
}
