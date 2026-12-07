using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ServerPerf
{
    /// <summary>Live progress for backups that are running right now, shown at the top of their card.
    /// PC backups: restic's own percent, files, data and time left (written by the runner every 2 s).
    /// Server jobs: data read / written so far and the current file (root helper: backup-progress UNIT);
    /// percent and time left are estimated from how long the job's past successful runs took.</summary>
    partial class MainWindow
    {
        class LiveBackup
        {
            public bool Pc;
            public string Unit, PcName, Srv;
            public double Start;            // unix seconds
            public double? Typical;         // seconds a successful run usually takes
            public Bar Bar;
            public TextBlock Big, Right, Detail, File;
            public long LastBytes = -1;
            public DateTime LastAt;
            public double Speed = -1;
            public bool HelperMissing;
        }

        readonly List<LiveBackup> liveBackups = new List<LiveBackup>();
        DispatcherTimer backupTimer;
        bool backupTicking;
        DateTime liveReloadAt = DateTime.MinValue;

        /// <summary>Median length of the successful runs (null if there are none).</summary>
        static double? TypicalDuration(IEnumerable<Tuple<double, double, bool>> runs)
        {
            var d = runs.Where(r => r.Item3 && r.Item2 > r.Item1).Select(r => r.Item2 - r.Item1).OrderBy(x => x).ToList();
            if (d.Count == 0) return null;
            return d.Count % 2 == 1 ? d[d.Count / 2] : (d[d.Count / 2 - 1] + d[d.Count / 2]) / 2;
        }

        /// <summary>The progress box for a running job; also registers it for live updates.</summary>
        UIElement LiveBackupBox(LiveBackup lb)
        {
            lb.Srv = server;
            var box = new StackPanel();
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
            lb.Right = Text("", 13, Theme.Dim);
            DockPanel.SetDock(lb.Right, Dock.Right);
            top.Children.Add(lb.Right);
            lb.Big = Text("Running ...", 16, Theme.Text, FontWeights.SemiBold);
            top.Children.Add(lb.Big);
            box.Children.Add(top);
            lb.Bar = MakeBar(null, 12, p => Theme.Accent);
            box.Children.Add(lb.Bar);
            lb.Detail = Text("", 13, Theme.Title);
            lb.Detail.Margin = new Thickness(0, 8, 0, 0);
            lb.Detail.TextWrapping = TextWrapping.Wrap;
            box.Children.Add(lb.Detail);
            lb.File = Text("", 12, Theme.Dim);
            lb.File.Margin = new Thickness(0, 3, 0, 0);
            lb.File.TextTrimming = TextTrimming.CharacterEllipsis;
            lb.File.FontFamily = new FontFamily("Consolas");
            box.Children.Add(lb.File);
            liveBackups.Add(lb);
            ShowTimeEstimate(lb);
            StartBackupTimer();
            return new Border
            {
                Child = box, Background = Theme.ChartBack, BorderBrush = Theme.B(Theme.Accent), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 0, 0, 14),
                Tag = "live",   // stays visible when the card is folded
            };
        }

        void StartBackupTimer()
        {
            if (backupTimer != null) return;
            backupTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            backupTimer.Tick += (s, e) => BackupTick();
            backupTimer.Start();
        }

        static double NowUnix() { return DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }

        /// <summary>Percent and time left from how long past runs took (server jobs, or old PC runners).</summary>
        static void ShowTimeEstimate(LiveBackup lb)
        {
            double el = Math.Max(0, NowUnix() - lb.Start);
            lb.Right.Text = "running for " + Fmt.Span(el);
            if (lb.Typical == null || lb.Typical < 5)
            {
                lb.Big.Text = "Running  ·  no earlier runs to estimate the time from";
                lb.Bar.Percent = double.NaN;
                return;
            }
            double t = lb.Typical.Value;
            if (el < t)
            {
                double pct = Math.Min(99, el / t * 100);
                lb.Big.Text = string.Format("About {0:0}%  ·  about {1} left", pct, Fmt.Span(Math.Max(60, t - el)));
                lb.Bar.Percent = pct;
            }
            else
            {
                lb.Big.Text = "Taking longer than usual (usually " + Fmt.Span(t) + ")";
                lb.Bar.Percent = 99;
            }
            lb.Bar.ToolTip = "Estimated from how long earlier successful runs took (usually " + Fmt.Span(t) + ").";
        }

        async void BackupTick()
        {
            if (backupTicking || backupsPage == null || backupsPage.Visibility != Visibility.Visible || liveBackups.Count == 0) return;
            backupTicking = true;
            bool reload = false;
            try
            {
                foreach (var lb in liveBackups.ToList())
                {
                    if (lb.Srv != server) { reload = true; break; }
                    if (lb.Pc) reload |= UpdatePcLive(lb);
                    else reload |= await UpdateServerLive(lb);
                }
                // Without the helper we can't see the end coming, so look again now and then.
                if (liveBackups.Any(x => x.HelperMissing) && (DateTime.Now - liveReloadAt).TotalSeconds > 60) reload = true;
            }
            catch (Exception) { }
            backupTicking = false;
            if (reload && !backupsLoading)
            {
                liveReloadAt = DateTime.Now;
                LoadBackups();
            }
        }

        void ShowSpeed(LiveBackup lb, long bytes)
        {
            var now = DateTime.Now;
            if (lb.LastBytes >= 0 && bytes >= lb.LastBytes)
            {
                double dt = (now - lb.LastAt).TotalSeconds;
                if (dt > 0.5)
                {
                    double sp = (bytes - lb.LastBytes) / dt;
                    lb.Speed = lb.Speed < 0 ? sp : lb.Speed * 0.6 + sp * 0.4;   // smooth it a little
                }
            }
            lb.LastBytes = bytes;
            lb.LastAt = now;
        }

        /// <summary>Returns true when the job has finished (so the page should reload).</summary>
        async System.Threading.Tasks.Task<bool> UpdateServerLive(LiveBackup lb)
        {
            ShowTimeEstimate(lb);
            if (lb.HelperMissing) return false;
            var r = await Admin(lb.Srv, "backup-progress " + lb.Unit);
            if (!IsOk(r))
            {
                lb.HelperMissing = true;
                lb.Detail.Text = "Live read/write numbers need the newer server helper. Update the server to see them.";
                lb.Detail.ToolTip = string.Format(ServerUpdateCmd, lb.Srv);
                return false;
            }
            if (!(Json.Get(r, "running") is bool) || !(bool)Json.Get(r, "running")) return true;
            long rd = (long)(Json.Num(r, "read_bytes") ?? 0), wr = (long)(Json.Num(r, "write_bytes") ?? 0);
            ShowSpeed(lb, Math.Max(rd, wr));
            string detail = "Read " + Fmt.Bytes(rd) + "  ·  written " + Fmt.Bytes(wr);
            if (lb.Speed >= 0) detail += "  ·  now " + Fmt.Rate(lb.Speed);
            var progs = Json.Arr(r, "programs").Select(x => x as string).Where(x => x != null).ToList();
            if (progs.Count > 0) detail += "  ·  " + string.Join(", ", progs);
            lb.Detail.Text = detail;
            string f = Json.Str(r, "current_file") ?? "";
            lb.File.Text = f == "" ? "" : "Now: " + f;
            lb.File.ToolTip = f == "" ? null : f;
            return false;
        }

        bool UpdatePcLive(LiveBackup lb)
        {
            var st = PcBackup.Status(lb.PcName);
            if (!st.Running) return true;
            var p = st.Progress;
            // Runner died without saying so: treat as finished after 12 h, like the card does.
            if (NowUnix() - st.RunningSince > 12 * 3600) return true;
            if (p == null || (p.Phase == "Backing up" && p.TotalBytes == 0 && p.TotalFiles == 0))
            {
                ShowTimeEstimate(lb);
                if (p != null) lb.Big.Text = "Starting  ·  scanning the folders";
                return false;
            }
            double el = Math.Max(p.SecondsElapsed, NowUnix() - st.RunningSince);
            lb.Right.Text = "running for " + Fmt.Span(el);
            if (p.Phase != "Backing up")
            {
                lb.Big.Text = p.Phase + " ...";
                lb.Bar.Percent = 100;
                lb.Detail.Text = "The files are sent; tidying up old versions on the server.";
                lb.File.Text = "";
                return false;
            }
            double pct = Math.Max(0, Math.Min(100, p.Percent * 100));
            lb.Bar.Percent = pct;
            lb.Bar.ToolTip = null;
            lb.Big.Text = string.Format("{0:0}%", pct) + (p.SecondsRemaining > 0 ? "  ·  about " + Fmt.Span(p.SecondsRemaining) + " left" : "");
            ShowSpeed(lb, p.BytesDone);
            double rate = lb.Speed >= 0 ? lb.Speed : (el > 0 ? p.BytesDone / el : 0);
            lb.Detail.Text = string.Format("{0:N0} of {1:N0} files  ·  {2} of {3}  ·  {4}", p.FilesDone, p.TotalFiles,
                Fmt.Bytes(p.BytesDone), Fmt.Bytes(p.TotalBytes), Fmt.Rate(rate))
                + "  ·  unchanged files are skipped quickly, so the speed varies";
            lb.File.Text = string.IsNullOrEmpty(p.CurrentFile) ? "" : "Now: " + p.CurrentFile;
            lb.File.ToolTip = string.IsNullOrEmpty(p.CurrentFile) ? null : p.CurrentFile;
            if (NowUnix() - p.At > 120) lb.Detail.Text += "\nNo update from restic for " + Fmt.Span(NowUnix() - p.At) + " (it may be busy with one big file).";
            return false;
        }
    }
}
