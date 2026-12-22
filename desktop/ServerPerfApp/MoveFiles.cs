using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>Move... on the Files tab: pick a folder on the server and move the selected items there.
    /// The server does the moving (serverstat.py --files, op move): it never overwrites anything, and to
    /// another disk it copies first and removes the original only once the copy is complete.</summary>
    partial class MainWindow
    {
        const string MoveTip = "Move the selected items to another folder on the server (F6)";

        void MoveSelected()
        {
            var sel = SelectedEntries();
            if (sel.Count == 0 || fRootView) return;
            string srv = server, dir = fPath;
            var names = sel.Select(e => Json.Str(e, "name")).ToList();

            var win = new DarkWindow("ServerPerf - Move") { Width = 620, Height = 560, MinWidth = 440, MinHeight = 360 };
            win.Owner = this;
            win.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            string dest = null;
            var taken = new HashSet<string>();
            win.Content = MovePicker(srv, dir, names, win,
                path => FilesCall(srv, path == null ? new Dictionary<string, object> { { "op", "ls" } }
                    : new Dictionary<string, object> { { "op", "ls" }, { "path", path } }),
                (path, there) => { dest = path; taken = there; win.Close(); });
            win.ShowDialog();
            if (dest == null) return;

            var clash = names.Where(n => taken.Contains(n)).ToList();
            if (clash.Count > 0)
            {
                string list = "Already in " + dest + ":\n\n" + string.Join("\n", clash.Take(10).Select(n => "  " + n)) + (clash.Count > 10 ? "\n  ..." : "");
                names = names.Except(clash).ToList();
                if (names.Count == 0)
                {
                    Tell(list + "\n\nMoving never replaces anything. Rename or delete one of them first.", "Move");
                    return;
                }
                if (!Confirm(list + "\n\nMoving never replaces anything, so " + (clash.Count == 1 ? "that one stays" : "those stay") + " where "
                    + (clash.Count == 1 ? "it is" : "they are") + ". Move the other " + (names.Count == 1 ? "item" : names.Count + " items") + "?", "Move", null, "Move the rest"))
                    return;
            }
            RunTransfer(new FileTransfer { Server = srv, RemoteDir = dir, MoveTo = dest, Names = names }, () => Task.FromResult(0));
        }

        /// <summary>The Move window's content: a list of the server's folders to walk through. Whatever folder is
        /// open is where things go. ls lists a folder (null: home); pick gets that folder and the names in it.</summary>
        FrameworkElement MovePicker(string srv, string from, List<string> names, Window owner,
            Func<string, Task<Dictionary<string, object>>> ls, Action<string, HashSet<string>> pick)
        {
            string cur = null, home = null;
            int gen = 0;
            bool writable = false;
            var there = new HashSet<string>();
            var moving = new HashSet<string>(names.Select(n => JoinPath(from, n)));

            var dock = new DockPanel { Margin = new Thickness(18, 12, 18, 16) };
            var title = Text("Move " + (names.Count == 1 ? names[0] : names.Count + " items") + " to:", 14.5, Theme.Text, FontWeights.SemiBold);
            title.Margin = new Thickness(0, 0, 0, 10);
            title.ToolTip = string.Join("\n", names.Take(20)) + (names.Count > 20 ? "\n..." : "");
            DockPanel.SetDock(title, Dock.Top);
            dock.Children.Add(title);

            var nav = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var up = IconButton("\uE74A", "Up one folder (Backspace)");
            var homeBtn = IconButton("\uE80F", "Your home folder");
            var root = SmallButton("/", "The top of the server's file system");
            foreach (var b in new[] { up, homeBtn, root }) { DockPanel.SetDock(b, Dock.Left); nav.Children.Add(b); }
            var pathBox = new TextBox { FontFamily = new FontFamily("Consolas"), FontSize = 14, VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "Type a folder and press Enter" };
            nav.Children.Add(pathBox);
            DockPanel.SetDock(nav, Dock.Top);
            dock.Children.Add(nav);

            var foot = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            var make = SmallButton("New folder", "Make a folder here and open it");
            DockPanel.SetDock(make, Dock.Left);
            foot.Children.Add(make);
            var go = new Button { Content = "Move here", MinWidth = 96, Padding = new Thickness(12, 4, 12, 5), Tag = "on" };
            ToolTipService.SetShowOnDisabled(go, true);
            var no = new Button { Content = "Cancel", MinWidth = 86, Padding = new Thickness(12, 4, 12, 5), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
            var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            right.Children.Add(go);
            right.Children.Add(no);
            foot.Children.Add(right);
            DockPanel.SetDock(foot, Dock.Bottom);
            dock.Children.Add(foot);

            var info = Text("", 12.5, Theme.Dim);
            info.Margin = new Thickness(2, 8, 0, 0);
            DockPanel.SetDock(info, Dock.Bottom);
            dock.Children.Add(info);

            var list = new ListBox
            {
                Style = (Style)Application.Current.FindResource("FileList"),
                ItemContainerStyle = (Style)Application.Current.FindResource("FileRow"),
            };
            dock.Children.Add(list);

            Action<string> open = null;
            open = async path =>
            {
                if (path == "~") path = null;
                if (path != null && !path.StartsWith("/")) path = JoinPath(cur ?? "/", path);
                int g = ++gen;
                // Nothing can be picked while a folder loads, so a click never lands on the wrong one.
                list.IsEnabled = go.IsEnabled = make.IsEnabled = false;
                info.Foreground = Theme.Dim;
                info.Text = "Opening " + (path ?? "your home folder") + " ...";
                var r = await ls(path);
                if (g != gen) return;
                bool ok = IsOk(r);
                bool wasFocused = list.IsKeyboardFocusWithin || !pathBox.IsKeyboardFocusWithin;
                list.IsEnabled = true;
                string failed = ok ? null : Json.Str(r, "message") ?? "Couldn't open that folder.";
                if (ok)
                {
                    cur = Json.Str(r, "path");
                    home = Json.Str(r, "home") ?? home;
                    var entries = Json.Arr(r, "entries");
                    there = new HashSet<string>(entries.Select(e => Json.Str(e, "name")));
                    list.Items.Clear();
                    foreach (var e in entries.Where(e => Flag(e, "dir") && (fHidden.IsChecked == true || !Flag(e, "hidden")) && !moving.Contains(JoinPath(cur, Json.Str(e, "name")))))
                    {
                        string name = Json.Str(e, "name"), target = JoinPath(cur, name);
                        var row = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent };
                        row.Children.Add(new TextBlock { Text = Json.Str(e, "link") != null ? "\uE71B" : "\uE8B7", FontFamily = Icons, FontSize = 14, Width = 26,
                            Foreground = Theme.B(Theme.Yellow), VerticalAlignment = VerticalAlignment.Center });
                        row.Children.Add(Text(name, 13.5, Flag(e, "hidden") ? Theme.Dim : Theme.Text));
                        var item = new ListBoxItem { Content = row, Tag = target, Cursor = Cursors.Hand, ToolTip = "Open " + target };
                        item.MouseLeftButtonUp += (s, a) => open(target);
                        list.Items.Add(item);
                    }
                }
                pathBox.Text = cur ?? path ?? "";
                bool readable = !(Json.Get(r, "readable") is bool) || Flag(r, "readable");
                if (ok) writable = Flag(r, "writable");
                string why = cur == null ? "Open a folder first"
                    : cur == from ? (names.Count == 1 ? "It's in this folder now" : "They're in this folder now")
                    : moving.Any(m => (cur + "/").StartsWith(m + "/")) ? "A folder can't be moved into itself"
                    : !writable ? "You can't write in this folder (it belongs to someone else, usually root)" : null;
                go.IsEnabled = why == null;
                go.ToolTip = why ?? "Move to " + cur;
                make.IsEnabled = writable;
                up.IsEnabled = cur != null && cur != "/";
                var disk = Json.Get(r, "disk");
                double? free = Json.Num(disk, "free"), total = Json.Num(disk, "total");
                info.Foreground = failed != null ? Theme.B(Theme.Red) : why != null && cur != from ? Theme.B(Theme.Yellow) : Theme.Dim;
                info.Text = failed != null ? failed.Split('\n')[0]
                    : (why ?? (!readable ? "Only root can look inside this folder" : list.Items.Count == 0 ? "No folders in here" : "Click a folder to open it"))
                      + (total > 0 ? "  ·  " + Fmt.Bytes(free) + " free on this disk" : "");
                info.ToolTip = failed;
                if (wasFocused) list.Focus();
            };

            up.Click += (s, e) => { if (cur != null) open(ParentPath(cur)); };
            homeBtn.Click += (s, e) => open(home);
            root.Click += (s, e) => open("/");
            pathBox.KeyDown += (s, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                if (pathBox.Text.Trim().Length > 0) open(pathBox.Text.Trim());
            };
            list.KeyDown += (s, e) =>
            {
                var item = list.SelectedItem as ListBoxItem;
                if (e.Key == Key.Enter && item != null) open((string)item.Tag);
                else if (e.Key == Key.Back && cur != null) open(ParentPath(cur));
                else return;
                e.Handled = true;
            };
            make.Click += async (s, e) =>
            {
                string dir = cur;
                string name = DarkWindow.Input(owner, "Name of the new folder in " + dir + ":", "ServerPerf - New folder", "New folder", "Make folder");
                if (name == null) return;
                name = name.Trim();
                if (BadName(name)) { Tell("A folder name can't be empty or contain '/'.", "New folder", owner); return; }
                var r = await FilesCall(srv, new Dictionary<string, object> { { "op", "mkdir" }, { "path", JoinPath(dir, name) } });
                if (!IsOk(r)) { Tell(Json.Str(r, "message") ?? "Failed", "New folder", owner); return; }
                if (dir == cur) open(JoinPath(dir, name));
            };
            go.Click += (s, e) => pick(cur, there);
            open(from);
            return dock;
        }

        // ------------------------------------------------------------ preview for CI

        /// <summary>"--preview-move OUTDIR": the Files tab with two items selected, and the Move window, from
        /// made-up folders, for the build's preview pictures.</summary>
        public static int RenderMovePreview(string outDir)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ServerPerfApp;component/Theme.xaml", UriKind.Relative)
            });
            Directory.CreateDirectory(outDir);
            Func<string, bool, object> entry = (name, isDir) => new Dictionary<string, object>
            {
                { "name", name }, { "dir", isDir }, { "size", isDir ? null : (object)4.2e9 }, { "mtime", 1765000000.0 },
                { "mode", isDir ? "drwxr-xr-x" : "-rw-r--r--" }, { "owner", "you" }, { "hidden", false }, { "writable", true },
            };
            var w = new MainWindow("you@homelab");
            w.fServer = "you@homelab";   // no connection
            w.ShowPage(5);
            w.fPath = "/srv/downloads";
            w.fPathBox.Text = w.fPath;
            w.fWritable = true;
            w.fEntries = new List<object> { entry("finished", true), entry("incoming", true), entry("holiday-1998.mkv", false), entry("holiday-1999.mkv", false), entry("notes.txt", false) };
            w.FillList();
            ((ListBoxItem)w.fList.Items[2]).IsSelected = true;
            ((ListBoxItem)w.fList.Items[3]).IsSelected = true;
            w.UpdateFileButtons();
            foreach (int width in new[] { 1240, 760 })
                Save((FrameworkElement)w.Content, width, 620, Path.Combine(outDir, "files-" + width + ".png"));

            Func<string, Task<Dictionary<string, object>>> ls = path => Task.FromResult(new Dictionary<string, object>
            {
                { "ok", true }, { "path", path }, { "home", "/home/you" }, { "readable", true }, { "writable", true },
                { "disk", new Dictionary<string, object> { { "total", 8e12 }, { "free", 3.1e12 } } },
                { "entries", new[] { entry("Films", true), entry("Home videos", true), entry("Music", true), entry("Photos", true), entry("readme.txt", false) } },
            });
            var names = new List<string> { "holiday-1998.mkv", "holiday-1999.mkv" };
            foreach (var at in new[] { "/srv/media", "/srv/downloads" })
            {
                // Opens at the folder it's given, so "from" differs only for the first picture.
                var content = w.MovePicker("you@homelab", "/srv/downloads", names, w, p => ls(at), (p, there) => { });
                var holder = new Border { Background = Theme.Back, Child = content };
                TextOptions.SetTextFormattingMode(holder, TextFormattingMode.Display);
                System.Windows.Documents.TextElement.SetFontFamily(holder, new FontFamily("Segoe UI"));
                System.Windows.Documents.TextElement.SetForeground(holder, Theme.Text);
                Save(holder, 620, 480, Path.Combine(outDir, at == "/srv/media" ? "move-window.png" : "move-window-start.png"));
            }
            return 0;
        }
    }
}
