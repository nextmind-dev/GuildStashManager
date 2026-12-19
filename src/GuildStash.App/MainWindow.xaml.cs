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

public sealed record HistRow(GuildOp Op, string Time, string Account, string Stash, string Item, string Qty, string Action,
    string X, string Y, string Origin, string Reviewed, string Note, long UnitsNum, string Kind, string SourceTip);
public sealed record ImportRow(long Id, string When, string File, int Rows, int Inserted, string State, bool Undoable);
public sealed record MemberRow(MemberStats S, string Account, string Label, long AddUnits, long RemoveUnits, long Balance, string Last, DateTime LastSort);
public sealed record AlertRow(Alert A, string Kind, string Account, string Description, string When, string Reviewed, string Note);
public sealed record RankRow(int Place, string Player, string Score);

public partial class MainWindow : Window
{
    private readonly string _dir = GuildSettings.DefaultDir;
    private readonly GuildSettings _cfg;
    private readonly GuildDb _db;
    private readonly ImportService _import;
    private readonly TimeZoneInfo _tz = TimeZoneInfo.Local;     // all times are shown in the admin's local time
    private FileSystemWatcher? _watcher;
    private bool _loading = true;
    private HashSet<string>? _keyFilter;                        // drill-down from an alert
    private RangeKind _rangeKind = RangeKind.AllLeague;
    private List<FlowOp> _ranged = [];
    private List<MemberStats> _stats = [];
    private List<MemberRow> _memberRows = [];
    private List<Alert> _alerts = [];
    private Dictionary<string, Review> _reviews = [];
    private string _lastReportText = "", _lastCsv = "";
    private readonly HashSet<string> _declinedFolders = [];      // folders the admin refused to auto-import from, for this session
    private readonly System.Windows.Threading.DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private DateTime? _snoozeUntil;
    private readonly string? _startupNote;                       // a staged restore that could not be applied

    private static readonly (string Label, string Key)[] RankKinds =
    [("Najwięcej wrzuconych (wkład)", "added"), ("Najwięcej wyciągniętych", "removed"), ("Najwyższy dodatni bilans", "top-balance"),
     ("Najniższy bilans", "low-balance"), ("Najwięcej wyciągniętych cudzych", "took-others"), ("Najbardziej aktywni", "activity")];
    private static readonly Dictionary<AlertKind, string> AlertLabels = new()
    {
        [AlertKind.MassRemoval] = "Masowe wyciąganie", [AlertKind.LargeStackRemoval] = "Duży stack",
        [AlertKind.TookOthersMass] = "Dużo cudzych przedmiotów", [AlertKind.ActivityBurst] = "Seria operacji",
        [AlertKind.HighTakeRatio] = "Wyciągnął ≫ wrzucił",
    };
    private static readonly string[] ActionLabels = ["Wszystkie", "Wrzucił", "Wyciągnął", "Zmiana stosu"];

