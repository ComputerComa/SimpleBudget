using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using SimpleBudget.Data;
using SimpleBudget.Services;

namespace SimpleBudget.Tests;

public class PlaidTests(BudgetApp app) : IClassFixture<BudgetApp>
{
    private static IConfiguration Config => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
        ["Plaid:ClientId"] = "test", ["Plaid:Secret"] = "test", ["Plaid:Environment"] = "sandbox"
    }).Build();

    [Fact] public async Task SignedWebhooksRejectTamperingStaleClaimsAndExpiredKeys()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = new ECDsaSecurityKey(ec) { KeyId = "test-key" };
        var jwk = JsonWebKeyConverter.ConvertFromECDsaSecurityKey(key); jwk.Alg = "ES256";
        var expired = false;
        var handler = new FakeHandler(_ => JsonSerializer.Serialize(new { key = new { kty = jwk.Kty, crv = jwk.Crv, x = jwk.X, y = jwk.Y, kid = key.KeyId, alg = "ES256", expired_at = expired ? (long?)1 : null } }));
        var client = new PlaidClient(new HttpClient(handler), Config);
        var bytes = Encoding.UTF8.GetBytes("{\"item_id\":\"item-test\"}");
        string Sign(DateTimeOffset issued) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            new JwtHeader(new SigningCredentials(key, "ES256")), new JwtPayload {
                ["iat"] = issued.ToUnixTimeSeconds(), ["request_body_sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
            }));
        var valid = Sign(DateTimeOffset.UtcNow);
        Assert.True(await client.Verify(valid, bytes));
        Assert.False(await client.Verify(valid, Encoding.UTF8.GetBytes("{}")));
        Assert.False(await client.Verify(Sign(DateTimeOffset.UtcNow.AddMinutes(-6)), bytes));
        Assert.False(await client.Verify(Sign(DateTimeOffset.UtcNow.AddMinutes(2)), bytes));
        Assert.False(await client.Verify("not-a-jwt", bytes));
        expired = true; Assert.False(await client.Verify(valid, bytes));
    }

    [Fact] public async Task IncrementalSyncIsIdempotentAndRemovedTransactionsReopenBills()
    {
        var owner = await app.NewUser(); using var scope = app.Services.CreateScope();
        var budget = scope.ServiceProvider.GetRequiredService<BudgetService>();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
        var protection = new EphemeralDataProtectionProvider();
        var date = (await budget.Snapshot(owner)).Today;
        var suffix = Guid.NewGuid().ToString("N"); var transactionId = "txn-" + suffix; var accountId = "acct-" + suffix;
        var calls = 0; var removed = false;
        var handler = new FakeHandler(request => {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/transactions/sync") {
                calls++;
                return JsonSerializer.Serialize(new {
                    added = removed ? Array.Empty<object>() : new object[] { new { transaction_id = transactionId, account_id = accountId, amount = 42m, date = date.ToString("yyyy-MM-dd"), pending = false, name = "Internet", iso_currency_code = "USD" } },
                    modified = Array.Empty<object>(), removed = removed ? new object[] { new { transaction_id = transactionId } } : Array.Empty<object>(),
                    next_cursor = "cursor-" + calls, has_more = false
                });
            }
            if (path == "/accounts/balance/get") return JsonSerializer.Serialize(new { accounts = new[] { new { account_id = accountId, name = "Checking", type = "depository", balances = new { current = 958m, available = 958m, iso_currency_code = "USD" } } } });
            throw new InvalidOperationException(path);
        });
        var sync = new PlaidSync(new PlaidClient(new HttpClient(handler), Config), budget, factory, protection);
        var itemId = await budget.Write(owner, db => { var item = new PlaidItem { UserId = owner, ExternalItemId = "item-" + suffix, ProtectedAccessToken = protection.CreateProtector("SimpleBudget.Plaid.AccessToken.v1").Protect("secret-test") }; db.Add(item); return Task.FromResult(item.Id); });
        await sync.SyncItem(itemId); await sync.SyncItem(itemId);
        await using var db = await factory.CreateDbContextAsync();
        Assert.Equal(1, await db.BankTransactions.CountAsync(x => x.UserId == owner));
        var item = await db.PlaidItems.AsNoTracking().SingleAsync(x => x.Id == itemId); Assert.Equal("cursor-2", item.Cursor);
        Assert.DoesNotContain("secret-test", item.ProtectedAccessToken);
        await budget.AddRecurring(owner, "Internet", 42, date, Frequency.Monthly);
        var bill = (await budget.Snapshot(owner)).Bills.Single();
        var txn = await db.BankTransactions.SingleAsync(x => x.UserId == owner);
        await budget.MarkPaid(owner, bill.Id, txn.Id);
        removed = true; await sync.SyncItem(itemId);
        var reopened = await db.Bills.AsNoTracking().SingleAsync(x => x.Id == bill.Id);
        Assert.Null(reopened.PaidAt); Assert.Null(reopened.TransactionId);
        Assert.True((await db.BankTransactions.AsNoTracking().SingleAsync(x => x.Id == txn.Id)).Removed);
    }
    private class FakeHandler(Func<HttpRequestMessage, string> respond) : HttpMessageHandler
    {
        public Func<HttpRequestMessage, string> Respond { get; set; } = respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Respond(request), Encoding.UTF8, "application/json") });
    }
}
