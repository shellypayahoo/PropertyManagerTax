using PropertyManager.Core.Import;

namespace PropertyManager.Tests;

/// <summary>The bank import spots a mortgage payment history and points to the mortgage import.</summary>
public class MortgageDetectionTests
{
    [Theory]
    [InlineData("Transaction Date,Description,Total Amount,Principal,Interest,Escrow")]
    [InlineData("Date,Type,Amount,Principal Paid,Interest Paid,Escrow,Principal Balance")]
    public void LenderHistoryIsRecognized(string header) =>
        Assert.True(MortgageCsvReader.LooksLikeMortgageHistory(header.Split(',')));

    [Theory]
    [InlineData("Posting Date,Description,Amount,Type,Balance")]
    [InlineData("Date,Description,Debit,Credit")]
    // Only a balance column mentions principal, as some bank statements for a loan account do.
    [InlineData("Date,Description,Amount,Principal Balance,Interest")]
    public void BankStatementIsNot(string header) =>
        Assert.False(MortgageCsvReader.LooksLikeMortgageHistory(header.Split(',')));
}
