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

/// <summary>MainWindow: freshness indicator, end-of-day reminder, daily report, autostart.</summary>
public partial class MainWindow
{
    // ---------- daily update: freshness, end-of-day reminder, automatic daily report ----------
    private static string StartupLnk => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Guild Stash Manager.lnk");

    private DateTime? LastImportLocal() => _db.LastImportUtc(Guild) is { } u ? TimeZoneInfo.ConvertTimeFromUtc(u, _tz) : null;

    private void UpdateFreshness(List<GuildOp> all)
    {
        var imp = LastImportLocal(); var latest = all.Where(o => o.TimeUtc != null).Select(o => o.TimeUtc).DefaultIfEmpty(null).Max();
        if (imp == null) { Fresh.Text = Loc.T("Brak zaimportowanych danych"); Fresh.Foreground = (System.Windows.Media.Brush)FindResource("Muted"); return; }
        var fresh = DateTime.Now - imp.Value < TimeSpan.FromHours(26);
        Fresh.Text = Loc.F("● Ostatni import: {0:yyyy-MM-dd HH:mm}", imp) + (latest != null ? Loc.F("  ·  dane do: {0}", Local(latest)) : "") + (fresh ? "" : Loc.T("  – czas na nowy eksport"));
        Fresh.Foreground = Theme.Brush(this, fresh ? "4ADE80" : "FBBF24");
    }

    private void OnTick()
    {
        if (!_cfg.DailyReminderEnabled || !TimeSpan.TryParse(_cfg.DailyReminderTime, out var at)) return;
        var now = DateTime.Now; var today = now.ToString("yyyy-MM-dd");
        if (_snoozeUntil is { } sn) { if (now < sn) return; _snoozeUntil = null; ShowReminder(); return; }
        if (_cfg.LastReminderDate == today || now.TimeOfDay < at) return;
        _cfg.LastReminderDate = today; _cfg.Save(_dir);
        if (LastImportLocal() is { } li && li.Date == now.Date && li.TimeOfDay >= at - TimeSpan.FromMinutes(90)) return;   // already exported around the reminder time
        ShowReminder();
    }

    private void ShowReminder()
    {
        var imp = LastImportLocal();
        ReminderText.Text = Loc.T("🔔 Koniec dnia – pobierz najnowszy eksport historii stasha") + (imp != null ? Loc.F(" (ostatni import: {0:yyyy-MM-dd HH:mm})", imp) : "") +
            Loc.T(". Kliknij „Otwórz historię gildii”, wybierz ostatnie 2 dni i „Download CSV” – reszta zrobi się sama.");
        ReminderBar.Visibility = Visibility.Visible;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate(); Topmost = true; Topmost = false;
    }

    private void OnSnooze(object s, RoutedEventArgs e) { _snoozeUntil = DateTime.Now.AddMinutes(30); ReminderBar.Visibility = Visibility.Collapsed; Status.Text = Loc.T("Przypomnę za 30 minut."); }
    private void OnDismissReminder(object s, RoutedEventArgs e) { _snoozeUntil = null; ReminderBar.Visibility = Visibility.Collapsed; }

    private void OnReminderSettings(object s, RoutedEventArgs e)
    {
        if (!TimeSpan.TryParseExact(ReminderTime.Text.Trim(), @"h\:mm", null, out var t) && !TimeSpan.TryParseExact(ReminderTime.Text.Trim(), @"hh\:mm", null, out t))
        { Status.Text = Loc.T("Godzina musi mieć format GG:MM, np. 23:55."); ReminderTime.Text = _cfg.DailyReminderTime; return; }
        _cfg.DailyReminderEnabled = ReminderCheck.IsChecked == true; _cfg.DailyReminderTime = $"{t.Hours:00}:{t.Minutes:00}"; ReminderTime.Text = _cfg.DailyReminderTime;
        _cfg.LastReminderDate = ""; _cfg.Save(_dir);
        Status.Text = _cfg.DailyReminderEnabled ? Loc.F("Przypomnienie ustawione na {0} każdego dnia.", _cfg.DailyReminderTime) : Loc.T("Przypomnienie wyłączone.");
    }

