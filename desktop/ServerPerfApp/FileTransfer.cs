using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ServerPerf
{
    /// <summary>Copies files and folders between this PC and the server through one ssh connection,
    /// as a tar stream: Windows' own tar.exe on the PC, and serverstat.py --recv / --send (GNU tar) on
    /// the server. The same SSH key login as the rest of the app; nothing else to install.</summary>
    class FileTransfer
    {
        public bool Upload;
        public string Server, RemoteDir, LocalDir;
        public List<string> Names = new List<string>();   // items in LocalDir (upload) or RemoteDir (download)
        public long Total;                                  // bytes of file data, for the percent
        public long Done;                                   // bytes through the pipe so far
        public DateTime Started;
        public volatile bool Cancelled;
        public string Error;                                // null when it worked
        public string Warnings = "";
        Process local, remote;

        public static string TarExe { get { return Path.Combine(Environment.SystemDirectory, "tar.exe"); } }

        public string Title
        {
            get
            {
                string what = Names.Count == 1 ? Names[0] : Names.Count + " items";
                return Upload ? "Uploading " + what + " to " + RemoteDir : "Downloading " + what + " to " + LocalDir;
            }
        }

        static string LocalQuote(string s)
        {
            // Windows command-line quoting for one argument (tar.exe uses the C runtime's rules).
            var sb = new StringBuilder("\"");
            int bs = 0;
            foreach (char c in s)
            {
                if (c == '\\') { bs++; continue; }
                if (c == '"') { sb.Append('\\', bs * 2 + 1).Append('"'); bs = 0; continue; }
                sb.Append('\\', bs).Append(c);
                bs = 0;
            }
            sb.Append('\\', bs * 2).Append('"');
            return sb.ToString();
        }

        /// <summary>Bytes of file data under some local paths (folders counted recursively).</summary>
        public static long LocalSize(IEnumerable<string> paths)
        {
            long total = 0;
            foreach (var p in paths)
            {
                try
                {
                    if (Directory.Exists(p))
                    {
                        var stack = new Stack<string>();
                        stack.Push(p);
                        while (stack.Count > 0)
                        {
                            var d = stack.Pop();
                            try
                            {
                                foreach (var f in Directory.EnumerateFiles(d))
                                    try { total += new FileInfo(f).Length; } catch (Exception) { }
                                foreach (var sub in Directory.EnumerateDirectories(d))
                                {
                                    // Don't follow junctions / symlinked folders.
                                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) stack.Push(sub);
                                }
                            }
                            catch (Exception) { }
                        }
                    }
                    else if (File.Exists(p)) total += new FileInfo(p).Length;
                }
                catch (Exception) { }
            }
            return total;
        }

        public void Cancel()
        {
            Cancelled = true;
            try { if (local != null && !local.HasExited) local.Kill(); } catch (Exception) { }
            try { if (remote != null && !remote.HasExited) remote.Kill(); } catch (Exception) { }
        }

        /// <summary>Run the copy (on a worker thread). Sets Error on failure.</summary>
        public Task Run()
        {
            return Task.Run(() =>
            {
                Started = DateTime.Now;
                try
                {
                    if (!File.Exists(TarExe))
                        throw new Exception("Windows' tar.exe wasn't found (" + TarExe + "). It comes with Windows 10 (1803) and later.");
                    if (Upload) DoUpload(); else DoDownload();
                }
                catch (Exception e)
                {
                    Error = Cancelled ? "Cancelled" : e.Message;
                }
                if (Cancelled && Error == null) Error = "Cancelled";
            });
        }

        void DoUpload()
        {
            var args = new StringBuilder("-c -f - -C ").Append(LocalQuote(LocalDir.TrimEnd('\\') + "\\")).Append(" --");
            foreach (var n in Names) args.Append(' ').Append(LocalQuote(n));
            local = Process.Start(new ProcessStartInfo(TarExe, args.ToString())
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
            });
            var localErr = local.StandardError.ReadToEndAsync();
            remote = Process.Start(Ssh.Start(Server, Config.Python + " " + Config.RemoteScript + " --recv"));
            var remoteErr = remote.StandardError.ReadToEndAsync();
            var remoteOut = remote.StandardOutput.ReadToEndAsync();
            var into = remote.StandardInput.BaseStream;
            var head = Encoding.UTF8.GetBytes(Json.Serialize(new Dictionary<string, object> { { "dest", RemoteDir } }) + "\n");
            into.Write(head, 0, head.Length);
            Pump(local.StandardOutput.BaseStream, into);
            try { into.Close(); } catch (Exception) { }
            local.WaitForExit();
            remote.WaitForExit();
            if (Cancelled) return;
            string le = localErr.Result.Trim(), json = remoteOut.Result.Split('\n').LastOrDefault(l => l.StartsWith("{"));
            if (json == null) throw new Exception(Ssh.Clean(remoteErr.Result, remote.ExitCode));
            var r = Json.Parse(json);
            bool ok = Json.Get(r, "ok") is bool && (bool)Json.Get(r, "ok");
            if (!ok) throw new Exception("The server couldn't save everything:\n" + Json.Str(r, "message"));
            if (local.ExitCode != 0 || le.Length > 0) Warnings = "Some files on this PC couldn't be read:\n" + Tail(le);
        }

        void DoDownload()
        {
            Directory.CreateDirectory(LocalDir);
            remote = Process.Start(Ssh.Start(Server, Config.Python + " " + Config.RemoteScript + " --send"));
            var remoteErr = remote.StandardError.ReadToEndAsync();
            var head = Encoding.UTF8.GetBytes(Json.Serialize(new Dictionary<string, object> { { "dir", RemoteDir }, { "names", Names.ToArray() } }) + "\n");
            remote.StandardInput.BaseStream.Write(head, 0, head.Length);
            remote.StandardInput.Close();
            local = Process.Start(new ProcessStartInfo(TarExe, "-x -f - -C " + LocalQuote(LocalDir.TrimEnd('\\') + "\\"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true,
                RedirectStandardOutput = true, StandardErrorEncoding = Encoding.UTF8,
            });
            var localErr = local.StandardError.ReadToEndAsync();
            local.StandardOutput.ReadToEndAsync();
            var into = local.StandardInput.BaseStream;
            Pump(remote.StandardOutput.BaseStream, into);
            try { into.Close(); } catch (Exception) { }
            remote.WaitForExit();
            local.WaitForExit();
            if (Cancelled) return;
            string re = remoteErr.Result.Trim(), le = localErr.Result.Trim();
            if (Done == 0 && remote.ExitCode != 0) throw new Exception(Ssh.Clean(re, remote.ExitCode));
            var warn = new List<string>();
            if (remote.ExitCode != 0 && re.Length > 0) warn.Add("Some files on the server couldn't be read:\n" + Tail(re));
            if (local.ExitCode != 0 && le.Length > 0)
                warn.Add("Some items couldn't be saved on this PC (names Windows doesn't allow, like ':' or '?', or links):\n" + Tail(le));
            Warnings = string.Join("\n\n", warn);
        }

        static string Tail(string s)
        {
            var lines = s.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
            return string.Join("\n", lines.Skip(Math.Max(0, lines.Count - 10)));
        }

        void Pump(Stream from, Stream to)
        {
            var buf = new byte[1 << 20];
            int n;
            while (!Cancelled && (n = from.Read(buf, 0, buf.Length)) > 0)
            {
                to.Write(buf, 0, n);
                Interlocked.Add(ref Done, n);
            }
            to.Flush();
        }
    }
}
