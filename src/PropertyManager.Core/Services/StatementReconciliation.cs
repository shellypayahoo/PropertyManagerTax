using Microsoft.EntityFrameworkCore;
using PropertyManager.Core.Data;
using PropertyManager.Core.Entities;

namespace PropertyManager.Core.Services;

/// <summary>One month's imported bank activity and the owner's reconciliation, with signed inflows and outflows.</summary>
public record StatementReview(BankStatement Statement, List<ImportedTransaction> Entries, HashSet<int> Matches)
{
    public decimal MatchedActivity => Entries.Where(t => Matches.Contains(t.Id)).Sum(t => t.Amount);
    public decimal Difference => Statement.ClosingBalance - (Statement.OpeningBalance + MatchedActivity);
    public bool Balanced => Difference == 0 && Entries.All(t => Matches.Contains(t.Id));
}

/// <summary>Loads, saves and closes monthly bank statements without changing the imported transactions or books.</summary>
public class StatementReconciliation(IDbContextFactory<PropertyManagerDbContext> factory)
{
    public async Task<StatementReview> LoadAsync(int accountId, DateOnly month)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await ReadAsync(db, accountId, month);
    }

    private static async Task<StatementReview> ReadAsync(PropertyManagerDbContext db, int accountId, DateOnly date)
    {
        var month = RentPayment.MonthOf(date);
        if (!await db.BankAccounts.AnyAsync(a => a.Id == accountId && !a.IsMortgage))
            throw new InvalidOperationException("Choose a bank account, not a mortgage account.");
        var statement = await db.BankStatements.Include(s => s.Matched)
            .SingleOrDefaultAsync(s => s.BankAccountId == accountId && s.Month == month);
        if (statement is null)
        {
            var previous = month == DateOnly.MinValue ? (DateOnly?)null : month.AddMonths(-1);
            var opening = await db.BankStatements.Where(s => s.BankAccountId == accountId && s.Month == previous && s.Closed)
                .Select(s => (decimal?)s.ClosingBalance).SingleOrDefaultAsync();
            statement = new() { BankAccountId = accountId, Month = month, OpeningBalance = opening ?? 0m };
        }
        var end = new DateOnly(month.Year, month.Month, DateTime.DaysInMonth(month.Year, month.Month));
        var entries = await db.ImportedTransactions.Where(t => t.BankAccountId == accountId && t.Date >= month && t.Date <= end)
            .OrderBy(t => t.Date).ThenBy(t => t.Id).ToListAsync();
        return new(statement, entries, statement.Matched.Select(t => t.Id).ToHashSet());
    }

    public async Task SaveAsync(StatementReview draft, bool close)
    {
        var input = draft.Statement;
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var current = await ReadAsync(db, input.BankAccountId, input.Month);
        var statement = current.Statement;
        if (statement.Revision != input.Revision || !draft.Entries.Select(t => t.Id).SequenceEqual(current.Entries.Select(t => t.Id)))
            throw new InvalidOperationException("The statement or imported entries changed. Reload this month before saving.");
        if (statement.Closed && close)
            throw new InvalidOperationException("This month is already closed.");
        if (!statement.Closed)
        {
            if (decimal.Round(input.OpeningBalance, 2) != input.OpeningBalance || decimal.Round(input.ClosingBalance, 2) != input.ClosingBalance)
                throw new InvalidOperationException("Enter balances in dollars and cents.");
            if (!draft.Matches.IsSubsetOf(current.Entries.Select(t => t.Id)))
                throw new InvalidOperationException("Only entries from this account and month can be matched.");
            statement.OpeningBalance = input.OpeningBalance;
            statement.ClosingBalance = input.ClosingBalance;
            current.Matches.Clear();
            current.Matches.UnionWith(draft.Matches);
            if (close && !current.Balanced)
                throw new InvalidOperationException("Match every entry and resolve the difference before closing this month.");
            statement.Matched = current.Entries.Where(t => current.Matches.Contains(t.Id)).ToList();
        }
        statement.Closed = close;
        statement.Revision++;
        if (statement.Id == 0) db.BankStatements.Add(statement);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }
}
