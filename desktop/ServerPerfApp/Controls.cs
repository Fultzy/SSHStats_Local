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

        /// <summary>One thing an instance card can do: a button on the card or a line in its ••• menu.</summary>
        class InstAction
        {
            public string Label, Tip;
            public bool Enabled = true;
            public Action Run;
        }

        /// <summary>
        /// The buttons along the bottom of an instance card, on one line: Start or Stop, up to two
        /// more of Desktop / Shell / Snapshots / Restart, and a ••• menu with everything else.
        /// </summary>
        UIElement InstanceButtons(object i)
        {
            string name = Json.Str(i, "name");
            Tuple<string, Color, DateTime> note;
            bool busy = instNotes.TryGetValue(name, out note) && note.Item3 == DateTime.MaxValue;
            var row = InstanceActions(i, busy);
            row.Margin = new Thickness(0, 10, 0, 0);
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

        ActionRow InstanceActions(object i, bool busy)
        {
            string name = Json.Str(i, "name"), source = Json.Str(i, "source") ?? "incus";
            bool running = Json.Str(i, "status") == "running";
            bool incus = source == "incus" || source == "lxd";
            bool isVm = source == "incus" && Json.Str(i, "type") == "vm";
            bool winVm = Json.Str(i, "os") == "windows";
            bool noAgent = Json.Get(i, "agent") is bool && !(bool)Json.Get(i, "agent");
            bool noReporter = Json.Get(i, "reporter") is bool && !(bool)Json.Get(i, "reporter");
            string rdpUser = Json.Str(i, "rdp_user");

            InstAction power = running
                ? new InstAction { Label = "Stop", Tip = "Shut " + name + " down cleanly", Enabled = !busy, Run = () => RunInstanceAction("stop", name, source) }
                : new InstAction { Label = "Start", Tip = "Start " + name, Enabled = !busy, Run = () => RunInstanceAction("start", name, source) };
            // The rest, most useful first: the first two that apply become buttons, the others go in the menu.
            var rest = new List<InstAction>();
            if (running && rdpUser != null)
                rest.Add(new InstAction { Label = "Desktop", Tip = "Open " + name + "'s desktop in Windows Remote Desktop (sign in as " + rdpUser + ")",
                    Run = () => OpenDesktop(name, Json.Str(i, "ipv4"), rdpUser) });
            if (running && !(isVm && noAgent))
                rest.Add(new InstAction { Label = "Shell", Tip = "Open a terminal inside " + name, Run = () => OpenInstanceShell(name, source) });
            if (incus)
            {
                int n = Json.Arr(i, "snapshots").Length;
                rest.Add(new InstAction { Label = "Snapshots" + (n > 0 ? " (" + n + ")" : ""), Tip = "Take, restore or delete snapshots of " + name,
                    Enabled = !busy, Run = () => ShowSnapshots(name, source) });
            }
            if (running)
                rest.Add(new InstAction { Label = "Restart", Tip = "Restart " + name + " (asks first)", Enabled = !busy, Run = () => RunInstanceAction("restart", name, source) });
            if (running && rdpUser == null && isVm)
                rest.Add(new InstAction { Label = "Set up desktop...", Tip = winVm ? "Turn on Remote Desktop in " + name + " so the Desktop button can open it"
                    : "Install Remote Desktop (xrdp) inside " + name + " so the Desktop button can open it", Run = () => ShowDesktopSetup(name, winVm) });
            if (running && isVm && (winVm ? noReporter : noAgent))
                rest.Add(new InstAction { Label = "Install agent...", Tip = winVm
                    ? "Install the ServerPerf reporter inside " + name + " so the card shows Windows' own memory, processes and disk use"
                    : "Install the incus agent inside " + name + " for full stats and the Shell button", Run = () => ShowAgentSetup(name, winVm) });

            // Only plain actions become buttons; the "..." ones (they open a window) stay in the menu.
            var buttons = new List<InstAction> { power };
            buttons.AddRange(rest.Where(a => !a.Label.EndsWith("...")).Take(2));
            var menuOnly = rest.Where(a => !buttons.Contains(a)).ToList();

            var more = SmallButton("•••", "More actions");
            more.Margin = new Thickness(0);
            more.Padding = new Thickness(10, 3, 10, 4);
            more.IsEnabled = !busy;
            var row = new ActionRow(more);
            foreach (var a in buttons)
            {
                var b = SmallButton(a.Label, a.Tip);
                b.IsEnabled = a.Enabled;
                var act = a;
                b.Click += (s, e) => act.Run();
                b.Tag = a;
                row.Add(b);
            }
            row.MakeMenu = () => InstanceMenu(i, row.Hidden.Select(b => (InstAction)b.Tag).Concat(menuOnly).ToList());
            more.Click += (s, e) =>
            {
                var menu = row.MakeMenu();
                menu.PlacementTarget = more;
                TrackMenu(menu);
                menu.IsOpen = true;
            };
            return row;
        }

        static readonly System.Text.RegularExpressions.Regex SafeName =
            new System.Text.RegularExpressions.Regex(@"^[A-Za-z0-9][A-Za-z0-9._-]*(/[A-Za-z0-9][A-Za-z0-9._-]*)?$");

        static readonly HashSet<string> KnownSources = new HashSet<string> { "incus", "lxd", "docker", "podman" };

        async void RunInstanceAction(string action, string name, string source, bool confirmed = false)
        {
            string srv = server;
            if (!SafeName.IsMatch(name ?? "") || !KnownSources.Contains(source)) return;
            if (action == "stop" && !Confirm("Stop " + name + "?\n\nAnything running inside it stops too. It gets 60 seconds to shut down cleanly.", "Stop"))
                return;
            if (action == "restart" && !confirmed && !Confirm("Restart " + name + "?", "Restart"))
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
