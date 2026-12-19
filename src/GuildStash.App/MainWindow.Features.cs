using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using GuildStash.Core;
using GuildStash.Core.Analysis;
using GuildStash.Core.Storage;
using Microsoft.Win32;

namespace GuildStash.App;

/// <summary>Version 1.1 features: activity chart, trends, player labels/alert rules, Excel export, backup/restore, theme.</summary>
public partial class MainWindow
{
    private List<FlowOp> _scope = [];                 // whole league with the same "hide moves" filter, for comparisons with earlier periods
    private TimeRange _range = new(RangeKind.AllLeague, null, null);

    // ---------- trends ----------
    private static string Delta(long now, long before)
    {
        if (before == 0) return now == 0 ? "0%" : Loc.T("wcześniej 0");
        var pct = (now - before) * 100.0 / before;
        return (pct >= 0 ? "+" : "") + pct.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%";
    }

    private string TrendNote(TrendInfo t) => !t.HasBaseline ? "" :
        Loc.F("W porównaniu z poprzednim okresem tej samej długości: wrzucono {0} ({1}), wyciągnięto {2} ({3}).", t.AddedNow, Delta(t.AddedNow, t.AddedBefore), t.RemovedNow, Delta(t.RemovedNow, t.RemovedBefore));

    // ---------- activity chart ----------
    private void OnChartSizeChanged(object s, SizeChangedEventArgs e) => DrawChart();

    private void DrawChart()
    {
        var c = ActivityChart; c.Children.Clear();
        double w = c.ActualWidth, h = c.ActualHeight;
        if (w < 80 || h < 40) return;
        var days = Timeline.Daily(_ranged, _tz);
        var muted = (Brush)FindResource("Muted");
        if (days.Count == 0)
        {
            ChartLegend.Inlines.Clear();
            var none = new TextBlock { Text = Loc.T("Brak danych z datą w wybranym okresie."), Foreground = muted, Margin = new Thickness(0, 30, 0, 0) };
            c.Children.Add(none); return;
        }
        var green = Theme.Brush(this, "4ADE80"); var red = Theme.Brush(this, "F87171");
        long max = Math.Max(1, days.Max(d => Math.Max(d.Added, d.Removed)));
        ChartLegend.Inlines.Clear();
        ChartLegend.Inlines.Add(new System.Windows.Documents.Run("■ ") { Foreground = green }); ChartLegend.Inlines.Add(Loc.T("wrzucono") + "   ");
        ChartLegend.Inlines.Add(new System.Windows.Documents.Run("■ ") { Foreground = red }); ChartLegend.Inlines.Add(Loc.T("wyciągnięto") + "   ");
        ChartLegend.Inlines.Add(Loc.F("(maks. {0} szt./dzień)", max));
        double plotH = h - 16, slot = w / days.Count, bw = Math.Max(1, Math.Min(18, slot * 0.38));
        for (int i = 0; i < days.Count; i++)
        {
            var d = days[i]; double x = i * slot + (slot - 2 * bw) / 2;
            void Bar(long v, Brush b, double dx)
            {
                if (v <= 0) return;
                var bh = Math.Max(2, plotH * v / max);
                var r = new Rectangle { Width = bw, Height = bh, Fill = b, RadiusX = 1.5, RadiusY = 1.5, IsHitTestVisible = false };
                Canvas.SetLeft(r, x + dx); Canvas.SetTop(r, plotH - bh); c.Children.Add(r);
            }
            Bar(d.Added, green, 0); Bar(d.Removed, red, bw);
            var hit = new Rectangle { Width = Math.Max(1, slot), Height = plotH, Fill = Brushes.Transparent, ToolTip = Loc.F("{0:yyyy-MM-dd}: wrzucono {1} szt., wyciągnięto {2} szt. ({3} op.)", d.Day, d.Added, d.Removed, d.Ops) };
            Canvas.SetLeft(hit, i * slot); Canvas.SetTop(hit, 0); c.Children.Add(hit);
        }
        var axis = new Line { X1 = 0, X2 = w, Y1 = plotH + 0.5, Y2 = plotH + 0.5, Stroke = (Brush)FindResource("Line"), StrokeThickness = 1 };
        c.Children.Add(axis);
        void Label(int idx, HorizontalAlignment al)
        {
            var t = new TextBlock { Text = days[idx].Day.ToString("MM-dd"), FontSize = 11, Foreground = muted };
            t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var cx = idx * slot + slot / 2; var left = al == HorizontalAlignment.Left ? 0 : al == HorizontalAlignment.Right ? w - t.DesiredSize.Width : cx - t.DesiredSize.Width / 2;
            Canvas.SetLeft(t, Math.Max(0, left)); Canvas.SetTop(t, plotH + 2); c.Children.Add(t);
        }
        Label(0, HorizontalAlignment.Left);
        if (days.Count > 6) Label(days.Count / 2, HorizontalAlignment.Center);
        if (days.Count > 1) Label(days.Count - 1, HorizontalAlignment.Right);
    }