    public MainWindow()
    {
        try { BackupService.ApplyPendingRestore(_dir); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _startupNote = ex.Message; }
        _cfg = GuildSettings.Load(_dir);
        Loc.Lang = Loc.Resolve(_cfg.Language);          // must precede InitializeComponent: the XAML is translated once, right after it
        InitializeComponent();
        Localizer.Apply(this);
        Theme.Apply(Resources, _cfg.Theme);
        UpdateService.CleanupOld(Environment.ProcessPath ?? "");
        _db = new GuildDb(System.IO.Path.Combine(_dir, "guild.db"));
        _import = new ImportService(_db);

        GuildBox.Text = _cfg.GuildId;
        GuildBox.LostFocus += (_, _) => ApplyGuildId(GuildBox.Text);
        LangBox.ItemsSource = new[] { Loc.T("Automatycznie (język systemu)"), "Polski", "English" };
        LangBox.SelectedIndex = _cfg.Language switch { "pl" => 1, "en" => 2, _ => 0 };
        LangBox.SelectionChanged += OnLanguageChanged;
        InitThemeBox();
        VersionText.Text = Loc.F("Wersja {0}", CurrentVersion.ToString(3));
        CheckUpdatesBox.IsChecked = _cfg.CheckUpdates;
        RankBox.ItemsSource = RankKinds.Select(r => Loc.T(r.Label)).ToList(); RankBox.SelectedIndex = 0;
        ActionBox.ItemsSource = ActionLabels.Select(Loc.T).ToList(); ActionBox.SelectedIndex = 0;
        var th = _cfg.Alerts;
        ThMass.Text = th.MassRemoveOpsPerDay.ToString(); ThOthers.Text = th.TookOthersPerDay.ToString(); ThStack.Text = th.LargeStackRemoveUnits.ToString();
        ThBurst.Text = th.BurstOps.ToString(); ThMin.Text = th.BurstMinutes.ToString(); ThRatio.Text = th.TakeToGiveRatio.ToString(); ThMinUnits.Text = th.TakeMinUnits.ToString();
        WatchCheck.IsChecked = _cfg.WatchEnabled;
        DataInfo.Text = Loc.F("Baza historii i ustawienia: {0}", _dir) + "\n" + Loc.T("Historia zostaje zapisana po zamknięciu programu.");
        UpdateWatchText();
        ReloadLeagues();
        _loading = false;
        Refresh();
        if (_cfg.WatchEnabled) StartWatcher();
        ReminderCheck.IsChecked = _cfg.DailyReminderEnabled; ReminderTime.Text = _cfg.DailyReminderTime; StartupCheck.IsChecked = File.Exists(StartupLnk);
        if (_startupNote != null) Loaded += (_, _) => Status.Text = Loc.T("Nie udało się przywrócić kopii zapasowej: ") + _startupNote;
        Loaded += (_, _) => ScanFolder(silent: true);
        Loaded += async (_, _) => await AutoCheckUpdatesAsync();
        _timer.Tick += (_, _) => OnTick(); _timer.Start(); Loaded += (_, _) => OnTick();
        if (Environment.GetCommandLineArgs().Contains("--minimized")) WindowState = WindowState.Minimized;
        if (Environment.GetCommandLineArgs().Contains("--background-test"))
        {
            // automated checks must never disturb whatever the person is doing (e.g. a full-screen game): no focus, no taskbar button, off-screen
            ShowActivated = false; ShowInTaskbar = false; WindowStartupLocation = WindowStartupLocation.Manual; Left = -4000; Top = 0;
        }
        Closed += (_, _) => { _timer.Stop(); _watcher?.Dispose(); _db.Dispose(); };
    }

    private string Guild => GuildBox.Text.Trim();

