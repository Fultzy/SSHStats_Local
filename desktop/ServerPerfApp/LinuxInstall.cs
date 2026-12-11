using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>What a Linux server has, for installing ServerPerf on it from the app.</summary>
    class LinuxProbe
    {
        public bool Helper;     // serverperf-admin with self-update, runnable with sudo -n: installs need no password
        public bool NoPass;     // sudo works without a password for this user
        public bool HasSudo, Fetch, Python, Installed;
        public string Commit;
        public List<string> Options = new List<string>();   // --no-* options from the last install
    }

    /// <summary>
    /// Installs or repairs the collector on a Linux server over the app's own SSH connection, with
    /// the output shown in the app (no terminal window). install.sh is saved to a temporary file on
    /// the server and run from there, as root through sudo in its "root mode" (SP_AS_USER), so it
    /// never stops to ask anything. The sudo password goes over SSH's stdin to sudo -S: it is never
    /// on a command line and never saved. Once ServerPerf's helper is on the server, installs and
    /// updates go through it instead (sudo -n ... self-update) and need no password at all.
    /// </summary>
    static class LinuxSetup
    {
        public const string Helper = "/usr/local/lib/serverperf/serverperf-admin";

        /// <summary>The parts install.sh can leave out: its option, a label and a tooltip.</summary>
        public static readonly string[][] Parts =
        {
            new[] { "--no-recorder", "History and alerts (recorder service)", "Keeps readings for the History tab and sends Windows/Discord alerts, also while this PC is off" },
            new[] { "--no-health", "Disk and RAID health check", "A root timer that reads SMART and RAID status every 5 minutes" },
            new[] { "--no-ipmi", "Fans and power from the BMC (IPMI)", "Only does anything on servers with a BMC, like Dell iDRAC" },
            new[] { "--no-controls", "Server controls from this app", "Restart services, install updates, power, and password-free updates of ServerPerf. Adds a sudo rule for one ServerPerf file only" },
            new[] { "--no-web", "Web dashboard on your home network", "Read-only, password protected. A password is made up for you and shown in the log" },
            new[] { "--no-discord-bot", "Discord command bot", "Waits quietly until you give it a bot token" },
        };

        /// <summary>One SSH call that says what the server has. Blocking; throws if SSH can't get in.</summary>
        public static LinuxProbe Probe(string server)
        {
            string cmd = "b(){ if \"$@\" >/dev/null 2>&1; then echo true; else echo false; fi; }; "
                + "printf '{\"helper\":%s,\"nopass\":%s,\"sudo\":%s,\"python\":%s,\"fetch\":%s,\"installed\":%s,\"version\":%s}\\n' "
                + "\"$(b sh -c 'grep -qs self-update " + Helper + " && sudo -n -l " + Helper + "')\" "
                + "\"$(b sudo -n true)\" \"$(b command -v sudo)\" \"$(b command -v python3)\" "
                + "\"$(b sh -c 'command -v curl || command -v wget')\" \"$(b test -f ~/serverperf/serverstat.py)\" "
                + "\"$(cat ~/serverperf/version.json 2>/dev/null || echo null)\"";
            var d = Json.Parse(Ssh.RunJson(server, cmd).Result);
            Func<string, bool> flag = k => Json.Get(d, k) is bool && (bool)Json.Get(d, k);
            var p = new LinuxProbe
            {
                Helper = flag("helper"), NoPass = flag("nopass"), HasSudo = flag("sudo"),
                Python = flag("python"), Fetch = flag("fetch"), Installed = flag("installed"),
            };
            var v = Json.Obj(d, "version");
            string sha = Json.Str(v, "commit");
            p.Commit = sha != null && Regex.IsMatch(sha, "^[0-9a-f]{40}$") ? sha : null;
            foreach (var o in Json.Arr(v, "options"))
            {
                string s = o as string;
                if (s != null && Parts.Any(x => x[0] == s)) p.Options.Add(s);
            }
            return p;
        }

        /// <summary>Checks a sudo password (sent on stdin). Null when it works, else what went wrong.</summary>
        public static async Task<string> CheckSudo(string server, string password)
        {
            var lines = new List<string>();
            int code = await Ssh.RunText(server, "sudo -S -p '' -k true", password, l => { lock (lines) lines.Add(l); });
            if (code == 0) return null;
            string all = string.Join("\n", lines);
            if (code == 255) return "Couldn't connect: " + Ssh.Clean(all, code);
            if (all.Contains("not in the sudoers") || all.Contains("not allowed to"))
                return "Your user on this server can't use sudo, which installing needs. Add it to the sudo group first.";
            return "That password didn't work. It's your password on the server (the one sudo asks for).";
        }

        /// <summary>The command that downloads install.sh (pinned to a commit when known) and runs it as root for you.</summary>
        public static string InstallCommand(string commit, bool noPassword, IEnumerable<string> options)
        {
            bool pinned = commit != null && Regex.IsMatch(commit, "^[0-9a-f]{40}$");
            string url = "https://raw.githubusercontent.com/" + GitHub.Repo + "/" + (pinned ? commit : "main") + "/server/install.sh";
            var opts = (options ?? Enumerable.Empty<string>()).Where(o => Parts.Any(x => x[0] == o)).ToList();
            if (pinned) opts.Insert(0, "--commit " + commit);
            return "f=$(mktemp) || exit 1; trap 'rm -f \"$f\"' EXIT; "
                + "if command -v curl >/dev/null; then curl -fsSL " + url + " -o \"$f\"; else wget -qO \"$f\" " + url + "; fi "
                + "|| { echo \"Couldn't download the installer from GitHub.\"; exit 1; }; "
                + (noPassword ? "sudo -n" : "sudo -S -p ''")
                + " env SP_AS_USER=\"$(id -un)\" DEBIAN_FRONTEND=noninteractive bash \"$f\""
                + (opts.Count > 0 ? " " + string.Join(" ", opts) : "") + " 2>&1";
        }
    }

    partial class MainWindow
    {
        /// <summary>
        /// Run the Linux install: through the helper when it's there (no password), else install.sh as
        /// root with the given sudo password (null when sudo needs none). Lines go to append on the UI thread.
        /// </summary>
        async Task<bool> RunLinuxInstall(string srv, string sha, bool useHelper, bool noPassword, string password,
            IEnumerable<string> options, Action<string> append)
        {
            Action<string> onLine = l => Dispatcher.BeginInvoke(new Action(() => append(l)));
            if (useHelper)
            {
                var res = Json.Parse(await Ssh.RunLines(srv, AdminCmd + "self-update", onLine));
                bool ok = Json.Get(res, "ok") is bool && (bool)Json.Get(res, "ok");
                append((ok ? "OK: " : "Failed: ") + Json.Str(res, "message"));
                return ok;
            }
            int code = await Ssh.RunText(srv, LinuxSetup.InstallCommand(sha, noPassword, options), noPassword ? null : password, onLine);
            await Task.Delay(200);   // let the last lines reach the log first
            if (code == 0) append("OK: ServerPerf is installed.");
            else append("Failed: the installer stopped (exit code " + code + ")" + (code == 255 ? ", the SSH connection dropped" : "") + ".");
            return code == 0;
        }

        /// <summary>The install window for a Linux server: choose the parts, type the sudo password once, watch it run.</summary>
        async void InstallLinuxWindow(string srv)
        {
            var win = ToolWindow("Install ServerPerf on " + srv, 780, 640);
            var dock = new DockPanel { Margin = new Thickness(16) };
            var status = Text("Checking " + srv + " ...", 15, Theme.Title, FontWeights.SemiBold);
            status.TextWrapping = TextWrapping.Wrap;
            status.Margin = new Thickness(0, 0, 0, 6);
            DockPanel.SetDock(status, Dock.Top);
            dock.Children.Add(status);
            var note = Text("", 12.5, Theme.Dim);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 0, 0, 10);
            DockPanel.SetDock(note, Dock.Top);
            dock.Children.Add(note);

            var form = new StackPanel { Visibility = Visibility.Collapsed };
            DockPanel.SetDock(form, Dock.Top);
            dock.Children.Add(form);
            var partsPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            var checks = new List<Tuple<string, CheckBox>>();
            foreach (var part in LinuxSetup.Parts)
            {
                var cb = new CheckBox { Content = part[1], ToolTip = part[2], IsChecked = true, Foreground = Theme.Text, Margin = new Thickness(0, 3, 0, 3) };
                checks.Add(Tuple.Create(part[0], cb));
                partsPanel.Children.Add(cb);
            }
            form.Children.Add(partsPanel);
            var pwRow = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            var pwLabel = Text("Your sudo password on the server (used for this install only, not saved):", 13, Theme.Text);
            pwLabel.TextWrapping = TextWrapping.Wrap;
            pwRow.Children.Add(pwLabel);
            var pw = new PasswordBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0),
                Padding = new Thickness(6, 4, 6, 4), Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge, CaretBrush = Theme.Text };
            pwRow.Children.Add(pw);
            form.Children.Add(pwRow);
            var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 10) };
            var go = new Button { Content = "Install", MinWidth = 96, Padding = new Thickness(14, 4, 14, 5), Margin = new Thickness(0, 0, 8, 0), Tag = "on", IsDefault = true };
            var choose = SmallButton("Choose parts", "Install with the sudo password, picking which parts to set up");
            var terminal = SmallButton("Use a terminal instead", "Runs the same installer in a terminal window, where it asks its questions itself");
            buttons.Children.Add(go);
            buttons.Children.Add(choose);
            buttons.Children.Add(terminal);
            form.Children.Add(buttons);

            var log = new TextBox
            {
                IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Theme.ChartBack, Foreground = Theme.Text,
                BorderBrush = Theme.CardEdge, Padding = new Thickness(6), Visibility = Visibility.Collapsed,
            };
            dock.Children.Add(log);
            win.Content = dock;
            bool closed = false, running = false;
            win.Closed += (s, e) => { closed = true; pw.Clear(); };
            win.Show();
            Action<string> append = t =>
            {
                if (closed) return;
                log.Visibility = Visibility.Visible;
                log.AppendText(t + "\n");
                log.ScrollToEnd();
            };
            terminal.Click += (s, e) =>
            {
                OpenTerminal(srv, ServerOs.LinuxInstallCommand, "Install ServerPerf on " + srv.Substring(srv.IndexOf('@') + 1));
                win.Close();
            };

            LinuxProbe probe;
            try { probe = await Task.Run(() => LinuxSetup.Probe(srv)); }
            catch (Exception e)
            {
                var inner = e is AggregateException && e.InnerException != null ? e.InnerException : e;
                if (!closed) status.Text = "Couldn't check " + srv;
                append(inner.Message);
                return;
            }
            if (closed) return;
            foreach (var c in checks) c.Item2.IsChecked = !probe.Options.Contains(c.Item1);

            if (!probe.HasSudo && !probe.Helper)
            {
                status.Text = srv + " has no sudo";
                note.Text = "Installing ServerPerf needs sudo (it adds system services). Install sudo on the server and add your user to the sudo group, then try again.";
                return;
            }
            if (!probe.Fetch)
            {
                status.Text = srv + " has neither curl nor wget";
                note.Text = "The installer downloads its files from GitHub with curl. Install it on the server first:\n"
                    + "ssh -t " + srv + " \"sudo apt-get install -y curl\"";
                return;
            }

            bool useHelper = probe.Helper;
            Action layout = () =>
            {
                partsPanel.Visibility = useHelper ? Visibility.Collapsed : Visibility.Visible;
                pwRow.Visibility = useHelper || probe.NoPass ? Visibility.Collapsed : Visibility.Visible;
                choose.Visibility = useHelper ? Visibility.Visible : Visibility.Collapsed;
                go.Content = probe.Installed ? "Reinstall" : "Install";
                string what = probe.Installed ? "ServerPerf is on " + srv + (probe.Commit != null ? " (commit " + probe.Commit.Substring(0, 7) + ")" : "") : srv + " runs Linux and doesn't have ServerPerf yet";
                status.Text = what;
                if (useHelper)
                    note.Text = "ServerPerf's updater is on this server, so no password is needed. Reinstall puts the newest version on it, "
                        + "with the same parts as last time. Choose parts to change them (that asks for your sudo password).";
                else
                    note.Text = "Pick what to set up. The installer runs here over SSH and takes a minute or two"
                        + (probe.Python ? "." : "; Python 3 is installed first, since the server has none.")
                        + (probe.NoPass ? " Your user has password-free sudo, so no password is needed." : "");
                if (!useHelper && !probe.NoPass) pw.Focus();
            };
            layout();
            form.Visibility = Visibility.Visible;
            choose.Click += (s, e) => { useHelper = false; layout(); };

            go.Click += async (s, e) =>
            {
                if (running) return;
                string password = null;
                if (!useHelper && !probe.NoPass)
                {
                    password = pw.Password;
                    if (string.IsNullOrEmpty(password)) { note.Text = "Type your sudo password on the server first."; pw.Focus(); return; }
                }
                running = true;
                go.IsEnabled = choose.IsEnabled = terminal.IsEnabled = false;
                partsPanel.IsEnabled = pwRow.IsEnabled = false;
                var options = checks.Where(c => c.Item2.IsChecked != true).Select(c => c.Item1).ToList();
                try
                {
                    if (password != null)
                    {
                        status.Text = "Checking the password ...";
                        string bad = await LinuxSetup.CheckSudo(srv, password);
                        if (bad != null)
                        {
                            if (closed) return;
                            status.Text = "Not installed yet";
                            note.Text = bad;
                            pw.Clear();
                            running = false;
                            go.IsEnabled = choose.IsEnabled = terminal.IsEnabled = true;
                            partsPanel.IsEnabled = pwRow.IsEnabled = true;
                            pw.Focus();
                            return;
                        }
                    }
                    if (closed) return;
                    status.Text = "Installing on " + srv + " ...";
                    note.Text = "This takes a minute or two. Closing this window doesn't stop it.";
                    string sha = updates != null ? updates.MainSha : null;
                    bool ok = await RunLinuxInstall(srv, sha, useHelper, probe.NoPass, password, options, append);
                    password = null;
                    if (closed) { if (ok) RestartServerStream(srv); return; }
                    pw.Clear();
                    status.Text = ok ? "ServerPerf is installed on " + srv : "The install didn't finish (see below)";
                    note.Text = ok
                        ? (log.Text.Contains("Password (made up for you") ? "The web dashboard's password was made up for you: it's in the log below." : "The readings connect by themselves now.")
                        : "Fix what the log shows, then try again, or use a terminal instead.";
                    if (ok)
                    {
                        ServerOs.Set(srv, ServerOs.Linux);
                        RestartServerStream(srv);
                        if (updates != null) CheckForUpdates(true);
                    }
                }
                catch (Exception ex)
                {
                    var inner = ex is AggregateException && ex.InnerException != null ? ex.InnerException : ex;
                    append("Failed: " + inner.Message);
                    if (!closed) status.Text = "The install didn't finish (see below)";
                }
                if (closed) return;
                running = false;
                go.IsEnabled = choose.IsEnabled = terminal.IsEnabled = true;
                partsPanel.IsEnabled = pwRow.IsEnabled = true;
            };
        }
    }
}
