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
    /// <summary>Open desktop: Windows Remote Desktop (mstsc) to xrdp (Linux) or Windows' own Remote Desktop inside a VM. Goes straight to the
    /// VM when this PC has a route to the VM network (faster, can use UDP), otherwise through an SSH tunnel from this PC to the server that
    /// closes with the window. Nothing new is opened on the network either way.</summary>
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

        /// <summary>Speed settings for the .rdp file. Neither the server nor the VMs have a GPU, so everything on screen is drawn and
        /// encoded by the CPU: fewer effects means fewer changed pixels to send. Fixed "LAN" quality skips the slow network probe.</summary>
        static IEnumerable<string> RdpSpeedLines(bool full)
        {
            yield return "session bpp:i:32";               // needed for the GFX/H.264 mode Windows VMs use; xrdp handles it fine
            yield return "connection type:i:6";            // LAN
            yield return "networkautodetect:i:0";
            yield return "bandwidthautodetect:i:1";
            yield return "compression:i:1";
            yield return "bitmapcachepersistenable:i:1";
            int plain = full ? 0 : 1;   // full look: wallpaper, live window dragging, animations, themes, transparency
            yield return "disable wallpaper:i:" + plain;
            yield return "disable full window drag:i:" + plain;   // plain: outline while dragging windows instead of redrawing them
            yield return "disable menu anims:i:" + plain;
            yield return "disable themes:i:0";
            yield return "allow desktop composition:i:" + (full ? 1 : 0);
            yield return "disable cursor setting:i:0";
            yield return "allow font smoothing:i:1";
            yield return "videoplaybackmode:i:1";
            yield return "audiocapturemode:i:0";
            yield return "redirectprinters:i:0";
            yield return "redirectcomports:i:0";
            yield return "redirectsmartcards:i:0";
            yield return "autoreconnection enabled:i:1";
        }

        static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        /// <summary>True when this PC can open a TCP connection straight to the VM's Remote Desktop port (a route to the VM network exists).</summary>
        static Task<bool> CanReachDirect(string ip, int port = 3389)
        {
            return Task.Run(() =>
            {
                try
                {
                    using (var c = new TcpClient())
                    {
                        var t = c.ConnectAsync(ip, port);
                        return t.Wait(800) && c.Connected;
                    }
                }
                catch (Exception) { return false; }
            });
        }

        /// <param name="self">The server's own desktop instead of a VM's; ip is not used then.</param>
        /// <param name="gnome">GNOME's Remote Login answers there: it hands the connection over, which mstsc must be told to accept.</param>
        async void OpenDesktop(string name, string ip, string user, bool self = false, int rdpPort = 3389, bool gnome = false)
        {
            string srv = server;
            if (self) ip = srv.Substring(srv.IndexOf('@') + 1);
            else
            if (string.IsNullOrEmpty(ip) || !Ipv4Re.IsMatch(ip))
            {
                Tell(name + " has no IP address yet. Wait for it to finish starting, then try again. (A VM without the incus agent gets its "
                    + "address from the network's DHCP list, which can take a minute after boot.)", "Open desktop");
                return;
            }

            // Direct: when this PC has a route to the VM network, Remote Desktop goes straight to the VM and can use UDP, which is
            // much smoother than RDP squeezed through an SSH tunnel (TCP only). Otherwise fall back to the tunnel.
            bool direct = (settings == null || settings.RdpRoute != "tunnel") && (!self || Ipv4Re.IsMatch(ip)) && await CanReachDirect(ip, rdpPort);
            Process tunnel = null;
            string address = rdpPort == 3389 ? ip : ip + ":" + rdpPort;
            if (!direct)
            {
                int port = FreePort();
                address = "127.0.0.1:" + port;
                var psi = new ProcessStartInfo(Config.SshPath,
                    "-N -T -o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=15 -o ConnectTimeout=10 -o IPQoS=lowdelay -p " + Config.Port
                    + " -L 127.0.0.1:" + port + ":" + (self ? "127.0.0.1" : ip) + ":" + rdpPort + " \"" + srv.Replace("\"", "") + "\"")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true,
                };
                try { tunnel = Process.Start(psi); }
                catch (Exception e) { Tell("Could not start ssh: " + e.Message, "Open desktop"); return; }
                var t0 = tunnel;
                lock (tunnels) tunnels.Add(t0);
                var err = t0.StandardError.ReadToEndAsync();

                // Wait for the tunnel to listen.
                bool up = await Task.Run(() =>
                {
                    for (int i = 0; i < 60 && !t0.HasExited; i++)
                    {
                        try { using (var c = new TcpClient()) { c.Connect(IPAddress.Loopback, port); return true; } }
                        catch (SocketException) { Thread.Sleep(250); }
                    }
                    return false;
                });
                if (!up)
                {
                    try { if (!t0.HasExited) t0.Kill(); } catch (Exception) { }
                    string why = err.Wait(2000) ? err.Result.Trim() : "";
                    Tell("Could not open the tunnel to " + name + ". " + (why.Length > 0 ? why : "ssh gave no reason."), "Open desktop");
                    return;
                }
            }

            // A small .rdp file: the VM (or the local tunnel end), user name filled in, fits the screen, speed settings.
            string rdp = Path.Combine(Config.Dir, "desktop-" + Regex.Replace(name, "[^A-Za-z0-9-]", "_") + ".rdp");
            var sb = new StringBuilder();
            sb.AppendLine("full address:s:" + address);
            if (!string.IsNullOrEmpty(user)) sb.AppendLine("username:s:" + user);
            if (gnome) sb.AppendLine("use redirection server name:i:1");
            foreach (var l in RdpSizeLines()) sb.AppendLine(l);
            foreach (var l in RdpSpeedLines(settings == null || settings.RdpFullLook)) sb.AppendLine(l);
            // xrdp's and Windows' certificates are self-signed. Through the tunnel SSH protects the link, so don't ask. Direct, warn about
            // the certificate (tick "Don't ask me again" the first time) so a different machine answering on that address gets noticed.
            sb.AppendLine("authentication level:i:" + (direct ? 2 : 0));
            sb.AppendLine("prompt for credentials:i:1");
            sb.AppendLine("redirectclipboard:i:1");      // copy and paste both ways, text and files
            if (settings == null || settings.RdpShareDrives)
            {
                sb.AppendLine("drivestoredirect:s:*");    // this PC's drives (and USB sticks plugged in later) show up inside the VM
                sb.AppendLine("redirectdrives:i:1");
            }
            sb.AppendLine("keyboardhook:i:1");           // Windows key, Alt+Tab and other combos go to the VM, also in a window
            sb.AppendLine("audiomode:i:2");
            try { File.WriteAllText(rdp, sb.ToString()); }
            catch (Exception e) { Tell("Could not write " + rdp + ": " + e.Message, "Open desktop"); return; }

            Process mstsc;
            var started = DateTime.Now;
            try { mstsc = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mstsc.exe"), "\"" + rdp + "\"") { UseShellExecute = false }); }
            catch (Exception e)
            {
                try { if (tunnel != null) tunnel.Kill(); } catch (Exception) { }
                Tell("Could not start Remote Desktop (mstsc): " + e.Message, "Open desktop");
                return;
            }
            // Close the tunnel when Remote Desktop closes (if mstsc hands off and exits right away, keep it until the app exits).
            await Task.Run(() => { try { mstsc.WaitForExit(); } catch (Exception) { } });
            if (tunnel != null && (DateTime.Now - started).TotalSeconds > 15)
            {
                try { if (!tunnel.HasExited) tunnel.Kill(); } catch (Exception) { }
                lock (tunnels) tunnels.Remove(tunnel);
            }
        }
    }
}
