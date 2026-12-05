using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SimpleBudget.Data;
using SimpleBudget.Services;

namespace SimpleBudget.Tests;

public class BudgetApp : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly string database = "budget_test_" + Guid.NewGuid().ToString("N");
    private string Admin => Environment.GetEnvironmentVariable("BUDGET_TEST_POSTGRES") ?? throw new InvalidOperationException("Set BUDGET_TEST_POSTGRES to a disposable PostgreSQL admin connection.");
    public string Connection => new NpgsqlConnectionStringBuilder(Admin) { Database = database }.ConnectionString;
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:DefaultConnection", Connection);
        builder.UseSetting("Bootstrap:Email", ""); builder.UseSetting("Bootstrap:Password", "");
    }
    public async Task InitializeAsync()
    {
        await using var admin = new NpgsqlConnection(Admin); await admin.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE {database}", admin); await command.ExecuteNonQueryAsync();
        await using var db = new ApplicationDbContext(DesignTimeFactory.Options(Connection));
        await db.Database.MigrateAsync();
    }
    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync(); NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(Admin); await admin.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin); await command.ExecuteNonQueryAsync();
    }
    public async Task<string> NewUser()
    {
        using var scope = Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var email = Guid.NewGuid().ToString("N") + "@example.test";
        var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true };
        var result = await manager.CreateAsync(user, "Test-Only-Password-42!"); Assert.True(result.Succeeded);
        return user.Id;
    }
}

