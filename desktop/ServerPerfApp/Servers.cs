using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ServerPerf
{
    /// <summary>A server watched in the background, for its alerts only.</summary>
    class ServerWatch
    {
        public readonly string Server;
        public string Host;
        public string State = "lost";     // ok / warn / crit / lost
        public List<Dictionary<string, object>> Alerts = new List<Dictionary<string, object>>();
        public Dictionary<string, Dictionary<string, object>> Known;   // null until the first sample
        public DateTime LostSince = DateTime.Now;
        public StatStream Stream;

        public ServerWatch(string server) { Server = server; Host = server; }
    }

    /// <summary>Several servers: a switcher in the title bar, and alerts from all of them.</summary>
    partial class MainWindow
    {
        readonly Dictionary<string, ServerWatch> watches = new Dictionary<string, ServerWatch>();
        readonly WrapPanel otherAlertPanel = new WrapPanel { Margin = new Thickness(14, 0, 14, 4) };
        Button serverButton;
        string activeState = "lost", activeTip = "ServerPerf: connecting";

        Button BuildServerButton()
        {
            serverButton = new Button
            {
                Content = titleHost, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(8, 3, 8, 4),
                Margin = new Thickness(2, 0, 0, 0), ToolTip = "Switch server, services, updates and power", VerticalAlignment = VerticalAlignment.Center,
            };
            System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(serverButton, true);
            serverButton.Click += (s, e) => ShowServerMenu();
            return serverButton;
        }

        void ShowServerMenu()
        {
            var menu = new ContextMenu
            {
                Background = Theme.B(Color.FromRgb(0x26, 0x2a, 0x31)), Foreground = Theme.Text, BorderBrush = Theme.CardEdge,
                PlacementTarget = serverButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            };
            foreach (var srv in Config.Servers.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                string sv = srv;
                string state = sv == server ? activeState : watches.ContainsKey(sv) ? watches[sv].State : "lost";
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Fill = Theme.B(StateColor(state)) });
                row.Children.Add(new TextBlock { Text = sv, Foreground = Theme.Text, FontWeight = sv == server ? FontWeights.SemiBold : FontWeights.Normal });
                var item = new MenuItem { Header = row, IsChecked = sv == server, Foreground = Theme.Text };
                item.Click += (s, e) => SwitchServer(sv);
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
            Action<string, Action> tool = (label, act) =>
            {
                var mi = new MenuItem { Header = label, Foreground = Theme.Text };
                mi.Click += (s, e) => act();
                menu.Items.Add(mi);
            };
            tool("Open a terminal on " + server, OpenServerTerminal);
            tool("Open the desktop of " + server, OpenHostDesktop);
            var rig = new MenuItem { Header = "AI rig: graphics cards and models first", IsChecked = ServerTypes.IsAi(server), Foreground = Theme.Text };
            rig.Click += (s, e) => ToggleServerType();
            menu.Items.Add(rig);
            if (ServerOs.IsWindows(server))
            {
                // Services, updates, power and the rest drive systemd, apt and Incus: Linux only, for now.
                menu.Items.Add(new MenuItem { Header = "Windows server: services, updates and power controls are Linux-only for now", IsEnabled = false, Foreground = Theme.Dim });
            }
            else
            {
                tool("Services on " + server + "...", ShowServices);
                tool("Updates on " + server + "...", ShowUpdates);
                tool("Housekeeping: free space, snapshots, big folders...", ShowHousekeeping);
                tool("Power: restart, shut down, power on...", ShowPower);
                tool("Security: firewall, open ports, SSH logins...", ShowSecurity);
                tool("Server tools: install Incus, Docker, disk and GPU tools...", ShowTools);
            }
            string srvNow = server;
            tool("Install or repair ServerPerf on " + server + "...", () => InstallCollector(srvNow));
            menu.Items.Add(new Separator());
            var add = new MenuItem { Header = "Add a server...", Foreground = Theme.Text };
            add.Click += (s, e) => { var n = AskServerName("", "Add a server (user@host). SSH key login must already work."); if (n != null) { Config.Server = n; SwitchServer(n); CheckNewServer(n); } };
            menu.Items.Add(add);
            if (Config.Servers.Count > 1)
            {
                var rem = new MenuItem { Header = "Remove " + server, Foreground = Theme.Text };
                rem.Click += (s, e) =>
                {
                    if (!Confirm("Stop watching " + server + "?", "Remove server", null, "Remove")) return;
                    Config.RemoveServer(server);
                    SwitchServer(Config.Servers[0]);
                };
                menu.Items.Add(rem);
            }
            TrackMenu(menu);
            menu.IsOpen = true;
        }

        static Color StateColor(string state)
        {
            return state == "crit" ? Theme.Red : state == "warn" ? Theme.Yellow : state == "ok" ? Theme.Green : Color.FromRgb(0x90, 0x90, 0x90);
        }

        void SwitchServer(string srv)
        {
            if (string.IsNullOrEmpty(srv)) return;
            try { Config.Server = srv; } catch (Exception) { }
            if (srv == server && stream != null) { SyncWatches(); return; }
            server = srv;
            knownAlerts = null;
            lastSample = null;
            alertsLoaded = false;
            discordLoaded = false;
            weeklyLoaded = false;
            instHistory.Children.Clear();
            historyCards.Children.Clear();
            Connect();
            SyncWatches();
            if (historyPage.Visibility == Visibility.Visible) LoadHistory(historySpan);
            if (instPage.Visibility == Visibility.Visible) LoadInstanceHistory(instSpan);
            if (settingsPage.Visibility == Visibility.Visible) ShowSettings();
            backupsAt = DateTime.MinValue;
            backupTop.Children.Clear();
            backupCards.Children.Clear();
            if (backupsPage.Visibility == Visibility.Visible) LoadBackups();
            if (netPage.Visibility == Visibility.Visible) { StopNetwork(); StartNetwork(); }
        }

        /// <summary>Watch every server except the current one in the background.</summary>
        void SyncWatches()
        {
            var want = Config.Servers.Where(s => s != server).ToList();
            foreach (var k in watches.Keys.Where(k => !want.Contains(k)).ToList())
            {
                watches[k].Stream.Stop();
                watches.Remove(k);
            }
            foreach (var srv in want.Where(s => !watches.ContainsKey(s)))
            {
                var w = new ServerWatch(srv);
                w.Stream = new StatStream(srv, 10);
                w.Stream.Line += line => Dispatcher.BeginInvoke(new Action(() => OnWatchSample(w, line)));
                w.Stream.Status += msg => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!msg.StartsWith("Connection lost") || !watches.ContainsKey(w.Server)) return;
                    if (w.State != "lost") { w.State = "lost"; w.LostSince = DateTime.Now; }
                    UpdateOtherAlerts();
                }));
                watches[srv] = w;
                w.Stream.Start();
            }
            UpdateOtherAlerts();
        }

        void OnWatchSample(ServerWatch w, string line)
        {
            if (!watches.ContainsKey(w.Server)) return;
            Dictionary<string, object> d;
            try { d = Json.Parse(line); } catch (Exception) { return; }
            if (d == null) return;
            w.Host = Json.Str(d, "host") ?? w.Server;
            ServerOs.Set(w.Server, Json.Str(d, "os") == ServerOs.Windows ? ServerOs.Windows : ServerOs.Linux);
            ServerSeen(w.Server, w.Host);
            var now = new Dictionary<string, Dictionary<string, object>>();
            foreach (var a in Json.Arr(d, "alerts").OfType<Dictionary<string, object>>())
            {
                string key = Json.Str(a, "key");
                now[key] = a;
                bool crit = Json.Str(a, "level") == "crit";
                Dictionary<string, object> old = null;
                bool known = w.Known != null && w.Known.TryGetValue(key, out old);
                if (!known || (crit && Json.Str(old, "level") != "crit"))
                    Notify(w.Host + (crit ? ": CRITICAL" : ": warning"), Json.Str(a, "message"), crit);
            }
            if (w.Known != null)
                foreach (var kv in w.Known)
                    if (!now.ContainsKey(kv.Key))
                        Notify(w.Host + ": back to normal", "Cleared: " + Json.Str(kv.Value, "message"), false);
            w.Known = now;
            w.Alerts = now.Values.ToList();
            RememberSample(w.Server, d);
            w.State = now.Values.Any(a => Json.Str(a, "level") == "crit") ? "crit" : now.Count > 0 ? "warn" : "ok";
            UpdateOtherAlerts();
        }

        /// <summary>Pills for the other servers' alerts, and the tray icon for all servers together.</summary>
        void UpdateOtherAlerts()
        {
            otherAlertPanel.Children.Clear();
            foreach (var w in watches.Values.OrderBy(x => x.Server))
            {
                string sv = w.Server;
                if (w.State == "lost" && (DateTime.Now - w.LostSince).TotalSeconds > 60)
                    otherAlertPanel.Children.Add(OtherPill(Color.FromRgb(0x8b, 0x93, 0x9e), w.Host + ": not reachable", sv));
                foreach (var a in w.Alerts.OrderBy(a => Json.Str(a, "level") != "crit"))
                    otherAlertPanel.Children.Add(OtherPill(Json.Str(a, "level") == "crit" ? Theme.Red : Theme.Yellow, w.Host + ": " + Json.Str(a, "message"), sv));
            }
            UpdateTray();
            RefreshHome();
        }

        Border OtherPill(Color c, string text, string srv)
        {
            var p = Pill(c, text, "click to open");
            p.Cursor = System.Windows.Input.Cursors.Hand;
            p.MouseLeftButtonUp += (s, e) => SwitchServer(srv);
            return p;
        }

        void UpdateTray()
        {
            Func<string, int> rank = st => st == "crit" ? 3 : st == "warn" ? 2 : st == "lost" ? 1 : 0;
            string worst = activeState;
            int others = 0;
            foreach (var w in watches.Values)
            {
                // A background server counts as a warning once it has been unreachable for a minute.
                string st = w.State == "lost" ? ((DateTime.Now - w.LostSince).TotalSeconds > 60 ? "warn" : "ok") : w.State;
                if (st != "ok") others++;
                if (rank(st) > rank(worst)) worst = st;
            }
            string tip = activeTip + (others > 0 ? string.Format(" (+{0} other server{1} need{2} a look)", others, others > 1 ? "s" : "", others > 1 ? "" : "s") : "");
            ApplyTrayState(worst, tip);
        }
    }
}
