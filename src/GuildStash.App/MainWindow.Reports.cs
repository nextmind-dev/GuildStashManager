using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GuildStash.Core;
using GuildStash.Core.Analysis;
using GuildStash.Core.Import;
using GuildStash.Core.Storage;
using Microsoft.Win32;

namespace GuildStash.App;

/// <summary>MainWindow: review notes, reports and CSV export.</summary>
public partial class MainWindow
{
    // ---------- review / notes ----------
    private void OnReviewOp(object s, RoutedEventArgs e)
    {
        var rows = HistGrid.SelectedItems.OfType<HistRow>().ToList();
        if (rows.Count == 0) { Status.Text = Loc.T("Zaznacz jedną lub więcej operacji w tabeli (Ctrl/Shift)."); return; }
        if (Prompt(Loc.F("Oznaczasz {0} operacji jako sprawdzone. Notatka (opcjonalnie):", rows.Count), rows.Count == 1 ? rows[0].Note : "") is { } note)
        { foreach (var r in rows) _db.SetReview(r.Op.Key, true, note); Refresh(); }
    }
    private void OnReviewAlert(object s, RoutedEventArgs e)
    {
        if (AlertGrid.SelectedItem is not AlertRow a) { Status.Text = Loc.T("Zaznacz alert."); return; }
        if (Prompt(Loc.T("Notatka do alertu (zapisze się przy operacjach źródłowych):"), a.Note) is { } note)
        { foreach (var k in a.A.OpKeys) _db.SetReview(k, true, note); Refresh(); }
    }
    private string? Prompt(string label, string initial)
    {
        var fg = (System.Windows.Media.Brush)FindResource("Text");
        var box = new TextBox { Text = initial, Margin = new Thickness(0, 8, 0, 10), Padding = new Thickness(5) };
        var ok = new Button { Content = Loc.T("Zapisz jako sprawdzone"), IsDefault = true, Padding = new Thickness(14, 5, 14, 5), HorizontalAlignment = HorizontalAlignment.Right, Style = (Style)FindResource("PrimaryBtn"), Margin = new Thickness(0) };
        var w = new Window
        {
            Title = Loc.T("Weryfikacja"), Width = 440, SizeToContent = SizeToContent.Height, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, Background = (System.Windows.Media.Brush)FindResource("Bg"),
            Content = new StackPanel { Margin = new Thickness(14), Children = { new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Foreground = fg }, box, ok } },
        };
        ok.Click += (_, _) => w.DialogResult = true;
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true ? box.Text.Trim() : null;
    }

    private void OnApplyThresholds(object s, RoutedEventArgs e)
    {
        var c = System.Globalization.CultureInfo.CurrentCulture; var t = _cfg.Alerts;
        bool ok = int.TryParse(ThMass.Text, out var m) & int.TryParse(ThOthers.Text, out var oth) & long.TryParse(ThStack.Text, out var st) &
                  int.TryParse(ThBurst.Text, out var b) & int.TryParse(ThMin.Text, out var bm) & double.TryParse(ThRatio.Text, c, out var r) & long.TryParse(ThMinUnits.Text, out var mu);
        if (!ok) { Status.Text = Loc.T("Progi muszą być liczbami."); return; }
        t.MassRemoveOpsPerDay = m; t.TookOthersPerDay = oth; t.LargeStackRemoveUnits = st; t.BurstOps = b; t.BurstMinutes = bm; t.TakeToGiveRatio = r; t.TakeMinUnits = mu;
        _cfg.Save(_dir); Refresh(); Status.Text = Loc.F("Progi zapisane. Alertów do sprawdzenia: {0}.", CardAlerts.Text);
    }

    // ---------- reports / export ----------
    private string RangeLabel => _rangeKind switch
    {
        RangeKind.Today => Loc.T("dzisiaj"), RangeKind.Yesterday => Loc.T("wczoraj"), RangeKind.Last7Days => Loc.T("ostatnie 7 dni"), RangeKind.Last30Days => Loc.T("ostatnie 30 dni"),
        RangeKind.Custom => Loc.T("własny zakres"), _ => Loc.T("cała liga"),
    };

    private void ShowReport(Report r) { _lastReportText = r.DiscordText; _lastCsv = r.Csv; ReportText.Text = r.DiscordText; Status.Text = Loc.T("Raport gotowy – kliknij „Kopiuj na Discord” albo „Zapisz CSV”."); }

    private void OnReport(object s, RoutedEventArgs e)
    {
        var tag = (string)((Button)s).Tag; var now = DateTime.UtcNow;
        List<FlowOp> Slice(RangeKind k) { var r = TimeRange.Resolve(k, now, _tz); return _ranged.Where(v => r.Contains(v.Op)).ToList(); }
        Report rep = tag switch
        {
            "daily" => ReportBuilder.Period(Loc.F("Raport dzienny {0:yyyy-MM-dd}", TimeZoneInfo.ConvertTimeFromUtc(now, _tz)), Slice(RangeKind.Today)),
            "weekly" => ReportBuilder.Period(Loc.T("Raport tygodniowy (ostatnie 7 dni)"), Slice(RangeKind.Last7Days)),
            "stash" => StashBox.SelectedIndex > 0 && StashBox.SelectedItem is string st ? ReportBuilder.Stash(st, _ranged)
                       : new Report("", Loc.T("Wybierz zakładkę w widoku Historia, a potem kliknij ten przycisk ponownie."), ""),
            _ => ReportBuilder.Suspicious(_alerts, _reviews),
        };
        ShowReport(rep);
    }
    private void OnCopyReport(object s, RoutedEventArgs e)
    {
        if (_lastReportText.Length == 0) { Status.Text = Loc.T("Najpierw wygeneruj raport."); return; }
        try { Clipboard.SetText(_lastReportText); Status.Text = Loc.T("Skopiowano do schowka – wklej na Discordzie (Ctrl+V)."); } catch { Status.Text = Loc.T("Nie udało się użyć schowka."); }
    }
    private void OnSaveReportCsv(object s, RoutedEventArgs e) { if (_lastCsv.Length == 0) Status.Text = Loc.T("Najpierw wygeneruj raport."); else SaveCsv(_lastCsv, Loc.T("raport.csv")); }

    private void OnMemberReport(object s, RoutedEventArgs e)
    {
        if (MemberGrid.SelectedItem is not MemberRow m) { Status.Text = Loc.T("Najpierw wybierz gracza."); return; }
        ShowReport(ReportBuilder.Member(m.S, RangeLabel)); OnCopyReport(s, e); Tabs.SelectedIndex = 0;
    }
    private void OnMembersCsv(object s, RoutedEventArgs e) => SaveCsv(ReportBuilder.MembersCsv(_stats), Loc.T("czlonkowie.csv"));
    private void OnPlayerItemsCsv(object s, RoutedEventArgs e) => SaveCsv(ReportBuilder.PlayerItemsCsv(StatsCalculator.ByPlayerAndItem(_ranged)), Loc.T("gracz_przedmiot.csv"));
    private void OnHistoryCsv(object s, RoutedEventArgs e) => SaveCsv(ReportBuilder.OpsCsv(FilteredHistory()), Loc.T("historia.csv"));
    private void SaveCsv(string csv, string name)
    {
        var d = new SaveFileDialog { FileName = name, Filter = "CSV|*.csv" };
        if (d.ShowDialog() == true) { File.WriteAllText(d.FileName, csv, new System.Text.UTF8Encoding(true)); Status.Text = Loc.T("Zapisano ") + d.FileName; }
    }
}
