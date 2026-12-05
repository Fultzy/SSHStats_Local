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

        public static string Server
        {
            get
            {
                try { return File.Exists(ServerFile) ? File.ReadAllLines(ServerFile)[0].Trim() : null; }
                catch (Exception) { return null; }
            }
            set
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(ServerFile, value.Trim() + "\r\n");
            }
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
