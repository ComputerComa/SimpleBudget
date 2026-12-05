using SimpleBudget.Data;

namespace SimpleBudget.Services;

public static class BudgetMath
{
    public static (DateOnly Start, DateOnly End) PayPeriod(DateOnly today, DateOnly anchor, int interval)
    {
        if (interval is < 1 or > 366) throw new ArgumentException("Pay interval must be 1–366 days.");
        var periods = (int)Math.Floor((today.DayNumber - anchor.DayNumber) / (double)interval);
        var start = anchor.AddDays(periods * interval);
        return (start, start.AddDays(interval));
    }

    public static DateOnly Occurrence(RecurringBill recurring, int index) => recurring.Frequency switch
    {
        Frequency.Weekly => recurring.StartDate.AddDays(index * 7),
        Frequency.EveryTwoWeeks => recurring.StartDate.AddDays(index * 14),
        Frequency.Monthly => recurring.StartDate.AddMonths(index),
        Frequency.Quarterly => recurring.StartDate.AddMonths(index * 3),
        Frequency.Yearly => recurring.StartDate.AddYears(index),
        _ => throw new ArgumentException("Unknown frequency.")
    };

    public static void Money(decimal amount, bool allowNegative = false)
    {
        if ((!allowNegative && amount < 0) || Math.Abs(amount) > 999_999_999m || decimal.Round(amount, 2) != amount)
            throw new ArgumentException("Enter a valid amount with at most two decimal places.");
    }
}
