using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ServerPerf
{
    /// <summary>Runs serverstat.py on the server through the Windows OpenSSH client.</summary>
    static class Ssh
    {
        /// <summary>Start a command on the server. Collector commands are adjusted to the server's OS (see ServerOs).</summary>
        public static ProcessStartInfo Start(string server, string remoteCmd)
        {
            return StartRaw(server, ServerOs.ForServer(server, remoteCmd));
        }

        /// <summary>Start a command on the server exactly as given.</summary>
        public static ProcessStartInfo StartRaw(string server, string remoteCmd)
        {
            var args = new StringBuilder();
            args.Append("-T -o BatchMode=yes -o ConnectTimeout=10 -o ServerAliveInterval=10 -o ServerAliveCountMax=3 ");
            args.Append("-p ").Append(Config.Port).Append(' ');
            args.Append(Quote(server)).Append(' ').Append(Quote(remoteCmd));
            return new ProcessStartInfo(Config.SshPath, args.ToString())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
        }

        static string Quote(string s)
        {
            return "\"" + s.Replace("\"", "\\\"") + "\"";
        }

        /// <summary>Run a command and return its output (the last line starting with '{').</summary>
        public static Task<string> RunJson(string server, string remoteCmd)
        {
            return Task.Run(() =>
            {
                using (var p = Process.Start(Start(server, remoteCmd)))
                {
                    p.StandardInput.Close();
                    var err = p.StandardError.ReadToEndAsync();
                    string line, json = null;
                    while ((line = p.StandardOutput.ReadLine()) != null)
                        if (line.StartsWith("{")) json = line;
                    p.WaitForExit();
                    if (json == null)
                        throw new Exception(Clean(err.Result, p.ExitCode));
                    return json;
                }
            });
        }

        /// <summary>Run a long command, handing each {"line": ...} text on as it arrives (on a worker thread).
        /// Returns the final JSON answer (the last '{' line that isn't a progress line).</summary>
        public static Task<string> RunLines(string server, string remoteCmd, Action<string> onLine)
        {
            return RunStream(server, remoteCmd, null, d => onLine(Json.Str(d, "line") ?? ""));
        }

        /// <summary>Like RunLines, but hands on the whole progress object and can send one line on stdin
        /// (for secrets, which then never appear on a command line). started gets the ssh process, to kill it on cancel.</summary>
        public static Task<string> RunStream(string server, string remoteCmd, string stdinLine, Action<System.Collections.Generic.Dictionary<string, object>> onProgress,
            Action<Process> started = null)
        {
            return Task.Run(() =>
            {
                using (var p = Process.Start(Start(server, remoteCmd)))
                {
                    if (started != null) started(p);
                    if (stdinLine != null) p.StandardInput.WriteLine(stdinLine);
                    p.StandardInput.Close();
                    var err = p.StandardError.ReadToEndAsync();
                    string line, json = null;
                    while ((line = p.StandardOutput.ReadLine()) != null)
                    {
                        if (!line.StartsWith("{")) continue;
                        if (line.StartsWith("{\"line\""))
                        {
                            try { onProgress(Json.Parse(line)); } catch (Exception) { }
                        }
                        else json = line;
                    }
                    p.WaitForExit();
                    if (json == null)
                        throw new Exception(Clean(err.Result, p.ExitCode));
                    return json;
                }
            });
        }

        /// <summary>Run a command that prints plain text (like install.sh), handing on every line of its
        /// output and errors as they arrive (on worker threads). Can send one line on stdin, for a sudo
        /// password, which then never appears on a command line. Returns ssh's exit code (255: couldn't connect).</summary>
        public static Task<int> RunText(string server, string remoteCmd, string stdinLine, Action<string> onLine)
        {
            return Task.Run(() =>
            {
                using (var p = Process.Start(StartRaw(server, remoteCmd)))
                {
                    if (stdinLine != null) p.StandardInput.WriteLine(stdinLine);
                    p.StandardInput.Close();
                    var errs = Task.Run(() =>
                    {
                        string l;
                        while ((l = p.StandardError.ReadLine()) != null) onLine(l);
                    });
                    string line;
                    while ((line = p.StandardOutput.ReadLine()) != null) onLine(line);
                    p.WaitForExit();
                    errs.Wait(2000);
                    return p.ExitCode;
                }
            });
        }

        public static string Clean(string err, int code)
        {
            err = (err ?? "").Trim();
            if (err.Length > 300) err = err.Substring(err.Length - 300);
            return err.Length > 0 ? err : "ssh exited with code " + code;
        }

        /// <summary>Copy one file to the server with scp (next to ssh.exe). remoteName is relative to the
        /// login's home folder. Blocking; throws with scp's error when it fails.</summary>
        public static void Upload(string server, string localPath, string remoteName)
        {
            string ssh = Config.SshPath;
            string scp = ssh == "ssh" ? "scp" : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(ssh), "scp.exe");
            string args = "-B -q -o BatchMode=yes -o ConnectTimeout=10 -P " + Config.Port + " "
                + Quote(localPath) + " " + Quote(server + ":" + remoteName);
            var psi = new ProcessStartInfo(scp, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
            };
            using (var p = Process.Start(psi))
            {
                var err = p.StandardError.ReadToEndAsync();
                p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(60000)) { try { p.Kill(); } catch (Exception) { } throw new Exception("Copying the installer timed out"); }
                if (p.ExitCode != 0) throw new Exception("Couldn't copy the installer: " + Clean(err.Result, p.ExitCode));
            }
        }
    }

    /// <summary>Keeps a --stream running, reconnecting when it drops. Events arrive on a worker thread.</summary>
    class StatStream
    {
        public event Action<string> Line;          // one JSON sample
        public event Action<string> Status;        // connecting / errors

        readonly string server;
        volatile bool stopped;
        Process proc;
        Thread thread;

        readonly double interval;

        readonly string extra;

        public StatStream(string server, double interval = 0, string extra = null) { this.server = server; this.interval = interval; this.extra = extra; }

        public void Start()
        {
            thread = new Thread(Run) { IsBackground = true, Name = "ssh stream" };
            thread.Start();
        }

        public void Stop()
        {
            stopped = true;
            try { if (proc != null && !proc.HasExited) proc.Kill(); } catch (Exception) { }
        }

        void Run()
        {
            while (!stopped)
            {
                string error = null;
                try
                {
                    Raise(Status, "Connecting to " + server + " ...");
                    // Find out once whether it's Linux or Windows: they run the collector differently.
                    if (ServerOs.Get(server) == null)
                    {
                        try { ServerOs.Detect(server); } catch (Exception) { }
                    }
                    string cmd = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "{0} {1} --stream -i {2}{3}", Config.Python, Config.RemoteScript, interval > 0 ? interval : Config.Interval,
                        extra == null ? "" : " " + extra);
                    var psi = Ssh.Start(server, cmd);
                    using (var p = Process.Start(psi))
                    {
                        proc = p;
                        p.StandardInput.Close();
                        var err = p.StandardError.ReadToEndAsync();
                        string line;
                        while (!stopped && (line = p.StandardOutput.ReadLine()) != null)
                        {
                            if (line.StartsWith("{")) Raise(Line, line);
                        }
                        p.WaitForExit(3000);
                        if (!stopped)
                            error = Ssh.Clean(err.Wait(1000) ? err.Result : "", p.HasExited ? p.ExitCode : -1);
                    }
                }
                catch (Exception e)
                {
                    error = e.Message;
                }
                if (stopped) break;
                Raise(Status, "Connection lost: " + error + "  Retrying in 5 s.");
                for (int i = 0; i < 50 && !stopped; i++) Thread.Sleep(100);
            }
        }

        static void Raise(Action<string> ev, string s)
        {
            var h = ev;
            if (h != null) h(s);
        }
    }
}
