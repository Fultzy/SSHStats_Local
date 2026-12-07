using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>The New VM or container window: pick an image, size and storage pool, then launch it with live
    /// progress. The Ubuntu Desktop preset also sets up Remote Desktop inside the VM.</summary>
    partial class MainWindow
    {
        Window newInstWindow;
        static readonly Regex InstNameRe = new Regex(@"^[A-Za-z][A-Za-z0-9-]{0,62}$");
        static readonly Regex DeskUserRe = new Regex(@"^[a-z_][a-z0-9_-]{0,31}$");
        static readonly Regex WinUserRe = new Regex(@"^[A-Za-z0-9][A-Za-z0-9._@\\-]{0,63}$");

        void ShowNewInstance()
        {
            if (newInstWindow != null) { newInstWindow.Activate(); return; }
            string srv = server;
            var win = ToolWindow("New VM or container on " + srv, 760, 820);
            newInstWindow = win;
            bool running = false;
            win.Closing += (s, e) =>
            {
                if (running && !Confirm("The new instance keeps being created on the server; you just won't see the progress here. Close anyway?", "Still creating", win, "Close"))
                    e.Cancel = true;
            };
            win.Closed += (s, e) => newInstWindow = null;

            var sp = new StackPanel { Margin = new Thickness(18) };
            win.Content = new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Action<string, FrameworkElement, string> addRow = (label, ctl, tip) =>
            {
                int r = grid.RowDefinitions.Count;
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var t = Text(label, 13, Theme.Title);
                t.VerticalAlignment = VerticalAlignment.Center;
                if (tip != null) { t.ToolTip = tip; ctl.ToolTip = tip; }
                Grid.SetRow(t, r);
                Grid.SetRow(ctl, r);
                Grid.SetColumn(ctl, 1);
                ctl.Margin = new Thickness(0, 4, 0, 4);
                grid.Children.Add(t);
                grid.Children.Add(ctl);
            };
            Func<double, TextBox> numBox = w => new TextBox { Width = w, HorizontalAlignment = HorizontalAlignment.Left };

            var preset = new ComboBox();
            var image = new TextBox();
            var typeRow = new StackPanel { Orientation = Orientation.Horizontal };
            var asCt = new RadioButton { Content = "Container", Foreground = Theme.Text, IsChecked = true, Margin = new Thickness(0, 0, 18, 0), GroupName = "kind" };
            var asVm = new RadioButton { Content = "Virtual machine", Foreground = Theme.Text, GroupName = "kind" };
            typeRow.Children.Add(asCt);
            typeRow.Children.Add(asVm);
            var name = new TextBox();
            var cpu = numBox(80);
            var mem = numBox(80);
            var disk = numBox(80);
            var pool = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
            addRow("Start from", preset, null);
            addRow("Image", image, "Any Incus image, like images:debian/12 (see: incus image list images:)");
            addRow("Type", typeRow, "Containers share the server's kernel and are light. VMs are full computers (needed for a desktop).");
            addRow("Name", name, "Letters, digits and dashes, starting with a letter");
            addRow("CPU cores", cpu, "0 = no limit");
            addRow("Memory (GiB)", mem, "0 = no limit");
            addRow("Disk (GiB)", disk, "0 = the image's default size");
            addRow("Storage pool", pool, null);
            sp.Children.Add(grid);

            // Desktop part
            var deskBox = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
            deskBox.Children.Add(Text("REMOTE DESKTOP", 11, Theme.Dim, FontWeights.SemiBold));
            var deskNote = Text("The app installs xrdp inside the VM and creates this user for you. Open desktop on the instance then shows "
                + "the Ubuntu desktop in Windows Remote Desktop, through an SSH tunnel, so nothing is opened up on your network.", 13, Theme.Dim);
            deskNote.TextWrapping = TextWrapping.Wrap;
            deskNote.Margin = new Thickness(0, 4, 0, 6);
            deskBox.Children.Add(deskNote);
            var dgrid = new Grid();
            dgrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            dgrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var duser = new TextBox { Width = 200, HorizontalAlignment = HorizontalAlignment.Left, Text = (Environment.UserName ?? "").ToLowerInvariant() };
            if (!DeskUserRe.IsMatch(duser.Text) || duser.Text == "ubuntu" || duser.Text == "root") duser.Text = "desk";
            Func<PasswordBox> pwBox = () => new PasswordBox { Width = 200, HorizontalAlignment = HorizontalAlignment.Left, Background = Theme.ChartBack,
                Foreground = Theme.Text, BorderBrush = Theme.CardEdge, Padding = new Thickness(6, 4, 6, 4), CaretBrush = Theme.Text };
            var dpw = pwBox();
            var dpw2 = pwBox();
            int dr = 0;
            foreach (var pair in new[] { Tuple.Create("User", (FrameworkElement)duser), Tuple.Create("Password", (FrameworkElement)dpw), Tuple.Create("Again", (FrameworkElement)dpw2) })
            {
                dgrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var t = Text(pair.Item1, 13, Theme.Title);
                t.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetRow(t, dr);
                Grid.SetRow(pair.Item2, dr);
                Grid.SetColumn(pair.Item2, 1);
                pair.Item2.Margin = new Thickness(0, 4, 0, 4);
                dgrid.Children.Add(t);
                dgrid.Children.Add(pair.Item2);
                dr++;
            }
            deskBox.Children.Add(dgrid);
            deskBox.Visibility = Visibility.Collapsed;
            sp.Children.Add(deskBox);

            var create = SmallButton("Create");
            create.Tag = "on";
            create.HorizontalAlignment = HorizontalAlignment.Left;
            create.Margin = new Thickness(0, 16, 0, 0);
            create.IsEnabled = false;
            sp.Children.Add(create);
            var status = Text("Loading storage pools ...", 13, Theme.Dim);
            status.TextWrapping = TextWrapping.Wrap;
            status.Margin = new Thickness(0, 10, 0, 0);
            sp.Children.Add(status);
            var progress = new ProgressBar { Height = 4, Margin = new Thickness(0, 8, 0, 0), IsIndeterminate = true, Visibility = Visibility.Collapsed,
                Foreground = Theme.B(Theme.Accent), Background = Theme.ChartBack, BorderThickness = new Thickness(0) };
            sp.Children.Add(progress);
            var box = new TextBox
            {
                IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12, TextWrapping = TextWrapping.NoWrap, Height = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge, Padding = new Thickness(8),
                Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed,
            };
            sp.Children.Add(box);
            var openDesk = SmallButton("Open desktop");
            openDesk.HorizontalAlignment = HorizontalAlignment.Left;
            openDesk.Margin = new Thickness(0, 10, 0, 0);
            openDesk.Visibility = Visibility.Collapsed;
            sp.Children.Add(openDesk);

            object[] presets = new object[0];
            Action<object> applyPreset = p =>
            {
                bool desk = Json.Get(p, "desktop") is bool && (bool)Json.Get(p, "desktop");
                if (p != null)
                {
                    image.Text = Json.Str(p, "image") ?? "";
                    (Json.Str(p, "type") == "vm" ? asVm : asCt).IsChecked = true;
                    cpu.Text = Json.Str(p, "cpu") ?? "2";
                    mem.Text = Json.Str(p, "memory_gib") ?? "2";
                    disk.Text = Json.Str(p, "disk_gib") ?? "0";
                    string img = (Json.Str(p, "image") ?? "x").Split(':').Last();
                    string baseName = desk ? "ubuntu-desktop" : Regex.Replace(img.Replace("/", "-").Replace(".", ""), "[^A-Za-z0-9-]", "");
                    var names = new HashSet<string>(Json.Arr(lastSample, "instances").Select(x => Json.Str(x, "name")));
                    string n = baseName;
                    for (int k = 2; names.Contains(n); k++) n = baseName + "-" + k;
                    name.Text = n;
                }
                deskBox.Visibility = desk ? Visibility.Visible : Visibility.Collapsed;
            };
            preset.SelectionChanged += (s, e) =>
            {
                int k = preset.SelectedIndex;
                applyPreset(k >= 0 && k < presets.Length ? presets[k] : null);
            };

            Action load = async () =>
            {
                try
                {
                    var o = Json.Parse(await Ssh.RunJson(srv, Config.Python + " " + Config.RemoteScript + " --incus-options"));
                    presets = Json.Arr(o, "presets");
                    foreach (var p in presets) preset.Items.Add(Json.Str(p, "label"));
                    preset.Items.Add("Something else (type the image)");
                    string def = Json.Str(o, "default_pool");
                    foreach (var pl in Json.Arr(o, "pools"))
                        pool.Items.Add(Json.Str(pl, "name") + (Json.Str(pl, "driver") != null ? "  (" + Json.Str(pl, "driver") + ")" : ""));
                    var pnames = Json.Arr(o, "pools").Select(x => Json.Str(x, "name")).ToList();
                    int fast = pnames.IndexOf("fast");
                    pool.SelectedIndex = fast >= 0 ? fast : Math.Max(0, pnames.IndexOf(def));
                    pool.Tag = pnames;
                    preset.SelectedIndex = 0;
                    if (Json.Str(o, "error") != null) { status.Text = Json.Str(o, "error"); status.Foreground = Theme.B(Theme.Red); }
                    else status.Text = "The first time an image is used, the server downloads it, which can take a few minutes.";
                    create.IsEnabled = true;
                }
                catch (Exception ex)
                {
                    status.Text = ex.Message.Contains("unrecognized arguments") ? "The server script is too old for this. Run the server update command." : ex.Message;
                    status.Foreground = Theme.B(Theme.Red);
                }
            };

            string madeName = null, madeUser = null;
            create.Click += async (s, e) =>
            {
                string n = name.Text.Trim(), img = image.Text.Trim();
                int c, m, d;
                Func<string, bool> bad = why => { status.Text = why; status.Foreground = Theme.B(Theme.Red); return false; };
                if (!InstNameRe.IsMatch(n)) { bad("The name may use letters, digits and dashes, and must start with a letter."); return; }
                if (Json.Arr(lastSample, "instances").Any(x => Json.Str(x, "name") == n)) { bad(n + " already exists. Pick another name."); return; }
                if (!Regex.IsMatch(img, @"^[A-Za-z0-9-]{1,40}:[A-Za-z0-9._/-]{1,100}$")) { bad("Enter an image like images:debian/12"); return; }
                if (!int.TryParse(cpu.Text.Trim(), out c) || !int.TryParse(mem.Text.Trim(), out m) || !int.TryParse(disk.Text.Trim(), out d) || c < 0 || m < 0 || d < 0)
                { bad("CPU, memory and disk must be whole numbers (0 = default)."); return; }
                bool vm = asVm.IsChecked == true;
                bool desk = deskBox.Visibility == Visibility.Visible;
                var pnames = pool.Tag as List<string>;
                string pl = pnames != null && pool.SelectedIndex >= 0 && pool.SelectedIndex < pnames.Count ? pnames[pool.SelectedIndex] : null;
                var spec = new Dictionary<string, object> { { "name", n }, { "image", img }, { "type", vm ? "vm" : "container" },
                    { "cpu", c }, { "memory_gib", m }, { "disk_gib", d }, { "pool", pl } };
                if (desk)
                {
                    string u = duser.Text.Trim();
                    if (!vm) { bad("Remote desktop needs a virtual machine."); return; }
                    if (!DeskUserRe.IsMatch(u) || u == "root" || u == "ubuntu") { bad("Pick a lower-case desktop user name (not root or ubuntu)."); return; }
                    if (dpw.Password.Length < 6) { bad("The desktop password needs at least 6 characters."); return; }
                    if (dpw.Password != dpw2.Password) { bad("The two passwords don't match."); return; }
                    spec["desktop"] = new Dictionary<string, object> { { "user", u }, { "password", dpw.Password } };
                }
                if (!Confirm("Create " + (vm ? "VM" : "container") + " " + n + " on " + srv + "?\n\n" + img + "\n"
                    + (c > 0 ? c + " CPU, " : "") + (m > 0 ? m + " GiB memory, " : "") + (d > 0 ? d + " GiB disk, " : "") + "pool " + (pl ?? "default")
                    + (desk ? "\n\nThen it installs Remote Desktop inside and creates user " + duser.Text.Trim() + "." : ""), "Create instance", win, "Create")) return;

                running = true;
                create.IsEnabled = false;
                status.Foreground = Theme.Text;
                status.Text = "Creating " + n + " ...";
                progress.Visibility = Visibility.Visible;
                box.Visibility = Visibility.Visible;
                box.Clear();
                Dictionary<string, object> res;
                try
                {
                    string json = await Ssh.RunStream(srv, Config.Python + " " + Config.RemoteScript + " --launch",
                        new JavaScriptSerializer().Serialize(spec), pr => Dispatcher.BeginInvoke(new Action(() =>
                        {
                            string line = Json.Str(pr, "line") ?? "";
                            if (box.LineCount > 3000) box.Text = box.Text.Substring(box.Text.Length / 2);
                            box.AppendText(line + Environment.NewLine);
                            box.ScrollToEnd();
                            if (Json.Str(pr, "step") != null) status.Text = Json.Str(pr, "step") + " ...";
                        })));
                    res = Json.Parse(json);
                }
                catch (Exception ex)
                {
                    res = new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
                }
                running = false;
                progress.Visibility = Visibility.Collapsed;
                bool ok = IsOk(res);
                string msg = Json.Str(res, "message") ?? "no answer";
                if (msg.Contains("unrecognized arguments")) msg = "The server script is too old for this. Run the server update command.";
                status.Text = msg + (ok ? "." : "");
                status.Foreground = Theme.B(ok ? Theme.Green : Theme.Red);
                create.IsEnabled = true;
                dpw.Password = dpw2.Password = "";
                if (ok && Json.Str(res, "rdp_user") != null)
                {
                    madeName = n;
                    madeUser = Json.Str(res, "rdp_user");
                    openDesk.Visibility = Visibility.Visible;
                }
            };
            openDesk.Click += (s, e) =>
            {
                var inst = Json.Arr(lastSample, "instances").FirstOrDefault(x => Json.Str(x, "name") == madeName);
                OpenDesktop(madeName, Json.Str(inst, "ipv4"), madeUser);
            };
            win.Show();
            load();
        }

        /// <summary>Install Remote Desktop in an existing VM (or try again after a failed setup).</summary>
        void ShowDesktopSetup(string name, bool windows = false)
        {
            if (!SafeName.IsMatch(name ?? "") || name.Contains("/")) return;
            string srv = server;
            var win = ToolWindow("Set up desktop - " + name, 720, 640);
            bool running = false;
            win.Closing += (s, e) =>
            {
                if (running && !Confirm("The setup keeps going on the server; you just won't see the progress here. Close anyway?", "Still working", win, "Close"))
                    e.Cancel = true;
            };
            var sp = new StackPanel { Margin = new Thickness(18) };
            win.Content = new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var isWin = new CheckBox { Content = "This VM runs Windows", IsChecked = windows, Foreground = Theme.Text, Margin = new Thickness(0, 0, 0, 10) };
            sp.Children.Add(isWin);
            var note = Text("", 13, Theme.Dim);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 0, 0, 10);
            sp.Children.Add(note);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            string linuxUser = (Environment.UserName ?? "").ToLowerInvariant();
            if (!DeskUserRe.IsMatch(linuxUser) || linuxUser == "ubuntu" || linuxUser == "root") linuxUser = "desk";
            var duser = new TextBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left, Text = windows ? (Environment.UserName ?? "") : linuxUser };
            Func<PasswordBox> pwBox = () => new PasswordBox { Width = 200, HorizontalAlignment = HorizontalAlignment.Left, Background = Theme.ChartBack,
                Foreground = Theme.Text, BorderBrush = Theme.CardEdge, Padding = new Thickness(6, 4, 6, 4), CaretBrush = Theme.Text };
            var dpw = pwBox();
            var dpw2 = pwBox();
            var pwRows = new List<UIElement>();
            int r = 0;
            foreach (var pair in new[] { Tuple.Create("User", (FrameworkElement)duser), Tuple.Create("Password", (FrameworkElement)dpw), Tuple.Create("Again", (FrameworkElement)dpw2) })
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var t = Text(pair.Item1, 13, Theme.Title);
                t.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetRow(t, r);
                Grid.SetRow(pair.Item2, r);
                Grid.SetColumn(pair.Item2, 1);
                pair.Item2.Margin = new Thickness(0, 4, 0, 4);
                grid.Children.Add(t);
                grid.Children.Add(pair.Item2);
                if (r > 0) { pwRows.Add(t); pwRows.Add(pair.Item2); }
                r++;
            }
            Action showMode = () =>
            {
                bool w = isWin.IsChecked == true;
                note.Text = w
                    ? "Windows has its own Remote Desktop, so nothing is installed. If the incus agent runs inside " + name + ", this turns Remote Desktop "
                      + "on for you; otherwise it tells you where to switch it on in Windows (Pro, Enterprise or Education). Type the Windows user "
                      + "you sign in with, or your Microsoft account e-mail. Your Windows password is asked when you open the desktop."
                    : "Installs xrdp inside " + name + " and creates this user (or sets its password if it exists). The VM needs a working "
                      + "internet connection to download xrdp. For an Ubuntu desktop VM; on other systems the install may differ.";
                foreach (var x in pwRows) x.Visibility = w ? Visibility.Collapsed : Visibility.Visible;
            };
            isWin.Checked += (s, e) => { if (duser.Text == linuxUser) duser.Text = Environment.UserName ?? ""; showMode(); };
            isWin.Unchecked += (s, e) => { if (!DeskUserRe.IsMatch(duser.Text)) duser.Text = linuxUser; showMode(); };
            showMode();
            sp.Children.Add(grid);
            var go = SmallButton("Set up desktop");
            go.Tag = "on";
            go.HorizontalAlignment = HorizontalAlignment.Left;
            go.Margin = new Thickness(0, 14, 0, 0);
            sp.Children.Add(go);
            var status = Text("", 13, Theme.Dim);
            status.TextWrapping = TextWrapping.Wrap;
            status.Margin = new Thickness(0, 10, 0, 0);
            sp.Children.Add(status);
            var progress = new ProgressBar { Height = 4, Margin = new Thickness(0, 8, 0, 0), IsIndeterminate = true, Visibility = Visibility.Collapsed,
                Foreground = Theme.B(Theme.Accent), Background = Theme.ChartBack, BorderThickness = new Thickness(0) };
            sp.Children.Add(progress);
            var box = new TextBox
            {
                IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Height = 260,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Theme.ChartBack, Foreground = Theme.Text,
                BorderBrush = Theme.CardEdge, Padding = new Thickness(8), Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed,
            };
            sp.Children.Add(box);
            var copy = SmallButton("Copy output");
            copy.HorizontalAlignment = HorizontalAlignment.Left;
            copy.Margin = new Thickness(0, 8, 0, 0);
            copy.Visibility = Visibility.Collapsed;
            copy.Click += (s, e) => { try { Clipboard.SetText(box.Text ?? ""); } catch (Exception) { } };
            sp.Children.Add(copy);
            var open = SmallButton("Open desktop");
            open.HorizontalAlignment = HorizontalAlignment.Left;
            open.Margin = new Thickness(0, 8, 0, 0);
            open.Visibility = Visibility.Collapsed;
            sp.Children.Add(open);

            go.Click += async (s, e) =>
            {
                string u = duser.Text.Trim();
                Action<string> bad = why => { status.Text = why; status.Foreground = Theme.B(Theme.Red); };
                Dictionary<string, object> spec;
                if (isWin.IsChecked == true)
                {
                    if (!WinUserRe.IsMatch(u)) { bad("Type the Windows user name you sign in with (or your Microsoft account e-mail)."); return; }
                    spec = new Dictionary<string, object> { { "user", u }, { "windows", true } };
                }
                else
                {
                    if (!DeskUserRe.IsMatch(u) || u == "root" || u == "ubuntu") { bad("Pick a lower-case desktop user name (not root or ubuntu)."); return; }
                    if (dpw.Password.Length < 6) { bad("The password needs at least 6 characters."); return; }
                    if (dpw.Password != dpw2.Password) { bad("The two passwords don't match."); return; }
                    spec = new Dictionary<string, object> { { "user", u }, { "password", dpw.Password } };
                }
                running = true;
                go.IsEnabled = false;
                status.Foreground = Theme.Text;
                status.Text = "Starting ...";
                progress.Visibility = box.Visibility = copy.Visibility = Visibility.Visible;
                box.Clear();
                Dictionary<string, object> res;
                try
                {
                    string json = await Ssh.RunStream(srv, Config.Python + " " + Config.RemoteScript + " --desktop-setup " + name,
                        new JavaScriptSerializer().Serialize(spec), pr => Dispatcher.BeginInvoke(new Action(() =>
                        {
                            box.AppendText((Json.Str(pr, "line") ?? "") + Environment.NewLine);
                            box.ScrollToEnd();
                            if (Json.Str(pr, "step") != null) status.Text = Json.Str(pr, "step") + " ...";
                        })));
                    res = Json.Parse(json);
                }
                catch (Exception ex)
                {
                    res = new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
                }
                running = false;
                progress.Visibility = Visibility.Collapsed;
                bool ok = IsOk(res);
                string m = Json.Str(res, "message") ?? "no answer";
                if (m.Contains("unrecognized arguments")) m = "The server script is too old for this. Run the server update command.";
                status.Text = m;
                status.Foreground = Theme.B(ok ? Theme.Green : Theme.Red);
                go.IsEnabled = true;
                dpw.Password = dpw2.Password = "";
                if (ok)
                {
                    open.Visibility = Visibility.Visible;
                    open.Click += (s2, e2) =>
                    {
                        var inst = Json.Arr(lastSample, "instances").FirstOrDefault(x => Json.Str(x, "name") == name);
                        OpenDesktop(name, Json.Str(inst, "ipv4"), u);
                    };
                }
            };
            win.Show();
        }
    }
}
