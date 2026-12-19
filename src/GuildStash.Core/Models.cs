namespace GuildStash.Core;

public enum OpAction { Added, Removed, Modified, Unknown }

/// <summary>One stash-log row. Time is null when the export has no (parseable) timestamp - never invented.</summary>
public sealed class GuildOp
{
    public string Key { get; set; } = "";          // fingerprint#occurrence, primary key
    public string Fingerprint { get; set; } = "";
    public string GuildId { get; set; } = "";
    public string League { get; set; } = "";
    public DateTime? TimeUtc { get; set; }
    public bool HasExactTime { get; set; }          // false when only a date (or nothing) was available
    public string Account { get; set; } = "";
    public string Stash { get; set; } = "";
    public string Item { get; set; } = "";
    public long? Quantity { get; set; }
    public bool QuantityApprox { get; set; }        // e.g. "27.2K"
    public OpAction Action { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    public string SourceFile { get; set; } = "";
    public string SourceId { get; set; } = "";      // GGG entry id when the export has one
}

public sealed record ImportResult(string File, int RowsRead, int RowsInserted, int RowsDuplicate, int RowsSkipped,
    IReadOnlyList<string> Warnings, int RowsConflict = 0);

public sealed class ImportException(string message) : Exception(message);
