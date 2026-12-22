using System;
using System.Threading;
using System.Windows;

namespace ServerPerf
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // Task Scheduler runs "ServerPerfApp.exe --pc-backup NAME": back up this PC, no window.
            if (args.Length >= 2 && args[0].Equals("--pc-backup", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = PcBackup.RunHeadless(args[1]);
                return;
            }
            // "--backup-order SERVER": run that server's backups one after another (BackupOrder.cs).
            if (args.Length >= 2 && args[0].Equals("--backup-order", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = Orders.RunHeadless(args[1]);
                return;
            }
            // "--preview-instances SAMPLES OUTDIR [WIDTHS]": draw the Instances tab to PNGs (Preview.cs).
            if (args.Length >= 3 && args[0].Equals("--preview-instances", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = MainWindow.RenderPreview(args[1], args[2], args.Length > 3 ? args[3] : null);
                return;
            }
            // "--preview-home SAMPLE.json OUTDIR [WIDTHS]": draw the Home screen to PNGs (Preview.cs).
            if (args.Length >= 3 && args[0].Equals("--preview-home", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = MainWindow.RenderHomePreview(args[1], args[2], args.Length > 3 ? args[3] : null);
                return;
            }
            // "--preview-security STATUS.json OUT.png": draw the Security window (Security.cs).
            if (args.Length >= 3 && args[0].Equals("--preview-security", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = MainWindow.RenderSecurityPreview(args[1], args[2]);
                return;
            }
            // "--preview-backup-disks SAMPLE.json OUT.png": draw the Backup disks card (BackupDisks.cs).
            if (args.Length >= 3 && args[0].Equals("--preview-backup-disks", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = MainWindow.RenderBackupDisksPreview(args[1], args[2]);
                return;
            }
            // "--preview-settings CONFIG.json OUT.png": draw an instance's Settings window (InstanceSettings.cs).
            if (args.Length >= 3 && args[0].Equals("--preview-settings", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = MainWindow.RenderSettingsPreview(args[1], args[2]);
                return;
            }
            // "--preview-move OUTDIR": draw the Files tab and its Move window from made-up folders (MoveFiles.cs).
            if (args.Length >= 2 && args[0].Equals("--preview-move", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = MainWindow.RenderMovePreview(args[1]);
                return;
            }
            // "--render-history history.json sample.json out.png ...": a picture of History cards (Shots.cs).
            if (args.Length >= 4 && args[0].Equals("--render-history", StringComparison.OrdinalIgnoreCase))
            {
                Environment.ExitCode = MainWindow.RenderHistoryShot(args);
                return;
            }
            bool created;
            using (var mutex = new Mutex(true, "ServerPerfApp-single-instance", out created))
            {
                if (!created)
                {
                    // Already running: ask the running copy to show itself.
                    try { using (var ev = EventWaitHandle.OpenExisting("ServerPerfApp-show")) ev.Set(); } catch (Exception) { }
                    return;
                }
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                // A bug in one card shouldn't take the whole app down: write it to crash.log and carry on.
                bool told = false;
                app.DispatcherUnhandledException += (s, e) =>
                {
                    LogCrash(e.Exception);
                    e.Handled = true;
                    if (told) return;
                    told = true;
                    try
                    {
                        DarkWindow.Tell(null, "Something went wrong, but ServerPerf kept running:\n\n" + e.Exception.Message
                            + "\n\nDetails are in " + System.IO.Path.Combine(Config.Dir, "crash.log") + ".", "ServerPerf - Error");
                    }
                    catch (Exception) { }
                };
                AppDomain.CurrentDomain.UnhandledException += (s, e) => LogCrash(e.ExceptionObject as Exception);
                try
                {
                    // Dark styles for buttons, scrollbars and tooltips.
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("/ServerPerfApp;component/Theme.xaml", UriKind.Relative)
                    });
                }
                catch (Exception) { }
                bool minimized = Array.Exists(args, a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
                new MainWindow(minimized);
                app.Run();
                GC.KeepAlive(mutex);
            }
        }

        static void LogCrash(Exception e)
        {
            try
            {
                System.IO.Directory.CreateDirectory(Config.Dir);
                System.IO.File.AppendAllText(System.IO.Path.Combine(Config.Dir, "crash.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + (e == null ? "unknown error" : e.ToString()) + "\r\n\r\n");
            }
            catch (Exception) { }
        }
    }
}
