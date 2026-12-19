using System.Globalization;

namespace GuildStash.Core;

/// <summary>
/// Minimal gettext-style localisation. The Polish source text is the key, so the code stays readable and Polish is the
/// zero-cost default; <see cref="En"/> holds the English translations. Missing keys fall back to the Polish text.
/// Language changes take effect after a restart (the UI is translated once at start-up).
/// </summary>
public static partial class Loc
{
    public static string Lang { get; set; } = "pl";

    /// <summary>Resolves a settings value ("auto", "pl", "en") to a concrete language.</summary>
    public static string Resolve(string? setting, CultureInfo? ui = null) => setting?.ToLowerInvariant() switch
    {
        "pl" => "pl",
        "en" => "en",
        _ => (ui ?? CultureInfo.CurrentUICulture).TwoLetterISOLanguageName == "pl" ? "pl" : "en",
    };

    public static string T(string pl) => Lang == "en" && En.TryGetValue(pl, out var e) ? e : pl;

    public static string F(string pl, params object?[] args) => string.Format(CultureInfo.CurrentCulture, T(pl), args);
}