    private static Version CurrentVersion => System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);

    private void ApplyGuildId(string text)
    {
        var id = GuildSettings.ExtractGuildId(text); GuildBox.Text = id;
        if (id == _cfg.GuildId) return;
        _cfg.GuildId = id; _cfg.Save(_dir); ReloadLeagues(); if (!_loading) Refresh();
    }
    private void OnEmptyGuildSave(object s, RoutedEventArgs e) { ApplyGuildId(EmptyGuildBox.Text); if (Guild.Length > 0) { EmptyGuildBox.Text = ""; Status.Text = Loc.T("Zapisano ID gildii."); } }
    private void OnEmptyGuildKey(object s, KeyEventArgs e) { if (e.Key == Key.Enter) OnEmptyGuildSave(s, e); }

    private void OnLanguageChanged(object s, SelectionChangedEventArgs e)
    {
        var lang = LangBox.SelectedIndex switch { 1 => "pl", 2 => "en", _ => "auto" };
        if (lang == _cfg.Language) return;
        _cfg.Language = lang; _cfg.Save(_dir);
        if (MessageBox.Show(Loc.T("Język zmieni się po ponownym uruchomieniu programu. Uruchomić ponownie teraz?"), AppInfo.Name, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes) RestartApp();
    }

    private void RestartApp()
    {
        if (Environment.ProcessPath is { } exe)
        {
            // keep the test-mode flag across a restart so automated update checks never pop a window over the person's game
            var args = Environment.GetCommandLineArgs().Contains("--background-test") ? "--background-test" : "";
            Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true }); Application.Current.Shutdown();
        }
    }

    // ---------- header actions ----------
    private void OnOpenSite(object s, RoutedEventArgs e)
    {
        if (!HasGuildId()) return;
        Process.Start(new ProcessStartInfo($"https://www.pathofexile.com/guild/profile/{Guild}/stash-history") { UseShellExecute = true });
        Status.Text = Loc.T("Otwarto stronę historii. Wybierz zakres dat, kliknij „Download CSV”, potem przeciągnij plik tutaj.");
    }
    private bool HasGuildId()
    {
        if (Guild.Length > 0 && Guild.All(char.IsDigit)) return true;
        Status.Text = Loc.T("Najpierw wpisz poprawne ID gildii w Ustawieniach.");
        if (EmptyPanel.Visibility == Visibility.Visible) EmptyGuildBox.Focus(); else { Tabs.SelectedIndex = 4; GuildBox.Focus(); }
        return false;
    }
    private void OnOpenDataFolder(object s, RoutedEventArgs e) { Directory.CreateDirectory(_dir); Process.Start(new ProcessStartInfo(_dir) { UseShellExecute = true }); }
    private void OnAlertsCard(object s, MouseButtonEventArgs e) => Tabs.SelectedIndex = 3;

    private void OnRangeChecked(object s, RoutedEventArgs e)
    {
        if (CustomRange == null || s is not RadioButton rb || !Enum.TryParse<RangeKind>((string)rb.Tag, out var k)) return;   // fires once during XAML load
        _rangeKind = k;
        var vis = k == RangeKind.Custom ? Visibility.Visible : Visibility.Collapsed; CustomRange.Visibility = vis;
        if (!_loading) { _keyFilter = null; Refresh(); }
    }

    // ---------- refresh ----------
    private void OnFilterChanged(object? s, EventArgs e)
    {
        if (_loading) return;
        if (s != ActionBox && s != SearchBox && s != PlayerBox && s != StashBox && s != OnlyOthers && s != HideReviewed) _keyFilter = null;
        Refresh();
    }

    private void OnClearFilters(object s, RoutedEventArgs e)
    {
        _loading = true; SearchBox.Text = ""; ActionBox.SelectedIndex = 0; PlayerBox.SelectedIndex = 0; StashBox.SelectedIndex = 0; OnlyOthers.IsChecked = false; _keyFilter = null; _loading = false;
        RefreshHistory();
    }

    private void Refresh()
    {
        if (_loading) return;
        _cfg.League = SelectedLeague; _cfg.Save(_dir);
        var range = TimeRange.Resolve(_rangeKind, DateTime.UtcNow, _tz, FromPick.SelectedDate, ToPick.SelectedDate);
        var all = _db.Load(Guild, _cfg.League);
        EmptyPanel.Visibility = _db.Leagues(Guild).Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyGuildRow.Visibility = Guild.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var inRange = all.Where(range.Contains).ToList();
        var flow = FlowAnalyzer.Analyze(all, TimeSpan.FromSeconds(120));      // over the whole league so earlier deposits stay visible
        bool Visible(FlowOp v) => HideMoves.IsChecked != true || v.Flow?.InternalMove != true;
        _range = range; _scope = FlowOp.Build(all, flow).Where(Visible).ToList();
        _ranged = FlowOp.Build(inRange, flow).Where(Visible).ToList();
        var hiddenMoves = inRange.Count - _ranged.Count;
        _stats = StatsCalculator.Compute(_ranged);
        _alerts = AlertEngine.Detect(_ranged, _cfg.Alerts, _tz, _cfg.PlayerRules, DateTime.UtcNow);
        _reviews = _db.Reviews();

        var noTime = all.Count(o => o.TimeUtc == null);
        Status.Text = Loc.F("{0} operacji w wybranym okresie (w bazie łącznie {1})", _ranged.Count, all.Count) + (hiddenMoves > 0 ? Loc.F("; ukryto {0} przesunięć w stashu", hiddenMoves) : "") +
                      (noTime > 0 && _rangeKind != RangeKind.AllLeague ? Loc.F("; {0} wpisów bez daty pominięto", noTime) : "") + ".";

        _memberRows = _stats.OrderByDescending(m => m.TotalOps).Select(m => new MemberRow(m, m.Account, LabelText(m.Account), m.AddUnits, m.RemoveUnits, m.Balance,
            m.LastActivityUtc == null ? "—" : Local(m.LastActivityUtc), m.LastActivityUtc ?? DateTime.MinValue)).ToList();
        ApplyMemberFilter();

        var prevP = PlayerBox.SelectedItem as string; var prevS = StashBox.SelectedItem as string; var was = _loading; _loading = true;
        var players = new[] { Loc.T("(wszyscy gracze)") }.Concat(_stats.Select(m => m.Account).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)).ToList();
        PlayerBox.ItemsSource = players; PlayerBox.SelectedItem = prevP != null && players.Contains(prevP) ? prevP : players[0];
        var stashes = new[] { Loc.T("(wszystkie zakładki)") }.Concat(_ranged.Select(o => o.Op.Stash).Where(x => x.Length > 0).Distinct().OrderBy(x => x)).ToList();
        StashBox.ItemsSource = stashes; StashBox.SelectedItem = prevS != null && stashes.Contains(prevS) ? prevS : stashes[0];
        _loading = was;

        RefreshHistory(); RefreshAlerts(); RefreshSummary(); OnRankChanged(null, null!);
        UpdateFreshness(all); RefreshImports();
    }

    // ---------- members ----------
    private void OnMemberSearch(object s, TextChangedEventArgs e) => ApplyMemberFilter();
    private void ApplyMemberFilter()
    {
        var t = MemberSearch.Text.Trim(); var prev = (MemberGrid.SelectedItem as MemberRow)?.Account;
        var rows = t.Length == 0 ? _memberRows : _memberRows.Where(m => m.Account.Contains(t, StringComparison.OrdinalIgnoreCase)).ToList();
        MemberGrid.ItemsSource = rows;
        MemberGrid.SelectedItem = rows.FirstOrDefault(r => r.Account == prev) ?? rows.FirstOrDefault();
        if (rows.Count == 0) ShowMember(null);
    }
    private void OnMemberSelected(object s, SelectionChangedEventArgs e) => ShowMember(MemberGrid.SelectedItem as MemberRow);

    private void ShowMember(MemberRow? m)
    {
        if (m == null) { DetailTitle.Text = Loc.T("Wybierz gracza"); DetailSummary.Text = ""; ItemGrid.ItemsSource = null; return; }
        var st = m.S;
        DetailTitle.Text = st.Account;
        DetailSummary.Text = Loc.F("Wrzucił: {0} szt. ({1} operacji)", st.AddUnits, st.AddOps) + "\n" + Loc.F("Wyciągnął: {0} szt. ({1} operacji)", st.RemoveUnits, st.RemoveOps) + "\n" +
            Loc.F("Bilans: {0:+0;-0;0} szt.", st.Balance) + (st.AssumedUnitOps > 0 ? Loc.F(" (≥: {0} wpisów bez ilości liczono jako 1 szt.)", st.AssumedUnitOps) : "") + "\n" + Loc.F("Z wyciągniętych: cudzych {0} op., własnych {1}, nieznanych {2}", st.TookOthersOps, st.TookOwnOps, st.TookUnknownOps) + "\n" + Loc.F("Ostatnia aktywność: {0}", m.Last) +
            (TrendNote(Timeline.Trend(_scope, _range, st.Account)) is { Length: > 0 } tn ? "\n" + tn : "");
        ItemGrid.ItemsSource = StatsCalculator.ByPlayerAndItem(st.Ops);
    }

    private void ShowPlayerHistory(string account)
    {
        _keyFilter = null; _loading = true;
        var idx = ((IEnumerable<string>)PlayerBox.ItemsSource).ToList().FindIndex(x => string.Equals(x, account, StringComparison.OrdinalIgnoreCase));
        PlayerBox.SelectedIndex = Math.Max(0, idx); ActionBox.SelectedIndex = 0; StashBox.SelectedIndex = 0; SearchBox.Text = ""; OnlyOthers.IsChecked = false; _loading = false;
        RefreshHistory(); Tabs.SelectedIndex = 2;
    }
    private void OnRankDouble(object s, MouseButtonEventArgs e) { if (RankGrid.SelectedItem is RankRow r) ShowPlayerHistory(r.Player); }
    private void OnMemberDouble(object s, MouseButtonEventArgs e) { if (MemberGrid.SelectedItem is MemberRow m) ShowPlayerHistory(m.Account); }
    private void OnMemberHistory(object s, RoutedEventArgs e) { if (MemberGrid.SelectedItem is MemberRow m) ShowPlayerHistory(m.Account); else Status.Text = Loc.T("Najpierw wybierz gracza."); }

    // ---------- alerts ----------
    private void OnAlertDouble(object s, MouseButtonEventArgs e) => OnAlertShow(s, e);
    private void OnAlertShow(object s, RoutedEventArgs e)
    {
        if (AlertGrid.SelectedItem is not AlertRow a) { Status.Text = Loc.T("Zaznacz alert."); return; }
        _keyFilter = a.A.OpKeys.ToHashSet(); _loading = true;
        PlayerBox.SelectedIndex = 0; ActionBox.SelectedIndex = 0; StashBox.SelectedIndex = 0; SearchBox.Text = ""; OnlyOthers.IsChecked = false; _loading = false;
        RefreshHistory(); Tabs.SelectedIndex = 2;
    }

}
