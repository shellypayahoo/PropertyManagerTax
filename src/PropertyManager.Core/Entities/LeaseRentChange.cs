namespace PropertyManager.Core.Entities;

/// <summary>The monthly rent from the first of a month until the lease's next rent change.</summary>
public class LeaseRentChange
{
    public int LeaseId { get; set; }
    public DateOnly EffectiveMonth { get; set; }
    public decimal Amount { get; set; }
}
