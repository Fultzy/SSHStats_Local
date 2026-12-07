using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ServerPerf
{
    /// <summary>One "back up this PC to the server" job. Saved in %USERPROFILE%\serverperf\pc-backups.json.</summary>
    class PcJob
    {
        public string Name = "";
        public string Server = "";
        public string RepoPath = "";                 // folder on the server
        public List<string> Folders = new List<string>();
        public List<string> Excludes = new List<string>();
        public string Schedule = "daily 03:00";      // SchedulePicker words
        public int KeepDaily = 7, KeepWeekly = 4, KeepMonthly = 12;
        public string PasswordEnc = "";              // restic repository password, DPAPI (this Windows user only)
        /// <summary>True when the job runs on its own Schedule instead of in the backup order (BackupOrder.cs).</summary>
        public bool OwnSchedule;
    }

    class PcRun
    {
        public long Start, End;
        public bool Ok;
        public long Added;
        public string Message = "";
    }

    /// <summary>What the last runs did, written by the runner: pc-backup-NAME.status.json.</summary>
    class PcStatus
    {
        public List<PcRun> Runs = new List<PcRun>();
        public bool Running;
        public long RunningSince;
        public long FilesNew, FilesChanged, TotalFiles, TotalBytes, DataAdded;
        public string SnapshotId = "";
        public long RepoSize;
        public int Snapshots;
        public long LastPrune;
        public List<string> Output = new List<string>();
        /// <summary>Live progress of the run that is going now (from restic's status lines); null when idle.</summary>
        public PcProgress Progress;
    }

    /// <summary>restic's latest status line while a backup runs.</summary>
    class PcProgress
    {
        public long At;              // when this was written (unix seconds)
        public string Phase = "";    // "Scanning and backing up", "Applying keep rules", ...
        public double Percent;       // 0..1
        public long FilesDone, TotalFiles, BytesDone, TotalBytes;
        public long SecondsElapsed, SecondsRemaining;
        public string CurrentFile = "";
    }

    /// <summary>restic on the PC, talking to the server over SFTP with the same SSH key the app uses.
    /// The app's own exe is the runner (ServerPerfApp.exe --pc-backup NAME), started by Task Scheduler.</summary>
    static class PcBackup
    {
        public static string File_ { get { return Path.Combine(Config.Dir, "pc-backups.json"); } }
        public static string Restic { get { return Path.Combine(Config.Dir, "bin", "restic.exe"); } }
        public static string StatusFile(string name) { return Path.Combine(Config.Dir, "pc-backup-" + name + ".status.json"); }
        public static string LogFile(string name) { return Path.Combine(Config.Dir, "pc-backup-" + name + ".log"); }
        public static string TaskName(string name) { return @"ServerPerf\PC backup - " + name; }
        static readonly JavaScriptSerializer Js = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };

        public static List<PcJob> Load()
        {
            try { if (File.Exists(File_)) return Js.Deserialize<List<PcJob>>(File.ReadAllText(File_)) ?? new List<PcJob>(); }
            catch (Exception) { }
            return new List<PcJob>();
        }

        public static void Save(List<PcJob> jobs)
        {
            Directory.CreateDirectory(Config.Dir);
            File.WriteAllText(File_, Js.Serialize(jobs));
        }

        public static PcStatus Status(string name)
        {
            try { if (File.Exists(StatusFile(name))) return Js.Deserialize<PcStatus>(File.ReadAllText(StatusFile(name))) ?? new PcStatus(); }
            catch (Exception) { }
            return new PcStatus();
        }

        static void SaveStatus(string name, PcStatus st)
        {
            try
            {
                // Write a temp file and swap it in, so the app never reads a half-written file.
                string f = StatusFile(name), tmp = f + ".tmp";
                File.WriteAllText(tmp, Js.Serialize(st));
                if (File.Exists(f)) File.Replace(tmp, f, null); else File.Move(tmp, f);
            }
            catch (Exception) { }
        }

        public static string Protect(string secret)
        {
            return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser));
        }

        public static string Unprotect(string enc)
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(enc), null, DataProtectionScope.CurrentUser));
        }

        public static string NewPassword()
        {
            var b = new byte[24];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return Convert.ToBase64String(b).Replace('+', 'k').Replace('/', 'Q').TrimEnd('=');
        }

        static long Now() { return DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }

        // ------------------------------------------------------------ restic itself
        /// <summary>Download the latest restic for Windows from GitHub, checked against its SHA256SUMS.</summary>
        public static void EnsureRestic(Action<string> say)
        {
            if (File.Exists(Restic)) return;
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "ServerPerf";
                say("Looking up the latest restic release ...");
                var rel = Json.Parse(wc.DownloadString("https://api.github.com/repos/restic/restic/releases/latest"));
                string tag = Json.Str(rel, "tag_name") ?? "?";
                object[] assets = Json.Arr(rel, "assets");
                string arch = Environment.Is64BitOperatingSystem ? "windows_amd64.zip" : "windows_386.zip";
                var zip = assets.FirstOrDefault(a => (Json.Str(a, "name") ?? "").EndsWith(arch));
                var sums = assets.FirstOrDefault(a => Json.Str(a, "name") == "SHA256SUMS");
                if (zip == null || sums == null) throw new Exception("restic " + tag + " has no Windows download");
                say("Downloading restic " + tag + " ...");
                byte[] data = wc.DownloadData(Json.Str(zip, "browser_download_url"));
                wc.Headers[HttpRequestHeader.UserAgent] = "ServerPerf";
                string sumText = wc.DownloadString(Json.Str(sums, "browser_download_url"));
                string want = sumText.Split('\n').Select(l => l.Trim()).Where(l => l.EndsWith(Json.Str(zip, "name")))
                                     .Select(l => l.Split(' ')[0].ToLowerInvariant()).FirstOrDefault();
                string got;
                using (var sha = SHA256.Create()) got = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
                if (want == null || want != got) throw new Exception("the restic download didn't match its published checksum, so it wasn't used");
                Directory.CreateDirectory(Path.GetDirectoryName(Restic));
                using (var ms = new MemoryStream(data))
                using (var za = new ZipArchive(ms))
                {
                    var exe = za.Entries.FirstOrDefault(e => e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                    if (exe == null) throw new Exception("no restic.exe in the download");
                    using (var outf = File.Create(Restic)) using (var ins = exe.Open()) ins.CopyTo(outf);
                }
                say("restic " + tag + " installed (checksum OK).");
            }
        }

        static string HostOf(string server) { int at = server.IndexOf('@'); return at >= 0 ? server.Substring(at + 1) : server; }

        public static string Repo(PcJob j) { return "sftp:" + j.Server + ":" + j.RepoPath; }

        /// <summary>Run restic with the job's repository and password. Each output line goes to onLine.</summary>
        public static int RunRestic(PcJob j, string args, Action<string> onLine, string password = null)
        {
            string ssh = Config.SshPath.Replace('\\', '/');
            if (ssh.Contains(" ")) ssh = "\"" + ssh + "\"";
            string sftp = ssh + " -p " + Config.Port + " -o BatchMode=yes -o ServerAliveInterval=30 " + j.Server + " -s sftp";
            var psi = new ProcessStartInfo(Restic, "-r " + Repo(j) + " -o sftp.command=\"" + sftp.Replace("\"", "\\\"") + "\" " + args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            psi.EnvironmentVariables["RESTIC_PASSWORD"] = password ?? Unprotect(j.PasswordEnc);
            psi.EnvironmentVariables["RESTIC_PROGRESS_FPS"] = "0.2";
            using (var p = Process.Start(psi))
            {
                var errDone = Task.Run(() =>
                {
                    string l;
                    while ((l = p.StandardError.ReadLine()) != null) onLine(l);
                });
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null) onLine(line);
                errDone.Wait();
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        public static string Quote(string s) { return "\"" + s.Replace("\"", "") + "\""; }

        // ------------------------------------------------------------ the runner
        /// <summary>ServerPerfApp.exe --pc-backup NAME: back up, apply the keep rules, record the result.</summary>
        public static int RunHeadless(string name)
        {
            var job = Load().FirstOrDefault(x => x.Name == name);
            if (job == null) return 2;
            var st = Status(name);
            if (st.Running && Now() - st.RunningSince < 12 * 3600)
            {
                try
                {
                    // Another run may still be going; restic's lock also guards the repository.
                    if (Process.GetProcessesByName("restic").Length > 0) return 3;
                }
                catch (Exception) { }
            }
            st.Running = true;
            st.RunningSince = Now();
            st.Output = new List<string>();
            st.Progress = new PcProgress { At = Now(), Phase = "Starting" };
            SaveStatus(name, st);
            long lastSave = 0;
            var run = new PcRun { Start = Now() };
            var log = new StringBuilder();
            Action<string> say = l =>
            {
                log.AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + l);
                if (!l.StartsWith("{\"message_type\":\"status\""))
                {
                    st.Output.Add(l.Length > 300 ? l.Substring(0, 300) : l);
                    if (st.Output.Count > 40) st.Output.RemoveAt(0);
                }
            };
            int code;
            try
            {
                EnsureRestic(say);
                var args = new StringBuilder("backup --json --tag serverperf --host ").Append(Quote(Environment.MachineName))
                    .Append(" --exclude-caches --exclude-if-present .nobackup");
                foreach (var e in job.Excludes) args.Append(" --exclude ").Append(Quote(e));
                foreach (var f in job.Folders) args.Append(' ').Append(Quote(f.TrimEnd('\\')));
                st.Progress.Phase = "Backing up";
                code = RunRestic(job, args.ToString(), l =>
                {
                    if (l.StartsWith("{\"message_type\":\"status\""))
                    {
                        try
                        {
                            var d = Json.Parse(l);
                            var pr = st.Progress ?? new PcProgress();
                            pr.Phase = "Backing up";
                            pr.Percent = Json.Num(d, "percent_done") ?? 0;
                            pr.FilesDone = (long)(Json.Num(d, "files_done") ?? 0);
                            pr.TotalFiles = (long)(Json.Num(d, "total_files") ?? 0);
                            pr.BytesDone = (long)(Json.Num(d, "bytes_done") ?? 0);
                            pr.TotalBytes = (long)(Json.Num(d, "total_bytes") ?? 0);
                            pr.SecondsElapsed = (long)(Json.Num(d, "seconds_elapsed") ?? 0);
                            pr.SecondsRemaining = (long)(Json.Num(d, "seconds_remaining") ?? 0);
                            var cur = Json.Arr(d, "current_files");
                            if (cur != null && cur.Length > 0) pr.CurrentFile = cur[0] as string ?? "";
                            pr.At = Now();
                            st.Progress = pr;
                            // Write at most every 2 seconds; the app reads this file to draw the bar.
                            if (pr.At - lastSave >= 2) { lastSave = pr.At; SaveStatus(name, st); }
                        }
                        catch (Exception) { }
                    }
                    else if (l.StartsWith("{\"message_type\":\"summary\""))
                    {
                        var d = Json.Parse(l);
                        st.FilesNew = (long)(Json.Num(d, "files_new") ?? 0);
                        st.FilesChanged = (long)(Json.Num(d, "files_changed") ?? 0);
                        st.TotalFiles = (long)(Json.Num(d, "total_files_processed") ?? 0);
                        st.TotalBytes = (long)(Json.Num(d, "total_bytes_processed") ?? 0);
                        st.DataAdded = (long)(Json.Num(d, "data_added") ?? 0);
                        st.SnapshotId = Json.Str(d, "snapshot_id") ?? "";
                        run.Added = st.DataAdded;
                        say(string.Format("Done: {0} new, {1} changed files; {2} added to the server.", st.FilesNew, st.FilesChanged, Fmt.Bytes(st.DataAdded)));
                    }
                    else if (l.StartsWith("{\"message_type\":\"error\""))
                    {
                        var d = Json.Parse(l);
                        say("Skipped: " + (Json.Str(d, "item") ?? "") + " " + Json.Str(Json.Get(d, "error"), "message"));
                    }
                    else if (!l.StartsWith("{")) say(l);
                });
                // restic: 0 ok, 3 = some files couldn't be read (snapshot still made)
                run.Ok = code == 0 || code == 3;
                run.Message = code == 0 ? "OK" : code == 3 ? "OK, but some files couldn't be read" : "restic exit code " + code;
                if (run.Ok)
                {
                    string keep = string.Format("forget --host {0} --tag serverperf --keep-last 3 --keep-daily {1} --keep-weekly {2} --keep-monthly {3}",
                        Quote(Environment.MachineName), job.KeepDaily, job.KeepWeekly, job.KeepMonthly);
                    bool prune = Now() - st.LastPrune > 7 * 86400;
                    if (prune) keep += " --prune";
                    st.Progress = new PcProgress { At = Now(), Phase = prune ? "Freeing space on the server" : "Applying keep rules", Percent = 1 };
                    SaveStatus(name, st);
                    say("Applying the keep rules" + (prune ? " and freeing space (weekly)" : "") + " ...");
                    int fc = RunRestic(job, keep, l => { if (!l.StartsWith("{")) say(l); });
                    if (fc == 0 && prune) st.LastPrune = Now();
                    var snaps = new StringBuilder();
                    RunRestic(job, "snapshots --json --host " + Quote(Environment.MachineName) + " --tag serverperf", l => snaps.Append(l));
                    st.Snapshots = Regex.Matches(snaps.ToString(), "\"short_id\"").Count;
                    var stats = new StringBuilder();
                    RunRestic(job, "stats --json --mode raw-data", l => { if (l.StartsWith("{")) stats.Append(l); });
                    try { st.RepoSize = (long)(Json.Num(Json.Parse(stats.ToString()), "total_size") ?? 0); } catch (Exception) { }
                }
            }
            catch (Exception e)
            {
                code = 1;
                run.Ok = false;
                run.Message = e.Message;
                say("Failed: " + e.Message);
            }
            run.End = Now();
            st.Runs.Add(run);
            if (st.Runs.Count > 60) st.Runs.RemoveRange(0, st.Runs.Count - 60);
            st.Running = false;
            st.Progress = null;
            SaveStatus(name, st);
            try { File.AppendAllText(LogFile(name), log.ToString()); } catch (Exception) { }
            return run.Ok ? 0 : 1;
        }

        // ------------------------------------------------------------ Task Scheduler
        static readonly string[] WeekDays = { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" };

        /// <summary>Task Scheduler XML for SchedulePicker words. Runs while you're logged in; catches up after sleep.</summary>
        public static string TaskXml(PcJob j, string exe)
        {
            return TaskXml(j.Schedule, "ServerPerf: back up this PC to " + j.Server + ":" + j.RepoPath, exe, "--pc-backup " + j.Name);
        }

        public static string TaskXml(string schedule, string description, string exe, string arguments)
        {
            var w = (schedule ?? "").ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string hm = w.Length > 0 && Regex.IsMatch(w[w.Length - 1], @"^\d{1,2}:\d\d$") ? w[w.Length - 1] : "03:00";
            var parts = hm.Split(':');
            string start = string.Format("2026-01-01T{0:00}:{1}:00", int.Parse(parts[0]), parts[1]);
            string trigger;
            switch (w.Length > 0 ? w[0] : "daily")
            {
                case "hourly":
                case "every":
                    string n = w[0] == "hourly" ? "1" : w[1].TrimEnd('h');
                    trigger = "<TimeTrigger><StartBoundary>2026-01-01T00:00:00</StartBoundary><Repetition><Interval>PT" + n + "H</Interval></Repetition></TimeTrigger>";
                    break;
                case "weekdays":
                    trigger = "<CalendarTrigger><StartBoundary>" + start + "</StartBoundary><ScheduleByWeek><WeeksInterval>1</WeeksInterval><DaysOfWeek>"
                        + string.Join("", WeekDays.Take(5).Select(d => "<" + d + " />")) + "</DaysOfWeek></ScheduleByWeek></CalendarTrigger>";
                    break;
                case "weekly":
                    string day = WeekDays.FirstOrDefault(d => d.ToLowerInvariant().StartsWith(w.Length > 1 ? w[1] : "sun")) ?? "Sunday";
                    trigger = "<CalendarTrigger><StartBoundary>" + start + "</StartBoundary><ScheduleByWeek><WeeksInterval>1</WeeksInterval><DaysOfWeek><"
                        + day + " /></DaysOfWeek></ScheduleByWeek></CalendarTrigger>";
                    break;
                case "monthly":
                    string months = string.Join("", new[] { "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December" }
                        .Select(m => "<" + m + " />"));
                    trigger = "<CalendarTrigger><StartBoundary>" + start + "</StartBoundary><ScheduleByMonth><DaysOfMonth><Day>" + (w.Length > 1 ? w[1] : "1")
                        + "</Day></DaysOfMonth><Months>" + months + "</Months></ScheduleByMonth></CalendarTrigger>";
                    break;
                default:
                    trigger = "<CalendarTrigger><StartBoundary>" + start + "</StartBoundary><ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay></CalendarTrigger>";
                    break;
            }
            Func<string, string> x = v => System.Security.SecurityElement.Escape(v);
            return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
                + "<RegistrationInfo><Description>" + x(description) + "</Description></RegistrationInfo>"
                + "<Triggers>" + trigger + "</Triggers>"
                + "<Principals><Principal id=\"Author\"><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>"
                + "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>"
                + "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><StartWhenAvailable>true</StartWhenAvailable><RunOnlyIfNetworkAvailable>true</RunOnlyIfNetworkAvailable>"
                + "<ExecutionTimeLimit>PT12H</ExecutionTimeLimit><Priority>7</Priority><Enabled>true</Enabled></Settings>"
                + "<Actions Context=\"Author\"><Exec><Command>" + x(exe) + "</Command><Arguments>" + x(arguments) + "</Arguments></Exec></Actions></Task>";
        }

        public static string Schtasks(string args)
        {
            var psi = new ProcessStartInfo("schtasks.exe", args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using (var p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0) throw new Exception(o.Trim());
                return o;
            }
        }

        public static void InstallTask(PcJob j)
        {
            InstallTask(TaskName(j.Name), TaskXml(j, Process.GetCurrentProcess().MainModule.FileName));
        }

        public static void InstallTask(string taskName, string xml)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "serverperf-task.xml");
            File.WriteAllText(tmp, xml, Encoding.Unicode);
            try { Schtasks("/Create /TN " + Quote(taskName) + " /XML " + Quote(tmp) + " /F"); }
            finally { try { File.Delete(tmp); } catch (Exception) { } }
        }

        /// <summary>Delete a job's own Task Scheduler task (it's in the backup order now). Quiet if it's gone already.</summary>
        public static void RemoveTask(string name)
        {
            try { Schtasks("/Delete /TN " + Quote(TaskName(name)) + " /F"); } catch (Exception) { }
        }

        /// <summary>Enabled, and the next run time, from Task Scheduler (null if the task is missing).</summary>
        public static Tuple<bool, DateTime?> TaskState(string name)
        {
            return TaskStateOf(TaskName(name));
        }

        public static Tuple<bool, DateTime?> TaskStateOf(string taskName)
        {
            try
            {
                string csv = Schtasks("/Query /TN " + Quote(taskName) + " /FO CSV /V");
                var lines = csv.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length < 2) return null;
                Func<string, List<string>> split = l => Regex.Matches(l, "\"([^\"]*)\"").Cast<Match>().Select(m => m.Groups[1].Value).ToList();
                var head = split(lines[0]);
                var row = split(lines[1]);
                Func<string, string> col = h => { int i = head.FindIndex(c => c.Equals(h, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i < row.Count ? row[i] : ""; };
                string state = col("Scheduled Task State");
                if (state == "") state = col("Status") == "Disabled" ? "Disabled" : "Enabled";
                DateTime next;
                DateTime? nx = DateTime.TryParse(col("Next Run Time"), out next) ? next : (DateTime?)null;
                return Tuple.Create(!state.Equals("Disabled", StringComparison.OrdinalIgnoreCase), nx);
            }
            catch (Exception) { return null; }
        }

        /// <summary>Start a backup now, hidden, in its own process (it keeps going if the app closes).</summary>
        public static void RunNow(string name)
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            Process.Start(new ProcessStartInfo(exe, "--pc-backup " + Quote(name)) { UseShellExecute = false, CreateNoWindow = true });
        }
    }
}
