using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>The Updates window: what's waiting, install it all with live apt output, then offer a restart.</summary>
    partial class MainWindow
    {
        Window updatesWindow;

        void ShowUpdates()
        {
            if (updatesWindow != null) { updatesWindow.Activate(); return; }
            string srv = server;
            var win = ToolWindow("Updates on " + srv, 900, 660);
            updatesWindow = win;
            bool running = false;

            var dock = new DockPanel { Margin = new Thickness(14) };
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var status = Text("Checking what's waiting ...", 14, Theme.Text, FontWeights.SemiBold);
            status.VerticalAlignment = VerticalAlignment.Center;
            status.TextWrapping = TextWrapping.Wrap;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            var install = SmallButton("Install updates", "apt-get update, then apt-get upgrade, on the server");
            install.IsEnabled = false;
            install.Tag = "on";
            var restart = SmallButton("Restart server", "Restart the server in 1 minute");
            restart.Visibility = Visibility.Collapsed;
            var cancel = SmallButton("Cancel restart");
            cancel.Visibility = Visibility.Collapsed;
            buttons.Children.Add(install);
            buttons.Children.Add(restart);
            buttons.Children.Add(cancel);
            DockPanel.SetDock(buttons, Dock.Right);
            bar.Children.Add(buttons);
            bar.Children.Add(status);
            DockPanel.SetDock(bar, Dock.Top);
            dock.Children.Add(bar);

            var step = Text("", 12.5, Theme.Dim);
            step.TextTrimming = TextTrimming.CharacterEllipsis;
            step.Margin = new Thickness(0, 0, 0, 6);
            DockPanel.SetDock(step, Dock.Top);
            dock.Children.Add(step);
            var progress = new ProgressBar { Height = 4, Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed,
                Foreground = Theme.B(Theme.Accent), Background = Theme.ChartBack, BorderThickness = new Thickness(0) };
            DockPanel.SetDock(progress, Dock.Top);
            dock.Children.Add(progress);

            var box = new TextBox
            {
                IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12.5, TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge, Padding = new Thickness(8),
            };
            dock.Children.Add(box);
            win.Content = dock;

            Action<bool> offerRestart = need =>
            {
                restart.Visibility = need ? Visibility.Visible : Visibility.Collapsed;
            };

            // 1. What's waiting
            Func<Task> check = async () =>
            {
                try
                {
                    var res = Json.Parse(await Ssh.RunJson(srv, Config.Python + " " + Config.RemoteScript + " --upgradable"));
                    var pk = Json.Arr(res, "packages");
                    int sec = pk.Count(p => Json.Get(p, "security") is bool && (bool)Json.Get(p, "security"));
                    status.Text = pk.Length == 0 ? "Nothing waiting (as of the last package list refresh)."
                        : pk.Length + " update" + (pk.Length == 1 ? "" : "s") + " waiting" + (sec > 0 ? ", " + sec + " security" : "") + ".";
                    box.Text = string.Join(Environment.NewLine, pk
                        .OrderBy(p => Json.Get(p, "security") is bool && (bool)Json.Get(p, "security") ? 0 : 1).ThenBy(p => Json.Str(p, "name"))
                        .Select(p => string.Format("{0,-40} {1}  ->  {2}{3}", Json.Str(p, "name"), Json.Str(p, "from"), Json.Str(p, "to"),
                            Json.Get(p, "security") is bool && (bool)Json.Get(p, "security") ? "   (security)" : "")));
                    step.Text = "Install refreshes the package lists first, so it may find a few more.";
                    install.IsEnabled = true;
                    offerRestart(Json.Get(res, "reboot_required") is bool && (bool)Json.Get(res, "reboot_required"));
                }
                catch (Exception e)
                {
                    status.Text = e.Message.Contains("unrecognized arguments") ? "The server script is too old for this. Run the server update command." : e.Message;
                    status.Foreground = Theme.B(Theme.Red);
                    install.IsEnabled = true;
                }
            };

            // 2. Install, streaming apt's output
            var stepRe = new Regex(@"^(Get:\d+|Unpacking|Setting up|Preparing to unpack|Processing triggers|Reading|Building|Calculating|Fetched|Hit:\d+|\$ )");
            install.Click += async (s, e) =>
            {
                if (!Confirm("Install all waiting updates on " + srv + "?\n\nServices that get updated may restart for a moment. "
                    + "If you close this window, the install keeps going on the server.", "Install updates", win))
                    return;
                running = true;
                install.IsEnabled = false;
                restart.Visibility = Visibility.Collapsed;
                status.Foreground = Theme.Text;
                status.Text = "Installing updates ...";
                progress.IsIndeterminate = true;
                progress.Visibility = Visibility.Visible;
                box.Clear();
                Dictionary<string, object> res;
                try
                {
                    string json = await Ssh.RunLines(srv, AdminCmd + "install-updates", line => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (box.LineCount > 5000) box.Text = box.Text.Substring(box.Text.Length / 2);
                        box.AppendText(line + Environment.NewLine);
                        box.ScrollToEnd();
                        if (stepRe.IsMatch(line)) step.Text = line;
                    })));
                    res = Json.Parse(json);
                }
                catch (Exception ex)
                {
                    res = new Dictionary<string, object> { { "ok", false }, { "message", AdminError(ex.Message, srv) } };
                }
                running = false;
                progress.Visibility = Visibility.Collapsed;
                bool ok = IsOk(res);
                status.Text = ok ? "Done: " + Json.Str(res, "message") + "." : Json.Str(res, "message") ?? "no answer";
                status.Foreground = Theme.B(ok ? Theme.Green : Theme.Red);
                step.Text = ok ? "Full output is also on the server in /var/log/serverperf-admin.log" : step.Text;
                install.IsEnabled = true;
                bool reboot = Json.Get(res, "reboot_required") is bool && (bool)Json.Get(res, "reboot_required");
                offerRestart(reboot);
                if (ok && reboot && Confirm("The updates need a restart of " + srv + " to finish.\n\nRestart it now? "
                    + "It goes down in 1 minute, and everything on it (VMs and containers too) stops until it is back.", "Restart needed", win, "Restart now"))
                    await RestartServer(srv, status, cancel, win);
            };

            restart.Click += async (s, e) =>
            {
                if (Confirm("Restart " + srv + " in 1 minute?\n\nEverything on it (VMs and containers too) stops until it is back.", "Restart server", win))
                    await RestartServer(srv, status, cancel, win);
            };
            cancel.Click += async (s, e) =>
            {
                var r = await Admin(srv, "cancel-shutdown");
                status.Text = IsOk(r) ? "Restart cancelled." : Json.Str(r, "message");
                status.Foreground = Theme.B(IsOk(r) ? Theme.Green : Theme.Red);
                if (IsOk(r)) cancel.Visibility = Visibility.Collapsed;
            };

            win.Closing += (s, e) =>
            {
                if (running && !Confirm("The updates keep installing on the server; you just won't see the progress here.\n\nClose anyway?", "Updates running", win, "Close"))
                    e.Cancel = true;
            };
            win.Closed += (s, e) => updatesWindow = null;
            win.Show();
            var _ = check();
        }

        async Task RestartServer(string srv, TextBlock status, Button cancel, Window owner)
        {
            var r = await Admin(srv, "reboot");
            bool ok = IsOk(r);
            status.Text = ok ? "Restarting in 1 minute. The app reconnects by itself once the server is back." : Json.Str(r, "message");
            status.Foreground = Theme.B(ok ? Theme.Yellow : Theme.Red);
            if (ok) cancel.Visibility = Visibility.Visible;
            else Tell(status.Text, "Restart", owner);
        }
    }
}
