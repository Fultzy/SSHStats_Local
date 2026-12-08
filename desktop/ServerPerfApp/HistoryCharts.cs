using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ServerPerf
{
    /// <summary>
    /// History chart cards: a chart over a legend table (min / avg / max). Lines of the same kind
    /// (RAM 1..4, every drive) fold into one shaded range with its hottest edge drawn as the line;
    /// the group's row opens to list each member, and pointing at any row brings its line forward.
    /// </summary>
    partial class MainWindow
    {
        class HEntry
        {
            public string Name, Detail, Key;
            public Color Color;
            public List<HEntry> Members;      // a group: a shaded range over these
            public Series Series;
        }

        static readonly HashSet<string> openGroups = new HashSet<string>();
        static string shotHighlight;   // screenshots (Shots.cs): the legend row to show as pointed at

        static HEntry HE(string name, string key, Color c, string detail = null)
        {
            return new HEntry { Name = name, Key = key, Color = c, Detail = detail };
        }

        /// <summary>Series named "X 1", "X 2" ... (two or more) become one group "X".</summary>
        static List<HEntry> FoldNumbered(List<HEntry> list, Func<string, int, string> detail)
        {
            var re = new Regex(@"^(.*\S)\s+(\d+)$");
            var counts = list.Select(e => re.Match(e.Name)).Where(m => m.Success).GroupBy(m => m.Groups[1].Value)
                .ToDictionary(g => g.Key, g => g.Count());
            var res = new List<HEntry>();
            var groups = new Dictionary<string, HEntry>();
            foreach (var e in list)
            {
                var m = re.Match(e.Name);
                int c;
                if (!m.Success || !counts.TryGetValue(m.Groups[1].Value, out c) || c < 2) { res.Add(e); continue; }
                string b = m.Groups[1].Value;
                HEntry g;
                if (!groups.TryGetValue(b, out g))
                {
                    g = new HEntry { Name = b, Detail = detail(b, c), Color = e.Color, Members = new List<HEntry>() };
                    groups[b] = g;
                    res.Add(g);
                }
                g.Members.Add(e);
            }
            return res;
        }

        /// <summary>"32:4" -> "Bay 4", with the PERC's model and size as the detail when known.</summary>
        List<HEntry> DriveEntries(List<string> keys)
        {
            var info = new Dictionary<string, Dictionary<string, object>>();
            var health = Json.Obj(lastSample, "disk_health");
            foreach (var d in Json.Arr(health, "drives").OfType<Dictionary<string, object>>())
            {
                var slot = Json.Str(d, "slot");
                if (slot != null) info[slot] = d;
            }
            Func<string, string> slotOf = k => k.Substring("drive_temp:".Length);
            Func<string, string> bayOf = s => { int c = s.LastIndexOf(':'); return c < 0 ? s : s.Substring(c + 1); };
            bool unique = keys.Select(k => bayOf(slotOf(k))).Distinct().Count() == keys.Count;
            Func<string, double> order = k => { double n; return double.TryParse(bayOf(slotOf(k)), NumberStyles.Any, CultureInfo.InvariantCulture, out n) ? n : 1e9; };
            int i = 0;
            return keys.OrderBy(k => unique ? 0 : 1).ThenBy(k => unique ? "" : slotOf(k)).ThenBy(order).Select(k =>
            {
                string slot = slotOf(k);
                Dictionary<string, object> d;
                string detail = null;
                if (info.TryGetValue(slot, out d))
                {
                    var parts = new List<string>();
                    if (!string.IsNullOrEmpty(Json.Str(d, "model"))) parts.Add(Json.Str(d, "model"));
                    string size = ShortSize(Json.Str(d, "size"));
                    string media = Json.Str(d, "media");
                    if (size != null || !string.IsNullOrEmpty(media)) parts.Add(((size ?? "") + " " + (media ?? "")).Trim());
                    if (parts.Count > 0) detail = string.Join(" · ", parts);
                }
                return HE("Bay " + (unique ? bayOf(slot) : slot), k, SensorColors[1 + i++ % (SensorColors.Length - 1)], detail);   // [0] is the group's teal
            }).ToList();
        }

        /// <summary>"3.637 TB" -> "3.6 TB", "893.75 GB" -> "894 GB".</summary>
        static string ShortSize(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            var m = Regex.Match(s.Trim(), @"^([\d.]+)\s*([KMGTP]i?B)$", RegexOptions.IgnoreCase);
            double v;
            if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out v)) return s;
            return v.ToString(v >= 10 ? "0" : "0.#", CultureInfo.InvariantCulture) + " " + m.Groups[2].Value.ToUpperInvariant();
        }

        /// <summary>Builds and adds one History card.</summary>
        Chart HistoryCard(string title, string note, List<HEntry> entries, double min, double max, Func<double, string> f,
                         Dictionary<string, object> series, Dictionary<string, object> stats, Dictionary<string, object> bands,
                         Func<string, double[]> vals, double[] times, string tf, bool fit, double height = 120)
        {
            Func<HEntry, bool> has = e => e.Members != null ? e.Members.Count > 0 : series.ContainsKey(e.Key);
            foreach (var e in entries.Where(e => e.Members != null)) e.Members = e.Members.Where(m => series.ContainsKey(m.Key)).ToList();
            entries = entries.Where(has).ToList();
            if (entries.Count == 0) return null;
            // A group of one is just that line.
            for (int i = 0; i < entries.Count; i++)
                if (entries[i].Members != null && entries[i].Members.Count == 1) entries[i] = entries[i].Members[0];

            Func<string, string, double[]> band = (k, side) =>
            {
                var b = Json.Obj(bands, k);
                if (b == null) return null;
                var arr = Json.Arr(b, side);
                var full = arr.Select(x => Json.ToNum(x) ?? double.NaN).ToArray();
                int skip = Math.Max(0, full.Length - times.Length);
                return full.Skip(skip).ToArray();
            };
            var all = new List<Series>();
            foreach (var e in entries)
            {
                if (e.Members == null)
                {
                    // Peaks around the average show only while its legend row is pointed at; the hover readout gives them too.
                    var s = new Series(e.Name, vals(e.Key), e.Color) { Lo = band(e.Key, "lo"), Hi = band(e.Key, "hi"), BandOnHighlight = true };
                    if (s.Lo == null || s.Hi == null || s.Lo.Length != s.Values.Length) { s.Lo = s.Hi = null; }
                    e.Series = s;
                    all.Add(s);
                    continue;
                }
                var mv = e.Members.Select(m => vals(m.Key)).ToList();
                int n = mv.Max(a => a.Length);
                var lo = new double[n]; var hi = new double[n]; var top = new int[n];
                for (int i = 0; i < n; i++)
                {
                    lo[i] = double.NaN; hi[i] = double.NaN; top[i] = -1;
                    for (int j = 0; j < mv.Count; j++)
                    {
                        if (i >= mv[j].Length || double.IsNaN(mv[j][i])) continue;
                        double v = mv[j][i];
                        if (double.IsNaN(lo[i]) || v < lo[i]) lo[i] = v;
                        if (double.IsNaN(hi[i]) || v > hi[i]) { hi[i] = v; top[i] = j; }
                    }
                }
                var g = e;
                var gs = new Series(e.Name, hi, e.Color) { Lo = lo, Hi = hi };
                gs.Readout = i => double.IsNaN(hi[i]) ? null : g.Name + "  " + (f(lo[i]) == f(hi[i]) ? f(hi[i]) : f(lo[i]) + " – " + f(hi[i]))
                    + (top[i] >= 0 && f(lo[i]) != f(hi[i]) ? ",  hottest " + g.Members[top[i]].Name : "");
                e.Series = gs;
                all.Add(gs);
                for (int j = 0; j < e.Members.Count; j++)
                {
                    var m = e.Members[j];
                    m.Series = new Series(m.Name, mv[j], m.Color) { Ghost = true };
                    all.Add(m.Series);
                }
            }

            StackPanel body;
            var card = TitledCard(title, null, Theme.Green, out body, note);
            var chart = new Chart(height) { Min = min, Max = max, Axes = true, Times = times, TimeFormat = tf, Format = f };
            if (fit) chart.FitStep = 5;
            chart.Set(all.ToArray());
            body.Children.Add(chart);

            // Legend: one row per line or group, with min / avg / max.
            var legend = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            // Wide enough for the longest value ("379.0 MB/s"), so the columns don't run together.
            double colW = 64;
            foreach (var k in entries.SelectMany(e => e.Members != null ? e.Members.Select(m => m.Key) : new[] { e.Key }))
                foreach (var w in new[] { "min", "avg", "max" })
                {
                    double? v = Json.Num(Json.Get(stats, k), w);
                    if (v != null) colW = Math.Max(colW, MeasureWidth(f(v.Value), 13) + 14);
                }
            legendCol = colW;
            legend.Children.Add(LegendRow(null, new[] { "min", "avg", "max" }, false, true));
            Func<HEntry, double?[]> stat = e =>
            {
                var keys = e.Members != null ? e.Members.Select(m => m.Key).ToList() : new List<string> { e.Key };
                var sts = keys.Select(k => Json.Get(stats, k)).Where(x => x != null).ToList();
                if (sts.Count == 0) return new double?[] { null, null, null };
                var mins = sts.Select(x => Json.Num(x, "min")).Where(x => x != null).ToList();
                var avgs = sts.Select(x => Json.Num(x, "avg")).Where(x => x != null).ToList();
                var maxs = sts.Select(x => Json.Num(x, "max")).Where(x => x != null).ToList();
                return new double?[] { mins.Count > 0 ? mins.Min() : null, avgs.Count > 0 ? (double?)avgs.Average() : null, maxs.Count > 0 ? maxs.Max() : null };
            };
            Func<double?[], string[]> txt = v => v.Select(x => x == null ? "?" : f(x.Value)).ToArray();
            foreach (var e in entries)
            {
                var row = LegendRow(Swatch(e), txt(stat(e)), false, false);
                SetLabel(row, e.Name, e.Detail, e.Members != null ? openGroups.Contains(title + "/" + e.Name) : (bool?)null);
                HoverHighlights(row, chart, e.Series);
                if (e.Name == shotHighlight) { chart.Highlight = e.Series; row.Background = RowHover; }
                legend.Children.Add(row);
                if (e.Members == null) continue;
                var memberRows = new List<FrameworkElement>();
                foreach (var m in e.Members)
                {
                    var mr = LegendRow(MemberDot(m.Color), txt(stat(m)), true, false);
                    SetLabel(mr, m.Name, m.Detail, null);
                    HoverHighlights(mr, chart, m.Series);
                    if (m.Name == shotHighlight) { chart.Highlight = m.Series; mr.Background = RowHover; }
                    memberRows.Add(mr);
                    legend.Children.Add(mr);
                }
                string id = title + "/" + e.Name;
                Action show = () =>
                {
                    bool open = openGroups.Contains(id);
                    foreach (var mr in memberRows) mr.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                    SetChevron(row, open);
                };
                show();
                row.Cursor = Cursors.Hand;
                row.ToolTip = "Show or hide each one";
                row.MouseLeftButtonUp += (s, ev) =>
                {
                    if (!openGroups.Remove(id)) openGroups.Add(id);
                    show();
                };
            }
            body.Children.Add(legend);
            historyCards.Children.Add(card);
            return chart;
        }

        /// <summary>A legend row: [swatch][name ... detail][chevron]  min  avg  max.</summary>
        static Border LegendRow(UIElement swatch, string[] values, bool member, bool header)
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition());
            foreach (var _ in values) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(legendCol) });
            var name = new DockPanel { LastChildFill = true, Margin = new Thickness(member ? 18 : 0, 0, 8, 0) };
            if (swatch != null) { DockPanel.SetDock(swatch, Dock.Left); name.Children.Add(swatch); }
            g.Children.Add(name);
            for (int i = 0; i < values.Length; i++)
            {
                var t = Text(values[i], header ? 11 : member ? 12.5 : 13, header ? Theme.Dim : member ? Theme.Dim : i == 2 ? Theme.Text : Theme.Title);
                t.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(t, i + 1);
                g.Children.Add(t);
            }
            return new Border
            {
                Child = g, Background = Brushes.Transparent, CornerRadius = new CornerRadius(5),
                Padding = new Thickness(4, header ? 0 : member ? 1 : 3, 4, header ? 0 : member ? 1 : 3), Margin = new Thickness(-4, 0, -4, 0),
                Tag = member,
            };
        }

        static void SetLabel(Border row, string name, string detail, bool? chevron)
        {
            var dock = (DockPanel)((Grid)row.Child).Children[0];
            bool member = (bool)row.Tag;
            var line = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            line.Inlines.Add(new System.Windows.Documents.Run(name) { Foreground = Theme.Title, FontSize = member ? 12.5 : 13 });
            if (!string.IsNullOrEmpty(detail))
                line.Inlines.Add(new System.Windows.Documents.Run("   " + detail) { Foreground = Theme.Dim, FontSize = member ? 11.5 : 12 });
            if (chevron != null)
                line.Inlines.Add(new System.Windows.Documents.Run(Chevron(chevron.Value)) { Foreground = Theme.Dim, FontSize = 12 });
            dock.Children.Add(line);
        }

        static string Chevron(bool open) { return open ? "   ▾" : "   ▸"; }

        static void SetChevron(Border row, bool open)
        {
            var dock = (DockPanel)((Grid)row.Child).Children[0];
            foreach (var t in dock.Children.OfType<TextBlock>())
            {
                var last = t.Inlines.LastInline as System.Windows.Documents.Run;
                if (last != null && (last.Text == Chevron(true) || last.Text == Chevron(false))) last.Text = Chevron(open);
            }
        }

        [ThreadStatic] static double legendCol;

        static double MeasureWidth(string s, double size)
        {
            var t = new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, Brushes.White, 1.0);
            return t.Width;
        }

        static readonly Brush RowHover = new SolidColorBrush(Color.FromRgb(0x26, 0x2a, 0x31));

        static void HoverHighlights(Border row, Chart chart, Series s)
        {
            row.MouseEnter += (a, b) => { row.Background = RowHover; chart.Highlight = s; };
            row.MouseLeave += (a, b) => { row.Background = Brushes.Transparent; if (chart.Highlight == s) chart.Highlight = null; };
        }

        static UIElement Swatch(HEntry e)
        {
            if (e.Members == null)
                return new Ellipse { Width = 9, Height = 9, Fill = Theme.B(e.Color), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            // A shaded block with a bright top edge, like the range on the chart.
            var g = new Grid { Width = 14, Height = 10, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            g.Children.Add(new Border { Background = Theme.B(Color.FromArgb(70, e.Color.R, e.Color.G, e.Color.B)), CornerRadius = new CornerRadius(2) });
            g.Children.Add(new Border { Background = Theme.B(e.Color), Height = 2, VerticalAlignment = VerticalAlignment.Top, CornerRadius = new CornerRadius(1) });
            return g;
        }

        static UIElement MemberDot(Color c)
        {
            return new Ellipse { Width = 7, Height = 7, Fill = Theme.B(c), Margin = new Thickness(1, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
        }
    }
}
