using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PropertyManager.Core.Data;
using PropertyManager.Core.Entities;
using PropertyManager.Core.Import;
using PropertyManager.Core.Reports;
using PropertyManager.Core.Services;

namespace PropertyManager.Tests;

public sealed class ImportServiceTests : IDisposable
{
    private const string BusinessCsv = """
        Details,Posting Date,Description,Amount,Type,Balance,Check or Slip #
        CREDIT,02/02/2026,"ONLINE TRANSFER FROM CHK ...1234",13400.00,ACCT_XFER,20000.00,,
        DEBIT,02/10/2026,"PEPCO BILL PAY",-182.33,ACH_DEBIT,19817.67,,
        DEBIT,02/09/2026,"WILBUR LAWN CARE",-180.00,ACH_DEBIT,19637.67,,
        DEBIT,02/15/2026,"HOME DEPOT #2501",-125.40,DEBIT_CARD,19512.27,,
        """;

    private const string ZelleCsv = """
        Date,Description,Amount
        02/01/2026,"Zelle payment from JANE SAMPLE Conf# 1",4500.00
        02/01/2026,"Zelle payment from SOMEONE ELSE Conf# 2",50.00
        02/02/2026,"Online transfer to CHK ...9999",-13400.00
        02/05/2026,"Zelle payment to WILBUR GREEN",-180.00
        """;

    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly TestDbContextFactory dbFactory;
    private readonly ImportService service;

    public ImportServiceTests()
    {
        connection.Open();
        dbFactory = new TestDbContextFactory(new DbContextOptionsBuilder<PropertyManagerDbContext>().UseSqlite(connection).Options);
        using var db = dbFactory.CreateDbContext();
        db.Database.Migrate();
        DbSeeder.SeedAsync(db).GetAwaiter().GetResult();
        service = new ImportService(dbFactory, TimeProvider.System);
    }

    public void Dispose() => connection.Dispose();

    private async Task<(Unit TaylorA, Lease Lease)> SetUpTenantAsync()
    {
        await using var db = dbFactory.CreateDbContext();
        var taylorA = await db.Units.Include(u => u.Property).SingleAsync(u => u.Property!.Name == "1354 Taylor St NW" && u.Label == "A");
        var lease = new Lease { Unit = taylorA, Tenants = [new Tenant { FirstName = "Jane", LastName = "Sample" }], StartDate = new(2024, 1, 1), MonthlyRent = 4500m };
        db.Leases.Add(lease);
        // Wilbur's lawn bill, entered by hand from his text and paid by personal Zelle.
        db.Expenses.Add(new Expense { PropertyId = taylorA.PropertyId, Date = new(2026, 2, 4), Category = ExpenseCategory.CleaningAndMaintenance, Amount = 180m, Description = "Lawn", PaidWith = PaymentMethod.Zelle });
        db.CategorizationRules.Add(new CategorizationRule { MatchText = "PEPCO", Kind = TransactionKind.Expense, PropertyId = taylorA.PropertyId, Category = ExpenseCategory.Utilities });
        await db.SaveChangesAsync();
        return (taylorA, lease);
    }

    private async Task<List<ImportRow>> PrepareAsync(BankAccount account, string csv)
    {
        var rows = CsvParser.Parse(csv);
        var (headers, start) = BankCsvReader.FindHeader(rows);
        var detected = BankCsvReader.DetectColumns(headers, rows, start);
        account.DateColumn = detected.DateColumn;
        account.DescriptionColumn = detected.DescriptionColumn;
        account.AmountColumn = detected.AmountColumn;
        var parsed = BankCsvReader.Read(csv, account);
        return await service.PrepareAsync(account, parsed.Rows, await service.LoadContextAsync());
    }

