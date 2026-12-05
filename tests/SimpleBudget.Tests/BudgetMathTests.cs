using SimpleBudget.Data;
using SimpleBudget.Services;

namespace SimpleBudget.Tests;

public class BudgetMathTests
{
    [Theory]
    [InlineData("2026-12-04", "2026-12-04", "2026-12-18")]
    [InlineData("2026-12-17", "2026-12-04", "2026-12-18")]
    [InlineData("2026-12-18", "2026-12-18", "2027-01-01")]
    [InlineData("2026-12-03", "2026-11-20", "2026-12-04")]
    public void PaydayIsAnExclusiveBoundary(string today, string start, string end)
    {
        var result = BudgetMath.PayPeriod(DateOnly.Parse(today), new(2026, 12, 4), 14);
        Assert.Equal(DateOnly.Parse(start), result.Start);
        Assert.Equal(DateOnly.Parse(end), result.End);
    }

    [Fact] public void MonthlyRecurrenceDoesNotDriftAfterFebruary()
    {
        var rule = new RecurringBill { StartDate = new(2024, 1, 31), Frequency = Frequency.Monthly };
        Assert.Equal(new DateOnly(2024, 2, 29), BudgetMath.Occurrence(rule, 1));
        Assert.Equal(new DateOnly(2024, 3, 31), BudgetMath.Occurrence(rule, 2));
        rule.Frequency = Frequency.Yearly; rule.StartDate = new(2024, 2, 29);
        Assert.Equal(new DateOnly(2025, 2, 28), BudgetMath.Occurrence(rule, 1));
        Assert.Equal(new DateOnly(2028, 2, 29), BudgetMath.Occurrence(rule, 4));
    }

    [Theory]
    [InlineData(-1)] [InlineData(1.001)] [InlineData(1000000000)]
    public void InvalidMoneyIsRejected(double value) => Assert.Throws<ArgumentException>(() => BudgetMath.Money((decimal)value));
}
