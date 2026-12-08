using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ServerPerf
{
    class Series
    {
        public string Name;
        public double[] Values;
        public Color Color;
        public double[] Lo, Hi;              // optional shaded range per point, drawn under the line
        public bool Ghost;                   // drawn only while highlighted (one member of a shaded group)
        public bool BandOnHighlight;         // the shaded range shows only while highlighted (short peaks around an average)
        public Func<int, string> Readout;    // hover text for a point; null: name and value
        public Series(string name, double[] values, Color color) { Name = name; Values = values; Color = color; }
    }

    /// <summary>
    /// Line chart with one or more series, a light fill under the first one,
    /// optional axis labels and a hover readout. NaN values are gaps; gaps of up
    /// to BridgeGap points are drawn straight across.
    /// </summary>
    class Chart : FrameworkElement
    {
        public List<Series> Series = new List<Series>();
        public double Min = 0;
        public double Max = 100;              // Max <= Min: scale to the data
        public double MinRange = 0;           // when scaling to the data, show at least Min..MinRange
        public bool TopLabel;                 // small label of the top of the scale, inside the chart
        public int Slots;                     // > 0: fixed number of slots, filled from the right
        public int BridgeGap = 4;
        public bool Axes;                     // y labels on the left, time labels below
        public double[] Times;                // unix seconds per point, for labels and hover
        public Func<double, string> Format = v => v.ToString("0.#", CultureInfo.InvariantCulture);
        public string TimeFormat = "HH:mm";
        public double LiveStep;               // live charts: seconds per slot, the newest at the right (for the hover time)
        public double FitStep;                // > 0: fit the scale to the data, rounded to this step (temperatures)
        public double FitMinSpan = 20;        // ... and at least this tall
        Series highlight;
        /// <summary>One series drawn on top and the rest faded, e.g. while its legend row is under the mouse.</summary>
        public Series Highlight { get { return highlight; } set { if (highlight != value) { highlight = value; InvalidateVisual(); } } }

        const double AxisLeft = 52, AxisBottom = 18;
        double hoverX = double.NaN;

        public Chart(double height)
        {
            Height = height;
            SnapsToDevicePixels = true;
            MouseMove += (s, e) => { hoverX = e.GetPosition(this).X; InvalidateVisual(); };
            MouseEnter += (s, e) => { hoverX = e.GetPosition(this).X; InvalidateVisual(); };
            MouseLeave += (s, e) => { hoverX = double.NaN; InvalidateVisual(); };
            // Live charts are rebuilt with each reading: a new one under a still mouse picks up the hover at once.
            Loaded += (s, e) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsVisible || Mouse.LeftButton == MouseButtonState.Pressed) return;
                var p = Mouse.GetPosition(this);
                if (p.X >= 0 && p.Y >= 0 && p.X <= ActualWidth && p.Y <= ActualHeight && IsUnderMouse())
                {
                    hoverX = p.X;
                    InvalidateVisual();
                }
            }), System.Windows.Threading.DispatcherPriority.Loaded);
            Background = Brushes.Transparent;
        }

        public Brush Background { get; set; }

        /// <summary>Show the hover readout at a fraction (0..1) of the plot's width, for screenshots.</summary>
        public void HoverAt(double fraction)
        {
            var r = Plot();
            hoverX = r.Left + r.Width * Math.Max(0, Math.Min(1, fraction));
            InvalidateVisual();
        }

        bool IsUnderMouse()
        {
            var w = Window.GetWindow(this);
            if (w == null || !w.IsActive && !w.IsMouseOver) return false;
            var hit = InputHitTest(Mouse.GetPosition(this)) as DependencyObject;
            return hit == this;
        }

        public void Set(params Series[] series)
        {
            Series = series.ToList();
            InvalidateVisual();
        }

        int Count { get { return Math.Max(Slots, Series.Count == 0 ? 0 : Series.Max(s => s.Values.Length)); } }

        void Scale(out double lo, out double hi)
        {
            lo = Min; hi = Max;
            if (FitStep > 0 && Fit(out lo, out hi)) return;
            lo = Min; hi = Max;
            if (hi > lo) return;
            hi = double.MinValue;
            foreach (var s in Series)
                foreach (var v in s.Values)
                    if (!double.IsNaN(v) && v > hi) hi = v;
            lo = 0;
            hi *= 1.15;  // headroom above the peak
            if (hi < MinRange) hi = MinRange;
            if (hi <= lo) hi = lo + 1;
        }

        /// <summary>A scale around the data with half a step of room, a whole number of steps tall
        /// and an even count of them, so the middle label is a round number too.</summary>
        bool Fit(out double lo, out double hi)
        {
            double mn = double.MaxValue, mx = double.MinValue;
            foreach (var s in Series)
                foreach (var arr in new[] { s.Values, s.Lo, s.Hi })
                    if (arr != null)
                        foreach (var v in arr)
                            if (!double.IsNaN(v)) { if (v < mn) mn = v; if (v > mx) mx = v; }
            lo = hi = 0;
            if (mn > mx) return false;
            double st = mx - mn > 25 ? FitStep * 2 : FitStep;   // wide ranges read better in tens
            lo = Math.Floor((mn - st / 2) / st) * st;
            hi = Math.Ceiling((mx + st / 2) / st) * st;
            if (mn >= 0 && lo < 0) lo = 0;
            bool down = true;
            while (hi - lo < FitMinSpan - 1e-9)
            {
                if (down && lo - st >= (mn >= 0 ? 0 : double.MinValue)) lo -= st; else hi += st;
                down = !down;
            }
            if (Math.Round((hi - lo) / st) % 2 == 1) { if (lo - st >= 0 && (lo / st) % 2 != 0) lo -= st; else hi += st; }
            return true;
        }

        Rect Plot()
        {
            double w = ActualWidth, h = ActualHeight;
            return Axes ? new Rect(AxisLeft, 4, Math.Max(1, w - AxisLeft - 4), Math.Max(1, h - AxisBottom - 6))
                        : new Rect(0, 0, w, h);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 4 || h <= 4) return;
            dc.DrawRectangle(Background, null, new Rect(0, 0, w, h));   // catches the mouse everywhere
            var r = Plot();
            dc.DrawRoundedRectangle(Theme.ChartBack, null, r, 4, 4);
            double lo, hi;
            Scale(out lo, out hi);

            var grid = new Pen(Theme.GridLine, 1);
            grid.Freeze();
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            int lines = r.Height < 50 ? 0 : r.Height < 100 ? 2 : 4;
            for (int g = 1; g < lines; g++)
            {
                double y = Math.Round(r.Top + r.Height * g / lines) + 0.5;
                dc.DrawLine(grid, new Point(r.Left, y), new Point(r.Right, y));
            }
            if (TopLabel && !Axes)
            {
                var t = Text(Format(hi), Theme.Dim, dpi, 10);
                dc.DrawText(t, new Point(r.Left + 5, r.Top + 3));
            }
            if (Axes)
            {
                Label(dc, Format(hi), new Point(r.Left - 6, r.Top), 1, 0, dpi);
                Label(dc, Format((lo + hi) / 2), new Point(r.Left - 6, r.Top + r.Height / 2), 1, 0.5, dpi);
                Label(dc, Format(lo), new Point(r.Left - 6, r.Bottom), 1, 1, dpi);
                if (Times != null && Times.Length > 1)
                {
                    for (int k = 0; k <= 4; k++)
                    {
                        int idx = (int)Math.Round((Times.Length - 1) * k / 4.0);
                        double x = r.Left + r.Width * k / 4;
                        Label(dc, Fmt.Local(Times[idx]).ToString(Fmt.Tf(TimeFormat)), new Point(x, r.Bottom + 3), k == 0 ? 0 : k == 4 ? 1 : 0.5, 0, dpi);
                    }
                }
            }

            int n = Count;
            if (n < 2) return;
            double step = r.Width / (n - 1);
            dc.PushClip(new RectangleGeometry(r, 4, 4));
            for (int si = Series.Count - 1; si >= 0; si--)
                if (Series[si] != highlight && !Series[si].Ghost)
                    DrawSeries(dc, Series[si], r, n, step, lo, hi, si == 0 && highlight == null, highlight == null ? 1 : 0.25);
            if (highlight != null && Series.Contains(highlight))
                DrawSeries(dc, highlight, r, n, step, lo, hi, false, 1, 2.4);

            // Hover: a vertical line and the values under the mouse.
            List<FormattedText> tip = null;
            double tipX = 0;
            if (!double.IsNaN(hoverX) && hoverX >= r.Left && hoverX <= r.Right)
            {
                int idx = (int)Math.Round((hoverX - r.Left) / step);
                var cross = new Pen(Theme.Dim, 1);
                double x = Math.Round(r.Left + idx * step) + 0.5;
                dc.DrawLine(cross, new Point(x, r.Top), new Point(x, r.Bottom));
                var parts = new List<Tuple<string, Color>>();
                if (Times != null && idx < Times.Length)
                    parts.Add(Tuple.Create(Fmt.Local(Times[idx]).ToString(Fmt.Tf(TimeFormat.Length > 5 ? "ddd HH:mm" : TimeFormat == "HH:mm:ss" ? "HH:mm:ss" : "HH:mm")), Colors.Gray));
                else if (Times == null && LiveStep > 0)
                    parts.Add(Tuple.Create(DateTime.Now.AddSeconds(-(n - 1 - idx) * LiveStep).ToString(Fmt.Tf("HH:mm:ss")), Colors.Gray));
                int shown = Series.Count(s => !s.Ghost);
                foreach (var s in Series)
                {
                    if (s.Ghost && s != highlight) continue;
                    int vi = idx - (n - s.Values.Length);
                    if (vi < 0 || vi >= s.Values.Length || double.IsNaN(s.Values[vi])) continue;
                    var p = Pt(s, vi, r, n, step, lo, hi);
                    dc.DrawEllipse(Theme.B(s.Color), null, p, 3, 3);
                    string text = s.Readout != null ? s.Readout(vi) : null;
                    if (text == null)
                    {
                        text = (shown > 1 || LiveStep > 0 ? s.Name + "  " : "") + Format(s.Values[vi]);
                        // An averaged point that hides a short peak says so.
                        if (s.Hi != null && vi < s.Hi.Length && !double.IsNaN(s.Hi[vi]) && Format(s.Hi[vi]) != Format(s.Values[vi]))
                            text += "  (peak " + Format(s.Hi[vi]) + ")";
                    }
                    parts.Add(Tuple.Create(text, s.Color));
                }
                if (parts.Count > 1 || (parts.Count == 1 && Series.Count > 0 && parts[0].Item2 != Colors.Gray))
                {
                    tip = parts.Select(t => Text(t.Item1, Theme.B(t.Item2 == Colors.Gray ? Color.FromRgb(0xb0, 0xb6, 0xbe) : t.Item2), dpi, 12)).ToList();
                    tipX = x;
                }
            }
            dc.Pop();

            // The value box is drawn outside the plot's clip, so short charts can show it whole.
            if (tip != null)
            {
                double bw = tip.Max(t => t.Width) + 16, bh = tip.Sum(t => t.Height) + 10;
                double bx = tipX + 10 + bw > r.Right ? tipX - 10 - bw : tipX + 10;
                if (bx < 0) bx = Math.Min(r.Right - bw, tipX + 10);
                var box = new Rect(bx, r.Top + 4, bw, bh);
                dc.DrawRoundedRectangle(Theme.Tooltip, new Pen(Theme.GridLine, 1), box, 4, 4);
                double ty = box.Top + 5;
                foreach (var t in tip) { dc.DrawText(t, new Point(box.Left + 8, ty)); ty += t.Height; }
            }
        }

        static Point Pt(Series s, int k, Rect r, int n, double step, double lo, double hi)
        {
            return At(s.Values[k], k + n - s.Values.Length, r, step, lo, hi);
        }

        static Point At(double v, int slot, Rect r, double step, double lo, double hi)
        {
            double f = (v - lo) / (hi - lo);
            f = Math.Max(0, Math.Min(1, f));
            return new Point(r.Left + slot * step, r.Bottom - 1 - f * (r.Height - 2));
        }

        static Color Fade(Color c, double a) { return Color.FromArgb((byte)Math.Round(a * 255), c.R, c.G, c.B); }

        /// <summary>The shaded range: one polygon per run of points that have both edges.</summary>
        static void DrawBand(DrawingContext dc, Series s, Rect r, int n, double step, double lo, double hi, double alpha)
        {
            int len = Math.Min(s.Lo.Length, s.Hi.Length), off = n - s.Values.Length;
            var brush = new SolidColorBrush(Fade(s.Color, alpha));
            brush.Freeze();
            int i = 0;
            while (i < len)
            {
                while (i < len && (double.IsNaN(s.Lo[i]) || double.IsNaN(s.Hi[i]))) i++;
                int start = i;
                while (i < len && !double.IsNaN(s.Lo[i]) && !double.IsNaN(s.Hi[i])) i++;
                if (i - start < 2) continue;
                var g = new StreamGeometry();
                using (var ctx = g.Open())
                {
                    ctx.BeginFigure(At(s.Hi[start], start + off, r, step, lo, hi), true, true);
                    var pts = new List<Point>();
                    for (int k = start + 1; k < i; k++) pts.Add(At(s.Hi[k], k + off, r, step, lo, hi));
                    for (int k = i - 1; k >= start; k--) pts.Add(At(s.Lo[k], k + off, r, step, lo, hi));
                    ctx.PolyLineTo(pts, false, true);
                }
                g.Freeze();
                dc.DrawGeometry(brush, null, g);
            }
        }

        void DrawSeries(DrawingContext dc, Series s, Rect r, int n, double step, double lo, double hi, bool fill, double fade = 1, double width = 1.6)
        {
            var v = s.Values;
            if (s.Lo != null && s.Hi != null)
            {
                if (!s.BandOnHighlight || s == highlight)
                    DrawBand(dc, s, r, n, step, lo, hi, (s.Ghost || s.BandOnHighlight ? 0.14 : 0.2) * fade);
                fill = false;
            }
            var line = new Pen(new SolidColorBrush(Fade(s.Color, fade)), width) { LineJoin = PenLineJoin.Round };
            line.Freeze();
            var fillBrush = new LinearGradientBrush(Color.FromArgb(55, s.Color.R, s.Color.G, s.Color.B),
                                                    Color.FromArgb(4, s.Color.R, s.Color.G, s.Color.B), 90);
            fillBrush.Freeze();
            int i = 0;
            while (i < v.Length)
            {
                while (i < v.Length && double.IsNaN(v[i])) i++;
                if (i >= v.Length) break;
                // Collect a run, bridging short gaps.
                var pts = new List<Point>();
                int last = i;
                while (i < v.Length)
                {
                    if (!double.IsNaN(v[i])) { pts.Add(Pt(s, i, r, n, step, lo, hi)); last = i; i++; continue; }
                    int j = i;
                    while (j < v.Length && double.IsNaN(v[j])) j++;
                    if (j < v.Length && j - last - 1 <= BridgeGap) { i = j; continue; }
                    break;
                }
                if (pts.Count == 1) pts.Add(new Point(pts[0].X + Math.Max(2, step), pts[0].Y));
                var edge = new StreamGeometry();
                using (var g = edge.Open())
                {
                    g.BeginFigure(pts[0], false, false);
                    g.PolyLineTo(pts.Skip(1).ToList(), true, true);
                }
                edge.Freeze();
                if (fill)
                {
                    var area = new StreamGeometry();
                    using (var g = area.Open())
                    {
                        g.BeginFigure(new Point(pts[0].X, r.Bottom), true, true);
                        g.PolyLineTo(pts, true, true);
                        g.LineTo(new Point(pts[pts.Count - 1].X, r.Bottom), true, false);
                    }
                    area.Freeze();
                    dc.DrawGeometry(fillBrush, null, area);
                }
                dc.DrawGeometry(null, line, edge);
            }
        }

        static FormattedText Text(string s, Brush b, double dpi, double size = 11)
        {
            return new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), size, b, dpi);
        }

        static void Label(DrawingContext dc, string s, Point at, double alignX, double alignY, double dpi)
        {
            var t = Text(s, Theme.Dim, dpi);
            dc.DrawText(t, new Point(at.X - t.Width * alignX, at.Y - t.Height * alignY));
        }
    }

    /// <summary>A rounded usage bar colored by level.</summary>
    class Bar : FrameworkElement
    {
        double pct = double.NaN;
        public Func<double, Color> ColorFor = Theme.PctColor;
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
            dc.DrawRoundedRectangle(Theme.ChartBack, null, new Rect(0, 0, w, h), h / 2, h / 2);
            if (double.IsNaN(pct)) return;
            double f = Math.Max(0, Math.Min(1, pct / 100));
            if (f > 0)
                dc.DrawRoundedRectangle(Theme.B(ColorFor(pct)), null, new Rect(0, 0, Math.Max(h, w * f), h), h / 2, h / 2);
        }
    }

    /// <summary>A ring gauge with the value in the middle.</summary>
    class Gauge : FrameworkElement
    {
        public double Value = double.NaN;    // 0..100 of the ring
        public string Big = "";
        public string Small = "";
        public Color Color = Theme.Accent;

        public Gauge(double size) { Width = size; Height = size; }

        protected override void OnRender(DrawingContext dc)
        {
            double s = Math.Min(ActualWidth, ActualHeight);
            if (s <= 10) return;
            double th = Math.Max(6, s * 0.09);
            var c = new Point(ActualWidth / 2, ActualHeight / 2);
            double rad = s / 2 - th / 2 - 1;
            // 270-degree track, open at the bottom.
            DrawArc(dc, c, rad, 135, 405, new Pen(Theme.ChartBack, th) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
            if (!double.IsNaN(Value))
            {
                double f = Math.Max(0, Math.Min(1, Value / 100));
                if (f > 0.002)
                    DrawArc(dc, c, rad, 135, 135 + 270 * f, new Pen(Theme.B(Color), th) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
            }
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var big = new FormattedText(Big, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), s * 0.22, Theme.Text, dpi);
            dc.DrawText(big, new Point(c.X - big.Width / 2, c.Y - big.Height / 2 - s * 0.03));
            if (!string.IsNullOrEmpty(Small))
            {
                var sm = new FormattedText(Small, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), Math.Max(10, s * 0.1), Theme.Dim, dpi);
                dc.DrawText(sm, new Point(c.X - sm.Width / 2, c.Y + s * 0.13));
            }
        }

        static void DrawArc(DrawingContext dc, Point c, double r, double fromDeg, double toDeg, Pen pen)
        {
            Func<double, Point> at = d => new Point(c.X + r * Math.Cos(d * Math.PI / 180), c.Y + r * Math.Sin(d * Math.PI / 180));
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(at(fromDeg), false, false);
                ctx.ArcTo(at(toDeg), new Size(r, r), 0, toDeg - fromDeg > 180, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            dc.DrawGeometry(null, pen, g);
        }
    }

    static class Theme
    {
        public static readonly Color Accent = Color.FromRgb(0x4f, 0xc3, 0xf7);
        public static readonly Color Green = Color.FromRgb(0x5c, 0xd6, 0x8a);
        public static readonly Color Yellow = Color.FromRgb(0xff, 0xc8, 0x3d);
        public static readonly Color Orange = Color.FromRgb(0xff, 0x98, 0x4f);
        public static readonly Color Red = Color.FromRgb(0xff, 0x5d, 0x5d);
        public static readonly Color Purple = Color.FromRgb(0xb3, 0x88, 0xff);
        public static readonly Color Teal = Color.FromRgb(0x3d, 0xd6, 0xc6);
        public static readonly Color Pink = Color.FromRgb(0xff, 0x7e, 0xb6);
        public static readonly Color[] Palette = { Accent, Orange, Purple, Teal, Pink, Yellow, Green, Color.FromRgb(0x9e, 0xa7, 0xff) };

        public static readonly Brush Back = Frozen(Color.FromRgb(0x14, 0x16, 0x1a));
        public static readonly Brush Card = Frozen(Color.FromRgb(0x1e, 0x21, 0x27));
        public static readonly Brush CardEdge = Frozen(Color.FromRgb(0x2a, 0x2e, 0x36));
        public static readonly Brush ChartBack = Frozen(Color.FromRgb(0x17, 0x19, 0x1e));
        public static readonly Brush GridLine = Frozen(Color.FromRgb(0x2c, 0x30, 0x38));
        public static readonly Brush Tooltip = Frozen(Color.FromArgb(0xee, 0x26, 0x2a, 0x31));
        public static readonly Brush Text = Frozen(Color.FromRgb(0xe8, 0xea, 0xed));
        public static readonly Brush Dim = Frozen(Color.FromRgb(0x8b, 0x93, 0x9e));
        public static readonly Brush Title = Frozen(Color.FromRgb(0xc9, 0xd1, 0xdb));

        static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public static Color PctColor(double p)
        {
            return p >= 90 ? Red : p >= 75 ? Yellow : Green;
        }

        public static Color TempColor(double c)
        {
            return c >= 88 ? Red : c >= 75 ? Yellow : c >= 65 ? Orange : Green;
        }

        public static Brush B(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}