    [Fact]
    public async Task ZelleAccount_MatchesTenantRent_AndSkipsTransfersAndPersonalSpending()
    {
        var (_, lease) = await SetUpTenantAsync();
        var account = new BankAccount { Name = "Personal (Zelle)", IsRentalOnly = false };

        var rows = await PrepareAsync(account, ZelleCsv);

        Assert.Equal(TransactionKind.RentPayment, rows[0].Kind);
        Assert.Equal(lease.Id, rows[0].LeaseId);
        Assert.Equal(TransactionKind.Ignored, rows[1].Kind);
        Assert.Equal(TransactionKind.Transfer, rows[2].Kind);
        Assert.Equal(TransactionKind.Ignored, rows[3].Kind);

        var summary = await service.CommitAsync(account, rows);
        Assert.Equal(new ImportSummary(0, 1, 1, 2), summary);

        await using var db = dbFactory.CreateDbContext();
        var payment = await db.RentPayments.SingleAsync();
        Assert.Equal(4500m, payment.Amount);
        Assert.Equal(RentPaymentMethod.Zelle, payment.Method);
    }

    [Fact]
    public async Task BusinessAccount_AppliesRules_FlagsDuplicates_AndRequiresProperty()
    {
        var (taylorA, _) = await SetUpTenantAsync();
        var account = new BankAccount { Name = "Business checking" };

        var rows = await PrepareAsync(account, BusinessCsv);

        Assert.Equal(TransactionKind.Transfer, rows[0].Kind);
        Assert.Equal((TransactionKind.Expense, ExpenseCategory.Utilities, taylorA.PropertyId), (rows[1].Kind, rows[1].Category, rows[1].PropertyId));
        Assert.Equal(TransactionKind.Ignored, rows[2].Kind);
        Assert.StartsWith("Possible duplicate", rows[2].Reason);
        Assert.Equal(TransactionKind.Expense, rows[3].Kind);
        Assert.Equal(PaymentMethod.Card, rows[3].PaidWith);
        Assert.Equal("Choose a property.", rows[3].Problem);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CommitAsync(account, rows));

        rows[3].PropertyId = taylorA.PropertyId;
        rows[3].Category = ExpenseCategory.Supplies;
        Assert.Equal(new ImportSummary(2, 0, 1, 1), await service.CommitAsync(account, rows));

