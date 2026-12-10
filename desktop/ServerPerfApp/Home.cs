using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ServerPerf
{
    /// <summary>
    /// The Home screen: one card per server with the basics (online or not, CPU, memory,
    /// storage, temperature, uptime, alerts, instances). Clicking a card opens that server's
    /// pages; the ServerPerf logo and name in the title bar come back here. The cards are fed
    /// by the streams the app already runs: the open server's own stream, and the slower
    /// background watch (every 10 s) of each other server.
    /// </summary>
    partial class MainWindow
    {
        class HomeEntry
        {
            public string Server;
            public Dictionary<string, object> Sample;   // last reading, null if none yet
            public DateTime SeenAt;
            public string State = "lost";                 // ok / warn / crit / lost
            public bool Waiting;                          // still making the first connection
        }

        class Seen { public Dictionary<string, object> Sample; public DateTime At; }

        readonly Dictionary<string, Seen> homeSeen = new Dictionary<string, Seen>();
        readonly FlowPanel homeCards = new FlowPanel { MinColumn = 330, MaxColumns = 4 };
        readonly TextBlock homeStatus = Text("", 13, Theme.Dim);
        ScrollViewer homePage;
        FrameworkElement serverHeader, homeHeader;
        bool onHome;
        bool homePending;
        DateTime activeSince = DateTime.Now;
        List<HomeEntry> previewHome;   // set by the preview renderer instead of live servers

        FrameworkElement BuildHomeHeader()
        {
            var sp = new StackPanel { Margin = new Thickness(22, 14, 22, 8), Visibility = Visibility.Collapsed };
            sp.Children.Add(Text("Servers", 26, Theme.Text, FontWeights.SemiBold));
            homeStatus.Margin = new Thickness(1, 2, 0, 0);
            sp.Children.Add(homeStatus);
            MakeDraggable(sp);
            return sp;
        }

        ScrollViewer BuildHomePage()
        {
            var st = new StackPanel { Margin = new Thickness(14, 0, 14, 14) };
            st.Children.Add(homeCards);
            homePage = Scroll(st);
            homePage.Visibility = Visibility.Collapsed;
            return homePage;
        }

        void RememberSample(string srv, Dictionary<string, object> d)
        {
            homeSeen[srv] = new Seen { Sample = d, At = DateTime.Now };
        }

        /// <summary>Open a server's own pages from its Home card.</summary>
        void OpenServer(string srv)
        {
            SwitchServer(srv);
            ShowPage(0);
        }

        List<HomeEntry> HomeEntries()
        {
            if (previewHome != null) return previewHome;
            var list = new List<HomeEntry>();
            foreach (var s in Config.Servers)
            {
                var e = new HomeEntry { Server = s };
                Seen seen;
                if (homeSeen.TryGetValue(s, out seen)) { e.Sample = seen.Sample; e.SeenAt = seen.At; }
                DateTime since;
                if (s == server)
                {
                    e.State = connected ? activeState : "lost";
                    since = activeSince;
                }
                else
                {
                    ServerWatch w;
                    if (watches.TryGetValue(s, out w)) { e.State = w.State; since = w.LostSince; }
                    else since = DateTime.Now;
                }
                e.Waiting = e.State == "lost" && e.Sample == null && (DateTime.Now - since).TotalSeconds < 60;
                list.Add(e);
            }
            return list;
        }

        /// <summary>Redraw the Home cards (only while Home is on screen).</summary>
        void RefreshHome()
        {
            if (!onHome) return;
            if (HoldRender()) { homePending = true; return; }
            RenderHome();
        }

        void RenderHome()
        {
            homePending = false;
            var entries = HomeEntries().OrderBy(e => e.Server, StringComparer.OrdinalIgnoreCase).ToList();
            homeCards.Children.Clear();
            foreach (var e in entries) homeCards.Children.Add(HomeCard(e));
            homeCards.Children.Add(AddServerCard());

            int online = entries.Count(e => e.State != "lost");
            int look = entries.Count(e => e.State == "warn" || e.State == "crit" || (e.State == "lost" && !e.Waiting));
            string text = entries.Count == 1 ? "1 server" : entries.Count + " servers";
            text += "  ·  " + online + " online";
            text += look == 0 ? "  ·  all good" : "  ·  " + look + (look == 1 ? " needs" : " need") + " a look";
            homeStatus.Text = text;
        }

        Border HomeCard(HomeEntry e)
        {
            var d = e.Sample;
            bool lost = e.State == "lost";
            string host = d != null ? (Json.Str(d, "host") ?? e.Server) : e.Server;
            var alerts = d == null ? new List<Dictionary<string, object>>()
                : Json.Arr(d, "alerts").OfType<Dictionary<string, object>>().OrderBy(a => Json.Str(a, "level") != "crit").ToList();
            int crits = alerts.Count(a => Json.Str(a, "level") == "crit");

            Color stateC; string stateText;
            if (e.Waiting) { stateC = Color.FromRgb(0x90, 0x90, 0x90); stateText = "Connecting..."; }
            else if (lost) { stateC = Theme.Red; stateText = "Offline"; }
            else if (crits > 0) { stateC = Theme.Red; stateText = crits == 1 ? "1 critical" : crits + " critical"; }
            else if (alerts.Count > 0) { stateC = Theme.Yellow; stateText = alerts.Count == 1 ? "1 warning" : alerts.Count + " warnings"; }
            else { stateC = Theme.Green; stateText = "Online"; }

            var panel = new StackPanel();

            // name row: dot, host name, state on the right
            var head = new DockPanel { LastChildFill = true };
            var state = Text(stateText, 13, Theme.B(stateC), FontWeights.SemiBold);
            state.Margin = new Thickness(10, 0, 0, 0);
            DockPanel.SetDock(state, Dock.Right);
            head.Children.Add(state);
            var dot = new Ellipse { Width = 10, Height = 10, Fill = Theme.B(stateC), Margin = new Thickness(0, 2, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(dot, Dock.Left);
            head.Children.Add(dot);
            head.Children.Add(Text(host, 19, Theme.Text, FontWeights.SemiBold));
            panel.Children.Add(head);

            // address and uptime (or when it was last seen)
            string sub = host != e.Server ? e.Server : "";
            if (d != null && !lost)
            {
                var up = TimeSpan.FromSeconds(Json.Num(d, "uptime_seconds") ?? 0);
                string upText = up.Days > 0 ? string.Format("{0}d {1}h", up.Days, up.Hours) : string.Format("{0}h {1:00}m", up.Hours, up.Minutes);
                sub += (sub.Length > 0 ? "  ·  " : "") + "up " + upText;
            }
            else if (d != null)
                sub += (sub.Length > 0 ? "  ·  " : "") + "last seen " + e.SeenAt.ToString(Fmt.Tf(e.SeenAt.Date == DateTime.Today ? "HH:mm" : "MMM d HH:mm"));
            else if (!e.Waiting)
                sub += (sub.Length > 0 ? "  ·  " : "") + "not reachable over SSH";
            if (sub.Length > 0)
            {
                var st = Text(sub, 12, Theme.Dim);
                st.Margin = new Thickness(20, 1, 0, 0);
                panel.Children.Add(st);
            }

            if (d != null)
            {
                var body = new StackPanel { Margin = new Thickness(0, 12, 0, 0), Opacity = lost ? 0.45 : 1 };
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
                Action<string, double?, string, Brush, Func<double, Color>> meter = (label, pct, value, brush, color) =>
                {
                    int r = grid.RowDefinitions.Count;
                    grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    var l = Text(label, 12, Theme.Dim);
                    l.Margin = new Thickness(0, 4, 8, 4);
                    Grid.SetRow(l, r);
                    grid.Children.Add(l);
                    var b = MakeBar(pct, 6, color);
                    Grid.SetRow(b, r); Grid.SetColumn(b, 1);
                    grid.Children.Add(b);
                    var v = Text(value, 13, brush, FontWeights.SemiBold);
                    v.TextAlignment = TextAlignment.Right;
                    Grid.SetRow(v, r); Grid.SetColumn(v, 2);
                    grid.Children.Add(v);
                };
                var cpu = Json.Obj(d, "cpu");
                var mem = Json.Obj(d, "memory");
                double? cp = Json.Num(cpu, "usage_percent"), mp = Json.Num(mem, "used_percent");
                double? ct = Json.Num(Json.Obj(d, "temps"), "cpu_celsius");
                meter("CPU", cp, Fmt.Num(cp, "0") + "%", Theme.B(Theme.PctColor(cp ?? 0)), null);
                meter("Memory", mp, Fmt.Num(mp, "0") + "%", Theme.B(Theme.PctColor(mp ?? 0)), null);
                var disks = Json.Arr(d, "disks").Where(k =>
                {
                    var m = Json.Str(k, "mount");
                    return m != "/boot/efi" && m != "/efi" && m != "/boot/firmware" && m != "/boot";
                }).ToList();
                if (disks.Count > 0)
                {
                    var full = disks.OrderByDescending(k => Json.Num(k, "used_percent") ?? 0).First();
                    double? fp = Json.Num(full, "used_percent");
                    meter("Storage", fp, Fmt.Num(fp, "0") + "%", Theme.B(Theme.PctColor(fp ?? 0)), null);
                }
                if (ct != null)
                    meter("CPU temp", ct, Fmt.Num(ct, "0") + "°C", Theme.B(Theme.TempColor(ct.Value)), Theme.TempColor);
                var gpu = Json.Arr(d, "gpus").FirstOrDefault();
                if (gpu != null)
                {
                    double? gp = Json.Num(gpu, "usage_percent");
                    meter("GPU", gp, Fmt.Num(gp, "0") + "%", Theme.B(Theme.PctColor(gp ?? 0)), null);
                }
                body.Children.Add(grid);

                // a short facts line: instances, fullest disk free space
                var facts = new List<string>();
                var inst = Json.Arr(d, "instances");
                if (inst.Length > 0)
                {
                    int run = inst.Count(i => Json.Str(i, "status") == "running");
                    facts.Add(run + " of " + inst.Length + " instance" + (inst.Length == 1 ? "" : "s") + " running");
                }
                if (disks.Count > 0)
                    facts.Add(Fmt.Bytes(disks.Sum(k => Json.Num(k, "free_bytes") ?? 0)) + " free");
                if (facts.Count > 0)
                {
                    var f = Text(string.Join("  ·  ", facts), 12, Theme.Dim);
                    f.Margin = new Thickness(0, 8, 0, 0);
                    body.Children.Add(f);
                }

                // alerts: the first two, then a count
                if (alerts.Count > 0)
                {
                    var box = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
                    foreach (var a in alerts.Take(2))
                    {
                        bool crit = Json.Str(a, "level") == "crit";
                        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
                        var ad = new Ellipse { Width = 7, Height = 7, Fill = Theme.B(crit ? Theme.Red : Theme.Yellow), Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                        DockPanel.SetDock(ad, Dock.Left);
                        row.Children.Add(ad);
                        row.Children.Add(Text(Json.Str(a, "message"), 12, Theme.Title));
                        box.Children.Add(row);
                    }
                    if (alerts.Count > 2)
                    {
                        var more = Text("+" + (alerts.Count - 2) + " more", 12, Theme.Dim);
                        more.Margin = new Thickness(15, 2, 0, 0);
                        box.Children.Add(more);
                    }
                    body.Children.Add(box);
                }
                panel.Children.Add(body);
            }
            else
            {
                var hint = Text(e.Waiting ? "Waiting for the first reading..." : "No readings yet. Check that the server is on and SSH key login works.", 12, Theme.Dim);
                hint.TextWrapping = TextWrapping.Wrap;
                hint.TextTrimming = TextTrimming.None;
                hint.Margin = new Thickness(0, 14, 0, 4);
                panel.Children.Add(hint);
            }

            var card = Card(panel, new Thickness(18, 14, 18, 16));
            string srv = e.Server;
            card.Cursor = Cursors.Hand;
            card.ToolTip = "Open " + host;
            Brush edge = card.BorderBrush;
            if (!e.Waiting && e.State != "ok")
                edge = card.BorderBrush = Theme.B(Color.FromArgb(0x70, stateC.R, stateC.G, stateC.B));
            card.MouseEnter += (s, a) => card.BorderBrush = Theme.B(Color.FromArgb(0xb0, Theme.Accent.R, Theme.Accent.G, Theme.Accent.B));
            card.MouseLeave += (s, a) => card.BorderBrush = edge;
            card.MouseLeftButtonUp += (s, a) => OpenServer(srv);
            return card;
        }

        Border AddServerCard()
        {
            var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 18, 0, 18) };
            var plus = Text("+", 28, Theme.Dim);
            plus.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(plus);
            var t = Text("Add a server", 14, Theme.Title, FontWeights.SemiBold);
            t.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(t);
            var n = Text("user@host with SSH key login", 12, Theme.Dim);
            n.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(n);
            var card = Card(sp);
            card.Background = Brushes.Transparent;
            card.BorderBrush = Theme.B(Color.FromRgb(0x33, 0x38, 0x41));
            card.Cursor = Cursors.Hand;
            card.MouseEnter += (s, a) => card.BorderBrush = Theme.B(Color.FromArgb(0xb0, Theme.Accent.R, Theme.Accent.G, Theme.Accent.B));
            card.MouseLeave += (s, a) => card.BorderBrush = Theme.B(Color.FromRgb(0x33, 0x38, 0x41));
            card.MouseLeftButtonUp += (s, a) =>
            {
                var name = AskServerName("", "Add a server (user@host). SSH key login must already work.");
                if (name == null) return;
                // Added at the end, so the open server stays the open one; its watch starts at once.
                var l = Config.Servers;
                if (!l.Contains(name)) { l.Add(name); Config.Servers = l; }
                CheckNewServer(name);
                if (server == null) { SwitchServer(name); return; }
                SyncWatches();
                RenderHome();
            };
            return card;
        }
    }
}
