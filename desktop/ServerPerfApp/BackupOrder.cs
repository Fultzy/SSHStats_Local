using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace ServerPerf
{
    /// <summary>One step of the backup order: a PC backup job (restic) or a server backup timer job.</summary>
    class OrderItem
    {
        public string Kind = "pc";       // "pc" or "server"
        public string Name = "";         // PC job name, or the server's .service unit
        public string Timer = "";        // server jobs: the .timer that is paused while the job is in the order
        public string Label = "";        // what the chip says (server jobs: the description)
        public int WaitMin;              // minutes to wait after the step before it ends
        public bool Skip;                // left in place, but not run
    }

    /// <summary>Backups that run one after another instead of all at their own times, so they never fight
    /// over the same restic repository or disk. One per server; one Task Scheduler task starts it.</summary>
    class BackupOrder
    {
        public string Server = "";
        public string Schedule = "daily 03:00";
        public List<OrderItem> Items = new List<OrderItem>();
    }

    class OrderStep
    {
        public string Label = "";
        public bool Ok, Skipped;
        public long Start, End;
        public string Message = "";
    }

    class OrderRun
    {
        public long Start, End;
        public bool Ok;
        public List<OrderStep> Steps = new List<OrderStep>();
    }

    /// <summary>Written by the runner: what it is doing now and what the last runs did.</summary>
    class OrderStatus
    {
        public bool Running;
        public long Since;
        public int Pid;
        public int Index = -1;           // step running or waited for now
        public string Current = "";
        public long WaitUntil;           // > 0 while waiting before Current
        public List<OrderStep> Done = new List<OrderStep>();   // steps finished in the run that is going now
        public List<OrderRun> Runs = new List<OrderRun>();
    }

    static class Orders
    {
        static readonly JavaScriptSerializer Js = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
        public static string File_ { get { return Path.Combine(Config.Dir, "backup-order.json"); } }
        public static string Key(string server) { return Regex.Replace(server ?? "", "[^A-Za-z0-9]+", "-").Trim('-'); }
        public static string StatusFile(string server) { return Path.Combine(Config.Dir, "backup-order-" + Key(server) + ".status.json"); }
        public static string LogFile(string server) { return Path.Combine(Config.Dir, "backup-order-" + Key(server) + ".log"); }
        public static string TaskName(string server) { return @"ServerPerf\Backup order - " + Key(server); }
        static long Now() { return DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }

        public static List<BackupOrder> LoadAll()
        {
            try { if (File.Exists(File_)) return Js.Deserialize<List<BackupOrder>>(File.ReadAllText(File_)) ?? new List<BackupOrder>(); }
            catch (Exception) { }
            return new List<BackupOrder>();
        }

        public static BackupOrder For(string server) { return LoadAll().FirstOrDefault(o => o.Server == server); }

        public static void Save(BackupOrder order)
        {
            var all = LoadAll();
            all.RemoveAll(o => o.Server == order.Server);
            all.Add(order);
            Directory.CreateDirectory(Config.Dir);
            string tmp = File_ + ".tmp";
            File.WriteAllText(tmp, Js.Serialize(all));
            if (File.Exists(File_)) File.Replace(tmp, File_, null); else File.Move(tmp, File_);
        }

        public static OrderStatus Status(string server)
        {
            try { if (File.Exists(StatusFile(server))) return Js.Deserialize<OrderStatus>(File.ReadAllText(StatusFile(server))) ?? new OrderStatus(); }
            catch (Exception) { }
            return new OrderStatus();
        }

        static void SaveStatus(string server, OrderStatus st)
        {
            try
            {
                string f = StatusFile(server), tmp = f + ".tmp";
                File.WriteAllText(tmp, Js.Serialize(st));
                if (File.Exists(f)) File.Replace(tmp, f, null); else File.Move(tmp, f);
            }
            catch (Exception) { }
        }

        /// <summary>True while a runner process for this order is alive.</summary>
        public static bool IsRunning(OrderStatus st)
        {
            if (!st.Running || st.Pid <= 0) return false;
            try
            {
                using (var p = Process.GetProcessById(st.Pid))
                    return !p.HasExited && p.ProcessName.IndexOf("ServerPerf", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch (Exception) { return false; }
        }

        public static string Label(OrderItem it) { return string.IsNullOrEmpty(it.Label) ? it.Name : it.Label; }

        /// <summary>"03:00" from "daily 03:00"; null for hourly schedules.</summary>
        public static string TimeOf(string words)
        {
            var w = (words ?? "").Split(' ');
            return w.Length > 1 && Regex.IsMatch(w[w.Length - 1], @"^\d{1,2}:\d\d$") ? w[w.Length - 1] : null;
        }

        public static void InstallTask(BackupOrder o)
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            // Several backups in a row can take longer than one: allow 23 hours instead of 12.
            PcBackup.InstallTask(TaskName(o.Server), PcBackup.TaskXml(o.Schedule,
                "ServerPerf: run the backups for " + o.Server + " one after another", exe, "--backup-order " + PcBackup.Quote(o.Server))
                .Replace("<ExecutionTimeLimit>PT12H<", "<ExecutionTimeLimit>PT23H<"));
        }

        /// <summary>The order for this server, made on first use from the PC jobs that had their own schedules
        /// (earliest start time wins; their own tasks are removed so they don't also run at that time).
        /// Also adds new PC jobs that should be in it and drops jobs that were removed.
        /// Returns null when there is nothing to order. migrated is true the first time.</summary>
        public static BackupOrder Ensure(string server, out bool migrated, out string error)
        {
            migrated = false;
            error = null;
            var pcs = PcBackup.Load().Where(j => j.Server == server).ToList();
            var o = For(server);
            if (o == null)
            {
                if (pcs.Count == 0) return null;
                var sorted = pcs.OrderBy(j => TimeOf(j.Schedule) ?? "99:99").ThenBy(j => j.Name).ToList();
                var first = sorted.FirstOrDefault(j => TimeOf(j.Schedule) != null);
                o = new BackupOrder { Server = server, Schedule = first != null ? first.Schedule : "daily 03:00" };
                foreach (var j in sorted) o.Items.Add(new OrderItem { Kind = "pc", Name = j.Name, Label = j.Name });
                try { InstallTask(o); }
                catch (Exception e) { error = "Couldn't schedule the backup order: " + e.Message; return null; }
                Save(o);
                var all = PcBackup.Load();
                foreach (var j in all.Where(x => x.Server == server)) j.OwnSchedule = false;
                PcBackup.Save(all);
                foreach (var j in pcs) PcBackup.RemoveTask(j.Name);
                migrated = true;
                return o;
            }
            bool changed = false;
            changed |= o.Items.RemoveAll(it => it.Kind == "pc" && !pcs.Any(j => j.Name == it.Name)) > 0;
            foreach (var j in pcs.Where(j => !j.OwnSchedule && !o.Items.Any(it => it.Kind == "pc" && it.Name == j.Name)))
            {
                o.Items.Add(new OrderItem { Kind = "pc", Name = j.Name, Label = j.Name, WaitMin = o.Items.Count > 0 ? o.Items.Last().WaitMin : 0 });
                PcBackup.RemoveTask(j.Name);
                changed = true;
            }
            if (changed) Save(o);
            if (PcBackup.TaskStateOf(TaskName(server)) == null)
                try { InstallTask(o); } catch (Exception e) { error = "Couldn't schedule the backup order: " + e.Message; }
            return o;
        }

        public static OrderItem ItemFor(BackupOrder o, string kind, string name)
        {
            return o == null ? null : o.Items.FirstOrDefault(it => it.Kind == kind && it.Name == name);
        }

        /// <summary>Start the order now in its own hidden process.</summary>
        public static void RunNow(string server)
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            Process.Start(new ProcessStartInfo(exe, "--backup-order " + PcBackup.Quote(server)) { UseShellExecute = false, CreateNoWindow = true });
        }

        // ------------------------------------------------------------ the runner
        /// <summary>ServerPerfApp.exe --backup-order SERVER: run each step in turn, waiting between them.
        /// A failed step doesn't stop the ones after it (they're separate backups).</summary>
        public static int RunHeadless(string server)
        {
            var order = For(server);
            if (order == null) return 2;
            var st = Status(server);
            if (IsRunning(st)) return 3;
            var log = new StringBuilder();
            Action<string> say = l => log.AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + l);
            st.Running = true;
            st.Since = Now();
            using (var me = Process.GetCurrentProcess()) st.Pid = me.Id;
            st.Index = -1;
            st.Current = "";
            st.WaitUntil = 0;
            st.Done = new List<OrderStep>();
            SaveStatus(server, st);
            var run = new OrderRun { Start = Now(), Ok = true };
            say("Backup order for " + server + ": " + string.Join(", ", order.Items.Select(Label)));
            for (int i = 0; i < order.Items.Count; i++)
            {
                var it = order.Items[i];
                var step = new OrderStep { Label = Label(it), Start = Now() };
                if (it.Skip)
                {
                    step.Skipped = true; step.Ok = true; step.Message = "skipped"; step.End = Now();
                    run.Steps.Add(step); st.Done.Add(step); SaveStatus(server, st);
                    say(step.Label + ": skipped");
                    continue;
                }
                st.Index = i;
                st.Current = Label(it);
                if (i > 0 && it.WaitMin > 0)
                {
                    st.WaitUntil = Now() + it.WaitMin * 60L;
                    SaveStatus(server, st);
                    say("Waiting " + it.WaitMin + " min before " + step.Label);
                    Thread.Sleep(TimeSpan.FromMinutes(it.WaitMin));
                }
                st.WaitUntil = 0;
                SaveStatus(server, st);
                step.Start = Now();
                say("Starting " + step.Label);
                try
                {
                    if (it.Kind == "pc")
                    {
                        // A backup started by hand may still hold the repository: let it finish first.
                        for (int n = 0; n < 6 * 60 && Process.GetProcessesByName("restic").Length > 0; n++) Thread.Sleep(60000);
                        int code = PcBackup.RunHeadless(it.Name);
                        step.Ok = code == 0;
                        var last = PcBackup.Status(it.Name).Runs.LastOrDefault();
                        step.Message = code == 2 ? "job not found" : code == 3 ? "was already running" : last != null ? last.Message : (step.Ok ? "OK" : "failed");
                    }
                    else
                    {
                        string msg;
                        step.Ok = RunServerJob(server, it.Name, out msg);
                        step.Message = msg;
                    }
                }
                catch (Exception e) { step.Ok = false; step.Message = e.Message; }
                step.End = Now();
                say(step.Label + ": " + (step.Ok ? "OK" : "FAILED") + " - " + step.Message);
                run.Ok &= step.Ok;
                run.Steps.Add(step);
                st.Done.Add(step);
                SaveStatus(server, st);
            }
            run.End = Now();
            st = Status(server);
            st.Runs.Add(run);
            if (st.Runs.Count > 60) st.Runs.RemoveRange(0, st.Runs.Count - 60);
            st.Running = false;
            st.Index = -1;
            st.Current = "";
            st.WaitUntil = 0;
            st.Done = new List<OrderStep>();
            SaveStatus(server, st);
            say("Finished: " + (run.Ok ? "all OK" : "something failed"));
            try { File.AppendAllText(LogFile(server), log.ToString()); } catch (Exception) { }
            return run.Ok ? 0 : 1;
        }

        static Dictionary<string, string> UnitState(string server, string unit)
        {
            var d = new Dictionary<string, string>();
            var psi = Ssh.Start(server, "systemctl show " + unit + " -p ActiveState,Result,ExecMainStatus,ExecMainStartTimestampMonotonic --no-pager");
            using (var p = Process.Start(psi))
            {
                p.StandardInput.Close();
                string all = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0) throw new Exception("ssh exit " + p.ExitCode);
                foreach (var l in all.Split('\n'))
                {
                    int eq = l.IndexOf('=');
                    if (eq > 0) d[l.Substring(0, eq).Trim()] = l.Substring(eq + 1).Trim();
                }
            }
            return d;
        }

        /// <summary>Start a server backup job (root helper: backup-run UNIT) and wait until it has finished.</summary>
        static bool RunServerJob(string server, string unit, out string message)
        {
            if (!Regex.IsMatch(unit, @"^[A-Za-z0-9][A-Za-z0-9@._:\\-]{0,199}\.service$")) { message = "bad unit name"; return false; }
            string before = "";
            try { before = UnitState(server, unit).TryGetValue("ExecMainStartTimestampMonotonic", out before) ? before : ""; } catch (Exception) { }
            var r = Json.Parse(Ssh.RunJson(server, MainWindow.AdminCmd + "backup-run " + unit).Result);
            string m = Json.Str(r, "message") ?? "";
            bool ok = Json.Get(r, "ok") is bool && (bool)Json.Get(r, "ok");
            if (!ok && !m.Contains("already running")) { message = m.Length > 0 ? m : "couldn't start it"; return false; }
            bool started = !ok;   // "already running": just wait for it
            var t0 = DateTime.UtcNow;
            int failures = 0;
            while (true)
            {
                Thread.Sleep(started ? 20000 : 5000);
                Dictionary<string, string> s;
                try { s = UnitState(server, unit); failures = 0; }
                catch (Exception)
                {
                    if (++failures > 30) { message = "lost touch with the server while it ran"; return false; }
                    continue;
                }
                string active = s.ContainsKey("ActiveState") ? s["ActiveState"] : "";
                string mono = s.ContainsKey("ExecMainStartTimestampMonotonic") ? s["ExecMainStartTimestampMonotonic"] : "";
                bool busy = active == "active" || active == "activating" || active == "deactivating" || active == "reloading";
                if (!started) started = busy || (mono != before && mono != "" && mono != "0");
                if (!started)
                {
                    if ((DateTime.UtcNow - t0).TotalMinutes > 3) { message = "it didn't start"; return false; }
                    continue;
                }
                if (busy)
                {
                    if ((DateTime.UtcNow - t0).TotalHours > 12) { message = "still running after 12 hours; moved on"; return false; }
                    continue;
                }
                string res = s.ContainsKey("Result") ? s["Result"] : "";
                string code = s.ContainsKey("ExecMainStatus") ? s["ExecMainStatus"] : "";
                ok = res == "success" && (code == "0" || code == "");
                message = ok ? "OK" : "failed (" + res + (code != "" ? ", exit " + code : "") + ")";
                return ok;
            }
        }
    }
}
