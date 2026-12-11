using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

// Update test: this comment only exists to give the updater something new to install.
namespace ServerPerf
{
    /// <summary>What's installed where, and what GitHub's main branch has.</summary>
    class UpdateState
    {
        public string MainSha, MainTitle, ReleaseSha, ExeSha, ScriptsSha, Error;
        public bool AppNew, ScriptsNew, Building;
        public DateTime Checked;
        public readonly List<ServerVersion> Servers = new List<ServerVersion>();
        public readonly List<string> Changes = new List<string>();

        public bool PcNeeds { get { return AppNew || ScriptsNew || Building; } }
        public bool Any { get { return MainSha != null && (PcNeeds || Servers.Any(s => s.Needs)); } }
    }

    class ServerVersion
    {
        public string Server, Sha, Error;
        public bool Needs, HasHelper, Reached;
    }

    /// <summary>
    /// The few GitHub API calls the update check makes (no sign-in: the
    /// repository is public, and the check stays well under GitHub's 60 calls
    /// an hour).
    /// </summary>
    static class GitHub
    {
        public const string Repo = "Fultzy/SSHStats_Local";
        static readonly Dictionary<string, Dictionary<string, object>> compares = new Dictionary<string, Dictionary<string, object>>();

        public static Dictionary<string, object> Get(string path)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "ServerPerfApp-updater";
                wc.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
                wc.Encoding = Encoding.UTF8;
                return Json.Parse(wc.DownloadString("https://api.github.com/repos/" + Repo + "/" + path));
            }
        }

        /// <summary>One file of the repository at a commit (or branch), as text.</summary>
        public static string RawFile(string reff, string path)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "ServerPerfApp-updater";
                wc.Encoding = Encoding.UTF8;
                return wc.DownloadString("https://raw.githubusercontent.com/" + Repo + "/" + reff + "/" + path);
            }
        }

        /// <summary>base...head. Kept, since two fixed commits always compare the same.</summary>
        public static Dictionary<string, object> Compare(string b, string h)
        {
            string key = b + "..." + h;
            lock (compares)
                if (compares.ContainsKey(key)) return compares[key];
            var d = Get("compare/" + key + "?per_page=100");
            lock (compares) compares[key] = d;
            return d;
        }

        /// <summary>Does anything under one of these paths differ between two commits?</summary>
        public static bool Touches(string b, string h, params string[] prefixes)
        {
            if (b == h) return false;
            Dictionary<string, object> c;
            try { c = Compare(b, h); }
            catch (WebException) { return true; }   // an unknown commit (a deleted branch): update to be safe
            var files = Json.Arr(c, "files");
            if (files.Length >= 300) return true;   // GitHub lists at most 300
            return files.Any(f => { string n = Json.Str(f, "filename") ?? ""; return prefixes.Any(p => n.StartsWith(p)); });
        }

        public static string Status(string b, string h)
        {
            if (b == h) return "identical";
            try { return Json.Str(Compare(b, h), "status"); } catch (WebException) { return "unknown"; }
        }

        /// <summary>Titles of the pull requests (or commits) from b to h, newest first.</summary>
        public static IEnumerable<KeyValuePair<string, string>> Changes(string b, string h)
        {
            if (b == null || b == h) yield break;
            Dictionary<string, object> c;
            try { c = Compare(b, h); } catch (WebException) { yield break; }
            var commits = Json.Arr(c, "commits");
            var merges = commits.Where(x => (Json.Str(Json.Obj(x, "commit"), "message") ?? "").StartsWith("Merge pull request #")).ToArray();
            foreach (var x in (merges.Length > 0 ? merges : commits).Reverse())
            {
                string msg = Json.Str(Json.Obj(x, "commit"), "message") ?? "";
                var lines = msg.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                if (lines.Count == 0) continue;
                string text = lines[0];
                var m = Regex.Match(text, @"^Merge pull request #(\d+)");
                if (m.Success) text = "PR " + m.Groups[1].Value + (lines.Count > 1 ? ": " + lines[1] : "");
                yield return new KeyValuePair<string, string>(Json.Str(x, "sha"), text);
            }
        }
    }

    /// <summary>
    /// The Update button: checks GitHub's main branch against what this PC
    /// and each server have installed. When something is newer, a yellow
    /// Update button breathes in the title bar. Pressing it updates every
    /// server that needs it (through the root helper's self-update, so no
    /// password prompt), then this PC (install.ps1 in a PowerShell window,
    /// after this app closes, and the new app starts again).
    /// </summary>
    partial class MainWindow
    {
        Button updateButton;
        UpdateState updates;
        bool updateChecking;
        DateTime lastFullCheck = DateTime.MinValue;
        DispatcherTimer updateTimer;
        StackPanel updateInfo;
        Window selfUpdateWindow;
        Action selfUpdateRefresh;

        const string ServerInstallCmd = "curl -fsSL https://raw.githubusercontent.com/Fultzy/SSHStats_Local/main/server/install.sh | bash";

        /// <summary>The commit this .exe was built from (GitHub's build stamps it), or null.</summary>
        static string ExeCommit
        {
            get
            {
                try
                {
                    var a = (AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(
                        Assembly.GetExecutingAssembly(), typeof(AssemblyInformationalVersionAttribute));
                    string v = a == null ? "" : a.InformationalVersion ?? "";
                    var m = Regex.Match(v, @"\+([0-9a-f]{40})");
                    return m.Success ? m.Groups[1].Value : null;
                }
                catch (Exception) { return null; }
            }
        }

        /// <summary>The commit install.ps1 last installed the console scripts from (installed.json).</summary>
        static string ScriptsCommit
        {
            get
            {
                try
                {
                    string f = Path.Combine(Config.Dir, "installed.json");
                    if (!File.Exists(f)) return null;
                    string c = Json.Str(Json.Parse(File.ReadAllText(f)), "commit");
                    return c != null && Regex.IsMatch(c, "^[0-9a-f]{40}$") ? c : null;
                }
                catch (Exception) { return null; }
            }
        }

        static readonly Color DimColor = ((SolidColorBrush)Theme.Dim).Color;
        static readonly Color TextColor = ((SolidColorBrush)Theme.Text).Color;

        static string Short(string sha) { return sha == null ? "unknown" : sha.Substring(0, 7); }

        Button BuildUpdateButton()
        {
            var edge = new SolidColorBrush(Theme.Yellow);
            var glow = new DropShadowEffect { Color = Theme.Yellow, BlurRadius = 14, ShadowDepth = 0, Opacity = 0 };
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock { Text = "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12, Margin = new Thickness(0, 1, 7, 0), VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(new TextBlock { Text = "Update", FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            var b = new Button
            {
                Content = content, Foreground = Theme.B(Theme.Yellow), Background = Theme.B(Color.FromArgb(0x22, Theme.Yellow.R, Theme.Yellow.G, Theme.Yellow.B)),
                BorderBrush = edge, BorderThickness = new Thickness(1.5), Padding = new Thickness(12, 3, 12, 4),
                Margin = new Thickness(0, 8, 10, 8), VerticalAlignment = VerticalAlignment.Center, Effect = glow,
                Visibility = Visibility.Collapsed, ToolTip = "A new version of ServerPerf is ready",
            };
            System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(b, true);
            // Breathing: the border fades in and out with a soft glow.
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            edge.BeginAnimation(SolidColorBrush.OpacityProperty, new DoubleAnimation(0.3, 1, TimeSpan.FromSeconds(1.4))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
            glow.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(0, 0.75, TimeSpan.FromSeconds(1.4))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease });
            b.Click += (s, e) => ShowSelfUpdate();
            updateButton = b;
            return b;
        }

        void StartUpdateChecks()
        {
            updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
            updateTimer.Tick += (s, e) => CheckForUpdates(false);
            updateTimer.Start();
            // The first check shortly after start, and again (at most every 2 minutes) when the window comes up.
            var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            first.Tick += (s, e) => { first.Stop(); CheckForUpdates(false); };
            first.Start();
            DateTime lastActivated = DateTime.Now;
            Activated += (s, e) =>
            {
                if (DateTime.Now - lastActivated < TimeSpan.FromMinutes(2)) return;
                lastActivated = DateTime.Now;
                CheckForUpdates(false);
            };
        }

        /// <summary>Ask GitHub what's newest. Only when main moved (or every 2 hours, or when forced)
        /// does it look at the servers and compare commits.</summary>
        async void CheckForUpdates(bool force)
        {
            if (updateChecking) return;
            updateChecking = true;
            RefreshUpdateUi();
            var old = updates;
            var servers = Config.Servers;
            bool full = force || old == null || old.Error != null || DateTime.Now - lastFullCheck > TimeSpan.FromHours(2);
            UpdateState st;
            try
            {
                st = await Task.Run(() => Check(old, servers, full));
            }
            catch (Exception e) { st = new UpdateState { Error = e.Message, Checked = DateTime.Now }; }
            if (st.Error == null && (full || old == null || old.MainSha != st.MainSha)) lastFullCheck = DateTime.Now;
            updates = st;
            updateChecking = false;
            RefreshUpdateUi();
        }

        static UpdateState Check(UpdateState old, List<string> servers, bool full)
        {
            var st = new UpdateState { Checked = DateTime.Now, ExeSha = ExeCommit, ScriptsSha = ScriptsCommit };
            Dictionary<string, object> branch;
            try { branch = GitHub.Get("branches/main"); }
            catch (Exception e) { st.Error = "Couldn't reach GitHub: " + e.Message; return st; }
            var commit = Json.Obj(branch, "commit");
            st.MainSha = Json.Str(commit, "sha");
            st.MainTitle = ((Json.Str(Json.Obj(commit, "commit"), "message") ?? "").Replace("\r", "").Split('\n').FirstOrDefault() ?? "");
            if (!full && old != null && old.MainSha == st.MainSha && old.ExeSha == st.ExeSha && old.ScriptsSha == st.ScriptsSha)
            {
                old.Checked = st.Checked;
                return old;
            }

            // This PC: the app comes from the app-main release, which GitHub rebuilds a few minutes
            // after a merge that changes the app; the console scripts come straight from main.
            try { st.ReleaseSha = Json.Str(GitHub.Get("releases/tags/app-main"), "target_commitish"); }
            catch (Exception) { }
            if (st.ReleaseSha != null && !Regex.IsMatch(st.ReleaseSha, "^[0-9a-f]{40}$")) st.ReleaseSha = null;
            if (st.ReleaseSha != null)
            {
                st.AppNew = st.ExeSha == null || (st.ExeSha != st.ReleaseSha && GitHub.Status(st.ExeSha, st.ReleaseSha) != "behind");
                st.Building = GitHub.Touches(st.ReleaseSha, st.MainSha, "desktop/", ".github/workflows/desktop.yml")
                    && (st.ExeSha == null || GitHub.Touches(st.ExeSha, st.MainSha, "desktop/", ".github/workflows/desktop.yml"));
            }
            st.ScriptsNew = st.ScriptsSha == null || GitHub.Touches(st.ScriptsSha, st.MainSha, "windows/");

            foreach (var srv in servers)
            {
                var v = new ServerVersion { Server = srv };
                try
                {
                    Dictionary<string, object> d;
                    if (ServerOs.IsWindows(srv))
                    {
                        // Windows: "type" works from cmd and PowerShell; the installer itself is the updater.
                        d = new Dictionary<string, object> { { "helper", true } };
                        try { d["version"] = Json.Parse(Ssh.RunJson(srv, @"type serverperf\version.json").Result); }
                        catch (Exception) { d["version"] = null; }
                    }
                    else
                    {
                        string json = Ssh.RunJson(srv,
                            "printf '{\"helper\":%s,\"version\":%s}\\n' \"$(grep -qs self-update /usr/local/lib/serverperf/serverperf-admin && echo true || echo false)\" \"$(cat ~/serverperf/version.json 2>/dev/null || echo null)\"").Result;
                        d = Json.Parse(json);
                    }
                    v.Reached = true;
                    v.HasHelper = Json.Get(d, "helper") is bool && (bool)Json.Get(d, "helper");
                    string sha = Json.Str(Json.Obj(d, "version"), "commit");
                    v.Sha = sha != null && Regex.IsMatch(sha, "^[0-9a-f]{40}$") ? sha : null;
                    v.Needs = v.Sha == null || GitHub.Touches(v.Sha, st.MainSha, "server/");
                }
                catch (Exception e)
                {
                    var inner = e is AggregateException && e.InnerException != null ? e.InnerException : e;
                    v.Error = inner.Message;
                }
                st.Servers.Add(v);
            }

            // What's new: everything between the oldest installed commit and main.
            var seen = new HashSet<string>();
            var bases = new List<string>();
            if (st.PcNeeds) { bases.Add(st.ScriptsSha); bases.Add(st.ExeSha); }
            bases.AddRange(st.Servers.Where(s => s.Needs).Select(s => s.Sha));
            foreach (var b in bases.Where(x => x != null).Distinct())
                foreach (var c in GitHub.Changes(b, st.MainSha))
                    if (seen.Add(c.Key)) st.Changes.Add(c.Value);
            return st;
        }

        void RefreshUpdateUi()
        {
            if (updateButton != null)
            {
                bool show = updates != null && updates.Any;
                updateButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                if (show)
                {
                    var parts = new List<string>();
                    if (updates.PcNeeds) parts.Add("this PC");
                    parts.AddRange(updates.Servers.Where(s => s.Needs).Select(s => s.Server));
                    updateButton.ToolTip = "A new version of ServerPerf is ready for " + string.Join(", ", parts) + ". Click to update.";
                }
            }
            if (updateInfo != null) FillUpdateInfo(updateInfo, false);
            if (selfUpdateRefresh != null) selfUpdateRefresh();
        }

        /// <summary>The version lines, for the Settings card and the Update window.</summary>
        void FillUpdateInfo(StackPanel p, bool detailed)
        {
            p.Children.Clear();
            Action<string, string, Color> row = (label, value, c) =>
            {
                var d = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                var l = Text(label, 13, Theme.Dim);
                l.Width = 150;
                d.Children.Add(l);
                var t = Text(value, 13, Theme.B(c));
                t.TextWrapping = TextWrapping.Wrap;
                t.TextTrimming = TextTrimming.None;
                d.Children.Add(t);
                p.Children.Add(d);
            };
            var st = updates;
            if (st == null)
            {
                row("Status", updateChecking ? "Checking GitHub ..." : "Not checked yet", DimColor);
                return;
            }
            if (st.Error != null)
            {
                row("Status", st.Error, Theme.Orange);
                row("Last checked", st.Checked.ToString(Fmt.Tf("HH:mm")), DimColor);
                return;
            }
            row("Newest on GitHub", Short(st.MainSha) + "  " + st.MainTitle, TextColor);
            string pc;
            Color pcColor = Theme.Green;
            if (st.Building) { pc = "a new app is being built on GitHub (usually 5 minutes)"; pcColor = Theme.Yellow; }
            else if (st.PcNeeds) { pc = "update ready"; pcColor = Theme.Yellow; }
            else pc = "up to date";
            row("This PC", "app " + Short(st.ExeSha) + ", console " + Short(st.ScriptsSha) + "  (" + pc + ")", pcColor);
            foreach (var s in st.Servers)
            {
                if (s.Error != null) { row(s.Server, "couldn't check: " + s.Error, Theme.Orange); continue; }
                string what = s.Needs ? (s.HasHelper ? "update ready" : "update ready, asks for your sudo password once") : "up to date";
                row(s.Server, Short(s.Sha) + "  (" + what + ")", s.Needs ? Theme.Yellow : Theme.Green);
            }
            row("Last checked", st.Checked.ToString(Fmt.Tf("HH:mm")) + (updateChecking ? "  (checking ...)" : ""), DimColor);
            if (detailed && st.Any && st.Changes.Count > 0)
            {
                var h = Text("What's new", 14, Theme.Title, FontWeights.SemiBold);
                h.Margin = new Thickness(0, 10, 0, 4);
                p.Children.Add(h);
                foreach (var c in st.Changes.Take(25))
                {
                    var t = Text("•  " + c, 13, Theme.Text);
                    t.TextWrapping = TextWrapping.Wrap;
                    t.TextTrimming = TextTrimming.None;
                    t.Margin = new Thickness(0, 0, 0, 2);
                    p.Children.Add(t);
                }
                if (st.Changes.Count > 25) p.Children.Add(Text("... and " + (st.Changes.Count - 25) + " more", 12, Theme.Dim));
            }
        }

        Border BuildUpdatesCard()
        {
            StackPanel body;
            var card = TitledCard("ServerPerf updates", null, Theme.Green, out body, "Checks GitHub every 10 minutes. The Update button shows up in the title bar when there's something new.");
            updateInfo = new StackPanel();
            body.Children.Add(updateInfo);
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var check = SmallButton("Check now");
            check.Click += (s, e) => CheckForUpdates(true);
            var open = SmallButton("Update ...", "Update this PC and the servers that need it");
            open.Click += (s, e) => ShowSelfUpdate();
            bar.Children.Add(check);
            bar.Children.Add(open);
            body.Children.Add(bar);
            FillUpdateInfo(updateInfo, false);
            return card;
        }

        void ShowSelfUpdate()
        {
            if (selfUpdateWindow != null) { selfUpdateWindow.Activate(); return; }
            var win = ToolWindow("Update ServerPerf", 780, 600);
            selfUpdateWindow = win;
            bool running = false, closed = false;

            var dock = new DockPanel { Margin = new Thickness(16) };
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            var go = SmallButton("Update now");
            go.Tag = "on";
            var again = SmallButton("Check again");
            buttons.Children.Add(go);
            buttons.Children.Add(again);
            DockPanel.SetDock(buttons, Dock.Right);
            head.Children.Add(buttons);
            var status = Text("", 15, Theme.Title, FontWeights.SemiBold);
            status.TextWrapping = TextWrapping.Wrap;
            head.Children.Add(status);
            DockPanel.SetDock(head, Dock.Top);
            dock.Children.Add(head);

            var info = new StackPanel();
            var infoScroll = new ScrollViewer { Content = info, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 260 };
            DockPanel.SetDock(infoScroll, Dock.Top);
            dock.Children.Add(infoScroll);

            var step = Text("", 12.5, Theme.Dim);
            step.Margin = new Thickness(0, 10, 0, 6);
            step.TextWrapping = TextWrapping.Wrap;
            DockPanel.SetDock(step, Dock.Top);
            dock.Children.Add(step);
            var log = new TextBox
            {
                IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12.5, TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge, Padding = new Thickness(6),
                Visibility = Visibility.Collapsed,
            };
            dock.Children.Add(log);
            win.Content = dock;

            Action<string> append = text =>
            {
                log.Visibility = Visibility.Visible;
                log.AppendText(text + "\n");
                log.ScrollToEnd();
            };

            Action refresh = () =>
            {
                FillUpdateInfo(info, true);
                var st = updates;
                if (running) return;
                again.IsEnabled = !updateChecking;
                if (st == null || updateChecking && st == null) { status.Text = "Checking GitHub ..."; go.IsEnabled = false; return; }
                if (st.Error != null) { status.Text = "Couldn't check for updates"; go.IsEnabled = false; return; }
                go.IsEnabled = st.Any;
                status.Text = st.Any ? "A new version is ready" : "Everything is up to date";
                var notes = new List<string>();
                if (st.Servers.Any(s => s.Needs && !s.HasHelper))
                    notes.Add("Servers that don't have ServerPerf's updater yet ask for your sudo password on them once (it isn't saved). "
                        + "After that the button updates them without one.");
                if (st.PcNeeds)
                    notes.Add("Updating this PC closes ServerPerf, runs the installer in a PowerShell window, and starts the new version"
                        + (st.Building ? ". GitHub is still building the new app, so it waits for that first." : "."));
                step.Text = string.Join("\n\n", notes);
            };
            selfUpdateRefresh = refresh;
            refresh();
            win.Closed += (s, e) => { closed = true; selfUpdateWindow = null; selfUpdateRefresh = null; };
            again.Click += (s, e) => CheckForUpdates(true);

            go.Click += async (s, e) =>
            {
                var st = updates;
                if (st == null || !st.Any) return;
                running = true;
                go.IsEnabled = false;
                again.IsEnabled = false;
                bool failed = false;
                bool currentUpdated = false;
                var updatedWatches = new List<string>();
                foreach (var v in st.Servers.Where(x => x.Needs))
                {
                    if (closed) return;
                    status.Text = "Updating " + v.Server + " ...";
                    append("==== " + v.Server);
                    if (!v.HasHelper)
                    {
                        // No updater on it yet: run install.sh as root, the same way "Install or repair" does.
                        string lsrv = v.Server;
                        try
                        {
                            var probe = await Task.Run(() => LinuxSetup.Probe(lsrv));
                            string password = null;
                            if (probe.Helper) { }
                            else if (!probe.NoPass)
                            {
                                string bad = "";
                                while (bad != null)
                                {
                                    password = DarkWindow.Password(win, (bad.Length > 0 ? bad + "\n\n" : "") + lsrv + " doesn't have ServerPerf's updater yet, so this "
                                        + "update needs your sudo password on it, once. It's only used for this update and isn't saved.",
                                        "ServerPerf - Update " + lsrv, "Update");
                                    if (password == null) break;
                                    append("Checking the sudo password ...");
                                    bad = await LinuxSetup.CheckSudo(lsrv, password);
                                    if (bad != null && !bad.StartsWith("That password")) { append(bad); password = null; break; }
                                }
                                if (password == null) { append("Skipped " + lsrv + "."); failed = true; continue; }
                            }
                            bool lok = await RunLinuxInstall(lsrv, st.MainSha, probe.Helper, probe.NoPass, password,
                                probe.Options, line => { if (!closed) append(line); });
                            password = null;
                            if (!lok) failed = true;
                            else if (lsrv == server) currentUpdated = true;
                            else updatedWatches.Add(lsrv);
                        }
                        catch (Exception ex)
                        {
                            var inner = ex is AggregateException && ex.InnerException != null ? ex.InnerException : ex;
                            append("Failed: " + inner.Message);
                            failed = true;
                        }
                        continue;
                    }
                    try
                    {
                        string srv = v.Server;
                        string mainSha = st.MainSha;
                        string cmd = ServerOs.IsWindows(srv) ? await Task.Run(() => ServerOs.PrepareWindowsInstall(srv, mainSha)) : AdminCmd + "self-update";
                        var res = Json.Parse(await Ssh.RunLines(srv, cmd,
                            line => Dispatcher.BeginInvoke(new Action(() => { if (!closed) append(line); }))));
                        bool ok = Json.Get(res, "ok") is bool && (bool)Json.Get(res, "ok");
                        append((ok ? "OK: " : "Failed: ") + Json.Str(res, "message"));
                        if (!ok) failed = true;
                        else if (srv == server) currentUpdated = true;
                        else updatedWatches.Add(srv);
                    }
                    catch (Exception ex)
                    {
                        append("Failed: " + ex.Message);
                        if (ex.Message.Contains("password is required") || ex.Message.Contains("unknown action"))
                            append("The server's updater isn't set up. Run this once in PowerShell:\n  ssh -t " + v.Server + " \"" + ServerInstallCmd + "\"");
                        failed = true;
                    }
                }
                // The live readings keep running the old collector until they reconnect.
                if (currentUpdated) Connect();
                foreach (var w in updatedWatches)
                    if (watches.ContainsKey(w)) { watches[w].Stream.Stop(); watches.Remove(w); }
                if (updatedWatches.Count > 0) SyncWatches();

                if (closed) return;
                if (!st.PcNeeds)
                {
                    running = false;
                    status.Text = failed ? "Some updates didn't finish (see above)" : "All updated";
                    CheckForUpdates(true);
                    return;
                }
                if (failed && !Confirm("A server update didn't finish (see the window). Update this PC anyway?", "Update this PC", win, "Update this PC"))
                {
                    running = false;
                    status.Text = "Stopped. Fix the server update, then try again.";
                    again.IsEnabled = true;
                    return;
                }
                // Wait for GitHub to finish building the new app (a few minutes after a merge).
                string sha = st.MainSha;
                if (st.Building)
                {
                    status.Text = "Waiting for GitHub to finish building the new app ...";
                    append("==== This PC");
                    append("Waiting for GitHub to finish building the new app (checks every 20 s, up to 20 minutes) ...");
                    var until = DateTime.Now.AddMinutes(20);
                    bool ready = false;
                    while (!closed && DateTime.Now < until)
                    {
                        await Task.Delay(20000);
                        try
                        {
                            string rel = await Task.Run(() => Json.Str(GitHub.Get("releases/tags/app-main"), "target_commitish"));
                            if (rel != null && Regex.IsMatch(rel, "^[0-9a-f]{40}$")
                                && !await Task.Run(() => GitHub.Touches(rel, sha, "desktop/", ".github/workflows/desktop.yml")))
                            { ready = true; break; }
                        }
                        catch (Exception) { }
                    }
                    if (closed) return;
                    if (!ready)
                    {
                        running = false;
                        status.Text = "The app build on GitHub hasn't finished";
                        append("It's taking longer than usual. Check the repository's Actions page (the build may have failed), then press Check again.");
                        again.IsEnabled = true;
                        return;
                    }
                }
                status.Text = "Closing ServerPerf to update this PC ...";
                append("Starting the installer for this PC; ServerPerf closes now and starts again when it's done.");
                await Task.Delay(800);
                if (LaunchPcUpdate(sha, append)) ExitApp();
                else { running = false; again.IsEnabled = true; }
            };
            win.Show();
            if (updates == null || updates.Error != null) CheckForUpdates(true);
        }

        /// <summary>Run install.ps1 (from that exact commit) in a visible PowerShell window. It waits
        /// for this app to close, swaps in the new .exe and starts it. The app saves the script to
        /// %USERPROFILE%\serverperf\install.ps1 and runs that file: no download-and-run one-liner and no
        /// encoded command, which antivirus reads as malware (Defender quarantined the app for it).</summary>
        bool LaunchPcUpdate(string sha, Action<string> append)
        {
            try
            {
                string script = GitHub.RawFile(sha, "windows/install.ps1");
                string file = Path.Combine(Config.Dir, "install.ps1");
                Directory.CreateDirectory(Config.Dir);
                File.WriteAllText(file, script, new UTF8Encoding(true));   // BOM, so Windows PowerShell 5.1 reads it as UTF-8
                string args = "-Commit " + sha + " -WaitPid " + Process.GetCurrentProcess().Id + " -FromApp"
                    + (StartsWithWindows ? "" : " -NoStartup") + (IsVisible ? "" : " -StartMinimized");
                // RemoteSigned (for this one run) lets a local script run on PCs whose policy is still
                // Windows' default Restricted; the saved file has no internet mark, so it counts as local.
                Process.Start(new ProcessStartInfo("powershell.exe",
                    "-NoProfile -ExecutionPolicy RemoteSigned -File \"" + file + "\" " + args)
                {
                    UseShellExecute = true, WindowStyle = ProcessWindowStyle.Normal,
                });
                return true;
            }
            catch (Exception e)
            {
                append("Couldn't start the installer: " + e.Message);
                return false;
            }
        }
    }
}
