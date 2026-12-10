using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>
    /// The Settings window of one container or VM: start with the server and in what order, CPU and
    /// memory, the root disk, network adapters, extra drives, USB / PCI / GPU passthrough, Secure Boot,
    /// TPM and delete protection. Reads with serverstat.py --instance-config, writes with
    /// --instance-apply (JSON on stdin). The server works out what changed; the app shows that list
    /// (a dry run) before saving. Docker and Podman get a smaller window (restart policy, CPUs, memory).
    /// </summary>
    partial class MainWindow
    {
        readonly Dictionary<string, Window> settingsWindows = new Dictionary<string, Window>();

        static readonly Regex SizeRe = new Regex(@"^\d{1,7}(\.\d{1,3})?(B|kB|MB|GB|TB|KiB|MiB|GiB|TiB)$");
        static readonly Regex DiskRateRe = new Regex(@"^\d{1,7}(\.\d{1,3})?(kB|MB|GB|KiB|MiB|GiB|iops)$");
        static readonly Regex NetRateRe = new Regex(@"^\d{1,7}(\.\d{1,3})?(bit|kbit|Mbit|Gbit)$");
        static readonly Regex CpuRe = new Regex(@"^(\d{1,3}|\d{1,3}(-\d{1,3})?(,\d{1,3}(-\d{1,3})?)*)$");
        static readonly Regex DevNameRe = new Regex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$");
        static readonly Regex MacRe = new Regex(@"^([0-9a-f]{2}:){5}[0-9a-f]{2}$");
        static readonly Regex FixedIpRe = new Regex(@"^(25[0-5]|2[0-4]\d|1?\d?\d)(\.(25[0-5]|2[0-4]\d|1?\d?\d)){3}$");
        static readonly Regex FolderRe = new Regex(@"^/[^\0\n\r]{0,1000}$");
        static readonly Regex VolNameRe = new Regex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$");

        // PCI devices the server itself needs (disks, bridges, the iDRAC/BMC display): never offered for passthrough.
        static readonly HashSet<string> HostDrivers = new HashSet<string> { "megaraid_sas", "mpt3sas", "ahci", "ata_piix", "isci", "pcieport",
            "xhci_hcd", "ehci-pci", "lpc_ich", "i801_smbus", "shpchp", "nvme", "mgag200", "ast" };

        void ShowInstanceSettings(object i)
        {
            string name = Json.Str(i, "name"), source = Json.Str(i, "source") ?? "incus";
            if (!SafeName.IsMatch(name ?? "") || !KnownSources.Contains(source)) return;
            Window open;
            if (settingsWindows.TryGetValue(source + ":" + name, out open)) { open.Activate(); return; }
            string srv = server;
            bool docker = source == "docker" || source == "podman";
            var win = ToolWindow(name + " settings on " + srv, docker ? 560 : 780, docker ? 420 : 860);
            settingsWindows[source + ":" + name] = win;
            win.Closed += (s, e) => settingsWindows.Remove(source + ":" + name);
            var status = Text("Loading settings ...", 13, Theme.Dim);
            status.Margin = new Thickness(18);
            win.Content = status;
            Action load = null;
            load = async () =>
            {
                Dictionary<string, object> cfg;
                try
                {
                    cfg = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --instance-config {2} --source {3}",
                        Config.Python, Config.RemoteScript, name, source)));
                }
                catch (Exception ex)
                {
                    cfg = new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
                }
                if (!IsOk(cfg))
                {
                    string m = Json.Str(cfg, "message") ?? "no answer";
                    if (m.Contains("unrecognized arguments")) m = "The server script is too old for this. Update the server (Update button, or the server update command).";
                    var err = Text(m, 13, Theme.B(Theme.Red));
                    err.TextWrapping = TextWrapping.Wrap;
                    err.Margin = new Thickness(18);
                    win.Content = err;
                    return;
                }
                win.Content = docker ? DockerSettingsContent(cfg, srv, win, load) : SettingsContent(cfg, srv, win, i, load);
            };
            win.Show();
            load();
        }

        // ------------------------------------------------------------ small builders

        static StackPanel SettingsSection(string title, string note = null)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 18, 0, 0) };
            sp.Children.Add(Text(title.ToUpperInvariant(), 11, Theme.Dim, FontWeights.SemiBold));
            if (note != null)
            {
                var t = Text(note, 12.5, Theme.Dim);
                t.TextWrapping = TextWrapping.Wrap;
                t.Margin = new Thickness(0, 3, 0, 2);
                sp.Children.Add(t);
            }
            return sp;
        }

        /// <summary>A two-column grid of label + control (+ dim hint to the right).</summary>
        class FormGrid
        {
            public readonly Grid Grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            public FormGrid(double labelWidth = 170)
            {
                Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
                Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            public FrameworkElement Row(string label, FrameworkElement ctl, string hint = null, string tip = null)
            {
                int r = Grid.RowDefinitions.Count;
                Grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var t = Text(label, 13, Theme.Title);
                t.VerticalAlignment = VerticalAlignment.Center;
                FrameworkElement cell = ctl;
                if (hint != null)
                {
                    var h = Text(hint, 12, Theme.Dim);
                    h.Margin = new Thickness(10, 0, 0, 0);
                    h.TextWrapping = TextWrapping.Wrap;
                    h.TextTrimming = TextTrimming.None;
                    var dp = new DockPanel();
                    DockPanel.SetDock(ctl, Dock.Left);
                    dp.Children.Add(ctl);
                    dp.Children.Add(h);
                    cell = dp;
                }
                if (tip != null) { t.ToolTip = tip; ctl.ToolTip = tip; }
                cell.Margin = new Thickness(0, 3, 0, 3);
                Grid.SetRow(t, r);
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, 1);
                Grid.Children.Add(t);
                Grid.Children.Add(cell);
                return cell;
            }
        }

        static TextBox SBox(string text, double width)
        {
            return new TextBox { Text = text ?? "", Width = width, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        }

        static CheckBox SCheck(string text, bool on, string tip = null)
        {
            return new CheckBox { Content = text, IsChecked = on, Foreground = Theme.Text, ToolTip = tip, Margin = new Thickness(0, 4, 0, 4) };
        }

        static string IntText(object v)
        {
            var n = Json.ToNum(v);
            return n == null ? "" : ((long)n.Value).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>"8" -> "8GiB" (plain numbers are GiB); otherwise as typed, without spaces.</summary>
        static string SizeText(string s, string unit)
        {
            s = (s ?? "").Replace(" ", "");
            double d;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return s + unit;
            return s;
        }

        /// <summary>"100MB" -> "100", "1Gbit" -> "1000" for showing rates in the plain unit; other text as is.</summary>
        static string RateShown(string v, string unit)
        {
            if (string.IsNullOrEmpty(v)) return "";
            if (v.EndsWith(unit) && !v.EndsWith("i" + unit)) return v.Substring(0, v.Length - unit.Length);
            return v;
        }

        // ------------------------------------------------------------ Incus / LXD window

        /// <summary>One network adapter row: its controls and how to read them back.</summary>
        class NicRow
        {
            public string Name, Kind, Target, Mac;
            public bool FromProfile, Other;
            public ComboBox Net;
            public TextBox Ip, Hw, Down, Up;
            public List<Tuple<string, string>> Targets;   // (kind, target) per Net item
            public Border View;
        }

        class DiskRow
        {
            public string Name;
            public bool FromProfile;
            public ComboBox Kind, Volume, Pool;
            public TextBox Folder, NewName, NewSize, Inside;
            public CheckBox ReadOnly;
            public List<Tuple<string, string>> Volumes;   // (pool, name)
            public Border View;
        }

        FrameworkElement SettingsContent(Dictionary<string, object> cfg, string srv, Window win, object inst, Action reload)
        {
            string name = Json.Str(cfg, "name"), source = Json.Str(cfg, "source") ?? "incus";
            bool vm = Json.Str(cfg, "type") == "vm";
            bool running = Json.Str(cfg, "status") == "running";
            var s = Json.Obj(cfg, "settings") ?? new Dictionary<string, object>();
            var ch = Json.Obj(cfg, "choices") ?? new Dictionary<string, object>();
            var sp = new StackPanel { Margin = new Thickness(18, 10, 18, 18) };

            var profiles = Json.Arr(cfg, "profiles").Select(p => p as string).Where(p => p != null).ToList();
            var head = Text((vm ? "Virtual machine" : "Container") + "  ·  " + (running ? "running" : Json.Str(cfg, "status") ?? "?")
                + (profiles.Count > 0 ? "  ·  profile" + (profiles.Count > 1 ? "s " : " ") + string.Join(", ", profiles) : ""), 13, Theme.Dim);
            sp.Children.Add(head);
            var fromProfile = Json.Arr(s, "from_profile").Select(x => x as string).Where(x => x != null).ToList();
            if (fromProfile.Count > 0)
            {
                var t = Text("Some values come from a profile (" + string.Join(", ", fromProfile) + "). Changing them here changes this "
                    + (vm ? "VM" : "container") + " only.", 12.5, Theme.Dim);
                t.TextWrapping = TextWrapping.Wrap;
                sp.Children.Add(t);
            }

            // ---- Startup
            var startup = SettingsSection("Start and stop with the server", "Used the next time the server starts or shuts down. "
                + "Incus's default starts it only if it was running when the server went down, which is why everything comes back after a restart.");
            var fs = new FormGrid();
            var autostart = new ComboBox { Width = 330, HorizontalAlignment = HorizontalAlignment.Left };
            autostart.Items.Add("If it was running before (Incus default)");
            autostart.Items.Add("Always start it");
            autostart.Items.Add("Don't start it");
            var autoKeys = new[] { "last", "always", "never" };
            autostart.SelectedIndex = Math.Max(0, Array.IndexOf(autoKeys, Json.Str(s, "autostart") ?? "last"));
            fs.Row("When the server starts", autostart);
            var prio = SBox(IntText(Json.Get(s, "autostart_priority")), 70);
            fs.Row("Start order", prio, "higher numbers start first; empty = 0");
            var delay = SBox(IntText(Json.Get(s, "autostart_delay")), 70);
            fs.Row("Wait after starting", delay, "seconds before the next one starts");
            var stopPrio = SBox(IntText(Json.Get(s, "stop_priority")), 70);
            fs.Row("Stop order", stopPrio, "higher numbers shut down first");
            var stopWait = SBox(IntText(Json.Get(s, "shutdown_timeout")), 70);
            fs.Row("Shutdown wait", stopWait, "seconds to shut down cleanly before it is forced off; empty = 30");
            startup.Children.Add(fs.Grid);
            sp.Children.Add(startup);

            // ---- CPU and memory
            var res = SettingsSection("CPU and memory", vm ? "A running VM takes more CPUs and memory right away; if it doesn't show them, restart it."
                : "Containers change right away.");
            var fr = new FormGrid();
            var cpu = SBox(Json.Str(s, "cpu"), 90);
            fr.Row("CPU cores", cpu, "a number like 4, or which cores like 0-3; empty = " + (vm ? "1 (Incus default for VMs)" : "all"));
            var mem = SBox(Json.Str(s, "memory"), 90);
            fr.Row("Memory", mem, "like 8GiB, 512MiB or 25% of the server; a plain number is GiB; empty = " + (vm ? "1GiB" : "no limit"));
            TextBox share = null, cpuPrio = null, procs = null;
            CheckBox swap = null;
            ComboBox enforce = null;
            if (!vm)
            {
                share = SBox(Json.Str(s, "cpu_allowance"), 90);
                fr.Row("CPU share", share, "like 50% (gives way when the server is busy); empty = no limit");
                cpuPrio = SBox(IntText(Json.Get(s, "cpu_priority")), 70);
                fr.Row("CPU priority", cpuPrio, "0 to 10; lower gives way to others when the CPU is busy; empty = 10");
                enforce = new ComboBox { Width = 330, HorizontalAlignment = HorizontalAlignment.Left };
                enforce.Items.Add("Hard: never more than the limit");
                enforce.Items.Add("Soft: more while the server has spare memory");
                enforce.SelectedIndex = Json.Str(s, "memory_enforce") == "soft" ? 1 : 0;
                fr.Row("Memory limit", enforce);
                swap = SCheck("Can use swap", !(Json.Get(s, "memory_swap") is bool) || (bool)Json.Get(s, "memory_swap"));
                fr.Row("Swap", swap);
                procs = SBox(IntText(Json.Get(s, "processes")), 90);
                fr.Row("Most processes", procs, "empty = no limit");
            }
            res.Children.Add(fr.Grid);
            sp.Children.Add(res);

            // ---- Root disk
            var root = Json.Obj(s, "root");
            TextBox rootSize = null, rootRead = null, rootWrite = null;
            string rootSize0 = Json.Str(root, "size") ?? "";
            if (root != null)
            {
                var disk = SettingsSection("Main disk", "On pool " + (Json.Str(root, "pool") ?? "?") + ". It can grow but not shrink."
                    + (vm ? " A VM sees the bigger disk after a restart, and the partition inside may need growing." : ""));
                var fd = new FormGrid();
                rootSize = SBox(rootSize0, 90);
                fd.Row("Size", rootSize, "like 60GiB; a plain number is GiB" + (rootSize0 == "" ? "; empty = the pool's default" : ""));
                rootRead = SBox(RateShown(Json.Str(root, "read"), "MB"), 90);
                fd.Row("Read speed limit", rootRead, "MB per second, or like 500iops; empty = no limit");
                rootWrite = SBox(RateShown(Json.Str(root, "write"), "MB"), 90);
                fd.Row("Write speed limit", rootWrite, "MB per second, or like 500iops; empty = no limit");
                disk.Children.Add(fd.Grid);
                sp.Children.Add(disk);
            }

            // ---- Network adapters
            var netChoices = new List<Tuple<string, string, string>>();   // kind, target, label
            foreach (var n in Json.Arr(ch, "networks"))
            {
                string nn = Json.Str(n, "name"), type = Json.Str(n, "type") ?? "";
                bool managed = Json.Get(n, "managed") is bool && (bool)Json.Get(n, "managed");
                if (nn == null || nn == "lo" || Regex.IsMatch(nn, @"^(veth|tap|docker|virbr|br-[0-9a-f]{12}$)")) continue;
                if (managed)
                    netChoices.Add(Tuple.Create("network", nn, nn + "  (Incus network" + (Json.Str(n, "ipv4") != "" && Json.Str(n, "ipv4") != null ? ", " + Json.Str(n, "ipv4") : "") + ")"));
                else if (type == "bridge")
                    netChoices.Add(Tuple.Create("bridge", nn, nn + "  (server bridge: on your home network)"));
                else if (type == "physical")
                    netChoices.Add(Tuple.Create("macvlan", nn, nn + "  (straight onto your network through this port)"));
            }
            foreach (var h in Json.Arr(ch, "host_nics"))
            {
                string hn = Json.Str(h, "name");
                if (hn != null && !netChoices.Any(c => c.Item2 == hn))
                    netChoices.Add(Tuple.Create("macvlan", hn, hn + "  (straight onto your network through this port" + (Json.Get(h, "link") is bool && !(bool)Json.Get(h, "link") ? ", no cable" : "") + ")"));
            }
            var subnets = Json.Arr(ch, "networks").Where(n => Json.Str(n, "name") != null).ToDictionary(n => Json.Str(n, "name"), n => Json.Str(n, "ipv4") ?? "");
            var net = SettingsSection("Network adapters", "\"Straight onto your network\" gives it its own address from your router, but the server itself "
                + "can't talk to it that way (a Linux limit). A server bridge has no such limit.");
            var nicList = new StackPanel();
            var nics = new List<NicRow>();
            Action<NicRow> addNicView = null;
            addNicView = row =>
            {
                var box = new StackPanel();
                var top = new DockPanel();
                var rm = SmallButton("Remove", row.FromProfile ? "Hide this profile adapter on this instance only" : "Take this adapter out");
                rm.Margin = new Thickness(0);
                DockPanel.SetDock(rm, Dock.Right);
                top.Children.Add(rm);
                top.Children.Add(Text(row.Name + (row.FromProfile ? "   from profile" : ""), 13, Theme.Title, FontWeights.SemiBold));
                box.Children.Add(top);
                var g = new FormGrid(150);
                if (row.Other)
                {
                    g.Row("Kind", Text(row.Target + " (kept as it is; change it with incus)", 13, Theme.Dim));
                }
                else
                {
                    row.Net = new ComboBox { Width = 420, HorizontalAlignment = HorizontalAlignment.Left };
                    row.Targets = new List<Tuple<string, string>>();
                    foreach (var c in netChoices) { row.Net.Items.Add(c.Item3); row.Targets.Add(Tuple.Create(c.Item1, c.Item2)); }
                    int at = row.Targets.FindIndex(t => t.Item1 == row.Kind && t.Item2 == row.Target);
                    if (at < 0 && !string.IsNullOrEmpty(row.Target))
                    {
                        row.Net.Items.Add(row.Target + "  (" + row.Kind + ")");
                        row.Targets.Add(Tuple.Create(row.Kind, row.Target));
                        at = row.Targets.Count - 1;
                    }
                    row.Net.SelectedIndex = Math.Max(0, at);
                    g.Row("Connect to", row.Net);
                    var ipHint = Text("", 12, Theme.Dim);
                    Action ipState = () =>
                    {
                        int k = row.Net.SelectedIndex;
                        bool managed = k >= 0 && k < row.Targets.Count && row.Targets[k].Item1 == "network";
                        row.Ip.IsEnabled = managed;
                        string sub;
                        ipHint.Text = managed ? "empty = handed out automatically" + (subnets.TryGetValue(row.Targets[k].Item2, out sub) && sub != "" ? "; inside " + sub : "")
                            : "set it inside the instance or on your router";
                    };
                    row.Ip = SBox(row.Ip == null ? "" : row.Ip.Text, 130);
                    var ipCell = new DockPanel();
                    DockPanel.SetDock(row.Ip, Dock.Left);
                    ipHint.Margin = new Thickness(10, 0, 0, 0);
                    ipCell.Children.Add(row.Ip);
                    ipCell.Children.Add(ipHint);
                    g.Row("Fixed IPv4 address", ipCell);
                    row.Net.SelectionChanged += (s2, e2) => ipState();
                    g.Row("MAC address", row.Hw, string.IsNullOrEmpty(row.Mac) ? "empty = automatic" : "empty = keep " + row.Mac);
                    g.Row("Download limit", row.Down, "Mbit per second into it; empty = no limit");
                    g.Row("Upload limit", row.Up, "Mbit per second out of it; empty = no limit");
                    ipState();
                }
                box.Children.Add(g.Grid);
                row.View = new Border { Child = box, BorderBrush = Theme.CardEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 6, 0, 0), Background = Theme.Card };
                rm.Click += (s2, e2) => { nics.Remove(row); nicList.Children.Remove(row.View); };
                nicList.Children.Add(row.View);
            };
            foreach (var n in Json.Arr(s, "nics"))
            {
                var row = new NicRow
                {
                    Name = Json.Str(n, "name"), Kind = Json.Str(n, "kind"), Target = Json.Str(n, "target"), Mac = Json.Str(n, "mac_now"),
                    FromProfile = Json.Get(n, "from_profile") is bool && (bool)Json.Get(n, "from_profile"),
                    Hw = SBox(Json.Str(n, "hwaddr"), 170), Down = SBox(RateShown(Json.Str(n, "ingress"), "Mbit"), 90),
                    Up = SBox(RateShown(Json.Str(n, "egress"), "Mbit"), 90), Ip = SBox(Json.Str(n, "ipv4"), 130),
                };
                row.Other = row.Kind == "other";
                nics.Add(row);
                addNicView(row);
            }
            net.Children.Add(nicList);
            var addNic = SmallButton("Add network adapter", "Another network card for it");
            addNic.HorizontalAlignment = HorizontalAlignment.Left;
            addNic.Margin = new Thickness(0, 8, 0, 0);
            addNic.IsEnabled = netChoices.Count > 0;
            addNic.Click += (s2, e2) =>
            {
                int k = 0;
                while (nics.Any(x => x.Name == "eth" + k)) k++;
                var first = netChoices.FirstOrDefault();
                var row = new NicRow { Name = "eth" + k, Kind = first.Item1, Target = first.Item2, Hw = SBox("", 170), Down = SBox("", 90), Up = SBox("", 90), Ip = SBox("", 130) };
                nics.Add(row);
                addNicView(row);
            };
            net.Children.Add(addNic);
            sp.Children.Add(net);

            // ---- Drives
            var volumes = Json.Arr(ch, "volumes").Select(v => Tuple.Create(Json.Str(v, "pool"), Json.Str(v, "name"), Json.Str(v, "size") ?? "",
                Json.Arr(v, "used_by").Length)).Where(v => v.Item1 != null && v.Item2 != null).ToList();
            var pools = Json.Arr(ch, "pools").Select(p => p as string).Where(p => p != null).ToList();
            var drives = SettingsSection("Extra drives", "A storage volume is a disk kept by Incus that can move between instances. "
                + "A server folder shares a folder of the server" + (vm ? " (the VM needs virtiofs support, which current Linux and the Windows virtio drivers have)." : "."));
            var diskList = new StackPanel();
            var disks = new List<DiskRow>();
            var kinds = new[] { "volume", "path", "new-volume" };
            Action<DiskRow, Dictionary<string, object>> addDiskView = null;
            addDiskView = (row, d) =>
            {
                var box = new StackPanel();
                var top = new DockPanel();
                var rm = SmallButton("Remove", "Take this drive out (nothing on it is deleted)");
                rm.Margin = new Thickness(0);
                DockPanel.SetDock(rm, Dock.Right);
                top.Children.Add(rm);
                top.Children.Add(Text(row.Name + (row.FromProfile ? "   from profile" : ""), 13, Theme.Title, FontWeights.SemiBold));
                box.Children.Add(top);
                var g = new FormGrid(150);
                row.Kind = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
                row.Kind.Items.Add("Storage volume");
                row.Kind.Items.Add("Server folder");
                row.Kind.Items.Add("New storage volume");
                g.Row("Kind", row.Kind);
                row.Volume = new ComboBox { Width = 330, HorizontalAlignment = HorizontalAlignment.Left };
                row.Volumes = new List<Tuple<string, string>>();
                string curPool = Json.Str(d, "pool"), curSrc = Json.Str(d, "source");
                foreach (var v in volumes)
                {
                    bool mine = v.Item1 == curPool && v.Item2 == curSrc;
                    row.Volume.Items.Add(v.Item1 + " / " + v.Item2 + (v.Item3 != "" ? "  (" + v.Item3 + ")" : "") + (!mine && v.Item4 > 0 ? "  in use elsewhere" : ""));
                    row.Volumes.Add(Tuple.Create(v.Item1, v.Item2));
                }
                int vi = row.Volumes.FindIndex(v => v.Item1 == curPool && v.Item2 == curSrc);
                if (vi < 0 && Json.Str(d, "kind") == "volume" && curSrc != null)
                {
                    row.Volume.Items.Add(curPool + " / " + curSrc);
                    row.Volumes.Add(Tuple.Create(curPool, curSrc));
                    vi = row.Volumes.Count - 1;
                }
                row.Volume.SelectedIndex = Math.Max(0, vi);
                var volCell = g.Row("Volume", row.Volume);
                row.Folder = SBox(Json.Str(d, "kind") == "path" ? curSrc : "", 330);
                var folderCell = g.Row("Server folder", row.Folder, "like /mnt/scratch/shared");
                row.Pool = new ComboBox { Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
                foreach (var p in pools) row.Pool.Items.Add(p);
                row.Pool.SelectedIndex = Math.Max(0, Math.Max(pools.IndexOf("fast"), 0));
                var poolCell = g.Row("Pool", row.Pool);
                row.NewName = SBox(row.Name + "-" + "data", 200);
                var nameCell = g.Row("Volume name", row.NewName);
                row.NewSize = SBox("100", 90);
                var sizeCell = g.Row("Size", row.NewSize, "GiB, or like 500MiB");
                row.Inside = SBox(Json.Str(d, "path") ?? ("/mnt/" + row.Name), 200);
                g.Row("Shows up inside at", row.Inside, vm ? "a folder; empty = as a raw disk (block volumes)" : "a folder");
                row.ReadOnly = SCheck("Read-only", Json.Get(d, "readonly") is bool && (bool)Json.Get(d, "readonly"));
                g.Row("", row.ReadOnly);
                Action kindState = () =>
                {
                    int k = row.Kind.SelectedIndex;
                    volCell.Visibility = k == 0 ? Visibility.Visible : Visibility.Collapsed;
                    folderCell.Visibility = k == 1 ? Visibility.Visible : Visibility.Collapsed;
                    poolCell.Visibility = nameCell.Visibility = sizeCell.Visibility = k == 2 ? Visibility.Visible : Visibility.Collapsed;
                    foreach (UIElement c in g.Grid.Children)
                    {
                        // Hide each hidden cell's label too.
                        int r = Grid.GetRow(c);
                        var cellInRow = g.Grid.Children.Cast<UIElement>().FirstOrDefault(x => Grid.GetRow(x) == r && Grid.GetColumn(x) == 1);
                        if (Grid.GetColumn(c) == 0 && cellInRow != null) c.Visibility = cellInRow.Visibility;
                    }
                };
                row.Kind.SelectionChanged += (s2, e2) => kindState();
                row.Kind.SelectedIndex = Math.Max(0, Array.IndexOf(kinds, Json.Str(d, "kind") ?? "volume"));
                if (volumes.Count == 0 && Json.Str(d, "kind") == null) row.Kind.SelectedIndex = 2;
                kindState();
                box.Children.Add(g.Grid);
                row.View = new Border { Child = box, BorderBrush = Theme.CardEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 6, 0, 0), Background = Theme.Card };
                rm.Click += (s2, e2) => { disks.Remove(row); diskList.Children.Remove(row.View); };
                diskList.Children.Add(row.View);
            };
            foreach (var d in Json.Arr(s, "disks"))
            {
                var row = new DiskRow { Name = Json.Str(d, "name"), FromProfile = Json.Get(d, "from_profile") is bool && (bool)Json.Get(d, "from_profile") };
                disks.Add(row);
                addDiskView(row, d as Dictionary<string, object>);
            }
            drives.Children.Add(diskList);
            var addDisk = SmallButton("Add drive", "Attach a storage volume or a server folder");
            addDisk.HorizontalAlignment = HorizontalAlignment.Left;
            addDisk.Margin = new Thickness(0, 8, 0, 0);
            addDisk.Click += (s2, e2) =>
            {
                int k = 1;
                while (disks.Any(x => x.Name == "data" + k) || nics.Any(x => x.Name == "data" + k)) k++;
                var row = new DiskRow { Name = "data" + k };
                disks.Add(row);
                addDiskView(row, new Dictionary<string, object>());
            };
            drives.Children.Add(addDisk);
            sp.Children.Add(drives);

            // ---- Passthrough: USB, GPU and PCI
            var pass = SettingsSection("Devices from the server", "Hand a USB device, a graphics card or (VMs only) another PCI card to it. "
                + "A passed PCI card or GPU is taken away from the server while " + (vm ? "the VM runs" : "it is used") + "."
                + (vm && running ? " PCI cards and GPUs can only change while the VM is stopped." : ""));
            var usbChecks = new List<Tuple<CheckBox, string, string, string>>();   // check, name, vendor, product
            var curUsb = Json.Arr(s, "usb").ToList();
            var usbChoices = Json.Arr(ch, "usb").ToList();
            var seenUsb = new HashSet<string>();
            foreach (var u in usbChoices)
            {
                string v = Json.Str(u, "vendorid"), p = Json.Str(u, "productid");
                if (v == null || !seenUsb.Add(v + ":" + p)) continue;
                var mine = curUsb.FirstOrDefault(c => Json.Str(c, "vendorid") == v && (Json.Str(c, "productid") ?? "") == (p ?? ""));
                var cb = SCheck("USB: " + (Json.Str(u, "name") ?? "device") + "  (" + v + ":" + p + ")", mine != null);
                usbChecks.Add(Tuple.Create(cb, mine != null ? Json.Str(mine, "name") : "usb-" + v + "-" + p, v, p));
                pass.Children.Add(cb);
            }
            foreach (var c in curUsb)
            {
                string v = Json.Str(c, "vendorid"), p = Json.Str(c, "productid") ?? "";
                if (!seenUsb.Add(v + ":" + p)) continue;
                var cb = SCheck("USB: " + v + ":" + p + "  (not plugged in now)", true);
                usbChecks.Add(Tuple.Create(cb, Json.Str(c, "name"), v, p));
                pass.Children.Add(cb);
            }
            var pciChecks = new List<Tuple<CheckBox, string, string, string>>();   // check, name, kind, address
            var curPci = Json.Arr(s, "pci").ToList();
            var more = new StackPanel();
            int moreCount = 0;
            var seenPci = new HashSet<string>();
            foreach (var p in Json.Arr(ch, "pci"))
            {
                string addr = Json.Str(p, "address"), kind = Json.Str(p, "kind") ?? "pci", drv = Json.Str(p, "driver") ?? "", label = (Json.Str(p, "name") ?? "").Trim();
                if (string.IsNullOrEmpty(addr) || !seenPci.Add(addr)) continue;
                if (kind == "pci" && !vm) continue;
                var mine = curPci.FirstOrDefault(c => Json.Str(c, "address") == addr);
                bool hostNeeds = HostDrivers.Contains(drv) || Regex.IsMatch(label, "bridge|root port|host controller|SMBus|LPC", RegexOptions.IgnoreCase);
                var cb = SCheck((kind == "gpu" ? "GPU: " : "PCI: ") + label + "  (" + addr + (drv != "" ? ", " + drv : "") + ")", mine != null,
                    hostNeeds && mine == null ? "The server itself uses this one" : null);
                cb.IsEnabled = (mine != null || !hostNeeds) && !(vm && running);
                ToolTipService.SetShowOnDisabled(cb, true);
                if (vm && running) cb.ToolTip = "Stop the VM to change this";
                pciChecks.Add(Tuple.Create(cb, mine != null ? Json.Str(mine, "name") : (kind == "gpu" ? "gpu-" : "pci-") + addr.Replace(":", "-").Replace(".", "-"), kind, addr));
                if (kind == "gpu" || mine != null) pass.Children.Add(cb);
                else { more.Children.Add(cb); moreCount++; }
            }
            foreach (var c in curPci)
            {
                string addr = Json.Str(c, "address");
                if (addr == null || !seenPci.Add(addr)) continue;
                var cb = SCheck((Json.Str(c, "kind") == "gpu" ? "GPU: " : "PCI: ") + addr + "  (not found on the server now)", true);
                cb.IsEnabled = !(vm && running);
                pciChecks.Add(Tuple.Create(cb, Json.Str(c, "name"), Json.Str(c, "kind") ?? "pci", addr));
                pass.Children.Add(cb);
            }
            if (moreCount > 0)
            {
                var exp = new Expander { Header = "Other PCI cards (" + moreCount + ")", Foreground = Theme.Text, Content = more, Margin = new Thickness(0, 4, 0, 0) };
                pass.Children.Add(exp);
            }
            if (usbChecks.Count == 0 && pciChecks.Count == 0) pass.Children.Add(Text("No USB devices or graphics cards found on the server.", 13, Theme.Dim));
            sp.Children.Add(pass);

            // ---- VM firmware
            CheckBox secure = null, tpm = null;
            if (vm)
            {
                var fw = SettingsSection("VM firmware", running ? "Secure Boot changes the next time the VM starts. The TPM can only change while it is stopped." : null);
                secure = SCheck("Secure Boot", !(Json.Get(s, "secureboot") is bool) || (bool)Json.Get(s, "secureboot"),
                    "Windows 11 wants it on; some Linux images and older Windows need it off");
                tpm = SCheck("TPM 2.0 chip", Json.Get(s, "tpm") is bool && (bool)Json.Get(s, "tpm"), "Windows 11 needs one; it also keeps BitLocker keys");
                tpm.IsEnabled = !running;
                if (running) tpm.ToolTip = "Stop the VM to add or remove the TPM";
                ToolTipService.SetShowOnDisabled(tpm, true);
                fw.Children.Add(secure);
                fw.Children.Add(tpm);
                sp.Children.Add(fw);
            }

            // ---- Safety
            var safety = SettingsSection("Safety");
            var protect = SCheck("Protect from deletion", Json.Get(s, "protect_delete") is bool && (bool)Json.Get(s, "protect_delete"),
                "Incus refuses to delete it until this is turned off again");
            safety.Children.Add(protect);
            var snaps = SmallButton("Automatic snapshots...", "How often Incus takes a snapshot by itself, and how long it keeps each");
            snaps.HorizontalAlignment = HorizontalAlignment.Left;
            snaps.Margin = new Thickness(0, 6, 0, 0);
            snaps.Click += (s2, e2) => EditSnapshotSchedule(name, source, Json.Obj(inst, "snap_schedule"), null, win);
            snaps.IsEnabled = inst != null;
            safety.Children.Add(snaps);
            var others = Json.Arr(s, "other_devices").Select(o => Json.Str(o, "name") + " (" + Json.Str(o, "type") + ")").ToList();
            if (others.Count > 0)
            {
                var t = Text("Also has, kept as it is: " + string.Join(", ", others), 12.5, Theme.Dim);
                t.TextWrapping = TextWrapping.Wrap;
                t.Margin = new Thickness(0, 10, 0, 0);
                safety.Children.Add(t);
            }
            sp.Children.Add(safety);

            // ---- Collect and save
            Func<List<string>, Dictionary<string, object>> collect = problems =>
            {
                var w = new Dictionary<string, object>();
                Func<TextBox, string, int, int, object> num = (b, what, lo, hi) =>
                {
                    string t = b.Text.Trim();
                    if (t == "") return null;
                    int v;
                    if (!int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) || v < lo || v > hi)
                    { problems.Add(what + " must be a whole number from " + lo + " to " + hi + "."); return null; }
                    return v;
                };
                w["autostart"] = autoKeys[Math.Max(0, autostart.SelectedIndex)];
                w["autostart_priority"] = num(prio, "Start order", -1000, 1000);
                w["autostart_delay"] = num(delay, "Wait after starting", 0, 3600);
                w["stop_priority"] = num(stopPrio, "Stop order", -1000, 1000);
                w["shutdown_timeout"] = num(stopWait, "Shutdown wait", 1, 3600);
                string c = cpu.Text.Trim();
                if (c != "" && !CpuRe.IsMatch(c)) problems.Add("CPU cores: a number like 4, or cores like 0-3.");
                w["cpu"] = c;
                string m = SizeText(mem.Text.Trim(), "GiB");
                if (m != "" && !SizeRe.IsMatch(m) && !Regex.IsMatch(m, @"^([1-9]\d?|100)%$")) problems.Add("Memory: like 8GiB, 512MiB or 25%.");
                w["memory"] = m;
                if (!vm)
                {
                    string sh = share.Text.Trim();
                    if (sh != "" && Regex.IsMatch(sh, @"^\d{1,3}$")) sh += "%";
                    if (sh != "" && !Regex.IsMatch(sh, @"^(\d{1,3}%|\d{1,4}ms/\d{1,4}ms)$")) problems.Add("CPU share: like 50%.");
                    w["cpu_allowance"] = sh;
                    w["cpu_priority"] = num(cpuPrio, "CPU priority", 0, 10);
                    w["memory_enforce"] = enforce.SelectedIndex == 1 ? "soft" : "hard";
                    w["memory_swap"] = swap.IsChecked == true;
                    w["processes"] = num(procs, "Most processes", 1, 10000000);
                }
                if (root != null)
                {
                    var r = new Dictionary<string, object>();
                    string sz = SizeText(rootSize.Text.Trim(), "GiB");
                    if (sz != "" && !SizeRe.IsMatch(sz)) problems.Add("Main disk size: like 60GiB.");
                    if (sz != "" && sz != rootSize0) r["size"] = sz;
                    foreach (var pair in new[] { Tuple.Create("read", rootRead), Tuple.Create("write", rootWrite) })
                    {
                        string v = SizeText(pair.Item2.Text.Trim(), "MB");
                        if (v != "" && !DiskRateRe.IsMatch(v)) problems.Add("Disk " + pair.Item1 + " limit: MB per second, or like 500iops.");
                        r[pair.Item1] = v;
                    }
                    w["root"] = r;
                }
                var nl = new List<object>();
                foreach (var n in nics)
                {
                    if (n.Other) { nl.Add(new Dictionary<string, object> { { "name", n.Name }, { "kind", "other" } }); continue; }
                    int k = n.Net.SelectedIndex;
                    if (k < 0 || k >= n.Targets.Count) { problems.Add(n.Name + ": pick what it connects to."); continue; }
                    string ip = n.Ip.Text.Trim(), hw = n.Hw.Text.Trim().ToLowerInvariant().Replace('-', ':');
                    string down = SizeText(n.Down.Text.Trim(), "Mbit"), up = SizeText(n.Up.Text.Trim(), "Mbit");
                    if (!n.Ip.IsEnabled) ip = "";
                    if (ip != "" && !FixedIpRe.IsMatch(ip)) problems.Add(n.Name + ": write the address like 10.10.10.50.");
                    if (hw != "" && !MacRe.IsMatch(hw)) problems.Add(n.Name + ": write the MAC like 00:16:3e:12:34:56.");
                    if (down != "" && !NetRateRe.IsMatch(down)) problems.Add(n.Name + ": download limit in Mbit per second, like 100.");
                    if (up != "" && !NetRateRe.IsMatch(up)) problems.Add(n.Name + ": upload limit in Mbit per second, like 100.");
                    nl.Add(new Dictionary<string, object> { { "name", n.Name }, { "kind", n.Targets[k].Item1 }, { "target", n.Targets[k].Item2 },
                        { "ipv4", ip }, { "hwaddr", hw }, { "ingress", down }, { "egress", up } });
                }
                w["nics"] = nl;
                var dl = new List<object>();
                foreach (var d in disks)
                {
                    int k = d.Kind.SelectedIndex;
                    string inside = d.Inside.Text.Trim();
                    var o = new Dictionary<string, object> { { "name", d.Name }, { "kind", kinds[Math.Max(0, k)] }, { "path", inside }, { "readonly", d.ReadOnly.IsChecked == true } };
                    if (k == 0)
                    {
                        int vi = d.Volume.SelectedIndex;
                        if (vi < 0 || vi >= d.Volumes.Count) { problems.Add(d.Name + ": pick a volume (or make a new one)."); continue; }
                        o["pool"] = d.Volumes[vi].Item1;
                        o["source"] = d.Volumes[vi].Item2;
                    }
                    else if (k == 1)
                    {
                        string f = d.Folder.Text.Trim();
                        if (!FolderRe.IsMatch(f) || f.Contains("/../")) problems.Add(d.Name + ": the server folder must be a full path like /mnt/scratch/shared.");
                        o["source"] = f;
                    }
                    else
                    {
                        string vn = d.NewName.Text.Trim(), sz = SizeText(d.NewSize.Text.Trim(), "GiB");
                        if (!VolNameRe.IsMatch(vn)) problems.Add(d.Name + ": the volume name may use letters, digits, dot, dash and underscore.");
                        else if (volumes.Any(v => v.Item2 == vn && v.Item1 == (d.Pool.SelectedItem as string))) problems.Add(d.Name + ": a volume called " + vn + " already exists.");
                        if (!SizeRe.IsMatch(sz)) problems.Add(d.Name + ": give the new volume a size like 100GiB.");
                        o["pool"] = d.Pool.SelectedItem as string ?? "";
                        o["source"] = vn;
                        o["size"] = sz;
                    }
                    if (!(vm && k != 1 && inside == "") && (!FolderRe.IsMatch(inside) || inside == "/" || inside.Contains("/../")))
                        problems.Add(d.Name + ": where it shows up inside must be a folder like /mnt/data.");
                    dl.Add(o);
                }
                w["disks"] = dl;
                w["usb"] = usbChecks.Where(u => u.Item1.IsChecked == true).Select(u => (object)new Dictionary<string, object>
                    { { "name", u.Item2 }, { "vendorid", u.Item3 }, { "productid", u.Item4 } }).ToList();
                w["pci"] = pciChecks.Where(p => p.Item1.IsChecked == true).Select(p => (object)new Dictionary<string, object>
                    { { "name", p.Item2 }, { "kind", p.Item3 }, { "address", p.Item4 } }).ToList();
                if (vm)
                {
                    w["secureboot"] = secure.IsChecked == true;
                    w["tpm"] = tpm.IsChecked == true;
                }
                w["protect_delete"] = protect.IsChecked == true;
                var names = nl.Concat(dl).Concat((List<object>)w["usb"]).Concat((List<object>)w["pci"]).Select(x => Json.Str(x, "name")).ToList();
                foreach (var dup in names.GroupBy(x => x).Where(g => g.Count() > 1)) problems.Add("Two devices are called " + dup.Key + ".");
                return w;
            };

            var footer = new StackPanel { Margin = new Thickness(0, 20, 0, 0) };
            var msg = Text("", 13, Theme.Dim);
            msg.TextWrapping = TextWrapping.Wrap;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            var save = new Button { Content = "Save", MinWidth = 86, Tag = "on", Padding = new Thickness(12, 4, 12, 5) };
            var close = new Button { Content = "Close", MinWidth = 86, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 4, 12, 5) };
            close.Click += (s2, e2) => win.Close();
            buttons.Children.Add(save);
            buttons.Children.Add(close);
            footer.Children.Add(buttons);
            footer.Children.Add(msg);
            sp.Children.Add(footer);

            save.Click += async (s2, e2) =>
            {
                var problems = new List<string>();
                var wanted = collect(problems);
                if (problems.Count > 0) { msg.Text = string.Join("\n", problems); msg.Foreground = Theme.B(Theme.Red); return; }
                save.IsEnabled = false;
                msg.Foreground = Theme.Dim;
                msg.Text = "Checking what changes ...";
                string cmd = string.Format("{0} {1} --instance-apply {2} --source {3}", Config.Python, Config.RemoteScript, name, source);
                Func<bool, System.Threading.Tasks.Task<Dictionary<string, object>>> send = async dry =>
                {
                    wanted["dry_run"] = dry;
                    try { return Json.Parse(await Ssh.RunStream(srv, cmd, new JavaScriptSerializer().Serialize(wanted), _ => { })); }
                    catch (Exception ex) { return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } }; }
                };
                var plan = await send(true);
                Func<Dictionary<string, object>, string> words = r =>
                {
                    string t = Json.Str(r, "message") ?? "no answer";
                    if (t.Contains("unrecognized arguments")) t = "The server script is too old for this. Update the server.";
                    return t;
                };
                if (!IsOk(plan)) { msg.Text = words(plan); msg.Foreground = Theme.B(Theme.Red); save.IsEnabled = true; return; }
                var changes = Json.Arr(plan, "changed").Select(x => x as string).Where(x => x != null).ToList();
                var notes = Json.Arr(plan, "notes").Select(x => x as string).Where(x => x != null).ToList();
                if (changes.Count == 0) { msg.Text = "Nothing changed."; save.IsEnabled = true; return; }
                string q = "Change " + name + " on " + srv + "?\n\n• " + string.Join("\n• ", changes.Select(x => char.ToUpper(x[0]) + x.Substring(1)))
                    + (notes.Count > 0 ? "\n\nGood to know:\n• " + string.Join("\n• ", notes.Select(x => char.ToUpper(x[0]) + x.Substring(1))) : "");
                if (!Confirm(q, "Save settings", win, "Save")) { msg.Text = ""; save.IsEnabled = true; return; }
                msg.Text = "Saving ...";
                var done = await send(false);
                save.IsEnabled = true;
                if (!IsOk(done)) { msg.Text = words(done); msg.Foreground = Theme.B(Theme.Red); return; }
                instNotes[name] = Tuple.Create("Settings saved", Theme.Green, DateTime.Now.AddSeconds(20));
                if (lastSample != null && srv == server) RenderInstances(lastSample);
                bool restart = Json.Get(done, "restart") is bool && (bool)Json.Get(done, "restart");
                if (restart && running && DarkWindow.Ask(win, "Saved. " + name + " needs a restart for some of this to show up inside. Restart it now?",
                    "ServerPerf - Restart " + name, "Restart now", "Later") == 0)
                    RunInstanceAction("restart", name, source, true);
                reload();
            };

            return new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        // ------------------------------------------------------------ Docker / Podman window

        FrameworkElement DockerSettingsContent(Dictionary<string, object> cfg, string srv, Window win, Action reload)
        {
            string name = Json.Str(cfg, "name"), source = Json.Str(cfg, "source") ?? "docker";
            var d = Json.Obj(cfg, "docker") ?? new Dictionary<string, object>();
            var sp = new StackPanel { Margin = new Thickness(18, 10, 18, 18) };
            var sec = SettingsSection("Start with " + (source == "podman" ? "Podman" : "Docker"),
                source == "podman" ? "Podman starts containers at boot only through its restart service (podman-restart.service) or a systemd unit." : null);
            var g = new FormGrid(150);
            var pol = new ComboBox { Width = 330, HorizontalAlignment = HorizontalAlignment.Left };
            var keys = new[] { "no", "always", "unless-stopped", "on-failure" };
            pol.Items.Add("Don't start it on its own");
            pol.Items.Add("Always (also after a crash)");
            pol.Items.Add("Unless I stopped it");
            pol.Items.Add("Only after a crash");
            pol.SelectedIndex = Math.Max(0, Array.IndexOf(keys, Json.Str(d, "restart") ?? "no"));
            g.Row("When the server starts", pol);
            double cpus0 = Json.Num(d, "cpus") ?? 0;
            int mem0 = (int)(Json.Num(d, "memory_mib") ?? 0);
            var cpus = SBox(cpus0 > 0 ? cpus0.ToString("0.##", CultureInfo.InvariantCulture) : "", 80);
            g.Row("CPUs", cpus, "like 2 or 1.5; empty = no limit");
            var mem = SBox(mem0 > 0 ? mem0.ToString(CultureInfo.InvariantCulture) : "", 80);
            g.Row("Memory (MiB)", mem, "empty = no limit");
            sec.Children.Add(g.Grid);
            sp.Children.Add(sec);
            var msg = Text("", 13, Theme.Dim);
            msg.TextWrapping = TextWrapping.Wrap;
            var save = new Button { Content = "Save", MinWidth = 86, Tag = "on", Padding = new Thickness(12, 4, 12, 5), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 18, 0, 8) };
            sp.Children.Add(save);
            sp.Children.Add(msg);
            save.Click += async (s2, e2) =>
            {
                double c = 0;
                int m = 0;
                if (cpus.Text.Trim() != "" && (!double.TryParse(cpus.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out c) || c < 0 || c > 512))
                { msg.Text = "CPUs: a number like 2 or 1.5."; msg.Foreground = Theme.B(Theme.Red); return; }
                if (mem.Text.Trim() != "" && (!int.TryParse(mem.Text.Trim(), out m) || m < 6))
                { msg.Text = "Memory: a whole number of MiB, at least 6."; msg.Foreground = Theme.B(Theme.Red); return; }
                var w = new Dictionary<string, object> { { "restart", keys[Math.Max(0, pol.SelectedIndex)] }, { "cpus", c }, { "memory_mib", m } };
                if (!Confirm("Save these settings for " + name + "?", "Save settings", win, "Save")) return;
                save.IsEnabled = false;
                msg.Foreground = Theme.Dim;
                msg.Text = "Saving ...";
                Dictionary<string, object> r;
                try
                {
                    r = Json.Parse(await Ssh.RunStream(srv, string.Format("{0} {1} --instance-apply {2} --source {3}", Config.Python, Config.RemoteScript, name, source),
                        new JavaScriptSerializer().Serialize(w), _ => { }));
                }
                catch (Exception ex) { r = new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } }; }
                save.IsEnabled = true;
                msg.Text = Json.Str(r, "message") ?? "no answer";
                msg.Foreground = Theme.B(IsOk(r) ? Theme.Green : Theme.Red);
            };
            return new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }

        // ------------------------------------------------------------ preview for CI

        /// <summary>"--preview-settings CONFIG.json OUT.png": draw the Settings window's content from a saved
        /// --instance-config answer, for the build's preview pictures.</summary>
        public static int RenderSettingsPreview(string json, string png)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ServerPerfApp;component/Theme.xaml", UriKind.Relative)
            });
            var w = new MainWindow("you@homelab");
            var cfg = Json.Parse(File.ReadAllText(json));
            var content = w.SettingsContent(cfg, "you@homelab", w, null, () => { });
            var sv = content as ScrollViewer;
            var inner = sv != null ? (FrameworkElement)sv.Content : content;
            if (sv != null) sv.Content = null;
            var holder = new Border { Background = Theme.Back, Child = inner };
            TextOptions.SetTextFormattingMode(holder, TextFormattingMode.Display);
            System.Windows.Documents.TextElement.SetFontFamily(holder, new FontFamily("Segoe UI"));
            Save(holder, 780, 0, png);
            return 0;
        }
    }
}
