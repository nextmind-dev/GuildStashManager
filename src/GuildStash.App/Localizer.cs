using System.Windows;
using System.Windows.Controls;
using GuildStash.Core;

namespace GuildStash.App;

/// <summary>
/// Translates the static texts of a XAML tree once, after InitializeComponent (XAML keeps the Polish source text, which is
/// the lookup key of <see cref="Loc"/>). Texts that code sets later go through Loc.T/F themselves.
/// </summary>
internal static class Localizer
{
    public static void Apply(FrameworkElement root)
    {
        if (Loc.Lang == "pl") return;
        if (root is Window w) w.Title = Loc.T(w.Title);
        Walk(root);
    }

    private static void Walk(object node)
    {
        if (node is not DependencyObject d) return;
        switch (node)
        {
            case TextBlock tb when !System.Windows.Data.BindingOperations.IsDataBound(tb, TextBlock.TextProperty): tb.Text = Loc.T(tb.Text); break;
            case HeaderedContentControl h when h.Header is string hs: h.Header = Loc.T(hs); break;
            case ContentControl c when c.Content is string cs: c.Content = Loc.T(cs); break;
            case DataGrid g: foreach (var col in g.Columns) if (col.Header is string ch) col.Header = Loc.T(ch); break;
        }
        if (node is FrameworkElement fe)
        {
            if (fe.ToolTip is string tt) fe.ToolTip = Loc.T(tt);
            if (fe is TextBox { Tag: string tag } tbx) tbx.Tag = Loc.T(tag);       // watermark hints
        }
        foreach (var child in LogicalTreeHelper.GetChildren(d)) Walk(child);
    }
}
