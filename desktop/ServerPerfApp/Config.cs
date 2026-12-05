using System;
using System.IO;

namespace ServerPerf
{
    /// <summary>Settings shared with the console viewer: %USERPROFILE%\serverperf\server.txt.</summary>
    static class Config
    {
        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "serverperf"); }
        }

        static string ServerFile { get { return Path.Combine(Dir, "server.txt"); } }

        /// <summary>Every server, one per line; the first is the one shown (and the console's default).</summary>
        public static System.Collections.Generic.List<string> Servers
        {
            get
            {
                var list = new System.Collections.Generic.List<string>();
                try
                {
                    if (File.Exists(ServerFile))
                        foreach (var l in File.ReadAllLines(ServerFile))
                        {
                            string t = l.Trim();
                            if (t.Length > 0 && !t.StartsWith("#") && !list.Contains(t)) list.Add(t);
                        }
                }
                catch (Exception) { }
                return list;
            }
            set
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(ServerFile, string.Join("\r\n", value) + "\r\n");
            }
        }

        /// <summary>The current server. Setting it moves it to the front, adding it if new.</summary>
        public static string Server
        {
            get { var l = Servers; return l.Count > 0 ? l[0] : null; }
            set
            {
                var l = Servers;
                l.Remove(value.Trim());
                l.Insert(0, value.Trim());
                Servers = l;
            }
        }

        public static void RemoveServer(string s)
        {
            var l = Servers;
            l.Remove(s);
            Servers = l;
        }

        public static int Port = 22;
        public static string RemoteScript = "~/serverperf/serverstat.py";
        public static string Python = "python3";
        public static double Interval = 2;

        public static string SshPath
        {
            get
            {
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                foreach (var p in new[] {
                    Path.Combine(win, @"System32\OpenSSH\ssh.exe"),
                    Path.Combine(win, @"Sysnative\OpenSSH\ssh.exe") })
                {
                    if (File.Exists(p)) return p;
                }
                return "ssh";  // anywhere on PATH (Git for Windows, ...)
            }
        }
    }
}
