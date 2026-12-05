using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SimpleBudget.Data;

namespace SimpleBudget.Services;

public class TokenService(BudgetService budget)
{
    public static string Hash(string raw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    public Task<string> Create(string userId, string name, bool canWrite) => budget.Write(userId, db => {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120) throw new ArgumentException("Enter a token name (up to 120 characters).");
        var token = "sb_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        db.Add(new ApiToken { UserId = userId, Name = name, Hash = Hash(token), CanWrite = canWrite, ExpiresAt = DateTimeOffset.UtcNow.AddDays(90) });
        BudgetService.Audit(db, userId, "create_mcp_token", name);
        return Task.FromResult(token);
    });
    public Task<bool> Revoke(string userId, Guid id) => budget.Write(userId, async db => {
        var token = await db.ApiTokens.SingleAsync(x => x.Id == id && x.UserId == userId);
        db.Remove(token); BudgetService.Audit(db, userId, "revoke_mcp_token", id.ToString()); return true;
    });
}
