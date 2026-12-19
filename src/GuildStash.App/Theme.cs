using System.Windows;
using System.Windows.Media;

namespace GuildStash.App;

/// <summary>
/// Colour themes. The XAML refers to every colour through a DynamicResource (named brushes and T_RRGGBB keys named after the
/// dark value), so switching replaces the brushes in the window's resources and the whole UI follows without a restart.
/// </summary>
public static class Theme
{
    public const string Dark = "dark", Light = "light";

    // dark hex -> light hex (the dark values are the ones written in MainWindow.xaml)
    private static readonly Dictionary<string, string> LightMap = new()
    {
        ["12151C"] = "F3F4F7", ["1B202B"] = "FFFFFF", ["232A38"] = "E8EBF1", ["2C3445"] = "D5DAE3", ["E6E8EE"] = "1C2230", ["8E97A8"] = "5C667A",
        ["C9A24B"] = "B5862A", ["0D1017"] = "E3E7EE", ["2F3F63"] = "CFDBF5", ["11151C"] = "FFFFFF", ["3A4356"] = "B9C1D0", ["4F6AA8"] = "9DB6EE",
        ["1A1405"] = "1A1405", ["D6DAE3"] = "2A3142", ["252C3B"] = "E3E7EE", ["6F7889"] = "8A93A5", ["4A5368"] = "AEB7C8", ["3A2F14"] = "F6E9C4",
        ["242B39"] = "E3E7EE", ["1F2531"] = "F5F7FA", ["262E3D"] = "E8EBF1", ["C9CFDB"] = "3A4358", ["343D50"] = "D5DAE3", ["16301F"] = "DDF3E4",
        ["3A1C21"] = "F9DEE0", ["3A3319"] = "FBF0C9", ["161A23"] = "EDF0F5", ["F3E3B3"] = "4A3A0C", ["4ADE80"] = "15803D", ["F87171"] = "B91C1C", ["FBBF24"] = "B45309",
    };
    private static readonly Dictionary<string, string> NamedDark = new()
    {
        ["Bg"] = "12151C", ["Surface"] = "1B202B", ["Surface2"] = "232A38", ["Line"] = "2C3445", ["Text"] = "E6E8EE", ["Muted"] = "8E97A8",
        ["Gold"] = "C9A24B", ["Navy"] = "0D1017", ["Select"] = "2F3F63",
    };

    public static string Normalize(string? t) => string.Equals(t, Light, StringComparison.OrdinalIgnoreCase) ? Light : Dark;

    public static void Apply(ResourceDictionary res, string theme)
    {
        bool light = Normalize(theme) == Light;
        static SolidColorBrush B(string hex) => new((Color)ColorConverter.ConvertFromString("#" + hex));
        foreach (var (dark, lightHex) in LightMap) res["T_" + dark] = B(light ? lightHex : dark);
        foreach (var (name, dark) in NamedDark) res[name] = B(light ? LightMap[dark] : dark);
    }

    /// <summary>Looks up a theme colour by its dark hex (e.g. the "fresh" green), so code-behind follows the active theme.</summary>
    public static Brush Brush(FrameworkElement owner, string darkHex) => (Brush)owner.FindResource("T_" + darkHex);
}
