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

/// <summary>MainWindow: CSV import, folder watching, import history and undo.</summary>
public partial class MainWindow
{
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
}
