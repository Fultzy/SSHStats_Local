using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>The Install agent window for a VM. Linux: checks the incus agent and, when it's missing, shows
    /// the one line to paste inside the VM (full stats and the Shell button need it). Windows: checks the
    /// ServerPerf reporter (Windows' own memory, processes and disk use) and installs it through the incus
    /// agent when one runs, or shows the PowerShell to paste inside Windows. Check again repeats the check.</summary>
    partial class MainWindow
    {
        void ShowAgentSetup(string name, bool windows)
        {
            if (!SafeName.IsMatch(name ?? "")) return;
            string srv = server;
            var win = ToolWindow((windows ? "Install reporter - " : "Install agent - ") + name, 760, 640);
            var sp = new StackPanel { Margin = new Thickness(18) };
            win.Content = new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

            var intro = Text(windows
                ? "Windows doesn't tell the server how much memory it really uses, so the card shows what the VM holds on the server. "
                  + "The ServerPerf reporter is a small background task inside Windows that reports its own memory, processes and disk use "
                  + "to the server (port 47391, local network only)."
                : "The incus agent runs inside the VM. With it the card shows the VM's own memory and processes, and the Shell button works.",
                13, Theme.Dim);
            intro.TextWrapping = TextWrapping.Wrap;
            sp.Children.Add(intro);

            var status = Text("", 13, Theme.Text);
            status.TextWrapping = TextWrapping.Wrap;
            status.Margin = new Thickness(0, 12, 0, 0);
            sp.Children.Add(status);
            var progress = new ProgressBar { Height = 4, Margin = new Thickness(0, 8, 0, 0), IsIndeterminate = true,
                Foreground = Theme.B(Theme.Accent), Background = Theme.ChartBack, BorderThickness = new Thickness(0) };
            sp.Children.Add(progress);

            Func<double, TextBox> box = h => new TextBox
            {
                IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Height = h,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Theme.ChartBack, Foreground = Theme.Text,
                BorderBrush = Theme.CardEdge, Padding = new Thickness(8), Margin = new Thickness(0, 8, 0, 0),
            };
            var cmds = box(windows ? 220 : 90);
            cmds.Visibility = Visibility.Collapsed;
            sp.Children.Add(cmds);

            var btns = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            var copy = SmallButton(windows ? "Copy script" : "Copy command", "Copy it, then paste it inside " + name);
            copy.Click += (s, e) => { try { Clipboard.SetText(cmds.Text ?? ""); copy.Content = "Copied"; } catch (Exception) { } };
            var desk = SmallButton("Open desktop", "Open " + name + "'s desktop to paste it there");
            desk.Click += (s, e) =>
            {
                var inst = Json.Arr(lastSample, "instances").FirstOrDefault(x => Json.Str(x, "name") == name);
                string u = Json.Str(inst, "rdp_user");
                if (u != null) OpenDesktop(name, Json.Str(inst, "ipv4"), u);
            };
            var again = SmallButton("Check again");
            again.Tag = "on";
            foreach (var b in new[] { copy, desk, again }) { b.Visibility = Visibility.Collapsed; btns.Children.Add(b); }
            sp.Children.Add(btns);

            var log = box(140);
            sp.Children.Add(log);

            Action run = null;
            run = async () =>
            {
                again.IsEnabled = false;
                progress.Visibility = Visibility.Visible;
                status.Foreground = Theme.Text;
                status.Text = "Checking ...";
                log.Clear();
                Dictionary<string, object> res;
                try
                {
                    string json = await Ssh.RunStream(srv, Config.Python + " " + Config.RemoteScript + " --agent-setup " + name, null,
                        pr => Dispatcher.BeginInvoke(new Action(() =>
                        {
                            log.AppendText((Json.Str(pr, "line") ?? "") + Environment.NewLine);
                            log.ScrollToEnd();
                            if (Json.Str(pr, "step") != null) status.Text = Json.Str(pr, "step") + " ...";
                        })));
                    res = Json.Parse(json);
                }
                catch (Exception ex)
                {
                    res = new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
                }
                progress.Visibility = Visibility.Collapsed;
                again.IsEnabled = true;
                again.Visibility = Visibility.Visible;
                bool ok = IsOk(res);
                string m = Json.Str(res, "message") ?? "no answer";
                if (m.Contains("unrecognized arguments")) m = "The server script is too old for this. Run the server update command.";
                string c = Json.Str(res, "commands");
                bool done = ok && c == null;
                status.Text = m;
                status.Foreground = Theme.B(!ok ? Theme.Red : done ? Theme.Green : Theme.Yellow);
                cmds.Text = c ?? "";
                cmds.Visibility = copy.Visibility = c != null ? Visibility.Visible : Visibility.Collapsed;
                copy.Content = windows ? "Copy script" : "Copy command";
                var inst = Json.Arr(lastSample, "instances").FirstOrDefault(x => Json.Str(x, "name") == name);
                desk.Visibility = c != null && Json.Str(inst, "rdp_user") != null ? Visibility.Visible : Visibility.Collapsed;
                if (done) instNotes[name] = Tuple.Create(m, Theme.Green, DateTime.Now.AddSeconds(15));
            };
            again.Click += (s, e) => run();
            win.Show();
            run();
        }
    }
}
