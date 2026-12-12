using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ServerPerf
{
    /// <summary>The "Backup disks" card on the Backups tab: one bar per filesystem that holds backup
    /// files (server backup jobs' target folders and this PC's restic repositories), split into the
    /// backups themselves, everything else on the disk, and free space.</summary>
    partial class MainWindow
    {
        internal static readonly Color OtherUsedColor = Color.FromRgb(0x5b, 0x64, 0x72);

        /// <summary>One backup folder: where it is, how big, and whose it is.</summary>
        class BackupFolder { public string Path, Label; public double? Size, DiskTotal, DiskFree; }

        /// <summary>A filesystem with the backup folders on it.</summary>
        class BackupDisk
        {
            public string Mount, Device, Fs;
            public double Total, Used, Free;
            public List<BackupFolder> Folders = new List<BackupFolder>();
            public double Backups { get { return Folders.Sum(f => f.Size ?? 0); } }
        }

        /// <summary>The folders for the card: the server jobs' targets, then this PC's repositories on this server.</summary>
        List<BackupFolder> BackupFolders(IEnumerable<object> jobs)
        {
            var list = new List<BackupFolder>();
            foreach (var j in jobs)
                foreach (var t in Json.Arr(j, "targets"))
                {
                    string p = Json.Str(t, "path");
                    if (string.IsNullOrEmpty(p) || list.Any(x => x.Path == p)) continue;
                    list.Add(new BackupFolder
                    {
                        Path = p, Label = Json.Str(j, "name") ?? p, Size = Json.Num(t, "size"),
                        DiskTotal = Json.Num(t, "disk_total"), DiskFree = Json.Num(t, "disk_free"),
                    });
                }
            foreach (var r in PcRepos())
            {
                if (list.Any(x => x.Path.TrimEnd('/') == r.Path)) continue;
                list.Add(new BackupFolder { Path = r.Path, Label = r.Name, Size = r.Size });
            }
            return list;
        }

        static bool Under(string path, string mount)
        {
            return path == mount || mount == "/" || path.StartsWith(mount.TrimEnd('/') + "/", StringComparison.Ordinal);
        }

        /// <summary>Group the folders by the filesystem they are on (longest matching mount of the live
        /// reading), falling back to the space the backup scan measured when the reading has no match.</summary>
        static List<BackupDisk> GroupBackupDisks(List<BackupFolder> folders, object[] disks)
        {
            var mounts = (disks ?? new object[0]).Where(k => Json.Str(k, "mount") != null && Json.Str(k, "pool") == null).ToList();
            var result = new List<BackupDisk>();
            foreach (var f in folders)
            {
                // "~/x" or "x" (a restic repo typed relative to home) lives under /home.
                string p = f.Path.StartsWith("/") ? f.Path : "/home/" + f.Path.TrimStart('~', '/');
                // A folder inside another listed folder is already counted in that one's size.
                if (folders.Any(o => o != f && o.Path.StartsWith("/") && o.Path != f.Path && p.StartsWith(o.Path.TrimEnd('/') + "/", StringComparison.Ordinal))) continue;
                var k = mounts.Where(m => Under(p, Json.Str(m, "mount"))).OrderByDescending(m => Json.Str(m, "mount").Length).FirstOrDefault();
                BackupDisk d;
                if (k != null)
                {
                    string mount = Json.Str(k, "mount");
                    d = result.FirstOrDefault(x => x.Mount == mount);
                    if (d == null)
                    {
                        double total = Json.Num(k, "total_bytes") ?? 0, free = Json.Num(k, "free_bytes") ?? 0;
                        d = new BackupDisk
                        {
                            Mount = mount, Device = Json.Str(k, "device"), Fs = Json.Str(k, "fs"),
                            Total = total, Used = Json.Num(k, "used_bytes") ?? Math.Max(0, total - free), Free = free,
                        };
                        result.Add(d);
                    }
                }
                else if (f.DiskTotal > 0)
                {
                    // No live reading yet: the backup scan's own statvfs of the folder.
                    d = result.FirstOrDefault(x => x.Mount == null && x.Total == f.DiskTotal && x.Free == (f.DiskFree ?? 0));
                    if (d == null)
                    {
                        d = new BackupDisk { Total = f.DiskTotal.Value, Free = f.DiskFree ?? 0, Used = Math.Max(0, f.DiskTotal.Value - (f.DiskFree ?? 0)) };
                        result.Add(d);
                    }
                }
                else continue;
                d.Folders.Add(f);
            }
            return result.OrderBy(d => d.Mount ?? "~").ToList();
        }

        /// <summary>The card, or null when no backup folder could be placed on a disk.</summary>
        static Border BackupDisksCard(List<BackupDisk> list)
        {
            if (list.Count == 0) return null;
            var tight = list.OrderBy(d => d.Total > 0 ? d.Free / d.Total : 1).First();
            double tightPct = tight.Total > 0 ? 100.0 * tight.Free / tight.Total : 100;
            Color head = tightPct < 10 ? Theme.Red : tightPct < 20 ? Theme.Yellow : Theme.Green;
            StackPanel body;
            var card = TitledCard("Backup disks", Fmt.Bytes(tight.Free) + " free", head, out body,
                list.Count == 1 ? "The disk that holds backup files"
                                : list.Count + " disks hold backup files  ·  the headline is the fullest one");

            for (int i = 0; i < list.Count; i++)
            {
                var d = list[i];
                double backups = Math.Min(d.Backups, d.Used), other = Math.Max(0, d.Used - backups);
                double pct = d.Used + d.Free > 0 ? 100.0 * d.Used / (d.Used + d.Free) : 0;
                var row = new StackPanel { Margin = new Thickness(0, i == 0 ? 2 : 14, 0, 0) };

                var top = new DockPanel();
                var pt = Text(pct.ToString("0") + "% used", 14, Theme.B(Theme.PctColor(pct)), FontWeights.SemiBold);
                DockPanel.SetDock(pt, Dock.Right);
                top.Children.Add(pt);
                var sizes = Text(Fmt.Bytes(d.Used) + " used  ·  " + Fmt.Bytes(d.Free) + " free  ·  " + Fmt.Bytes(d.Total) + " total", 12.5, Theme.Dim);
                sizes.Margin = new Thickness(10, 0, 12, 0);
                DockPanel.SetDock(sizes, Dock.Right);
                top.Children.Add(sizes);
                var names = new StackPanel { Orientation = Orientation.Horizontal };
                names.Children.Add(Text(d.Mount ?? d.Folders[0].Path, 15, Theme.Text, FontWeights.SemiBold));
                if (d.Device != null) names.Children.Add(Indent(Text(d.Device + (d.Fs != null ? " · " + d.Fs : ""), 12, Theme.Dim), 10));
                top.Children.Add(names);
                row.Children.Add(top);

                var bar = new SpaceBar(16) { Backups = backups, Other = other, Free = d.Free, Margin = new Thickness(0, 6, 0, 6) };
                bar.ToolTip = string.Format("{0}\nBackups: {1}\nOther files: {2}\nFree: {3}\nTotal: {4}",
                    d.Mount ?? d.Folders[0].Path, Fmt.Bytes(backups), Fmt.Bytes(other), Fmt.Bytes(d.Free), Fmt.Bytes(d.Total));
                row.Children.Add(bar);

                var legend = new WrapPanel();
                bool unknown = d.Folders.Any(f => f.Size == null);
                legend.Children.Add(Swatch(Theme.Teal, "Backups " + Fmt.Bytes(backups) + (unknown ? "+" : "")));
                legend.Children.Add(Swatch(OtherUsedColor, "Other files " + Fmt.Bytes(other)));
                legend.Children.Add(Swatch(SpaceBar.FreeColor, "Free " + Fmt.Bytes(d.Free)));
                row.Children.Add(legend);

                foreach (var f in d.Folders.OrderByDescending(x => x.Size ?? 0))
                {
                    var line = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
                    var sz = Text(f.Size == null ? "size unknown" : Fmt.Bytes(f.Size), 12, Theme.Dim);
                    DockPanel.SetDock(sz, Dock.Right);
                    line.Children.Add(sz);
                    var who = new StackPanel { Orientation = Orientation.Horizontal };
                    who.Children.Add(Text(f.Path, 12.5, Theme.Title));
                    if (f.Label != null && f.Label != f.Path) who.Children.Add(Indent(Text(f.Label, 12, Theme.Dim), 8));
                    line.Children.Add(who);
                    row.Children.Add(line);
                }
                body.Children.Add(row);
            }
            return card;
        }

        static TextBlock Indent(TextBlock t, double left) { t.Margin = new Thickness(left, 0, 0, 0); return t; }

        static UIElement Swatch(Color c, string label)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 18, 2) };
            sp.Children.Add(new Rectangle { Width = 10, Height = 10, RadiusX = 2, RadiusY = 2, Fill = Theme.B(c), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(Text(label, 12.5, Theme.Title));
            return sp;
        }

        /// <summary>
        /// "--preview-backup-disks SAMPLE.json OUT.png": draw the Backup disks card from a made-up
        /// reading (its disks and backup_sets, plus a made-up PC restic repository).
        /// </summary>
        public static int RenderBackupDisksPreview(string sampleFile, string png)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ServerPerfApp;component/Theme.xaml", UriKind.Relative)
            });
            var s = Json.Parse(File.ReadAllText(sampleFile));
            var folders = Json.Arr(s, "backup_sets").Select(b => new BackupFolder
            {
                Path = Json.Str(b, "path"), Label = Json.Str(b, "name"), Size = Json.Num(b, "size_bytes"),
            }).ToList();
            folders.Add(new BackupFolder { Path = "/srv/media/pc-restic", Label = "PC: desktop, documents, code", Size = 248e9 });
            var card = BackupDisksCard(GroupBackupDisks(folders, Json.Arr(s, "disks")));
            if (card == null) { Console.Error.WriteLine("no backup disks in the sample"); return 1; }
            var holder = new Border { Background = Theme.Back, Padding = new Thickness(7), Child = card };
            TextOptions.SetTextFormattingMode(holder, TextFormattingMode.Display);
            Save(holder, 1200, 0, png);
            return 0;
        }
    }

    /// <summary>A rounded bar split into backups, other used space and free space.</summary>
    class SpaceBar : FrameworkElement
    {
        public double Backups, Other, Free;
        public static readonly Color FreeColor = Color.FromRgb(0x2c, 0x31, 0x3a);
        public SpaceBar(double height) { Height = height; }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight, total = Backups + Other + Free;
            if (w <= 0) return;
            var clip = new RectangleGeometry(new Rect(0, 0, w, h), h / 2, h / 2);
            dc.PushClip(clip);
            dc.DrawRectangle(Theme.B(FreeColor), null, new Rect(0, 0, w, h));
            if (total > 0)
            {
                double wb = w * Backups / total, wo = w * Other / total;
                if (Backups > 0) wb = Math.Max(3, wb);
                if (wb > 0) dc.DrawRectangle(Theme.B(Theme.Teal), null, new Rect(0, 0, wb, h));
                if (wo > 0) dc.DrawRectangle(Theme.B(MainWindow.OtherUsedColor), null, new Rect(wb, 0, Math.Min(wo, w - wb), h));
                // A thin line between used and free makes the split easy to read.
                double edge = Math.Min(w, wb + wo);
                if (edge > 0 && edge < w) dc.DrawRectangle(Theme.Back, null, new Rect(edge, 0, 1, h));
            }
            dc.Pop();
        }
    }
}