        await using var db = dbFactory.CreateDbContext();
        var homeDepot = await db.Expenses.SingleAsync(e => e.Description == "HOME DEPOT #2501");
        Assert.Equal(125.40m, homeDepot.Amount);
        Assert.Equal(ExpenseCategory.Supplies, homeDepot.Category);
        Assert.Equal(PaymentMethod.Card, homeDepot.PaidWith);
    }

    [Fact]
    public async Task Vendor1099_uses_reviewed_methods_and_flags_unconfirmed_service_payments()
    {
        await using var db = dbFactory.CreateDbContext();
        var vendor = db.Vendors.Add(new Vendor { Name = "Test Electrician" }).Entity;
        await db.SaveChangesAsync();
        var account = new BankAccount { Name = "Checking" };
        var rows = await PrepareAsync(account, """
            Date,Description,Amount,Type
            03/01/2026,Test Electrician visit,-2200,ACH_DEBIT
            03/02/2026,Test Electrician repair,-1700,ACH_DEBIT
            03/03/2026,Test Electrician work,-500,DEBIT
            """);
        foreach (var row in rows)
        {
            row.Shared = true;
            row.Category = ExpenseCategory.Repairs;
        }
        Assert.Equal(PaymentMethod.BankTransfer, rows[0].PaidWith);
        rows[0].PaidWith = PaymentMethod.Card;
        Assert.Null(rows[2].PaidWith);
        await service.CommitAsync(account, rows);

        var report = new Form1099Report(dbFactory);
        var result = (await report.GetAsync(2026)).Single(r => r.Vendor.Id == vendor.Id);
        Assert.Equal((1700m, 2200m, 500m), (result.Reportable, result.PaidByCard, result.UnconfirmedAmount));
        Assert.False(result.Needs1099);
        Assert.True(result.ReviewMethods);
        Assert.Contains("Review payment methods", System.Text.Encoding.UTF8.GetString(await report.CsvAsync(2026)));
    }

    [Fact]
    public async Task Reconcile_statement_with_signed_activity_including_ignored_rows_and_transfers()
    {
        await SetUpTenantAsync();
        var account = new BankAccount { Name = "Checking", IsRentalOnly = false };
        await service.CommitAsync(account, await PrepareAsync(account, ZelleCsv));
        var other = new BankAccount { Name = "Other", IsRentalOnly = false };
        await service.CommitAsync(other, await PrepareAsync(other, ZelleCsv));
        var statements = new StatementReconciliation(dbFactory);
        var month = new DateOnly(2026, 2, 1);
        var draft = await statements.LoadAsync(account.Id, month);
        Assert.Equal(4, draft.Entries.Count);
        draft.Statement.OpeningBalance = 10_000m;
        draft.Statement.ClosingBalance = 970m;
        draft.Matches.Add(draft.Entries.Single(t => t.Kind == TransactionKind.RentPayment).Id);
        Assert.Equal(-13_530m, draft.Difference);
        await statements.SaveAsync(draft, close: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => statements.SaveAsync(draft, close: true));

        var saved = await statements.LoadAsync(account.Id, month);
        Assert.Equal(draft.Matches, saved.Matches);
        await Assert.ThrowsAsync<InvalidOperationException>(() => statements.SaveAsync(saved, close: true));
        saved.Matches.UnionWith(saved.Entries.Select(t => t.Id));
        saved.Statement.ClosingBalance += 0.01m;
        await Assert.ThrowsAsync<InvalidOperationException>(() => statements.SaveAsync(saved, close: true));
        saved.Statement.ClosingBalance -= 0.01m;
        await statements.SaveAsync(saved, close: true);

        var closed = await statements.LoadAsync(account.Id, month);
        Assert.True(closed.Statement.Closed);
        Assert.True(closed.Balanced);
        var next = await statements.LoadAsync(account.Id, month.AddMonths(1));
        Assert.Empty(next.Entries);
        Assert.Equal(970m, next.Statement.OpeningBalance);
        Assert.Empty((await statements.LoadAsync(other.Id, month)).Matches);

        await statements.SaveAsync(closed, close: false);
        Assert.False((await statements.LoadAsync(account.Id, month)).Statement.Closed);
    }

    [Fact]
    public async Task Reconciliation_requires_reloading_when_a_missing_transaction_is_imported()
    {
        var account = new BankAccount { Name = "Personal", IsRentalOnly = false };
        await service.CommitAsync(account, await PrepareAsync(account, "Date,Description,Amount\n02/01/2026,Deposit,10"));
        var statements = new StatementReconciliation(dbFactory);
        var draft = await statements.LoadAsync(account.Id, new(2026, 2, 1));
        draft.Matches.Add(draft.Entries.Single().Id);
        draft.Statement.ClosingBalance = 10;
        await service.CommitAsync(account, await PrepareAsync(account, "Date,Description,Amount\n02/02/2026,Withdrawal,-2"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => statements.SaveAsync(draft, close: true));
        Assert.False((await statements.LoadAsync(account.Id, new(2026, 2, 1))).Statement.Closed);
    }

    [Fact]
    public async Task ReimportingSameFile_MarksEveryRowAlreadyImported()
    {
        await SetUpTenantAsync();
        var account = new BankAccount { Name = "Personal (Zelle)", IsRentalOnly = false };
        await service.CommitAsync(account, await PrepareAsync(account, ZelleCsv));

        await using (var db = dbFactory.CreateDbContext())
        {
            account = await db.BankAccounts.SingleAsync();
        }
        var again = await PrepareAsync(account, ZelleCsv);

        Assert.All(again, r => Assert.True(r.AlreadyImported));
        Assert.Equal(new ImportSummary(0, 0, 0, 0), await service.CommitAsync(account, again));
    }

    private sealed class TestDbContextFactory(DbContextOptions<PropertyManagerDbContext> options)
        : IDbContextFactory<PropertyManagerDbContext>
    {
        public PropertyManagerDbContext CreateDbContext() => new(options);
    }
}
