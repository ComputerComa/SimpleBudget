using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace SimpleBudget.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : IdentityDbContext<ApplicationUser>(options)
{
    public DbSet<BudgetSettings> BudgetSettings => Set<BudgetSettings>();
    public DbSet<BankAccount> BankAccounts => Set<BankAccount>();
    public DbSet<RecurringBill> RecurringBills => Set<RecurringBill>();
    public DbSet<Bill> Bills => Set<Bill>();
    public DbSet<BankTransaction> BankTransactions => Set<BankTransaction>();
    public DbSet<PlaidItem> PlaidItems => Set<PlaidItem>();
    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<BudgetSettings>().HasIndex(x => x.UserId).IsUnique();
        b.Entity<Bill>().HasIndex(x => new { x.RecurringBillId, x.DueDate }).IsUnique();
        b.Entity<Bill>().HasIndex(x => x.TransactionId).IsUnique();
        b.Entity<BankTransaction>().HasIndex(x => x.PlaidTransactionId).IsUnique();
        b.Entity<BankAccount>().HasIndex(x => x.PlaidAccountId).IsUnique();
        b.Entity<PlaidItem>().HasIndex(x => x.ExternalItemId).IsUnique();
        b.Entity<ApiToken>().HasIndex(x => x.Hash).IsUnique();
        foreach (var entity in b.Model.GetEntityTypes().Where(t => typeof(OwnedEntity).IsAssignableFrom(t.ClrType)))
        {
            b.Entity(entity.ClrType).HasIndex(nameof(OwnedEntity.UserId));
            b.Entity(entity.ClrType).HasOne(typeof(ApplicationUser)).WithMany().HasForeignKey(nameof(OwnedEntity.UserId)).OnDelete(DeleteBehavior.Cascade);
        }
        foreach (var property in b.Model.GetEntityTypes().SelectMany(t => t.GetProperties()).Where(p => p.ClrType == typeof(decimal) || p.ClrType == typeof(decimal?)))
        {
            property.SetPrecision(18);
            property.SetScale(2);
        }
    }
}
