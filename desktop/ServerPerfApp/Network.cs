using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>The Network tab: every interface, which programs and VMs are talking, and to whom.
    /// Fed by "serverstat.py --network --stream" while the tab is open; nothing runs when it's closed.</summary>
    partial class MainWindow
    {
        ScrollViewer netPage;
        StatStream netStream;
        Dictionary<string, object> netLast;
        readonly StackPanel netTop = new StackPanel();
        readonly StackPanel netBody = new StackPanel();
        readonly TextBox netFilter = new TextBox { MinWidth = 260, Margin = new Thickness(0, 0, 10, 0), Padding = new Thickness(6, 3, 6, 4), VerticalContentAlignment = VerticalAlignment.Center };
        readonly TextBlock netStatus = Text("", 13, Theme.Dim);
        readonly List<Button> netShowButtons = new List<Button>();
        string netShow = "all";
        string netNotesShown;

        /// <summary>False for interfaces the server leaves out of its total (bridges, VM taps):
        /// their traffic also crosses the physical card, so adding them counts it twice.</summary>
        static bool Counted(object x)
        {
            var c = Json.Get(x, "counted");
            return !(c is bool) || (bool)c;
        }

        UIElement BuildNetworkPage()
        {
            var stack = new StackPanel { Margin = new Thickness(14, 0, 14, 14) };
            var bar = new WrapPanel { Margin = new Thickness(7, 4, 7, 6) };
            netFilter.ToolTip = "Show only connections whose address, name, program or port contains this";
            netFilter.TextChanged += (s, e) => { if (netLast != null) RenderNetwork(netLast); };
            var hint = Text("Filter", 13, Theme.Dim);
            hint.Margin = new Thickness(0, 0, 8, 0);
            bar.Children.Add(hint);
            bar.Children.Add(netFilter);
            foreach (var k in new[] { "all", "in", "out", "internet" })
            {
                var b = new Button
                {
                    Content = k == "all" ? "All" : k == "in" ? "Incoming" : k == "out" ? "Outgoing" : "Internet only",
                    MinWidth = 70, Margin = new Thickness(0, 0, 6, 0), Tag = k == netShow ? "on" : null,
                };
                string kk = k;
                b.Click += (s, e) =>
                {
                    netShow = kk;
                    foreach (var o in netShowButtons) o.Tag = o == b ? "on" : null;
                    if (netLast != null) RenderNetwork(netLast);
                };
                netShowButtons.Add(b);
                bar.Children.Add(b);
            }
            netStatus.Margin = new Thickness(12, 0, 0, 0);
            bar.Children.Add(netStatus);
            stack.Children.Add(bar);
            stack.Children.Add(netTop);
            stack.Children.Add(netBody);
            netPage = Scroll(stack);
            netPage.Visibility = Visibility.Collapsed;
            return netPage;
        }

        void StartNetwork()
        {
            if (netStream != null || string.IsNullOrEmpty(server)) return;
            string srv = server;
            netStatus.Text = "Connecting to " + srv + " ...";
            netStream = new StatStream(srv, 3, "--network");
            netStream.Line += line => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (srv != server || netStream == null) return;
                Dictionary<string, object> d;
                try { d = Json.Parse(line); } catch (Exception) { return; }
                if (d == null) return;
                netLast = d;
                netStatus.Text = "Live, every 3 s  ·  updated " + Fmt.Local(Json.Num(d, "time") ?? 0).ToString(Fmt.Tf("HH:mm:ss"));
                if (HoldRender()) return;
                RenderNetwork(d);
            }));
            netStream.Status += msg => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (srv != server || netStream == null) return;
                if (msg.Contains("unrecognized arguments"))
                {
                    netStatus.Text = "";
                    netBody.Children.Clear();
                    netTop.Children.Clear();
                    netNotesShown = null;
                    netTop.Children.Add(Pill(Theme.Yellow, "The server script is too old for the Network tab",
                        "Update it in PowerShell with:  " + string.Format(ServerUpdateCmd, srv)));
                    StopNetwork();
                    return;
                }
                netStatus.Text = msg;
            }));
            netStream.Start();
        }

        void StopNetwork()
        {
            if (netStream == null) return;
            netStream.Stop();
            netStream = null;
        }

        static string RateOrDash(object x, string key)
        {
            double? v = Json.Num(x, key);
            return v == null ? "–" : Fmt.Rate(v);
        }

        static string WhereLabel(string where)
        {
            switch (where)
            {
                case "internet": return "internet";
                case "lan": return "home network";
                case "instance": return "VM/container";
                case "server": return "this server";
                default: return "";
            }
        }

        static string Peer(object x)
        {
            string inst = Json.Str(x, "instance"), name = Json.Str(x, "name"), ip = Json.Str(x, "remote");
            if (!string.IsNullOrEmpty(inst) && Json.Str(x, "inside") == null) return inst + "  (" + ip + ")";
            if (!string.IsNullOrEmpty(name)) return name + "  (" + ip + ")";
            return ip;
        }

        /// <summary>A simple table: a header row, then rows of cells. Column 1 (the "who") stretches.</summary>
        static Grid Table(string[] heads, int stretch, IEnumerable<UIElement[]> rows, bool[] right = null)
        {
            var g = new Grid();
            for (int i = 0; i < heads.Length; i++)
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = i == stretch ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            int r = 0;
            Action<UIElement[]> add = cells =>
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (int i = 0; i < cells.Length && i < heads.Length; i++)
                {
                    var c = cells[i];
                    if (c == null) continue;
                    var fe = c as FrameworkElement;
                    if (fe != null)
                    {
                        fe.Margin = new Thickness(0, 3, 14, 3);
                        if (right != null && i < right.Length && right[i]) fe.HorizontalAlignment = HorizontalAlignment.Right;
                    }
                    Grid.SetRow(c, r);
                    Grid.SetColumn(c, i);
                    g.Children.Add(c);
                }
                r++;
            };
            add(heads.Select(h => (UIElement)Text(h, 12, Theme.Dim)).ToArray());
            foreach (var row in rows) add(row);
            return g;
        }

        static TextBlock Cell(string s, Brush b = null, double size = 13)
        {
            return Text(s ?? "", size, b ?? Theme.Text);
        }

        bool NetMatch(object x)
        {
            string f = (netFilter.Text ?? "").Trim().ToLowerInvariant();
            if (f.Length == 0) return true;
            foreach (var k in new[] { "remote", "name", "instance", "inside", "process", "rport", "lport", "note", "user" })
            {
                var v = Json.Get(x, k);
                if (v != null && Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture).ToLowerInvariant().Contains(f)) return true;
            }
            return false;
        }

        void RenderNetwork(Dictionary<string, object> d)
        {
            string srv = server;
            bool root = Json.Get(d, "root") is bool && (bool)Json.Get(d, "root");

            // Notes and fixes, only rebuilt when they change (so their buttons keep working).
            var notes = Json.Arr(d, "notes").Select(n => n as string).Where(n => n != null).ToList();
            string ct = Json.Str(d, "conntrack");
            string key = string.Join(",", notes) + "|" + ct;
            if (key != netNotesShown)
            {
                netNotesShown = key;
                netTop.Children.Clear();
                foreach (var n in notes)
                {
                    if (n == "no_helper" || n == "helper_denied" || n == "helper_old")
                        netTop.Children.Add(Pill(Theme.Yellow, "Programs run by other users (and VM traffic) are hidden",
                            "Set up server controls with:  " + string.Format(ServerUpdateCmd, srv)));
                }
                if (notes.Contains("no_conntrack_tool") || ct == "no_conntrack")
                {
                    var row = new WrapPanel();
                    row.Children.Add(Pill(Theme.Accent, "VM and container connections need conntrack", "It reads the kernel's connection list."));
                    var b = SmallButton("Install conntrack", "Runs apt-get install conntrack on the server");
                    b.VerticalAlignment = VerticalAlignment.Center;
                    b.Click += async (s, e) =>
                    {
                        b.IsEnabled = false;
                        b.Content = "Installing ...";
                        try
                        {
                            var res = Json.Parse(await Ssh.RunLines(srv, AdminCmd + "install-tool conntrack", line => { }));
                            if (!IsOk(res)) Tell(Json.Str(res, "message") ?? "Install failed", "Install conntrack");
                        }
                        catch (Exception ex) { Tell(AdminError(ex.Message, srv), "Install conntrack"); }
                        netNotesShown = null;
                        StopNetwork();
                        if (netPage.Visibility == Visibility.Visible) StartNetwork();
                    };
                    row.Children.Add(b);
                    netTop.Children.Add(row);
                }
                if (ct == "acct_off")
                {
                    var row = new WrapPanel();
                    row.Children.Add(Pill(Theme.Accent, "VM and container speeds are off", "Linux doesn't count bytes per connection unless asked."));
                    var b = SmallButton("Turn on byte counting", "Sets net.netfilter.nf_conntrack_acct = 1 (kept across restarts)");
                    b.VerticalAlignment = VerticalAlignment.Center;
                    b.Click += async (s, e) =>
                    {
                        if (!Confirm("Count bytes for each tracked connection on " + srv + "?\n\nThis lets the Network tab show how fast each VM and container connection is. " +
                                     "It costs a little CPU per packet, applies to connections that start from now on, and is kept across restarts " +
                                     "(/etc/sysctl.d/90-serverperf-conntrack.conf).", "Byte counting", null, "Turn on")) return;
                        b.IsEnabled = false;
                        var res = await Admin(srv, "conntrack-acct on");
                        if (!IsOk(res)) { Tell(Json.Str(res, "message") ?? "Failed", "Byte counting"); b.IsEnabled = true; }
                        else b.Content = "On";
                    };
                    row.Children.Add(b);
                    netTop.Children.Add(row);
                }
            }

            netBody.Children.Clear();
            StackPanel body;

            // Interfaces
            var ifRows = Json.Arr(d, "interfaces").Select(i =>
            {
                bool counted = Counted(i);
                Brush tb = counted ? Theme.Text : Theme.Dim;
                string kind = Json.Str(i, "kind");
                string kindText = kind == "physical" ? "network card" : kind == "tap" ? "VM tap" : kind == "veth" ? "container link" : kind ?? "";
                string master = Json.Str(i, "master");
                double? speed = Json.Num(i, "speed_mbps");
                string link = (Json.Str(i, "state") ?? "?") + (speed != null ? "  " + (speed >= 1000 ? (speed / 1000).Value.ToString("0.#") + " Gb/s" : speed + " Mb/s") : "");
                return new UIElement[]
                {
                    Cell(Json.Str(i, "name") + (master != null ? "  in " + master : ""), tb),
                    Cell(kindText + (counted ? "  (in total)" : ""), counted ? Theme.B(Theme.Green) : Theme.Dim),
                    Cell(string.Join(", ", Json.Arr(i, "addresses").Select(a => a as string)), Theme.Dim),
                    Cell(link, Theme.Dim),
                    Cell(RateOrDash(i, "rx_bps"), counted ? Theme.B(Theme.Green) : Theme.Dim),
                    Cell(RateOrDash(i, "tx_bps"), counted ? Theme.B(Theme.Orange) : Theme.Dim),
                };
            }).ToList();
            var ifCard = TitledCard("Interfaces", null, Theme.Green, out body,
                "The server's total counts only the ones marked \"in total\": VM traffic also crosses the bridge and tap, so adding those would count it twice.");
            body.Children.Add(Table(new[] { "Name", "Kind", "Address", "Link", "Down", "Up" }, 2, ifRows, new[] { false, false, false, false, true, true }));
            netBody.Children.Add(ifCard);

            // By program + listening, side by side
            var two = new Grid();
            two.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            two.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var progs = Json.Arr(d, "programs").Take(12).Select(g =>
            {
                string p = Json.Str(g, "process");
                if (p == "?") p = "unknown (another user's program)";
                return new UIElement[]
                {
                    Cell(p), Cell(Fmt.Num(Json.Num(g, "connections"), "0"), Theme.Dim),
                    Cell(RateOrDash(g, "rx_bps"), Theme.B(Theme.Green)), Cell(RateOrDash(g, "tx_bps"), Theme.B(Theme.Orange)),
                };
            }).ToList();
            var pc = TitledCard("By program", null, Theme.Green, out body, "Who is using the network right now");
            if (progs.Count == 0) body.Children.Add(Text("Nothing connected", 13, Theme.Dim));
            else body.Children.Add(Table(new[] { "Program", "Conns", "Down", "Up" }, 0, progs, new[] { false, true, true, true }));
            Grid.SetColumn(pc, 0);
            two.Children.Add(pc);
            var listen = Json.Arr(d, "listening");
            var lc = TitledCard("Listening", null, Theme.Green, out body, listen.Length + " ports open for incoming connections");
            var wrap = new WrapPanel();
            foreach (var l in listen)
            {
                string addr = Json.Str(l, "address");
                var t = Text(Fmt.Num(Json.Num(l, "port"), "0") + "/" + Json.Str(l, "proto") + "  " + (Json.Str(l, "process") ?? ""), 12, Theme.Text);
                wrap.Children.Add(new Border
                {
                    Child = t, BorderBrush = Theme.CardEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(8, 2, 8, 3), Margin = new Thickness(0, 0, 6, 6),
                    ToolTip = (addr == "*" ? "all addresses" : addr) + (Json.Str(l, "user") != null ? "  ·  " + Json.Str(l, "user") : ""),
                });
            }
            body.Children.Add(wrap);
            Grid.SetColumn(lc, 1);
            two.Children.Add(lc);
            netBody.Children.Add(two);

            // Connections
            var conns = Json.Arr(d, "connections").Where(NetMatch);
            if (netShow == "in") conns = conns.Where(x => Json.Str(x, "direction") == "in");
            if (netShow == "out") conns = conns.Where(x => Json.Str(x, "direction") == "out");
            if (netShow == "internet") conns = conns.Where(x => Json.Str(x, "where") == "internet");
            var shown = conns.Take(150).ToList();
            var crow = shown.Select(x =>
            {
                bool inb = Json.Str(x, "direction") == "in";
                string where = Json.Str(x, "where");
                string note = Json.Str(x, "note");
                var who = new TextBlock { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = Json.Str(x, "local") + ":" + Json.Str(x, "lport") + "  <->  " + Json.Str(x, "remote") + ":" + Json.Str(x, "rport") + "  " + Json.Str(x, "state") };
                who.Inlines.Add(new System.Windows.Documents.Run(Peer(x)) { Foreground = where == "internet" ? Theme.Text : Theme.Title });
                string wl = WhereLabel(where);
                if (wl.Length > 0) who.Inlines.Add(new System.Windows.Documents.Run("   " + wl) { Foreground = where == "internet" ? Theme.B(Theme.Accent) : Theme.Dim, FontSize = 12 });
                if (note != null) who.Inlines.Add(new System.Windows.Documents.Run("   " + note) { Foreground = Theme.B(Theme.Yellow), FontSize = 12 });
                string proc = Json.Str(x, "process") ?? (root ? "kernel" : "–");
                if (Json.Str(x, "user") != null) proc += "  (" + Json.Str(x, "user") + ")";
                double? rxb = Json.Num(x, "rx_bytes"), txb = Json.Num(x, "tx_bytes");
                return new UIElement[]
                {
                    Cell(inb ? "in" : "out", Theme.Dim),
                    who,
                    Cell(Fmt.Num(Json.Num(x, inb ? "lport" : "rport"), "0") + " " + Json.Str(x, "proto"), Theme.Dim),
                    Cell(proc),
                    Cell(RateOrDash(x, "rx_bps"), Theme.B(Theme.Green)),
                    Cell(RateOrDash(x, "tx_bps"), Theme.B(Theme.Orange)),
                    Cell(rxb != null ? Fmt.Bytes(rxb) + " / " + Fmt.Bytes(txb) : "", Theme.Dim),
                };
            }).ToList();
            int tw = (int)(Json.Num(d, "time_wait") ?? 0), lo = (int)(Json.Num(d, "loopback") ?? 0);
            var cc = TitledCard("Connections", null, Theme.Green, out body,
                Fmt.Num(Json.Num(d, "connections_total"), "0") + " open" + (tw > 0 ? "  ·  " + tw + " closing" : "") +
                (lo > 0 ? "  ·  " + lo + " inside the server not shown" : "") + "  ·  in = something connected to the server, out = the server connected out");
            if (crow.Count == 0) body.Children.Add(Text("None", 13, Theme.Dim));
            else body.Children.Add(Table(new[] { "", "Other end", "Port", "Program", "Down", "Up", "Total down / up" }, 1, crow,
                new[] { false, false, true, false, true, true, true }));
            netBody.Children.Add(cc);

            // VMs and containers (forwarded through the server)
            var fw = Json.Get(d, "forwarded") as object[];
            if (fw != null && (fw.Length > 0 || root))
            {
                var frows = fw.Where(NetMatch).Take(150).Select(x => new UIElement[]
                {
                    Cell(Json.Str(x, "direction") == "in" ? "in" : "out", Theme.Dim),
                    Cell(Json.Str(x, "instance") ?? Json.Str(x, "inside"), Theme.Text),
                    Cell(Peer(x) + "   " + WhereLabel(Json.Str(x, "where")), Json.Str(x, "where") == "internet" ? Theme.Text : Theme.Title),
                    Cell(Fmt.Num(Json.Num(x, "rport"), "0") + " " + Json.Str(x, "proto"), Theme.Dim),
                    Cell(RateOrDash(x, "rx_bps"), Theme.B(Theme.Green)),
                    Cell(RateOrDash(x, "tx_bps"), Theme.B(Theme.Orange)),
                }).ToList();
                var vc = TitledCard("VMs and containers", null, Theme.Green, out body,
                    Fmt.Num(Json.Num(d, "forwarded_total"), "0") + " connections passing through this server");
                if (frows.Count == 0) body.Children.Add(Text("None", 13, Theme.Dim));
                else body.Children.Add(Table(new[] { "", "Instance", "Other end", "Port", "Down", "Up" }, 2, frows,
                    new[] { false, false, false, true, true, true }));
                netBody.Children.Add(vc);
            }
        }
    }
}
