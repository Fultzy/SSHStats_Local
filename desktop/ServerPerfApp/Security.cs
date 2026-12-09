using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ServerPerf
{
    /// <summary>
    /// Security window: SSH login settings (with one-click fixes), the firewall (ufw) and which
    /// ports are open. Everything comes from "serverperf-admin security-status" (read-only).
    /// SSH fixes go through "serverperf-admin ssh-set ID on|off": the helper checks the change
    /// with sshd -t, reloads sshd and starts a 3-minute undo timer. The app then logs in again
    /// over a brand-new SSH connection and calls ssh-confirm; if that login fails, the server
    /// puts the old settings back by itself, so a bad change can't lock you out.
    /// </summary>
    partial class MainWindow
    {
        Window securityWindow;
        bool securityShowAll;   // the CI picture opens the "more ports" list

        void ShowSecurity()
        {
            if (securityWindow != null) { securityWindow.Activate(); return; }
            string srv = server;
            var win = ToolWindow("Security - " + srv, 980, 840);
            securityWindow = win;
            win.Closed += (s, e) => securityWindow = null;

            var dock = new DockPanel { Margin = new Thickness(18, 10, 18, 0) };
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var refresh = SmallButton("Refresh", "Read the firewall, open ports and SSH settings again");
            DockPanel.SetDock(refresh, Dock.Right);
            bar.Children.Add(refresh);
            var status = Text("Reading the firewall, open ports and SSH settings ...", 13, Theme.Dim);
            status.TextWrapping = TextWrapping.Wrap;
            bar.Children.Add(status);
            DockPanel.SetDock(bar, Dock.Top);
            dock.Children.Add(bar);
            var body = new ContentControl();
            dock.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 0, 18) });
            win.Content = dock;

            Func<Task> load = null;
            load = async () =>
            {
                refresh.IsEnabled = false;
                status.Foreground = Theme.Dim;
                status.Text = "Reading the firewall, open ports and SSH settings ...";
                var r = await Admin(srv, "security-status");
                refresh.IsEnabled = true;
                if (!IsOk(r))
                {
                    string m = Json.Str(r, "message") ?? "no answer";
                    if (m.Contains("unknown action")) m = "The ServerPerf helper on " + srv + " is too old for this. Update the server (the Update button, or the server update command) and try again.";
                    status.Text = m;
                    status.Foreground = Theme.B(Theme.Red);
                    return;
                }
                status.Text = SecuritySummary(r);
                status.Foreground = Theme.Text;
                body.Content = SecurityContent(r, srv, win, load);
            };
            refresh.Click += async (s, e) => await load();
            win.Show();
            var _ = load();
        }

        // ------------------------------------------------------------ summary
        static int CountState(IEnumerable<object> rows, string state)
        {
            return rows.Count(x => Json.Str(x, "state") == state);
        }

        static string SecuritySummary(Dictionary<string, object> r)
        {
            var ssh = Json.Obj(r, "ssh");
            var rows = Json.Arr(ssh, "checks").Concat(Json.Arr(r, "listeners")).ToList();
            int crit = CountState(rows, "crit"), warn = CountState(rows, "warn"), info = CountState(rows, "info");
            var fw = Json.Obj(r, "firewall");
            bool fwOn = fw != null && Json.Get(fw, "active") is bool && (bool)Json.Get(fw, "active");
            var parts = new List<string>();
            if (!fwOn) parts.Add("the firewall is off");
            if (crit + warn > 0) parts.Add((crit + warn) + " thing" + (crit + warn == 1 ? "" : "s") + " to look at");
            if (info > 0) parts.Add(info + " suggestion" + (info == 1 ? "" : "s"));
            string when = DateTime.Now.ToString(Fmt.Tf("HH:mm"));
            return (parts.Count == 0 ? "All good." : Cap(string.Join(", ", parts)) + ".") + "  (read at " + when + ")";
        }

        static string Cap(string s)
        {
            return string.IsNullOrEmpty(s) ? s : char.ToUpper(s[0]) + s.Substring(1);
        }

        static Color StateDot(string state)
        {
            return state == "crit" ? Theme.Red : state == "warn" ? Theme.Orange : state == "info" ? Theme.Yellow
                : state == "dim" ? Color.FromRgb(0x5a, 0x60, 0x6a) : Theme.Green;
        }

        static Ellipse SecDot(string state)
        {
            return new Ellipse { Width = 9, Height = 9, Fill = Theme.B(StateDot(state)), Margin = new Thickness(2, 6, 10, 0), VerticalAlignment = VerticalAlignment.Top };
        }

        static TextBlock Wrap(string s, double size, Brush b, FontWeight? w = null)
        {
            var t = Text(s, size, b, w);
            t.TextWrapping = TextWrapping.Wrap;
            t.TextTrimming = TextTrimming.None;
            t.VerticalAlignment = VerticalAlignment.Top;
            return t;
        }

        static string ShortTime(string iso)
        {
            DateTime t;
            if (iso != null && DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out t))
                return t.ToLocalTime().ToString(Fmt.Tf("MMM d, HH:mm"), CultureInfo.InvariantCulture);
            return iso;
        }

        // ------------------------------------------------------------ the window's content
        /// <summary>Builds the whole page from one security-status answer. win and reload are null in the CI preview.</summary>
        StackPanel SecurityContent(Dictionary<string, object> r, string srv, Window win, Func<Task> reload)
        {
            var sp = new StackPanel();
            SshSection(sp, Json.Obj(r, "ssh"), srv, win, reload);
            FirewallSection(sp, r);
            return sp;
        }

        void SshSection(StackPanel sp, Dictionary<string, object> ssh, string srv, Window win, Func<Task> reload)
        {
            sp.Children.Add(Section("SSH LOGINS", 14));
            if (ssh == null || Json.Str(ssh, "error") != null)
            {
                sp.Children.Add(Wrap(ssh == null ? "No SSH information." : "Couldn't read sshd's settings: " + Json.Str(ssh, "error"), 13, Theme.B(Theme.Red)));
                return;
            }
            string user = Json.Str(ssh, "user") ?? "you";
            var logins = Json.Obj(ssh, "logins");
            var keyLogin = Json.Obj(logins, "key_login");
            int keys = (int)(Json.Num(ssh, "keys") ?? 0);
            string facts = "You log in as " + user + ". " + keys + " key" + (keys == 1 ? "" : "s") + " in authorized_keys"
                + (keyLogin != null ? "; last key login from " + Json.Str(keyLogin, "from") + " on " + ShortTime(Json.Str(keyLogin, "when")) + "." : "; no key login seen in the last 30 days of logs.");
            int failed = (int)(Json.Num(logins, "failed_24h") ?? 0);
            int pwLogins = (int)(Json.Num(logins, "password_logins") ?? 0);
            facts += "  " + failed + " failed login attempt" + (failed == 1 ? "" : "s") + " in the last 24 hours"
                + (Json.Get(ssh, "fail2ban") is bool && (bool)Json.Get(ssh, "fail2ban") ? " (fail2ban is running)." : ".");
            if (pwLogins > 0)
                facts += "  " + pwLogins + " login" + (pwLogins == 1 ? "" : "s") + " with a password in the last 30 days ("
                    + string.Join(", ", Json.Arr(logins, "password_users").Select(x => Convert.ToString(x))) + ").";
            sp.Children.Add(Wrap(facts, 13, Theme.Title));
            if (Json.Get(ssh, "match_blocks") is bool && (bool)Json.Get(ssh, "match_blocks"))
                sp.Children.Add(Note("sshd's config has Match blocks, so some users or addresses may get different settings than shown here."));
            if (!(Json.Get(ssh, "include_ok") is bool && (bool)Json.Get(ssh, "include_ok")))
                sp.Children.Add(Note("/etc/ssh/sshd_config doesn't include /etc/ssh/sshd_config.d/*.conf, so the app can't change SSH settings on this server."));

            var pending = Json.Obj(ssh, "pending");
            if (pending != null)
            {
                var pb = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
                var undo = SmallButton("Undo now", "Put the SSH settings back the way they were before the last change");
                undo.Tag = "danger";
                DockPanel.SetDock(undo, Dock.Right);
                pb.Children.Add(undo);
                var keep = SmallButton("Keep it", "Logs in again over a new connection; if that works, the change is kept");
                DockPanel.SetDock(keep, Dock.Right);
                pb.Children.Add(keep);
                pb.Children.Add(Wrap("An SSH change is waiting to be confirmed. It undoes itself in about " + Fmt.Span(Json.Num(pending, "left") ?? 0) + " unless a new login works.", 13, Theme.B(Theme.Yellow)));
                sp.Children.Add(pb);
                var pnote = Note();
                sp.Children.Add(pnote);
                undo.Click += async (s, e) => { undo.IsEnabled = keep.IsEnabled = false; SetNote(pnote, await Admin(srv, "ssh-revert")); if (reload != null) await reload(); };
                keep.Click += async (s, e) => { undo.IsEnabled = keep.IsEnabled = false; SetNote(pnote, await Admin(srv, "ssh-confirm")); if (reload != null) await reload(); };
            }

            var grid = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            int row = 0;
            foreach (var c in Json.Arr(ssh, "checks"))
            {
                string id = Json.Str(c, "id"), state = Json.Str(c, "state") ?? "ok", blocked = Json.Str(c, "blocked");
                bool ours = Json.Get(c, "ours") is bool && (bool)Json.Get(c, "ours");
                bool canFix = Json.Get(c, "can_fix") is bool && (bool)Json.Get(c, "can_fix");
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var dot = SecDot(state);
                Grid.SetRow(dot, row);
                grid.Children.Add(dot);

                var mid = new StackPanel { Margin = new Thickness(0, 0, 12, 8) };
                var head = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13.5 };
                head.Inlines.Add(new System.Windows.Documents.Run(Json.Str(c, "title")) { Foreground = Theme.Text, FontWeight = FontWeights.SemiBold });
                head.Inlines.Add(new System.Windows.Documents.Run("    " + Json.Str(c, "value")) { Foreground = Theme.Dim, FontFamily = new FontFamily("Consolas"), FontSize = 12.5 });
                mid.Children.Add(head);
                mid.Children.Add(Wrap(Json.Str(c, "why") + (ours ? "  (set by ServerPerf)" : ""), 12.5, Theme.Dim));
                if (canFix && blocked != null)
                    mid.Children.Add(Wrap("Can't fix from here yet: " + blocked + ".", 12.5, Theme.B(Theme.Yellow)));
                var note = Note();
                note.Margin = new Thickness(0, 2, 0, 0);
                mid.Children.Add(note);
                Grid.SetRow(mid, row);
                Grid.SetColumn(mid, 1);
                grid.Children.Add(mid);

                Button btn = null;
                if (canFix && blocked == null)
                {
                    btn = SmallButton(id == "pubkey" ? "Turn on" : "Fix", "Sets " + Json.Str(c, "want") + " in /etc/ssh/sshd_config.d/01-serverperf.conf");
                    btn.Tag = "on";
                    string cid = id, title = Json.Str(c, "title");
                    btn.Click += async (s, e) => await SshFix(srv, cid, true, SshFixQuestion(cid, srv, user, keyLogin), title, btn, note, win, reload);
                }
                else if (ours && !canFix)
                {
                    btn = SmallButton("Undo", "Remove ServerPerf's line for this setting, so the server's own setting applies again");
                    string cid = id, title = Json.Str(c, "title");
                    btn.Click += async (s, e) => await SshFix(srv, cid, false, "Remove ServerPerf's " + Json.Str(c, "setting") + " line on " + srv
                        + "?\n\nThe server's own setting for it applies again.", title, btn, note, win, reload);
                }
                if (btn != null)
                {
                    btn.VerticalAlignment = VerticalAlignment.Top;
                    Grid.SetRow(btn, row);
                    Grid.SetColumn(btn, 2);
                    grid.Children.Add(btn);
                }
                row++;
            }
            sp.Children.Add(grid);

            var oursList = Json.Arr(ssh, "ours");
            if (oursList.Length > 0)
            {
                var rrow = new DockPanel();
                var reset = SmallButton("Remove all", "Delete /etc/ssh/sshd_config.d/01-serverperf.conf");
                reset.Tag = "danger";
                DockPanel.SetDock(reset, Dock.Right);
                rrow.Children.Add(reset);
                rrow.Children.Add(Wrap("ServerPerf's SSH settings: " + string.Join(", ", oursList.Select(o => Json.Str(o, "setting") + " " + Json.Str(o, "value")))
                    + "  (in /etc/ssh/sshd_config.d/01-serverperf.conf)", 12.5, Theme.Dim));
                sp.Children.Add(rrow);
                var rnote = Note();
                sp.Children.Add(rnote);
                reset.Click += async (s, e) => await SshFix(srv, null, false, "Remove every SSH setting ServerPerf made on " + srv
                    + "?\n\nThe server's own SSH settings apply again (for example, password logins may come back on).", "Remove all", reset, rnote, win, reload);
            }
        }

        static string SshFixQuestion(string id, string srv, string user, Dictionary<string, object> keyLogin)
        {
            string safety = "\n\nRight after the change the app logs in again over a new connection to check it still can. "
                + "If that fails, " + srv + " puts the old setting back by itself within 3 minutes.";
            switch (id)
            {
                case "password":
                    return "Turn off password logins on " + srv + "?\n\nOnly SSH keys will work after this. Your key login as " + user
                        + (keyLogin != null ? " was last seen from " + Json.Str(keyLogin, "from") + " on " + ShortTime(Json.Str(keyLogin, "when")) : "")
                        + ". Any other computer or phone that logs in with a password will be refused until it has a key."
                        + "\n\nsudo on the server still asks for your password as before." + safety;
                case "root":
                    return "Stop root from logging in over SSH on " + srv + "?\n\nYou keep logging in as " + user + " and using sudo." + safety;
                case "empty":
                    return "Refuse logins for accounts with an empty password on " + srv + "?" + safety;
                case "pubkey":
                    return "Turn on SSH key logins on " + srv + "?" + safety;
                case "tries":
                    return "Allow only 3 password or key tries per connection on " + srv + "?\n\nIf you have many keys loaded in your SSH agent, "
                        + "the right one could come after the third try; the app checks your login right after the change." + safety;
                case "x11":
                    return "Turn off X11 forwarding on " + srv + "?\n\nThe app's remote desktop for VMs uses an SSH tunnel, not X11, so it keeps working." + safety;
            }
            return "Change this SSH setting on " + srv + "?" + safety;
        }

        /// <summary>Make one SSH change, then prove a new login still works (which keeps it).</summary>
        async Task SshFix(string srv, string id, bool on, string question, string title, Button btn, TextBlock note, Window win, Func<Task> reload)
        {
            if (!Confirm(question, title, win, on ? "Change it" : "Remove")) return;
            btn.IsEnabled = false;
            note.Foreground = Theme.Dim;
            note.Text = "Changing sshd's settings ...";
            var r = await Admin(srv, id == null ? "ssh-reset" : "ssh-set " + id + (on ? " on" : " off"));
            if (!IsOk(r) || !(Json.Get(r, "pending") is bool && (bool)Json.Get(r, "pending")))
            {
                SetNote(note, r);
                btn.IsEnabled = true;
                return;
            }
            note.Text = "Changed. Checking that a new SSH login still works ...";
            await Task.Delay(1500);
            // Admin() starts a new ssh.exe each time, so this is a brand-new login with the new settings.
            var c = await Admin(srv, "ssh-confirm");
            if (IsOk(c))
            {
                note.Text = Json.Str(r, "message").Split(new[] { ". It undoes" }, StringSplitOptions.None)[0] + ". A new login worked, so it's kept.";
                note.Foreground = Theme.B(Theme.Green);
            }
            else
            {
                note.Text = "A new login didn't work (" + (Json.Str(c, "message") ?? "no answer") + "). Trying to undo it now; if the server can't be reached, "
                    + srv + " puts the old setting back by itself within 3 minutes.";
                note.Foreground = Theme.B(Theme.Red);
                var u = await Admin(srv, "ssh-revert");
                if (IsOk(u)) note.Text = "A new login didn't work, so the change was undone: " + Json.Str(u, "message") + ".";
                Tell(note.Text, title, win);
            }
            if (reload != null) await reload();
        }

        // ------------------------------------------------------------ firewall and ports
        void FirewallSection(StackPanel sp, Dictionary<string, object> r)
        {
            sp.Children.Add(Section("FIREWALL"));
            var fw = Json.Obj(r, "firewall");
            var nft = Json.Obj(r, "nft");
            if (fw == null)
            {
                sp.Children.Add(Wrap("ufw isn't installed" + (nft != null && Json.Arr(nft, "tables").Length > 0
                    ? ". nftables has these tables: " + string.Join(", ", Json.Arr(nft, "tables").Select(x => Convert.ToString(x))) + " (ServerPerf doesn't read them)."
                    : ", and no other firewall rules were found."), 13, Theme.B(Theme.Orange)));
            }
            else
            {
                bool on = Json.Get(fw, "active") is bool && (bool)Json.Get(fw, "active");
                var d = Json.Obj(fw, "defaults");
                var head = new StackPanel { Orientation = Orientation.Horizontal };
                head.Children.Add(SecDot(on ? "ok" : "warn"));
                head.Children.Add(Text(on ? "ufw is on" : "ufw is off", 14, Theme.Text, FontWeights.SemiBold));
                if (on && d != null)
                    head.Children.Add(Text("     new connections from outside: " + (Json.Str(d, "incoming") ?? "?") + " unless a rule allows them;  outgoing: "
                        + (Json.Str(d, "outgoing") ?? "?") + ";  forwarding: " + (Json.Str(d, "routed") ?? "?"), 12.5, Theme.Dim));
                sp.Children.Add(head);
                if (!on)
                    sp.Children.Add(Note("With the firewall off, every port below that listens on the network can be reached by any machine on it. "
                        + "To turn ufw on without cutting off SSH, run these on the server in this order:\n"
                        + "    sudo ufw allow OpenSSH\n    sudo ufw enable"));
            }
            if (Json.Get(r, "docker") is bool && (bool)Json.Get(r, "docker"))
                sp.Children.Add(Note("Docker is installed. Ports that Docker publishes (docker run -p) skip ufw's rules, so check those below."));

            // Ports
            var listeners = Json.Arr(r, "listeners");
            var outside = listeners.Where(l => Json.Str(l, "scope") != "local" && Json.Str(l, "scope") != "bridge").ToList();
            var inside = listeners.Where(l => Json.Str(l, "scope") == "local" || Json.Str(l, "scope") == "bridge").ToList();
            sp.Children.Add(Section("OPEN PORTS  (" + outside.Count + " reachable from the network)"));
            if (listeners.Length == 0) sp.Children.Add(Note("No listening ports found (is ss from iproute2 installed?)."));
            sp.Children.Add(PortGrid(outside.OrderBy(l => Rank(Json.Str(l, "state"))).ThenBy(l => Json.Num(l, "port") ?? 0).ToList()));
            if (inside.Count > 0)
            {
                var more = PortGrid(inside.OrderBy(l => Json.Num(l, "port") ?? 0).ToList());
                more.Visibility = securityShowAll ? Visibility.Visible : Visibility.Collapsed;
                string label = inside.Count + " more that only this server or its VMs and containers can reach";
                var toggle = SmallButton((securityShowAll ? "Hide " : "Show ") + label);
                toggle.HorizontalAlignment = HorizontalAlignment.Left;
                toggle.Margin = new Thickness(0, 10, 0, 0);
                toggle.Click += (s, e) =>
                {
                    bool show = more.Visibility != Visibility.Visible;
                    more.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                    toggle.Content = (show ? "Hide " : "Show ") + label;
                };
                sp.Children.Add(toggle);
                sp.Children.Add(more);
            }

            // Rules
            if (fw != null)
            {
                var rules = Json.Arr(fw, "rules");
                sp.Children.Add(Section("FIREWALL RULES  (" + rules.Length + ")"));
                if (rules.Length == 0) sp.Children.Add(Note("No rules."));
                foreach (var rule in rules)
                {
                    bool vm = Json.Get(rule, "vm_network") is bool && (bool)Json.Get(rule, "vm_network");
                    string state = Json.Str(rule, "state") ?? "ok";
                    string act = Json.Str(rule, "action");
                    var line = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
                    line.Children.Add(SecDot(vm ? "dim" : act == "deny" || act == "reject" ? "dim" : state));
                    var t = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
                    t.Inlines.Add(new System.Windows.Documents.Run(Json.Str(rule, "text")) { Foreground = vm ? Theme.Dim : Theme.Text, FontFamily = new FontFamily("Consolas"), FontSize = 12.5 });
                    if (Json.Str(rule, "note") != null)
                        t.Inlines.Add(new System.Windows.Documents.Run("    " + Json.Str(rule, "note")) { Foreground = state == "info" ? Theme.B(Theme.Yellow) : Theme.Dim, FontSize = 12.5 });
                    line.Children.Add(t);
                    sp.Children.Add(line);
                }
            }
        }

        static int Rank(string state)
        {
            return state == "crit" ? 0 : state == "warn" ? 1 : state == "info" ? 2 : 3;
        }

        static string Verdict(string v)
        {
            switch (v)
            {
                case "allowed": return "allowed from anywhere";
                case "allowed-some": return "allowed for some";
                case "blocked": return "blocked";
                case "open": return "open, no firewall";
                case "unknown": return "other firewall";
                case "local": return "this server only";
                case "vm-network": return "VMs / containers";
            }
            return v ?? "";
        }

        static Grid PortGrid(List<object> rows)
        {
            var g = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            foreach (var w in new[] { 22.0, 96, 150, 170, 170 })
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 160 });
            Action<int, int, UIElement> put = (r, c, e) => { Grid.SetRow(e, r); Grid.SetColumn(e, c); g.Children.Add(e); };
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            string[] heads = { "", "PORT", "PROGRAM", "LISTENS ON", "FIREWALL", "NOTES" };
            for (int i = 1; i < heads.Length; i++)
            {
                var h = Text(heads[i], 10.5, Theme.Dim, FontWeights.SemiBold);
                h.Margin = new Thickness(0, 0, 8, 4);
                put(0, i, h);
            }
            int row = 1;
            foreach (var l in rows)
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                string state = Json.Str(l, "state") ?? "ok", scope = Json.Str(l, "scope");
                put(row, 0, SecDot(scope == "local" || scope == "bridge" ? "dim" : Json.Str(l, "verdict") == "blocked" && state == "ok" ? "dim" : state));
                var port = Text(Json.Str(l, "port") + "/" + Json.Str(l, "proto"), 13, Theme.Text, FontWeights.SemiBold);
                port.VerticalAlignment = VerticalAlignment.Top;
                port.Margin = new Thickness(0, 2, 8, 6);
                port.ToolTip = Json.Str(l, "name");
                put(row, 1, port);
                string prog = Json.Str(l, "process") ?? "?";
                if (Json.Str(l, "name") != null) prog += "  (" + Json.Str(l, "name") + ")";
                var p = Wrap(prog, 12.5, Theme.Title);
                p.Margin = new Thickness(0, 2, 8, 6);
                put(row, 2, p);
                string where = string.Join(", ", Json.Arr(l, "addrs").Select(a => { var s = Convert.ToString(a); return s == "0.0.0.0" || s == "*" ? "all IPv4" : s == "::" ? "all IPv6" : s; }));
                if (Json.Str(l, "iface") != null && scope != "all") where += " (" + Json.Str(l, "iface") + ")";
                var wtb = Wrap(where, 12.5, Theme.Dim);
                wtb.Margin = new Thickness(0, 2, 8, 6);
                put(row, 3, wtb);
                var v = Wrap(Verdict(Json.Str(l, "verdict")), 12.5, state == "ok" ? Theme.Title : Theme.B(StateDot(state)));
                v.ToolTip = Json.Str(l, "rule");
                v.Margin = new Thickness(0, 2, 8, 6);
                put(row, 4, v);
                string notes = string.Join("; ", Json.Arr(l, "notes").Select(x => Convert.ToString(x)));
                if (Json.Str(l, "rule") != null && !notes.Contains("rule")) notes = (notes.Length > 0 ? notes + "; " : "") + "rule: " + Json.Str(l, "rule");
                var n = Wrap(notes, 12.5, state == "ok" ? Theme.Dim : Theme.B(StateDot(state)));
                n.Margin = new Thickness(0, 2, 0, 6);
                put(row, 5, n);
                row++;
            }
            return g;
        }

        // ------------------------------------------------------------ CI picture
        /// <summary>"--preview-security STATUS.json OUT.png": draw the Security window from a saved answer.</summary>
        public static int RenderSecurityPreview(string json, string png)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ServerPerfApp;component/Theme.xaml", UriKind.Relative)
            });
            var w = new MainWindow("you@homelab") { securityShowAll = true };
            var r = Json.Parse(File.ReadAllText(json));
            var top = new StackPanel { Margin = new Thickness(18, 12, 18, 18) };
            top.Children.Add(Wrap(SecuritySummary(r), 13, Theme.Text));
            top.Children.Add(w.SecurityContent(r, "you@homelab", null, null));
            var holder = new Border { Background = Theme.Back, Child = top };
            TextOptions.SetTextFormattingMode(holder, TextFormattingMode.Display);
            Save(holder, 980, 0, png);
            return 0;
        }
    }
}
