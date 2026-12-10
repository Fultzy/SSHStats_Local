using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>The More menu on an instance: settings, force stop, rename, roll back, delete.</summary>
    partial class MainWindow
    {
        /// <summary>
        /// An instance card's ••• menu: first the card's actions that aren't buttons (or didn't fit),
        /// then settings, force stop, rename, roll back, automatic snapshots and delete.
        /// </summary>
        ContextMenu InstanceMenu(object i, List<InstAction> first)
        {
            string name = Json.Str(i, "name"), source = Json.Str(i, "source") ?? "incus";
            bool running = Json.Str(i, "status") == "running";
            var menu = new ContextMenu
            {
                Background = Theme.B(Color.FromRgb(0x26, 0x2a, 0x31)), Foreground = Theme.Text, BorderBrush = Theme.CardEdge,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            };
            Action<string, bool, string, Action> item = (label, enabled, tip, act) =>
            {
                var mi = new MenuItem { Header = label, Foreground = Theme.Text, IsEnabled = enabled, ToolTip = tip };
                ToolTipService.SetShowOnDisabled(mi, true);
                mi.Click += (s2, e2) => act();
                menu.Items.Add(mi);
            };
            foreach (var a in first) item(a.Label, a.Enabled, a.Tip, a.Run);
            if (first.Count > 0) menu.Items.Add(new Separator());
            item("Settings...", true, "Start with the server, CPU and memory, disk, network, drives and more",
                () => ShowInstanceSettings(i));
            menu.Items.Add(new Separator());
            item("Force stop", running, running ? "Like pulling the plug: for an instance that won't stop" : "It isn't running", () => RunInstanceAction("force-stop", name, source));
            if (source == "incus" || source == "lxd")
            {
                item("Rename...", !running && !name.Contains("/"), running ? "Stop it first" : null, () => RenameInstance(name, source));
                menu.Items.Add(new Separator());
                var target = RollbackTarget(i);
                item(target == null ? "Roll back to last snapshot" : "Roll back to " + target.Name + " (" +
                    (target.Created == null ? "?" : Fmt.Span(Math.Max(0, (DateTime.UtcNow - target.Created.Value).TotalSeconds)) + " ago") + ")...",
                    target != null, target == null ? "No snapshot yet" : "Undo everything since that snapshot (asks first)", () => QuickRollback(i));
                item("Automatic snapshots...", true, "How often Incus takes a snapshot by itself, and how long it keeps each",
                    () => EditSnapshotSchedule(name, source, Json.Obj(i, "snap_schedule")));
            }
            menu.Items.Add(new Separator());
            item("Delete...", !running, running ? "Stop it first" : "Delete it for good", () => DeleteInstance(name, source, Json.Arr(i, "snapshots").Length));
            return menu;
        }

        /// <summary>Run an instance action that takes an argument, showing progress on the instance's card.</summary>
        async void RunInstanceArg(string action, string name, string source, string arg, string doing)
        {
            string srv = server;
            instNotes[name] = Tuple.Create(doing + " ...", Theme.Yellow, DateTime.MaxValue);
            if (lastSample != null) RenderInstances(lastSample);
            Dictionary<string, object> res;
            try
            {
                res = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --instance {2} {3} --source {4}{5}",
                    Config.Python, Config.RemoteScript, action, name, source, arg == null ? "" : " --arg " + arg)));
            }
            catch (Exception e)
            {
                res = new Dictionary<string, object> { { "ok", false }, { "message", e.Message } };
            }
            bool ok = IsOk(res);
            string msg = Json.Str(res, "message") ?? "no answer";
            if (!ok && (msg.Contains("invalid choice") || msg.Contains("unrecognized arguments")))
                msg = "The server script is too old for this. Update it with the server command.";
            instNotes.Remove(name);
            string key = action == "rename" && ok ? arg : name;
            instNotes[key] = Tuple.Create(msg, ok ? Theme.Green : Theme.Red, DateTime.Now.AddSeconds(ok ? 20 : 90));
            if (!ok) Tell(msg, doing);
            if (lastSample != null && srv == server) RenderInstances(lastSample);
        }

        void DeleteInstance(string name, string source, int snapshots)
        {
            if (!SafeName.IsMatch(name ?? "")) return;
            string typed = DarkWindow.Input(this, "Delete " + name + " for good?\n\nIts disk" + (snapshots > 0 ? " and all " + snapshots + " snapshot" + (snapshots == 1 ? "" : "s") : "")
                + " are erased and can't be brought back.\n\nType the name, " + name + ", to confirm:", "ServerPerf - Delete " + name, "", "Delete");
            if (typed == null) return;
            if (typed.Trim() != name) { Tell("The name didn't match, so nothing was deleted.", "Delete"); return; }
            RunInstanceArg("delete", name, source, null, "Deleting " + name);
        }

        static readonly Regex NewNameRe = new Regex(@"^[A-Za-z][A-Za-z0-9-]{0,62}$");

        void RenameInstance(string name, string source)
        {
            string n = DarkWindow.Input(this, "New name for " + name + " (letters, digits and dashes, starting with a letter):", "ServerPerf - Rename", name, "Rename");
            if (n == null || (n = n.Trim()) == name) return;
            if (!NewNameRe.IsMatch(n)) { Tell("That name won't work: use letters, digits and dashes, starting with a letter.", "Rename"); return; }
            if (Json.Arr(lastSample, "instances").Any(x => Json.Str(x, "name") == n)) { Tell(n + " already exists.", "Rename"); return; }
            RunInstanceArg("rename", name, source, n, "Renaming " + name + " to " + n);
        }
    }
}
