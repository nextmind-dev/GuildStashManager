using System.IO;
using System.Windows;
using GuildStash.Core;

namespace GuildStash.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // An admin tool must never vanish silently: show the error and keep a log next to the database.
        DispatcherUnhandledException += (_, a) => { Report(a.Exception); a.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Report(a.ExceptionObject as Exception);
        base.OnStartup(e);
    }

    private static void Report(Exception? ex)
    {
        try
        {
            var dir = GuildSettings.DefaultDir; Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.log"), $"[{DateTime.Now:u}] {ex}\n\n");
        }
        catch { /* logging must not throw */ }
        MessageBox.Show(Loc.T("Wystąpił błąd:") + $"\n\n{ex?.Message}\n\n" + Loc.T("Szczegóły zapisano w crash.log w folderze danych programu."), AppInfo.Name, MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
