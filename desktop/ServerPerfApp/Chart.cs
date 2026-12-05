using System;
using System.Windows;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>A filled line chart. NaN values are gaps. Draws newest on the right.</summary>
    class Chart : FrameworkElement
    {
        public double[] Values = new double[0];
        public double Min = 0;
        public double Max = 100;          // Max <= Min: scale to the data
        public Color Color = Theme.Accent;
        public int Slots;                 // > 0: fixed number of slots, values fill from the right

        public Chart(double height)
        {
            Height = height;
            SnapsToDevicePixels = true;
        }

        public void Set(double[] values)
        {
            Values = values ?? new double[0];
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 2 || h <= 2) return;
            dc.DrawRectangle(Theme.ChartBack, null, new Rect(0, 0, w, h));
            var grid = new Pen(Theme.GridLine, 1);
            dc.DrawLine(grid, new Point(0, Math.Round(h / 2) + 0.5), new Point(w, Math.Round(h / 2) + 0.5));

            int n = Math.Max(Slots, Values.Length);
            if (n < 2) return;
            double lo = Min, hi = Max;
            if (hi <= lo)
            {
                hi = double.MinValue;
                foreach (var v in Values) if (!double.IsNaN(v) && v > hi) hi = v;
                lo = 0;
                if (hi <= lo) hi = lo + 1;
            }
            int offset = n - Values.Length;
            double step = w / (n - 1);
            var line = new Pen(new SolidColorBrush(Color), 1.5);
            line.Freeze();
            var fill = new SolidColorBrush(Color.FromArgb(60, Color.R, Color.G, Color.B));
            fill.Freeze();

            // Each run of values without gaps becomes one filled shape.
            int i = 0;
            while (i < Values.Length)
            {
                while (i < Values.Length && double.IsNaN(Values[i])) i++;
                int start = i;
                while (i < Values.Length && !double.IsNaN(Values[i])) i++;
                if (i - start < 1) continue;
                var geo = new StreamGeometry();
                var edge = new StreamGeometry();
                using (var g = geo.Open())
                using (var e = edge.Open())
                {
                    Func<int, Point> pt = k =>
                    {
                        double f = (Values[k] - lo) / (hi - lo);
                        f = Math.Max(0, Math.Min(1, f));
                        return new Point((k + offset) * step, h - 1 - f * (h - 2));
                    };
                    var first = pt(start);
                    g.BeginFigure(new Point(first.X, h), true, true);
                    e.BeginFigure(first, false, false);
                    for (int k = start; k < i; k++)
                    {
                        var p = pt(k);
                        g.LineTo(p, true, false);
                        if (k > start) e.LineTo(p, true, false);
                    }
                    if (i - start == 1)
                    {   // a lone point: draw a short tick
                        var p2 = new Point(first.X + Math.Max(2, step / 2), first.Y);
                        g.LineTo(p2, true, false);
                        e.LineTo(p2, true, false);
                        g.LineTo(new Point(p2.X, h), true, false);
                    }
                    else
                    {
                        g.LineTo(new Point(pt(i - 1).X, h), true, false);
                    }
                }
                geo.Freeze(); edge.Freeze();
                dc.DrawGeometry(fill, null, geo);
                dc.DrawGeometry(null, line, edge);
            }
        }
    }

    /// <summary>A horizontal usage bar colored by level.</summary>
    class Bar : FrameworkElement
    {
        double pct;
        public Bar(double height = 8) { Height = height; }
        public double Percent
        {
            get { return pct; }
            set { pct = value; InvalidateVisual(); }
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0) return;
            dc.DrawRoundedRectangle(Theme.ChartBack, null, new Rect(0, 0, w, h), 2, 2);
            if (double.IsNaN(pct)) return;
            double f = Math.Max(0, Math.Min(1, pct / 100));
            if (f > 0)
                dc.DrawRoundedRectangle(new SolidColorBrush(Theme.PctColor(pct)), null, new Rect(0, 0, Math.Max(2, w * f), h), 2, 2);
        }
    }

    static class Theme
    {
        public static readonly Color Accent = Color.FromRgb(0x4f, 0xc3, 0xf7);
        public static readonly Color Green = Color.FromRgb(0x66, 0xbb, 0x6a);
        public static readonly Color Yellow = Color.FromRgb(0xff, 0xca, 0x28);
        public static readonly Color Red = Color.FromRgb(0xef, 0x53, 0x50);
        public static readonly Color Purple = Color.FromRgb(0xba, 0x68, 0xc8);
        public static readonly Brush Back = Frozen(Color.FromRgb(0x1b, 0x1d, 0x21));
        public static readonly Brush Card = Frozen(Color.FromRgb(0x25, 0x28, 0x2e));
        public static readonly Brush ChartBack = Frozen(Color.FromRgb(0x1f, 0x22, 0x27));
        public static readonly Brush GridLine = Frozen(Color.FromRgb(0x30, 0x34, 0x3b));
        public static readonly Brush Text = Frozen(Color.FromRgb(0xe6, 0xe6, 0xe6));
        public static readonly Brush Dim = Frozen(Color.FromRgb(0x8a, 0x90, 0x99));
        public static readonly Brush Title = Frozen(Accent);

        static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public static Color PctColor(double p)
        {
            return p >= 90 ? Red : p >= 70 ? Yellow : Green;
        }

        public static Color TempColor(double c)
        {
            return c >= 88 ? Red : c >= 75 ? Yellow : Green;
        }

        public static Brush B(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
