using System.ComponentModel;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using SimpleBudget.Data;

namespace SimpleBudget.Services;

[McpServerToolType]
public class BudgetTools(BudgetService budget, IHttpContextAccessor http, IDbContextFactory<ApplicationDbContext> factory)
{
    private string Owner(bool write = false)
    {
        var user = http.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true || !user.HasClaim(c => c.Type == "mcp:access")) throw new McpException("MCP authentication required.");
        if (write && !user.HasClaim("mcp:access", "write")) throw new McpException("A write-enabled token is required.");
        return user.FindFirstValue(ClaimTypes.NameIdentifier)!;
    }

    [McpServerTool(Name = "get_recurring"), Description("List recurring bill rules and their IDs for the authenticated user.")]
    public Task<List<RecurringBill>> GetRecurring() => budget.Recurring(Owner());

    [McpServerTool(Name = "get_safe_to_spend"), Description("Available cash minus unpaid bills (including overdue) before next payday, savings reserve and manually paid unreconciled bills. Payday boundary is exclusive. Check BalancesStale before relying on the estimate. Does not initiate bank payments.")]
    public Task<BudgetSnapshot> GetSafeToSpend() => budget.Snapshot(Owner());

    [McpServerTool(Name = "add_recurring"), Description("Add a recurring bill. Date format yyyy-MM-dd; frequency Weekly, EveryTwoWeeks, Monthly, Quarterly or Yearly. Does not initiate payments.")]
    public Task<Guid> AddRecurring(string name, decimal amount, string startDate, Frequency frequency = Frequency.Monthly) =>
        budget.AddRecurring(Owner(true), name, amount, DateOnly.ParseExact(startDate, "yyyy-MM-dd"), frequency);

    [McpServerTool(Name = "update_recurring"), Description("Update amount of a recurring bill and unpaid occurrences due today or later; historical and paid amounts are preserved. Setting active=false removes future unpaid occurrences.")]
    public Task<bool> UpdateRecurring(Guid recurringId, decimal amount, bool active = true) => budget.UpdateRecurring(Owner(true), recurringId, amount, active);

    [McpServerTool(Name = "mark_bill_paid"), Description("Record a bill as paid; this does not send money. Optional transactionId matches an equal-amount posted cash outflow. Without a match the payment remains reserved from safe-to-spend. Repeated requests are idempotent.")]
    public Task<bool> MarkBillPaid(Guid billId, Guid? transactionId = null) => budget.MarkPaid(Owner(true), billId, transactionId);

    [McpServerTool(Name = "get_transactions"), Description("Read the latest 200 bank transactions. Positive amounts are outflows; negative amounts are inflows.")]
    public async Task<object> GetTransactions()
    {
        var owner = Owner(); await using var db = await factory.CreateDbContextAsync();
        return await db.BankTransactions.Where(x => x.UserId == owner && !x.Removed).OrderByDescending(x => x.Date).Take(200).ToListAsync();
    }

    [McpServerTool(Name = "get_accounts"), Description("List bank accounts, balances, budget inclusion and last refresh timestamps. Credit balances are liabilities, never spendable cash.")]
    public async Task<object> GetAccounts()
    {
        var owner = Owner(); await using var db = await factory.CreateDbContextAsync();
        return await db.BankAccounts.Where(x => x.UserId == owner).OrderBy(x => x.Name).ToListAsync();
    }
}
