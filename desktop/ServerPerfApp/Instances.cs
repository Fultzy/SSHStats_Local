using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ServerPerf
{
    /// <summary>The Instances tab: Incus containers and VMs, and Docker containers.</summary>
    partial class MainWindow
    {
        ScrollViewer instPage;
        readonly FlowPanel instTop = new FlowPanel { MinColumn = 420, MaxColumns = 2 };
        readonly FlowPanel instCards = new FlowPanel { MinColumn = 330, MaxColumns = 4 };
        readonly FlowPanel instStopped = new FlowPanel { MinColumn = 330, MaxColumns = 4 };
        readonly TextBlock instStoppedHead = Text("", 18, Theme.Title, FontWeights.SemiBold);
        readonly FlowPanel instHistory = new FlowPanel { MinColumn = 520, MaxColumns = 2 };
        readonly WrapPanel instRangeBar = new WrapPanel { Margin = new Thickness(7, 14, 7, 0) };
        readonly TextBlock instHistoryStatus = Text("", 13, Theme.Dim);
        string instSpan = "24h";
        DateTime instHistoryAt = DateTime.MinValue;

        UIElement BuildInstancesPage()
        {
            var stack = new StackPanel { Margin = new Thickness(14, 0, 14, 14) };
            stack.Children.Add(instTop);
            stack.Children.Add(instCards);
            instStoppedHead.Margin = new Thickness(7, 14, 7, 6);
            instStoppedHead.Visibility = Visibility.Collapsed;
            stack.Children.Add(instStoppedHead);
            stack.Children.Add(instStopped);

            var head = new DockPanel { LastChildFill = false };
            var ht = Text("History", 18, Theme.Title, FontWeights.SemiBold);
            ht.Margin = new Thickness(0, 0, 16, 6);
            DockPanel.SetDock(ht, Dock.Left);
            head.Children.Add(ht);
            foreach (var span in new[] { "1h", "6h", "24h", "7d", "30d" })
            {
                var b = new Button { Content = span, MinWidth = 54, Margin = new Thickness(0, 0, 6, 6), Tag = span == instSpan ? "on" : null };
                string sp = span;
                b.Click += (s, e) => LoadInstanceHistory(sp);
                head.Children.Add(b);
            }
            instRangeBar.Children.Add(head);
            instHistoryStatus.Margin = new Thickness(7, 0, 7, 0);
            stack.Children.Add(instRangeBar);
            stack.Children.Add(instHistoryStatus);
            stack.Children.Add(instHistory);
            instPage = Scroll(stack);
            instPage.Visibility = Visibility.Collapsed;
            return instPage;
        }

        static string InstKind(string type)
        {
            return type == "vm" ? "VM" : type == "docker" ? "Docker" : type == "podman" ? "Podman" : "Container";
        }

        static Color KindColor(string type)
        {
            return type == "vm" ? Theme.Purple : type == "docker" ? Theme.Accent : type == "podman" ? Theme.Pink : Theme.Teal;
        }

        /// <summary>Remember each running instance's CPU for its little live chart.</summary>
        void PushInstances(Dictionary<string, object> d)
        {
            var list = Json.Arr(d, "instances");
            double total = 0;
            var seen = new HashSet<string>();
            foreach (var i in list)
            {
                string name = Json.Str(i, "name");
                seen.Add("i_cpu:" + name);
                double? c = Json.Num(i, "cpu_percent");
                Push("i_cpu:" + name, c);
                total += c ?? 0;
            }
            if (Json.Get(d, "instances") != null) Push("i_cpu_total", total);
            foreach (var k in live.Keys.Where(k => k.StartsWith("i_cpu:") && !seen.Contains(k)).ToList()) live.Remove(k);
        }

        static Border Badge(string text, Color c)
        {
            return new Border
            {
                Background = Theme.B(Color.FromArgb(0x2a, c.R, c.G, c.B)), BorderBrush = Theme.B(Color.FromArgb(0x80, c.R, c.G, c.B)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 1, 7, 2),
                Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = Text(text, 11, Theme.B(c), FontWeights.SemiBold),
            };
        }

        void RenderInstances(Dictionary<string, object> d)
        {
            instTop.Children.Clear();
            instCards.Children.Clear();
            instStopped.Children.Clear();
            instStoppedHead.Visibility = Visibility.Collapsed;
            StackPanel body;

            if (Json.Get(d, "instances") == null && Json.Get(d, "instance_errors") == null)
            {
                var c = TitledCard("No VMs or containers reported", null, Theme.Green, out body);
                body.Children.Add(new TextBlock
                {
                    Text = "The server didn't report any Incus or Docker instances. If it has some, update the server script with this line in PowerShell, then reconnect:\n\n" +
                           "ssh -t " + server + " \"curl -fsSL https://raw.githubusercontent.com/Fultzy/SSHStats_Local/main/server/install.sh | bash\"",
                    TextWrapping = TextWrapping.Wrap, Foreground = Theme.Title, FontSize = 14,
                });
                var setup = SmallButton("Set up Incus, LXD, Docker or Podman...", "Pick a VM or container manager and install it on the server");
                setup.Tag = "on";
                setup.HorizontalAlignment = HorizontalAlignment.Left;
                setup.Margin = new Thickness(0, 12, 0, 0);
                setup.Click += (s, e) => ShowTools();
                body.Children.Add(setup);
                FlowPanel.SetWide(c, true);
                instTop.Children.Add(c);
                return;
            }

            var all = Json.Arr(d, "instances");
            var running = all.Where(i => Json.Str(i, "status") == "running").ToArray();
            var stopped = all.Where(i => Json.Str(i, "status") != "running").ToArray();
            double cpuSum = running.Sum(i => Json.Num(i, "cpu_percent") ?? 0);
            double memSum = running.Sum(i => Json.Num(i, "mem_used_bytes") ?? 0);
            double hostMem = Json.Num(Json.Obj(d, "memory"), "total_bytes") ?? 0;

            // ---- summary
            var sum = G(TitledCard("VMs and containers", running.Length + " running", running.Length > 0 ? Theme.Green : Theme.Yellow, out body,
                string.Join("  ·  ", new[] { "vm", "container", "docker", "podman" }
                    .Select(t => new { t, n = all.Count(i => Json.Str(i, "type") == t) })
                    .Where(x => x.n > 0).Select(x => x.n + " " + InstKind(x.t).ToLowerInvariant() + (x.n > 1 ? "s" : "")))));
            body.Children.Add(Live(80, 10, PctF, L("All instances", "i_cpu_total", Theme.Teal)));
            body.Children.Add(Caption("CPU used by all instances together, last 10 minutes"));
            body.Children.Add(Stats(
                S("CPU", Fmt.Pct(cpuSum), Theme.B(Theme.PctColor(cpuSum))),
                S("Memory", Fmt.Bytes(memSum) + (hostMem > 0 ? "  (" + Fmt.Num(memSum / hostMem * 100, "0") + "%)" : "")),
                S("Running", running.Length.ToString(), Theme.B(Theme.Green)),
                S("Stopped", stopped.Length.ToString(), stopped.Length > 0 ? Theme.Dim : null)));
            var newBtn = SmallButton("New VM or container", "Create an Incus container or VM, including an Ubuntu desktop VM");
            newBtn.HorizontalAlignment = HorizontalAlignment.Left;
            newBtn.Margin = new Thickness(0, 12, 0, 0);
            newBtn.Click += (s, e) => ShowNewInstance();
            body.Children.Add(newBtn);
            instTop.Children.Add(sum);

            // Busiest instances, as one bar list.
            var busy = TitledCard("Busiest right now", null, Theme.Green, out body, "CPU now, and memory as a share of the whole server's");
            if (running.Length == 0) body.Children.Add(Text("Nothing is running.", 14, Theme.Dim));
            foreach (var i in running.OrderByDescending(i => Json.Num(i, "cpu_percent") ?? 0).ThenByDescending(i => Json.Num(i, "mem_used_bytes") ?? 0).Take(6))
            {
                double? cp = Json.Num(i, "cpu_percent");
                var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
                var v = Text(Fmt.Pct(cp), 13, Theme.B(Theme.PctColor(cp ?? 0)), FontWeights.SemiBold);
                v.Width = 56; v.TextAlignment = TextAlignment.Right;
                DockPanel.SetDock(v, Dock.Right);
                var m = Text(Fmt.Bytes(Json.Num(i, "mem_used_bytes")), 12, Theme.Dim);
                m.Width = 64; m.TextAlignment = TextAlignment.Right;
                DockPanel.SetDock(m, Dock.Right);
                var n = Text(Json.Str(i, "name"), 14, Theme.Text);
                n.Width = 130;
                DockPanel.SetDock(n, Dock.Left);
                row.Children.Add(n);
                row.Children.Add(v);
                row.Children.Add(m);
                double? mu = Json.Num(i, "mem_used_bytes");
                var b = MakeBar(mu != null && hostMem > 0 ? mu / hostMem * 100 : null, 7, p => KindColor(Json.Str(i, "type")));
                b.ToolTip = Fmt.Bytes(mu) + " of the server's " + Fmt.Bytes(hostMem) + " memory";
                b.Margin = new Thickness(4, 0, 4, 0);
                row.Children.Add(b);
                body.Children.Add(row);
            }
            instTop.Children.Add(busy);

            foreach (var e in Json.Arr(d, "instance_errors"))
            {
                var p = Pill(Theme.Yellow, e as string ?? "", null);
                FlowPanel.SetWide(p, true);
                instTop.Children.Add(p);
            }

            MakeGrowable(sum);

            // ---- one card per instance; stopped ones get their own section below
            foreach (var i in running) instCards.Children.Add(InstanceCard(i));
            foreach (var i in stopped) instStopped.Children.Add(StoppedCard(i));
            if (stopped.Length > 0)
            {
                instStoppedHead.Text = "Stopped (" + stopped.Length + ")";
                instStoppedHead.Visibility = Visibility.Visible;
            }
        }

        /// <summary>
        /// One line on an instance card about its snapshots: how many, the automatic schedule and the
        /// newest one. Always one line (trimmed, full text in the tooltip) so the cards line up; click
        /// it to open Snapshots.
        /// </summary>
        UIElement SnapLine(object i)
        {
            string src = Json.Str(i, "source"), name = Json.Str(i, "name");
            if (src != "incus" && src != "lxd")
            {
                var none = Text("No snapshots for " + (src == "podman" ? "Podman" : "Docker") + " containers", 12, Theme.Dim);
                none.Margin = new Thickness(0, 6, 0, 0);
                return none;
            }
            string words = ScheduleWords(i);
            var all = SnapsOf(i);
            var last = all.FirstOrDefault();
            string ago = last == null || last.Created == null ? null : Fmt.Span(Math.Max(0, (DateTime.UtcNow - last.Created.Value).TotalSeconds)) + " ago";
            string count = all.Count == 0 ? "No snapshots" : all.Count == 1 ? "1 snapshot" : all.Count + " snapshots";
            var sc = Json.Obj(i, "snap_schedule");
            bool paused = Flag(sc, "paused");
            string when = words == null ? "none automatic" : paused ? "automatic paused" : LowerFirst(Json.Str(sc, "text") ?? Json.Str(sc, "schedule_raw"));
            string text = count + "  ·  " + when + (ago == null ? "" : "  ·  last " + ago);
            var t = Text(text, 12, words == null ? Theme.Dim : Theme.B(Theme.Teal));
            t.Margin = new Thickness(0, 6, 0, 0);
            t.Cursor = System.Windows.Input.Cursors.Hand;
            t.ToolTip = count + "\n" + (words == null ? "No automatic snapshots" : "Automatic: " + LowerFirst(words) + (paused ? " (paused while stopped)" : ""))
                + (last == null ? "" : "\nNewest: " + last.Name + " (" + last.Kind + "), " + SnapWhen(last))
                + "\n\nClick to take, restore or delete snapshots";
            t.MouseLeftButtonUp += (s, e) => ShowSnapshots(name, src);
            return t;
        }

        static string LowerFirst(string s)
        {
            return string.IsNullOrEmpty(s) ? s : char.ToLowerInvariant(s[0]) + s.Substring(1);
        }

        /// <summary>
        /// The line under the stats: the address on the left, and on the right a small tag when the
        /// numbers come from outside the VM (no agent) or from the Windows reporter. One line always.
        /// </summary>
        UIElement AddressLine(object i)
        {
            string name = Json.Str(i, "name"), ip = Json.Str(i, "ipv4");
            bool running = Json.Str(i, "status") == "running";
            bool noAgent = Json.Get(i, "agent") is bool && !(bool)Json.Get(i, "agent");
            bool reporter = Json.Get(i, "reporter") is bool && (bool)Json.Get(i, "reporter");
            bool winVm = Json.Str(i, "os") == "windows";
            // Fixed height: the same with or without the tag, so cards with and without one line up.
            var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0), Height = 20, LastChildFill = true };
            if (noAgent)
            {
                var tag = Badge(reporter ? "Windows reporter" : "No agent", reporter ? Theme.Teal : Theme.Yellow);
                tag.Margin = new Thickness(8, 0, 0, 0);
                tag.ToolTip = reporter
                    ? "The ServerPerf reporter inside Windows reports its own memory in use, process count and disk use. CPU is the time the "
                      + "VM's QEMU process uses on the server, so it compares fairly with the other instances."
                    : "No agent inside, so CPU and memory are as the server sees them: CPU is the time the VM's QEMU process uses on the "
                      + "server, and memory is how much of the server's RAM the VM holds (Windows often touches all of it).\n\nClick to install the agent.";
                if (!reporter && running)
                {
                    tag.Cursor = System.Windows.Input.Cursors.Hand;
                    tag.MouseLeftButtonUp += (s, e) => ShowAgentSetup(name, winVm);
                }
                DockPanel.SetDock(tag, Dock.Right);
                row.Children.Add(tag);
            }
            row.Children.Add(Text(string.IsNullOrEmpty(ip) ? "No address" : ip, 12, Theme.Dim));
            return row;
        }

        Border StoppedCard(object i)
        {
            string name = Json.Str(i, "name"), type = Json.Str(i, "type");
            string status = Json.Str(i, "status");
            if (string.IsNullOrEmpty(status)) status = "stopped";
            status = char.ToUpperInvariant(status[0]) + status.Substring(1);

            var body = new StackPanel();
            var info = new StackPanel { Opacity = 0.7 };
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var v = Text(status, 16, Theme.Dim, FontWeights.SemiBold);
            DockPanel.SetDock(v, Dock.Right);
            head.Children.Add(v);
            var titles = new StackPanel();
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = Theme.Dim, Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            var nt = Text(name, 16, Theme.Text, FontWeights.SemiBold);
            nt.TextTrimming = TextTrimming.CharacterEllipsis;
            nt.ToolTip = name;
            line.Children.Add(nt);
            titles.Children.Add(line);
            var sub = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            sub.Children.Add(Badge(InstKind(type), KindColor(type)));
            string img = Json.Str(i, "image");
            if (!string.IsNullOrEmpty(img)) sub.Children.Add(Text(img, 12, Theme.Dim));
            titles.Children.Add(sub);
            head.Children.Add(titles);
            info.Children.Add(head);

            // Same height as a running tile's chart, so the grid stays even.
            info.Children.Add(new Border
            {
                Height = 54,
                Background = new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)),
                CornerRadius = new CornerRadius(4),
                Child = new TextBlock
                {
                    Text = "Not running", Foreground = Theme.Dim, FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            });

            var lim = Json.Obj(i, "limits");
            string lc = Json.Str(lim, "cpu"), lm = Json.Str(lim, "memory"), ld = Json.Str(lim, "disk");
            int snaps = Json.Arr(i, "snapshots").Length;
            info.Children.Add(Stats(
                S("CPU", string.IsNullOrEmpty(lc) ? "No limit" : lc + (lc.All(char.IsDigit) ? (lc == "1" ? " core" : " cores") : "")),
                S("Memory", string.IsNullOrEmpty(lm) ? "No limit" : lm),
                S("Disk", string.IsNullOrEmpty(ld) ? "Default" : ld),
                S("Snapshots", snaps.ToString())));
            body.Children.Add(info);
            body.Children.Add(SnapLine(i));
            body.Children.Add(InstanceButtons(i));
            return Card(body, new Thickness(16, 12, 16, 14));
        }

        Border InstanceCard(object i)
        {
            string name = Json.Str(i, "name"), type = Json.Str(i, "type");
            double? cp = Json.Num(i, "cpu_percent");
            double? mu = Json.Num(i, "mem_used_bytes"), ml = Json.Num(i, "mem_limit_bytes");

            var body = new StackPanel();
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var v = Text(Fmt.Pct(cp), 20, Theme.B(Theme.PctColor(cp ?? 0)), FontWeights.SemiBold);
            DockPanel.SetDock(v, Dock.Right);
            head.Children.Add(v);
            var titles = new StackPanel();
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new Ellipse { Width = 9, Height = 9, Fill = Theme.B(Theme.Green), Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            var nameText = Text(name, 16, Theme.Text, FontWeights.SemiBold);
            nameText.ToolTip = name;
            line.Children.Add(nameText);
            titles.Children.Add(line);
            var sub = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            sub.Children.Add(Badge(InstKind(type), KindColor(type)));
            string img = Json.Str(i, "image");
            if (!string.IsNullOrEmpty(img)) sub.Children.Add(Text(img, 12, Theme.Dim));
            titles.Children.Add(sub);
            head.Children.Add(titles);
            body.Children.Add(head);

            var chart = Live(54, 5, PctF, L("CPU", "i_cpu:" + name, KindColor(type)));
            body.Children.Add(chart);

            // memory bar
            var mrow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var ml1 = Text("MEMORY", 11, Theme.Dim, FontWeights.SemiBold);
            ml1.Width = 64;
            DockPanel.SetDock(ml1, Dock.Left);
            mrow.Children.Add(ml1);
            var mv = Text(Fmt.Bytes(mu) + (ml > 0 ? " / " + Fmt.Bytes(ml) : ""), 13, Theme.Title);
            mv.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(mv, Dock.Right);
            mrow.Children.Add(mv);
            double? mp = ml > 0 && mu != null ? mu / ml * 100 : null;
            var mb = MakeBar(mp, 6);
            mrow.Children.Add(mb);
            body.Children.Add(mrow);

            var cells = new List<Tuple<string, string, Brush>>
            {
                S("Down", Fmt.Rate(Json.Num(i, "rx_bps")), Theme.B(Theme.Green)),
                S("Up", Fmt.Rate(Json.Num(i, "tx_bps")), Theme.B(Theme.Orange)),
            };
            double? disk = Json.Num(i, "disk_used_bytes");
            if (disk != null) cells.Add(S("Disk", Fmt.Bytes(disk)));
            double? procs = Json.Num(i, "processes");
            if (procs != null) cells.Add(S("Procs", Fmt.Num(procs, "0")));
            body.Children.Add(Stats(cells.ToArray()));

            body.Children.Add(AddressLine(i));
            body.Children.Add(SnapLine(i));
            body.Children.Add(InstanceButtons(i));
            return Card(body, new Thickness(16, 12, 16, 14));
        }

        // ------------------------------------------------------------ instance history
        async void LoadInstanceHistory(string span)
        {
            instSpan = span;
            foreach (var b in ((DockPanel)instRangeBar.Children[0]).Children.OfType<Button>()) b.Tag = (string)b.Content == span ? "on" : null;
            if (string.IsNullOrEmpty(server)) return;
            instHistoryAt = DateTime.Now;
            instHistoryStatus.Text = "Loading the last " + span + " ...";
            int points = Math.Max(60, Math.Min(500, (int)(ActualWidth / Math.Max(1, instHistory.Columns) - 120)));
            Dictionary<string, object> h;
            try
            {
                string json = await Ssh.RunJson(server, string.Format("{0} {1} --history {2} --points {3} --keys inst_cpu,inst_mem,inst_running",
                    Config.Python, Config.RemoteScript, span, points));
                h = Json.Parse(json);
            }
            catch (Exception e)
            {
                if (span == instSpan) instHistoryStatus.Text = "Could not load history: " + e.Message;
                return;
            }
            if (span != instSpan) return;
            instHistory.Children.Clear();
            if (h == null || Json.Str(h, "error") != null)
            {
                instHistoryStatus.Text = "No history yet: the recorder isn't running on the server (see the History tab).";
                return;
            }
            var series = Json.Obj(h, "series") ?? new Dictionary<string, object>();
            var stats = Json.Obj(h, "stats") ?? new Dictionary<string, object>();
            var times = Json.Arr(h, "times").Select(x => Json.ToNum(x) ?? 0).ToArray();
            int first = times.Length;
            foreach (var key in series.Keys)
            {
                var arr = Json.Arr(series, key);
                for (int k = 0; k < arr.Length && k < first; k++)
                    if (Json.ToNum(arr[k]) != null) { first = k; break; }
            }
            if (first >= times.Length - 1)
            {
                instHistoryStatus.Text = "Nothing recorded for VMs or containers yet. The recorder picks them up after the server script is updated.";
                return;
            }
            first = Math.Max(0, first - 1);
            times = times.Skip(first).ToArray();
            double spanSec = times.Length > 1 ? times[times.Length - 1] - times[0] : 0;
            string tf = spanSec <= 900 ? "HH:mm:ss" : spanSec <= 86400 ? "HH:mm" : spanSec <= 8 * 86400 ? "ddd HH:mm" : "MMM d";
            instHistoryStatus.Text = "Last " + span + ", one point every " + Fmt.Span(Json.Num(h, "step") ?? 0) + ". Busiest 8 shown; hover a chart for values.";
            Func<string, double[]> vals = k => Json.Arr(series, k).Skip(first).Select(x => Json.ToNum(x) ?? double.NaN).ToArray();

            Action<string, string, string, Func<double, string>, double> card = (title, prefix, note, f, minRange) =>
            {
                var keys = series.Keys.Where(k => k.StartsWith(prefix)).OrderByDescending(k => Json.Num(Json.Get(stats, k), "avg") ?? 0).Take(8).ToList();
                if (keys.Count == 0) return;
                StackPanel body;
                var c = TitledCard(title, null, Theme.Green, out body, note);
                var chart = new Chart(130) { Min = 0, Max = 0, Axes = true, Times = times, TimeFormat = tf, Format = f, MinRange = minRange };
                var list = keys.Select((k, n) => new Series(k.Substring(prefix.Length), vals(k), Theme.Palette[n % Theme.Palette.Length])).ToArray();
                chart.Set(list);
                body.Children.Add(chart);
                var lg = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
                for (int n = 0; n < keys.Count; n++)
                {
                    double? avg = Json.Num(Json.Get(stats, keys[n]), "avg"), max = Json.Num(Json.Get(stats, keys[n]), "max");
                    var dot = Dot(Theme.Palette[n % Theme.Palette.Length], keys[n].Substring(prefix.Length));
                    ((FrameworkElement)dot).ToolTip = "avg " + (avg == null ? "?" : f(avg.Value)) + ",  max " + (max == null ? "?" : f(max.Value));
                    lg.Children.Add(dot);
                }
                body.Children.Add(lg);
                instHistory.Children.Add(c);
            };
            card("CPU", "inst_cpu:", "Share of the whole server, per instance", PctF, 5);
            card("Memory", "inst_mem:", "Memory in use, per instance", v => Fmt.Bytes(v), 1048576 * 256);
        }
    }
}
