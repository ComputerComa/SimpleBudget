using Microsoft.EntityFrameworkCore;
using SimpleBudget.Data;

namespace SimpleBudget.Services;

public record BudgetSnapshot(DateOnly Today, DateOnly PeriodStart, DateOnly NextPayday, decimal Available,
    decimal UnpaidBills, decimal UnreconciledPayments, decimal SavingsReserve, decimal SafeToSpend,
    bool BalancesStale, List<Bill> Bills, List<BankAccount> Accounts);

public class BudgetService(IDbContextFactory<ApplicationDbContext> factory)
{
    public async Task<T> Write<T>(string userId, Func<ApplicationDbContext, Task<T>> action)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        // Serialize writes for a household, including MCP, UI, jobs and Plaid sync.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({userId}, 0))");
        var result = await action(db);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return result;
    }

    public static async Task<BudgetSettings> Settings(ApplicationDbContext db, string userId)
    {
        var settings = await db.BudgetSettings.SingleOrDefaultAsync(x => x.UserId == userId);
        if (settings is null) { settings = new() { UserId = userId }; db.Add(settings); }
        return settings;
    }

    public static DateOnly Today(BudgetSettings settings) => DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(settings.TimeZone)).DateTime);

    public static async Task Materialize(ApplicationDbContext db, string userId, DateOnly through)
    {
        var rules = await db.RecurringBills.Where(x => x.UserId == userId && x.Active).ToListAsync();
        var existing = (await db.Bills.Where(x => x.UserId == userId).Select(x => new { x.RecurringBillId, x.DueDate }).ToListAsync())
            .Select(x => (x.RecurringBillId, x.DueDate)).ToHashSet();
        foreach (var rule in rules)
            for (var i = 0; ; i++)
            {
                var date = BudgetMath.Occurrence(rule, i);
                if (date > through) break;
                if (existing.Add((rule.Id, date))) db.Add(new Bill { UserId = userId, RecurringBillId = rule.Id, Name = rule.Name, DueDate = date, Amount = rule.Amount });
            }
        await db.SaveChangesAsync();
    }

    public Task<BudgetSnapshot> Snapshot(string userId) => Write(userId, async db =>
    {
        var s = await Settings(db, userId);
        var today = Today(s);
        var period = BudgetMath.PayPeriod(today, s.PaydayAnchor, s.PaycheckIntervalDays);
        await Materialize(db, userId, period.End.AddDays(90));
        var accounts = await db.BankAccounts.Where(x => x.UserId == userId).OrderBy(x => x.Name).ToListAsync();
        var bills = await db.Bills.Where(x => x.UserId == userId && x.DueDate < period.End && (x.DueDate >= period.Start || x.PaidAt == null)).OrderBy(x => x.DueDate).ToListAsync();
        var available = accounts.Where(x => x.IncludeInBudget && x.Type == "depository" && x.Currency == s.Currency).Sum(x => x.AvailableBalance ?? Math.Min(x.CurrentBalance, 0));
        var unpaid = bills.Where(x => x.PaidAt == null).Sum(x => x.Amount);
        var held = await db.Bills.Where(x => x.UserId == userId && x.PaidAt != null && x.TransactionId == null).SumAsync(x => (decimal?)x.Amount) ?? 0;
        var stale = !accounts.Any(x => x.IncludeInBudget && x.Type == "depository" && x.Currency == s.Currency)
            || accounts.Any(x => x.IncludeInBudget && x.Type == "depository" && x.Currency == s.Currency && (x.UpdatedAt < DateTimeOffset.UtcNow.AddHours(-24) || x.AvailableBalance == null));
        stale |= await db.PlaidItems.AnyAsync(x => x.UserId == userId && x.Error != null);
        return new BudgetSnapshot(today, period.Start, period.End, available, unpaid, held, s.SavingsReserve,
            available - unpaid - held - s.SavingsReserve, stale, bills, accounts);
    });

    public async Task<List<RecurringBill>> Recurring(string userId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.RecurringBills.AsNoTracking().Where(x => x.UserId == userId).OrderBy(x => x.Name).ToListAsync();
    }

    public Task<Guid> AddRecurring(string userId, string name, decimal amount, DateOnly start, Frequency frequency) => Write(userId, async db =>
    {
        BudgetMath.Money(amount);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || !Enum.IsDefined(frequency)) throw new ArgumentException("Enter a name and valid frequency.");
        var today = Today(await Settings(db, userId));
        if (start < today.AddYears(-2) || start > today.AddYears(5)) throw new ArgumentException("Start date must be within two years ago and five years ahead.");
        var rule = new RecurringBill { UserId = userId, Name = name.Trim(), Amount = amount, StartDate = start, Frequency = frequency };
        db.Add(rule);
        Audit(db, userId, "add_recurring", rule.Id.ToString());
        return rule.Id;
    });

    public Task<bool> UpdateRecurring(string userId, Guid id, decimal amount, bool active) => Write(userId, async db =>
    {
        BudgetMath.Money(amount);
        var rule = await db.RecurringBills.SingleAsync(x => x.Id == id && x.UserId == userId);
        rule.Amount = amount; rule.Active = active;
        var today = Today(await Settings(db, userId));
        var future = await db.Bills.Where(x => x.UserId == userId && x.RecurringBillId == id && x.PaidAt == null && x.DueDate >= today).ToListAsync();
        if (!active) db.RemoveRange(future); else foreach (var bill in future) bill.Amount = amount;
        Audit(db, userId, "update_recurring", $"{id}: {amount}; active={active}");
        return true;
    });

    public Task<bool> MarkPaid(string userId, Guid billId, Guid? transactionId = null) => Write(userId, async db =>
    {
        var bill = await db.Bills.SingleAsync(x => x.UserId == userId && x.Id == billId);
        if (bill.PaidAt != null && (transactionId == null || bill.TransactionId == transactionId)) return true;
        if (bill.TransactionId != null) throw new ArgumentException("Bill already has a matched transaction.");
        if (transactionId is { } id)
        {
            var transaction = await db.BankTransactions.SingleAsync(x => x.Id == id && x.UserId == userId);
            var account = await db.BankAccounts.SingleAsync(x => x.Id == transaction.AccountId && x.UserId == userId);
            var settings = await Settings(db, userId);
            if (transaction.Pending || transaction.Removed || transaction.Amount <= 0 || transaction.Currency != settings.Currency || account.Type != "depository")
                throw new ArgumentException("Match a posted cash-account outflow in the budget currency.");
            if (transaction.Amount != bill.Amount) throw new ArgumentException("Transaction amount differs. Update the bill amount before matching.");
            if (await db.Bills.AnyAsync(x => x.TransactionId == id && x.Id != billId)) throw new ArgumentException("Transaction is already matched.");
            bill.TransactionId = id;
        }
        bill.PaidAt ??= DateTimeOffset.UtcNow;
        Audit(db, userId, "mark_bill_paid", $"{billId}; transaction={transactionId}");
        return true;
    });

    public Task<bool> Unmatch(string userId, Guid billId) => Write(userId, async db =>
    {
        var bill = await db.Bills.SingleAsync(x => x.UserId == userId && x.Id == billId);
        bill.PaidAt = null; bill.TransactionId = null;
        Audit(db, userId, "reopen_bill", billId.ToString());
        return true;
    });

    public Task<bool> SaveSettings(string userId, DateOnly anchor, int interval, decimal savings, string timeZone) => Write(userId, async db =>
    {
        BudgetMath.Money(savings);
        _ = BudgetMath.PayPeriod(DateOnly.FromDateTime(DateTime.UtcNow), anchor, interval);
        _ = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        var s = await Settings(db, userId);
        s.PaydayAnchor = anchor; s.PaycheckIntervalDays = interval; s.SavingsReserve = savings; s.TimeZone = timeZone;
        Audit(db, userId, "settings", "Updated paycheck schedule and savings reserve");
        return true;
    });

    public Task<bool> SaveAccount(string userId, Guid? id, string name, decimal balance, bool include) => Write(userId, async db =>
    {
        BudgetMath.Money(balance, true);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120) throw new ArgumentException("Enter an account name (up to 120 characters).");
        var account = id is null ? new BankAccount { UserId = userId } : await db.BankAccounts.SingleAsync(x => x.UserId == userId && x.Id == id);
        if (account.PlaidAccountId is not null) { account.IncludeInBudget = include; return true; }
        account.Name = name.Trim(); account.CurrentBalance = balance; account.AvailableBalance = balance;
        account.UpdatedAt = DateTimeOffset.UtcNow; account.IncludeInBudget = include;
        if (id is null) db.Add(account);
        Audit(db, userId, "save_account", account.Id.ToString());
        return true;
    });

    public static void Audit(ApplicationDbContext db, string userId, string action, string detail) =>
        db.Add(new AuditEntry { UserId = userId, Action = action, Detail = detail });
}
