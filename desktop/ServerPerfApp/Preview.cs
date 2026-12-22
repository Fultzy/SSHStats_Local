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

            // The ••• menu of the last running VM card, drawn on its own (a real menu is a separate popup window).
            var vm = Json.Arr(last, "instances").LastOrDefault(i => Json.Str(i, "type") == "vm" && Json.Str(i, "status") == "running");
            if (vm != null)
            {
                try
                {
                    var row = w.InstanceActions(vm, false);
                    var menu = row.MakeMenu();
                    var items = menu.Items.Cast<object>().ToList();
                    menu.Items.Clear();
                    var standIn = new Menu { Background = menu.Background, Foreground = menu.Foreground, BorderBrush = menu.BorderBrush, BorderThickness = new Thickness(1), Padding = new Thickness(2) };
                    standIn.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(StackPanel)));
                    foreach (var it in items) standIn.Items.Add(it);
                    var holder = new Border { Background = Theme.Back, Padding = new Thickness(12), Child = standIn };
                    Save(holder, 0, 0, Path.Combine(outDir, "instance-menu.png"));
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("menu preview skipped: " + e.Message);
                }
            }
            return 0;
        }

        /// <summary>
        /// "--preview-home SAMPLE.json OUTDIR [WIDTHS]": draw Home with four made-up servers built
        /// from one reading (busy, warning, critical, offline), plus the title-bar path on a server's
        /// Overview, into PNGs.
        /// </summary>
        public static int RenderHomePreview(string sampleFile, string outDir, string widths)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ServerPerfApp;component/Theme.xaml", UriKind.Relative)
            });
            Directory.CreateDirectory(outDir);
            string text = File.ReadAllText(sampleFile);
            Func<Dictionary<string, object>> copy = () => Json.Parse(text);
            Action<Dictionary<string, object>, string, string, object> set = (d, obj, key, v) =>
            {
                var o = obj == null ? d : Json.Obj(d, obj);
                if (o != null) o[key] = v;
            };
            Func<string, string, string, Dictionary<string, object>> alert = (key, level, msg) =>
                new Dictionary<string, object> { { "key", key }, { "level", level }, { "message", msg }, { "since", 0.0 } };

            var homelab = copy();
            set(homelab, null, "host", "homelab");

            var nas = copy();
            set(nas, null, "host", "nas");
            set(nas, null, "uptime_seconds", 41.0 * 86400 + 5 * 3600);
            set(nas, "cpu", "usage_percent", 6.0);
            set(nas, "memory", "used_percent", 31.0);
            set(nas, "temps", "cpu_celsius", 41.0);
            set(nas, null, "instances", new object[0]);
            set(nas, null, "gpus", new object[0]);
            set(nas, null, "alerts", new object[] { alert("raid", "crit", "RAID volume degraded: 1 of 4 disks missing") });
            foreach (var k in Json.Arr(nas, "disks").OfType<Dictionary<string, object>>()) k["used_percent"] = 61.0;

            var media = copy();
            set(media, null, "host", "media-box");
            set(media, null, "uptime_seconds", 2.0 * 3600 + 14 * 60);
            set(media, "cpu", "usage_percent", 78.0);
            set(media, "memory", "used_percent", 86.0);
            set(media, "temps", "cpu_celsius", 81.0);
            set(media, null, "alerts", new object[] { alert("mem", "warn", "Memory 86% used (limit 85%)"), alert("temp", "warn", "CPU 81\u00b0C (limit 80\u00b0C)"), alert("disk", "warn", "Disk / 91% full (limit 90%)") });

            var pi = copy();
            set(pi, null, "host", "backup-pi");
            set(pi, "cpu", "usage_percent", 3.0);
            set(pi, "memory", "used_percent", 22.0);
            set(pi, null, "instances", new object[0]);
            set(pi, null, "gpus", new object[0]);
            set(pi, null, "alerts", new object[0]);

            var rig = copy();
            var rigGpus = new object[]
            {
                new Dictionary<string, object> { { "index", 0 }, { "name", "NVIDIA GeForce RTX 4090" }, { "driver", "580.95" }, { "usage_percent", 91.0 }, { "mem_used_bytes", 22.1e9 }, { "mem_total_bytes", 25.76e9 }, { "celsius", 71.0 }, { "power_watts", 382.0 }, { "power_limit_watts", 450.0 }, { "fan_percent", 58.0 } },
                new Dictionary<string, object> { { "index", 1 }, { "name", "NVIDIA GeForce RTX 4090" }, { "driver", "580.95" }, { "usage_percent", 64.0 }, { "mem_used_bytes", 18.4e9 }, { "mem_total_bytes", 25.76e9 }, { "celsius", 63.0 }, { "power_watts", 291.0 }, { "power_limit_watts", 450.0 }, { "fan_percent", 45.0 } },
            };
            set(rig, null, "host", "ai-rig");
            set(rig, null, "gpus", rigGpus);
            set(rig, null, "alerts", new object[0]);
            foreach (var k in new[] { "instances", "storage_pools", "backup_sets", "ipmi", "disk_health" }) rig.Remove(k);
            rig["remote_desktop"] = Json.Parse("{\"on\":true,\"server\":\"gnome\",\"port\":3389}");
            rig["ai"] = Json.Parse("{\"servers\":[{\"name\":\"Ollama\",\"port\":11434,\"error\":null,\"models\":["
                + "{\"name\":\"llama3.3:70b\",\"detail\":\"70.6B Q4_K_M\",\"size_bytes\":46000000000,\"vram_bytes\":36800000000,\"context\":8192},"
                + "{\"name\":\"nomic-embed-text\",\"detail\":\"137M F16\",\"size_bytes\":600000000,\"vram_bytes\":600000000,\"context\":2048}]}],"
                + "\"programs\":[{\"gpu\":0,\"pid\":4182,\"name\":\"ollama\",\"user\":\"ollama\",\"mem_bytes\":21400000000},{\"gpu\":1,\"pid\":4182,\"name\":\"ollama\",\"user\":\"ollama\",\"mem_bytes\":17900000000}]}");
            ServerTypes.Preview("you@ai-rig");

            var w = new MainWindow("you@homelab");
            w.previewHome = new List<HomeEntry>
            {
                new HomeEntry { Server = "you@homelab", Sample = homelab, State = Json.Arr(homelab, "alerts").Length > 0 ? "warn" : "ok" },
                new HomeEntry { Server = "you@ai-rig", Sample = rig, State = "ok" },
                new HomeEntry { Server = "you@nas.lan", Sample = nas, State = "crit" },
                new HomeEntry { Server = "you@media-box", Sample = media, State = "warn" },
                new HomeEntry { Server = "pi@backup-pi", Sample = pi, State = "lost", SeenAt = DateTime.Today.AddHours(21).AddMinutes(42) },
                new HomeEntry { Server = "you@10.0.0.77", State = "lost" },
            };
            w.SetOpen("you@homelab", true);   // one card opened to show the extra stats
            w.ShowPage(-1);
            var root = (FrameworkElement)w.Content;
            foreach (var ws in (widths ?? "1240,760,560").Split(','))
            {
                int width = int.Parse(ws.Trim());
                w.RenderHome();
                Save(root, width, 1500, Path.Combine(outDir, "home-" + width + ".png"));
            }
            // and all cards closed
            w.SetOpen("you@homelab", false);
            w.RenderHome();
            Save(root, 1240, 1000, Path.Combine(outDir, "home-closed-1240.png"));

            // A server's page with the path in the title bar (SERVERPERF > homelab).
            w.lastSample = homelab;
            w.hostText.Text = "homelab";
            w.titleHost.Text = "homelab  \u25BE";
            w.ShowPage(0);
            w.RenderLive(homelab);
            w.UpdateAlertsPreview(homelab);
            Save(root, 1240, 420, Path.Combine(outDir, "server-path-1240.png"));
            Save(root, 760, 420, Path.Combine(outDir, "server-path-760.png"));

            // An AI rig's Overview: two modern cards, then an old card on Ubuntu's open driver.
            Action<string, int, int> drawRig = (file, width, height) =>
            {
                w.live.Clear();
                for (int i = 0; i < 60; i++) w.PushGpus(Json.Arr(rig, "gpus"));
                w.lastSample = rig;
                w.ApplyServerType(rig);
                w.RenderLive(rig);
                w.UpdateAlertsPreview(rig);
                Save(root, width, height, Path.Combine(outDir, file));
            };
            w.server = "you@ai-rig";
            w.hostText.Text = "ai-rig";
            w.titleHost.Text = "ai-rig  \u25BE";
            drawRig("rig-1240.png", 1240, 1500);
            drawRig("rig-560.png", 560, 1500);
            rig["gpus"] = new object[] { new Dictionary<string, object> { { "index", 0 }, { "name", "Quadro K5200" }, { "driver", "nouveau" }, { "usage_percent", null }, { "celsius", 47.0 }, { "fan_percent", 30.0 }, { "fan_rpm", 1140.0 } } };
            rig.Remove("ai");
            drawRig("rig-open-driver-1240.png", 1240, 1000);
            return 0;
        }

        void UpdateAlertsPreview(Dictionary<string, object> d)
        {
            alertPanel.Children.Clear();
            foreach (var a in Json.Arr(d, "alerts").OfType<Dictionary<string, object>>())
                alertPanel.Children.Add(Pill(Json.Str(a, "level") == "crit" ? Theme.Red : Theme.Yellow, Json.Str(a, "message"), null));
        }

        static void Save(FrameworkElement e, int width, int height, string path)
        {
            var size = new Size(width > 0 ? width : double.PositiveInfinity, height > 0 ? height : double.PositiveInfinity);
            e.Measure(size);
            double h = height > 0 ? height : Math.Ceiling(e.DesiredSize.Height);
            double wd = width > 0 ? width : Math.Ceiling(e.DesiredSize.Width);
            // The pages sit in scroll viewers, which ask for no height of their own: give them room.
            if (width > 0 && h < 200) h = 1100;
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
