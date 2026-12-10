using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>App settings kept on this PC: %USERPROFILE%\serverperf\app-settings.json.</summary>
    class AppSettings
    {
        public double Interval = 2;
        public bool Notifications = true;
        public string RdpSize = "full";   // full, fit, 1920x1080, 2560x1440
        public bool RdpFullLook = true;    // keep the VM's wallpaper, animations and effects (false: plain look, a bit faster)
        public bool RdpShareDrives = true; // the PC's drives show up inside the VM (Remote Desktop drive redirection)
        public string RdpRoute = "auto";  // auto: straight to the VM when this PC can reach it, else the SSH tunnel; tunnel: always the SSH tunnel
        public List<string> HiddenDisks = new List<string>();
        public List<string> HiddenSensors = new List<string>();
        public string DownloadDir = "";                        // last folder picked for downloads from the Files tab
        public List<string> ToolsNoAsk = new List<string>();   // servers where "Don't ask again" was picked for missing tools
        public List<string> CollapsedBackups = new List<string>();   // Backups tab cards shown folded (BackupCardKey)
        public string Units = "windows";   // sizes: windows (1024, KB/GB), binary (1024, KiB/GiB), decimal (1000, KB/GB); the console reads it too
        public string Clock = "24";        // "24" (14:05) or "12" (2:05 PM); the console reads it too

        static string File_ { get { return Path.Combine(Config.Dir, "app-settings.json"); } }

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(File_))
                {
                    var s = new JavaScriptSerializer().Deserialize<AppSettings>(File.ReadAllText(File_));
                    if (s != null)
                    {
                        if (s.HiddenDisks == null) s.HiddenDisks = new List<string>();
                        if (s.HiddenSensors == null) s.HiddenSensors = new List<string>();
                        if (s.ToolsNoAsk == null) s.ToolsNoAsk = new List<string>();
                        if (s.CollapsedBackups == null) s.CollapsedBackups = new List<string>();
                        if (s.Interval < 1 || s.Interval > 60) s.Interval = 2;
                        if (Array.IndexOf(Fmt.UnitChoices, s.Units) < 0) s.Units = "windows";
                        if (s.Clock != "12") s.Clock = "24";
                        if (s.RdpRoute != "tunnel") s.RdpRoute = "auto";
                        return s;
                    }
                }
            }
            catch (Exception) { }
            return new AppSettings();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Config.Dir);
                File.WriteAllText(File_, new JavaScriptSerializer().Serialize(this));
            }
            catch (Exception) { }
        }
    }

    /// <summary>The Settings tab.</summary>
    partial class MainWindow
    {
        AppSettings settings;
        ScrollViewer settingsPage;
        readonly FlowPanel settingsCards = new FlowPanel { MinColumn = 420, MaxColumns = 2 };
        readonly StackPanel alertRows = new StackPanel();
        readonly TextBlock alertStatus = Text("", 13, Theme.Dim);
        readonly StackPanel diskChecks = new StackPanel();
        readonly StackPanel sensorChecks = new StackPanel();
        readonly WrapPanel intervalBar = new WrapPanel();
        bool alertsLoaded;
        CheckBox startupCheck, notifyCheck;

        void SetStartup(bool on)
        {
            try { StartsWithWindows = on; } catch (Exception) { }
            bool now = StartsWithWindows;
            if (startupItem != null && startupItem.Checked != now) startupItem.Checked = now;
            if (startupCheck != null && startupCheck.IsChecked != now) startupCheck.IsChecked = now;
        }

        void SetNotifications(bool on)
        {
            notifications = on;
            settings.Notifications = on;
            settings.Save();
            if (notifyItem != null && notifyItem.Checked != on) notifyItem.Checked = on;
            if (notifyCheck != null && notifyCheck.IsChecked != on) notifyCheck.IsChecked = on;
        }

        readonly TextBlock displayStatus = Text("", 12, Theme.Dim);

        /// <summary>Size units and 12/24-hour clock. Kept on this PC (the console reads the same file)
        /// and copied to every server, so Discord alerts and the web page match.</summary>
        Border BuildUnitsCard()
        {
            StackPanel body;
            var card = TitledCard("Units and time", null, Theme.Green, out body, "Used everywhere: this app, the console, the web page and alerts");
            Func<string, Tuple<string, string>[], Func<string>, Action<string>, WrapPanel> bar = (label, opts, get, set) =>
            {
                body.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = Theme.Dim, Margin = new Thickness(0, 2, 0, 4) });
                var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
                Action mark = () => { foreach (Button x in wrap.Children) x.Tag = (string)x.DataContext == get() ? "on" : null; };
                foreach (var o in opts)
                {
                    var b = new Button { Content = o.Item2, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(10, 3, 10, 4), DataContext = o.Item1 };
                    string v = o.Item1;
                    b.Click += (s, e) => { set(v); settings.Save(); mark(); PushDisplay(false); };
                    wrap.Children.Add(b);
                }
                mark();
                body.Children.Add(wrap);
                return wrap;
            };
            bar("Sizes", new[] {
                    Tuple.Create("windows", "1.5 GB  (1024, like Windows)"),
                    Tuple.Create("binary", "1.5 GiB  (1024, like Linux)"),
                    Tuple.Create("decimal", "1.6 GB  (1000, like drive labels)") },
                () => settings.Units, v => { settings.Units = v; Fmt.Units = v; });
            bar("Clock", new[] { Tuple.Create("24", "24-hour  (14:05)"), Tuple.Create("12", "12-hour  (2:05 PM)") },
                () => settings.Clock, v => { settings.Clock = v; Fmt.Clock = v; });
            displayStatus.TextWrapping = TextWrapping.Wrap;
            body.Children.Add(displayStatus);
            return card;
        }

        /// <summary>Copy the units and clock to every server (Discord alerts, alert messages, the web page).</summary>
        async void PushDisplay(bool quiet)
        {
            var servers = Config.Servers;
            if (!quiet) displayStatus.Text = "Saved on this PC. Copying to " + (servers.Count == 1 ? "the server" : servers.Count + " servers") + "...";
            string cmd = string.Format("{0} {1} --set-display {2} {3}", Config.Python, Config.RemoteScript, settings.Units, settings.Clock);
            var failed = new List<string>();
            foreach (var srv in servers)
            {
                try
                {
                    var r = Json.Parse(await Ssh.RunJson(srv, cmd));
                    if (Json.Str(r, "units") == null) failed.Add(srv);
                }
                catch (Exception) { failed.Add(srv); }
            }
            if (quiet && failed.Count == 0) return;
            displayStatus.Text = failed.Count == 0
                ? "Saved on this PC and the server" + (servers.Count == 1 ? "" : "s") + " at " + DateTime.Now.ToString(Fmt.Tf("HH:mm")) + ". Live numbers change at the next reading; reload History to redraw its charts."
                : "Saved on this PC. Could not save on " + string.Join(", ", failed) + " (offline, or update the server's files first).";
        }

        int LiveSlots { get { return Math.Max(30, (int)Math.Round(600 / Config.Interval)); } }

        bool DiskHidden(string mount) { return settings.HiddenDisks.Contains(mount); }
        bool SensorHidden(string name) { return settings.HiddenSensors.Contains(name); }

        // Alert rows: metric pattern, label, unit, has numbers
        static readonly Tuple<string, string, string>[] AlertRowDefs =
        {
            Tuple.Create("cpu_temp", "CPU temperature", "°C"),
            Tuple.Create("temp:*", "Other sensors", "°C"),
            Tuple.Create("gpu?_temp", "GPU temperature", "°C"),
            Tuple.Create("drive_temp:*", "Drive temperature", "°C"),
            Tuple.Create("cpu", "CPU use", "%"),
            Tuple.Create("mem", "Memory use", "%"),
            Tuple.Create("swap", "Swap use", "%"),
            Tuple.Create("disk:*", "Disk full", "%"),
            Tuple.Create("raid:*", "RAID volume problems", ""),
            Tuple.Create("drive:*", "Drive problems", ""),
            Tuple.Create("raid_battery:*", "RAID battery problems", ""),
            Tuple.Create("health_age", "Disk check stopped", ""),
            Tuple.Create("backup_failed", "Failed backups", ""),
            Tuple.Create("failed_units", "Failed services (after a minute)", ""),
            Tuple.Create("security_updates", "Security updates waiting (after a day)", ""),
            Tuple.Create("reboot_required", "Restart needed (after a day)", ""),
            Tuple.Create("ipmi_status:*", "iDRAC sensor warnings: fans, power, temperatures", ""),
            Tuple.Create("ipmi_age", "Fan and power readings stopped", ""),
            Tuple.Create("psu:*", "Power supply lost power or failed", ""),
            Tuple.Create("psu_redundancy", "Running on one power supply", ""),
            Tuple.Create("ups_on_battery:*", "UPS on battery (power outage)", ""),
            Tuple.Create("ups_low_battery:*", "UPS battery low", ""),
            Tuple.Create("ups_replace_battery:*", "UPS battery needs replacing", ""),
            Tuple.Create("ups_overload:*", "UPS overloaded", ""),
            Tuple.Create("ups_lost:*", "Lost contact with the UPS", ""),
            Tuple.Create("ssh_failed", "Failed SSH logins in 10 minutes", "tries"),
            Tuple.Create("ssh_new:*", "SSH login from a new address", ""),
        };

        class AlertRow
        {
            public string Metric;
            public CheckBox On;
            public TextBox Warn, Crit, For;
            public bool Numbers;
        }
        readonly List<AlertRow> alertRowList = new List<AlertRow>();

        UIElement BuildSettingsPage()
        {
            settings = AppSettings.Load();
            Config.Interval = settings.Interval;
            Fmt.Units = settings.Units;
            Fmt.Clock = settings.Clock;
            notifications = settings.Notifications;
            // Keep the login entry pointing at this copy of the app.
            try { if (StartsWithWindows) StartsWithWindows = true; } catch (Exception) { }

            StackPanel body;
            // Refresh rate
            var refresh = TitledCard("Refresh rate", null, Theme.Green, out body, "How often the live view updates. Saved on this PC.");
            foreach (var sec in new[] { 1.0, 2.0, 5.0, 10.0 })
            {
                var b = new Button { Content = sec + " s", MinWidth = 64, Margin = new Thickness(0, 0, 6, 0) };
                double v = sec;
                b.Click += (s, e) => SetInterval(v);
                intervalBar.Children.Add(b);
            }
            body.Children.Add(intervalBar);
            MarkInterval();
            settingsCards.Children.Add(refresh);
            settingsCards.Children.Add(BuildUnitsCard());
            PushDisplay(true);

            // Windows
            var win = TitledCard("Windows", null, Theme.Green, out body, "Saved on this PC");
            startupCheck = Check("Start with Windows, quietly in the tray", StartsWithWindows);
            startupCheck.Checked += (s, e) => SetStartup(true);
            startupCheck.Unchecked += (s, e) => SetStartup(false);
            body.Children.Add(startupCheck);
            notifyCheck = Check("Pop-up notifications for alerts", notifications);
            notifyCheck.Checked += (s, e) => SetNotifications(true);
            notifyCheck.Unchecked += (s, e) => SetNotifications(false);
            body.Children.Add(notifyCheck);
            var hint = Text("Closing the window keeps ServerPerf in the tray. Right-click the tray icon to quit.", 12, Theme.Dim);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0, 6, 0, 0);
            body.Children.Add(hint);
            settingsCards.Children.Add(win);
            settingsCards.Children.Add(BuildUpdatesCard());

            // Remote desktop size
            var rdpCard = TitledCard("Remote desktop", null, Theme.Green, out body, "For the Desktop button on VMs. Saved on this PC.");
            var sizeHead = Text("SIZE", 11, Theme.Dim, FontWeights.SemiBold);
            sizeHead.Margin = new Thickness(0, 0, 0, 4);
            body.Children.Add(sizeHead);
            var rdpBar = new WrapPanel();
            Action markRdp = null;
            foreach (var opt in new[] { Tuple.Create("full", "Full screen"), Tuple.Create("fit", "Window, fills the screen"),
                Tuple.Create("1920x1080", "1920 × 1080"), Tuple.Create("2560x1440", "2560 × 1440") })
            {
                var b = new Button { Content = opt.Item2, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(10, 3, 10, 4), Tag = settings.RdpSize == opt.Item1 ? "on" : null };
                string v = opt.Item1;
                b.Click += (s, e) => { settings.RdpSize = v; settings.Save(); markRdp(); };
                b.DataContext = v;
                rdpBar.Children.Add(b);
            }
            markRdp = () => { foreach (Button x in rdpBar.Children) x.Tag = (string)x.DataContext == settings.RdpSize ? "on" : null; };
            body.Children.Add(rdpBar);
            var rdpHint = Text("Full screen uses your monitor's resolution; press Ctrl+Alt+Break to switch between full screen and a window. "
                + "The size is set when you connect, so reconnect after changing it. Copy and paste work both ways, and the Windows key, "
                + "Alt+Tab and other key combos go to the VM while its window is active.", 12, Theme.Dim);
            rdpHint.TextWrapping = TextWrapping.Wrap;
            rdpHint.Margin = new Thickness(0, 4, 0, 0);
            body.Children.Add(rdpHint);
            var routeHead = Text("CONNECTION", 11, Theme.Dim, FontWeights.SemiBold);
            routeHead.Margin = new Thickness(0, 12, 0, 4);
            body.Children.Add(routeHead);
            var routeBar = new WrapPanel();
            Action markRoute = null;
            foreach (var opt in new[] { Tuple.Create("auto", "Direct when possible (faster)"), Tuple.Create("tunnel", "Always through SSH") })
            {
                var b = new Button { Content = opt.Item2, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(10, 3, 10, 4), Tag = settings.RdpRoute == opt.Item1 ? "on" : null };
                string v = opt.Item1;
                b.Click += (s, e) => { settings.RdpRoute = v; settings.Save(); markRoute(); };
                b.DataContext = v;
                routeBar.Children.Add(b);
            }
            markRoute = () => { foreach (Button x in routeBar.Children) x.Tag = (string)x.DataContext == settings.RdpRoute ? "on" : null; };
            body.Children.Add(routeBar);
            var routeHint = Text("Direct skips the SSH tunnel, so Remote Desktop can use UDP and feels much smoother, especially with Windows VMs. "
                + "It's used only when this PC can reach the VM's address; otherwise the app falls back to the SSH tunnel. To let this PC "
                + "reach the VMs, add a route once in an admin PowerShell: route -p add <VM network> mask 255.255.255.0 <server IP> "
                + "(for example route -p add 10.10.10.0 mask 255.255.255.0 192.168.1.50). The VMs stay on your home network only.", 12, Theme.Dim);
            routeHint.TextWrapping = TextWrapping.Wrap;
            routeHint.Margin = new Thickness(0, 4, 0, 0);
            body.Children.Add(routeHint);
            var lookCheck = Check("Keep the VM's wallpaper, animations and visual effects", settings.RdpFullLook);
            lookCheck.Checked += (s, e) => { settings.RdpFullLook = true; settings.Save(); };
            lookCheck.Unchecked += (s, e) => { settings.RdpFullLook = false; settings.Save(); };
            lookCheck.Margin = new Thickness(0, 6, 0, 0);
            body.Children.Add(lookCheck);
            var lookHint = Text("Off gives the plain remote look (no wallpaper, windows drag as an outline), which is a little faster because "
                + "the VMs have no graphics card. Mostly affects Windows VMs. Reconnect after changing this.", 12, Theme.Dim);
            lookHint.TextWrapping = TextWrapping.Wrap;
            lookHint.Margin = new Thickness(0, 4, 0, 0);
            body.Children.Add(lookHint);
            var filesHead = Text("FILES", 11, Theme.Dim, FontWeights.SemiBold);
            filesHead.Margin = new Thickness(0, 12, 0, 4);
            body.Children.Add(filesHead);
            var shareCheck = Check("Share this PC's drives with the VM", settings.RdpShareDrives);
            shareCheck.Checked += (s, e) => { settings.RdpShareDrives = true; settings.Save(); };
            shareCheck.Unchecked += (s, e) => { settings.RdpShareDrives = false; settings.Save(); };
            body.Children.Add(shareCheck);
            var filesHint = Text("Remote Desktop can't take files dragged in from this PC. Instead, copy files here (Ctrl+C) and paste them in the VM "
                + "(Ctrl+V), or the other way round. With drive sharing on, your PC's drives also show inside the VM: in Windows VMs under "
                + "This PC (\"C on <your PC>\"), in Linux VMs in the thinclient_drives folder in your home folder. Reconnect after changing this.", 12, Theme.Dim);
            filesHint.TextWrapping = TextWrapping.Wrap;
            filesHint.Margin = new Thickness(0, 4, 0, 0);
            body.Children.Add(filesHint);
            settingsCards.Children.Add(rdpCard);

            // Alerts
            var alerts = TitledCard("Alert limits", null, Theme.Green, out body, "Saved on the server, so the console and the recorder use them too");
            var head = AlertGrid();
            AddCell(head, 0, Text("ALERT", 11, Theme.Dim, FontWeights.SemiBold));
            AddCell(head, 1, Text("WARNING", 11, Theme.Dim, FontWeights.SemiBold));
            AddCell(head, 2, Text("CRITICAL", 11, Theme.Dim, FontWeights.SemiBold));
            AddCell(head, 3, Text("AFTER (S)", 11, Theme.Dim, FontWeights.SemiBold));
            body.Children.Add(head);
            body.Children.Add(alertRows);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            var save = new Button { Content = "Save to server", Tag = "on", Margin = new Thickness(0, 0, 8, 0) };
            save.Click += (s, e) => SaveAlerts(false);
            var reset = new Button { Content = "Reset to defaults", Margin = new Thickness(0, 0, 12, 0) };
            reset.Click += (s, e) => SaveAlerts(true);
            buttons.Children.Add(save);
            buttons.Children.Add(reset);
            buttons.Children.Add(alertStatus);
            alertStatus.TextWrapping = TextWrapping.Wrap;
            body.Children.Add(buttons);
            FlowPanel.SetWide(alerts, true);
            settingsCards.Children.Add(alerts);
            settingsCards.Children.Add(BuildDiscordCard());
            settingsCards.Children.Add(BuildWeeklyCard());
            settingsCards.Children.Add(BuildMutedCard());
            settingsCards.Children.Add(BuildUpsCard());

            // Hidden disks and sensors
            var disks = TitledCard("Disks shown", null, Theme.Green, out body, "Untick a filesystem to hide it in this app. Saved on this PC.");
            body.Children.Add(diskChecks);
            settingsCards.Children.Add(disks);
            var sens = TitledCard("Temperature sensors shown", null, Theme.Green, out body, "Untick a sensor to hide it in this app. Saved on this PC.");
            body.Children.Add(sensorChecks);
            settingsCards.Children.Add(sens);

            var stack = new StackPanel { Margin = new Thickness(14, 0, 14, 14) };
            stack.Children.Add(settingsCards);
            settingsPage = Scroll(stack);
            settingsPage.Visibility = Visibility.Collapsed;
            return settingsPage;
        }

        static Grid AlertGrid()
        {
            var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 180 });
            for (int i = 0; i < 3; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
            return g;
        }

        static void AddCell(Grid g, int col, UIElement e)
        {
            Grid.SetColumn(e, col);
            g.Children.Add(e);
        }

        void MarkInterval()
        {
            foreach (Button b in intervalBar.Children)
                b.Tag = (string)b.Content == Config.Interval + " s" ? "on" : null;
        }

        void SetInterval(double sec)
        {
            if (sec == Config.Interval) return;
            settings.Interval = Config.Interval = sec;
            settings.Save();
            MarkInterval();
            if (!string.IsNullOrEmpty(server)) Connect();
        }

        void ShowSettings()
        {
            RenderVisibilityChecks();
            if (!alertsLoaded) LoadAlerts();
            if (!discordLoaded) LoadDiscord();
            if (!weeklyLoaded) LoadWeekly();
            ShowUpsSettings();
        }

        void RenderVisibilityChecks()
        {
            diskChecks.Children.Clear();
            sensorChecks.Children.Clear();
            if (lastSample == null)
            {
                diskChecks.Children.Add(Text("Waiting for the server ...", 14, Theme.Dim));
                return;
            }
            var mounts = Json.Arr(lastSample, "disks").Select(k => Json.Str(k, "mount"))
                .Where(m => m != "/boot/efi" && m != "/efi" && m != "/boot/firmware")
                .Concat(settings.HiddenDisks).Distinct().OrderBy(m => m).ToList();
            foreach (var m in mounts)
            {
                string mount = m;
                var cb = Check(Names.Mount(m) + (Names.Mount(m) != m ? "   " + m : ""), !DiskHidden(m));
                cb.Checked += (s, e) => { settings.HiddenDisks.Remove(mount); SettingsChanged(); };
                cb.Unchecked += (s, e) => { if (!settings.HiddenDisks.Contains(mount)) settings.HiddenDisks.Add(mount); SettingsChanged(); };
                diskChecks.Children.Add(cb);
            }
            var sensors = Json.Arr(Json.Obj(lastSample, "temps"), "sensors");
            var names = Names.Sensors(sensors.Select(x => Tuple.Create(Json.Str(x, "chip"), Json.Str(x, "label"))).ToList())
                .Concat(settings.HiddenSensors).Distinct()
                .OrderBy(n => n.StartsWith("CPU") ? 0 : 1).ThenBy(n => n).ToList();
            var ug = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
            foreach (var n in names)
            {
                string name = n;
                var cb = Check(n, !SensorHidden(n));
                cb.Checked += (s, e) => { settings.HiddenSensors.Remove(name); SettingsChanged(); };
                cb.Unchecked += (s, e) => { if (!settings.HiddenSensors.Contains(name)) settings.HiddenSensors.Add(name); SettingsChanged(); };
                ug.Children.Add(cb);
            }
            sensorChecks.Children.Add(ug);
        }

        static CheckBox Check(string label, bool on)
        {
            return new CheckBox
            {
                Content = label, IsChecked = on, Foreground = Theme.Text, FontSize = 14,
                Margin = new Thickness(0, 4, 12, 4), VerticalContentAlignment = VerticalAlignment.Center, Cursor = System.Windows.Input.Cursors.Hand,
            };
        }

        void SettingsChanged()
        {
            settings.Save();
            if (lastSample != null) RenderLive(lastSample);
            foreach (var c in cards.Children.OfType<Border>().Where(b => (b.Tag as string) == "grow").ToList()) MakeGrowable(c);
            historyLoaded = false;
        }

        // ------------------------------------------------------------ alert limits on the server
        async void LoadAlerts()
        {
            if (string.IsNullOrEmpty(server)) return;
            alertStatus.Text = "Loading from the server ...";
            Dictionary<string, object> cfg;
            try
            {
                cfg = Json.Parse(await Ssh.RunJson(server, string.Format("{0} {1} --alert-config", Config.Python, Config.RemoteScript)));
            }
            catch (Exception e)
            {
                alertStatus.Text = "Could not load: " + e.Message + ". Update the server script (see README).";
                return;
            }
            alertsLoaded = true;
            ShowAlertRules(cfg);
        }

        void ShowAlertRules(Dictionary<string, object> cfg)
        {
            var rules = Json.Arr(cfg, "rules").OfType<Dictionary<string, object>>().ToList();
            var defaults = Json.Arr(cfg, "defaults").OfType<Dictionary<string, object>>().ToList();
            alertRows.Children.Clear();
            alertRowList.Clear();
            foreach (var def in AlertRowDefs)
            {
                var d = defaults.FirstOrDefault(r => Json.Str(r, "metric") == def.Item1);
                if (d == null) continue;    // an older server script without this rule
                var cur = rules.FirstOrDefault(r => Json.Str(r, "metric") == def.Item1);
                bool numbers = def.Item3 != "";
                var row = new AlertRow { Metric = def.Item1, Numbers = numbers };
                var g = AlertGrid();
                row.On = Check(def.Item2 + (numbers ? "  (" + def.Item3 + ")" : ""), cur != null);
                AddCell(g, 0, row.On);
                if (numbers)
                {
                    var src = cur ?? d;
                    row.Warn = Box(Json.Num(src, "warn"));
                    row.Crit = Box(Json.Num(src, "crit"));
                    row.For = Box(Json.Num(src, "for"));
                    AddCell(g, 1, row.Warn);
                    AddCell(g, 2, row.Crit);
                    AddCell(g, 3, row.For);
                }
                else
                {
                    var t = Text(def.Item2.Contains("after a") ? "" : "raised as soon as it happens", 12, Theme.Dim);
                    Grid.SetColumnSpan(t, 3);
                    AddCell(g, 1, t);
                }
                alertRowList.Add(row);
                alertRows.Children.Add(g);
            }
            string err = Json.Str(cfg, "error");
            bool custom = Json.Get(cfg, "custom_rules") is bool && (bool)Json.Get(cfg, "custom_rules");
            alertStatus.Text = err ?? (custom ? "The server has a hand-written alerts.json. Saving here replaces it." : "Leave a box empty for no limit at that level.");
        }

        static TextBox Box(double? v)
        {
            return new TextBox
            {
                Text = v == null ? "" : v.Value.ToString("0.##", CultureInfo.InvariantCulture),
                Width = 88, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 3, 0, 3),
            };
        }

        async void SaveAlerts(bool reset)
        {
            if (string.IsNullOrEmpty(server)) return;
            var overrides = new Dictionary<string, object>();
            if (!reset)
            {
                foreach (var r in alertRowList)
                {
                    var o = new Dictionary<string, object>();
                    if (r.On.IsChecked != true) o["enabled"] = false;
                    else if (r.Numbers)
                    {
                        double? w, c, f;
                        if (!ParseBox(r.Warn, out w) || !ParseBox(r.Crit, out c) || !ParseBox(r.For, out f))
                        {
                            alertStatus.Text = "Use plain numbers, like 85 or 0.5, in the " + r.On.Content + " row.";
                            return;
                        }
                        if (w == null && c == null) { alertStatus.Text = r.On.Content + ": give a warning or a critical limit, or untick it."; return; }
                        o["warn"] = w; o["crit"] = c; o["for"] = f ?? 0;
                    }
                    overrides[r.Metric] = o;
                }
            }
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(overrides)));
            alertStatus.Text = "Saving ...";
            Dictionary<string, object> cfg;
            try
            {
                cfg = Json.Parse(await Ssh.RunJson(server, string.Format("{0} {1} --set-alert-config {2}", Config.Python, Config.RemoteScript, b64)));
            }
            catch (Exception e)
            {
                alertStatus.Text = "Could not save: " + e.Message;
                return;
            }
            if (Json.Get(cfg, "rules") == null)
            {
                alertStatus.Text = Json.Str(cfg, "error") ?? "Could not save.";
                return;
            }
            ShowAlertRules(cfg);
            alertStatus.Text = (reset ? "Back to the defaults" : "Saved") + " at " + DateTime.Now.ToString(Fmt.Tf("HH:mm")) + ". The server uses them from its next reading.";
        }

        static bool ParseBox(TextBox b, out double? v)
        {
            v = null;
            string t = (b.Text ?? "").Trim().TrimEnd('%', '°', 'C', 's');
            if (t == "") return true;
            double d;
            if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out d) || d < 0) return false;
            v = d;
            return true;
        }
    }
}
