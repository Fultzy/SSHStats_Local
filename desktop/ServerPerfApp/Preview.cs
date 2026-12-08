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
    /// "--preview-instances SAMPLES.jsonl OUTDIR [WIDTHS]": draw the Instances tab from made-up
    /// readings into PNG files, one per window width, without connecting to a server or showing a
    /// window. The build workflow uses it so layout changes come with pictures (docs/demo).
    /// </summary>
    partial class MainWindow
    {
        // A window that is never shown: no tray icon, no saved position, no connection.
        MainWindow(string previewServer)
        {
            Width = 1240; Height = 860;
            Background = Theme.Back;
            Foreground = Theme.Text;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 14;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            UseLayoutRounding = true;
            server = previewServer;
            Content = BuildLayout();
        }

        public static int RenderPreview(string samples, string outDir, string widths)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ServerPerfApp;component/Theme.xaml", UriKind.Relative)
            });
            Directory.CreateDirectory(outDir);
            var lines = File.ReadAllLines(samples).Where(l => l.Trim().Length > 0).ToList();
            var w = new MainWindow("you@homelab");
            Dictionary<string, object> last = null;
            foreach (var l in lines)
            {
                last = Json.Parse(l);
                w.PushInstances(last);
            }
            w.lastSample = last;
            w.hostText.Text = Json.Str(last, "host") ?? "homelab";
            w.titleHost.Text = w.hostText.Text + "  ▾";
            w.instHistoryAt = DateTime.Now;   // no history fetch
            w.ShowPage(2);
            var root = (FrameworkElement)w.Content;
            foreach (var ws in (widths ?? "1240,1000,760,560").Split(','))
            {
                int width = int.Parse(ws.Trim());
                w.RenderInstances(last);
                Save(root, width, 0, Path.Combine(outDir, "instances-" + width + ".png"));
            }

            return 0;
        }

        static void Save(FrameworkElement e, int width, int height, string path)
        {
            var size = new Size(width > 0 ? width : double.PositiveInfinity, height > 0 ? height : double.PositiveInfinity);
            e.Measure(size);
            double h = height > 0 ? height : Math.Ceiling(e.DesiredSize.Height);
            double wd = width > 0 ? width : Math.Ceiling(e.DesiredSize.Width);
            // The pages sit in scroll viewers, which ask for no height of their own: give them room.
            if (h < 200) h = 1100;
            e.Arrange(new Rect(0, 0, wd, h));
            e.UpdateLayout();
            var bmp = new RenderTargetBitmap((int)wd, (int)h, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(e);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var f = File.Create(path)) enc.Save(f);
            Console.WriteLine("wrote " + path);
        }
    }
}
