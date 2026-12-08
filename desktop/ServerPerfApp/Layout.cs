using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace ServerPerf
{
    /// <summary>
    /// Lays children out in as many equal columns as fit (each at least
    /// MinColumn wide, at most MaxColumns), putting each child in the column
    /// that is currently shortest, in order. A child can span all columns by
    /// setting FlowPanel.Wide.
    /// </summary>
    class FlowPanel : Panel
    {
        public double MinColumn = 440;
        public int MaxColumns = 3;

        public static readonly DependencyProperty WideProperty =
            DependencyProperty.RegisterAttached("Wide", typeof(bool), typeof(FlowPanel),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));
        public static void SetWide(UIElement e, bool v) { e.SetValue(WideProperty, v); }
        public static bool GetWide(UIElement e) { return (bool)e.GetValue(WideProperty); }

        // A card that can be stretched taller to even out the bottom of the columns.
        public static readonly DependencyProperty GrowProperty =
            DependencyProperty.RegisterAttached("Grow", typeof(bool), typeof(FlowPanel),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));
        public static void SetGrow(UIElement e, bool v) { e.SetValue(GrowProperty, v); }
        public static bool GetGrow(UIElement e) { return (bool)e.GetValue(GrowProperty); }

        public int Columns { get; private set; }
        readonly List<Rect> slots = new List<Rect>();

        int ColumnsFor(double width)
        {
            if (double.IsInfinity(width)) return 1;
            return Math.Max(1, Math.Min(MaxColumns, (int)(width / MinColumn)));
        }

        protected override Size MeasureOverride(Size available)
        {
            double width = double.IsInfinity(available.Width) ? MinColumn : available.Width;
            int cols = ColumnsFor(width);
            Columns = cols;
            double cw = width / cols;
            slots.Clear();
            var kids = new List<UIElement>();
            foreach (UIElement child in InternalChildren) kids.Add(child);
            var rects = new Rect[kids.Count];
            double top = 0;
            int i = 0;
            while (i < kids.Count)
            {
                if (GetWide(kids[i]))
                {
                    kids[i].Measure(new Size(width, double.PositiveInfinity));
                    rects[i] = new Rect(0, top, width, kids[i].DesiredSize.Height);
                    top += kids[i].DesiredSize.Height;
                    i++;
                    continue;
                }
                // A run of normal cards up to the next wide one.
                int j = i;
                while (j < kids.Count && !GetWide(kids[j])) j++;
                var h = new double[j - i];
                for (int k = i; k < j; k++)
                {
                    kids[k].Measure(new Size(cw, double.PositiveInfinity));
                    h[k - i] = kids[k].DesiredSize.Height;
                }
                var col = Assign(h, cols);
                var sum = new double[cols];
                for (int k = 0; k < h.Length; k++) sum[col[k]] += h[k];
                double tallest = 0;
                foreach (var v in sum) tallest = Math.Max(tallest, v);
                // Share each short column's leftover height among its growable cards.
                if (cols > 1)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        var growers = new List<int>();
                        for (int k = 0; k < h.Length; k++) if (col[k] == c && GetGrow(kids[i + k])) growers.Add(k);
                        if (growers.Count == 0) continue;
                        double extra = (tallest - sum[c]) / growers.Count;
                        foreach (var k in growers) h[k] += Math.Min(extra, 220);
                    }
                }
                var y = new double[cols];
                for (int k = 0; k < h.Length; k++)
                {
                    rects[i + k] = new Rect(col[k] * cw, top + y[col[k]], cw, h[k]);
                    y[col[k]] += h[k];
                }
                top += tallest;
                i = j;
            }
            slots.AddRange(rects);
            return new Size(width, top);
        }

        /// <summary>
        /// Pick a column for each card so the tallest column is as short as
        /// possible. Cards keep their order inside a column, and the first row
        /// stays in order (card 0 left, card 1 next, ...). Small counts are
        /// searched exhaustively; larger ones fall back to shortest-column-first.
        /// </summary>
        static int[] Assign(double[] h, int cols)
        {
            int n = h.Length;
            var best = new int[n];
            var greedy = new double[cols];
            for (int k = 0; k < n; k++)
            {
                int c = k < cols ? k : 0;
                if (k >= cols) for (int q = 1; q < cols; q++) if (greedy[q] < greedy[c] - 1) c = q;
                best[k] = c;
                greedy[c] += h[k];
            }
            if (cols == 1 || n <= cols || n > 11) return best;
            double bestMax = 0;
            foreach (var v in greedy) bestMax = Math.Max(bestMax, v);
            var cur = new int[n];
            var heights = new double[cols];
            for (int k = 0; k < cols; k++) { cur[k] = k; heights[k] = h[k]; }
            Action<int> search = null;
            search = k =>
            {
                double m = 0;
                foreach (var v in heights) m = Math.Max(m, v);
                if (m >= bestMax - 0.5) return;   // can't beat the best so far
                if (k == n) { bestMax = m; Array.Copy(cur, best, n); return; }
                for (int c = 0; c < cols; c++)
                {
                    cur[k] = c;
                    heights[c] += h[k];
                    search(k + 1);
                    heights[c] -= h[k];
                }
            };
            search(cols);
            return best;
        }

        protected override Size ArrangeOverride(Size final)
        {
            int i = 0;
            foreach (UIElement child in InternalChildren)
            {
                if (i < slots.Count) child.Arrange(slots[i]);
                i++;
            }
            return final;
        }
    }

    /// <summary>Friendlier names for mounts and sensors.</summary>
    static class Names
    {
        /// <summary>Long mount paths keep their last two parts: /var/lib/.../containers/apps -> containers/apps.</summary>
        public static string Mount(string m)
        {
            if (m == null) return "?";
            if (m.Length <= 22) return m;
            var parts = m.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2 ? "…/" + parts[parts.Length - 2] + "/" + parts[parts.Length - 1] : m;
        }

        /// <summary>The last part of a mount path: /mnt/bulk -> bulk, / -> /.</summary>
        public static string Last(string m)
        {
            if (string.IsNullOrEmpty(m)) return "?";
            var parts = m.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 0 ? "/" : parts[parts.Length - 1];
        }

        /// <summary>Names for every sensor in order, numbering repeated chips (jc42 x4 -> RAM 1..4).</summary>
        public static List<string> Sensors(IList<Tuple<string, string>> chipLabels)
        {
            var counts = new Dictionary<string, int>();
            var totals = new Dictionary<string, int>();
            foreach (var cl in chipLabels)
            {
                string b = Base(cl.Item1, cl.Item2);
                int n; totals.TryGetValue(b, out n); totals[b] = n + 1;
            }
            var res = new List<string>();
            foreach (var cl in chipLabels)
            {
                string b = Base(cl.Item1, cl.Item2);
                int n; counts.TryGetValue(b, out n); counts[b] = ++n;
                res.Add(totals[b] > 1 ? b + " " + n : b);
            }
            return res;
        }

        static string Base(string chip, string label)
        {
            chip = chip ?? ""; label = label ?? "";
            string l = label.ToLowerInvariant();
            if (chip == "coretemp")
            {
                if (l.StartsWith("package")) return "CPU package";
                if (l.StartsWith("core ")) return "CPU core " + label.Substring(5).Trim();
            }
            if (chip == "k10temp" || chip == "zenpower") return l == "tctl" || l == "tdie" ? "CPU" : "CPU " + label;
            if (chip == "jc42") return "RAM";
            if (chip.StartsWith("pch_")) return "Chipset";
            if (chip == "acpitz") return "Board";
            if (chip == "nvme") return l == "composite" ? "NVMe" : "NVMe " + label;
            if (chip == "drivetemp") return "Drive";
            if (chip.StartsWith("iwlwifi")) return "Wi-Fi";
            if (l.StartsWith("temp")) return chip;
            return chip + " " + label;
        }

        /// <summary>Same naming for history keys like "temp:jc42/temp1".</summary>
        public static Dictionary<string, string> SensorKeys(IEnumerable<string> keys)
        {
            var list = new List<string>(keys);
            var pairs = new List<Tuple<string, string>>();
            foreach (var k in list)
            {
                var rest = k.Substring(5);
                int slash = rest.IndexOf('/');
                pairs.Add(slash < 0 ? Tuple.Create(rest, "") : Tuple.Create(rest.Substring(0, slash), rest.Substring(slash + 1)));
            }
            var names = Sensors(pairs);
            var d = new Dictionary<string, string>();
            for (int i = 0; i < list.Count; i++) d[list[i]] = names[i];
            return d;
        }
    }

    /// <summary>
    /// A card's row of buttons that never wraps: the buttons sit on the left and a "•••" button
    /// on the right, like the header's tab strip. Buttons that don't fit the width move into the
    /// ••• menu, last ones first; Hidden lists them so the menu can show them at the top.
    /// </summary>
    class ActionRow : Panel
    {
        readonly List<Button> buttons = new List<Button>();
        readonly HashSet<Button> hidden = new HashSet<Button>();
        public readonly Button More;
        /// <summary>Builds the ••• menu (the caller opens it).</summary>
        public Func<ContextMenu> MakeMenu;

        public ActionRow(Button more)
        {
            More = more;
            InternalChildren.Add(more);
        }

        public void Add(Button b)
        {
            buttons.Add(b);
            InternalChildren.Insert(InternalChildren.Count - 1, b);
        }

        public List<Button> Hidden { get { return buttons.FindAll(hidden.Contains); } }

        protected override Size MeasureOverride(Size available)
        {
            var inf = new Size(double.PositiveInfinity, double.PositiveInfinity);
            More.Measure(inf);
            double h = More.DesiredSize.Height, used = 0;
            double budget = double.IsInfinity(available.Width) ? double.PositiveInfinity : available.Width - More.DesiredSize.Width;
            hidden.Clear();
            foreach (var b in buttons)
            {
                b.Measure(inf);
                h = Math.Max(h, b.DesiredSize.Height);
                if (hidden.Count > 0 || used + b.DesiredSize.Width > budget) { hidden.Add(b); continue; }
                used += b.DesiredSize.Width;
            }
            double w = double.IsInfinity(available.Width) ? used + More.DesiredSize.Width : available.Width;
            return new Size(w, h);
        }

        protected override Size ArrangeOverride(Size final)
        {
            double x = 0;
            foreach (var b in buttons)
            {
                if (hidden.Contains(b)) { b.Arrange(new Rect(0, 0, 0, 0)); continue; }
                b.Arrange(new Rect(x, 0, b.DesiredSize.Width, final.Height));
                x += b.DesiredSize.Width;
            }
            double mw = More.DesiredSize.Width;
            More.Arrange(new Rect(Math.Max(x, final.Width - mw), 0, mw, final.Height));
            return final;
        }
    }
}
