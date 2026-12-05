using System.Text.Json;
using Hangfire;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using SimpleBudget.Data;

namespace SimpleBudget.Services;

public class PlaidSync(PlaidClient plaid, BudgetService budget, IDbContextFactory<ApplicationDbContext> factory, IDataProtectionProvider protection)
{
    private readonly IDataProtector protector = protection.CreateProtector("SimpleBudget.Plaid.AccessToken.v1");

    public async Task<Guid> Connect(string userId, string publicToken)
    {
        var exchange = await plaid.Post("item/public_token/exchange", new { public_token = publicToken });
        var itemId = exchange.GetProperty("item_id").GetString()!;
        var protectedToken = protector.Protect(exchange.GetProperty("access_token").GetString()!);
        return await budget.Write(userId, async db => {
            var existing = await db.PlaidItems.SingleOrDefaultAsync(x => x.ExternalItemId == itemId);
            if (existing is not null && existing.UserId != userId) throw new InvalidOperationException("Bank connection belongs to another user.");
            var item = existing ?? new PlaidItem { UserId = userId, ExternalItemId = itemId };
            item.ProtectedAccessToken = protectedToken;
            if (existing is null) db.Add(item);
            BudgetService.Audit(db, userId, "connect_bank", item.Id.ToString());
            return item.Id;
        });
    }

    public async Task<string> UpdateLink(string userId, Guid id)
    {
        await using var db = await factory.CreateDbContextAsync();
        var item = await db.PlaidItems.SingleAsync(x => x.Id == id && x.UserId == userId);
        var result = await plaid.LinkToken(userId, protector.Unprotect(item.ProtectedAccessToken));
        return result.GetProperty("link_token").GetString()!;
    }

    [AutomaticRetry(Attempts = 5)]
    public async Task SyncItem(Guid id)
    {
        await using var lookup = await factory.CreateDbContextAsync();
        var owner = await lookup.PlaidItems.AsNoTracking().Where(x => x.Id == id).Select(x => x.UserId).SingleOrDefaultAsync();
        if (owner is null) return;
        try
        {
            await budget.Write(owner, async db => {
                var item = await db.PlaidItems.SingleAsync(x => x.Id == id && x.UserId == owner);
                var token = protector.Unprotect(item.ProtectedAccessToken);
                // Entire pagination loop and cursor commit are atomic. A mutation error rolls back;
                // Hangfire retries from the original persisted cursor.
                bool more;
                do
                {
                    var page = await plaid.Post("transactions/sync", new { access_token = token, cursor = item.Cursor, count = 500 });
                    foreach (var change in page.GetProperty("added").EnumerateArray().Concat(page.GetProperty("modified").EnumerateArray()))
                    {
                        var account = await Account(db, owner, item, change.GetProperty("account_id").GetString()!);
                        var externalId = change.GetProperty("transaction_id").GetString()!;
                        var transaction = await db.BankTransactions.SingleOrDefaultAsync(x => x.PlaidTransactionId == externalId && x.UserId == owner);
                        if (transaction is null) { transaction = new BankTransaction { UserId = owner, PlaidTransactionId = externalId }; db.Add(transaction); }
                        var amount = change.GetProperty("amount").GetDecimal();
                        var pending = change.GetProperty("pending").GetBoolean();
                        if (transaction.Amount != amount || pending) await ReopenMatched(db, owner, transaction.Id);
                        transaction.AccountId = account.Id; transaction.Amount = amount;
                        transaction.Name = Text(change, "merchant_name") ?? Text(change, "name") ?? "Transaction";
                        transaction.Date = DateOnly.Parse(change.GetProperty("date").GetString()!);
                        transaction.Pending = pending; transaction.Removed = false;
                        transaction.PendingTransactionId = Text(change, "pending_transaction_id");
                        transaction.Currency = Text(change, "iso_currency_code") ?? "UNKNOWN";
                        await db.SaveChangesAsync();
                    }
                    foreach (var removed in page.GetProperty("removed").EnumerateArray())
                    {
                        var externalId = removed.GetProperty("transaction_id").GetString()!;
                        var transaction = await db.BankTransactions.SingleOrDefaultAsync(x => x.UserId == owner && x.PlaidTransactionId == externalId);
                        if (transaction is not null) { transaction.Removed = true; await ReopenMatched(db, owner, transaction.Id); }
                    }
                    item.Cursor = page.GetProperty("next_cursor").GetString();
                    more = page.GetProperty("has_more").GetBoolean();
                    await db.SaveChangesAsync();
                } while (more);
                var balances = await plaid.Post("accounts/balance/get", new { access_token = token });
                var seen = new HashSet<string>();
                foreach (var source in balances.GetProperty("accounts").EnumerateArray())
                {
                    var externalId = source.GetProperty("account_id").GetString()!;
                    seen.Add(externalId);
                    var account = await Account(db, owner, item, externalId);
                    account.Name = source.GetProperty("name").GetString()!;
                    account.Type = source.GetProperty("type").GetString()!;
                    var balance = source.GetProperty("balances");
                    account.CurrentBalance = Number(balance, "current") ?? 0;
                    account.AvailableBalance = Number(balance, "available");
                    account.Currency = Text(balance, "iso_currency_code") ?? "UNKNOWN";
                    account.UpdatedAt = DateTimeOffset.UtcNow;
                }
                foreach (var account in await db.BankAccounts.Where(x => x.UserId == owner && x.PlaidItemId == id).ToListAsync())
                    if (!seen.Contains(account.PlaidAccountId!)) account.IncludeInBudget = false;
                item.LastSyncAt = DateTimeOffset.UtcNow; item.Error = null;
                return true;
            });
        }
        catch (Exception ex)
        {
            await budget.Write(owner, async db => {
                var item = await db.PlaidItems.SingleAsync(x => x.Id == id && x.UserId == owner);
                item.Error = ex is PlaidException p ? p.Code : "SYNC_FAILED";
                return true;
            });
            throw;
        }
    }

    public async Task SyncAll()
    {
        await using var db = await factory.CreateDbContextAsync();
        foreach (var id in await db.PlaidItems.Select(x => x.Id).ToListAsync())
            BackgroundJob.Enqueue<PlaidSync>(x => x.SyncItem(id));
        foreach (var owner in await db.Users.Select(x => x.Id).ToListAsync()) await budget.Snapshot(owner);
    }

    private static async Task<BankAccount> Account(ApplicationDbContext db, string owner, PlaidItem item, string externalId)
    {
        var account = db.BankAccounts.Local.FirstOrDefault(x => x.PlaidAccountId == externalId)
            ?? await db.BankAccounts.SingleOrDefaultAsync(x => x.UserId == owner && x.PlaidAccountId == externalId);
        if (account is null) { account = new BankAccount { UserId = owner, PlaidAccountId = externalId, PlaidItemId = item.Id, Name = "Bank account" }; db.Add(account); }
        return account;
    }

    private static async Task ReopenMatched(ApplicationDbContext db, string owner, Guid transactionId)
    {
        foreach (var bill in await db.Bills.Where(x => x.UserId == owner && x.TransactionId == transactionId).ToListAsync())
        { bill.TransactionId = null; bill.PaidAt = null; BudgetService.Audit(db, owner, "reopen_after_bank_change", bill.Id.ToString()); }
    }
    private static string? Text(JsonElement value, string name) => value.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    private static decimal? Number(JsonElement value, string name) => value.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDecimal() : null;
}
