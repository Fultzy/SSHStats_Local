using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>The "Fans and power" card, from the server's BMC (iDRAC) over IPMI.</summary>
    partial class MainWindow
    {
        static string WattF(double v) { return v.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " W"; }
        static string RpmF(double v) { return v.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " rpm"; }

        Border IpmiCard(Dictionary<string, object> ip)
        {
            double? watts = Json.Num(ip, "power_watts");
            var fans = Json.Arr(ip, "fans");
            var temps = Json.Arr(ip, "temps");
            var other = Json.Arr(ip, "other");
            double worst = fans.Concat(temps).Concat(other).Concat(Json.Arr(ip, "psus")).Select(s => Json.Num(s, "ok") ?? 0).DefaultIfEmpty(0).Max();
            StackPanel body;
            var card = G(TitledCard("Fans and power", watts == null ? (worst > 0 ? "Check" : null) : WattF(watts.Value),
                worst > 0 ? SevColor(worst) : Theme.Accent, out body, "From the iDRAC  ·  updated every 20 s"));

            if (watts != null)
            {
                body.Children.Add(Live(70, 100, WattF, L("Power", "power", Theme.Yellow)));
                body.Children.Add(Caption("power draw, last 10 minutes"));
            }

            if (fans.Length > 0)
            {
                var head = Text("FANS", 11, Theme.Dim, FontWeights.SemiBold);
                head.Margin = new Thickness(0, 10, 0, 2);
                body.Children.Add(head);
                double top = Math.Max(8000, fans.Max(f => Json.Num(f, "rpm") ?? 0));
                var ug = new UniformGrid { Columns = fans.Length > 3 ? 2 : 1 };
                foreach (var f in fans)
                {
                    double? rpm = Json.Num(f, "rpm");
                    double ok = Json.Num(f, "ok") ?? 0;
                    var cell = new DockPanel { Margin = new Thickness(0, 3, 16, 3) };
                    var dot = SevDot(ok);
                    DockPanel.SetDock(dot, Dock.Left);
                    cell.Children.Add(dot);
                    var n = Text(Json.Str(f, "name"), 13, Theme.Title);
                    n.Width = 64;
                    DockPanel.SetDock(n, Dock.Left);
                    cell.Children.Add(n);
                    var v = Text(Fmt.Num(rpm, "0"), 13, ok > 0 ? Theme.B(SevColor(ok)) : Theme.Text, FontWeights.SemiBold);
                    v.Width = 52; v.TextAlignment = TextAlignment.Right;
                    DockPanel.SetDock(v, Dock.Right);
                    cell.Children.Add(v);
                    cell.Children.Add(MakeBar(rpm == null ? (double?)null : rpm.Value / top * 100, 6, p => ok > 0 ? SevColor(ok) : Theme.Accent));
                    cell.ToolTip = Json.Str(f, "name") + ": " + Fmt.Num(rpm, "0") + " rpm, iDRAC status " + Json.Str(f, "status");
                    ug.Children.Add(cell);
                }
                body.Children.Add(ug);
            }

            if (temps.Length > 0)
            {
                body.Children.Add(Stats(temps.Take(4).Select(t =>
                {
                    double? c = Json.Num(t, "celsius");
                    double ok = Json.Num(t, "ok") ?? 0;
                    return S(Json.Str(t, "name"), Fmt.Temp(c), ok > 0 ? Theme.B(SevColor(ok)) : c == null ? null : Theme.B(Theme.TempColor(c.Value)));
                }).ToArray()));
            }

            AddPsuRows(body, ip);

            // Anything else the iDRAC flags (voltages, currents, power supplies).
            foreach (var s in other.Where(s => (Json.Num(s, "ok") ?? 0) > 0))
                body.Children.Add(HealthRow(Json.Num(s, "ok"), Json.Str(s, "name"), Json.Str(s, "status"),
                    Fmt.Num(Json.Num(s, "value"), "0.##") + " " + Json.Str(s, "unit")));

            foreach (var e in Json.Arr(ip, "errors").OfType<string>())
            {
                var t = Text(e, 12, Theme.Dim);
                t.TextWrapping = TextWrapping.Wrap;
                t.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(t);
            }
            if ((Json.Num(ip, "age_seconds") ?? 0) > 300)
            {
                var t = Text("No new readings for " + Fmt.Span(Json.Num(ip, "age_seconds") ?? 0) + ". On the server: systemctl status serverperf-ipmi", 12, Theme.B(Theme.Yellow));
                t.TextWrapping = TextWrapping.Wrap;
                t.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(t);
            }
            return card;
        }
    }
}
