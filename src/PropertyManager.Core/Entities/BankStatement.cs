namespace PropertyManager.Core.Entities;

/// <summary>A bank account's monthly statement balances and the imported entries checked against it.</summary>
public class BankStatement
{
    public int Id { get; set; }
    public int BankAccountId { get; set; }
    public DateOnly Month { get; set; }
    public decimal OpeningBalance { get; set; }
    public decimal ClosingBalance { get; set; }
    public bool Closed { get; set; }
    public int Revision { get; set; }
    public List<ImportedTransaction> Matched { get; set; } = [];
}
