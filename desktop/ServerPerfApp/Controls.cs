using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>Server controls: instance actions, terminals, and the small helpers they share.</summary>
    partial class MainWindow
    {
        // Per-instance note shown on its card while an action runs or just finished.
        readonly Dictionary<string, Tuple<string, Color, DateTime>> instNotes = new Dictionary<string, Tuple<string, Color, DateTime>>();

        static Button SmallButton(string text, string tip = null)
        {
            return new Button { Content = text, ToolTip = tip, FontSize = 12, Padding = new Thickness(10, 3, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
        }

        /// <summary>Buttons for one instance: Start, or Stop / Restart / Snapshot / Shell.</summary>
        UIElement InstanceButtons(object i)
        {
            string name = Json.Str(i, "name"), source = Json.Str(i, "source") ?? "incus";
            bool running = Json.Str(i, "status") == "running";
            var row = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            Tuple<string, Color, DateTime> note;
            bool busy = instNotes.TryGetValue(name, out note) && note.Item3 == DateTime.MaxValue;
            Action<string, string> add = (label, action) =>
            {
                var b = SmallButton(label);
                b.IsEnabled = !busy;
                b.Click += (s, e) => RunInstanceAction(action, name, source);
                row.Children.Add(b);
            };
            if (!running) add("Start", "start");
            else
            {
                add("Stop", "stop");
                add("Restart", "restart");
            }
            if (source == "incus" || source == "lxd")
            {
                int n = Json.Arr(i, "snapshots").Length;
                var sn = SmallButton("Snapshots" + (n > 0 ? " (" + n + ")" : ""), "Take, restore or delete snapshots of " + name);
                sn.IsEnabled = !busy;
                sn.Click += (s, e) => ShowSnapshots(name, source);
                row.Children.Add(sn);
            }
            string rdpUser = Json.Str(i, "rdp_user");
            if (running && rdpUser == null && source == "incus" && Json.Str(i, "type") == "vm")
            {
                bool isWindows = Json.Str(i, "os") == "windows";
                var setup = SmallButton("Set up desktop", isWindows ? "Turn on Remote Desktop in " + name + " so the Desktop button can open it"
                    : "Install Remote Desktop (xrdp) inside " + name + " so the Desktop button can open it");
                setup.Click += (s, e) => ShowDesktopSetup(name, isWindows);
                row.Children.Add(setup);
            }
            if (running && rdpUser != null)
            {
                var dk = SmallButton("Desktop", "Open " + name + "'s desktop in Windows Remote Desktop (sign in as " + rdpUser + ")");
                dk.Click += (s, e) => OpenDesktop(name, Json.Str(i, "ipv4"), rdpUser);
                row.Children.Add(dk);
            }
            bool isVm = source == "incus" && Json.Str(i, "type") == "vm";
            bool winVm = Json.Str(i, "os") == "windows";
            bool noAgent = Json.Get(i, "agent") is bool && !(bool)Json.Get(i, "agent");
            bool noReporter = Json.Get(i, "reporter") is bool && !(bool)Json.Get(i, "reporter");
            if (running && isVm && (winVm ? noReporter : noAgent))
            {
                var ag = SmallButton("Install agent", winVm
                    ? "Install the ServerPerf reporter inside " + name + " so the card shows Windows' own memory, processes and disk use"
                    : "Install the incus agent inside " + name + " for full stats and the Shell button");
                ag.Click += (s, e) => ShowAgentSetup(name, winVm);
                row.Children.Add(ag);
            }
            if (running && !(isVm && noAgent))
            {
                var sh = SmallButton("Shell", "Open a terminal inside " + name);
                sh.Click += (s, e) => OpenInstanceShell(name, source);
                row.Children.Add(sh);
            }
            row.Children.Add(MoreButton(i, busy));
            if (note != null && (note.Item3 == DateTime.MaxValue || note.Item3 > DateTime.Now))
            {
                var t = Text(note.Item1, 12, Theme.B(note.Item2));
                t.TextWrapping = TextWrapping.Wrap;
                t.Margin = new Thickness(2, 4, 0, 0);
                var sp = new StackPanel();
                sp.Children.Add(row);
                sp.Children.Add(t);
                return sp;
            }
            return row;
        }

        static readonly System.Text.RegularExpressions.Regex SafeName =
            new System.Text.RegularExpressions.Regex(@"^[A-Za-z0-9][A-Za-z0-9._-]*(/[A-Za-z0-9][A-Za-z0-9._-]*)?$");

        static readonly HashSet<string> KnownSources = new HashSet<string> { "incus", "lxd", "docker", "podman" };

        async void RunInstanceAction(string action, string name, string source)
        {
            string srv = server;
            if (!SafeName.IsMatch(name ?? "") || !KnownSources.Contains(source)) return;
            if (action == "stop" && !Confirm("Stop " + name + "?\n\nAnything running inside it stops too. It gets 60 seconds to shut down cleanly.", "Stop"))
                return;
            if (action == "restart" && !Confirm("Restart " + name + "?", "Restart"))
                return;
            if (action == "force-stop" && !Confirm("Force stop " + name + "?\n\nThis cuts it off like pulling the plug. Unsaved work inside is lost.", "Force stop"))
                return;
            string doing = new Dictionary<string, string> { { "start", "Starting" }, { "stop", "Stopping" }, { "restart", "Restarting" },
                { "snapshot", "Taking a snapshot of" }, { "force-stop", "Force stopping" } }[action];
            instNotes[name] = Tuple.Create(doing + " " + name + " ...", Theme.Yellow, DateTime.MaxValue);
            if (lastSample != null) RenderInstances(lastSample);
            Dictionary<string, object> res;
            try
            {
                res = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --instance {2} {3} --source {4}",
                    Config.Python, Config.RemoteScript, action, name, source)));
            }
            catch (Exception e)
            {
                res = new Dictionary<string, object> { { "ok", false }, { "message", e.Message } };
            }
            bool ok = Json.Get(res, "ok") is bool && (bool)Json.Get(res, "ok");
            string msg = Json.Str(res, "message") ?? "no answer";
            if (!ok && msg.Contains("unrecognized arguments")) msg = "The server script is too old for this. Update it with the server command.";
            instNotes[name] = Tuple.Create(msg, ok ? Theme.Green : Theme.Red, DateTime.Now.AddSeconds(ok ? 15 : 60));
            if (!ok && (action == "stop" || action == "restart") && Confirm(msg + "\n\nForce stop " + name + " instead?", "Stop failed", null, "Force stop"))
            {
                RunInstanceAction("force-stop", name, source);
                return;
            }
            if (lastSample != null && srv == server) RenderInstances(lastSample);
        }

        void OpenInstanceShell(string name, string source)
        {
            if (!SafeName.IsMatch(name ?? "")) return;
            string remote;
            const string shell = "sh -c 'command -v bash >/dev/null && exec bash -l || exec sh -l'";
            if (source == "docker" || source == "podman") remote = source + " exec -it " + name + " " + shell;
            else
            {
                int slash = name.IndexOf('/');
                string proj = slash > 0 ? " --project " + name.Substring(0, slash) : "";
                string inst = slash > 0 ? name.Substring(slash + 1) : name;
                remote = (source == "lxd" ? "PATH=$PATH:/snap/bin lxc" : "incus") + " exec " + inst + proj + " -- " + shell;
            }
            OpenTerminal(server, remote, name);
        }

        void OpenServerTerminal()
        {
            string srv = server ?? "";
            OpenTerminal(srv, null, srv.Substring(srv.IndexOf('@') + 1));
        }

        /// <summary>Open an interactive SSH session in Windows Terminal (or a console window).</summary>
        void OpenTerminal(string srv, string remoteCmd, string title)
        {
            if (string.IsNullOrEmpty(srv)) return;
            string ssh = Config.SshPath;
            string args = "-t -p " + Config.Port + " " + srv + (string.IsNullOrEmpty(remoteCmd) ? "" : " \"" + remoteCmd.Replace("\"", "\\\"") + "\"");
            try
            {
                string wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\wt.exe");
                if (File.Exists(wt))
                {
                    Process.Start(new ProcessStartInfo(wt, "new-tab --title \"" + title.Replace("\"", "") + "\" \"" + ssh + "\" " + args) { UseShellExecute = false });
                    return;
                }
            }
            catch (Exception) { }
            try
            {
                Process.Start(new ProcessStartInfo(ssh, args) { UseShellExecute = true });
            }
            catch (Exception e)
            {
                Tell("Could not open a terminal: " + e.Message, "Terminal");
            }
        }
    }
}
