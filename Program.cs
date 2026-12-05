using System.Net;
using System.Threading.RateLimiting;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Radzen;
using SimpleBudget.Components;
using SimpleBudget.Components.Account;
using SimpleBudget.Data;
using SimpleBudget.Services;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSystemd();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();
builder.Services.AddAuthentication(options => {
    options.DefaultScheme = IdentityConstants.ApplicationScheme;
    options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
}).AddIdentityCookies();
builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, McpAuthentication>("McpBearer", _ => { });
builder.Services.AddAuthorization(options => options.AddPolicy("Mcp", p => p.AddAuthenticationSchemes("McpBearer").RequireAuthenticatedUser().RequireClaim("mcp:access")));
builder.Services.ConfigureApplicationCookie(o => {
    o.Cookie.HttpOnly = true; o.Cookie.SameSite = SameSiteMode.Lax;
    o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    o.ExpireTimeSpan = TimeSpan.FromHours(8);
});
var connection = builder.Configuration.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("Configure PostgreSQL DefaultConnection.");
builder.Services.AddDbContextFactory<ApplicationDbContext>(options => options.UseNpgsql(connection));
builder.Services.AddDatabaseDeveloperPageExceptionFilter();
builder.Services.AddIdentityCore<ApplicationUser>(options => {
    options.SignIn.RequireConfirmedAccount = false;
    options.User.RequireUniqueEmail = true;
    options.Password.RequiredLength = 12;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Stores.SchemaVersion = IdentitySchemaVersions.Version3;
    options.Stores.MaxLengthForKeys = 128;
}).AddEntityFrameworkStores<ApplicationDbContext>().AddSignInManager().AddDefaultTokenProviders();
builder.Services.AddSingleton<IEmailSender<ApplicationUser>, IdentityNoOpEmailSender>();
builder.Services.AddDataProtection().SetApplicationName("SimpleBudget")
    .PersistKeysToFileSystem(new DirectoryInfo(builder.Configuration["DataProtection:KeyPath"] ?? Path.Combine(builder.Environment.ContentRootPath, ".keys")));
