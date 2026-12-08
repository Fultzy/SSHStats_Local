using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>
    /// UPS (read through NUT on the server): the Overview card, the Settings
    /// card with setup and the low-battery shutdown limits, the power supply
    /// rows of the iDRAC card, and the Mute button on alert pills.
    /// </summary>
    partial class MainWindow
    {
        static string MinF(double? sec)
        {
            if (sec == null) return "-";
            return sec.Value >= 3600 ? string.Format("{0}h {1:00}m", (int)(sec.Value / 3600), (int)(sec.Value % 3600 / 60))
                : sec.Value >= 60 ? Math.Round(sec.Value / 60) + " min" : Math.Round(sec.Value) + " s";
        }

        // ------------------------------------------------------------ Overview
        Border UpsCard(Dictionary<string, object> up)
        {
            var units = Json.Arr(up, "units").OfType<Dictionary<string, object>>().ToList();
            var first = units.FirstOrDefault(u => !Flag(u, "lost"));
            double? charge = first == null ? null : Json.Num(first, "charge_percent");
            bool onBatt = units.Any(u => Flag(u, "on_battery")), low = units.Any(u => Flag(u, "low_battery"));
            Color head = low ? Theme.Red : onBatt ? Theme.Yellow : units.Count == 0 ? Color.FromRgb(0x8b, 0x93, 0x9e) : Theme.Green;
            StackPanel body;
            var card = G(TitledCard("UPS", charge == null ? null : PctF(charge.Value), head, out body,
                onBatt ? "Power outage: running on battery" : "Battery backup  ·  from NUT on the server"));

            foreach (var u in units)
            {
                string name = Json.Str(u, "name"), model = Json.Str(u, "model") ?? name;
                if (Flag(u, "lost"))
                {
                    body.Children.Add(HealthRow(1, model, "no contact", Json.Str(u, "error") + ". Is its USB cable plugged in?"));
                    continue;
                }
                bool ob = Flag(u, "on_battery"), lb = Flag(u, "low_battery");
                double ok = lb ? 2 : ob || Flag(u, "replace_battery") || Flag(u, "overloaded") ? 1 : 0;
                string state = lb ? "battery low" : ob ? "on battery" : Flag(u, "charging") ? "charging" : "on mains";
                body.Children.Add(HealthRow(ok, model, state, Json.Str(u, "status_text")));
                double? c = Json.Num(u, "charge_percent");
                var bar = MakeBar(c, 8, p => p <= 30 ? Theme.Red : p <= 60 ? Theme.Yellow : Theme.Green);
                bar.Margin = new Thickness(0, 6, 0, 2);
                body.Children.Add(bar);
                double? w = Json.Num(u, "power_watts");
                body.Children.Add(Stats(
                    S("Battery", c == null ? "-" : PctF(c.Value), c == null ? null : Theme.B(c <= 30 ? Theme.Red : c <= 60 ? Theme.Yellow : Theme.Green)),
                    S("Runtime left", MinF(Json.Num(u, "runtime_seconds")), ob ? Theme.B(Theme.Yellow) : null),
                    S("Load", Json.Num(u, "load_percent") == null ? "-" : PctF(Json.Num(u, "load_percent").Value)
                        + (w == null ? "" : "  " + (Flag(u, "power_estimated") ? "~" : "") + WattF(w.Value))),
                    S("Input", Json.Num(u, "input_voltage") == null ? "-" : Fmt.Num(Json.Num(u, "input_voltage"), "0") + " V")));
                if (Flag(u, "replace_battery"))
                    body.Children.Add(HealthRow(1, "Battery", "replace", "The UPS says its battery is worn out"));
            }
            if (units.Count == 0)
            {
                var t = Text("No UPS found. Plug the UPS's USB cable into the server, then press Set up in Settings > UPS.", 13, Theme.Dim);
                t.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(t);
            }

            var plan = Text(ShutdownPlan(up), 12, Theme.Dim);
            plan.TextWrapping = TextWrapping.Wrap;
            plan.Margin = new Thickness(0, 10, 0, 0);
            if (units.Count > 0 && Json.Str(up, "monitor") != null && Json.Str(up, "monitor") != "active")
            {
                plan.Text = "No automatic shutdown: NUT's monitor (nut-monitor) is " + Json.Str(up, "monitor") + ". Press Set up in Settings > UPS.";
                plan.Foreground = Theme.B(Theme.Yellow);
            }
            body.Children.Add(plan);
            foreach (var e in Json.Arr(up, "errors").OfType<string>())
            {
                if (units.Count > 0) break;
                var t = Text(e, 12, Theme.Dim);
                t.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(t);
            }
            return card;
        }

        static string ShutdownPlan(Dictionary<string, object> up)
        {
            var sd = Json.Obj(up, "shutdown");
            if (sd == null || !Flag(sd, "managed"))
                return "Safe shutdown: as set up by hand in /etc/nut on the server.";
            string when = string.Format("at {0}% battery or {1} left", Fmt.Num(Json.Num(sd, "charge"), "0"), MinF(Json.Num(sd, "runtime")));
            return Flag(sd, "stop_instances")
                ? "Safe shutdown " + when + ": VMs and containers stop first (up to " + Fmt.Num(Json.Num(sd, "instance_timeout"), "0") + " s), then the server powers off."
                : "Safe shutdown " + when + ": the server powers off.";
        }

        // ------------------------------------------------------------ iDRAC card: power supplies
        static void AddPsuRows(StackPanel body, Dictionary<string, object> ip)
        {
            var psus = Json.Arr(ip, "psus").OfType<Dictionary<string, object>>().ToList();
            if (psus.Count == 0) return;
            var head = Text("POWER SUPPLIES", 11, Theme.Dim, FontWeights.SemiBold);
            head.Margin = new Thickness(0, 10, 0, 2);
            body.Children.Add(head);
            foreach (var p in psus)
            {
                double ok = Json.Num(p, "ok") ?? 0;
                string state = Flag(p, "ac_lost") ? "no power" : !Flag(p, "present") ? "not present" : ok >= 2 ? "failed" : ok >= 1 ? "check" : "OK";
                body.Children.Add(HealthRow(ok, Json.Str(p, "name"), state,
                    Flag(p, "ac_lost") ? "cord unplugged or outlet dead" : Json.Str(p, "text")));
            }
            var red = Json.Obj(ip, "psu_redundancy");
            if (red != null && (Json.Num(red, "ok") ?? 0) > 0 && psus.Count(p => Flag(p, "present")) > 1)
                body.Children.Add(HealthRow(1, "Redundancy", "lost", "running on one power supply"));
        }

        // ------------------------------------------------------------ alert pills: Mute / Unmute
        UIElement MuteButton(string key, string level, string message, bool mute)
        {
            var b = new Button
            {
                Content = mute ? "Mute" : "Unmute", FontSize = 12, Padding = new Thickness(10, 2, 10, 3),
                Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = mute ? "A known problem? Stop alerting about it until it gets worse or is fixed."
                               : "Alert about this again",
            };
            b.Click += async (s, e) =>
            {
                string srv = server;
                if (string.IsNullOrEmpty(srv) || string.IsNullOrEmpty(key)) return;
                if (mute && !Confirm("Mute this alert?\n\n" + message + "\n\nIt stops alerting here, in the tray and on Discord while it stays like this. "
                    + "It alerts again if it gets worse, and once it is fixed the mute is dropped, so the same problem coming back later alerts as usual.",
                    "Mute alert", null, "Mute"))
                    return;
                b.IsEnabled = false;
                Dictionary<string, object> r;
                try
                {
                    r = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --mute-alert {2} {3}",
                        Config.Python, Config.RemoteScript, ShQ(key), mute ? (level == "crit" ? "crit" : "warn") : "off")));
                }
                catch (Exception ex)
                {
                    r = new Dictionary<string, object> { { "ok", false }, { "error", ex.Message.Contains("unrecognized arguments")
                        ? "The server script is too old for muting. Update it with the server command." : ex.Message } };
                }
                if (!IsOk(r))
                {
                    b.IsEnabled = true;
                    Confirm(Json.Str(r, "error") ?? "Could not change the mute.", "Mute alert", null, "OK");
                }
            };
            return b;
        }

        // ------------------------------------------------------------ Settings: Muted alerts
        readonly StackPanel mutedRows = new StackPanel();
        string mutedSig;

        Border BuildMutedCard()
        {
            StackPanel body;
            var card = TitledCard("Muted alerts", null, Theme.Green, out body,
                "Known problems you muted. They stay quiet until they get worse or are fixed. Saved on the server.");
            body.Children.Add(mutedRows);
            SetMuted(new List<Dictionary<string, object>>());
            FlowPanel.SetWide(card, true);
            return card;
        }

        /// <summary>Redraws the Muted alerts card when the list changes (not on every reading, so clicks aren't lost).</summary>
        void SetMuted(List<Dictionary<string, object>> muted)
        {
            string sig = string.Join("\n", muted.Select(m => Json.Str(m, "key") + "|" + Json.Str(m, "level") + "|" + Json.Str(m, "message")));
            if (sig == mutedSig) return;
            mutedSig = sig;
            mutedRows.Children.Clear();
            if (muted.Count == 0)
            {
                mutedRows.Children.Add(Text("Nothing is muted. Use the Mute button on an alert at the top of the Overview.", 13, Theme.Dim));
                return;
            }
            foreach (var m in muted)
            {
                var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
                var b = MuteButton(Json.Str(m, "key"), "off", null, false);
                DockPanel.SetDock(b, Dock.Right);
                row.Children.Add(b);
                bool crit = Json.Str(m, "level") == "crit";
                var dot = SevDot(crit ? 2 : 1, 10);
                DockPanel.SetDock(dot, Dock.Left);
                row.Children.Add(dot);
                var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                tb.Inlines.Add(new System.Windows.Documents.Run(Json.Str(m, "message") ?? Json.Str(m, "key")) { FontSize = 14, Foreground = Theme.Text });
                tb.Inlines.Add(new System.Windows.Documents.Run("   " + (crit ? "critical" : "warning") + ", muted since "
                    + Fmt.Local(Json.Num(m, "since") ?? 0).ToString(Fmt.Tf("ddd HH:mm"))) { FontSize = 12, Foreground = Theme.Dim });
                row.Children.Add(tb);
                mutedRows.Children.Add(row);
            }
        }

        // ------------------------------------------------------------ Settings: UPS and safe shutdown
        readonly TextBlock upsState = Text("", 13, Theme.Dim);
        readonly TextBlock upsNote = Text("", 13, Theme.Dim);
        readonly TextBox upsCharge = new TextBox { Width = 70, Margin = new Thickness(6, 2, 14, 2) };
        readonly TextBox upsRuntime = new TextBox { Width = 70, Margin = new Thickness(6, 2, 14, 2) };
        readonly TextBox upsTimeout = new TextBox { Width = 70, Margin = new Thickness(6, 2, 0, 2) };
        readonly TextBox upsLog = new TextBox
        {
            IsReadOnly = true, Height = 140, Visibility = Visibility.Collapsed, FontFamily = new FontFamily("Consolas"), FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
        };
        CheckBox upsStop;
        bool upsFilled, upsBusy;

        Border BuildUpsCard()
        {
            StackPanel body;
            var card = TitledCard("UPS and safe shutdown", null, Theme.Green, out body,
                "Battery backup, read with Network UPS Tools (NUT) on the server. Saved on the server.");
            upsState.TextWrapping = TextWrapping.Wrap;
            body.Children.Add(upsState);

            var setup = new Button { Content = "Set up UPS", Tag = "on", Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = "Installs NUT on the server, finds the UPS on USB and turns on the low-battery shutdown" };
            setup.Click += (s, e) => UpsSetup();
            body.Children.Add(setup);
            body.Children.Add(upsLog);

            var head = Text("SHUT DOWN SAFELY WHEN THE BATTERY GETS LOW", 11, Theme.Dim, FontWeights.SemiBold);
            head.Margin = new Thickness(0, 14, 0, 4);
            body.Children.Add(head);
            var row1 = new WrapPanel();
            row1.Children.Add(Text("At battery %", 13, Theme.Title));
            row1.Children.Add(upsCharge);
            row1.Children.Add(Text("or minutes left", 13, Theme.Title));
            row1.Children.Add(upsRuntime);
            body.Children.Add(row1);
            upsStop = Check("Stop VMs and containers cleanly first", true);
            upsStop.Margin = new Thickness(0, 6, 0, 0);
            body.Children.Add(upsStop);
            var row2 = new WrapPanel { Margin = new Thickness(24, 2, 0, 0) };
            row2.Children.Add(Text("giving them up to (seconds)", 13, Theme.Title));
            row2.Children.Add(upsTimeout);
            body.Children.Add(row2);

            var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            var save = new Button { Content = "Save to server", Tag = "on", Margin = new Thickness(0, 0, 8, 0) };
            save.Click += (s, e) => UpsSave();
            var dry = new Button { Content = "What would happen?", Margin = new Thickness(0, 0, 12, 0),
                ToolTip = "Lists what a low-battery shutdown would stop right now, without doing anything" };
            dry.Click += (s, e) => UpsDryRun();
            buttons.Children.Add(save);
            buttons.Children.Add(dry);
            body.Children.Add(buttons);
            upsNote.TextWrapping = TextWrapping.Wrap;
            upsNote.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(upsNote);
            var hint = Text("After the server powers off, NUT tells the UPS to switch off too, so the server starts again by itself when mains "
                + "power returns. For that, set \"AC Power Recovery\" to On in the iDRAC (or BIOS).", 12, Theme.Dim);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(hint);
            FlowPanel.SetWide(card, true);
            return card;
        }

        void ShowUpsSettings()
        {
            var up = lastSample == null ? null : Json.Obj(lastSample, "ups");
            if (up == null)
            {
                upsState.Text = lastSample == null ? "Waiting for the server ..." : "NUT isn't installed on the server yet, so no UPS is shown. "
                    + "Plug the UPS's USB cable into the server, then press Set up UPS.";
            }
            else
            {
                var units = Json.Arr(up, "units").OfType<Dictionary<string, object>>().ToList();
                upsState.Text = units.Count == 0 ? "NUT is installed, but no UPS is set up. Plug in its USB cable and press Set up UPS."
                    : string.Join("\n", units.Select(u => (Json.Str(u, "model") ?? Json.Str(u, "name")) + ": "
                        + (Flag(u, "lost") ? Json.Str(u, "error") : Json.Str(u, "status_text")))) + "\n" + ShutdownPlan(up);
            }
            if (upsFilled) return;
            var sd = up == null ? null : Json.Obj(up, "shutdown");
            upsCharge.Text = Fmt.Num(Json.Num(sd, "charge") ?? 30, "0");
            upsRuntime.Text = Fmt.Num((Json.Num(sd, "runtime") ?? 300) / 60.0, "0.#");
            upsTimeout.Text = Fmt.Num(Json.Num(sd, "instance_timeout") ?? 90, "0");
            upsStop.IsChecked = sd == null || !(Json.Get(sd, "stop_instances") is bool) || Flag(sd, "stop_instances");
            upsFilled = up != null;
        }

        async void UpsSetup()
        {
            string srv = server;
            if (string.IsNullOrEmpty(srv) || upsBusy) return;
            if (!Confirm("Set up the UPS on " + srv + "?\n\nThis installs Network UPS Tools (NUT), looks for a UPS on USB and turns on the "
                + "low-battery shutdown with the limits below. A NUT setup you made by hand is left as it is.", "Set up UPS", null, "Set up"))
                return;
            upsBusy = true;
            upsLog.Visibility = Visibility.Visible;
            upsLog.Clear();
            upsNote.Text = "Setting up ...";
            upsNote.Foreground = Theme.Text;
            Dictionary<string, object> res;
            try
            {
                string json = await Ssh.RunLines(srv, AdminCmd + "ups-setup", line => Dispatcher.BeginInvoke(new Action(() =>
                {
                    upsLog.AppendText(line + Environment.NewLine);
                    upsLog.ScrollToEnd();
                })));
                res = Json.Parse(json);
            }
            catch (Exception ex)
            {
                res = new Dictionary<string, object> { { "ok", false }, { "message", ex.Message.Contains("unknown action")
                    ? "The server helper is too old for this. Run the server update command first:\n" + string.Format(ServerUpdateCmd, srv)
                    : AdminError(ex.Message, srv) } };
            }
            upsBusy = false;
            bool ok = IsOk(res);
            upsNote.Text = Json.Str(res, "message") ?? "no answer";
            upsNote.Foreground = Theme.B(ok ? Theme.Green : Theme.Red);
            if (ok && Json.Get(res, "managed") == null) UpsSave(true);   // apply the limits shown here
            if (ok && srv == server) Connect();   // the collector picks up the UPS
        }

        async void UpsSave(bool quiet = false)
        {
            string srv = server;
            if (string.IsNullOrEmpty(srv)) return;
            double charge, mins, timeout;
            var inv = CultureInfo.InvariantCulture;
            if (!double.TryParse(upsCharge.Text.Trim(), NumberStyles.Float, inv, out charge) || charge < 10 || charge > 90 ||
                !double.TryParse(upsRuntime.Text.Trim(), NumberStyles.Float, inv, out mins) || mins < 1 || mins > 60 ||
                !double.TryParse(upsTimeout.Text.Trim(), NumberStyles.Float, inv, out timeout) || timeout < 30 || timeout > 600)
            {
                upsNote.Text = "Battery 10-90 %, minutes 1-60, and 30-600 seconds for the VMs.";
                upsNote.Foreground = Theme.B(Theme.Red);
                return;
            }
            if (!quiet) { upsNote.Text = "Saving ..."; upsNote.Foreground = Theme.Text; }
            var r = await Admin(srv, string.Format(inv, "ups-settings {0:0} {1:0} {2} {3:0}", charge, mins * 60, upsStop.IsChecked == true ? "on" : "off", timeout));
            string msg = Json.Str(r, "message") ?? "no answer";
            if (msg.Contains("unknown action")) msg = "The server helper is too old for this. Run the server update command first.";
            upsNote.Text = (quiet ? upsNote.Text + "\n" : "") + (IsOk(r) ? "Saved: " : "") + msg;
            upsNote.Foreground = Theme.B(IsOk(r) ? Theme.Green : Theme.Red);
        }

        async void UpsDryRun()
        {
            string srv = server;
            if (string.IsNullOrEmpty(srv)) return;
            upsNote.Text = "Checking ...";
            upsNote.Foreground = Theme.Text;
            var r = await Admin(srv, "ups-shutdown --dry-run");
            string msg = Json.Str(r, "message") ?? "no answer";
            if (msg.Contains("unknown action")) msg = "The server helper is too old for this. Run the server update command first.";
            upsNote.Text = msg;
            upsNote.Foreground = IsOk(r) ? Theme.Text : Theme.B(Theme.Red);
        }
    }
}
