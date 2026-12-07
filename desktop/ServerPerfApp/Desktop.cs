using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ServerPerf
{
    /// <summary>Open desktop: Windows Remote Desktop (mstsc) to xrdp (Linux) or Windows' own Remote Desktop inside a VM, through an SSH tunnel
    /// from this PC to the server. Nothing new is opened on the network; the tunnel closes with the window.</summary>
    partial class MainWindow
    {
        readonly List<Process> tunnels = new List<Process>();
        static readonly Regex Ipv4Re = new Regex(@"^\d{1,3}(\.\d{1,3}){3}$");

        void CloseTunnels()
        {
            lock (tunnels)
            {
                foreach (var t in tunnels) try { if (!t.HasExited) t.Kill(); } catch (Exception) { }
                tunnels.Clear();
            }
        }

        /// <summary>Screen size lines for the .rdp file, from the Settings choice and the monitor the app is on.</summary>
        IEnumerable<string> RdpSizeLines()
        {
            string choice = settings != null ? settings.RdpSize ?? "full" : "full";
            System.Drawing.Rectangle bounds, work;
            try
            {
                var scr = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
                bounds = scr.Bounds;
                work = scr.WorkingArea;
            }
            catch (Exception)
            {
                bounds = work = new System.Drawing.Rectangle(0, 0, 1920, 1080);
            }
            int w, h;
            var m = Regex.Match(choice, @"^(\d{3,5})x(\d{3,5})$");
            if (m.Success) { w = int.Parse(m.Groups[1].Value); h = int.Parse(m.Groups[2].Value); }
            else if (choice == "fit") { w = work.Width - 24; h = work.Height - 64; }
            else { w = bounds.Width; h = bounds.Height; }
            w = Math.Max(800, w / 4 * 4);   // even sizes keep xrdp happy
            h = Math.Max(600, h / 2 * 2);
            yield return "screen mode id:i:" + (choice == "full" ? 2 : 1);
            yield return "desktopwidth:i:" + w;
            yield return "desktopheight:i:" + h;
            yield return "smart sizing:i:1";
            yield return "dynamic resolution:i:1";
            if (choice == "fit") yield return "winposstr:s:0,1," + work.Left + "," + work.Top + "," + (work.Left + work.Width) + "," + (work.Top + work.Height);
        }

        static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        async void OpenDesktop(string name, string ip, string user)
        {
            string srv = server;
            if (string.IsNullOrEmpty(ip) || !Ipv4Re.IsMatch(ip))
            {
                Tell(name + " has no IP address yet. Wait for it to finish starting, then try again. (A VM without the incus agent gets its "
                    + "address from the network's DHCP list, which can take a minute after boot.)", "Open desktop");
                return;
            }
            int port = FreePort();
            var psi = new ProcessStartInfo(Config.SshPath,
                "-N -T -o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=15 -o ConnectTimeout=10 -p " + Config.Port
                + " -L 127.0.0.1:" + port + ":" + ip + ":3389 \"" + srv.Replace("\"", "") + "\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true,
            };
            Process tunnel;
            try { tunnel = Process.Start(psi); }
            catch (Exception e) { Tell("Could not start ssh: " + e.Message, "Open desktop"); return; }
            lock (tunnels) tunnels.Add(tunnel);
            var err = tunnel.StandardError.ReadToEndAsync();

            // Wait for the tunnel to listen.
            bool up = await Task.Run(() =>
            {
                for (int i = 0; i < 60 && !tunnel.HasExited; i++)
                {
                    try { using (var c = new TcpClient()) { c.Connect(IPAddress.Loopback, port); return true; } }
                    catch (SocketException) { Thread.Sleep(250); }
                }
                return false;
            });
            if (!up)
            {
                try { if (!tunnel.HasExited) tunnel.Kill(); } catch (Exception) { }
                string why = err.Wait(2000) ? err.Result.Trim() : "";
                Tell("Could not open the tunnel to " + name + ". " + (why.Length > 0 ? why : "ssh gave no reason."), "Open desktop");
                return;
            }

            // A small .rdp file: localhost tunnel, user name filled in, fits the screen.
            string rdp = Path.Combine(Config.Dir, "desktop-" + Regex.Replace(name, "[^A-Za-z0-9-]", "_") + ".rdp");
            var sb = new StringBuilder();
            sb.AppendLine("full address:s:127.0.0.1:" + port);
            if (!string.IsNullOrEmpty(user)) sb.AppendLine("username:s:" + user);
            foreach (var l in RdpSizeLines()) sb.AppendLine(l);
            sb.AppendLine("session bpp:i:32");
            sb.AppendLine("authentication level:i:0");   // xrdp's and Windows' certificates are self-signed; the SSH tunnel is what protects the link
            sb.AppendLine("prompt for credentials:i:1");
            sb.AppendLine("redirectclipboard:i:1");      // copy and paste both ways
            sb.AppendLine("keyboardhook:i:1");           // Windows key, Alt+Tab and other combos go to the VM, also in a window
            sb.AppendLine("audiomode:i:2");
            try { File.WriteAllText(rdp, sb.ToString()); }
            catch (Exception e) { Tell("Could not write " + rdp + ": " + e.Message, "Open desktop"); return; }

            Process mstsc;
            var started = DateTime.Now;
            try { mstsc = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mstsc.exe"), "\"" + rdp + "\"") { UseShellExecute = false }); }
            catch (Exception e)
            {
                try { tunnel.Kill(); } catch (Exception) { }
                Tell("Could not start Remote Desktop (mstsc): " + e.Message, "Open desktop");
                return;
            }
            // Close the tunnel when Remote Desktop closes (if mstsc hands off and exits right away, keep it until the app exits).
            await Task.Run(() => { try { mstsc.WaitForExit(); } catch (Exception) { } });
            if ((DateTime.Now - started).TotalSeconds > 15)
            {
                try { if (!tunnel.HasExited) tunnel.Kill(); } catch (Exception) { }
                lock (tunnels) tunnels.Remove(tunnel);
            }
        }
    }
}
