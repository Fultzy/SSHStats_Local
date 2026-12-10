using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>iDRAC sign-in for one server. The password is encrypted with Windows DPAPI for the current
    /// Windows user, so it can only be read back by this account on this PC.</summary>
    class IdracInfo
    {
        public string Host = "";
        public string User = "";
        public string Secret = "";      // DPAPI-protected password, base64
        public string Thumbprint = "";  // the iDRAC certificate seen first; any other is refused

        static string File_ { get { return Path.Combine(Config.Dir, "idrac.json"); } }

        public static Dictionary<string, IdracInfo> LoadAll()
        {
            try
            {
                if (File.Exists(File_))
                    return new JavaScriptSerializer().Deserialize<Dictionary<string, IdracInfo>>(File.ReadAllText(File_)) ?? new Dictionary<string, IdracInfo>();
            }
            catch (Exception) { }
            return new Dictionary<string, IdracInfo>();
        }

        public static IdracInfo For(string server)
        {
            IdracInfo i;
            return LoadAll().TryGetValue(server ?? "", out i) && i != null ? i : new IdracInfo();
        }

        public void Save(string server)
        {
            var all = LoadAll();
            all[server] = this;
            try { File.WriteAllText(File_, new JavaScriptSerializer().Serialize(all)); } catch (Exception) { }
        }

        public static void Forget(string server)
        {
            var all = LoadAll();
            if (all.Remove(server ?? "")) try { File.WriteAllText(File_, new JavaScriptSerializer().Serialize(all)); } catch (Exception) { }
        }

        public string Password
        {
            get
            {
                try { return string.IsNullOrEmpty(Secret) ? "" : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(Secret), null, DataProtectionScope.CurrentUser)); }
                catch (Exception) { return ""; }
            }
            set { Secret = string.IsNullOrEmpty(value) ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser)); }
        }
    }

    /// <summary>The few Redfish calls the app makes to a Dell iDRAC: read the power state and press power.</summary>
    static class Redfish
    {
        public const string SystemPath = "/redfish/v1/Systems/System.Embedded.1";
        static readonly Regex HostRe = new Regex(@"^[A-Za-z0-9][A-Za-z0-9.\-]*(:\d{1,5})?$");

        public static bool ValidHost(string h) { return HostRe.IsMatch(h ?? ""); }

        /// <summary>Returns (HTTP status, body). Accepts the iDRAC's self-signed certificate the first time
        /// and remembers it; afterwards only that exact certificate is accepted for this host.</summary>
        public static Task<Tuple<int, string>> Call(IdracInfo info, string password, string method, string path, string body)
        {
            return Task.Run(() =>
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11;
                var req = (HttpWebRequest)WebRequest.Create("https://" + info.Host + path);
                req.Method = method;
                req.Timeout = 20000;
                req.ReadWriteTimeout = 20000;
                req.Accept = "application/json";
                req.Headers[HttpRequestHeader.Authorization] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(info.User + ":" + password));
                string seen = null;
                req.ServerCertificateValidationCallback = (s, cert, chain, errors) =>
                {
                    if (cert == null) return false;
                    seen = cert.GetCertHashString();
                    return string.IsNullOrEmpty(info.Thumbprint) || string.Equals(seen, info.Thumbprint, StringComparison.OrdinalIgnoreCase);
                };
                try
                {
                    if (body != null)
                    {
                        req.ContentType = "application/json";
                        var b = Encoding.UTF8.GetBytes(body);
                        using (var st = req.GetRequestStream()) st.Write(b, 0, b.Length);
                    }
                    using (var r = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(r.GetResponseStream()))
                    {
                        if (string.IsNullOrEmpty(info.Thumbprint) && seen != null) info.Thumbprint = seen;
                        return Tuple.Create((int)r.StatusCode, sr.ReadToEnd());
                    }
                }
                catch (WebException we)
                {
                    var r = we.Response as HttpWebResponse;
                    if (r != null)
                        using (var sr = new StreamReader(r.GetResponseStream()))
                            return Tuple.Create((int)r.StatusCode, sr.ReadToEnd());
                    if (we.Status == WebExceptionStatus.TrustFailure && seen != null && !string.IsNullOrEmpty(info.Thumbprint))
                        throw new Exception("The iDRAC's certificate changed since last time, so the app won't send the password to it. "
                            + "If you replaced the certificate or the iDRAC on purpose, click Forget and sign in again.");
                    throw new Exception("Can't reach the iDRAC at " + info.Host + ": " + we.Message);
                }
            });
        }

        public static string Explain(Tuple<int, string> r)
        {
            if (r.Item1 == 401 || r.Item1 == 403) return "The iDRAC turned down that user name or password (or the user lacks power control rights).";
            if (r.Item1 == 404) return "This iDRAC doesn't answer Redfish. iDRAC8 needs firmware 2.40 or newer; until then use its web page.";
            string msg = null;
            try
            {
                var d = Json.Parse(r.Item2);
                var ext = Json.Arr(Json.Obj(d, "error"), "@Message.ExtendedInfo");
                msg = ext.Length > 0 ? Json.Str(ext[0], "Message") : Json.Str(Json.Obj(d, "error"), "message");
            }
            catch (Exception) { }
            return "The iDRAC answered " + r.Item1 + (msg != null ? ": " + msg : "");
        }
    }

    /// <summary>The Power window: restart or shut down through SSH, and power on / force off through the iDRAC.</summary>
    partial class MainWindow
    {
        Window powerWindow;

        void ShowPower()
        {
            if (powerWindow != null) { powerWindow.Activate(); return; }
            string srv = server;
            var win = ToolWindow("Power - " + srv, 640, 640);
            powerWindow = win;
            win.Closed += (s, e) => powerWindow = null;
            var sp = new StackPanel { Margin = new Thickness(18) };
            win.Content = new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

            // --- Through SSH (server is up)
            sp.Children.Add(Text("THE SERVER (over SSH)", 11, Theme.Dim, FontWeights.SemiBold));
            var sshNote = Text("Restart and shut down wait 1 minute, so you can still cancel.", 13, Theme.Dim);
            sshNote.TextWrapping = TextWrapping.Wrap;
            sshNote.Margin = new Thickness(0, 4, 0, 8);
            sp.Children.Add(sshNote);
            var row = new WrapPanel();
            var reboot = SmallButton("Restart server");
            var shutdown = SmallButton("Shut down server");
            var cancel = SmallButton("Cancel pending");
            row.Children.Add(reboot);
            row.Children.Add(shutdown);
            row.Children.Add(cancel);
            sp.Children.Add(row);
            var sshStatus = Text("", 13, Theme.Dim);
            sshStatus.TextWrapping = TextWrapping.Wrap;
            sshStatus.Margin = new Thickness(0, 8, 0, 0);
            sp.Children.Add(sshStatus);

            Func<string, Task> sshAct = async act =>
            {
                reboot.IsEnabled = shutdown.IsEnabled = cancel.IsEnabled = false;
                sshStatus.Foreground = Theme.Dim;
                sshStatus.Text = "Asking the server ...";
                var r = await Admin(srv, act);
                bool ok = IsOk(r);
                sshStatus.Text = ok ? (act == "cancel-shutdown" ? "Cancelled." : Json.Str(r, "message") + ". Cancel pending calls it off.") : Json.Str(r, "message");
                sshStatus.Foreground = Theme.B(ok ? (act == "cancel-shutdown" ? Theme.Green : Theme.Yellow) : Theme.Red);
                reboot.IsEnabled = shutdown.IsEnabled = cancel.IsEnabled = true;
            };
            reboot.Click += async (s, e) =>
            {
                if (Confirm("Restart " + srv + " in 1 minute?\n\nEverything on it (VMs and containers too) stops until it is back up.", "Restart server", win))
                    await sshAct("reboot");
            };
            shutdown.Click += async (s, e) =>
            {
                if (Confirm("Shut down " + srv + " in 1 minute?\n\nEverything on it stops. To turn it back on you need the iDRAC (below) or the power button.",
                    "Shut down server", win))
                    await sshAct("shutdown");
            };
            cancel.Click += async (s, e) => await sshAct("cancel-shutdown");

            // --- Through the iDRAC (works when the server is off or stuck)
            var head = Text("THE iDRAC (works when the server is off or frozen)", 11, Theme.Dim, FontWeights.SemiBold);
            head.Margin = new Thickness(0, 24, 0, 6);
            sp.Children.Add(head);
            var info = IdracInfo.For(srv);
            if (string.IsNullOrEmpty(info.Host))
            {
                string bmc = Json.Str(Json.Obj(lastSample, "ipmi"), "bmc_ip");
                if (bmc != null) info.Host = bmc;
            }
            if (string.IsNullOrEmpty(info.User)) info.User = "root";
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Func<string, UIElement, int> addRow = (label, ctl) =>
            {
                int r = grid.RowDefinitions.Count;
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var t = Text(label, 13, Theme.Title);
                t.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetRow(t, r);
                Grid.SetRow(ctl, r);
                Grid.SetColumn(ctl, 1);
                ((FrameworkElement)ctl).Margin = new Thickness(0, 3, 0, 3);
                grid.Children.Add(t);
                grid.Children.Add(ctl);
                return r;
            };
            var host = new TextBox { Text = info.Host, ToolTip = "The iDRAC's IP address (the app fills it in from IPMI when it can)" };
            var user = new TextBox { Text = info.User };
            var pass = new PasswordBox { Password = info.Password, Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge,
                Padding = new Thickness(6, 4, 6, 4), CaretBrush = Theme.Text };
            var remember = new CheckBox { Content = "Remember the password on this PC (encrypted for your Windows account)", Foreground = Theme.Text,
                IsChecked = !string.IsNullOrEmpty(info.Secret) };
            addRow("Address", host);
            addRow("User", user);
            addRow("Password", pass);
            addRow("", remember);
            sp.Children.Add(grid);

            var row2 = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            var state = SmallButton("Check power");
            var on = SmallButton("Power on");
            var gracefulOff = SmallButton("Shut down (graceful)", "Like a short press of the power button");
            var forceRestart = SmallButton("Force restart", "Like pressing reset: for a frozen server");
            var forceOff = SmallButton("Force off", "Like holding the power button: for a frozen server");
            var forget = SmallButton("Forget", "Remove the saved iDRAC sign-in for this server");
            on.Tag = "on";
            forceRestart.Tag = forceOff.Tag = "danger";
            foreach (var b in new[] { state, on, gracefulOff, forceRestart, forceOff, forget }) row2.Children.Add(b);
            sp.Children.Add(row2);
            var idStatus = Text("", 13, Theme.Dim);
            idStatus.TextWrapping = TextWrapping.Wrap;
            idStatus.Margin = new Thickness(0, 8, 0, 0);
            sp.Children.Add(idStatus);

            var note = Text("Security: the iDRAC can power the server on and off, so treat its password like a root password. "
                + "Best practice is a separate iDRAC user with only Operator rights for this app. If you tick Remember, the password "
                + "is stored in " + Path.Combine(Config.Dir, "idrac.json") + ", encrypted with Windows DPAPI so only your Windows "
                + "account on this PC can read it. The iDRAC's self-signed certificate is accepted the first time and remembered; "
                + "if it ever changes, the app refuses to send the password.", 12, Theme.Dim);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 18, 0, 0);
            sp.Children.Add(note);

            Func<bool> collect = () =>
            {
                string h = host.Text.Trim();
                if (!Redfish.ValidHost(h)) { idStatus.Text = "Enter the iDRAC's address, like 192.168.1.60."; idStatus.Foreground = Theme.B(Theme.Red); return false; }
                if (user.Text.Trim().Length == 0 || pass.Password.Length == 0) { idStatus.Text = "Enter the iDRAC user and password."; idStatus.Foreground = Theme.B(Theme.Red); return false; }
                if (h != info.Host) info.Thumbprint = "";
                info.Host = h;
                info.User = user.Text.Trim();
                return true;
            };
            Action save = () =>
            {
                info.Password = remember.IsChecked == true ? pass.Password : "";
                info.Save(srv);
            };
            Func<Task<string>> readState = async () =>
            {
                var r = await Redfish.Call(info, pass.Password, "GET", Redfish.SystemPath, null);
                if (r.Item1 != 200) throw new Exception(Redfish.Explain(r));
                save();
                return Json.Str(Json.Parse(r.Item2), "PowerState") ?? "unknown";
            };
            Func<string, string, Task> press = async (resetType, doing) =>
            {
                if (!collect()) return;
                foreach (UIElement b in row2.Children) b.IsEnabled = false;
                idStatus.Foreground = Theme.Dim;
                idStatus.Text = doing + " ...";
                try
                {
                    if (resetType == null)
                    {
                        string ps = await readState();
                        idStatus.Text = "The server is " + ps.ToLowerInvariant() + " (per the iDRAC).";
                        idStatus.Foreground = Theme.B(ps == "On" ? Theme.Green : Theme.Yellow);
                    }
                    else
                    {
                        var r = await Redfish.Call(info, pass.Password, "POST", Redfish.SystemPath + "/Actions/ComputerSystem.Reset",
                            "{\"ResetType\":\"" + resetType + "\"}");
                        if (r.Item1 >= 300) throw new Exception(Redfish.Explain(r));
                        save();
                        idStatus.Text = resetType == "On" ? "Powering on. The app reconnects once the server has booted (a T330 takes a few minutes)." : "Done: the iDRAC accepted " + resetType + ".";
                        idStatus.Foreground = Theme.B(Theme.Green);
                    }
                }
                catch (Exception ex)
                {
                    idStatus.Text = ex.Message;
                    idStatus.Foreground = Theme.B(Theme.Red);
                }
                foreach (UIElement b in row2.Children) b.IsEnabled = true;
            };
            state.Click += async (s, e) => await press(null, "Asking the iDRAC");
            on.Click += async (s, e) => await press("On", "Powering on");
            gracefulOff.Click += async (s, e) =>
            {
                if (Confirm("Ask " + srv + " to shut down, like a short press of its power button?", "Shut down through the iDRAC", win, "Shut down"))
                    await press("GracefulShutdown", "Asking it to shut down");
            };
            forceRestart.Click += async (s, e) =>
            {
                if (Confirm("Force restart " + srv + "?\n\nThis is like pressing reset: nothing gets saved or shut down cleanly. "
                    + "Use it only when the server is frozen.", "Force restart", win))
                    await press("ForceRestart", "Restarting");
            };
            forceOff.Click += async (s, e) =>
            {
                if (Confirm("Force " + srv + " off?\n\nThis is like holding the power button: everything stops at once and unsaved data is lost. "
                    + "Use it only when the server is frozen.", "Force off", win))
                    await press("ForceOff", "Turning it off");
            };
            forget.Click += (s, e) =>
            {
                IdracInfo.Forget(srv);
                info = new IdracInfo { Host = host.Text.Trim(), User = user.Text.Trim() };
                pass.Password = "";
                remember.IsChecked = false;
                idStatus.Text = "Forgot the saved iDRAC sign-in for " + srv + ".";
                idStatus.Foreground = Theme.Dim;
            };
            win.Show();
        }
    }
}
