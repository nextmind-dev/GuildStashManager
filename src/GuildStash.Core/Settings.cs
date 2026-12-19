using System.Text.Json;
using GuildStash.Core.Analysis;

namespace GuildStash.Core;

public sealed class GuildSettings
{
    public string GuildId { get; set; } = "";          // each guild enters its own ID; data of different guilds is kept apart
    public string Language { get; set; } = "auto";     // auto | pl | en
    public bool CheckUpdates { get; set; } = true;
    /// <summary>Folders the admin confirmed once; only there are GGG-format exports imported without asking again.</summary>
    public List<string> TrustedFolders { get; set; } = [];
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
    public string Theme { get; set; } = "dark";          // dark | light
    /// <summary>Per-player labels and alert modes, keyed by lower-case account name.</summary>
    public Dictionary<string, PlayerRule> PlayerRules { get; set; } = [];

    public PlayerRule? RuleFor(string account) => PlayerRules.GetValueOrDefault(account.ToLowerInvariant());
    public string LabelFor(string account) => RuleFor(account)?.Label ?? "";
    public void SetRule(string account, PlayerRule rule)
    {
        var k = account.ToLowerInvariant();
        if (rule.IsEmpty) PlayerRules.Remove(k); else PlayerRules[k] = rule;
    }

    /// <summary>Accepts a bare ID or the whole address of the guild page and keeps only the numeric ID.</summary>
    public static string ExtractGuildId(string? text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text ?? "", @"\d{6,}");
        return m.Success ? m.Value : (text ?? "").Trim();
    }

    public static string NormalizeFolder(string path) => Path.GetFullPath(path).TrimEnd('\\', '/').ToLowerInvariant();
    public bool IsTrusted(string folder) => TrustedFolders.Contains(NormalizeFolder(folder));
    public void Trust(string folder) { var n = NormalizeFolder(folder); if (!TrustedFolders.Contains(n)) TrustedFolders.Add(n); }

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
