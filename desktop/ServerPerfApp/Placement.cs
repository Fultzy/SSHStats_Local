using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace ServerPerf
{
    /// <summary>
    /// Remembers the window's size, position and maximized state in
    /// %USERPROFILE%\serverperf\window.txt, and puts it back on start, but
    /// only where it can be seen: a window saved on a monitor that is gone,
    /// or mostly off screen, opens centred on the main monitor instead.
    /// </summary>
    partial class MainWindow
    {
        static string PlacementFile { get { return Path.Combine(Config.Dir, "window.txt"); } }
        DispatcherTimer placementTimer;
        bool placementReady;

        /// <summary>Screen pixels per WPF unit (WPF positions windows in 1/96 inch units).</summary>
        static double PixelsPerUnit()
        {
            try
            {
                using (var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96.0;
            }
            catch (Exception) { return 1.0; }
        }

        void RestorePlacement()
        {
            double[] v = null;
            bool max = false;
            try
            {
                if (File.Exists(PlacementFile))
                {
                    var parts = File.ReadAllText(PlacementFile).Split(new[] { ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 4)
                    {
                        v = parts.Take(4).Select(p => double.Parse(p, CultureInfo.InvariantCulture)).ToArray();
                        max = parts.Length >= 5 && parts[4] == "max";
                    }
                }
            }
            catch (Exception) { v = null; }

            double k = PixelsPerUnit();
            var primary = WinForms.Screen.PrimaryScreen.WorkingArea;
            if (v != null && v.All(x => !double.IsNaN(x) && !double.IsInfinity(x)) && v[2] >= MinWidth && v[3] >= MinHeight)
            {
                var r = new System.Drawing.Rectangle((int)(v[0] * k), (int)(v[1] * k), (int)(v[2] * k), (int)(v[3] * k));
                // The screen holding most of the window.
                var best = WinForms.Screen.AllScreens
                    .Select(s => new { s, a = Area(System.Drawing.Rectangle.Intersect(s.WorkingArea, r)) })
                    .OrderByDescending(x => x.a).First();
                var wa = best.s.WorkingArea;
                // The title bar has to be reachable to move the window.
                var titleBar = new System.Drawing.Rectangle(r.Left + 40, r.Top, Math.Max(1, r.Width - 160), (int)(32 * k));
                bool titleSeen = WinForms.Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(titleBar));
                if (best.a >= 0.5 * Area(r) && titleSeen)
                {
                    // Shrink to fit that screen and nudge fully onto it.
                    int w = Math.Min(r.Width, wa.Width), h = Math.Min(r.Height, wa.Height);
                    int x = Math.Max(wa.Left, Math.Min(r.Left, wa.Right - w));
                    int y = Math.Max(wa.Top, Math.Min(r.Top, wa.Bottom - h));
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = x / k; Top = y / k; Width = w / k; Height = h / k;
                    if (max) WindowState = WindowState.Maximized;
                    return;
                }
            }
            // Nothing saved, or not visible any more: centre on the main screen.
            Width = Math.Min(Width, primary.Width / k * 0.95);
            Height = Math.Min(Height, primary.Height / k * 0.95);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = (primary.Left + (primary.Width - Width * k) / 2) / k;
            Top = (primary.Top + (primary.Height - Height * k) / 2) / k;
            if (max && v != null) WindowState = WindowState.Maximized;
        }

        static long Area(System.Drawing.Rectangle r)
        {
            return r.Width <= 0 || r.Height <= 0 ? 0 : (long)r.Width * r.Height;
        }

        /// <summary>Save after moves and resizes settle, and when hiding or quitting.</summary>
        void TrackPlacement()
        {
            placementTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            placementTimer.Tick += (s, e) => { placementTimer.Stop(); SavePlacement(); };
            EventHandler kick = (s, e) => { if (placementReady) { placementTimer.Stop(); placementTimer.Start(); } };
            LocationChanged += kick;
            SizeChanged += (s, e) => kick(s, e);
            StateChanged += kick;
            ContentRendered += (s, e) => placementReady = true;
            if (Application.Current != null) Application.Current.SessionEnding += (s, e) => SavePlacement();
        }

        void SavePlacement()
        {
            if (!placementReady || WindowState == WindowState.Minimized && RestoreBounds.IsEmpty) return;
            Rect b = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
            if (b.IsEmpty || b.Width < 100 || b.Height < 100) return;
            string line = string.Format(CultureInfo.InvariantCulture, "{0:0} {1:0} {2:0} {3:0} {4}",
                b.Left, b.Top, b.Width, b.Height, WindowState == WindowState.Maximized ? "max" : "normal");
            try
            {
                Directory.CreateDirectory(Config.Dir);
                File.WriteAllText(PlacementFile, line + "\r\n");
            }
            catch (Exception) { }
        }
    }
}
