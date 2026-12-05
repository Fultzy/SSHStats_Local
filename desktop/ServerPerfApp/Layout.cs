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
            var heights = new double[cols];
            slots.Clear();
            foreach (UIElement child in InternalChildren)
            {
                if (GetWide(child))
                {
                    double top = 0;
                    foreach (var hh in heights) top = Math.Max(top, hh);
                    child.Measure(new Size(width, double.PositiveInfinity));
                    slots.Add(new Rect(0, top, width, child.DesiredSize.Height));
                    for (int i = 0; i < cols; i++) heights[i] = top + child.DesiredSize.Height;
                    continue;
                }
                int c = 0;
                for (int i = 1; i < cols; i++) if (heights[i] < heights[c] - 1) c = i;
                child.Measure(new Size(cw, double.PositiveInfinity));
                slots.Add(new Rect(c * cw, heights[c], cw, child.DesiredSize.Height));
                heights[c] += child.DesiredSize.Height;
            }
            double max = 0;
            foreach (var hh in heights) max = Math.Max(max, hh);
            return new Size(width, max);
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
}
