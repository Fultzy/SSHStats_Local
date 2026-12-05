using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace ServerPerf
{
    class MainWindow : Window
    {
        const int LiveSlots = 300;   // samples kept for the live charts (10 min at 2 s)

        StatStream stream;
        string server;
        readonly Dictionary<string, List<double>> live = new Dictionary<string, List<double>>();
        Dictionary<string, Dictionary<string, object>> knownAlerts;   // null until the first sample
        bool notifications = true;
        bool hintedTray;
        bool exiting;
        Dictionary<string, object> lastSample;

        readonly TextBlock hostText = Text("", 20, Theme.Title, FontWeights.SemiBold);
        readonly TextBlock infoText = Text("", 12, Theme.Dim);
        readonly StackPanel alertPanel = new StackPanel { Margin = new Thickness(6, 4, 6, 0) };
        readonly StackPanel leftCol = new StackPanel();
        readonly StackPanel rightCol = new StackPanel();
        readonly StackPanel historyPanel = new StackPanel();
        readonly TextBlock historyStatus = Text("Pick a period.", 12, Theme.Dim);
        string historySpan = "24h";

        WinForms.NotifyIcon tray;
        WinForms.ToolStripMenuItem startupItem, notifyItem;
        System.Drawing.Icon trayIcon;

        public MainWindow(bool startMinimized)
        {
            Title = "ServerPerf";
            Width = 1000; Height = 760;
            MinWidth = 560; MinHeight = 400;
            Background = Theme.Back;
            Foreground = Theme.Text;
            FontFamily = new FontFamily("Segoe UI");
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Content = BuildLayout();
            BuildTray();

            Closing += (s, e) =>
            {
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
            }));
        }

        // ------------------------------------------------------------ layout
        UIElement BuildLayout()
        {
            var root = new DockPanel();
            var header = new StackPanel { Margin = new Thickness(14, 10, 14, 0) };
            var top = new DockPanel();
            top.Children.Add(hostText);
            infoText.Margin = new Thickness(12, 8, 0, 0);
            top.Children.Add(infoText);
            header.Children.Add(top);
            header.Children.Add(alertPanel);
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var tabs = new TabControl { Background = Theme.Back, BorderThickness = new Thickness(0), Margin = new Thickness(8, 6, 8, 8) };
            var liveGrid = new Grid();
            liveGrid.ColumnDefinitions.Add(new ColumnDefinition());
            liveGrid.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(rightCol, 1);
            liveGrid.Children.Add(leftCol);
            liveGrid.Children.Add(rightCol);
            tabs.Items.Add(new TabItem { Header = "Live", Content = Scroll(liveGrid) });

            var hist = new DockPanel();
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 8, 6, 4) };
            foreach (var span in new[] { "1h", "6h", "24h", "7d", "30d", "1y" })
            {
                var b = new Button { Content = span, Width = 48, Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(2) };
                string sp = span;
                b.Click += (s, e) => LoadHistory(sp);
                bar.Children.Add(b);
            }
            historyStatus.Margin = new Thickness(8, 4, 0, 0);
            bar.Children.Add(historyStatus);
            DockPanel.SetDock(bar, Dock.Top);
            hist.Children.Add(bar);
            hist.Children.Add(Scroll(historyPanel));
            var histTab = new TabItem { Header = "History", Content = hist };
            tabs.Items.Add(histTab);
            tabs.SelectionChanged += (s, e) =>
            {
                if (e.Source == tabs && tabs.SelectedItem == histTab && historyPanel.Children.Count == 0) LoadHistory(historySpan);
            };
            root.Children.Add(tabs);
            return root;
        }

        static ScrollViewer Scroll(UIElement content)
        {
            return new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Theme.Back };
        }

        static TextBlock Text(string s, double size = 13, Brush brush = null, FontWeight? weight = null)
        {
            return new TextBlock
            {
                Text = s, FontSize = size, Foreground = brush ?? Theme.Text,
                FontWeight = weight ?? FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis,
            };
        }

        static Border Card(string title, string big, Color bigColor, out StackPanel body)
        {
            body = new StackPanel();
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            if (big != null)
            {
                var bt = Text(big, 20, Theme.B(bigColor), FontWeights.SemiBold);
                DockPanel.SetDock(bt, Dock.Right);
                head.Children.Add(bt);
            }
            var tt = Text(title, 14, Theme.Title, FontWeights.SemiBold);
            tt.VerticalAlignment = VerticalAlignment.Center;
            head.Children.Add(tt);
            var panel = new StackPanel();
            panel.Children.Add(head);
            panel.Children.Add(body);
            return new Border
            {
                Background = Theme.Card, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10, 12, 12),
                Margin = new Thickness(6), Child = panel,
            };
        }

        static UIElement Row(string left, string right, Brush rightBrush = null, double size = 12)
        {
            var d = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var r = Text(right, size, rightBrush ?? Theme.Text);
            DockPanel.SetDock(r, Dock.Right);
            d.Children.Add(r);
            d.Children.Add(Text(left, size, Theme.Dim));
            return d;
        }

        static Bar MakeBar(double? pct, double height = 8)
        {
            return new Bar(height) { Percent = pct ?? double.NaN, Margin = new Thickness(0, 2, 0, 4) };
        }

        Chart LiveChart(string key, double min, double max, Color color, double height = 54)
        {
            var c = new Chart(height) { Min = min, Max = max, Color = color, Slots = LiveSlots, Margin = new Thickness(0, 4, 0, 4) };
            List<double> q;
            c.Set(live.TryGetValue(key, out q) ? q.ToArray() : new double[0]);
            return c;
        }

        // ------------------------------------------------------------ live data
        void Connect()
        {
            if (stream != null) stream.Stop();
            live.Clear();
            hostText.Text = server;
            infoText.Text = "connecting...";
            stream = new StatStream(server);
            stream.Line += line => Dispatcher.BeginInvoke(new Action(() => OnSample(line)));
            stream.Status += msg => Dispatcher.BeginInvoke(new Action(() => OnStatus(msg)));
            stream.Start();
        }

        void OnStatus(string msg)
        {
            infoText.Text = msg;
            if (msg.StartsWith("Connection lost")) SetTrayState("lost", msg);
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
            lastSample = d;
            var cpu = Json.Obj(d, "cpu");
            var mem = Json.Obj(d, "memory");
            var temps = Json.Obj(d, "temps");
            Push("cpu", Json.Num(cpu, "usage_percent"));
            Push("mem", Json.Num(mem, "used_percent"));
            Push("cpu_temp", Json.Num(temps, "cpu_celsius"));
            Push("rx", Json.Arr(d, "network").Sum(x => Json.Num(x, "rx_bps") ?? 0));
            Push("tx", Json.Arr(d, "network").Sum(x => Json.Num(x, "tx_bps") ?? 0));
            Push("rd", Json.Arr(d, "disk_io").Sum(x => Json.Num(x, "read_bps") ?? 0));
            Push("wr", Json.Arr(d, "disk_io").Sum(x => Json.Num(x, "write_bps") ?? 0));
            foreach (var g in Json.Arr(d, "gpus")) Push("gpu" + Json.Str(g, "index"), Json.Num(g, "usage_percent"));

            string host = Json.Str(d, "host") ?? server;
            hostText.Text = host;
            Title = "ServerPerf - " + host;
            var up = TimeSpan.FromSeconds(Json.Num(d, "uptime_seconds") ?? 0);
            infoText.Text = string.Format("{0}   up {1}d {2:00}h{3:00}m   updated {4:HH:mm:ss}",
                server, up.Days, up.Hours, up.Minutes, Fmt.Local(Json.Num(d, "time") ?? 0));

            UpdateAlerts(d, host);
            RenderLive(d);
        }

        void RenderLive(Dictionary<string, object> d)
        {
            leftCol.Children.Clear();
            rightCol.Children.Clear();
            StackPanel body;
            var cpu = Json.Obj(d, "cpu");
            var mem = Json.Obj(d, "memory");
            var temps = Json.Obj(d, "temps");

            // CPU
            double? cp = Json.Num(cpu, "usage_percent");
            leftCol.Children.Add(Card("CPU", Fmt.Pct(cp), Theme.PctColor(cp ?? 0), out body));
            body.Children.Add(MakeBar(cp));
            body.Children.Add(LiveChart("cpu", 0, 100, Theme.Accent));
            var model = Json.Str(cpu, "model");
            if (model != null) body.Children.Add(Row(model, Json.Str(cpu, "count") + " threads"));
            var load = Json.Arr(cpu, "load_avg").Select(x => Fmt.Num(Json.ToNum(x), "0.00"));
            body.Children.Add(Row("Frequency / load", Fmt.Num(Json.Num(cpu, "freq_mhz"), "0") + " MHz   load " + string.Join(" ", load)));
            double? ct = Json.Num(temps, "cpu_celsius");
            if (ct != null) body.Children.Add(Row("Temperature", Fmt.Temp(ct), Theme.B(Theme.TempColor(ct.Value))));
            var cores = Json.Arr(cpu, "per_core_percent");
            if (cores.Length > 0)
            {
                int cols = cores.Length <= 8 ? 4 : cores.Length <= 16 ? 4 : 8;
                var ug = new UniformGrid { Columns = cols, Margin = new Thickness(0, 6, 0, 0) };
                for (int i = 0; i < cores.Length; i++)
                {
                    double? v = Json.ToNum(cores[i]);
                    var cell = new StackPanel { Margin = new Thickness(0, 0, 8, 4) };
                    cell.Children.Add(Row("core " + i, Fmt.Num(v, "0") + "%", Theme.B(Theme.PctColor(v ?? 0)), 11));
                    cell.Children.Add(MakeBar(v, 5));
                    ug.Children.Add(cell);
                }
                body.Children.Add(ug);
            }

            // Memory
            double? mp = Json.Num(mem, "used_percent");
            leftCol.Children.Add(Card("Memory", Fmt.Pct(mp), Theme.PctColor(mp ?? 0), out body));
            body.Children.Add(MakeBar(mp));
            body.Children.Add(LiveChart("mem", 0, 100, Theme.Purple));
            body.Children.Add(Row("Used / total", Fmt.Bytes(Json.Num(mem, "used_bytes")) + " / " + Fmt.Bytes(Json.Num(mem, "total_bytes")) + "   cache " + Fmt.Bytes(Json.Num(mem, "cached_bytes"))));
            if ((Json.Num(mem, "swap_total_bytes") ?? 0) > 0)
            {
                double? sp = Json.Num(mem, "swap_used_percent");
                body.Children.Add(Row("Swap", Fmt.Bytes(Json.Num(mem, "swap_used_bytes")) + " / " + Fmt.Bytes(Json.Num(mem, "swap_total_bytes")) + "   " + Fmt.Pct(sp)));
                body.Children.Add(MakeBar(sp, 5));
            }
            else body.Children.Add(Row("Swap", "none"));

            // GPUs
            var gpus = Json.Arr(d, "gpus");
            foreach (var g in gpus)
            {
                double? gp = Json.Num(g, "usage_percent");
                string idx = Json.Str(g, "index");
                leftCol.Children.Add(Card("GPU" + idx + "  " + Json.Str(g, "name"), Fmt.Pct(gp), Theme.PctColor(gp ?? 0), out body));
                body.Children.Add(MakeBar(gp));
                body.Children.Add(LiveChart("gpu" + idx, 0, 100, Theme.Green));
                double? gt = Json.Num(g, "celsius");
                if (gt != null) body.Children.Add(Row("Temperature", Fmt.Temp(gt), Theme.B(Theme.TempColor(gt.Value))));
                if (Json.Num(g, "power_watts") != null) body.Children.Add(Row("Power", Fmt.Num(Json.Num(g, "power_watts"), "0") + " W"));
                double? vt = Json.Num(g, "mem_total_bytes"), vu = Json.Num(g, "mem_used_bytes");
                if (vt != null && vt > 0 && vu != null)
                {
                    body.Children.Add(Row("VRAM", Fmt.Bytes(vu) + " / " + Fmt.Bytes(vt)));
                    body.Children.Add(MakeBar(100 * vu / vt, 5));
                }
            }
            if (gpus.Length == 0)
            {
                leftCol.Children.Add(Card("GPU", null, Theme.Green, out body));
                body.Children.Add(Text("none detected", 12, Theme.Dim));
            }

            // Disks
            rightCol.Children.Add(Card("Disks", null, Theme.Green, out body));
            foreach (var k in Json.Arr(d, "disks"))
            {
                string mount = Json.Str(k, "mount");
                if (mount == "/boot/efi" || mount == "/efi" || mount == "/boot/firmware") continue;
                double? dp = Json.Num(k, "used_percent");
                body.Children.Add(Row(mount, Fmt.Pct(dp), Theme.B(Theme.PctColor(dp ?? 0)), 13));
                body.Children.Add(MakeBar(dp));
                var info = Text(string.Format("{0} / {1} used   {2} free   {3}", Fmt.Bytes(Json.Num(k, "used_bytes")),
                    Fmt.Bytes(Json.Num(k, "total_bytes")), Fmt.Bytes(Json.Num(k, "free_bytes")), Json.Str(k, "fs")), 11, Theme.Dim);
                info.Margin = new Thickness(0, 0, 0, 8);
                body.Children.Add(info);
            }

            // Network and disk I/O
            rightCol.Children.Add(Card("Network and disk I/O", null, Theme.Green, out body));
            AddRateChart(body, "Network down", "rx", Theme.Green);
            AddRateChart(body, "Network up", "tx", Theme.Yellow);
            AddRateChart(body, "Disk read", "rd", Theme.Accent);
            AddRateChart(body, "Disk write", "wr", Theme.Purple);

            // Temperatures
            var sensors = Json.Arr(temps, "sensors");
            if (sensors.Length > 0)
            {
                rightCol.Children.Add(Card("Temperatures", Fmt.Temp(ct), Theme.TempColor(ct ?? 0), out body));
                body.Children.Add(LiveChart("cpu_temp", 20, 100, Theme.Red, 40));
                var ug = new UniformGrid { Columns = 2 };
                foreach (var s in sensors)
                {
                    double? c = Json.Num(s, "celsius");
                    var cell = Row(Json.Str(s, "chip") + " " + Json.Str(s, "label"), Fmt.Temp(c), Theme.B(Theme.TempColor(c ?? 0)), 11);
                    ((FrameworkElement)cell).Margin = new Thickness(0, 1, 12, 1);
                    ug.Children.Add(cell);
                }
                body.Children.Add(ug);
            }
        }

        void AddRateChart(StackPanel body, string label, string key, Color color)
        {
            List<double> q;
            double now = live.TryGetValue(key, out q) && q.Count > 0 ? q[q.Count - 1] : double.NaN;
            double peak = q == null ? 0 : q.Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max();
            body.Children.Add(Row(label, Fmt.Rate(double.IsNaN(now) ? (double?)null : now) + "   peak " + Fmt.Rate(peak)));
            body.Children.Add(LiveChart(key, 0, 0, color, 34));
        }

        // ------------------------------------------------------------ alerts
        void UpdateAlerts(Dictionary<string, object> d, string host)
        {
            alertPanel.Children.Clear();
            if (Json.Get(d, "alerts") == null)
            {
                alertPanel.Children.Add(Text("Alerts need the newer serverstat.py on the server (see README).", 12, Theme.Dim));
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
                var t = Text((crit ? "CRITICAL   " : "WARNING   ") + Json.Str(a, "message") +
                    "   since " + Fmt.Local(Json.Num(a, "since") ?? 0).ToString("HH:mm"), 13, Theme.B(crit ? Theme.Red : Theme.Yellow), FontWeights.SemiBold);
                alertPanel.Children.Add(t);

                if (knownAlerts != null)
                {
                    Dictionary<string, object> old;
                    bool wasCrit = knownAlerts.TryGetValue(key, out old) && Json.Str(old, "level") == "crit";
                    if (old == null || (crit && !wasCrit))
                        Notify(host + (crit ? ": CRITICAL" : ": warning"), Json.Str(a, "message"), crit);
                }
                else Notify(host + (crit ? ": CRITICAL" : ": warning"), Json.Str(a, "message"), crit);
            }
            if (knownAlerts != null)
                foreach (var kv in knownAlerts)
                    if (!now.ContainsKey(kv.Key))
                        Notify(host + ": back to normal", "Cleared: " + Json.Str(kv.Value, "message"), false);
            knownAlerts = now;

            bool anyCrit = now.Values.Any(a => Json.Str(a, "level") == "crit");
            string tip = now.Count == 0 ? host + ": all good" : string.Format("{0}: {1} alert{2}", host, now.Count, now.Count > 1 ? "s" : "");
            SetTrayState(anyCrit ? "crit" : now.Count > 0 ? "warn" : "ok", tip);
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
            if (string.IsNullOrEmpty(server)) return;
            historyStatus.Text = "Loading the last " + span + " ...";
            int points = Math.Max(60, Math.Min(600, (int)(ActualWidth - 380)));
            string json;
            try
            {
                json = await Ssh.RunJson(server, string.Format("{0} {1} --history {2} --points {3}", Config.Python, Config.RemoteScript, span, points));
            }
            catch (Exception e)
            {
                historyStatus.Text = "Could not load history: " + e.Message;
                return;
            }
            if (span != historySpan) return;   // another button was clicked meanwhile
            var h = Json.Parse(json);
            if (Json.Str(h, "error") != null)
            {
                historyStatus.Text = Json.Str(h, "error") + ". Install the recorder on the server (see README).";
                historyPanel.Children.Clear();
                return;
            }
            RenderHistory(h, span);
        }

        void RenderHistory(Dictionary<string, object> h, string span)
        {
            historyPanel.Children.Clear();
            var series = Json.Obj(h, "series") ?? new Dictionary<string, object>();
            var stats = Json.Obj(h, "stats") ?? new Dictionary<string, object>();
            double from = Json.Num(h, "from") ?? 0, to = Json.Num(h, "to") ?? 0;
            string tf = to - from > 86400 ? "ddd MMM d HH:mm" : "HH:mm";
            string status = string.Format("Last {0}, one point = {1}", span, Fmt.Span(Json.Num(h, "step") ?? 0));
            double? since = Json.Num(h, "recording_since");
            if (since != null && since > from) status += "   recording since " + Fmt.Local(since.Value).ToString("ddd MMM d HH:mm");
            historyStatus.Text = status;

            var rows = new List<Tuple<string, string, string, double, double>>();   // label, key, kind, lo, hi
            Action<string, string, string, double, double> add = (l, k, kind, lo, hi) =>
            {
                if (series.ContainsKey(k)) rows.Add(Tuple.Create(l, k, kind, lo, hi));
            };
            add("CPU", "cpu", "pct", 0, 100);
            add("CPU temperature", "cpu_temp", "temp", 20, 100);
            add("Load (1 min)", "load", "load", 0, 0);
            add("Memory", "mem", "pct", 0, 100);
            add("Swap", "swap", "pct", 0, 100);
            foreach (var k in series.Keys.Where(k => System.Text.RegularExpressions.Regex.IsMatch(k, @"^gpu\d+$")).OrderBy(k => k))
            {
                add(k.ToUpper(), k, "pct", 0, 100);
                add(k.ToUpper() + " temperature", k + "_temp", "temp", 20, 100);
                add(k.ToUpper() + " VRAM", k + "_vram", "pct", 0, 100);
            }
            foreach (var k in series.Keys.Where(k => k.StartsWith("disk:")).OrderBy(k => k))
            {
                string m = k.Substring(5);
                if (m != "/boot/efi" && m != "/efi" && m != "/boot/firmware") add("Disk " + m, k, "pct", 0, 100);
            }
            add("Disk read", "io_read", "rate", 0, 0);
            add("Disk write", "io_write", "rate", 0, 0);
            add("Network down", "net_rx", "rate", 0, 0);
            add("Network up", "net_tx", "rate", 0, 0);
            foreach (var k in series.Keys.Where(k => k.StartsWith("temp:") && !k.StartsWith("temp:coretemp/Core")).OrderBy(k => k))
                add(k.Substring(5).Replace("/", " "), k, "temp", 20, 100);

            Func<string, double?, string> fmt = (kind, v) =>
                kind == "pct" ? Fmt.Pct(v) : kind == "temp" ? Fmt.Temp(v) : kind == "load" ? Fmt.Num(v, "0.00") : Fmt.Rate(v);

            foreach (var r in rows)
            {
                var vals = Json.Arr(series, r.Item2).Select(x => Json.ToNum(x) ?? double.NaN).ToArray();
                var st = Json.Get(stats, r.Item2);
                var grid = new Grid { Margin = new Thickness(6, 3, 6, 3) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
                var label = Text(r.Item1, 12, Theme.Title);
                label.VerticalAlignment = VerticalAlignment.Center;
                grid.Children.Add(label);
                Color color = r.Item3 == "pct" ? Theme.Accent : r.Item3 == "temp" ? Theme.Red : r.Item3 == "load" ? Theme.Yellow : Theme.Green;
                var chart = new Chart(44) { Min = r.Item4, Max = r.Item5, Color = color };
                chart.Set(vals);
                Grid.SetColumn(chart, 1);
                grid.Children.Add(chart);
                var s = Text(string.Format("min {0}   avg {1}   max {2}", fmt(r.Item3, Json.Num(st, "min")), fmt(r.Item3, Json.Num(st, "avg")), fmt(r.Item3, Json.Num(st, "max"))), 11, Theme.Dim);
                s.VerticalAlignment = VerticalAlignment.Center;
                s.Margin = new Thickness(10, 0, 0, 0);
                Grid.SetColumn(s, 2);
                grid.Children.Add(s);
                historyPanel.Children.Add(grid);
            }
            if (rows.Count == 0) historyPanel.Children.Add(Text("Nothing recorded in this period yet.", 13, Theme.B(Theme.Yellow)));
            else
            {
                var axis = new Grid { Margin = new Thickness(156, 0, 226, 8) };
                var a = Text(Fmt.Local(from).ToString(tf), 11, Theme.Dim);
                var b = Text(Fmt.Local(to).ToString(tf), 11, Theme.Dim);
                b.HorizontalAlignment = HorizontalAlignment.Right;
                axis.Children.Add(a); axis.Children.Add(b);
                historyPanel.Children.Add(axis);
            }

            // Alerts logged in this period
            var alerts = Json.Arr(h, "alerts");
            historyPanel.Children.Add(Text(alerts.Length == 0 ? "No alerts in this period." : "Alerts in this period", 14, Theme.Title, FontWeights.SemiBold));
            ((FrameworkElement)historyPanel.Children[historyPanel.Children.Count - 1]).Margin = new Thickness(6, 10, 6, 4);
            foreach (var o in alerts.Reverse().Take(100))
            {
                bool crit = Json.Str(o, "level") == "crit";
                double startT = Json.Num(o, "started") ?? 0;
                double? endT = Json.Num(o, "ended");
                string when = Fmt.Local(startT).ToString("ddd MMM d HH:mm") +
                    (endT == null ? "   still active" : "   for " + Fmt.Span(endT.Value - startT));
                var line = new DockPanel { Margin = new Thickness(6, 1, 6, 1) };
                var w = Text(when, 12, Theme.Dim);
                w.Width = 260;
                line.Children.Add(w);
                line.Children.Add(Text((crit ? "CRITICAL  " : "WARNING  ") + Json.Str(o, "message"), 12, Theme.B(crit ? Theme.Red : Theme.Yellow)));
                historyPanel.Children.Add(line);
            }
        }

        // ------------------------------------------------------------ tray
        void BuildTray()
        {
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("Open ServerPerf", null, (s, e) => ShowFromTray());
            menu.Items.Add("Change server...", null, (s, e) => { if (AskServer()) Connect(); });
            notifyItem = new WinForms.ToolStripMenuItem("Alert notifications") { Checked = true, CheckOnClick = true };
            notifyItem.CheckedChanged += (s, e) => notifications = notifyItem.Checked;
            menu.Items.Add(notifyItem);
            startupItem = new WinForms.ToolStripMenuItem("Start with Windows") { Checked = StartsWithWindows, CheckOnClick = true };
            startupItem.CheckedChanged += (s, e) => StartsWithWindows = startupItem.Checked;
            menu.Items.Add(startupItem);
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("Quit", null, (s, e) => ExitApp());

            tray = new WinForms.NotifyIcon { ContextMenuStrip = menu, Text = "ServerPerf", Visible = true };
            SetTrayState("lost", "ServerPerf: connecting");
            tray.DoubleClick += (s, e) => ShowFromTray();
            tray.BalloonTipClicked += (s, e) => ShowFromTray();
        }

        string trayState;
        void SetTrayState(string state, string tip)
        {
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            if (state == trayState) return;
            trayState = state;
            var c = state == "crit" ? Theme.Red : state == "warn" ? Theme.Yellow : state == "ok" ? Theme.Green : Color.FromRgb(0x90, 0x90, 0x90);
            using (var bmp = new System.Drawing.Bitmap(32, 32))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.Clear(System.Drawing.Color.Transparent);
                    using (var dark = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0x25, 0x28, 0x2e)))
                        g.FillRectangle(dark, 2, 2, 28, 28);
                    // three little bars like a usage meter
                    using (var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(c.R, c.G, c.B)))
                    {
                        g.FillRectangle(b, 6, 16, 5, 11);
                        g.FillRectangle(b, 13.5f, 9, 5, 18);
                        g.FillRectangle(b, 21, 5, 5, 22);
                    }
                }
                var old = trayIcon;
                trayIcon = System.Drawing.Icon.FromHandle(bmp.GetHicon());
                tray.Icon = trayIcon;
                Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(trayIcon.Handle, Int32Rect.Empty,
                    System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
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
            if (stream != null) stream.Stop();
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
            var dlg = new Window
            {
                Title = "ServerPerf - server", Width = 420, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen, Background = Theme.Back,
            };
            if (IsVisible) { dlg.Owner = this; dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
            var p = new StackPanel { Margin = new Thickness(14) };
            p.Children.Add(Text("Server to watch (user@host). SSH key login must already work.", 12, Theme.Text));
            var box = new TextBox { Text = server ?? "", Margin = new Thickness(0, 8, 0, 8), Padding = new Thickness(4) };
            p.Children.Add(box);
            var ok = new Button { Content = "OK", Width = 80, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right };
            ok.Click += (s, e) => { dlg.DialogResult = true; };
            p.Children.Add(ok);
            dlg.Content = p;
            dlg.Loaded += (s, e) => { box.Focus(); box.SelectAll(); };
            if (dlg.ShowDialog() == true && box.Text.Trim().Length > 0)
            {
                server = box.Text.Trim();
                try { Config.Server = server; } catch (Exception) { }
                return true;
            }
            return false;
        }
    }
}