public class IntegrationTests(BudgetApp app) : IClassFixture<BudgetApp>
{
    [Fact] public async Task SafeToSpendReservesOverdueSavingsAndUnmatchedPayments()
    {
        var owner = await app.NewUser(); using var scope = app.Services.CreateScope();
        var budget = scope.ServiceProvider.GetRequiredService<BudgetService>();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "America/Chicago"));
        await budget.SaveSettings(owner, today, 14, 100, "America/Chicago");
        await budget.SaveAccount(owner, null, "Checking", 1000, true);
        await budget.AddRecurring(owner, "Overdue", 50, today.AddDays(-1), Frequency.Monthly);
        await budget.AddRecurring(owner, "Utilities", 100, today.AddDays(1), Frequency.Monthly);
        await budget.AddRecurring(owner, "Next payday", 200, today.AddDays(14), Frequency.Monthly);
        var snapshot = await budget.Snapshot(owner);
        Assert.Equal(750, snapshot.SafeToSpend); Assert.Equal(150, snapshot.UnpaidBills);
        var bill = snapshot.Bills.Single(x => x.Name == "Utilities");
        await Task.WhenAll(budget.MarkPaid(owner, bill.Id), budget.MarkPaid(owner, bill.Id));
        snapshot = await budget.Snapshot(owner);
        Assert.Equal(750, snapshot.SafeToSpend); Assert.Equal(100, snapshot.UnreconciledPayments);
        await budget.Write(owner, async db => {
            var account = await db.BankAccounts.SingleAsync(x => x.UserId == owner);
            account.CurrentBalance = 900; account.AvailableBalance = 900;
            db.Add(new BankTransaction { Id = Guid.Parse("10000000-0000-0000-0000-000000000001"), UserId = owner, AccountId = account.Id, Amount = 100, Date = today, Name = "Utilities" });
            return true;
        });
        await budget.MarkPaid(owner, bill.Id, Guid.Parse("10000000-0000-0000-0000-000000000001"));
        snapshot = await budget.Snapshot(owner);
        Assert.Equal(750, snapshot.SafeToSpend); Assert.Equal(0, snapshot.UnreconciledPayments);
        Assert.DoesNotContain(snapshot.Bills, x => x.Name == "Next payday");
        Assert.Empty((await budget.Snapshot(await app.NewUser())).Bills);
        await Assert.ThrowsAsync<InvalidOperationException>(() => budget.MarkPaid("unrelated-user", bill.Id));
    }

    [Fact] public async Task AmountChangesPreserveHistoricalAndPaidBillsAndPauseIsStable()
    {
        var owner = await app.NewUser(); using var scope = app.Services.CreateScope(); var budget = scope.ServiceProvider.GetRequiredService<BudgetService>();
        var today = (await budget.Snapshot(owner)).Today;
        var id = await budget.AddRecurring(owner, "Weekly", 20, today.AddDays(-7), Frequency.Weekly);
        var snapshot = await budget.Snapshot(owner);
        var paid = snapshot.Bills.First(x => x.DueDate == today); await budget.MarkPaid(owner, paid.Id);
        await budget.UpdateRecurring(owner, id, 30, true);
        await using var db = new ApplicationDbContext(DesignTimeFactory.Options(app.Connection));
        var bills = await db.Bills.Where(x => x.UserId == owner).ToListAsync();
        Assert.All(bills.Where(x => x.DueDate < today || x.PaidAt != null), x => Assert.Equal(20, x.Amount));
        Assert.All(bills.Where(x => x.DueDate > today), x => Assert.Equal(30, x.Amount));
        await budget.UpdateRecurring(owner, id, 30, false); await budget.Snapshot(owner); await budget.Snapshot(owner);
        Assert.Equal(2, await db.Bills.CountAsync(x => x.UserId == owner));
    }

    [Fact] public async Task HttpEndpointsAndMcpEnforceAuthenticationAndTokenPermissions()
    {
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/mcp", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
        var owner = await app.NewUser(); using var scope = app.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<TokenService>(); var token = await service.Create(owner, "test", false);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        async Task<string> Rpc(string method, object? parameters = null) {
            using var response = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method, @params = parameters });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); return await response.Content.ReadAsStringAsync();
        }
        Assert.Contains("protocolVersion", await Rpc("initialize", new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "test", version = "1" } }));
        var listing = await Rpc("tools/list"); Assert.Contains("get_recurring", listing); Assert.Contains("mark_bill_paid", listing);
        Assert.Contains("SafeToSpend", await Rpc("tools/call", new { name = "get_safe_to_spend", arguments = new { } }), StringComparison.OrdinalIgnoreCase);
        var denied = await Rpc("tools/call", new { name = "add_recurring", arguments = new { name = "Blocked", amount = 1, startDate = "2026-12-04", frequency = "Monthly" } });
        Assert.Contains("isError", denied); Assert.Contains("write-enabled", denied);
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<BudgetService>().Recurring(owner));
        await using var db = new ApplicationDbContext(DesignTimeFactory.Options(app.Connection));
        var record = await db.ApiTokens.SingleAsync(x => x.UserId == owner); await service.Revoke(owner, record.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/mcp", new { })).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await service.Create(owner, "write test", true));
        var added = await Rpc("tools/call", new { name = "add_recurring", arguments = new { name = "Allowed", amount = 9.99m, startDate = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"), frequency = "Monthly" } });
        Assert.DoesNotContain("\"isError\":true", added);
        Assert.Single(await scope.ServiceProvider.GetRequiredService<BudgetService>().Recurring(owner));
    }

    [Fact] public void RuntimeModelMatchesDeploymentMigrations()
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact] public async Task MissingAvailableCreditAndForeignCurrencyCannotInflateCash()
    {
        var owner = await app.NewUser(); using var scope = app.Services.CreateScope();
        var budget = scope.ServiceProvider.GetRequiredService<BudgetService>();
        await budget.Write(owner, db => {
            db.Add(new BankAccount { UserId = owner, Name = "Unknown available", CurrentBalance = 900, AvailableBalance = null });
            db.Add(new BankAccount { UserId = owner, Name = "Credit", Type = "credit", CurrentBalance = 5000, AvailableBalance = 5000 });
            db.Add(new BankAccount { UserId = owner, Name = "Euro", Currency = "EUR", CurrentBalance = 300, AvailableBalance = 300 });
            db.Add(new BankAccount { UserId = owner, Name = "Overdrawn", CurrentBalance = -20, AvailableBalance = null });
            return Task.FromResult(true);
        });
        var snapshot = await budget.Snapshot(owner);
        Assert.Equal(-20, snapshot.Available); Assert.Equal(-20, snapshot.SafeToSpend); Assert.True(snapshot.BalancesStale);
    }

    [Fact] public async Task IdentityLoginRendersProtectedPagesAndRejectsInvalidAntiforgery()
    {
        var owner = await app.NewUser(); using var scope = app.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(); var user = await manager.FindByIdAsync(owner);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var html = await client.GetStringAsync("/Account/Login");
        var csrf = WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
        Assert.NotEmpty(csrf);
        var result = await client.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["_handler"] = "login", ["__RequestVerificationToken"] = csrf, ["Input.Email"] = user!.Email!, ["Input.Password"] = "Test-Only-Password-42!", ["Input.RememberMe"] = "false"
        }));
        Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        foreach (var page in new[] { "/", "/recurring", "/accounts", "/transactions", "/settings" })
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(page)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/Account/Logout", new FormUrlEncodedContent(new Dictionary<string, string> { ["returnUrl"] = "" }))).StatusCode);
    }
}