builder.Services.Configure<ForwardedHeadersOptions>(options => {
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    foreach (var proxy in builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [])
        options.KnownProxies.Add(IPAddress.Parse(proxy));
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<CurrentUser>();
builder.Services.AddScoped<BudgetService>();
builder.Services.AddScoped<TokenService>();
builder.Services.AddScoped<PlaidSync>();
builder.Services.AddHttpClient<PlaidClient>(client => {
    client.Timeout = TimeSpan.FromSeconds(45);
    client.DefaultRequestHeaders.Add("Plaid-Version", "2020-09-14");
});
builder.Services.AddRadzenComponents();
builder.Services.AddHangfire(config => config.UsePostgreSqlStorage(o => o.UseNpgsqlConnection(connection)));
builder.Services.AddHangfireServer(o => o.WorkerCount = 2);
builder.Services.AddMcpServer().WithHttpTransport().WithTools<BudgetTools>();
builder.Services.AddRateLimiter(o => {
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        context.Request.Path.StartsWithSegments("/Account") && HttpMethods.IsPost(context.Request.Method)
            ? RateLimitPartition.GetFixedWindowLimiter("identity:" + context.Connection.RemoteIpAddress,
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
            : RateLimitPartition.GetNoLimiter("other"));
    o.AddPolicy("mcp", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy("webhook", context => RateLimitPartition.GetFixedWindowLimiter("plaid",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
var app = builder.Build();
if (args.Contains("--migrate"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync();
    return;
}
if (args.Contains("--reset-password"))
{
    var resetEmail = builder.Configuration["Bootstrap:Email"] ?? throw new InvalidOperationException("Set Bootstrap:Email.");
    var resetPassword = builder.Configuration["Bootstrap:Password"] ?? throw new InvalidOperationException("Set Bootstrap:Password.");
    await using var scope = app.Services.CreateAsyncScope();
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var user = await users.FindByEmailAsync(resetEmail) ?? throw new InvalidOperationException("User not found.");
    var result = await users.ResetPasswordAsync(user, await users.GeneratePasswordResetTokenAsync(user), resetPassword);
    if (!result.Succeeded) throw new InvalidOperationException(string.Join("; ", result.Errors.Select(x => x.Description)));
    await users.SetLockoutEndDateAsync(user, null);
    await users.ResetAccessFailedCountAsync(user);
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await db.ApiTokens.Where(x => x.UserId == user.Id).ExecuteDeleteAsync();
    Console.WriteLine("Password reset and MCP tokens revoked.");
    return;
}
if (builder.Configuration["Bootstrap:Email"] is { Length: > 0 } email && builder.Configuration["Bootstrap:Password"] is { Length: > 0 } password)
{
    await using var scope = app.Services.CreateAsyncScope();
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    if (await users.FindByEmailAsync(email) is null)
    {
        var result = await users.CreateAsync(new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true }, password);
        if (!result.Succeeded) throw new InvalidOperationException(string.Join("; ", result.Errors.Select(x => x.Description)));
    }
}
app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment()) { app.UseExceptionHandler("/Error", createScopeForErrors: true); app.UseHsts(); app.UseHttpsRedirection(); }
app.Use(async (context, next) => {
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "same-origin";
    context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
    if (context.Request.Path.StartsWithSegments("/mcp"))
    {
        var origin = context.Request.Headers.Origin.ToString();
        var expected = builder.Configuration["PublicUrl"];
        if (origin.Length > 0 && (!Uri.TryCreate(expected, UriKind.Absolute, out var allowed) || !string.Equals(origin.TrimEnd('/'), allowed.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)))
        { context.Response.StatusCode = 403; return; }
        context.Response.Headers.CacheControl = "no-store";
    }
    await next();
});
app.UseAuthentication(); app.UseAuthorization(); app.UseRateLimiter(); app.UseAntiforgery();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapPost("/webhooks/plaid", async (HttpRequest request, PlaidClient plaid, IDbContextFactory<ApplicationDbContext> factory, IBackgroundJobClient jobs) => {
    if (!plaid.Configured) return Results.StatusCode(503);
    if (request.ContentLength > 262144) return Results.StatusCode(413);
    using var buffer = new MemoryStream(); var chunk = new byte[8192]; int read;
    while ((read = await request.Body.ReadAsync(chunk)) > 0)
    { if (buffer.Length + read > 262144) return Results.StatusCode(413); buffer.Write(chunk, 0, read); }
    var bytes = buffer.ToArray();
    if (!await plaid.Verify(request.Headers["Plaid-Verification"].ToString(), bytes)) return Results.Unauthorized();
    System.Text.Json.JsonDocument payload;
    try { payload = System.Text.Json.JsonDocument.Parse(bytes); } catch (System.Text.Json.JsonException) { return Results.BadRequest(); }
    using (payload)
    {
        var body = payload.RootElement;
        if (!body.TryGetProperty("item_id", out var external) || external.ValueKind != System.Text.Json.JsonValueKind.String) return Results.Ok();
        var externalId = external.GetString();
        await using var db = await factory.CreateDbContextAsync();
        var id = await db.PlaidItems.Where(x => x.ExternalItemId == externalId).Select(x => (Guid?)x.Id).SingleOrDefaultAsync();
        if (id is { } itemId) jobs.Enqueue<PlaidSync>(x => x.SyncItem(itemId));
        return Results.Ok();
    }
}).RequireRateLimiting("webhook");
app.MapMcp("/mcp").RequireAuthorization("Mcp").RequireRateLimiting("mcp");
app.MapStaticAssets(); app.MapRazorComponents<App>().AddInteractiveServerRenderMode(); app.MapAdditionalIdentityEndpoints();
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<IRecurringJobManager>().AddOrUpdate<PlaidSync>("bank-sync", x => x.SyncAll(), "0 */6 * * *");
app.Run();
public partial class Program;