    private void OnStartupToggle(object s, RoutedEventArgs e)
    {
        try
        {
            if (StartupCheck.IsChecked == true)
            {
                var type = Type.GetTypeFromProgID("WScript.Shell")!; dynamic sh = Activator.CreateInstance(type)!; var l = sh.CreateShortcut(StartupLnk);
                l.TargetPath = Environment.ProcessPath; l.Arguments = "--minimized"; l.WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath); l.Description = "Guild Stash Manager - HelpersOfExile"; l.Save();
                Status.Text = Loc.T("Program będzie uruchamiał się z Windows (zminimalizowany).");
            }
            else { File.Delete(StartupLnk); Status.Text = Loc.T("Program nie będzie już uruchamiał się z Windows."); }
        }
        catch (Exception ex) { Status.Text = Loc.T("Nie udało się zmienić autostartu: ") + ex.Message; StartupCheck.IsChecked = File.Exists(StartupLnk); }
    }

    /// <summary>Builds the daily report for the local day of the newest log entry (never published - only shown, ready to copy).</summary>
    private DateTime? GenerateDailyReport()
    {
        var all = _db.Load(Guild, _cfg.League); var timed = all.Where(o => o.HasExactTime && o.TimeUtc != null).ToList();
        if (timed.Count == 0) return null;
        var day = TimeZoneInfo.ConvertTimeFromUtc(timed.Max(o => o.TimeUtc!.Value), _tz).Date;
        DateTime U(DateTime d) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(d, DateTimeKind.Unspecified), _tz);
        var from = U(day); var to = U(day.AddDays(1));
        var flow = FlowAnalyzer.Analyze(all, TimeSpan.FromSeconds(120));
        var ops = FlowOp.Build(all.Where(o => o.TimeUtc >= from && o.TimeUtc < to), flow).Where(v => HideMoves.IsChecked != true || v.Flow?.InternalMove != true).ToList();
        ShowReport(ReportBuilder.Period(Loc.F("Raport dzienny {0:yyyy-MM-dd}", day), ops));
        return day;
    }

    private IEnumerable<FlowOp> FilteredHistory()
    {
        IEnumerable<FlowOp> q = _ranged;
        if (_keyFilter != null) q = q.Where(o => _keyFilter.Contains(o.Op.Key));
        if (OnlyOthers.IsChecked == true) q = q.Where(o => o.Op.Action == OpAction.Removed && o.Flow?.Relation == OwnerRelation.Other);
        if (ActionBox.SelectedItem is string a && ActionBox.SelectedIndex > 0) q = q.Where(o => ActionLabel(o.Op.Action) == a);
        if (PlayerBox.SelectedIndex > 0 && PlayerBox.SelectedItem is string p) q = q.Where(o => string.Equals(o.Op.Account, p, StringComparison.OrdinalIgnoreCase));
        if (StashBox.SelectedIndex > 0 && StashBox.SelectedItem is string st) q = q.Where(o => string.Equals(o.Op.Stash, st, StringComparison.OrdinalIgnoreCase));
        var t = SearchBox.Text.Trim();
        if (t.Length > 0) q = q.Where(o => o.Op.Item.Contains(t, StringComparison.OrdinalIgnoreCase) || o.Op.Account.Contains(t, StringComparison.OrdinalIgnoreCase) || o.Op.Stash.Contains(t, StringComparison.OrdinalIgnoreCase));
        return q.OrderByDescending(o => o.Op.TimeUtc);
    }

    private static string ActionLabel(OpAction a) => a switch { OpAction.Added => Loc.T("Wrzucił"), OpAction.Removed => Loc.T("Wyciągnął"), OpAction.Modified => Loc.T("Zmiana stosu"), _ => "?" };
    private static string ActionKind(OpAction a) => a.ToString();   // language-independent key used by the row colouring in XAML

    private void RefreshHistory()
    {
        var rows = FilteredHistory().Select(v =>
        {
            var o = v.Op; _reviews.TryGetValue(o.Key, out var rv);
            var qty = o.Quantity == null ? (o.Action == OpAction.Modified ? "?" : "(1)") : (o.QuantityApprox ? "~" : "") + o.Quantity;
            return new HistRow(o, Local(o.TimeUtc, o.HasExactTime), o.Account, o.Stash, o.Item, qty, ActionLabel(o.Action), o.X?.ToString() ?? "", o.Y?.ToString() ?? "",
                OriginText(v), rv?.Reviewed == true ? "✔" : "", rv?.Note ?? "", v.Units, ActionKind(o.Action), Loc.F("Źródło: plik {0}", o.SourceFile));
        }).ToList();
        HistGrid.ItemsSource = rows;
        HistCount.Text = _keyFilter != null ? Loc.F("Pokazano {0} operacji wskazanych przez alert (kliknij „Wyczyść filtry”)", rows.Count) : Loc.F("Pokazano {0} z {1} operacji", rows.Count, _ranged.Count);
    }

    private string OriginText(FlowOp v)
    {
        if (v.Flow is not { } f) return "";
        if (f.InternalMove) return Loc.T("przesunięcie w stashu");
        if (v.Op.Action != OpAction.Removed) return "";
        return f.Relation switch
        {
            OwnerRelation.Own => Loc.T("własny"),
            OwnerRelation.Other => Loc.F("cudzy: {0} ({1})", f.PriorAdd!.Account, f.PriorAdd.TimeUtc is { } pt ? TimeZoneInfo.ConvertTimeFromUtc(pt, _tz).ToString("MM-dd HH:mm") : "?"),
            _ => Loc.T("nieznany (sprzed eksportu)"),
        };
    }

    private void RefreshAlerts()
    {
        var rows = _alerts.Select(a =>
        {
            var rv = a.OpKeys.Count > 0 && a.OpKeys.All(k => _reviews.TryGetValue(k, out var r) && r.Reviewed);
            return new AlertRow(a, Loc.T(AlertLabels[a.Kind]), a.Account, a.Description, Local(a.WhenUtc, false), rv ? "✔" : "",
                a.OpKeys.Select(k => _reviews.TryGetValue(k, out var r) ? r.Note : "").FirstOrDefault(n => n.Length > 0) ?? "");
        }).ToList();
        var open = rows.Count(r => r.Reviewed == "");
        AlertGrid.ItemsSource = HideReviewed.IsChecked == true ? rows.Where(r => r.Reviewed == "").ToList() : rows;
        AlertsTab.Header = open > 0 ? Loc.T("⚠  Alerty") + $" ({open})" : Loc.T("⚠  Alerty");
        CardAlerts.Text = open.ToString();
    }

    private void RefreshSummary()
    {
        CardOps.Text = _ranged.Count.ToString("N0"); CardPlayers.Text = _stats.Count.ToString();
        CardIn.Text = _stats.Sum(m => m.AddUnits).ToString("N0"); CardOut.Text = _stats.Sum(m => m.RemoveUnits).ToString("N0");
        var others = _stats.Sum(m => m.TookOthersOps);
        SummaryNote.Text = Loc.F("Z wyciągniętych: {0} op. to przedmioty innych graczy, {1} własne, {2} nieznanego pochodzenia.", others, _stats.Sum(m => m.TookOwnOps), _stats.Sum(m => m.TookUnknownOps)) +
            (_ranged.Any(o => o.UnitsAssumed && o.Op.Action != OpAction.Modified) ? Loc.T(" Wpisy bez ilości w logu liczone są jako 1 szt.") : "");
        var trend = TrendNote(Timeline.Trend(_scope, _range));
        if (trend.Length > 0) SummaryNote.Text += "\n" + trend;
        DrawChart();
    }

    private void OnRankChanged(object? s, SelectionChangedEventArgs? e)
    {
        if (_loading || RankBox.SelectedIndex < 0) return;
        RankGrid.ItemsSource = Rankings.Build(_stats, RankKinds[RankBox.SelectedIndex].Key, 20).Select((r, i) => new RankRow(i + 1, r.Account, r.Display)).ToList();
    }
}
