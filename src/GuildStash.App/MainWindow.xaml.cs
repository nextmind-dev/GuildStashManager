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
public sealed record MemberRow(MemberStats S, string Account, long AddUnits, long RemoveUnits, long Balance, string Last, DateTime LastSort);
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
        _cfg = GuildSettings.Load(_dir);
        Loc.Lang = Loc.Resolve(_cfg.Language);          // must precede InitializeComponent: the XAML is translated once, right after it
        InitializeComponent();
        Localizer.Apply(this);
        UpdateService.CleanupOld(Environment.ProcessPath ?? "");
        _db = new GuildDb(System.IO.Path.Combine(_dir, "guild.db"));
        _import = new ImportService(_db);

        GuildBox.Text = _cfg.GuildId;
        GuildBox.LostFocus += (_, _) => ApplyGuildId(GuildBox.Text);
        LangBox.ItemsSource = new[] { Loc.T("Automatycznie (język systemu)"), "Polski", "English" };
        LangBox.SelectedIndex = _cfg.Language switch { "pl" => 1, "en" => 2, _ => 0 };
        LangBox.SelectionChanged += OnLanguageChanged;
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
        Loaded += (_, _) => ScanFolder(silent: true);
        Loaded += async (_, _) => await AutoCheckUpdatesAsync();
        _timer.Tick += (_, _) => OnTick(); _timer.Start(); Loaded += (_, _) => OnTick();
        if (Environment.GetCommandLineArgs().Contains("--minimized")) WindowState = WindowState.Minimized;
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
        if (Environment.ProcessPath is { } exe) { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); Application.Current.Shutdown(); }
    }

    // ---------- updates ----------
    private UpdateInfo? _update;
    private UpdateService Updater => new(UpdateService.CreateClient(CurrentVersion), _cfg.UpdateRepo ?? AppInfo.UpdateRepo);

    private async Task AutoCheckUpdatesAsync()
    {
        if (!_cfg.CheckUpdates || _cfg.LastUpdateCheck == DateTime.Now.ToString("yyyy-MM-dd")) return;
        _cfg.LastUpdateCheck = DateTime.Now.ToString("yyyy-MM-dd"); _cfg.Save(_dir);
        await CheckUpdatesAsync(manual: false);
    }

    private async Task CheckUpdatesAsync(bool manual)
    {
        UpdateText.Text = Loc.T("Sprawdzam…"); CheckUpdateBtn.IsEnabled = false;
        var r = await Updater.CheckAsync(CurrentVersion);
        CheckUpdateBtn.IsEnabled = true; _update = r.Status == UpdateStatus.Available ? r.Info : null;
        InstallUpdateBtn.Visibility = _update != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateBtn.Visibility = _update != null ? Visibility.Visible : Visibility.Collapsed;
        if (_update != null) UpdateBtn.Content = Loc.F("⬆ Nowa wersja {0}", _update.Version.ToString(3));
        UpdateText.Text = r.Status switch
        {
            UpdateStatus.Available => Loc.F("Dostępna nowa wersja {0} (masz {1}).", r.Info!.Version.ToString(3), CurrentVersion.ToString(3)) + (string.IsNullOrWhiteSpace(r.Info.Notes) ? "" : "\n" + r.Info.Notes.Trim()),
            UpdateStatus.UpToDate => Loc.T("Masz najnowszą wersję."),
            UpdateStatus.NotPublished => Loc.T("Nie znaleziono opublikowanych wersji (repozytorium nie jest jeszcze dostępne)."),
            _ => Loc.T("Nie udało się sprawdzić aktualizacji: ") + r.Error,
        };
        if (!manual && _update == null) UpdateText.Text = "";
    }

    private async void OnCheckUpdates(object s, RoutedEventArgs e) => await CheckUpdatesAsync(manual: true);
    private void OnUpdateHeader(object s, RoutedEventArgs e) { Tabs.SelectedIndex = 4; Status.Text = Loc.T("Nowa wersja jest gotowa do instalacji – kliknij „Pobierz i zainstaluj”."); }
    private void OnCheckUpdatesToggle(object s, RoutedEventArgs e) { _cfg.CheckUpdates = CheckUpdatesBox.IsChecked == true; _cfg.Save(_dir); }
    private void OnOpenReleasePage(object s, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo(_update?.PageUrl ?? $"https://github.com/{_cfg.UpdateRepo ?? AppInfo.UpdateRepo}/releases") { UseShellExecute = true });

    private async void OnInstallUpdate(object s, RoutedEventArgs e)
    {
        if (_update == null || Environment.ProcessPath is not { } exe) return;
        if (MessageBox.Show(Loc.F("Zainstalować wersję {0}? Program zostanie uruchomiony ponownie, a Twoje dane zostaną nietknięte.", _update.Version.ToString(3)), AppInfo.Name, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        InstallUpdateBtn.IsEnabled = false; CheckUpdateBtn.IsEnabled = false;
        try
        {
            var progress = new Progress<double>(p => UpdateText.Text = Loc.F("Pobieranie… {0:P0}", p));
            var tmp = await Updater.DownloadAsync(_update, exe + ".new", progress);
            UpdateText.Text = Loc.T("Instalowanie…");
            UpdateService.Install(exe, tmp);
            RestartApp();
        }
        catch (Exception ex)
        {
            UpdateText.Text = Loc.T("Aktualizacja nie powiodła się: ") + ex.Message + "\n" + Loc.T("Obecna wersja pozostała bez zmian. Możesz pobrać nową ręcznie ze strony wydań.");
            InstallUpdateBtn.IsEnabled = true; CheckUpdateBtn.IsEnabled = true;
        }
    }

    private string? SelectedLeague => LeagueBox.SelectedItem as string is { } l && l != Loc.T("(wszystkie ligi)") ? l : null;

    private void ReloadLeagues()
    {
        var was = _loading; _loading = true;
        var l = _db.Leagues(Guild); l.Insert(0, Loc.T("(wszystkie ligi)"));       // ordered by latest activity: default to the current league
        LeagueBox.ItemsSource = l;
        LeagueBox.SelectedItem = _cfg.League != null && l.Contains(_cfg.League) ? _cfg.League : l[Math.Min(1, l.Count - 1)];
        _loading = was; if (!was) Refresh();
    }

    private string Local(DateTime? utc, bool exact = true) =>
        utc is not { } t ? "—" : TimeZoneInfo.ConvertTimeFromUtc(t, _tz).ToString(exact ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd");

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

    // ---------- import ----------
    private void OnImport(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "CSV|*.csv;*.txt|" + Loc.T("Wszystkie pliki") + "|*.*", Multiselect = true, Title = Loc.T("Wybierz plik(i) CSV z historii stasha") };
        if (dlg.ShowDialog() == true) ImportFiles(dlg.FileNames, silent: false);
    }
    private void OnDrop(object s, DragEventArgs e) { if (e.Data.GetData(DataFormats.FileDrop) is string[] f) ImportFiles(f, silent: false); }

    private bool ImportFiles(IEnumerable<string> files, bool silent, bool scan = false)
    {
        if (!HasGuildId()) return false;      // data is stored per guild: never import into an unnamed bucket
        var msgs = new List<string>(); var errors = new List<string>(); int added = 0, dup = 0;
        var opt = new ImportOptions(Guild, SelectedLeague, TimeSpan.FromHours(_cfg.AssumedUtcOffsetHours));
        foreach (var f in files)
        {
            try
            {
                var r = _import.ImportFile(f, opt); added += r.RowsInserted; dup += r.RowsDuplicate;
                msgs.Add(Loc.F("{0}: {1} nowych, {2} już było", r.File, r.RowsInserted, r.RowsDuplicate) + (r.Warnings.Count > 0 ? " (" + string.Join("; ", r.Warnings) + ")" : ""));
            }
            catch (Exception ex) { errors.Add($"{Path.GetFileName(f)}: {ex.Message}"); }
        }
        if (errors.Count > 0 && !silent) MessageBox.Show(Loc.T("Nie udało się wczytać:") + "\n\n" + string.Join("\n", errors), Loc.T("Import CSV"), MessageBoxButton.OK, MessageBoxImage.Warning);
        if (scan && added == 0) return false;
        if (errors.Count > 0 && silent && !scan) Status.Text = Loc.T("Pominięto plik, który nie wygląda na historię stasha: ") + string.Join("; ", errors);
        else Status.Text = msgs.Count > 0 ? Loc.F("Zaimportowano: {0} nowych operacji ({1} powtórzeń pominięto). ", added, dup) + string.Join(" | ", msgs) : Status.Text;
        if (msgs.Count > 0)
        {
            _cfg.League = null; ReloadLeagues(); Tabs.SelectedIndex = 0;
            ReminderBar.Visibility = Visibility.Collapsed; _snoozeUntil = null;
            if (added > 0) { var m = Status.Text; if (GenerateDailyReport() is { } day) Status.Text = m + Loc.F(" Raport dzienny za {0:yyyy-MM-dd} jest gotowy w Podsumowaniu.", day); }
        }
        return msgs.Count > 0;
    }

    /// <summary>Imports every guild-export CSV from the download folder that is not in the database yet (re-imports are no-ops thanks to dedup).</summary>
    private void ScanFolder(bool silent)
    {
        var dir = !string.IsNullOrEmpty(_cfg.WatchFolder) ? _cfg.WatchFolder : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (!Directory.Exists(dir)) { if (!silent) Status.Text = Loc.T("Folder nie istnieje: ") + dir; return; }
        if (silent && !_cfg.WatchEnabled) return;
        var files = new DirectoryInfo(dir).EnumerateFiles("*.csv").Where(f => f.LastWriteTime > DateTime.Now.AddDays(-45)).OrderBy(f => f.LastWriteTime).Select(f => f.FullName).ToList();
        var any = false; foreach (var f in files) any |= AutoImportOne(f, scan: true);
        if (!any && !silent) Status.Text = files.Count == 0 ? Loc.F("W folderze {0} nie ma plików CSV.", dir) : Loc.T("Odświeżono – nic nowego do wczytania.");
    }
    private void OnRefreshFolder(object s, RoutedEventArgs e) => ScanFolder(silent: false);

    private void OnPickFolder(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = Loc.T("Folder, do którego pobierasz pliki CSV") };
        if (d.ShowDialog() == true) SetWatchFolder(d.FolderName);
    }
    private void OnWatchDownloads(object s, RoutedEventArgs e) =>
        SetWatchFolder(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
    private void SetWatchFolder(string path)
    {
        _cfg.WatchFolder = path; _cfg.WatchEnabled = true; WatchCheck.IsChecked = true; _cfg.Save(_dir);
        StartWatcher(); UpdateWatchText();
        Status.Text = Loc.F("Obserwuję folder {0} – nowe pliki CSV z historią zaimportują się same.", path);
    }
    private void OnWatchToggle(object s, RoutedEventArgs e)
    {
        _cfg.WatchEnabled = WatchCheck.IsChecked == true; _cfg.Save(_dir);
        if (_cfg.WatchEnabled) { if (string.IsNullOrEmpty(_cfg.WatchFolder)) OnWatchDownloads(s, e); else StartWatcher(); }
        else { _watcher?.Dispose(); _watcher = null; }
        UpdateWatchText();
    }
    private void UpdateWatchText() => WatchFolderText.Text = string.IsNullOrEmpty(_cfg.WatchFolder) ? Loc.T("Folder nie wybrany.") : Loc.T("Folder: ") + _cfg.WatchFolder + (_cfg.WatchEnabled ? Loc.T("  (obserwowany)") : Loc.T("  (wyłączone)"));
    private void StartWatcher()
    {
        _watcher?.Dispose(); _watcher = null;
        if (string.IsNullOrEmpty(_cfg.WatchFolder) || !Directory.Exists(_cfg.WatchFolder)) { Status.Text = Loc.T("Wybrany folder nie istnieje."); return; }
        _watcher = new FileSystemWatcher(_cfg.WatchFolder, "*.csv") { EnableRaisingEvents = true };
        _watcher.Created += (_, a) => Dispatcher.InvokeAsync(async () => await AutoImport(a.FullPath));
        _watcher.Renamed += (_, a) => Dispatcher.InvokeAsync(async () => await AutoImport(a.FullPath));
    }
    private async Task AutoImport(string path)
    {
        for (int i = 0; i < 10; i++)                              // the browser may still be writing the file
        {
            await Task.Delay(500);
            try { using var _ = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None); break; } catch (IOException) { }
        }
        try { AutoImportOne(path, scan: false); } catch (Exception ex) { Status.Text = Loc.T("Auto-import: ") + ex.Message; }
    }

    /// <summary>
    /// The only door for files nobody handed to the program: it must be a genuine GGG stash-history export that was not imported
    /// before, and the folder must have been confirmed by the admin once. Anything else is ignored silently.
    /// </summary>
    private bool AutoImportOne(string path, bool scan)
    {
        if (Guild.Length == 0) return false;
        byte[] bytes; try { bytes = File.ReadAllBytes(path); } catch (IOException) { return false; }
        var chk = ExportParser.Check(bytes);
        if (!chk.Ok || _import.WasImported(bytes, Guild)) return false;
        var folder = GuildSettings.NormalizeFolder(Path.GetDirectoryName(path)!);
        if (!_cfg.IsTrusted(folder))
        {
            if (_declinedFolders.Contains(folder)) return false;
            string D(DateTime? d) => d is { } t ? TimeZoneInfo.ConvertTimeFromUtc(t, _tz).ToString("yyyy-MM-dd HH:mm") : "?";
            var ask = MessageBox.Show(Loc.F("W folderze {0} znaleziono plik „{1}”, który wygląda na eksport historii stasha gildii ({2} wpisów, {3} – {4}, liga: {5}).\n\nZaimportować go?\n„Tak” – zaimportuje plik i zaufa temu folderowi: kolejne pliki w formacie eksportu GGG z tego folderu będą wczytywane automatycznie.\n„Nie” – pominie plik.",
                PromptText.Safe(Path.GetDirectoryName(path), 120), PromptText.Safe(Path.GetFileName(path), 80), chk.Rows, D(chk.FirstUtc), D(chk.LastUtc), PromptText.SafeList(chk.Leagues)), AppInfo.Name, MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (ask != MessageBoxResult.Yes) { _declinedFolders.Add(folder); return false; }
            _cfg.Trust(folder); _cfg.Save(_dir);
        }
        return ImportFiles([path], silent: true, scan: scan);
    }

    // ---------- import history / undo ----------
    private void RefreshImports()
    {
        var rows = _db.Imports(Guild).Select(i => new ImportRow(i.Id, TimeZoneInfo.ConvertTimeFromUtc(i.AtUtc, _tz).ToString("yyyy-MM-dd HH:mm"), i.File, i.Rows, i.Inserted,
            i.Undoable ? "" : Loc.T("starszy import – nie można cofnąć"), i.Undoable)).ToList();
        ImportGrid.ItemsSource = rows;
    }

    private void OnUndoImport(object s, RoutedEventArgs e)
    {
        if (ImportGrid.SelectedItem is not ImportRow r) { Status.Text = Loc.T("Zaznacz import na liście."); return; }
        if (!r.Undoable) { Status.Text = Loc.T("Ten import pochodzi ze starszej wersji programu i nie można go cofnąć."); return; }
        if (MessageBox.Show(Loc.F("Cofnąć import „{0}”? Zostanie usuniętych {1} operacji dodanych przez ten plik (razem z ich notatkami). Tej czynności nie można cofnąć – plik możesz zaimportować ponownie.", r.File, r.Inserted),
                AppInfo.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var removed = _db.UndoImport(r.Id);
        _cfg.League = null; ReloadLeagues(); Refresh();
        Status.Text = Loc.F("Cofnięto import „{0}”: usunięto {1} operacji.", r.File, removed);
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
        _ranged = FlowOp.Build(inRange, flow).Where(v => HideMoves.IsChecked != true || v.Flow?.InternalMove != true).ToList();
        var hiddenMoves = inRange.Count - _ranged.Count;
        _stats = StatsCalculator.Compute(_ranged);
        _alerts = AlertEngine.Detect(_ranged, _cfg.Alerts, _tz);
        _reviews = _db.Reviews();

        var noTime = all.Count(o => o.TimeUtc == null);
        Status.Text = Loc.F("{0} operacji w wybranym okresie (w bazie łącznie {1})", _ranged.Count, all.Count) + (hiddenMoves > 0 ? Loc.F("; ukryto {0} przesunięć w stashu", hiddenMoves) : "") +
                      (noTime > 0 && _rangeKind != RangeKind.AllLeague ? Loc.F("; {0} wpisów bez daty pominięto", noTime) : "") + ".";

        _memberRows = _stats.OrderByDescending(m => m.TotalOps).Select(m => new MemberRow(m, m.Account, m.AddUnits, m.RemoveUnits, m.Balance,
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

    // ---------- daily update: freshness, end-of-day reminder, automatic daily report ----------
    private static string StartupLnk => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Guild Stash Manager.lnk");

    private DateTime? LastImportLocal() => _db.LastImportUtc(Guild) is { } u ? TimeZoneInfo.ConvertTimeFromUtc(u, _tz) : null;

    private void UpdateFreshness(List<GuildOp> all)
    {
        var imp = LastImportLocal(); var latest = all.Where(o => o.TimeUtc != null).Select(o => o.TimeUtc).DefaultIfEmpty(null).Max();
        if (imp == null) { Fresh.Text = Loc.T("Brak zaimportowanych danych"); Fresh.Foreground = (System.Windows.Media.Brush)FindResource("Muted"); return; }
        var fresh = DateTime.Now - imp.Value < TimeSpan.FromHours(26);
        Fresh.Text = Loc.F("● Ostatni import: {0:yyyy-MM-dd HH:mm}", imp) + (latest != null ? Loc.F("  ·  dane do: {0}", Local(latest)) : "") + (fresh ? "" : Loc.T("  – czas na nowy eksport"));
        Fresh.Foreground = new System.Windows.Media.SolidColorBrush(fresh ? System.Windows.Media.Color.FromRgb(0x4A, 0xDE, 0x80) : System.Windows.Media.Color.FromRgb(0xFB, 0xBF, 0x24));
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
    }

    private void OnRankChanged(object? s, SelectionChangedEventArgs? e)
    {
        if (_loading || RankBox.SelectedIndex < 0) return;
        RankGrid.ItemsSource = Rankings.Build(_stats, RankKinds[RankBox.SelectedIndex].Key, 20).Select((r, i) => new RankRow(i + 1, r.Account, r.Display)).ToList();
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
            Loc.F("Bilans: {0:+0;-0;0} szt.", st.Balance) + "\n" + Loc.F("Z wyciągniętych: cudzych {0} op., własnych {1}, nieznanych {2}", st.TookOthersOps, st.TookOwnOps, st.TookUnknownOps) + "\n" + Loc.F("Ostatnia aktywność: {0}", m.Last);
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
