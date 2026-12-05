using System.ComponentModel.DataAnnotations;

namespace SimpleBudget.Data;

public abstract class OwnedEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
}

public class BudgetSettings : OwnedEntity
{
    public DateOnly PaydayAnchor { get; set; } = DateOnly.FromDateTime(DateTime.UtcNow);
    public int PaycheckIntervalDays { get; set; } = 14;
    public decimal SavingsReserve { get; set; }
    public string TimeZone { get; set; } = "America/Chicago";
    public string Currency { get; set; } = "USD";
}

public class BankAccount : OwnedEntity
{
    [Required, MaxLength(120)] public string Name { get; set; } = "";
    public string? PlaidAccountId { get; set; }
    public Guid? PlaidItemId { get; set; }
    public string Type { get; set; } = "depository";
    public string Currency { get; set; } = "USD";
    public decimal CurrentBalance { get; set; }
    public decimal? AvailableBalance { get; set; }
    public bool IncludeInBudget { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public enum Frequency { Weekly, EveryTwoWeeks, Monthly, Quarterly, Yearly }
public class RecurringBill : OwnedEntity
{
    [Required, MaxLength(120)] public string Name { get; set; } = "";
    public decimal Amount { get; set; }
    public DateOnly StartDate { get; set; }
    public Frequency Frequency { get; set; } = Frequency.Monthly;
    public bool Active { get; set; } = true;
}

public class Bill : OwnedEntity
{
    public Guid RecurringBillId { get; set; }
    public string Name { get; set; } = "";
    public DateOnly DueDate { get; set; }
    public decimal Amount { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
    public Guid? TransactionId { get; set; }
}

public class BankTransaction : OwnedEntity
{
    public Guid AccountId { get; set; }
    public string? PlaidTransactionId { get; set; }
    public string? PendingTransactionId { get; set; }
    public string Name { get; set; } = "";
    public DateOnly Date { get; set; }
    // Plaid convention: positive is money leaving the account.
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "USD";
    public bool Pending { get; set; }
    public bool Removed { get; set; }
}

public class PlaidItem : OwnedEntity
{
    public string ExternalItemId { get; set; } = "";
    public string ProtectedAccessToken { get; set; } = "";
    public string? Cursor { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
    public string? Error { get; set; }
}

public class ApiToken : OwnedEntity
{
    public string Name { get; set; } = "";
    public string Hash { get; set; } = "";
    public bool CanWrite { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

public class AuditEntry : OwnedEntity
{
    public string Action { get; set; } = "";
    public string Detail { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
