using System.Text.Json;
using GuildStash.Core.Analysis;

namespace GuildStash.Core;

public sealed class GuildSettings
{
    public string GuildId { get; set; } = "";          // each guild enters its own ID; data of different guilds is kept apart
    public string Language { get; set; } = "auto";     // auto | pl | en
    public bool CheckUpdates { get; set; } = true;
    public string LastUpdateCheck { get; set; } = "";
    public string? UpdateRepo { get; set; }            // "owner/name" override of AppInfo.UpdateRepo (for forks)
    public string? League { get; set; }
    public string? WatchFolder { get; set; }
    public bool WatchEnabled { get; set; }
    public bool DailyReminderEnabled { get; set; } = true;     // end-of-day nudge to export the stash history (no API exists)
    public string DailyReminderTime { get; set; } = "23:55";   // local time, HH:mm
    public string LastReminderDate { get; set; } = "";
    public double AssumedUtcOffsetHours { get; set; }   // how to read CSV timestamps that carry no zone
    public AlertThresholds Alerts { get; set; } = new();

    /// <summary>Accepts a bare ID or the whole address of the guild page and keeps only the numeric ID.</summary>
    public static string ExtractGuildId(string? text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text ?? "", @"\d{6,}");
        return m.Success ? m.Value : (text ?? "").Trim();
    }

    public static string DefaultDir => Environment.GetEnvironmentVariable("GUILDSTASH_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GuildStash");
    public static GuildSettings Load(string dir)
    {
        try { return JsonSerializer.Deserialize<GuildSettings>(File.ReadAllText(Path.Combine(dir, "settings.json"))) ?? new(); }
        catch { return new(); }
    }
    public void Save(string dir)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.json"), JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
