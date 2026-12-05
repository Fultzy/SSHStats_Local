using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ServerPerf
{
    /// <summary>The Disk health card: RAID controller, volumes and drives.</summary>
    partial class MainWindow
    {
        static Color SevColor(double? ok)
        {
            return ok >= 2 ? Theme.Red : ok >= 1 ? Theme.Yellow : Theme.Green;
        }

        static UIElement SevDot(double? ok, double size = 9)
        {
            return new Ellipse
            {
                Width = size, Height = size, Fill = Theme.B(SevColor(ok)), Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        Border HealthCard(Dictionary<string, object> h)
        {
            var ctls = Json.Arr(h, "controllers");
            var vols = Json.Arr(h, "volumes");
            var drives = Json.Arr(h, "drives");
            double worst = ctls.Select(c => Json.Num(c, "ok") ?? 0)
                .Concat(ctls.Select(c => Json.Num(Json.Get(c, "battery"), "ok") ?? 0))
                .Concat(vols.Select(v => Json.Num(v, "ok") ?? 0))
                .Concat(drives.Select(d => Json.Num(d, "ok") ?? 0)).DefaultIfEmpty(0).Max();
            double age = Json.Num(h, "age_seconds") ?? 0;
            string word = worst >= 2 ? "Failed" : worst >= 1 ? "Attention" : "Healthy";
            var notes = new List<string>();
            foreach (var c in ctls) notes.Add(Json.Str(c, "model"));
            notes.Add("checked " + (age < 90 ? "just now" : Fmt.Span(age) + " ago"));
            StackPanel body;
            var card = TitledCard("Disk health", word, SevColor(worst), out body, string.Join("  ·  ", notes));

            // controller, battery, volumes
            foreach (var c in ctls)
            {
                var b = Json.Get(c, "battery");
                if (b != null)
                    body.Children.Add(HealthRow(Json.Num(b, "ok"), "Cache battery", Json.Str(b, "state"),
                        Json.Num(b, "temp_c") == null ? "" : Fmt.Temp(Json.Num(b, "temp_c"))));
                if ((Json.Num(c, "ok") ?? 0) > 0)
                    body.Children.Add(HealthRow(Json.Num(c, "ok"), "Controller", Json.Str(c, "status"), ""));
            }
            // Each volume with the drives in it, then any drives outside a volume.
            var placed = new HashSet<object>();
            foreach (var v in vols)
            {
                string name = Json.Str(v, "name");
                if (string.IsNullOrEmpty(name)) name = "Volume " + Json.Str(v, "id");
                var row = HealthRow(Json.Num(v, "ok"), name, Json.Str(v, "state"),
                    Json.Str(v, "raid") + "  ·  " + Json.Str(v, "size"));
                row.Margin = new Thickness(0, body.Children.Count > 0 ? 10 : 0, 0, 2);
                body.Children.Add(row);
                string id = Json.Str(v, "id") ?? "";
                string dg = id.Substring(id.LastIndexOf(' ') + 1).Split('/')[0];
                var members = drives.Where(d => Json.Str(d, "group") == dg && Json.Str(d, "controller") == Json.Str(v, "controller")).ToArray();
                if (members.Length > 0) body.Children.Add(DriveGrid(members, 18));
                foreach (var d in members) placed.Add(d);
            }
            var rest = drives.Where(d => !placed.Contains(d)).ToArray();
            if (rest.Length > 0)
            {
                var head = Text(vols.Length > 0 ? "OTHER DRIVES" : "DRIVES", 11, Theme.Dim, FontWeights.SemiBold);
                head.Margin = new Thickness(0, vols.Length > 0 ? 12 : 0, 0, 4);
                body.Children.Add(head);
                body.Children.Add(DriveGrid(rest, 0));
            }
            foreach (var e in Json.Arr(h, "errors").OfType<string>())
            {
                var t = Text(e, 12, Theme.Dim);
                t.TextWrapping = TextWrapping.Wrap;
                t.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(t);
            }
            if (age > 1800)
            {
                var t = Text("The health check hasn't run for " + Fmt.Span(age) + ". On the server: systemctl status serverperf-health.timer", 12, Theme.B(Theme.Yellow));
                t.TextWrapping = TextWrapping.Wrap;
                t.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(t);
            }
            return card;
        }

        static UniformGrid DriveGrid(object[] drives, double indent)
        {
            var ug = new UniformGrid { Columns = drives.Length > 2 ? 2 : 1, Margin = new Thickness(indent, 0, 0, 0) };
            foreach (var d in drives) ug.Children.Add(DriveCell(d));
            return ug;
        }

        static DockPanel DriveCell(object d)
        {
            double? ok = Json.Num(d, "ok");
            var problems = Json.Arr(d, "problems").OfType<string>().ToArray();
            var cell = new DockPanel { Margin = new Thickness(0, 3, 16, 3), Background = Brushes.Transparent };
            cell.Children.Add(SevDot(ok));
            DockPanel.SetDock(cell.Children[0], Dock.Left);
            double? t = Json.Num(d, "temp_c");
            var tt = Text(t == null ? "" : Fmt.Temp(t), 13, t >= 50 ? Theme.B(Theme.Yellow) : Theme.Title);
            tt.Width = 44; tt.TextAlignment = TextAlignment.Right;
            DockPanel.SetDock(tt, Dock.Right);
            cell.Children.Add(tt);
            var slot = Text(Json.Str(d, "slot"), 13, Theme.Text, FontWeights.SemiBold);
            slot.Width = 58;
            DockPanel.SetDock(slot, Dock.Left);
            cell.Children.Add(slot);
            string state = Json.Str(d, "state");
            string line = (ok ?? 0) >= 1 ? (problems.Length > 0 && ok < 2 ? problems[0] : state) : Json.Str(d, "model");
            cell.Children.Add(Text(line, 13, (ok ?? 0) >= 1 ? Theme.B(SevColor(ok)) : Theme.Dim));
            var tip = new List<string>
            {
                Json.Str(d, "model") + "  " + (Json.Str(d, "size") ?? Fmt.Bytes(Json.Num(d, "size_bytes"))),
                "State: " + state + (Json.Str(d, "media") != null ? "  ·  " + Json.Str(d, "media") : ""),
            };
            if (Json.Str(d, "serial") != null) tip.Add("Serial: " + Json.Str(d, "serial"));
            if (Json.Num(d, "media_errors") != null) tip.Add("Media errors: " + Fmt.Num(Json.Num(d, "media_errors"), "0") + ",  other errors: " + Fmt.Num(Json.Num(d, "other_errors"), "0"));
            if (Json.Num(d, "reallocated") != null) tip.Add("Reallocated sectors: " + Fmt.Num(Json.Num(d, "reallocated"), "0") + ",  pending: " + Fmt.Num(Json.Num(d, "pending"), "0"));
            if (Json.Num(d, "power_on_hours") != null) tip.Add("Powered on: " + Fmt.Num(Json.Num(d, "power_on_hours") / 24 / 365.25, "0.0") + " years");
            if (Json.Get(d, "smart_passed") is bool) tip.Add("SMART: " + ((bool)Json.Get(d, "smart_passed") ? "passed" : "FAILING"));
            foreach (var p in problems) tip.Add("! " + p);
            cell.ToolTip = string.Join("\n", tip);
            return cell;
        }

        static DockPanel HealthRow(double? ok, string name, string state, string detail)
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var dot = SevDot(ok, 10);
            DockPanel.SetDock(dot, Dock.Left);
            row.Children.Add(dot);
            var st = Text(state, 14, Theme.B(SevColor(ok)), FontWeights.SemiBold);
            DockPanel.SetDock(st, Dock.Right);
            row.Children.Add(st);
            var n = Text(name, 14, Theme.Text);
            n.Margin = new Thickness(0, 0, 10, 0);
            DockPanel.SetDock(n, Dock.Left);
            row.Children.Add(n);
            row.Children.Add(Text(detail, 12, Theme.Dim));
            return row;
        }
    }
}
