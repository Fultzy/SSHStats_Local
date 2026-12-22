using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace ServerPerf
{
    partial class MainWindow : Window
    {

        StatStream stream;
        string server;
        readonly Dictionary<string, List<double>> live = new Dictionary<string, List<double>>();
        Dictionary<string, Dictionary<string, object>> knownAlerts;   // null until the first sample
        bool notifications = true;
        bool hintedTray;
        bool exiting;
        bool connected;
        Dictionary<string, object> lastSample;

        // header
        readonly TextBlock hostText = Text("", 26, Theme.Text, FontWeights.SemiBold);
        readonly Ellipse statusDot = new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 1, 8, 0), Fill = Theme.Dim };
        readonly TextBlock statusText = Text("", 13, Theme.Dim);
        readonly WrapPanel alertPanel = new WrapPanel { Margin = new Thickness(14, 0, 14, 4) };
        readonly TabStrip tabStrip = new TabStrip { VerticalAlignment = VerticalAlignment.Center };
        Button navLive, navHistory, navInst, navBackups, navFiles, navSettings, navNet;

        // pages
        readonly FlowPanel tiles = new FlowPanel { MinColumn = 250, MaxColumns = 4 };
        readonly FlowPanel cards = new FlowPanel { MinColumn = 430, MaxColumns = 3 };
        ScrollViewer livePage;
        DockPanel historyPage;
        readonly FlowPanel historyCards = new FlowPanel { MinColumn = 520, MaxColumns = 2 };
        readonly TextBlock historyStatus = Text("", 13, Theme.Dim);
        readonly WrapPanel rangeBar = new WrapPanel();
        string historySpan = "24h";
        bool historyLoaded;

        WinForms.NotifyIcon tray;
        WinForms.ToolStripMenuItem startupItem, notifyItem;
        System.Drawing.Icon trayIcon;

        public MainWindow(bool startMinimized)
        {
            Title = "ServerPerf";
            try { Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/app.ico")); } catch { }
            Width = 1240; Height = 860;
            MinWidth = 560; MinHeight = 420;
            Background = Theme.Back;
            Foreground = Theme.Text;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 14;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            UseLayoutRounding = true;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            RestorePlacement();
            TrackPlacement();
            Content = BuildLayout();
            ShowPage(-1);   // the app opens on Home: one card per server
            BuildTray();

            Closing += (s, e) =>
            {
                SavePlacement();
                if (exiting) return;
                e.Cancel = true;   // the X button hides to the tray
                Hide();
                if (!hintedTray)
                {
                    hintedTray = true;
                    tray.ShowBalloonTip(4000, "ServerPerf is still running",
                        "It keeps watching for alerts from the tray. Right-click the icon to quit.", WinForms.ToolTipIcon.Info);
                }
            };

            // A second launch asks this copy to show itself.
            var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "ServerPerfApp-show");
            new Thread(() => { while (true) { showEvent.WaitOne(); Dispatcher.BeginInvoke(new Action(ShowFromTray)); } })
            { IsBackground = true }.Start();

            if (!startMinimized) Show();

            // Runs once the application's message loop has started.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                server = Config.Server;
                if (string.IsNullOrEmpty(server) && !AskServer()) { ExitApp(); return; }
                Connect();
                SyncWatches();
                StartUpdateChecks();
            }));
        }

        // ------------------------------------------------------------ building blocks
        static TextBlock Text(string s, double size = 14, Brush brush = null, FontWeight? weight = null)
        {
            return new TextBlock
            {
                Text = s, FontSize = size, Foreground = brush ?? Theme.Text,
                FontWeight = weight ?? FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        static Border Card(UIElement content, Thickness? padding = null)
        {
            return new Border
            {
                Background = Theme.Card, BorderBrush = Theme.CardEdge, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12), Padding = padding ?? new Thickness(18, 14, 18, 16),
                Margin = new Thickness(7), Child = content,
            };
        }

        /// <summary>A card with a title row (title left, optional value right) and a body.</summary>
        static Border TitledCard(string title, string value, Color valueColor, out StackPanel body, string note = null)
        {
            body = new StackPanel();
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10), LastChildFill = true };
            if (value != null)
            {
                var v = Text(value, 22, Theme.B(valueColor), FontWeights.SemiBold);
                DockPanel.SetDock(v, Dock.Right);
                head.Children.Add(v);
            }
            var titles = new StackPanel();
            titles.Children.Add(Text(title, 16, Theme.Title, FontWeights.SemiBold));
            if (note != null) titles.Children.Add(Text(note, 12, Theme.Dim));
            head.Children.Add(titles);
            var panel = new StackPanel();
            panel.Children.Add(head);
            panel.Children.Add(body);
            return Card(panel);
        }

        /// <summary>Small label over a value, laid out in a row of equal cells.</summary>
        static UniformGrid Stats(params Tuple<string, string, Brush>[] items)
        {
            var g = new UniformGrid { Rows = 1, Margin = new Thickness(0, 10, 0, 0) };
            foreach (var it in items)
            {
                var sp = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
                sp.Children.Add(Text(it.Item1.ToUpperInvariant(), 11, Theme.Dim, FontWeights.SemiBold));
                var v = Text(it.Item2, 15, it.Item3 ?? Theme.Text, FontWeights.SemiBold);
                v.TextTrimming = TextTrimming.None;
                v.TextWrapping = TextWrapping.Wrap;   // narrow cards: wrap rather than cut the value off
                sp.Children.Add(v);
                g.Children.Add(sp);
            }
            return g;
        }

        static Tuple<string, string, Brush> S(string label, string value, Brush brush = null)
        {
            return Tuple.Create(label, value, brush);
        }

        static Bar MakeBar(double? pct, double height = 8, Func<double, Color> color = null)
        {
            var b = new Bar(height) { Percent = pct ?? double.NaN, VerticalAlignment = VerticalAlignment.Center };
            if (color != null) b.ColorFor = color;
            return b;
        }

        static UIElement Dot(Color c, string label, Brush labelBrush = null)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 0) };
            sp.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = Theme.B(c), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(Text(label, 13, labelBrush ?? Theme.Title));
            return sp;
        }

        double[] LiveValues(string key)
        {
            List<double> q;
            return live.TryGetValue(key, out q) ? q.ToArray() : new double[0];
        }

        Chart LiveChart(double height, double min, double max, params Tuple<string, string, Color>[] series)
        {
            var c = new Chart(height) { Min = min, Max = max, Slots = LiveSlots, LiveStep = Config.Interval };
            c.Set(series.Select(s => new Series(s.Item1, LiveValues(s.Item2), s.Item3)).ToArray());
            return c;
        }

        /// <summary>A live chart scaled to its data (at least 0..minRange), with its top value labelled.</summary>
        Chart Live(double height, double minRange, Func<double, string> format, params Tuple<string, string, Color>[] series)
        {
            var c = LiveChart(height, 0, 0, series);
            c.MinRange = minRange;
            c.TopLabel = true;
            c.Format = format;
            return c;
        }

        static string PctF(double v) { return v.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%"; }
        static string DegF(double v) { return v.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "\u00b0"; }
        static string RateF(double v) { return Fmt.Rate(v); }

        /// <summary>Hover shows a percent series as a size: "Memory  12.4 GB of 31.3 GB" (in the chosen units).</summary>
        static void SizeReadout(Series s, double? total)
        {
            if (total == null || total.Value <= 0) return;
            double t = total.Value;
            s.Readout = i => s.Name + "  " + Fmt.Bytes(s.Values[i] / 100.0 * t) + " of " + Fmt.Bytes(t);
        }

        static Tuple<string, string, Color> L(string name, string key, Color c) { return Tuple.Create(name, key, c); }

        // ------------------------------------------------------------ layout
        UIElement BuildLayout()
        {
            var root = new DockPanel();

            var header = new DockPanel { Margin = new Thickness(22, 14, 22, 8), Background = Brushes.Transparent };
            var nav = tabStrip;
            PreviewMouseLeftButtonUp += (s, e) => CatchUpRender();
            navLive = new Button { Content = "Overview", Tag = "on", Margin = new Thickness(0, 0, 2, 0) };
            navHistory = new Button { Content = "History", Margin = new Thickness(0, 0, 2, 0) };
            navInst = new Button { Content = "Instances", Margin = new Thickness(0, 0, 2, 0) };
            navBackups = new Button { Content = "Backups", Margin = new Thickness(0, 0, 2, 0) };
            navFiles = new Button { Content = "Files", Margin = new Thickness(0, 0, 2, 0) };
            navNet = new Button { Content = "Network", Margin = new Thickness(0, 0, 2, 0) };
            navSettings = new Button { Content = "Settings" };
            foreach (var nb in new[] { navLive, navHistory, navInst, navNet, navBackups, navFiles, navSettings })
            {
                nb.Padding = new Thickness(16, 4, 16, 5);
                nb.FontSize = 13;
                nb.BorderThickness = new Thickness(0);
                nb.Background = Brushes.Transparent;
                nb.MinWidth = 92;
            }
            navLive.Click += (s, e) => ShowPage(0);
            navHistory.Click += (s, e) => ShowPage(1);
            navInst.Click += (s, e) => ShowPage(2);
            navSettings.Click += (s, e) => ShowPage(3);
            navBackups.Click += (s, e) => ShowPage(4);
            navFiles.Click += (s, e) => ShowPage(5);
            navNet.Click += (s, e) => ShowPage(6);
            nav.AddTab(navLive);
            nav.AddTab(navHistory);
            nav.AddTab(navInst);
            nav.AddTab(navNet);
            nav.AddTab(navBackups);
            nav.AddTab(navFiles);
            nav.AddTab(navSettings);
            MakeDraggable(header);
            var remote = BuildRemoteButtons();
            DockPanel.SetDock(remote, Dock.Right);
            header.Children.Add(remote);
            var who = new StackPanel();
            who.Children.Add(hostText);
            var status = new DockPanel { Margin = new Thickness(1, 2, 0, 0) };   // lets the status line trim in narrow windows
            DockPanel.SetDock(statusDot, Dock.Left);
            status.Children.Add(statusDot);
            status.Children.Add(statusText);
            who.Children.Add(status);
            header.Children.Add(who);
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);
            serverHeader = header;
            homeHeader = BuildHomeHeader();
            DockPanel.SetDock(homeHeader, Dock.Top);
            root.Children.Add(homeHeader);
            DockPanel.SetDock(alertPanel, Dock.Top);
            root.Children.Add(alertPanel);
            DockPanel.SetDock(otherAlertPanel, Dock.Top);
            root.Children.Add(otherAlertPanel);

            var liveStack = new StackPanel { Margin = new Thickness(14, 0, 14, 14) };
            liveStack.Children.Add(tiles);
            liveStack.Children.Add(cards);
            livePage = Scroll(liveStack);

            historyPage = new DockPanel { Visibility = Visibility.Collapsed };
            var bar = new DockPanel { Margin = new Thickness(21, 4, 21, 6) };
            foreach (var span in new[] { "1h", "6h", "24h", "7d", "30d", "1y" })
            {
                var b = new Button { Content = span, MinWidth = 54, Margin = new Thickness(0, 0, 6, 6), Tag = span == historySpan ? "on" : null };
                string sp = span;
                b.Click += (s, e) => LoadHistory(sp);
                rangeBar.Children.Add(b);
            }
            DockPanel.SetDock(rangeBar, Dock.Top);
            bar.Children.Add(rangeBar);
            historyStatus.Margin = new Thickness(2, 0, 0, 2);
            historyStatus.TextWrapping = TextWrapping.Wrap;
            bar.Children.Add(historyStatus);
            DockPanel.SetDock(bar, Dock.Top);
            historyPage.Children.Add(bar);
            var hs = new StackPanel { Margin = new Thickness(14, 0, 14, 14) };
            hs.Children.Add(historyCards);
            historyPage.Children.Add(Scroll(hs));

            var pages = new Grid();
            pages.Children.Add(livePage);
            pages.Children.Add(historyPage);
            pages.Children.Add(BuildInstancesPage());
            pages.Children.Add(BuildSettingsPage());
            pages.Children.Add(BuildBackupsPage());
            pages.Children.Add(BuildFilesPage());
            pages.Children.Add(BuildNetworkPage());
            pages.Children.Add(BuildHomePage());
            root.Children.Add(pages);
            return WrapInChrome(root, nav);
        }

        /// <summary>Show one of the open server's pages (0..6), or Home (-1): the card per server.</summary>
        void ShowPage(int page)
        {
            onHome = page < 0;
            homePage.Visibility = onHome ? Visibility.Visible : Visibility.Collapsed;
            homeHeader.Visibility = onHome ? Visibility.Visible : Visibility.Collapsed;
            serverHeader.Visibility = onHome ? Visibility.Collapsed : Visibility.Visible;
            alertPanel.Visibility = onHome ? Visibility.Collapsed : Visibility.Visible;
            otherAlertPanel.Visibility = onHome ? Visibility.Collapsed : Visibility.Visible;
            SetHomeChrome(onHome);
            if (onHome) { Title = "ServerPerf"; RenderHome(); }
            else if (lastSample != null) Title = "ServerPerf - " + (Json.Str(lastSample, "host") ?? server);
            livePage.Visibility = page == 0 ? Visibility.Visible : Visibility.Collapsed;
            historyPage.Visibility = page == 1 ? Visibility.Visible : Visibility.Collapsed;
            instPage.Visibility = page == 2 ? Visibility.Visible : Visibility.Collapsed;
            settingsPage.Visibility = page == 3 ? Visibility.Visible : Visibility.Collapsed;
            navSettings.Tag = page == 3 ? "on" : null;
            if (page == 3) ShowSettings();
            navLive.Tag = page == 0 ? "on" : null;
            navHistory.Tag = page == 1 ? "on" : null;
            navInst.Tag = page == 2 ? "on" : null;
            backupsPage.Visibility = page == 4 ? Visibility.Visible : Visibility.Collapsed;
            navBackups.Tag = page == 4 ? "on" : null;
            if (page == 4 && (DateTime.Now - backupsAt).TotalSeconds > 30) LoadBackups();
            filesPage.Visibility = page == 5 ? Visibility.Visible : Visibility.Collapsed;
            navFiles.Tag = page == 5 ? "on" : null;
            if (page == 5) ShowFiles();
            netPage.Visibility = page == 6 ? Visibility.Visible : Visibility.Collapsed;
            navNet.Tag = page == 6 ? "on" : null;
            if (page == 6) StartNetwork(); else StopNetwork();
            tabStrip.InvalidateMeasure();
            if (page == 1 && !historyLoaded) LoadHistory(historySpan);
            if (page == 2)
            {
                if (lastSample != null) RenderInstances(lastSample);
                if ((DateTime.Now - instHistoryAt).TotalMinutes > 5) LoadInstanceHistory(instSpan);
            }
        }

        static ScrollViewer Scroll(UIElement content)
        {
            return new ScrollViewer
            {
                Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Background = Theme.Back,
            };
        }

        // ------------------------------------------------------------ live data
        void Connect()
        {
            if (stream != null) stream.Stop();
            live.Clear();
            historyLoaded = false;
            instHistoryAt = DateTime.MinValue;
            hostText.Text = server;
            titleHost.Text = server + "  \u25BE";
            activeSince = DateTime.Now;
            SetStatus(false, "Connecting to " + server + " ...");
            ApplyServerOs();
            stream = new StatStream(server);
            stream.Line += line => Dispatcher.BeginInvoke(new Action(() => OnSample(line)));
            stream.Status += msg => Dispatcher.BeginInvoke(new Action(() => OnStatus(msg)));
            stream.Start();
            SeedLive(server);
        }

        /// <summary>
        /// Fill the live charts with the recorder's last 10 minutes, so they
        /// aren't empty right after the app starts. Quietly does nothing
        /// without the recorder.
        /// </summary>
        async void SeedLive(string srv)
        {
            Dictionary<string, object> h;
            try
            {
                string json = await Ssh.RunJson(srv, string.Format("{0} {1} --history 10m --points 40 --keys cpu,mem,swap,cpu_temp,net_rx,net_tx,io_read,io_write,inst_cpu,power,"
                    + string.Join(",", Enumerable.Range(0, 8).Select(i => "gpu" + i + ",gpu" + i + "_temp,gpu" + i + "_vram")),
                    Config.Python, Config.RemoteScript));
                h = Json.Parse(json);
            }
            catch (Exception) { return; }
            if (srv != server || h == null || Json.Get(h, "error") != null) return;
            var series = Json.Obj(h, "series");
            if (series == null) return;
            int per = Math.Max(1, (int)Math.Round((Json.Num(h, "step") ?? 15) / Config.Interval));
            var map = new Dictionary<string, string>
            {
                { "cpu", "cpu" }, { "mem", "mem" }, { "swap", "swap" }, { "cpu_temp", "cpu_temp" },
                { "net_rx", "rx" }, { "net_tx", "tx" }, { "io_read", "rd" }, { "io_write", "wr" }, { "power", "power" },
            };
            foreach (var k in series.Keys.Where(k => k.StartsWith("gpu"))) map[k] = k;
            foreach (var k in series.Keys.Where(k => k.StartsWith("inst_cpu:"))) map[k] = "i_cpu:" + k.Substring(9);
            foreach (var kv in map)
            {
                var vals = Json.Arr(series, kv.Key).Select(x => Json.ToNum(x) ?? double.NaN).ToList();
                while (vals.Count > 0 && double.IsNaN(vals[vals.Count - 1])) vals.RemoveAt(vals.Count - 1);
                if (vals.Count == 0) continue;
                var seed = new List<double>();
                foreach (var v in vals) for (int i = 0; i < per; i++) seed.Add(v);
                List<double> q;
                if (!live.TryGetValue(kv.Value, out q)) live[kv.Value] = q = new List<double>();
                q.InsertRange(0, seed);
                if (q.Count > LiveSlots) q.RemoveRange(0, q.Count - LiveSlots);
            }
            if (lastSample != null)
            {
                RenderLive(lastSample);
                foreach (var c in cards.Children.OfType<Border>().Where(b => (b.Tag as string) == "grow").ToList()) MakeGrowable(c);
            }
        }

        void SetStatus(bool ok, string text)
        {
            connected = ok;
            statusDot.Fill = Theme.B(ok ? Theme.Green : text.StartsWith("Connection lost") ? Theme.Red : Theme.Yellow);
            statusText.Text = text;
        }

        void OnStatus(string msg)
        {
            SetStatus(false, msg);
            if (msg.StartsWith("Connection lost"))
            {
                SetTrayState("lost", "ServerPerf: connection lost");
                if (server != null) MaybeOfferInstall(server, msg);
            }
            if (msg.StartsWith("Connecting")) ApplyServerOs();   // the stream may just have found the OS out
            RefreshHome();
        }

        void Push(string key, double? v)
        {
            List<double> q;
            if (!live.TryGetValue(key, out q)) live[key] = q = new List<double>();
            q.Add(v ?? double.NaN);
            if (q.Count > LiveSlots) q.RemoveAt(0);
        }

        void OnSample(string line)
        {
            Dictionary<string, object> d;
            try { d = Json.Parse(line); } catch (Exception) { return; }
            if (d == null) return;
            var cpu = Json.Obj(d, "cpu");
            var mem = Json.Obj(d, "memory");
            var temps = Json.Obj(d, "temps");
            // Only the Windows collector says which OS it runs on.
            string os = Json.Str(d, "os") == ServerOs.Windows ? ServerOs.Windows : ServerOs.Linux;
            if (ServerOs.Get(server) != os) { ServerOs.Set(server, os); ApplyServerOs(); }
            Push("cpu", Json.Num(cpu, "usage_percent"));
            Push("mem", Json.Num(mem, "used_percent"));
            Push("swap", Json.Num(mem, "swap_used_percent"));
            Push("cpu_temp", Json.Num(temps, "cpu_celsius"));
            Push("rx", Json.Arr(d, "network").Where(Counted).Sum(x => Json.Num(x, "rx_bps") ?? 0));
            Push("tx", Json.Arr(d, "network").Where(Counted).Sum(x => Json.Num(x, "tx_bps") ?? 0));
            Push("rd", Json.Arr(d, "disk_io").Sum(x => Json.Num(x, "read_bps") ?? 0));
            Push("wr", Json.Arr(d, "disk_io").Sum(x => Json.Num(x, "write_bps") ?? 0));
            var ipm = Json.Obj(d, "ipmi");
            if (ipm != null) Push("power", Json.Num(ipm, "power_watts"));
            PushGpus(Json.Arr(d, "gpus"));

            string host = Json.Str(d, "host") ?? server;
            ServerSeen(server, host);
            MaybeOfferTools(server);
            hostText.Text = host;
            if (!onHome) Title = "ServerPerf - " + host;
            titleHost.Text = host + "  \u25BE";
            var up = TimeSpan.FromSeconds(Json.Num(d, "uptime_seconds") ?? 0);
            string upText = up.Days > 0 ? string.Format("{0}d {1}h", up.Days, up.Hours) : string.Format("{0}h {1:00}m", up.Hours, up.Minutes);
            SetStatus(true, string.Format("Live  ·  {0}  ·  up {1}  ·  updated {2}",
                server, upText, Fmt.Local(Json.Num(d, "time") ?? 0).ToString(Fmt.Tf("HH:mm:ss"))));

            UpdateAlerts(d, host);
            lastSample = d;
            ApplyServerType(d);
            RememberSample(server, d);
            RefreshHome();
            PushInstances(d);
            if (HoldRender()) { renderPending = true; return; }
            RedrawCards(d);
        }

        // Cards are rebuilt on every reading. Not while a menu is open (it would lose its anchor and jump)
        // or while a mouse button is down (the button under it would be replaced and the click lost).
        int menusOpen;
        bool renderPending;

        bool HoldRender()
        {
            return menusOpen > 0 || Mouse.LeftButton == MouseButtonState.Pressed;
        }

        void RedrawCards(Dictionary<string, object> d)
        {
            renderPending = false;
            RenderLive(d);
            foreach (var c in cards.Children.OfType<Border>().Where(b => (b.Tag as string) == "grow").ToList()) MakeGrowable(c);
            if (instPage.Visibility == Visibility.Visible) RenderInstances(d);
        }

        void CatchUpRender()
        {
            if (homePending)
                Dispatcher.BeginInvoke(new Action(() => { if (homePending && !HoldRender()) RenderHome(); }),
                    System.Windows.Threading.DispatcherPriority.Background);
            if (!renderPending || lastSample == null) return;
            Dispatcher.BeginInvoke(new Action(() => { if (renderPending && !HoldRender() && lastSample != null) RedrawCards(lastSample); }),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        /// <summary>Track a menu so the cards don't redraw under it.</summary>
        void TrackMenu(ContextMenu menu)
        {
            menusOpen++;
            bool closed = false;
            menu.Closed += (s, e) => { if (closed) return; closed = true; menusOpen = Math.Max(0, menusOpen - 1); CatchUpRender(); };
        }

        void RenderLive(Dictionary<string, object> d)
        {
            var cpu = Json.Obj(d, "cpu");
            var mem = Json.Obj(d, "memory");
            var temps = Json.Obj(d, "temps");
            var disks = Json.Arr(d, "disks").Where(k =>
            {
                var m = Json.Str(k, "mount");
                return m != "/boot/efi" && m != "/efi" && m != "/boot/firmware" && !DiskHidden(m);
            }).ToArray();
            var gpus = Json.Arr(d, "gpus");
            double? cp = Json.Num(cpu, "usage_percent");
            double? mp = Json.Num(mem, "used_percent");
            double? ct = Json.Num(temps, "cpu_celsius");

            // ---- summary tiles
            bool aiRig = ServerTypes.IsAi(server);
            tiles.Children.Clear();
            if (aiRig) AddGpuTiles(gpus);
            tiles.Children.Add(Tile("CPU", cp, Fmt.Num(cp, "0") + "%", Theme.PctColor(cp ?? 0),
                Fmt.Num(Json.Num(cpu, "freq_mhz") / 1000.0, "0.00") + " GHz", Json.Arr(cpu, "load_avg").Length == 0 ? Json.Num(cpu, "count") + " threads"
                    : "load " + Fmt.Num(Json.ToNum(Json.Arr(cpu, "load_avg").FirstOrDefault()), "0.00"),
                "cpu", 20, 0, Theme.Accent));
            tiles.Children.Add(Tile("Memory", mp, Fmt.Num(mp, "0") + "%", Theme.PctColor(mp ?? 0),
                Fmt.Bytes(Json.Num(mem, "used_bytes")) + " used", "of " + Fmt.Bytes(Json.Num(mem, "total_bytes")),
                "mem", 20, 0, Theme.Purple, Json.Num(mem, "total_bytes")));
            if (ct != null)
                tiles.Children.Add(Tile("CPU temp", ct, Fmt.Num(ct, "0") + "°", Theme.TempColor(ct.Value),
                    TempWord(ct.Value), MaxTempText(temps), "cpu_temp", 50, 0, Theme.Orange));
            if (disks.Length > 0)
            {
                var full = disks.OrderByDescending(k => Json.Num(k, "used_percent") ?? 0).First();
                double? fp = Json.Num(full, "used_percent");
                double free = disks.Sum(k => Json.Num(k, "free_bytes") ?? 0);
                tiles.Children.Add(Tile("Storage", fp, Fmt.Num(fp, "0") + "%", Theme.PctColor(fp ?? 0),
                    "fullest " + Names.Last(Json.Str(full, "mount")), Fmt.Bytes(free) + " free", null, 0, 0, Theme.Accent));
            }

            // ---- detail cards
            cards.Children.Clear();
            StackPanel body;
            if (aiRig)
            {
                foreach (var g in gpus) cards.Children.Add(GpuCard(g));
                cards.Children.Add(AiCard(Json.Obj(d, "ai")));
            }

            // CPU
            var model = (Json.Str(cpu, "model") ?? "").Replace("(R)", "").Replace("(TM)", "").Replace(" CPU", "");
            cards.Children.Add(G(TitledCard("Processor", Fmt.Pct(cp), Theme.PctColor(cp ?? 0), out body,
                model + "  ·  " + Json.Str(cpu, "count") + " threads")));
            body.Children.Add(Live(110, 20, PctF, L("CPU", "cpu", Theme.Accent)));
            body.Children.Add(Caption("last 10 minutes"));
            var cores = Json.Arr(cpu, "per_core_percent");
            if (cores.Length > 0)
            {
                var ug = new UniformGrid { Columns = cores.Length > 8 ? 4 : Math.Min(4, cores.Length), Margin = new Thickness(0, 12, 0, 0) };
                for (int i = 0; i < cores.Length; i++)
                {
                    double? v = Json.ToNum(cores[i]);
                    var cell = new DockPanel { Margin = new Thickness(0, 3, 14, 3) };
                    var lbl = Text(i.ToString(), 12, Theme.Dim);
                    lbl.Width = 18;
                    DockPanel.SetDock(lbl, Dock.Left);
                    var val = Text(Fmt.Num(v, "0") + "%", 12, Theme.B(Theme.PctColor(v ?? 0)));
                    val.Width = 36; val.TextAlignment = TextAlignment.Right;
                    DockPanel.SetDock(val, Dock.Right);
                    cell.Children.Add(lbl);
                    cell.Children.Add(val);
                    cell.Children.Add(MakeBar(v, 6));
                    ug.Children.Add(cell);
                }
                body.Children.Add(ug);
            }
            var la = Json.Arr(cpu, "load_avg").Select(x => Fmt.Num(Json.ToNum(x), "0.00")).ToArray();
            body.Children.Add(Stats(
                S("Frequency", Fmt.Num(Json.Num(cpu, "freq_mhz"), "0") + " MHz"),
                la.Length == 0 ? S("Threads", Fmt.Num(Json.Num(cpu, "count"), "0")) : S("Load 1 / 5 / 15", la.Length == 3 ? la[0] + "  " + la[1] + "  " + la[2] : "?"),
                S("Temperature", Fmt.Temp(ct), ct == null ? null : Theme.B(Theme.TempColor(ct.Value)))));

            // Memory
            double? sp = Json.Num(mem, "swap_used_percent");
            bool hasSwap = (Json.Num(mem, "swap_total_bytes") ?? 0) > 0;
            cards.Children.Add(G(TitledCard("Memory", Fmt.Pct(mp), Theme.PctColor(mp ?? 0), out body,
                Fmt.Bytes(Json.Num(mem, "total_bytes")) + " installed")));
            var memChart = Live(110, 20, PctF, L("Memory", "mem", Theme.Purple), L("Swap", "swap", Theme.Pink));
            SizeReadout(memChart.Series[0], Json.Num(mem, "total_bytes"));
            SizeReadout(memChart.Series[1], Json.Num(mem, "swap_total_bytes"));
            body.Children.Add(memChart);
            var legend = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            legend.Children.Add(Dot(Theme.Purple, "Memory"));
            if (hasSwap) legend.Children.Add(Dot(Theme.Pink, "Swap"));
            legend.Children.Add(Caption("last 10 minutes"));
            body.Children.Add(legend);
            body.Children.Add(Stats(
                S("Used", Fmt.Bytes(Json.Num(mem, "used_bytes"))),
                S("Available", Fmt.Bytes(Json.Num(mem, "available_bytes"))),
                S("Cache", Fmt.Bytes(Json.Num(mem, "cached_bytes"))),
                S("Swap", hasSwap ? Fmt.Bytes(Json.Num(mem, "swap_used_bytes")) + " (" + Fmt.Num(sp, "0") + "%)" : "none")));

            // GPUs (only when there are any; an AI rig has them at the top)
            if (!aiRig) foreach (var g in gpus) cards.Children.Add(GpuCard(g));
            if (!aiRig && Json.Obj(d, "ai") != null) cards.Children.Add(AiCard(Json.Obj(d, "ai")));

            // Network and disk activity
            var netLeft = Json.Arr(d, "network").Where(x => !Counted(x)).Select(x => Json.Str(x, "name")).ToList();
            cards.Children.Add(RateCard("Network", "rx", "Download", Theme.Green, "tx", "Upload", Theme.Orange,
                string.Join(", ", Json.Arr(d, "network").Where(Counted).Select(x => Json.Str(x, "name")))
                + (netLeft.Count > 0 ? "   (left out of the total: " + string.Join(", ", netLeft) + ")" : "")));
            cards.Children.Add(RateCard("Disk activity", "rd", "Read", Theme.Accent, "wr", "Write", Theme.Purple,
                string.Join(", ", Json.Arr(d, "disk_io").Select(x => Json.Str(x, "name")))));

            // Storage: filesystems, with Incus storage pools nested under the filesystem
            // they live on (or on their own when they have a disk of their own), and each
            // pool's containers and VMs nested under the pool.
            cards.Children.Add(StorageCard(disks, Json.Arr(d, "storage_pools"), Json.Arr(d, "backup_sets")));

            // Disk health (once the server's health check is set up)
            var health = Json.Obj(d, "disk_health");
            if (health != null) cards.Children.Add(HealthCard(health));
            var ipmi = Json.Obj(d, "ipmi");
            if (ipmi != null) cards.Children.Add(IpmiCard(ipmi));
            var ups = Json.Obj(d, "ups");
            if (ups != null) cards.Children.Add(UpsCard(ups));
            var logins = Json.Obj(d, "logins");
            if (logins != null) cards.Children.Add(LoginsCard(logins));
            var sysInfo = Json.Obj(d, "system");
            if (sysInfo != null) cards.Children.Add(SystemCard(sysInfo));

            // Temperatures
            var sensors = Json.Arr(temps, "sensors");
            if (sensors.Length > 0)
            {
                cards.Children.Add(G(TitledCard("Temperatures", Fmt.Temp(ct), Theme.TempColor(ct ?? 0), out body, "CPU package and every other sensor")));
                body.Children.Add(Live(70, 50, DegF, L("CPU", "cpu_temp", Theme.Orange)));
                var names = Names.Sensors(sensors.Select(s => Tuple.Create(Json.Str(s, "chip"), Json.Str(s, "label"))).ToList());
                var order = Enumerable.Range(0, sensors.Length).OrderBy(i => names[i].StartsWith("CPU") ? 0 : 1).ThenBy(i => names[i]).ToList();
                var ug = new UniformGrid { Columns = 2, Margin = new Thickness(0, 10, 0, 0) };
                foreach (int i in order.Where(j => !SensorHidden(names[j])))
                {
                    double? c = Json.Num(sensors[i], "celsius");
                    var cell = new DockPanel { Margin = new Thickness(0, 3, 16, 3) };
                    var v = Text(Fmt.Temp(c), 13, Theme.B(Theme.TempColor(c ?? 0)), FontWeights.SemiBold);
                    v.Width = 44; v.TextAlignment = TextAlignment.Right;
                    DockPanel.SetDock(v, Dock.Right);
                    var n = Text(names[i], 13, Theme.Title);
                    n.Width = 104;
                    DockPanel.SetDock(n, Dock.Left);
                    cell.Children.Add(n);
                    cell.Children.Add(v);
                    cell.Children.Add(MakeBar(c, 5, Theme.TempColor));
                    ug.Children.Add(cell);
                }
                body.Children.Add(ug);
            }
        }

        /// <summary>Mark a card whose first chart may grow to even out the columns.</summary>
        static Border G(Border b) { b.Tag = "grow"; return b; }

        /// <summary>
        /// Turn a marked card's stack into a grid whose first chart takes any
        /// extra height the layout gives the card.
        /// </summary>
        static void MakeGrowable(Border card)
        {
            var panel = card.Child as StackPanel;
            if (panel == null || panel.Children.Count != 2) return;
            var head = panel.Children[0];
            var body = panel.Children[1] as StackPanel;
            if (body == null) return;
            var items = body.Children.Cast<UIElement>().ToList();
            panel.Children.Clear();
            body.Children.Clear();
            var g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.Children.Add(head);
            bool grown = false;
            foreach (var it in items)
            {
                var chart = it as Chart;
                bool star = !grown && chart != null;
                g.RowDefinitions.Add(new RowDefinition { Height = star ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
                if (star)
                {
                    chart.MinHeight = chart.Height;
                    chart.MaxHeight = chart.Height + 220;
                    chart.Height = double.NaN;
                    chart.VerticalAlignment = VerticalAlignment.Stretch;
                    grown = true;
                }
                Grid.SetRow(it, g.RowDefinitions.Count - 1);
                g.Children.Add(it);
            }
            card.Child = g;
            FlowPanel.SetGrow(card, true);
        }

        static string TempWord(double c)
        {
            return c >= 88 ? "very hot" : c >= 75 ? "hot" : c >= 65 ? "warm" : "cool";
        }

        static readonly Brush TreeLine = new SolidColorBrush(Color.FromRgb(0x3a, 0x40, 0x4b));

        /// <summary>A backup folder for the Storage card: from the server's backup jobs, or this PC's restic jobs.</summary>
        class BackupSpot { public string Name, Path, Mount, Tool, Instance, Tip; public double? Size; public double? Newest; public bool Partial; }

        List<BackupSpot> pcRepoCache; DateTime pcRepoAt; string pcRepoServer;

        /// <summary>This PC's restic repositories on the current server, one per folder (jobs can share one).</summary>
        List<BackupSpot> PcRepos()
        {
            if (pcRepoCache != null && pcRepoServer == server && (DateTime.Now - pcRepoAt).TotalSeconds < 60) return pcRepoCache;
            var res = new List<BackupSpot>();
            try
            {
                foreach (var g in PcBackup.Load().Where(j => j.Server == server && !string.IsNullOrEmpty(j.RepoPath)).GroupBy(j => j.RepoPath.TrimEnd('/')))
                {
                    var st = g.Select(j => PcBackup.Status(j.Name)).ToList();
                    long size = st.Max(x => x.RepoSize);
                    long newest = st.SelectMany(x => x.Runs).Where(r => r.Ok).Select(r => r.End).DefaultIfEmpty(0).Max();
                    res.Add(new BackupSpot
                    {
                        Name = "PC: " + string.Join(", ", g.Select(j => j.Name)), Path = g.Key, Tool = "restic",
                        Size = size > 0 ? size : (double?)null, Newest = newest > 0 ? newest : (double?)null,
                        Tip = "This PC's restic backups (" + string.Join(", ", g.Select(j => j.Name)) + ")\n" + g.Key,
                    });
                }
            }
            catch (Exception) { }
            pcRepoCache = res; pcRepoAt = DateTime.Now; pcRepoServer = server;
            return res;
        }

        Border StorageCard(object[] disks, object[] pools, object[] backupSets)
        {
            // Container filesystems that belong to a pool show up under the pool instead.
            var top = pools.Length > 0 ? disks.Where(k => Json.Str(k, "pool") == null).ToArray() : disks;
            var topPools = pools.Where(p => Json.Str(p, "parent_mount") == null || !top.Any(k => Json.Str(k, "mount") == Json.Str(p, "parent_mount"))).ToArray();
            double tot = top.Sum(k => Json.Num(k, "total_bytes") ?? 0) + topPools.Sum(p => Json.Num(p, "total_bytes") ?? 0);
            double used = top.Sum(k => Json.Num(k, "used_bytes") ?? 0) + topPools.Sum(p => Json.Num(p, "used_bytes") ?? 0);
            StackPanel body;
            string note = string.Format("{0} used of {1} on {2} filesystem{3}", Fmt.Bytes(used), Fmt.Bytes(tot), top.Length, top.Length == 1 ? "" : "s");
            if (pools.Length > 0) note += string.Format(" and {0} storage pool{1}", pools.Length, pools.Length == 1 ? "" : "s");
            // Backup folders: the server's jobs, then this PC's restic repositories (skipping a
            // folder the server already lists), each under the filesystem it sits on.
            var spots = backupSets.Select(b => new BackupSpot
            {
                Name = Json.Str(b, "name"), Path = Json.Str(b, "path"), Mount = Json.Str(b, "mount"), Tool = Json.Str(b, "tool"),
                Instance = Json.Str(b, "instance"), Size = Json.Num(b, "size_bytes"), Newest = Json.Num(b, "newest"),
                Partial = Json.Get(b, "size_partial") as bool? == true,
                Tip = "Server backup job: " + Json.Str(b, "name") + "\n" + Json.Str(b, "path"),
            }).ToList();
            foreach (var r in PcRepos())
            {
                if (spots.Any(x => x.Path != null && x.Path.TrimEnd('/') == r.Path)) continue;
                spots.Add(r);
            }
            var topMounts = top.Select(k => Json.Str(k, "mount")).ToList();
            foreach (var b in spots)
                if (b.Mount == null || !topMounts.Contains(b.Mount))
                    b.Mount = topMounts.Where(m => b.Path != null && (b.Path == m || b.Path.StartsWith(m.TrimEnd('/') + "/")))
                        .OrderByDescending(m => m.Length).FirstOrDefault();
            if (spots.Count > 0) note += string.Format(", {0} backup folder{1}", spots.Count, spots.Count == 1 ? "" : "s");

            var card = TitledCard("Storage", null, Theme.Green, out body, note);
            foreach (var k in top)
            {
                string mount = Json.Str(k, "mount");
                double? fsTotal = Json.Num(k, "total_bytes");
                body.Children.Add(StorageRow(Names.Mount(mount), null, Json.Num(k, "used_bytes"), fsTotal,
                    Json.Num(k, "used_percent"), mount + "  (" + Json.Str(k, "device") + ", " + Json.Str(k, "fs") + ")", false, false));
                var inside = pools.Where(p => Json.Str(p, "parent_mount") == mount).ToArray();
                var here = spots.Where(b => b.Mount == mount).OrderBy(b => b.Name).ToList();
                if (inside.Length > 0 || here.Count > 0)
                {
                    var nest = Nest();
                    foreach (var p in inside) PoolRows(p, (StackPanel)nest.Child, true);
                    foreach (var b in here) ((StackPanel)nest.Child).Children.Add(BackupRow(b, fsTotal, mount));
                    body.Children.Add(nest);
                }
            }
            foreach (var p in topPools) PoolRows(p, body, false);
            return card;
        }

        /// <summary>A pool row, then its containers and VMs indented under a tree line.</summary>
        void PoolRows(object p, StackPanel into, bool nested)
        {
            string name = Json.Str(p, "name"), driver = (Json.Str(p, "driver") ?? "").ToUpperInvariant();
            string backing = Json.Str(p, "backing");
            into.Children.Add(StorageRow(name, "POOL" + (driver.Length > 0 ? " · " + driver : ""), Json.Num(p, "used_bytes"), Json.Num(p, "total_bytes"),
                Json.Num(p, "used_percent"), (Json.Str(p, "source") == "lxd" ? "LXD" : "Incus") + " storage pool " + name + " (" + Json.Str(p, "driver") +
                (string.IsNullOrEmpty(backing) ? "" : ", on " + backing) + ")" + (nested ? "\nIts space is shared with the filesystem above." : ""), nested, false));
            var kids = Json.Arr(p, "instances");
            if (kids.Length == 0) return;
            var nest = Nest();
            var list = (StackPanel)nest.Child;
            foreach (var i in kids)
            {
                string iname = Json.Str(i, "name"), type = Json.Str(i, "type") == "vm" ? "VM" : "CT", status = Json.Str(i, "status") ?? "";
                bool running = status == "running";
                string mount = Json.Str(i, "mount");
                if (mount != null && DiskHidden(mount)) continue;
                var irow = StorageRow(iname, type, Json.Num(i, "used_bytes"), Json.Num(i, "total_bytes"), Json.Num(i, "used_percent"),
                    (type == "VM" ? "Virtual machine " : "Container ") + iname + " (" + status + "), disk on pool " + Json.Str(p, "name") +
                    (mount != null ? "\n" + mount : "") + "\nSnapshots are kept on the same pool.", true, !running);
                int snaps = (int)(Json.Num(i, "snapshots") ?? 0);
                if (snaps > 0)
                {
                    double? sn = Json.Num(i, "snapshot_newest");
                    var sub = Text(snaps + " snapshot" + (snaps == 1 ? "" : "s") + (sn != null ? ", newest " + Ago(sn.Value) : ""), 11, Theme.Dim);
                    sub.Margin = new Thickness(0, 2, 0, 0);
                    irow.Children.Add(sub);
                }
                list.Children.Add(irow);
            }
            if (list.Children.Count > 0) into.Children.Add(nest);
        }

        static StackPanel BackupRow(BackupSpot b, double? fsTotal, string mount)
        {
            // The bar is the folder's share of the filesystem it is on.
            double? share = b.Size != null && fsTotal > 0 ? 100.0 * b.Size / fsTotal : null;
            string size = b.Size == null ? "size unknown" : (b.Partial ? "≥ " : "") + Fmt.Bytes(b.Size);
            string when = b.Newest != null ? "newest " + Ago(b.Newest.Value) : "no copy yet";
            var row = StorageRow(b.Name, "BACKUP", null, null, share,
                b.Tip + (b.Tool != null ? "\nTool: " + b.Tool : "") + (b.Instance != null ? "\nInstance: " + b.Instance : "") +
                (share != null ? string.Format("\n{0:0.#}% of {1}", share, mount) : "") + (b.Size == null ? "\nThe folder can't be read as this user, so its size is unknown." : ""),
                true, false, size + " · " + when);
            if (b.Instance != null)
            {
                var sub = Text("backs up " + b.Instance, 11, Theme.Dim);
                sub.Margin = new Thickness(0, 2, 0, 0);
                row.Children.Add(sub);
            }
            return row;
        }

        static Border Nest()
        {
            return new Border
            {
                BorderBrush = TreeLine, BorderThickness = new Thickness(2, 0, 0, 0),
                Margin = new Thickness(6, 0, 0, 4), Padding = new Thickness(14, 0, 0, 0), Child = new StackPanel(),
            };
        }

        static StackPanel StorageRow(string name, string tag, double? usedB, double? totalB, double? pct, string tip, bool small, bool dim, string sizeText = null)
        {
            var row = new StackPanel { Margin = new Thickness(0, small ? 2 : 4, 0, small ? 4 : 6), ToolTip = tip };
            if (dim) row.Opacity = 0.55;
            var top = new DockPanel();
            var pt = Text(Fmt.Num(pct, "0") + "%", small ? 13 : 14, Theme.B(tag == "BACKUP" ? Theme.Teal : Theme.PctColor(pct ?? 0)), FontWeights.SemiBold);
            pt.Width = 46; pt.TextAlignment = TextAlignment.Right;
            DockPanel.SetDock(pt, Dock.Right);
            top.Children.Add(pt);
            var size = Text(sizeText ?? (totalB != null ? Fmt.Bytes(usedB) + " / " + Fmt.Bytes(totalB) : usedB != null ? Fmt.Bytes(usedB) + " used" : ""), 12, Theme.Dim);
            size.Margin = new Thickness(8, 0, 4, 0);
            DockPanel.SetDock(size, Dock.Right);
            top.Children.Add(size);
            var names = new StackPanel { Orientation = Orientation.Horizontal };
            names.Children.Add(Text(name, small ? 13 : 14, Theme.Text));
            if (tag != null)
            {
                var badge = new Border
                {
                    BorderBrush = Theme.CardEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 0, 5, 1), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                    Child = Text(tag, 10, tag == "VM" ? Theme.B(Theme.Purple) : tag == "CT" ? Theme.B(Theme.Accent) : tag == "BACKUP" ? Theme.B(Theme.Teal) : Theme.Dim, FontWeights.SemiBold),
                };
                names.Children.Add(badge);
            }
            top.Children.Add(names);
            row.Children.Add(top);
            var b = MakeBar(pct, small ? 5 : 7, tag == "BACKUP" ? (Func<double, Color>)(x => Theme.Teal) : null);
            b.Margin = new Thickness(0, small ? 4 : 5, 0, 0);
            row.Children.Add(b);
            return row;
        }

        static string MaxTempText(Dictionary<string, object> temps)
        {
            var hi = Json.Arr(temps, "sensors").Select(s => Json.Num(s, "celsius") ?? 0).DefaultIfEmpty(0).Max();
            return "hottest " + Fmt.Temp(hi);
        }

        static TextBlock Caption(string s)
        {
            var t = Text(s, 11, Theme.Dim);
            t.Margin = new Thickness(0, 4, 0, 0);
            return t;
        }

        Border Tile(string title, double? value, string big, Color color, string line1, string line2,
                    string chartKey, double min, double max, Color chartColor, double? sizeTotal = null)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            double ring = value == null ? double.NaN : value.Value;   // temperatures read as 0..100 degrees
            var gauge = new Gauge(84) { Value = ring, Big = big, Color = color };
            g.Children.Add(gauge);
            var right = new StackPanel { Margin = new Thickness(12, 2, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(Text(title.ToUpperInvariant(), 12, Theme.Dim, FontWeights.SemiBold));
            right.Children.Add(Text(line1, 14, Theme.Text));
            right.Children.Add(Text(line2, 13, Theme.Dim));
            if (chartKey != null)
            {
                var c = LiveChart(28, 0, 0, L(title, chartKey, chartColor));
                if (sizeTotal != null) SizeReadout(c.Series[0], sizeTotal);
                c.MinRange = min;
                c.Margin = new Thickness(0, 6, 0, 0);
                right.Children.Add(c);
            }
            Grid.SetColumn(right, 1);
            g.Children.Add(right);
            return Card(g, new Thickness(14, 12, 16, 12));
        }

        Border RateCard(string title, string k1, string n1, Color c1, string k2, string n2, Color c2, string note)
        {
            StackPanel body;
            var card = G(TitledCard(title, null, c1, out body, note));
            body.Children.Add(Live(90, 1024, RateF, L(n1, k1, c1), L(n2, k2, c2)));
            var v1 = LiveValues(k1); var v2 = LiveValues(k2);
            Func<double[], double?> now = v => v.Length > 0 && !double.IsNaN(v[v.Length - 1]) ? (double?)v[v.Length - 1] : null;
            Func<double[], double> peak = v => v.Where(x => !double.IsNaN(x)).DefaultIfEmpty(0).Max();
            body.Children.Add(Stats(
                S(n1, Fmt.Rate(now(v1)), Theme.B(c1)),
                S(n2, Fmt.Rate(now(v2)), Theme.B(c2)),
                S("Peak " + n1.ToLowerInvariant(), Fmt.Rate(peak(v1))),
                S("Peak " + n2.ToLowerInvariant(), Fmt.Rate(peak(v2)))));
            return card;
        }

        // ------------------------------------------------------------ alerts
        void UpdateAlerts(Dictionary<string, object> d, string host)
        {
            alertPanel.Children.Clear();
            if (Json.Get(d, "alerts") == null)
            {
                alertPanel.Children.Add(Pill(Color.FromRgb(0x8b, 0x93, 0x9e), "Alerts need the newer serverstat.py on the server (see README)", null));
                SetTrayState("ok", host);
                return;
            }
            var now = new Dictionary<string, Dictionary<string, object>>();
            foreach (var o in Json.Arr(d, "alerts"))
            {
                var a = o as Dictionary<string, object>;
                if (a == null) continue;
                string key = Json.Str(a, "key");
                now[key] = a;
                bool crit = Json.Str(a, "level") == "crit";
                alertPanel.Children.Add(Pill(crit ? Theme.Red : Theme.Yellow, Json.Str(a, "message"),
                    (crit ? "critical" : "warning") + " since " + Fmt.Local(Json.Num(a, "since") ?? 0).ToString(Fmt.Tf("HH:mm")),
                    MuteButton(key, Json.Str(a, "level"), Json.Str(a, "message"), true)));

                Dictionary<string, object> old = null;
                bool known = knownAlerts != null && knownAlerts.TryGetValue(key, out old);
                bool wasCrit = known && Json.Str(old, "level") == "crit";
                if (!known || (crit && !wasCrit))
                    Notify(host + (crit ? ": CRITICAL" : ": warning"), Json.Str(a, "message"), crit);
            }
            if (knownAlerts != null)
                foreach (var kv in knownAlerts)
                    if (!now.ContainsKey(kv.Key))
                        Notify(host + ": back to normal", "Cleared: " + Json.Str(kv.Value, "message"), false);
            knownAlerts = now;
            // Muted alerts stay out of the banner; Settings > Muted alerts lists them.
            SetMuted(Json.Arr(d, "muted_alerts").OfType<Dictionary<string, object>>().ToList());

            bool anyCrit = now.Values.Any(a => Json.Str(a, "level") == "crit");
            string tip = now.Count == 0 ? host + ": all good" : string.Format("{0}: {1} alert{2}", host, now.Count, now.Count > 1 ? "s" : "");
            SetTrayState(anyCrit ? "crit" : now.Count > 0 ? "warn" : "ok", tip);
        }

        static Border Pill(Color c, string text, string note, UIElement action = null)
        {
            // Wraps onto more lines in a narrow window instead of being cut off.
            var sp = new DockPanel();
            if (action != null)
            {
                DockPanel.SetDock(action, Dock.Right);
                sp.Children.Add(action);
            }
            var dot = new Ellipse { Width = 10, Height = 10, Fill = Theme.B(c), Margin = new Thickness(0, 5, 10, 0), VerticalAlignment = VerticalAlignment.Top };
            DockPanel.SetDock(dot, Dock.Left);
            sp.Children.Add(dot);
            var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            tb.Inlines.Add(new System.Windows.Documents.Run(text) { FontSize = 14, Foreground = Theme.Text, FontWeight = FontWeights.SemiBold });
            if (note != null)
                tb.Inlines.Add(new System.Windows.Documents.Run("   " + note) { FontSize = 12, Foreground = Theme.Dim });
            sp.Children.Add(tb);
            return new Border
            {
                Background = Theme.B(Color.FromArgb(0x33, c.R, c.G, c.B)), BorderBrush = Theme.B(Color.FromArgb(0x99, c.R, c.G, c.B)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 8, 16, 8),
                Margin = new Thickness(7, 4, 7, 4), Child = sp,
            };
        }

        void Notify(string title, string text, bool crit)
        {
            if (!notifications || tray == null) return;
            tray.ShowBalloonTip(10000, title, text ?? "", crit ? WinForms.ToolTipIcon.Error : WinForms.ToolTipIcon.Warning);
        }

        // ------------------------------------------------------------ history
        async void LoadHistory(string span)
        {
            historySpan = span;
            foreach (Button b in rangeBar.Children) b.Tag = (string)b.Content == span ? "on" : null;
            if (string.IsNullOrEmpty(server)) return;
            historyStatus.Text = "Loading the last " + span + " ...";
            // About one point per 3 pixels: finer than that only draws noise. Short peaks still show in the shaded bands.
            int points = Math.Max(60, Math.Min(300, (int)((ActualWidth / Math.Max(1, historyCards.Columns) - 120) / 3)));
            string json;
            try
            {
                json = await Ssh.RunJson(server, string.Format("{0} {1} --history {2} --points {3}", Config.Python, Config.RemoteScript, span, points));
            }
            catch (Exception e)
            {
                if (span == historySpan) historyStatus.Text = "Could not load history: " + e.Message;
                return;
            }
            if (span != historySpan) return;   // another range was picked meanwhile
            var h = Json.Parse(json);
            historyCards.Children.Clear();
            if (Json.Str(h, "error") != null)
            {
                historyStatus.Text = "";
                StackPanel body;
                var c = TitledCard("No history yet", null, Theme.Green, out body);
                body.Children.Add(new TextBlock
                {
                    Text = "The recorder isn't running on the server. Install it with this line in PowerShell, then come back in a few minutes:\n\n" +
                           "ssh -t " + server + " \"curl -fsSL https://raw.githubusercontent.com/Fultzy/SSHStats_Local/main/server/install.sh | bash\"",
                    TextWrapping = TextWrapping.Wrap, Foreground = Theme.Title, FontSize = 14,
                });
                FlowPanel.SetWide(c, true);
                historyCards.Children.Add(c);
                return;
            }
            historyLoaded = true;
            RenderHistory(h, span);
        }

        static readonly Color[] SensorColors =
        {
            Color.FromRgb(0x3d, 0xd6, 0xc6), Color.FromRgb(0xb3, 0x88, 0xff), Color.FromRgb(0x4f, 0xc3, 0xf7),
            Color.FromRgb(0xff, 0x7e, 0xb6), Color.FromRgb(0xff, 0xc8, 0x3d), Color.FromRgb(0x9e, 0xa7, 0xff),
            Color.FromRgb(0x5c, 0xd6, 0x8a), Color.FromRgb(0xd4, 0xe1, 0x57),
        };

        void RenderHistory(Dictionary<string, object> h, string span)
        {
            var series = Json.Obj(h, "series") ?? new Dictionary<string, object>();
            var stats = Json.Obj(h, "stats") ?? new Dictionary<string, object>();
            double from = Json.Num(h, "from") ?? 0, to = Json.Num(h, "to") ?? 0;
            double spanSec = to - from;
            string tf = spanSec <= 86400 ? "HH:mm" : spanSec <= 8 * 86400 ? "ddd HH:mm" : "MMM d";
            var times = Json.Arr(h, "times").Select(x => Json.ToNum(x) ?? 0).ToArray();
            // Start the charts where the recording starts, not at an empty left edge.
            int first = times.Length;
            foreach (var key in series.Keys)
            {
                var arr = Json.Arr(series, key);
                for (int i = 0; i < arr.Length && i < first; i++)
                    if (Json.ToNum(arr[i]) != null) { first = i; break; }
            }
            if (first >= times.Length - 1) first = 0;
            first = Math.Max(0, first - 1);
            times = times.Skip(first).ToArray();
            if (times.Length > 1) { from = times[0]; spanSec = to - from; }
            tf = spanSec <= 900 ? "HH:mm:ss" : spanSec <= 86400 ? "HH:mm" : spanSec <= 8 * 86400 ? "ddd HH:mm" : "MMM d";
            string status = "Last " + span + ", one point every " + Fmt.Span(Json.Num(h, "step") ?? 0);
            double? since = Json.Num(h, "recording_since");
            if (first > 0 && since != null) status += "  \u00b7  recording started " + Fmt.Local(since.Value).ToString(Fmt.Tf("ddd MMM d, HH:mm")) + ", so the charts begin there";
            historyStatus.Text = status;

            Func<string, double[]> vals = k => Json.Arr(series, k).Skip(first).Select(x => Json.ToNum(x) ?? double.NaN).ToArray();
            Func<double, string> pct = v => v.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "%";
            Func<double, string> deg = v => v.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "°";
            Func<double, string> rate = v => Fmt.Rate(v);
            Func<double, string> num = v => v.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture);

            var bands = Json.Obj(h, "bands") ?? new Dictionary<string, object>();
            // card: title, [(name, key, color)], min, max, format
            Action<string, List<Tuple<string, string, Color>>, double, double, Func<double, string>> chartCard = (title, list, min, max, f) =>
            {
                var chart = HistoryCard(title, null, list.Select(t => HE(t.Item1, t.Item2, t.Item3)).ToList(), min, max, f, series, stats, bands, vals, times, tf, false);
                if (chart != null && max <= min && f == pct) chart.MinRange = 20;   // scale to the data, but show at least 0-20%
            };
            Func<string, string, Color, Tuple<string, string, Color>> T = (n, k, c) => Tuple.Create(n, k, c);

            chartCard("Processor", new List<Tuple<string, string, Color>> { T("CPU usage", "cpu", Theme.Accent) }, 0, 100, pct);

            var tempKeys = series.Keys.Where(k => k.StartsWith("temp:") && !k.StartsWith("temp:coretemp/Core")).ToList();
            var tnames = Names.SensorKeys(tempKeys);
            var tlist = new List<Tuple<string, string, Color>>();
            bool hasPackage = tempKeys.Any(k => tnames[k] == "CPU package");
            if (!hasPackage) tlist.Add(T("CPU", "cpu_temp", Theme.Orange));
            int pi = 0;
            foreach (var k in tempKeys.Where(k => !SensorHidden(tnames[k])).OrderBy(k => tnames[k].StartsWith("CPU") ? 0 : 1).ThenBy(k => tnames[k]))
            {
                Color c = tnames[k] == "CPU package" ? Theme.Orange : SensorColors[pi++ % SensorColors.Length];
                tlist.Add(T(tnames[k], k, c));
            }
            // RAM 1..4 and the like share one shaded range; its row opens to show each one.
            var tentries = FoldNumbered(tlist.Select(t => HE(t.Item1, t.Item2, t.Item3)).ToList(),
                (b, n) => b == "RAM" ? n + " modules" : n + " sensors");
            HistoryCard("Temperatures", "Point at a name to pick out its line and its short peaks.",
                tentries, 0, 0, deg, series, stats, bands, vals, times, tf, true, 140);
            chartCard("Memory", new List<Tuple<string, string, Color>> { T("Memory", "mem", Theme.Purple), T("Swap", "swap", Theme.Pink) }, 0, 0, pct);
            var driveTemps = series.Keys.Where(k => k.StartsWith("drive_temp:")).OrderBy(k => k).ToList();
            var drives = DriveEntries(driveTemps);
            var dentries = drives.Count >= 3
                ? new List<HEntry> { new HEntry { Name = "All drives", Detail = drives.Count + " drives", Color = Theme.Teal, Members = drives } }
                : drives;
            HistoryCard("Drive temperatures", drives.Count >= 3 ? "Shaded from the coolest to the hottest drive. Open the row to see each bay." : null,
                dentries, 0, 0, deg, series, stats, bands, vals, times, tf, true, 120);
            chartCard("Load average (1 min)", new List<Tuple<string, string, Color>> { T("Load", "load", Theme.Yellow) }, 0, 0, num);
            chartCard("Network", new List<Tuple<string, string, Color>> { T("Download", "net_rx", Theme.Green), T("Upload", "net_tx", Theme.Orange) }, 0, 0, rate);
            chartCard("Disk activity", new List<Tuple<string, string, Color>> { T("Read", "io_read", Theme.Accent), T("Write", "io_write", Theme.Purple) }, 0, 0, rate);
            chartCard("Power draw", new List<Tuple<string, string, Color>> { T("Power", "power", Theme.Yellow) }, 0, 0, WattF);
            var upsNames = series.Keys.Where(k => k.StartsWith("ups_charge:")).Select(k => k.Substring(11)).OrderBy(k => k).ToList();
            Func<string, string> upsLabel = n => upsNames.Count > 1 ? n + " " : "";
            chartCard("UPS battery", upsNames.Select((n, i) => T(upsLabel(n) + "Battery", "ups_charge:" + n, SensorColors[i % SensorColors.Length])).ToList(), 0, 100, pct);
            chartCard("UPS load", upsNames.Select((n, i) => T(upsLabel(n) + "Load", "ups_load:" + n, SensorColors[i % SensorColors.Length])).ToList(), 0, 100, pct);
            chartCard("Fans", series.Keys.Where(k => k.StartsWith("fan:")).OrderBy(k => k).Select((k, n) => T(k.Substring(4), k, SensorColors[n % SensorColors.Length])).ToList(), 0, 0, RpmF);
            HistoryCard("iDRAC temperatures", null, series.Keys.Where(k => k.StartsWith("ipmi_temp:")).OrderBy(k => k).Select((k, n) => HE(k.Substring(10), k, SensorColors[n % SensorColors.Length])).ToList(), 0, 0, deg, series, stats, bands, vals, times, tf, true);
            foreach (var k in series.Keys.Where(k => System.Text.RegularExpressions.Regex.IsMatch(k, @"^gpu\d+$")).OrderBy(k => k))
            {
                chartCard("GPU " + k.Substring(3), new List<Tuple<string, string, Color>> { T("Usage", k, Theme.Green), T("VRAM", k + "_vram", Theme.Purple) }, 0, 100, pct);
                HistoryCard("GPU " + k.Substring(3) + " temperature", null, new List<HEntry> { HE("GPU", k + "_temp", Theme.Orange) }, 0, 0, deg, series, stats, bands, vals, times, tf, true);
            }

            // Storage: how full each filesystem is and how much that changed.
            var diskKeys = series.Keys.Where(k => k.StartsWith("disk:")).Select(k => k.Substring(5))
                .Where(m => m != "/boot/efi" && m != "/efi" && m != "/boot/firmware" && !DiskHidden(m)).OrderBy(m => m).ToList();
            if (diskKeys.Count > 0)
            {
                StackPanel body;
                var card = TitledCard("Storage", null, Theme.Green, out body, "Space used now, and the change over this period");
                foreach (var m in diskKeys)
                {
                    var used = vals("disk:" + m).Where(v => !double.IsNaN(v)).ToArray();
                    var free = vals("disk_free:" + m).Where(v => !double.IsNaN(v)).ToArray();
                    double? nowPct = used.Length > 0 ? (double?)used[used.Length - 1] : null;
                    string change = "no data";
                    Brush cb = Theme.Dim;
                    if (free.Length > 1)
                    {
                        double grew = free[0] - free[free.Length - 1];     // less free = more used
                        if (Math.Abs(grew) < 1048576) change = "no change";
                        else
                        {
                            change = (grew > 0 ? "+" : "−") + Fmt.Bytes(Math.Abs(grew));
                            cb = Theme.B(grew > 0 ? Theme.Yellow : Theme.Green);
                        }
                    }
                    var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4), ToolTip = m };
                    var ch = Text(change, 13, cb, FontWeights.SemiBold);
                    ch.Width = 86; ch.TextAlignment = TextAlignment.Right;
                    DockPanel.SetDock(ch, Dock.Right);
                    var p = Text(Fmt.Num(nowPct, "0") + "%", 13, Theme.B(Theme.PctColor(nowPct ?? 0)), FontWeights.SemiBold);
                    p.Width = 44; p.TextAlignment = TextAlignment.Right;
                    DockPanel.SetDock(p, Dock.Right);
                    var n = Text(Names.Mount(m), 14, Theme.Text);
                    n.Width = 150;
                    DockPanel.SetDock(n, Dock.Left);
                    row.Children.Add(n);
                    row.Children.Add(ch);
                    row.Children.Add(p);
                    var b = MakeBar(nowPct, 7);
                    b.Margin = new Thickness(6, 0, 4, 0);
                    row.Children.Add(b);
                    body.Children.Add(row);
                }
                historyCards.Children.Add(card);
            }

            // Alerts logged in this period.
            {
                var alerts = Json.Arr(h, "alerts");
                StackPanel body;
                var card = TitledCard("Alerts", alerts.Length == 0 ? "none" : alerts.Length.ToString(),
                    alerts.Length == 0 ? Theme.Green : Theme.Yellow, out body, "Raised in the last " + span);
                if (alerts.Length == 0) body.Children.Add(Text("Nothing crossed a limit in this period.", 14, Theme.Dim));
                foreach (var o in alerts.Reverse().Take(50))
                {
                    bool crit = Json.Str(o, "level") == "crit";
                    double st = Json.Num(o, "started") ?? 0;
                    double? en = Json.Num(o, "ended");
                    var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
                    var when = Text(Fmt.Local(st).ToString(Fmt.Tf("ddd HH:mm")) + (en == null ? "  ·  active" : "  ·  " + Fmt.Span(en.Value - st)), 12, Theme.Dim);
                    when.Width = 150;
                    DockPanel.SetDock(when, Dock.Left);
                    row.Children.Add(when);
                    row.Children.Add(Dot(crit ? Theme.Red : Theme.Yellow, Json.Str(o, "message"), Theme.Text));
                    body.Children.Add(row);
                }
                FlowPanel.SetWide(card, true);
                historyCards.Children.Add(card);
            }
        }

        // ------------------------------------------------------------ tray
        void BuildTray()
        {
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("Open ServerPerf", null, (s, e) => ShowFromTray());
            menu.Items.Add("Add a server...", null, (s, e) =>
            {
                ShowFromTray();
                var n = AskServerName("", "Add a server (user@host). SSH key login must already work.");
                if (n != null) { SwitchServer(n); CheckNewServer(n); }
            });
            notifyItem = new WinForms.ToolStripMenuItem("Alert notifications") { Checked = notifications, CheckOnClick = true };
            notifyItem.CheckedChanged += (s, e) => SetNotifications(notifyItem.Checked);
            menu.Items.Add(notifyItem);
            startupItem = new WinForms.ToolStripMenuItem("Start with Windows") { Checked = StartsWithWindows, CheckOnClick = true };
            startupItem.CheckedChanged += (s, e) => SetStartup(startupItem.Checked);
            menu.Items.Add(startupItem);
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("Quit", null, (s, e) => ExitApp());

            tray = new WinForms.NotifyIcon { ContextMenuStrip = menu, Text = "ServerPerf", Visible = true };
            SetTrayState("lost", "ServerPerf: connecting");
            tray.DoubleClick += (s, e) => ShowFromTray();
            tray.BalloonTipClicked += (s, e) => ShowFromTray();
        }

        string trayState;

        /// <summary>State of the server on screen; the tray shows the worst of all servers.</summary>
        void SetTrayState(string state, string tip)
        {
            activeState = state;
            activeTip = tip;
            UpdateTray();
        }

        void ApplyTrayState(string state, string tip)
        {
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            if (state == trayState) return;
            trayState = state;
            SetChromeState(state);
            var c = state == "crit" ? Theme.Red : state == "warn" ? Theme.Yellow : state == "ok" ? Theme.Green : Color.FromRgb(0x90, 0x90, 0x90);
            // The app icon, with a small status dot in the corner.
            using (var bmp = new System.Drawing.Bitmap(32, 32))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.Clear(System.Drawing.Color.Transparent);
                    var res = Application.GetResourceStream(new Uri("pack://application:,,,/app.ico"));
                    if (res != null)
                        using (var s = res.Stream)
                        using (var ico = new System.Drawing.Icon(s, 32, 32))
                        using (var ib = ico.ToBitmap())
                            g.DrawImage(ib, 0, 0, 32, 32);
                    using (var ring = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0x15, 0x18, 0x1d)))
                        g.FillEllipse(ring, 17, 17, 15, 15);
                    using (var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(c.R, c.G, c.B)))
                        g.FillEllipse(b, 19.5f, 19.5f, 10, 10);
                }
                var old = trayIcon;
                trayIcon = System.Drawing.Icon.FromHandle(bmp.GetHicon());
                tray.Icon = trayIcon;
                if (old != null) { DestroyIcon(old.Handle); old.Dispose(); }
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr handle);

        void ShowFromTray()
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        void ExitApp()
        {
            exiting = true;
            SavePlacement();
            if (stream != null) stream.Stop();
            foreach (var w in watches.Values) w.Stream.Stop();
            CloseTunnels();
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            Application.Current.Shutdown();
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static bool StartsWithWindows
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("ServerPerf") != null;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue("ServerPerf", "\"" + System.Reflection.Assembly.GetExecutingAssembly().Location + "\" --minimized");
                    else k.DeleteValue("ServerPerf", false);
                }
            }
        }

        // ------------------------------------------------------------ server prompt
        bool AskServer()
        {
            var n = AskServerName(server ?? "", "Server to watch (user@host). SSH key login must already work.");
            if (n == null) return false;
            server = n;
            try { Config.Server = server; } catch (Exception) { }
            return true;
        }

        string AskServerName(string initial, string prompt)
        {
            var dlg = new DarkWindow("ServerPerf - server", false)
            {
                Width = 420, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterScreen, ShowInTaskbar = !IsVisible,
            };
            if (IsVisible) { dlg.Owner = this; dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
            var p = new StackPanel { Margin = new Thickness(14) };
            p.Children.Add(Text(prompt, 12, Theme.Text));
            var box = new TextBox { Text = initial, Margin = new Thickness(0, 8, 0, 8), Padding = new Thickness(4) };
            p.Children.Add(box);
            var type = new ComboBox { Margin = new Thickness(0, 6, 0, 12) };
            type.Items.Add("Server (files, apps, VMs)");
            type.Items.Add("AI rig (graphics cards and models first)");
            type.SelectedIndex = ServerTypes.IsAi(initial) ? 1 : 0;
            p.Children.Add(Text("What is it?", 12, Theme.Text));
            p.Children.Add(type);
            var ok = new Button { Content = "OK", Width = 80, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right };
            ok.Click += (s, e) => { dlg.DialogResult = true; };
            p.Children.Add(ok);
            dlg.Content = p;
            dlg.Loaded += (s, e) => { box.Focus(); box.SelectAll(); };
            if (dlg.ShowDialog() != true || box.Text.Trim().Length == 0) return null;
            string name = box.Text.Trim();
            ServerTypes.Set(name, type.SelectedIndex == 1 ? ServerTypes.Ai : ServerTypes.Server);
            return name;
        }
    }
}