    // ---------- player labels and alert rules ----------
    private string LabelText(string account)
    {
        var r = _cfg.RuleFor(account); if (r == null) return "";
        var mark = r.Mode switch { AlertMode.Muted => " 🔕", AlertMode.Relaxed => " ≈", _ => "" };
        return (r.Label + mark).Trim();
    }

    private void OnMemberRule(object s, RoutedEventArgs e)
    {
        if (MemberGrid.SelectedItem is MemberRow m) EditRule(m.Account); else Status.Text = Loc.T("Najpierw wybierz gracza.");
    }
    private void OnAlertRule(object s, RoutedEventArgs e)
    {
        if (AlertGrid.SelectedItem is AlertRow a) EditRule(a.Account); else Status.Text = Loc.T("Zaznacz alert.");
    }

    private void EditRule(string account)
    {
        var cur = _cfg.RuleFor(account) ?? new PlayerRule();
        var label = new TextBox { Text = cur.Label, MaxLength = 24, Padding = new Thickness(5), Margin = new Thickness(0, 4, 0, 10) };
        var mode = new ComboBox { ItemsSource = new[] { Loc.T("Normalnie"), Loc.F("Złagodzone (progi ×{0})", AlertEngine.RelaxedFactor), Loc.T("Wyciszone (bez alertów)") }, SelectedIndex = (int)cur.Mode, Margin = new Thickness(0, 4, 0, 10) };
        var until = new TextBox { Text = cur.MutedUntil, Padding = new Thickness(5), Margin = new Thickness(0, 4, 0, 14), ToolTip = Loc.T("Puste = do odwołania") };
        var ok = new Button { Content = Loc.T("Zapisz"), IsDefault = true, Padding = new Thickness(14, 5, 14, 5), HorizontalAlignment = HorizontalAlignment.Right, Style = (Style)FindResource("PrimaryBtn"), Margin = new Thickness(0) };
        var fg = (Brush)FindResource("Text");
        TextBlock L(string t) => new() { Text = t, Foreground = fg, TextWrapping = TextWrapping.Wrap };
        var w = new Window
        {
            Title = Loc.T("Etykieta i alerty"), Width = 440, SizeToContent = SizeToContent.Height, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, Background = (Brush)FindResource("Bg"),
            Content = new StackPanel
            {
                Margin = new Thickness(14),
                Children =
                {
                    new TextBlock { Text = account, FontWeight = FontWeights.SemiBold, FontSize = 15, Foreground = fg, Margin = new Thickness(0, 0, 0, 10) },
                    L(Loc.T("Etykieta (np. oficer, nowy, alt):")), label,
                    L(Loc.T("Alerty dla tego gracza:")), mode,
                    L(Loc.T("Wyciszone do (RRRR-MM-DD, włącznie):")), until, ok,
                },
            },
        };
        ok.Click += (_, _) =>
        {
            if (mode.SelectedIndex == (int)AlertMode.Muted && until.Text.Trim().Length > 0 &&
                !DateTime.TryParseExact(until.Text.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
            { until.BorderBrush = Brushes.IndianRed; until.ToolTip = Loc.T("Użyj formatu RRRR-MM-DD"); return; }
            w.DialogResult = true;
        };
        if (w.ShowDialog() != true) return;
        var m = (AlertMode)Math.Max(0, mode.SelectedIndex);
        _cfg.SetRule(account, new PlayerRule { Label = label.Text.Trim(), Mode = m, MutedUntil = m == AlertMode.Muted ? until.Text.Trim() : "" });
        _cfg.Save(_dir); Refresh();
        Status.Text = Loc.F("Zapisano ustawienia gracza {0}.", account);
    }

    // ---------- Excel export ----------
    private void OnExportExcel(object s, RoutedEventArgs e)
    {
        if (_ranged.Count == 0) { Status.Text = Loc.T("Brak danych do wyeksportowania."); return; }
        var dlg = new SaveFileDialog { FileName = Loc.T("stash") + $"-{DateTime.Now:yyyyMMdd}.xlsx", Filter = "Excel|*.xlsx" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var members = _stats.OrderByDescending(m => m.TotalOps).Select(m => new object?[] { m.Account, _cfg.LabelFor(m.Account), m.AddUnits, m.RemoveUnits, m.Balance, m.AddOps, m.RemoveOps, m.ModifyOps,
                m.TookOthersOps, m.TookOwnOps, m.TookUnknownOps, m.LastActivityUtc == null ? "" : Local(m.LastActivityUtc) }).ToList();
            var items = StatsCalculator.ByPlayerAndItem(_ranged).Select(r => new object?[] { r.Account, r.Item, r.AddUnits, r.RemoveUnits, r.Net, r.AddOps, r.RemoveOps }).ToList();
            var hist = _ranged.OrderBy(v => v.Op.TimeUtc).Select(v => new object?[] { Local(v.Op.TimeUtc, v.Op.HasExactTime), v.Op.Account, _cfg.LabelFor(v.Op.Account), v.Op.League, v.Op.Stash, v.Op.Item, v.Units,
                v.Op.Quantity, ActionLabel(v.Op.Action), v.Op.X, v.Op.Y, v.Flow?.InternalMove == true ? Loc.T("tak") : "", v.Op.Action == OpAction.Removed ? OriginText(v) : "", v.Op.SourceFile }).ToList();
            XlsxWriter.Write(dlg.FileName, [
                new XlsxSheet(Loc.T("Członkowie"), [Loc.T("Gracz"), Loc.T("Etykieta"), Loc.T("Wrzucił"), Loc.T("Wyciągnął"), Loc.T("Bilans"), Loc.T("Op. wrzucenia"), Loc.T("Op. wyciągnięcia"), Loc.T("Zmiany stosu"),
                    Loc.T("Cudzych"), Loc.T("Własnych"), Loc.T("Nieznanych"), Loc.T("Ostatnio")], members),
                new XlsxSheet(Loc.T("Gracz × przedmiot"), [Loc.T("Gracz"), Loc.T("Przedmiot"), Loc.T("Wrzucił"), Loc.T("Wyciągnął"), Loc.T("Netto"), Loc.T("Op. wrzucenia"), Loc.T("Op. wyciągnięcia")], items),
                new XlsxSheet(Loc.T("Historia"), [Loc.T("Czas"), Loc.T("Gracz"), Loc.T("Etykieta"), Loc.T("Liga"), Loc.T("Zakładka"), Loc.T("Przedmiot"), Loc.T("Szt."), Loc.T("Ilość w logu"), Loc.T("Operacja"), "X", "Y",
                    Loc.T("Przesunięcie"), Loc.T("Czyj przedmiot"), Loc.T("Plik źródłowy")], hist),
            ]);
            Status.Text = Loc.F("Zapisano: {0}", dlg.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Status.Text = Loc.T("Nie można zapisać pliku: ") + ex.Message; }
    }

    // ---------- backup / restore ----------
    private void OnBackup(object s, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { FileName = $"GuildStash-backup-{DateTime.Now:yyyyMMdd}.zip", Filter = "ZIP|*.zip" };
        if (dlg.ShowDialog() != true) return;
        try { BackupService.Create(_db, _dir, dlg.FileName); Status.Text = Loc.F("Kopia zapasowa zapisana: {0}", dlg.FileName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { Status.Text = Loc.T("Nie udało się utworzyć kopii: ") + ex.Message; }
    }

    private void OnRestore(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "ZIP|*.zip", Title = Loc.T("Wybierz kopię zapasową") };
        if (dlg.ShowDialog() != true) return;
        if (MessageBox.Show(Loc.T("Przywrócenie zastąpi bieżącą historię i ustawienia danymi z kopii. Bieżąca baza zostanie zachowana obok jako plik .bak. Program uruchomi się ponownie. Kontynuować?"),
                AppInfo.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { BackupService.StageRestore(dlg.FileName, _dir); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { Status.Text = Loc.T("To nie jest poprawna kopia zapasowa: ") + ex.Message; return; }
        RestartApp();
    }

    // ---------- theme ----------
    private void InitThemeBox()
    {
        ThemeBox.ItemsSource = new[] { Loc.T("Ciemny"), Loc.T("Jasny") };
        ThemeBox.SelectedIndex = Theme.Normalize(_cfg.Theme) == Theme.Light ? 1 : 0;
        ThemeBox.SelectionChanged += (_, _) =>
        {
            var t = ThemeBox.SelectedIndex == 1 ? Theme.Light : Theme.Dark;
            if (t == Theme.Normalize(_cfg.Theme)) return;
            _cfg.Theme = t; _cfg.Save(_dir); Theme.Apply(Resources, t);
            DrawChart(); Refresh();                      // code-built visuals (chart, freshness colour) take brushes at creation time
        };
    }
}
