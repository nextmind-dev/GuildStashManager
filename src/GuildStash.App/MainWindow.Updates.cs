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

/// <summary>MainWindow: in-app update check and installation.</summary>
public partial class MainWindow
{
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
}
