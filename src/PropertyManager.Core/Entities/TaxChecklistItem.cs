namespace PropertyManager.Core.Entities;

public enum ChecklistStatus { Needed, Ready, Sent }

/// <summary>An owner's year-specific reminder, not an entry in the rental books.</summary>
public class TaxChecklistItem
{
    public int Id { get; set; }
    public int Year { get; set; }
    public string Title { get; set; } = "";
    public ChecklistStatus Status { get; set; }
    public List<TaxChecklistFile> Files { get; set; } = [];
}

/// <summary>A private attachment, never indexed by Ask or included in the ordinary rental packet.</summary>
public class TaxChecklistFile
{
    public int Id { get; set; }
    public int TaxChecklistItemId { get; set; }
    public string FileName { get; set; } = "";
    public string StorageKey { get; set; } = "";
    public bool IncludeInHandoff { get; set; }
}
