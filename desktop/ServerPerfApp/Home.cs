using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
            var sum = SummaryCard(entries);
            FlowPanel.SetWide(sum, true);
            homeCards.Children.Add(sum);
            foreach (var e in entries)
            {
                var c = HomeCard(e);
                FlowPanel.SetWide(c, true);
                homeCards.Children.Add(c);
            }
            var add = AddServerCard();
            FlowPanel.SetWide(add, true);
            homeCards.Children.Add(add);

            int online = entries.Count(e => e.State != "lost");
            int look = entries.Count(e => e.State == "warn" || e.State == "crit" || (e.State == "lost" && !e.Waiting));
            string text = entries.Count == 1 ? "1 server" : entries.Count + " servers";
            text += "  ·  " + online + " online";
            text += look == 0 ? "  ·  all good" : "  ·  " + look + (look == 1 ? " needs" : " need") + " a look";
            homeStatus.Text = text;
        }

        // ------------------------------------------------------------ expanded cards (remembered between runs)
        HashSet<string> homeOpen;

        bool IsOpen(string srv)
        {
            if (homeOpen == null)
            {
                homeOpen = new HashSet<string>();
                try
                {
                    var f = System.IO.Path.Combine(Config.Dir, "home-open.txt");
                    if (System.IO.File.Exists(f))
                        foreach (var l in System.IO.File.ReadAllLines(f)) if (l.Trim().Length > 0) homeOpen.Add(l.Trim());
                }
                catch (Exception) { }
            }
            return homeOpen.Contains(srv);
        }

        void SetOpen(string srv, bool open)
        {
            IsOpen(srv);
            if (open) homeOpen.Add(srv); else homeOpen.Remove(srv);
            if (previewHome != null) return;
            try
            {
                System.IO.Directory.CreateDirectory(Config.Dir);
                System.IO.File.WriteAllLines(System.IO.Path.Combine(Config.Dir, "home-open.txt"), homeOpen.ToArray());
            }
            catch (Exception) { }
        }

        // ------------------------------------------------------------ small pieces
        static readonly System.Globalization.CultureInfo IC = System.Globalization.CultureInfo.InvariantCulture;

        static List<object> RealDisks(Dictionary<string, object> d)
        {
            return Json.Arr(d, "disks").Where(k =>
            {
                var m = Json.Str(k, "mount");
                return m != "/boot/efi" && m != "/efi" && m != "/boot/firmware" && m != "/boot";
            }).ToList();
        }

        /// <summary>A stat cell: small label, big value, optional bar, optional note under it.</summary>
        static FrameworkElement Cell(string label, string value, Brush valueBrush, double? pct, Func<double, Color> color = null, string note = null)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 4, 18, 4), Height = 66 };
            sp.Children.Add(Text(label.ToUpperInvariant(), 11, Theme.Dim, FontWeights.SemiBold));
            var v = Text(value, 18, valueBrush ?? Theme.Text, FontWeights.SemiBold);
            v.Margin = new Thickness(0, 1, 0, 3);
            sp.Children.Add(v);
            if (pct != null) sp.Children.Add(MakeBar(pct, 5, color));
            if (note != null)
            {
                var n = Text(note, 11, Theme.Dim);
                n.Margin = new Thickness(0, pct != null ? 3 : 0, 0, 0);
                sp.Children.Add(n);
            }
            return sp;
        }

        static FlowPanel CellRow(double minColumn = 150, int maxColumns = 7)
        {
            return new FlowPanel { MinColumn = minColumn, MaxColumns = maxColumns };
        }

        /// <summary>A "label ... value" line for the detail sections.</summary>
        static UIElement Line(string label, string value, Brush brush = null)
        {
            var dp = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var v = Text(value, 13, brush ?? Theme.Text, FontWeights.SemiBold);
            v.Margin = new Thickness(10, 0, 0, 0);
            DockPanel.SetDock(v, Dock.Right);
            dp.Children.Add(v);
            dp.Children.Add(Text(label, 13, Theme.Dim));
            return dp;
        }

        static StackPanel Section(string title)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 6, 26, 10) };
            var t = Text(title, 13, Theme.Title, FontWeights.SemiBold);
            t.Margin = new Thickness(0, 0, 0, 6);
            sp.Children.Add(t);
            return sp;
        }

        static string UpText(double sec)
        {
            var up = TimeSpan.FromSeconds(sec);
            return up.Days > 0 ? string.Format("{0}d {1}h", up.Days, up.Hours) : string.Format("{0}h {1:00}m", up.Hours, up.Minutes);
        }

        // ------------------------------------------------------------ all servers
        Border SummaryCard(List<HomeEntry> entries)
        {
            var live = entries.Where(e => e.Sample != null && e.State != "lost").Select(e => e.Sample).ToList();
            var row = CellRow(170, 5);

            int online = entries.Count(e => e.State != "lost");
            row.Children.Add(Cell("Servers online", online + " of " + entries.Count,
                Theme.B(online == entries.Count ? Theme.Green : Theme.Yellow), entries.Count > 0 ? (double?)(100.0 * online / entries.Count) : null,
                p => p >= 99.9 ? Theme.Green : Theme.Yellow, entries.Count - online > 0 ? (entries.Count - online) + " offline" : "all reachable"));

            int crit = live.Sum(d => Json.Arr(d, "alerts").Count(a => Json.Str(a, "level") == "crit"));
            int warn = live.Sum(d => Json.Arr(d, "alerts").Count(a => Json.Str(a, "level") != "crit"));
            string al = crit + warn == 0 ? "None" : (crit > 0 ? crit + " critical" : "") + (crit > 0 && warn > 0 ? ", " : "") + (warn > 0 ? warn + " warning" + (warn > 1 ? "s" : "") : "");
            row.Children.Add(Cell("Alerts", al, Theme.B(crit > 0 ? Theme.Red : warn > 0 ? Theme.Yellow : Theme.Green), null, null,
                crit + warn == 0 ? "everything normal" : "on " + live.Count(d => Json.Arr(d, "alerts").Length > 0) + " server(s)"));

            // CPU: average weighted by thread count
            double threads = 0, busy = 0;
            foreach (var d in live)
            {
                var cpu = Json.Obj(d, "cpu");
                double n = Json.Num(cpu, "count") ?? 1, u = Json.Num(cpu, "usage_percent") ?? 0;
                threads += n; busy += n * u;
            }
            double? cpuAvg = threads > 0 ? (double?)(busy / threads) : null;
            row.Children.Add(Cell("CPU, all servers", Fmt.Num(cpuAvg, "0") + "%", Theme.B(Theme.PctColor(cpuAvg ?? 0)), cpuAvg, null,
                threads.ToString("0", IC) + " threads"));

            double mt = live.Sum(d => Json.Num(Json.Obj(d, "memory"), "total_bytes") ?? 0);
            double mu = live.Sum(d => Json.Num(Json.Obj(d, "memory"), "used_bytes") ?? 0);
            double? mp = mt > 0 ? (double?)(100 * mu / mt) : null;
            row.Children.Add(Cell("Memory", Fmt.Num(mp, "0") + "%", Theme.B(Theme.PctColor(mp ?? 0)), mp, null,
                Fmt.Bytes(mu) + " of " + Fmt.Bytes(mt)));

            double st = live.Sum(d => RealDisks(d).Sum(k => Json.Num(k, "total_bytes") ?? 0));
            double su = live.Sum(d => RealDisks(d).Sum(k => Json.Num(k, "used_bytes") ?? 0));
            double? sp = st > 0 ? (double?)(100 * su / st) : null;
            row.Children.Add(Cell("Storage", Fmt.Num(sp, "0") + "%", Theme.B(Theme.PctColor(sp ?? 0)), sp, null,
                Fmt.Bytes(st - su) + " free of " + Fmt.Bytes(st)));

            var hot = live.Where(d => Json.Num(Json.Obj(d, "temps"), "cpu_celsius") != null)
                .OrderByDescending(d => Json.Num(Json.Obj(d, "temps"), "cpu_celsius")).FirstOrDefault();
            if (hot != null)
            {
                double t = Json.Num(Json.Obj(hot, "temps"), "cpu_celsius").Value;
                row.Children.Add(Cell("Hottest CPU", Fmt.Num(t, "0") + "°C", Theme.B(Theme.TempColor(t)), t, Theme.TempColor, Json.Str(hot, "host")));
            }

            var inst = live.SelectMany(d => Json.Arr(d, "instances")).ToList();
            if (inst.Count > 0)
            {
                int run = inst.Count(i => Json.Str(i, "status") == "running");
                row.Children.Add(Cell("Instances", run + " of " + inst.Count, Theme.Text, null, null, "running"));
            }

            double rx = live.Sum(d => Json.Arr(d, "network").Where(Counted).Sum(x => Json.Num(x, "rx_bps") ?? 0));
            double tx = live.Sum(d => Json.Arr(d, "network").Where(Counted).Sum(x => Json.Num(x, "tx_bps") ?? 0));
            row.Children.Add(Cell("Network", "↓ " + Fmt.Rate(rx), Theme.B(Theme.Green), null, null, "↑ " + Fmt.Rate(tx) + " up"));

            var watts = live.Select(d => Json.Num(Json.Obj(d, "ipmi"), "power_watts")).Where(w => w != null).ToList();
            if (watts.Count > 0)
                row.Children.Add(Cell("Power draw", watts.Sum(w => w.Value).ToString("0", IC) + " W", Theme.Text, null, null,
                    "from " + watts.Count + " server" + (watts.Count > 1 ? "s" : "") + " with IPMI"));

            var panel = new StackPanel();
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var note = Text(live.Count == entries.Count ? "live" : "online servers only", 12, Theme.Dim);
            DockPanel.SetDock(note, Dock.Right);
            head.Children.Add(note);
            head.Children.Add(Text("All servers", 16, Theme.Title, FontWeights.SemiBold));
            panel.Children.Add(head);
            panel.Children.Add(row);
            return Card(panel, new Thickness(20, 14, 20, 10));
        }

        // ------------------------------------------------------------ one server
        Border HomeCard(HomeEntry e)
        {
            var d = e.Sample;
            bool lost = e.State == "lost";
            bool open = IsOpen(e.Server);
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
            string srv = e.Server;

            // name row: dot, host, address and uptime ... state, More/Less
            var head = new DockPanel { LastChildFill = true };
            if (d != null)
            {
                var toggle = new Button
                {
                    Content = open ? "Less  ▴" : "More  ▾", FontSize = 12, Padding = new Thickness(10, 3, 10, 4),
                    Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = open ? "Hide the extra stats" : "Show more stats for " + host,
                };
                toggle.Click += (s, a) => { SetOpen(srv, !IsOpen(srv)); RenderHome(); };
                DockPanel.SetDock(toggle, Dock.Right);
                head.Children.Add(toggle);
            }
            var state = Text(stateText, 13, Theme.B(stateC), FontWeights.SemiBold);
            state.Margin = new Thickness(12, 0, 0, 0);
            DockPanel.SetDock(state, Dock.Right);
            head.Children.Add(state);
            var dot = new Ellipse { Width = 10, Height = 10, Fill = Theme.B(stateC), Margin = new Thickness(0, 2, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(dot, Dock.Left);
            head.Children.Add(dot);
            var name = Text(host, 19, Theme.Text, FontWeights.SemiBold);
            name.TextTrimming = TextTrimming.None;
            DockPanel.SetDock(name, Dock.Left);
            head.Children.Add(name);
            string sub = host != e.Server ? e.Server : "";
            Action<string> addSub = t => sub += (sub.Length > 0 ? "  ·  " : "") + t;
            if (d != null && !lost) addSub("up " + UpText(Json.Num(d, "uptime_seconds") ?? 0));
            else if (d != null) addSub("last seen " + e.SeenAt.ToString(Fmt.Tf(e.SeenAt.Date == DateTime.Today ? "HH:mm" : "MMM d HH:mm")));
            else if (!e.Waiting) addSub("not reachable over SSH");
            if (d != null && !lost)
            {
                var model = (Json.Str(Json.Obj(d, "cpu"), "model") ?? "").Replace("(R)", "").Replace("(TM)", "").Replace(" CPU", "");
                if (model.Length > 0) addSub(model);
            }
            var subT = Text(sub, 12, Theme.Dim);
            subT.Margin = new Thickness(14, 3, 0, 0);
            head.Children.Add(subT);
            panel.Children.Add(head);

            if (d == null)
            {
                var hint = Text(e.Waiting ? "Waiting for the first reading..." : "No readings yet. Check that the server is on and SSH key login works.", 12, Theme.Dim);
                hint.TextWrapping = TextWrapping.Wrap;
                hint.TextTrimming = TextTrimming.None;
                hint.Margin = new Thickness(20, 10, 0, 2);
                panel.Children.Add(hint);
            }
            else
            {
                var body = new StackPanel { Margin = new Thickness(0, 10, 0, 0), Opacity = lost ? 0.45 : 1 };
                var cpu = Json.Obj(d, "cpu");
                var mem = Json.Obj(d, "memory");
                double? cp = Json.Num(cpu, "usage_percent"), mp = Json.Num(mem, "used_percent");
                double? ct = Json.Num(Json.Obj(d, "temps"), "cpu_celsius");
                var disks = RealDisks(d);
                var row = CellRow();
                row.Children.Add(Cell("CPU", Fmt.Num(cp, "0") + "%", Theme.B(Theme.PctColor(cp ?? 0)), cp, null,
                    "load " + Fmt.Num(Json.ToNum(Json.Arr(cpu, "load_avg").FirstOrDefault()), "0.00")));
                row.Children.Add(Cell("Memory", Fmt.Num(mp, "0") + "%", Theme.B(Theme.PctColor(mp ?? 0)), mp, null,
                    Fmt.Bytes(Json.Num(mem, "used_bytes")) + " of " + Fmt.Bytes(Json.Num(mem, "total_bytes"))));
                if (disks.Count > 0)
                {
                    var full = disks.OrderByDescending(k => Json.Num(k, "used_percent") ?? 0).First();
                    double? fp = Json.Num(full, "used_percent");
                    row.Children.Add(Cell("Fullest disk", Fmt.Num(fp, "0") + "%", Theme.B(Theme.PctColor(fp ?? 0)), fp, null,
                        Json.Str(full, "mount") + ", " + Fmt.Bytes(Json.Num(full, "free_bytes")) + " free"));
                }
                if (ct != null)
                    row.Children.Add(Cell("CPU temp", Fmt.Num(ct, "0") + "°C", Theme.B(Theme.TempColor(ct.Value)), ct, Theme.TempColor, TempWord(ct.Value)));
                var gpu = Json.Arr(d, "gpus").FirstOrDefault();
                if (gpu != null)
                {
                    double? gp = Json.Num(gpu, "usage_percent");
                    double? gt = Json.Num(gpu, "celsius");
                    row.Children.Add(Cell("GPU", Fmt.Num(gp, "0") + "%", Theme.B(Theme.PctColor(gp ?? 0)), gp, null,
                        gt != null ? Fmt.Num(gt, "0") + "°C" : Json.Str(gpu, "name")));
                }
                var inst = Json.Arr(d, "instances");
                if (inst.Length > 0)
                {
                    int run = inst.Count(i => Json.Str(i, "status") == "running");
                    row.Children.Add(Cell("Instances", run + " of " + inst.Length, Theme.Text, null, null, "running"));
                }
                double rx = Json.Arr(d, "network").Where(Counted).Sum(x => Json.Num(x, "rx_bps") ?? 0);
                double tx = Json.Arr(d, "network").Where(Counted).Sum(x => Json.Num(x, "tx_bps") ?? 0);
                row.Children.Add(Cell("Network", "↓ " + Fmt.Rate(rx), Theme.B(Theme.Green), null, null, "↑ " + Fmt.Rate(tx) + " up"));
                body.Children.Add(row);

                // closed: the first two alerts; open: all of them in the details
                if (alerts.Count > 0 && !open)
                {
                    var box = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
                    foreach (var a in alerts.Take(2)) box.Children.Add(AlertLine(a));
                    if (alerts.Count > 2) box.Children.Add(Text("+" + (alerts.Count - 2) + " more", 12, Theme.Dim));
                    body.Children.Add(box);
                }
                if (open) body.Children.Add(Details(d, alerts, srv, host));
                panel.Children.Add(body);
            }

            var card = Card(panel, new Thickness(20, 14, 20, 12));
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

        static UIElement AlertLine(Dictionary<string, object> a)
        {
            bool crit = Json.Str(a, "level") == "crit";
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 22, 2) };
            sp.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = Theme.B(crit ? Theme.Red : Theme.Yellow), Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(Text(Json.Str(a, "message"), 12, Theme.Title));
            return sp;
        }

        /// <summary>The extra stats under an opened card. Clicks in here don't open the server.</summary>
        UIElement Details(Dictionary<string, object> d, List<Dictionary<string, object>> alerts, string srv, string host)
        {
            var outer = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Cursor = Cursors.Arrow, Background = Brushes.Transparent };
            outer.MouseLeftButtonUp += (s, a) => a.Handled = true;
            outer.Children.Add(new Border { Height = 1, Background = Theme.CardEdge, Margin = new Thickness(0, 0, 0, 10) });
            var flow = new FlowPanel { MinColumn = 280, MaxColumns = 4 };

            var cpu = Json.Obj(d, "cpu");
            var sec = Section("Processor");
            var la = Json.Arr(cpu, "load_avg").Select(x => Fmt.Num(Json.ToNum(x), "0.00")).ToArray();
            sec.Children.Add(Line("Threads", Json.Str(cpu, "count") ?? "?"));
            sec.Children.Add(Line("Frequency", Fmt.Num(Json.Num(cpu, "freq_mhz"), "0") + " MHz"));
            sec.Children.Add(Line("Load 1 / 5 / 15", la.Length == 3 ? la[0] + "  " + la[1] + "  " + la[2] : "?"));
            var cores = Json.Arr(cpu, "per_core_percent");
            if (cores.Length > 0)
            {
                var ug = new UniformGrid { Columns = Math.Min(8, cores.Length), Margin = new Thickness(0, 6, 0, 0) };
                foreach (var c in cores)
                {
                    ug.Children.Add(VerticalBar(Json.ToNum(c)));
                }
                sec.Children.Add(ug);
                sec.Children.Add(Caption("each thread"));
            }
            flow.Children.Add(sec);

            var mem = Json.Obj(d, "memory");
            sec = Section("Memory");
            sec.Children.Add(Line("Used", Fmt.Bytes(Json.Num(mem, "used_bytes")) + " of " + Fmt.Bytes(Json.Num(mem, "total_bytes"))));
            sec.Children.Add(Line("Available", Fmt.Bytes(Json.Num(mem, "available_bytes"))));
            sec.Children.Add(Line("Cache", Fmt.Bytes(Json.Num(mem, "cached_bytes"))));
            bool hasSwap = (Json.Num(mem, "swap_total_bytes") ?? 0) > 0;
            sec.Children.Add(Line("Swap", hasSwap ? Fmt.Bytes(Json.Num(mem, "swap_used_bytes")) + " (" + Fmt.Num(Json.Num(mem, "swap_used_percent"), "0") + "%)" : "none"));
            flow.Children.Add(sec);

            var disks = RealDisks(d);
            if (disks.Count > 0)
            {
                sec = Section("Disks");
                foreach (var k in disks)
                {
                    double? p = Json.Num(k, "used_percent");
                    sec.Children.Add(Line(Json.Str(k, "mount"), Fmt.Bytes(Json.Num(k, "used_bytes")) + " of " + Fmt.Bytes(Json.Num(k, "total_bytes")), Theme.B(Theme.PctColor(p ?? 0))));
                    var b = MakeBar(p, 4);
                    b.Margin = new Thickness(0, 1, 0, 4);
                    sec.Children.Add(b);
                }
                flow.Children.Add(sec);
            }

            var inst = Json.Arr(d, "instances");
            if (inst.Length > 0)
            {
                sec = Section("Instances");
                var sorted = inst.OrderBy(i => Json.Str(i, "status") != "running").ThenBy(i => Json.Str(i, "name")).ToList();
                foreach (var i in sorted.Take(8))
                {
                    bool run = Json.Str(i, "status") == "running";
                    var rowp = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                    var right = Text(run ? Fmt.Num(Json.Num(i, "cpu_percent"), "0") + "% CPU  ·  " + Fmt.Bytes(Json.Num(i, "mem_used_bytes")) : "stopped", 12, Theme.Dim);
                    right.Margin = new Thickness(10, 0, 0, 0);
                    DockPanel.SetDock(right, Dock.Right);
                    rowp.Children.Add(right);
                    var dt = new Ellipse { Width = 7, Height = 7, Fill = Theme.B(run ? Theme.Green : Color.FromRgb(0x6b, 0x73, 0x7e)), Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                    DockPanel.SetDock(dt, Dock.Left);
                    rowp.Children.Add(dt);
                    rowp.Children.Add(Text(Json.Str(i, "name") + (Json.Str(i, "type") == "vm" ? "  (VM)" : ""), 13, run ? Theme.Text : Theme.Dim));
                    sec.Children.Add(rowp);
                }
                if (sorted.Count > 8) sec.Children.Add(Caption("+" + (sorted.Count - 8) + " more on the Instances tab"));
                flow.Children.Add(sec);
            }

            var gpus = Json.Arr(d, "gpus");
            foreach (var g in gpus)
            {
                sec = Section("GPU " + Json.Str(g, "index") + ": " + Json.Str(g, "name"));
                double? gt = Json.Num(g, "celsius");
                sec.Children.Add(Line("Usage", Fmt.Num(Json.Num(g, "usage_percent"), "0") + "%"));
                sec.Children.Add(Line("Temperature", Fmt.Temp(gt), gt == null ? null : Theme.B(Theme.TempColor(gt.Value))));
                double? vt = Json.Num(g, "mem_total_bytes"), vu = Json.Num(g, "mem_used_bytes");
                sec.Children.Add(Line("VRAM", vt > 0 && vu != null ? Fmt.Bytes(vu) + " of " + Fmt.Bytes(vt) : "?"));
                sec.Children.Add(Line("Power", Fmt.Num(Json.Num(g, "power_watts"), "0") + " W"));
                flow.Children.Add(sec);
            }

            sec = Section("Network and power");
            foreach (var n in Json.Arr(d, "network").Where(Counted))
                sec.Children.Add(Line(Json.Str(n, "name"), "↓ " + Fmt.Rate(Json.Num(n, "rx_bps")) + "   ↑ " + Fmt.Rate(Json.Num(n, "tx_bps"))));
            var ipmi = Json.Obj(d, "ipmi");
            if (ipmi != null)
            {
                if (Json.Num(ipmi, "power_watts") != null) sec.Children.Add(Line("Power draw", Fmt.Num(Json.Num(ipmi, "power_watts"), "0") + " W"));
                foreach (var t in Json.Arr(ipmi, "temps").Take(2))
                    sec.Children.Add(Line(Json.Str(t, "name"), Fmt.Temp(Json.Num(t, "celsius"))));
                var fans = Json.Arr(ipmi, "fans").Select(f => Json.Num(f, "rpm")).Where(r => r != null).ToList();
                if (fans.Count > 0) sec.Children.Add(Line(fans.Count == 1 ? "Fan" : "Fans", string.Join(", ", fans.Select(r => r.Value.ToString("0", IC))) + " rpm"));
            }
            var sys = Json.Obj(d, "system");
            if (sys != null)
            {
                double up = Json.Num(sys, "updates") ?? 0, secu = Json.Num(sys, "security_updates") ?? 0;
                sec.Children.Add(Line("Updates", up == 0 ? "up to date" : up.ToString("0", IC) + (secu > 0 ? " (" + secu.ToString("0", IC) + " security)" : ""),
                    secu > 0 ? Theme.B(Theme.Yellow) : null));
                int failed = Json.Arr(sys, "failed_units").Length;
                if (failed > 0) sec.Children.Add(Line("Failed services", failed.ToString(), Theme.B(Theme.Red)));
                var rb = Json.Get(sys, "reboot_required");
                if (rb is bool && (bool)rb) sec.Children.Add(Line("Restart", "needed", Theme.B(Theme.Yellow)));
            }
            flow.Children.Add(sec);

            if (alerts.Count > 0)
            {
                sec = Section("Alerts");
                foreach (var a in alerts) sec.Children.Add(AlertLine(a));
                flow.Children.Add(sec);
            }
            outer.Children.Add(flow);

            var open = new Button { Content = "Open " + host + "  ›", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(14, 4, 14, 5), Margin = new Thickness(0, 2, 0, 4) };
            open.Click += (s, a) => OpenServer(srv);
            outer.Children.Add(open);
            return outer;
        }

        static FrameworkElement VerticalBar(double? v)
        {
            double p = Math.Max(0, Math.Min(100, v ?? 0));
            var g = new Grid { Height = 26, Margin = new Thickness(0, 0, 3, 0), ToolTip = Fmt.Num(v, "0") + "%" };
            g.Children.Add(new Border { Background = Theme.ChartBack, CornerRadius = new CornerRadius(2) });
            g.Children.Add(new Border
            {
                Background = Theme.B(Theme.PctColor(p)), CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Bottom,
                Height = Math.Max(2, 26 * p / 100),
            });
            return g;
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
