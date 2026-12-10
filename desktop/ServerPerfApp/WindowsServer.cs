using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>
    /// Which OS each server runs, found over SSH the first time and remembered in
    /// %USERPROFILE%\serverperf\server-os.txt ("user@host=windows", one per line).
    /// Linux servers run "python3 ~/serverperf/serverstat.py ..."; Windows servers run
    /// "serverperf\serverstat.cmd ...", which install-windows.ps1 puts in the user's
    /// home folder (where Windows' SSH server starts, from cmd or PowerShell alike).
    /// </summary>
    static class ServerOs
    {
        public const string Linux = "linux", Windows = "windows";
        const string WinCollector = @"serverperf\serverstat.cmd";
        static readonly object gate = new object();
        static Dictionary<string, string> cache;

        static string FilePath { get { return Path.Combine(Config.Dir, "server-os.txt"); } }

        static Dictionary<string, string> Load()
        {
            if (cache != null) return cache;
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(FilePath))
                    foreach (var l in File.ReadAllLines(FilePath))
                    {
                        int eq = l.LastIndexOf('=');
                        if (eq > 0) d[l.Substring(0, eq).Trim()] = l.Substring(eq + 1).Trim();
                    }
            }
            catch (Exception) { }
            return cache = d;
        }

        /// <summary>"linux", "windows", or null when not known yet.</summary>
        public static string Get(string server)
        {
            if (string.IsNullOrEmpty(server)) return null;
            lock (gate)
            {
                string os;
                return Load().TryGetValue(server, out os) ? os : null;
            }
        }

        public static bool IsWindows(string server) { return Get(server) == Windows; }

        public static void Set(string server, string os)
        {
            if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(os)) return;
            lock (gate)
            {
                var d = Load();
                string old;
                if (d.TryGetValue(server, out old) && old == os) return;
                d[server] = os;
                try
                {
                    Directory.CreateDirectory(Config.Dir);
                    File.WriteAllLines(FilePath, d.Select(kv => kv.Key + "=" + kv.Value));
                }
                catch (Exception) { }
            }
        }

        /// <summary>Ask the server what it runs (blocking; two quick SSH calls at most). Throws if SSH can't get in.</summary>
        public static string Detect(string server)
        {
            // uname answers on Linux (and macOS/BSD). On Windows it's an unknown command, and "ver"
            // answers instead when the SSH shell is cmd (the default). "cmd /c ver" can't be the first
            // try: cmd strips the app's quotes around it so the inner cmd sees ver" and fails. It is
            // the fallback for servers whose SSH shell is PowerShell, where plain ver doesn't exist.
            var u = Run(server, "uname -s");
            if (u.Item1 == 255) throw new Exception(Ssh.Clean(u.Item3, 255));
            if (Regex.IsMatch(u.Item2, @"\b(Linux|Darwin|FreeBSD|OpenBSD|NetBSD)\b")) { Set(server, Linux); return Linux; }
            foreach (var probe in new[] { "ver", "cmd /c ver" })
            {
                var v = Run(server, probe);
                if (v.Item1 == 255) throw new Exception(Ssh.Clean(v.Item3, 255));
                if (v.Item2.IndexOf("Windows", StringComparison.OrdinalIgnoreCase) >= 0) { Set(server, Windows); return Windows; }
            }
            return null;
        }

        /// <summary>Exit code, stdout and stderr of one command (ssh exits 255 when it can't connect or log in).</summary>
        static Tuple<int, string, string> Run(string server, string cmd)
        {
            using (var p = Process.Start(Ssh.StartRaw(server, cmd)))
            {
                p.StandardInput.Close();
                var err = p.StandardError.ReadToEndAsync();
                string outText = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(30000)) { try { p.Kill(); } catch (Exception) { } return Tuple.Create(-1, outText, "timed out"); }
                return Tuple.Create(p.ExitCode, outText ?? "", err.Wait(2000) ? err.Result : "");
            }
        }

        /// <summary>
        /// The app writes collector commands the Linux way ("python3 ~/serverperf/serverstat.py --x 'y'").
        /// For a Windows server, run serverstat.cmd instead, with cmd-style quotes.
        /// </summary>
        public static string ForServer(string server, string remoteCmd)
        {
            if (remoteCmd == null || !IsWindows(server)) return remoteCmd;
            string linux = Config.Python + " " + Config.RemoteScript;
            if (!remoteCmd.StartsWith(linux)) return remoteCmd;
            string rest = remoteCmd.Substring(linux.Length);
            rest = Regex.Replace(rest, @"'([^'""]*)'", "\"$1\"");
            return WinCollector + rest;
        }

        /// <summary>
        /// Get a Windows server ready to install or update ServerPerf, and return the command that runs it.
        /// The app downloads install-windows.ps1 itself (pinned to the commit), copies it to the server's
        /// home folder with scp, and the command runs that file. Nothing is downloaded and run in one go,
        /// and no encoded command is used: antivirus treats both as a sign of malware (Defender
        /// quarantined the app for it, 2026-12-10). Blocking; call it off the UI thread.
        /// </summary>
        public static string PrepareWindowsInstall(string server, string commit)
        {
            bool pinned = commit != null && Regex.IsMatch(commit, "^[0-9a-f]{40}$");
            string script = GitHub.RawFile(pinned ? commit : "main", "server/install-windows.ps1");
            string local = Path.Combine(Config.Dir, "install-windows.ps1");
            Directory.CreateDirectory(Config.Dir);
            File.WriteAllText(local, script, new UTF8Encoding(true));   // BOM, so Windows PowerShell 5.1 reads it as UTF-8
            Ssh.Upload(server, local, WinInstaller);
            // Windows' SSH server starts in the user's home folder, where the file now is. The scp'd copy
            // has no "downloaded from the internet" mark, so RemoteSigned lets it run.
            return "powershell -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File " + WinInstaller + " -Json" + (pinned ? " -Commit " + commit : "");
        }

        const string WinInstaller = "serverperf-install.ps1";

        public const string LinuxInstallCommand = "curl -fsSL https://raw.githubusercontent.com/" + GitHub.Repo + "/main/server/install.sh | bash";

        /// <summary>Does this SSH error mean the collector isn't there (as opposed to the server being down)?</summary>
        public static bool LooksMissing(string error)
        {
            if (string.IsNullOrEmpty(error)) return false;
            return error.Contains("is not recognized as an internal or external command")           // cmd
                || error.Contains("The system cannot find the path specified")
                || error.Contains("is not recognized as the name of a cmdlet")                         // PowerShell
                || (error.Contains("serverstat") && (error.Contains("No such file or directory") || error.Contains("can't open file")))
                || error.Contains("python3: command not found") || error.Contains("python3: not found");
        }
    }

    partial class MainWindow
    {
        readonly HashSet<string> installOffered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The current server's OS changed what it can do: hide what only works on Linux.</summary>
        void ApplyServerOs()
        {
            if (instPage == null || netPage == null || backupsPage == null || filesPage == null) return;   // not built yet
            bool win = ServerOs.IsWindows(server);
            var vis = win ? Visibility.Collapsed : Visibility.Visible;
            foreach (var b in new[] { navInst, navNet, navBackups, navFiles })
                if (b != null) b.Visibility = vis;
            // If one of those pages was open, go back to the overview.
            if (win && (instPage.Visibility == Visibility.Visible || netPage.Visibility == Visibility.Visible
                || backupsPage.Visibility == Visibility.Visible || filesPage.Visibility == Visibility.Visible))
                ShowPage(0);
            tabStrip.InvalidateMeasure();
        }

        /// <summary>After a server is added: find its OS and, if ServerPerf isn't on it, offer to install it.</summary>
        async void CheckNewServer(string srv)
        {
            string os;
            try { os = await Task.Run(() => ServerOs.Detect(srv)); }
            catch (Exception e)
            {
                Tell("Couldn't log in to " + srv + " over SSH:\n\n" + e.Message + "\n\nSSH key login has to work first. "
                    + "On a Windows server, turn on OpenSSH Server and add your key (see the README).", "Add a server");
                return;
            }
            if (srv == server) ApplyServerOs();
            if (os == null) return;
            bool installed;
            try
            {
                await Ssh.RunJson(srv, Config.Python + " " + Config.RemoteScript + " --display-config");
                installed = true;
            }
            catch (Exception) { installed = false; }
            if (installed || installOffered.Contains(srv)) return;
            installOffered.Add(srv);
            if (Confirm(srv + " runs " + (os == ServerOs.Windows ? "Windows" : "Linux") + " and doesn't have ServerPerf on it yet.\n\nInstall it now?",
                "Install ServerPerf", null, "Install"))
                InstallCollector(srv);
        }

        /// <summary>A connection error that means ServerPerf isn't installed: offer to install it, once.</summary>
        void MaybeOfferInstall(string srv, string error)
        {
            if (!ServerOs.LooksMissing(error) || installOffered.Contains(srv)) return;
            installOffered.Add(srv);
            Dispatcher.BeginInvoke(new Action(() => CheckNewServer(srv)));
        }

        /// <summary>Install or update ServerPerf on a server: Linux in a terminal (sudo asks for your password), Windows here with progress.</summary>
        async void InstallCollector(string srv)
        {
            string os = ServerOs.Get(srv);
            if (os == null)
            {
                try { os = await Task.Run(() => ServerOs.Detect(srv)); }
                catch (Exception e) { Tell("Couldn't log in to " + srv + ":\n\n" + e.Message, "Install ServerPerf"); return; }
                if (srv == server) ApplyServerOs();
            }
            if (os == null) { Tell("Couldn't tell which OS " + srv + " runs (neither uname nor ver answered).", "Install ServerPerf"); return; }
            if (os == ServerOs.Linux)
            {
                OpenTerminal(srv, ServerOs.LinuxInstallCommand, "Install ServerPerf on " + srv.Substring(srv.IndexOf('@') + 1));
                Tell("The installer is running in the terminal window. It asks for your sudo password once.\n\n"
                    + "ServerPerf connects by itself when it's done.", "Install ServerPerf");
                return;
            }

            var win = ToolWindow("Install ServerPerf on " + srv, 760, 520);
            var dock = new DockPanel { Margin = new Thickness(16) };
            var status = Text("Installing on " + srv + " (Windows) ...", 15, Theme.Title, FontWeights.SemiBold);
            status.TextWrapping = TextWrapping.Wrap;
            status.Margin = new Thickness(0, 0, 0, 6);
            DockPanel.SetDock(status, Dock.Top);
            dock.Children.Add(status);
            var note = Text("Python is installed first if the server has none (from python.org). Takes a minute or two.", 12.5, Theme.Dim);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 0, 0, 10);
            DockPanel.SetDock(note, Dock.Top);
            dock.Children.Add(note);
            var log = new TextBox
            {
                IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Theme.ChartBack, Foreground = Theme.Text,
                BorderBrush = Theme.CardEdge, Padding = new Thickness(6),
            };
            dock.Children.Add(log);
            win.Content = dock;
            bool closed = false;
            win.Closed += (s, e) => closed = true;
            win.Show();
            Action<string> append = t => { if (closed) return; log.AppendText(t + "\n"); log.ScrollToEnd(); };

            string sha = updates != null ? updates.MainSha : null;
            try
            {
                append("Copying the installer to " + srv + " ...");
                string cmd = await Task.Run(() => ServerOs.PrepareWindowsInstall(srv, sha));
                var res = Json.Parse(await Ssh.RunStream(srv, cmd, null,
                    d => Dispatcher.BeginInvoke(new Action(() => append(Json.Str(d, "line") ?? "")))));
                bool ok = Json.Get(res, "ok") is bool && (bool)Json.Get(res, "ok");
                append((ok ? "OK: " : "Failed: ") + Json.Str(res, "message"));
                if (!closed) status.Text = ok ? "ServerPerf is installed on " + srv : "The install didn't finish (see below)";
                if (ok) RestartServerStream(srv);
            }
            catch (Exception e)
            {
                append("Failed: " + e.Message);
                if (!closed) status.Text = "The install didn't finish (see below)";
            }
        }

        /// <summary>Reconnect a server's readings, so they come from the newly installed collector.</summary>
        void RestartServerStream(string srv)
        {
            if (srv == server) Connect();
            else if (watches.ContainsKey(srv)) { watches[srv].Stream.Stop(); watches.Remove(srv); SyncWatches(); }
        }
    }
}
