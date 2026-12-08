using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ServerPerf
{
    /// <summary>
    /// Pictures of History cards drawn from saved data, with no server and no window:
    ///   ServerPerfApp.exe --render-history history.json sample.json out.png [width] [hover 0..1] [card titles, comma-separated] [open group|row]
    /// Used by the desktop workflow to take before/after screenshots from docs/demo/app.
    /// </summary>
    partial class MainWindow
    {
        MainWindow(Dictionary<string, object> sample)
        {
            settings = new AppSettings();
            lastSample = sample;
        }

        public static int RenderHistoryShot(string[] a)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try
            {
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/ServerPerfApp;component/Theme.xaml", UriKind.Relative)
                });
            }
            catch (Exception) { }
            var h = Json.Parse(File.ReadAllText(a[1]));
            var sample = File.Exists(a[2]) ? Json.Parse(File.ReadAllText(a[2])) : null;
            string outPng = a[3];
            double width = a.Length > 4 ? double.Parse(a[4], System.Globalization.CultureInfo.InvariantCulture) : 620;
            double hover = a.Length > 5 ? double.Parse(a[5], System.Globalization.CultureInfo.InvariantCulture) : -1;
            var titles = a.Length > 6 ? a[6].Split(',').Select(t => t.Trim()).ToList() : new List<string> { "Temperatures", "Drive temperatures" };

            // [7]: "Card title/Group name" to open, then "|" and the row to show as pointed at.
            if (a.Length > 7)
            {
                var parts = a[7].Split('|');
                if (parts[0].Length > 0) openGroups.Add(parts[0]);
                if (parts.Length > 1) shotHighlight = parts[1];
            }
            var w = new MainWindow(sample);
            w.RenderHistory(h, "24h");
            var cards = w.historyCards.Children.OfType<FrameworkElement>().ToList();
            w.historyCards.Children.Clear();
            var stack = new StackPanel();
            foreach (var t in titles)
            {
                var c = cards.FirstOrDefault(x => CardTitle(x) == t);
                if (c != null) stack.Children.Add(c);
            }
            var root = new Border
            {
                Background = Theme.Back, Width = width, Padding = new Thickness(7), Child = stack,
            };
            return Save(root, stack, outPng, hover);
        }

        static int Save(Border root, Panel stack, string outPng, double hover)
        {
            TextOptions.SetTextFormattingMode(root, TextFormattingMode.Display);
            root.UseLayoutRounding = true;
            root.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Segoe UI"));
            root.SetValue(TextBlock.ForegroundProperty, Theme.Text);
            root.Measure(new Size(root.Width, double.PositiveInfinity));
            root.Arrange(new Rect(root.DesiredSize));
            root.UpdateLayout();
            if (hover >= 0)
                foreach (var ch in Descendants(stack).OfType<Chart>()) ch.HoverAt(hover);
            root.UpdateLayout();
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * 2), (int)Math.Ceiling(root.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
            bmp.Render(root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var f = File.Create(outPng)) enc.Save(f);
            Console.WriteLine("wrote " + outPng);
            return 0;
        }

        static IEnumerable<DependencyObject> Descendants(DependencyObject d)
        {
            int n = VisualTreeHelper.GetChildrenCount(d);
            for (int i = 0; i < n; i++)
            {
                var c = VisualTreeHelper.GetChild(d, i);
                yield return c;
                foreach (var g in Descendants(c)) yield return g;
            }
        }

        static string CardTitle(DependencyObject card)
        {
            var b = card as Border;
            var panel = b == null ? null : b.Child as StackPanel;
            var head = panel == null || panel.Children.Count == 0 ? null : panel.Children[0] as DockPanel;
            if (head == null) return null;
            foreach (var c in head.Children)
            {
                var sp = c as StackPanel;
                if (sp != null && sp.Children.Count > 0 && sp.Children[0] is TextBlock) return ((TextBlock)sp.Children[0]).Text;
            }
            return null;
        }
    }
}
