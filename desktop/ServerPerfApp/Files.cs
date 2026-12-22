using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ServerPerf
{
    /// <summary>The Files tab: browse the server's folders, copy files and folders both ways
    /// (buttons, or drag files in from Explorer), new folder / move / rename / delete, and what's using space.
    /// Everything runs as your own login (serverstat.py --files), so folders only root may change stay
    /// read-only; folders only root may read can be listed read-only through the helper (ls PATH).</summary>
    partial class MainWindow
    {
        Grid filesPage;
        TextBox fPathBox;
        ListBox fList;
        TextBlock fInfo, fDisk, fBlockedText, fHeadName, fHeadSize, fHeadTime;
        Border fBlocked;
        Button fBlockedBtn;
        StackPanel fTransfers, fSpaceBody;
        ColumnDefinition fSpaceCol;
        CheckBox fHidden;
        Button fBackBtn, fNewBtn, fUpFiles, fUpFolder, fDownBtn, fMoveBtn, fRenBtn, fDelBtn, fSpaceBtn;
        string fPath, fServer, fHome;
        bool fRootView, fWritable, fLoading;
        List<object> fEntries = new List<object>();
        readonly Stack<string> fBack = new Stack<string>();
        string fSort = "name";
        bool fDesc;
        int fGen, fSpaceGen;
        string fSpacePath;
        readonly List<Tuple<FileTransfer, Border, Action>> fRunning = new List<Tuple<FileTransfer, Border, Action>>();
        DispatcherTimer fTimer;

        static readonly FontFamily Icons = new FontFamily("Segoe MDL2 Assets");

        /// <summary>One argument for the remote shell: single quotes, with ' written as '\''.</summary>
        static string ShQ(string s)
        {
            return "'" + (s ?? "").Replace("'", "'\\''") + "'";
        }

        static string JoinPath(string dir, string name)
        {
            return dir == "/" ? "/" + name : dir.TrimEnd('/') + "/" + name;
        }

        static string ParentPath(string p)
        {
            if (string.IsNullOrEmpty(p) || p == "/") return "/";
            int i = p.TrimEnd('/').LastIndexOf('/');
            return i <= 0 ? "/" : p.Substring(0, i);
        }

        // ------------------------------------------------------------ layout

        UIElement BuildFilesPage()
        {
            filesPage = new Grid { Visibility = Visibility.Collapsed, Background = Theme.Back };
            var dock = new DockPanel { Margin = new Thickness(14, 0, 14, 14) };
            filesPage.Children.Add(dock);

            // Row 1: back, up, home, path, refresh
            var nav = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            fBackBtn = IconButton("", "Back");
            fBackBtn.Click += (s, e) => { if (fBack.Count > 0) Navigate(fBack.Pop(), false); };
            var up = IconButton("", "Up one folder (Backspace)");
            up.Click += (s, e) => GoUp();
            var home = IconButton("", "Your home folder");
            home.Click += (s, e) => Navigate(fHome ?? "~");
            var root = SmallButton("/", "The top of the server's file system");
            root.Margin = new Thickness(0, 0, 8, 0);
            root.Click += (s, e) => Navigate("/");
            var refresh = IconButton("", "Refresh (F5)");
            refresh.Margin = new Thickness(8, 0, 0, 0);
            refresh.Click += (s, e) => Refresh();
            foreach (var b in new[] { fBackBtn, up, home, root }) { DockPanel.SetDock(b, Dock.Left); nav.Children.Add(b); }
            DockPanel.SetDock(refresh, Dock.Right);
            nav.Children.Add(refresh);
            fPathBox = new TextBox { FontFamily = new FontFamily("Consolas"), FontSize = 14, VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "Type a folder and press Enter" };
            fPathBox.KeyDown += (s, e) => { if (e.Key == Key.Enter) Navigate(fPathBox.Text.Trim()); };
            nav.Children.Add(fPathBox);
            DockPanel.SetDock(nav, Dock.Top);
            dock.Children.Add(nav);

            // Row 2: actions
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            fDisk = Text("", 12.5, Theme.Dim);
            fDisk.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(fDisk, Dock.Right);
            bar.Children.Add(fDisk);
            var acts = new WrapPanel();
            fNewBtn = SmallButton("New folder", "Make a folder here");
            fNewBtn.Click += (s, e) => NewFolder();
            fUpFiles = SmallButton("Upload files...", "Copy files from this PC into this folder (or drag them in from Explorer)");
            fUpFiles.Tag = "on";
            fUpFiles.Click += (s, e) => PickUploadFiles();
            fUpFolder = SmallButton("Upload folder...", "Copy a whole folder from this PC into this folder");
            fUpFolder.Click += (s, e) => PickUploadFolder();
            fDownBtn = SmallButton("Download...", "Copy the selected items to this PC");
            fDownBtn.Click += (s, e) => DownloadSelected();
            fMoveBtn = SmallButton("Move...", MoveTip);
            fMoveBtn.Click += (s, e) => MoveSelected();
            fRenBtn = SmallButton("Rename...", "Rename the selected item (F2)");
            fRenBtn.Click += (s, e) => RenameSelected();
            fDelBtn = SmallButton("Delete...", "Delete the selected items from the server (Del)");
            fDelBtn.Tag = "danger";
            fDelBtn.Click += (s, e) => DeleteSelected();
            fSpaceBtn = SmallButton("What's using space", "Show the biggest folders in this folder, with sizes");
            fSpaceBtn.Click += (s, e) => ToggleSpace();
            fHidden = new CheckBox { Content = "Show hidden", Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Foreground = Theme.Title, FontSize = 12.5, ToolTip = "Show files and folders whose names start with a dot" };
            fHidden.Checked += (s, e) => FillList();
            fHidden.Unchecked += (s, e) => FillList();
            foreach (var b in new UIElement[] { fUpFiles, fUpFolder, fDownBtn, fNewBtn, fMoveBtn, fRenBtn, fDelBtn, fSpaceBtn, fHidden }) acts.Children.Add(b);
            bar.Children.Add(acts);
            DockPanel.SetDock(bar, Dock.Top);
            dock.Children.Add(bar);

            // Bottom: transfers, then a status line
            fTransfers = new StackPanel();
            DockPanel.SetDock(fTransfers, Dock.Bottom);
            dock.Children.Add(fTransfers);
            fInfo = Text("", 12.5, Theme.Dim);
            fInfo.Margin = new Thickness(2, 6, 0, 0);
            fInfo.TextTrimming = TextTrimming.CharacterEllipsis;
            DockPanel.SetDock(fInfo, Dock.Bottom);
            dock.Children.Add(fInfo);

            // Middle: the list (with column headings), and the space panel on the right when open
            var mid = new Grid();
            mid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            fSpaceCol = new ColumnDefinition { Width = new GridLength(0) };
            mid.ColumnDefinitions.Add(fSpaceCol);
            var listArea = new DockPanel();
            var head = RowGrid();
            head.Margin = new Thickness(9, 0, 19, 4);
            fHeadName = HeadCell(head, "NAME", 0, "name");
            fHeadSize = HeadCell(head, "SIZE", 1, "size");
            fHeadTime = HeadCell(head, "MODIFIED", 2, "time");
            HeadCell(head, "OWNER", 3, null);
            HeadCell(head, "PERMISSIONS", 4, null);
            DockPanel.SetDock(head, Dock.Top);
            listArea.Children.Add(head);
            var listCell = new Grid();
            fList = new ListBox
            {
                Style = (Style)Application.Current.FindResource("FileList"),
                ItemContainerStyle = (Style)Application.Current.FindResource("FileRow"),
                SelectionMode = SelectionMode.Extended, AllowDrop = true,
            };
            VirtualizingPanel.SetIsVirtualizing(fList, true);
            fList.MouseDoubleClick += (s, e) =>
            {
                var item = ItemAt(e.OriginalSource as DependencyObject);
                if (item != null) OpenEntry(item.Tag);
            };
            fList.KeyDown += FilesKey;
            fList.SelectionChanged += (s, e) => UpdateFileButtons();
            fList.DragOver += FilesDragOver;
            fList.DragEnter += FilesDragOver;
            fList.Drop += FilesDrop;
            fList.ContextMenuOpening += FilesMenu;
            fList.ContextMenu = new ContextMenu();
            listCell.Children.Add(fList);
            fBlocked = new Border { Visibility = Visibility.Collapsed, Background = Theme.ChartBack, BorderBrush = Theme.CardEdge, BorderThickness = new Thickness(1) };
            var bsp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 520 };
            bsp.Children.Add(new TextBlock { Text = "", FontFamily = Icons, FontSize = 34, Foreground = Theme.Dim, HorizontalAlignment = HorizontalAlignment.Center });
            fBlockedText = Text("", 14, Theme.Title);
            fBlockedText.TextWrapping = TextWrapping.Wrap;
            fBlockedText.TextAlignment = TextAlignment.Center;
            fBlockedText.Margin = new Thickness(0, 10, 0, 12);
            bsp.Children.Add(fBlockedText);
            fBlockedBtn = SmallButton("Show what's inside (read-only)", "List this folder as root through the ServerPerf helper. You can look, but not change or copy anything.");
            fBlockedBtn.HorizontalAlignment = HorizontalAlignment.Center;
            fBlockedBtn.Click += (s, e) => LoadRootView(fPath);
            bsp.Children.Add(fBlockedBtn);
            fBlocked.Child = bsp;
            listCell.Children.Add(fBlocked);
            listArea.Children.Add(listCell);
            mid.Children.Add(listArea);

            fSpaceBody = new StackPanel();
            var spaceCard = new Border
            {
                Child = new ScrollViewer { Content = fSpaceBody, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                Background = Theme.Card, BorderBrush = Theme.CardEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(12, 0, 0, 0),
            };
            Grid.SetColumn(spaceCard, 1);
            mid.Children.Add(spaceCard);
            dock.Children.Add(mid);
            UpdateFileButtons();
            return filesPage;
        }

        static Button IconButton(string glyph, string tip)
        {
            var b = SmallButton("", tip);
            b.Content = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = 13 };
            b.Padding = new Thickness(9, 5, 9, 5);
            b.Margin = new Thickness(0, 0, 4, 0);
            return b;
        }

        static Grid RowGrid()
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 160 });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
            return g;
        }

        TextBlock HeadCell(Grid g, string text, int col, string sort)
        {
            var t = Text(text, 11.5, Theme.B(Theme.Accent), FontWeights.SemiBold);
            if (col == 1) t.TextAlignment = TextAlignment.Right;
            t.Margin = new Thickness(col == 0 ? 26 : 10, 0, col == 1 ? 6 : 0, 0);
            if (sort != null)
            {
                t.Cursor = Cursors.Hand;
                t.ToolTip = "Sort by " + text.ToLowerInvariant();
                t.MouseLeftButtonUp += (s, e) =>
                {
                    if (fSort == sort) fDesc = !fDesc; else { fSort = sort; fDesc = sort != "name"; }
                    FillList();
                };
            }
            Grid.SetColumn(t, col);
            g.Children.Add(t);
            return t;
        }

        // ------------------------------------------------------------ loading

        void ShowFiles()
        {
            if (string.IsNullOrEmpty(server)) return;
            if (fServer != server)
            {
                fServer = server;
                fBack.Clear();
                fPath = null;
                fHome = null;
                fEntries.Clear();
                if (fSpaceCol.Width.Value > 0) fSpaceCol.Width = new GridLength(0);
                Navigate(null, false);
            }
        }

        void Refresh()
        {
            if (fRootView) LoadRootView(fPath); else Navigate(fPath, false);
        }

        void GoUp()
        {
            if (fPath != null && fPath != "/") Navigate(ParentPath(fPath));
        }

        async Task<Dictionary<string, object>> FilesCall(string srv, Dictionary<string, object> req)
        {
            try
            {
                string json = await Ssh.RunStream(srv, Config.Python + " " + Config.RemoteScript + " --files", Json.Serialize(req), d => { });
                return Json.Parse(json);
            }
            catch (Exception e)
            {
                string m = e.Message;
                if (m.Contains("unrecognized arguments"))
                    m = "The server script is too old for the Files tab. Update it in PowerShell with:\n\n" + string.Format(ServerUpdateCmd, srv);
                return new Dictionary<string, object> { { "ok", false }, { "message", m } };
            }
        }

        async void Navigate(string path, bool remember = true)
        {
            string srv = server;
            if (string.IsNullOrEmpty(srv)) return;
            if (path == "~") path = null;
            if (path != null && !path.StartsWith("/")) path = JoinPath(fPath ?? "/", path);
            int gen = ++fGen;
            fLoading = true;
            fInfo.Text = "Opening " + (path ?? "your home folder") + " ...";
            fInfo.Foreground = Theme.Dim;
            var req = new Dictionary<string, object> { { "op", "ls" } };
            if (path != null) req["path"] = path;
            var r = await FilesCall(srv, req);
            if (gen != fGen || srv != server) return;
            fLoading = false;
            if (!IsOk(r))
            {
                fInfo.Text = Json.Str(r, "message") ?? "Couldn't open that folder.";
                fInfo.Foreground = Theme.B(Theme.Red);
                if (fPath == null) fPathBox.Text = path ?? "";
                else fPathBox.Text = fPath;
                if ((Json.Str(r, "message") ?? "").Contains("too old")) Tell(Json.Str(r, "message"), "Files");
                UpdateFileButtons();
                return;
            }
            if (remember && fPath != null && fPath != Json.Str(r, "path")) fBack.Push(fPath);
            fRootView = false;
            fPath = Json.Str(r, "path");
            fHome = Json.Str(r, "home") ?? fHome;
            fPathBox.Text = fPath;
            fWritable = Flag(r, "writable");
            var disk = Json.Get(r, "disk");
            double? total = Json.Num(disk, "total"), free = Json.Num(disk, "free");
            fDisk.Text = total > 0 ? "Disk here: " + Fmt.Bytes(free) + " free of " + Fmt.Bytes(total) : "";
            if (Json.Get(r, "readable") is bool && !(bool)Json.Get(r, "readable"))
            {
                fEntries.Clear();
                fList.Items.Clear();
                fBlockedText.Text = "Only root can look inside " + fPath + ".\n\nThe app works as your own login (" + srv
                    + "), so it can't open this folder. You can still see what's in it, read-only, through the ServerPerf helper.";
                fBlockedBtn.Visibility = Visibility.Visible;
                fBlocked.Visibility = Visibility.Visible;
                fInfo.Text = "Root-only folder";
                UpdateFileButtons();
                if (fSpaceCol.Width.Value > 0) RunSpace(fPath);
                return;
            }
            fBlocked.Visibility = Visibility.Collapsed;
            fEntries = Json.Arr(r, "entries").ToList();
            FillList();
            int shownMax = (int)(Json.Num(r, "total") ?? fEntries.Count);
            if (shownMax > fEntries.Count) fInfo.Text += "  ·  showing the first " + fEntries.Count.ToString("N0") + " of " + shownMax.ToString("N0");
            if (fSpaceCol.Width.Value > 0) RunSpace(fPath);
        }

        async void LoadRootView(string path)
        {
            string srv = server;
            int gen = ++fGen;
            fInfo.Text = "Asking the helper for " + path + " ...";
            var r = await Admin(srv, "ls " + ShQ(path));
            if (gen != fGen || srv != server) return;
            if (!IsOk(r))
            {
                string m = Json.Str(r, "message") ?? "no answer";
                if (m.Contains("unknown action")) m = "The server helper is too old for this. Update the server in PowerShell with:\n\n" + string.Format(ServerUpdateCmd, srv);
                Tell(m, "Files");
                fInfo.Text = "Couldn't list " + path;
                return;
            }
            fRootView = true;
            fPath = Json.Str(r, "path") ?? path;
            fPathBox.Text = fPath;
            fWritable = false;
            fBlocked.Visibility = Visibility.Collapsed;
            fEntries = Json.Arr(r, "entries").ToList();
            FillList();
        }

        void FillList()
        {
            if (fList == null) return;
            bool hidden = fHidden.IsChecked == true;
            var rows = fEntries.Where(e => hidden || !Flag(e, "hidden"));
            Func<object, object> key;
            if (fSort == "size") key = e => Json.Num(e, "size") ?? -1;
            else if (fSort == "time") key = e => Json.Num(e, "mtime") ?? 0;
            else key = e => (Json.Str(e, "name") ?? "").ToLowerInvariant();
            var dirs = rows.Where(e => Flag(e, "dir"));
            var files = rows.Where(e => !Flag(e, "dir"));
            Func<IEnumerable<object>, IEnumerable<object>> order = x => fDesc ? x.OrderByDescending(key) : x.OrderBy(key);
            var sorted = order(dirs).Concat(order(files)).ToList();
            fList.Items.Clear();
            foreach (var en in sorted) fList.Items.Add(FileRow(en));
            string arrow = fDesc ? "  ▼" : "  ▲";
            fHeadName.Text = "NAME" + (fSort == "name" ? arrow : "");
            fHeadSize.Text = "SIZE" + (fSort == "size" ? arrow : "");
            fHeadTime.Text = "MODIFIED" + (fSort == "time" ? arrow : "");
            int nd = sorted.Count(e => Flag(e, "dir")), nf = sorted.Count - nd;
            long bytes = (long)sorted.Sum(e => Json.Num(e, "size") ?? 0);
            int hiddenCount = fEntries.Count - sorted.Count;
            fInfo.Foreground = Theme.Dim;
            fInfo.Text = (fRootView ? "Read-only view (as root)  ·  " : "") + nd + " folder" + (nd == 1 ? "" : "s") + ", " + nf + " file" + (nf == 1 ? "" : "s")
                + (nf > 0 ? " (" + Fmt.Bytes(bytes) + ")" : "") + (hiddenCount > 0 ? "  ·  " + hiddenCount + " hidden" : "")
                + (fRootView ? "" : fWritable ? "  ·  drop files here from Explorer to upload" : "  ·  this folder is read-only for you");
            UpdateFileButtons();
        }

        ListBoxItem FileRow(object e)
        {
            string name = Json.Str(e, "name") ?? "?", link = Json.Str(e, "link");
            bool dir = Flag(e, "dir");
            var g = RowGrid();
            var nameCell = new StackPanel { Orientation = Orientation.Horizontal };
            nameCell.Children.Add(new TextBlock
            {
                Text = link != null ? "" : dir ? "" : "", FontFamily = Icons, FontSize = 14, Width = 26,
                Foreground = Theme.B(dir ? Theme.Yellow : link != null ? Theme.Teal : Color.FromRgb(0x9a, 0xa4, 0xb0)), VerticalAlignment = VerticalAlignment.Center,
            });
            var nt = Text(name, 13.5, Flag(e, "hidden") ? Theme.Dim : Theme.Text);
            nt.TextTrimming = TextTrimming.CharacterEllipsis;
            nameCell.Children.Add(nt);
            if (link != null)
            {
                var lt = Text("  → " + link, 12, Theme.Dim);
                lt.TextTrimming = TextTrimming.CharacterEllipsis;
                nameCell.Children.Add(lt);
            }
            nameCell.ToolTip = link != null ? name + " → " + link : name;
            g.Children.Add(nameCell);
            double? size = Json.Num(e, "size"), mt = Json.Num(e, "mtime");
            var st = Text(dir ? "" : Fmt.Bytes(size), 13, Theme.Title);
            st.TextAlignment = TextAlignment.Right;
            st.Margin = new Thickness(0, 0, 6, 0);
            Grid.SetColumn(st, 1);
            g.Children.Add(st);
            var tt = Text(mt == null ? "" : FileTime(mt.Value), 13, Theme.Title);
            tt.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(tt, 2);
            g.Children.Add(tt);
            var ot = Text(Json.Str(e, "owner") ?? "", 13, Json.Str(e, "owner") == "root" ? Theme.B(Theme.Orange) : Theme.Title);
            ot.Margin = new Thickness(10, 0, 0, 0);
            ot.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(ot, 3);
            g.Children.Add(ot);
            var pt = new TextBlock { Text = Json.Str(e, "mode") ?? "", FontFamily = new FontFamily("Consolas"), FontSize = 12.5, Foreground = Theme.Dim, Margin = new Thickness(10, 0, 0, 0) };
            Grid.SetColumn(pt, 4);
            g.Children.Add(pt);
            return new ListBoxItem { Content = g, Tag = e };
        }

        static string FileTime(double unix)
        {
            var t = Fmt.Local(unix);
            return t.Date == DateTime.Today ? "today " + t.ToString(Fmt.Tf("HH:mm")) : t.Year == DateTime.Today.Year ? t.ToString(Fmt.Tf("d MMM HH:mm")) : t.ToString("d MMM yyyy");
        }

        List<object> SelectedEntries()
        {
            return fList.SelectedItems.Cast<ListBoxItem>().Select(i => i.Tag).ToList();
        }

        void UpdateFileButtons()
        {
            if (fList == null) return;
            var sel = SelectedEntries();
            bool canWrite = !fRootView && fWritable && fPath != null && fBlocked.Visibility != Visibility.Visible;
            fNewBtn.IsEnabled = canWrite;
            fUpFiles.IsEnabled = canWrite;
            fUpFolder.IsEnabled = canWrite;
            fDownBtn.IsEnabled = !fRootView && sel.Count > 0;
            fMoveBtn.IsEnabled = canWrite && sel.Count > 0;
            fRenBtn.IsEnabled = canWrite && sel.Count == 1;
            fDelBtn.IsEnabled = canWrite && sel.Count > 0;
            fBackBtn.IsEnabled = fBack.Count > 0;
            string why = fRootView ? "Read-only view: the app can't change root's files." : !fWritable ? "You can't write in this folder (it belongs to " + "someone else, usually root)." : null;
            foreach (var b in new[] { fNewBtn, fUpFiles, fUpFolder, fMoveBtn, fRenBtn, fDelBtn })
                ToolTipService.SetShowOnDisabled(b, true);
            if (why != null) { fNewBtn.ToolTip = why; fUpFiles.ToolTip = why; fUpFolder.ToolTip = why; fDelBtn.ToolTip = why; fRenBtn.ToolTip = why; fMoveBtn.ToolTip = why; }
            else
            {
                fNewBtn.ToolTip = "Make a folder here";
                fUpFiles.ToolTip = "Copy files from this PC into this folder (or drag them in from Explorer)";
                fUpFolder.ToolTip = "Copy a whole folder from this PC into this folder";
                fMoveBtn.ToolTip = MoveTip;
                fRenBtn.ToolTip = "Rename the selected item (F2)";
                fDelBtn.ToolTip = "Delete the selected items from the server (Del)";
            }
        }

        static ListBoxItem ItemAt(DependencyObject d)
        {
            while (d != null && !(d is ListBoxItem))
                d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            return d as ListBoxItem;
        }

        void OpenEntry(object e)
        {
            if (e == null) return;
            string name = Json.Str(e, "name");
            if (Flag(e, "dir"))
            {
                if (fRootView) LoadRootView(JoinPath(fPath, name));
                else Navigate(JoinPath(fPath, name));
            }
            else if (!fRootView) OpenFile(e);
        }

        void FilesKey(object sender, KeyEventArgs e)
        {
            var sel = SelectedEntries();
            if (e.Key == Key.Enter && sel.Count == 1) OpenEntry(sel[0]);
            else if (e.Key == Key.Back) GoUp();
            else if (e.Key == Key.Delete && fDelBtn.IsEnabled) DeleteSelected();
            else if (e.Key == Key.F2 && fRenBtn.IsEnabled) RenameSelected();
            else if (e.Key == Key.F6 && fMoveBtn.IsEnabled) MoveSelected();
            else if (e.Key == Key.F5) Refresh();
            else return;
            e.Handled = true;
        }

        void FilesMenu(object sender, ContextMenuEventArgs e)
        {
            var menu = fList.ContextMenu;
            menu.Items.Clear();
            var item = ItemAt(e.OriginalSource as DependencyObject);
            if (item != null && !item.IsSelected)
            {
                fList.SelectedItems.Clear();
                item.IsSelected = true;
            }
            var sel = SelectedEntries();
            Action<string, bool, Action> add = (text, on, act) =>
            {
                var mi = new MenuItem { Header = text, IsEnabled = on };
                mi.Click += (s, a) => act();
                menu.Items.Add(mi);
            };
            if (sel.Count == 1) add(Flag(sel[0], "dir") ? "Open" : "Open on this PC", !fRootView || Flag(sel[0], "dir"), () => OpenEntry(sel[0]));
            if (sel.Count > 0) add("Download...", fDownBtn.IsEnabled, DownloadSelected);
            if (sel.Count > 0) add("Move...", fMoveBtn.IsEnabled, MoveSelected);
            if (sel.Count == 1) add("Rename...", fRenBtn.IsEnabled, RenameSelected);
            if (sel.Count > 0) add("Delete...", fDelBtn.IsEnabled, DeleteSelected);
            if (sel.Count > 0) menu.Items.Add(new Separator());
            if (sel.Count == 1)
                add("Copy path", true, () => { try { Clipboard.SetText(JoinPath(fPath, Json.Str(sel[0], "name"))); } catch (Exception) { } });
            if (sel.Count == 1 && Flag(sel[0], "dir")) add("What's using space in it", true, () => ShowSpaceFor(JoinPath(fPath, Json.Str(sel[0], "name"))));
            if (sel.Count > 0) menu.Items.Add(new Separator());
            add("New folder...", fNewBtn.IsEnabled, NewFolder);
            add("Upload files...", fUpFiles.IsEnabled, PickUploadFiles);
            add("Refresh", true, Refresh);
        }

        // ------------------------------------------------------------ changes

        static bool BadName(string n)
        {
            return string.IsNullOrWhiteSpace(n) || n.Contains("/") || n == "." || n == ".." || n.Contains("\0");
        }

        async void NewFolder()
        {
            string srv = server, dir = fPath;
            string name = DarkWindow.Input(this, "Name of the new folder in " + dir + ":", "ServerPerf - New folder", "New folder", "Make folder");
            if (name == null) return;
            name = name.Trim();
            if (BadName(name)) { Tell("A folder name can't be empty or contain '/'.", "New folder"); return; }
            var r = await FilesCall(srv, new Dictionary<string, object> { { "op", "mkdir" }, { "path", JoinPath(dir, name) } });
            if (!IsOk(r)) Tell(Json.Str(r, "message") ?? "Failed", "New folder");
            if (srv == server && dir == fPath) Navigate(dir, false);
        }

        async void RenameSelected()
        {
            var sel = SelectedEntries();
            if (sel.Count != 1) return;
            string srv = server, dir = fPath, old = Json.Str(sel[0], "name");
            string name = DarkWindow.Input(this, "New name for " + old + ":", "ServerPerf - Rename", old, "Rename");
            if (name == null || name.Trim() == old) return;
            name = name.Trim();
            if (BadName(name)) { Tell("A name can't be empty or contain '/'.", "Rename"); return; }
            var r = await FilesCall(srv, new Dictionary<string, object> { { "op", "rename" }, { "path", JoinPath(dir, old) }, { "to", JoinPath(dir, name) } });
            if (!IsOk(r)) Tell(Json.Str(r, "message") ?? "Failed", "Rename");
            if (srv == server && dir == fPath) Navigate(dir, false);
        }

        async void DeleteSelected()
        {
            var sel = SelectedEntries();
            if (sel.Count == 0) return;
            string srv = server, dir = fPath;
            var paths = sel.Select(e => JoinPath(dir, Json.Str(e, "name"))).ToList();
            fInfo.Text = "Counting what would be deleted ...";
            var size = await FilesCall(srv, new Dictionary<string, object> { { "op", "size" }, { "paths", paths.ToArray() } });
            FillList();
            string what = sel.Count == 1 ? (Flag(sel[0], "dir") ? "the folder " : "") + Json.Str(sel[0], "name")
                : sel.Count + " items:\n" + string.Join("\n", sel.Take(12).Select(e => "  " + Json.Str(e, "name") + (Flag(e, "dir") ? "/" : "")))
                  + (sel.Count > 12 ? "\n  ..." : "");
            string count = IsOk(size) ? "\n\nThat's " + ((long)(Json.Num(size, "files") ?? 0)).ToString("N0") + " file(s), " + Fmt.Bytes(Json.Num(size, "bytes")) + "." : "";
            if (!Confirm("Delete " + what + " from " + srv + "?" + count + "\n\nThis can't be undone: there's no recycle bin on the server.", "Delete files", null, "Delete"))
                return;
            fInfo.Text = "Deleting ...";
            var r = await FilesCall(srv, new Dictionary<string, object> { { "op", "delete" }, { "paths", paths.ToArray() } });
            if (!IsOk(r)) Tell(Json.Str(r, "message") ?? "Failed", "Delete");
            if (srv == server && dir == fPath) Navigate(dir, false);
        }

        // ------------------------------------------------------------ copying

        void PickUploadFiles()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Upload to " + fPath };
            if (dlg.ShowDialog(this) == true) StartUpload(dlg.FileNames.ToList(), fPath);
        }

        void PickUploadFolder()
        {
            string picked = FolderPicker.Pick(this, "Pick a folder to upload into " + fPath, null, "Upload folder");
            if (string.IsNullOrEmpty(picked)) return;
            if (Path.GetPathRoot(picked) == picked)
            {
                Tell("Pick a folder rather than a whole drive.", "Upload folder");
                return;
            }
            StartUpload(new List<string> { picked }, fPath);
        }

        void FilesDragOver(object sender, DragEventArgs e)
        {
            bool ok = e.Data.GetDataPresent(DataFormats.FileDrop) && !fRootView && fPath != null && fBlocked.Visibility != Visibility.Visible;
            var item = ItemAt(e.OriginalSource as DependencyObject);
            if (ok && item != null && Flag(item.Tag, "dir")) ok = Flag(item.Tag, "writable");
            else if (ok) ok = fWritable;
            e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        void FilesDrop(object sender, DragEventArgs e)
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0 || fRootView || fPath == null) return;
            var item = ItemAt(e.OriginalSource as DependencyObject);
            string dest = item != null && Flag(item.Tag, "dir") && Json.Str(item.Tag, "link") == null ? JoinPath(fPath, Json.Str(item.Tag, "name")) : fPath;
            e.Handled = true;
            // Let Explorer finish the drag before any question pops up.
            Dispatcher.BeginInvoke(new Action(() => StartUpload(files.ToList(), dest)), DispatcherPriority.Background);
        }

        void StartUpload(List<string> paths, string remoteDir)
        {
            if (paths.Count == 0 || remoteDir == null) return;
            paths = paths.Where(p => File.Exists(p) || Directory.Exists(p)).Select(p => p.TrimEnd('\\')).ToList();
            if (paths.Any(p => Path.GetPathRoot(p + "\\") == p + "\\"))
            {
                Tell("Whole drives can't be uploaded; pick folders on the drive instead.", "Upload");
                return;
            }
            // Items dropped together share a folder; anything else becomes its own transfer.
            foreach (var group in paths.GroupBy(p => Path.GetDirectoryName(p)))
            {
                var names = group.Select(p => Path.GetFileName(p)).ToList();
                if (remoteDir == fPath)
                {
                    var clash = names.Where(n => fEntries.Any(e => Json.Str(e, "name") == n)).ToList();
                    if (clash.Count > 0 && !Confirm("These already exist in " + remoteDir + ":\n\n" + string.Join("\n", clash.Take(10).Select(n => "  " + n))
                        + (clash.Count > 10 ? "\n  ..." : "") + "\n\nReplace them? Files with the same name are overwritten; other files in those folders stay.",
                        "Upload", null, "Replace"))
                        continue;
                }
                var t = new FileTransfer { Upload = true, Server = server, RemoteDir = remoteDir, LocalDir = group.Key, Names = names };
                RunTransfer(t, () => Task.Run(() => t.Total = FileTransfer.LocalSize(group)));
            }
        }

        async void DownloadSelected()
        {
            var sel = SelectedEntries();
            if (sel.Count == 0 || fRootView) return;
            string dest = FolderPicker.Pick(this,
                "Download " + (sel.Count == 1 ? Json.Str(sel[0], "name") : sel.Count + " items") + " into which folder?",
                string.IsNullOrEmpty(settings.DownloadDir) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") : settings.DownloadDir,
                "Download here");
            if (string.IsNullOrEmpty(dest)) return;
            settings.DownloadDir = dest;
            settings.Save();
            var names = sel.Select(e => Json.Str(e, "name")).ToList();
            var clash = names.Where(n => File.Exists(Path.Combine(dest, n)) || Directory.Exists(Path.Combine(dest, n))).ToList();
            if (clash.Count > 0 && !Confirm("These already exist in " + dest + ":\n\n" + string.Join("\n", clash.Take(10).Select(n => "  " + n))
                + "\n\nReplace them?", "Download", null, "Replace"))
                return;
            await StartDownload(names, fPath, dest, null);
        }

        async Task StartDownload(List<string> names, string remoteDir, string localDir, Action<FileTransfer> done)
        {
            string srv = server;
            var t = new FileTransfer { Upload = false, Server = srv, RemoteDir = remoteDir, LocalDir = localDir, Names = names };
            RunTransfer(t, async () =>
            {
                var size = await FilesCall(srv, new Dictionary<string, object> { { "op", "size" }, { "paths", names.Select(n => JoinPath(remoteDir, n)).ToArray() } });
                t.Total = (long)(Json.Num(size, "bytes") ?? 0);
            }, done);
            await Task.FromResult(0);
        }

        /// <summary>Download one file to a temp folder and open it with its Windows program.</summary>
        async void OpenFile(object e)
        {
            string name = Json.Str(e, "name");
            double size = Json.Num(e, "size") ?? 0;
            if (size > 500L * 1024 * 1024 && !Confirm(name + " is " + Fmt.Bytes(size) + ". Copy it to this PC to open it?", "Open file", null, "Copy and open"))
                return;
            string tmp = Path.Combine(Path.GetTempPath(), "ServerPerf", "open", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            await StartDownload(new List<string> { name }, fPath, tmp, t =>
            {
                string f = Path.Combine(tmp, name);
                if (t.Error == null && File.Exists(f))
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(f) { UseShellExecute = true }); }
                    catch (Exception ex) { Tell("Windows couldn't open " + name + ": " + ex.Message + "\n\nIt was saved to " + f, "Open file"); }
                }
            });
        }

        /// <summary>Show a transfer's row with progress, run it, and report the result.</summary>
        async void RunTransfer(FileTransfer t, Func<Task> measure, Action<FileTransfer> done = null)
        {
            var title = Text(t.Title, 13, Theme.Text, FontWeights.SemiBold);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            var detail = Text("Measuring ...", 12.5, Theme.Title);
            var barEl = MakeBar(null, 8, p => Theme.Accent);
            barEl.Margin = new Thickness(0, 6, 0, 6);
            var cancel = SmallButton("Cancel", t.Moving ? "Stop this move" : "Stop this copy");
            cancel.Margin = new Thickness(12, 0, 0, 0);
            cancel.VerticalAlignment = VerticalAlignment.Center;
            var dp = new DockPanel();
            DockPanel.SetDock(cancel, Dock.Right);
            dp.Children.Add(cancel);
            var sp = new StackPanel();
            sp.Children.Add(title);
            sp.Children.Add(barEl);
            sp.Children.Add(detail);
            dp.Children.Add(sp);
            var row = new Border
            {
                Child = dp, Background = Theme.Card, BorderBrush = Theme.CardEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 8, 0, 0),
            };
            fTransfers.Children.Add(row);
            bool finished = false;
            var speeds = new Queue<Tuple<DateTime, long>>();
            Action update = () =>
            {
                if (finished) return;
                long d = System.Threading.Interlocked.Read(ref t.Done);
                var now = DateTime.Now;
                speeds.Enqueue(Tuple.Create(now, d));
                while (speeds.Count > 2 && (now - speeds.Peek().Item1).TotalSeconds > 8) speeds.Dequeue();
                var first = speeds.Peek();
                double secs = (now - first.Item1).TotalSeconds;
                double rate = secs > 0.5 ? (d - first.Item2) / secs : 0;
                double el = (now - t.Started).TotalSeconds;
                if (t.Total > 0)
                {
                    double pct = Math.Min(99, d * 100.0 / t.Total);
                    barEl.Percent = pct;
                    string left = rate > 0 && d < t.Total ? "  ·  about " + Fmt.Span(Math.Max(1, (t.Total - d) / rate)) + " left" : "";
                    detail.Text = string.Format("{0:0}%  ·  {1} of {2}  ·  {3}{4}", pct, Fmt.Bytes(d), Fmt.Bytes(t.Total), Fmt.Rate(rate), left);
                }
                else if (t.Moving) detail.Text = "Moving ...";
                else detail.Text = Fmt.Bytes(d) + " so far  ·  " + Fmt.Rate(rate) + "  ·  " + Fmt.Span(el);
            };
            var entry = Tuple.Create(t, row, update);
            cancel.Click += (s, e) =>
            {
                if (finished) return;   // the button says Close by then
                if (t.Moving)
                {
                    if (Confirm("Stop moving " + string.Join(", ", t.Names.Take(3)) + (t.Names.Count > 3 ? " ..." : "")
                        + "?\n\nWhatever hasn't finished moving stays where it was.", "Cancel move", null, "Stop moving"))
                        t.Cancel();
                    return;
                }
                if (Confirm("Stop copying " + string.Join(", ", t.Names.Take(3)) + (t.Names.Count > 3 ? " ..." : "") + "?\n\nWhat was already copied stays"
                    + (t.Upload ? " on the server (the last file may be cut short)." : " on this PC (the last file may be cut short)."), "Cancel copy", null, "Stop copying"))
                    t.Cancel();
            };
            try { await measure(); } catch (Exception) { }
            fRunning.Add(entry);
            if (fTimer == null)
            {
                fTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
                fTimer.Tick += (s, e) => { foreach (var x in fRunning.ToList()) x.Item3(); };
                fTimer.Start();
            }
            t.Started = DateTime.Now;
            await t.Run();
            fRunning.Remove(entry);
            finished = true;
            double took = (DateTime.Now - t.Started).TotalSeconds;
            cancel.Content = "Close";
            cancel.Click += (s, e) => fTransfers.Children.Remove(row);
            if (t.Error == null)
            {
                barEl.Percent = 100;
                barEl.ColorFor = p => Theme.Green;
                if (t.Moving && t.Done == 0) detail.Text = "Moved";   // same disk: nothing had to be copied
                else detail.Text = (t.Moving ? "Moved: " : "Done: ") + Fmt.Bytes(t.Done) + " in " + Fmt.Span(took) + (took > 0 ? "  ·  " + Fmt.Rate(t.Done / took) : "")
                    + (t.Warnings.Length > 0 ? "  ·  with warnings" : "");
                detail.Foreground = Theme.B(t.Warnings.Length > 0 ? Theme.Yellow : Theme.Green);
                if (t.Warnings.Length > 0) Tell(t.Title + "\n\n" + t.Warnings, "Copy finished with warnings");
                var close = row;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(t.Warnings.Length > 0 ? 60 : 12) };
                timer.Tick += (s, e) => { timer.Stop(); fTransfers.Children.Remove(close); };
                timer.Start();
            }
            else
            {
                barEl.ColorFor = p => Theme.Red;
                detail.Text = t.Error == "Cancelled" ? "Cancelled after " + Fmt.Bytes(t.Done) : "Failed: " + t.Error.Split('\n')[0];
                detail.Foreground = Theme.B(t.Error == "Cancelled" ? Theme.Yellow : Theme.Red);
                detail.ToolTip = t.Error;
                if (t.Error != "Cancelled") Tell(t.Title + "\n\n" + t.Error, t.Moving ? "Move failed" : "Copy failed");
            }
            if ((t.Upload || t.Moving) && t.Server == server && (fPath == t.RemoteDir || t.Moving && fPath == t.MoveTo) && !fRootView) Navigate(fPath, false);
            if (done != null) done(t);
        }

        // ------------------------------------------------------------ what's using space

        void ToggleSpace()
        {
            if (fSpaceCol.Width.Value > 0) { fSpaceCol.Width = new GridLength(0); fSpaceBtn.Tag = null; return; }
            ShowSpaceFor(fPath ?? "/");
        }

        void ShowSpaceFor(string path)
        {
            fSpaceCol.Width = new GridLength(420);
            fSpaceBtn.Tag = "on";
            RunSpace(path);
        }

        async void RunSpace(string path)
        {
            if (path == null) return;
            string srv = server;
            int gen = ++fSpaceGen;
            fSpacePath = path;
            fSpaceBody.Children.Clear();
            var head = new DockPanel();
            var close = IconButton("", "Close");
            close.Margin = new Thickness(8, 0, 0, 0);
            close.Click += (s, e) => ToggleSpace();
            DockPanel.SetDock(close, Dock.Right);
            head.Children.Add(close);
            head.Children.Add(Text("What's using space", 16, Theme.Text, FontWeights.SemiBold));
            fSpaceBody.Children.Add(head);
            var pt = Text(path, 12.5, Theme.Dim);
            pt.FontFamily = new FontFamily("Consolas");
            pt.TextTrimming = TextTrimming.CharacterEllipsis;
            pt.Margin = new Thickness(0, 4, 0, 12);
            fSpaceBody.Children.Add(pt);
            var wait = Text("Adding up folder sizes ... big folders can take a minute.", 13, Theme.Title);
            wait.TextWrapping = TextWrapping.Wrap;
            fSpaceBody.Children.Add(wait);

            // As root through the helper (sees every folder); otherwise as you (folders you can't read are left out).
            bool asRoot = true;
            var r = await Admin(srv, "du " + ShQ(path));
            if (!IsOk(r))
            {
                asRoot = false;
                r = await FilesCall(srv, new Dictionary<string, object> { { "op", "du" }, { "path", path } });
            }
            if (gen != fSpaceGen || srv != server) return;
            fSpaceBody.Children.Remove(wait);
            if (!IsOk(r))
            {
                var err = Text(Json.Str(r, "message") ?? "Couldn't add up the sizes.", 13, Theme.B(Theme.Red));
                err.TextWrapping = TextWrapping.Wrap;
                fSpaceBody.Children.Add(err);
                return;
            }
            double total = Json.Num(r, "total") ?? 0;
            var rows = Json.Arr(r, "rows");
            double top = rows.Length > 0 ? Json.Num(rows[0], "bytes") ?? 1 : 1;
            var sum = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            sum.Children.Add(Text(Fmt.Bytes(total), 22, Theme.Text, FontWeights.SemiBold));
            var sub = Text("  in this folder (same disk only)", 12.5, Theme.Dim);
            sub.VerticalAlignment = VerticalAlignment.Bottom;
            sub.Margin = new Thickness(0, 0, 0, 4);
            sum.Children.Add(sub);
            fSpaceBody.Children.Add(sum);
            var note = Text(asRoot ? "Counted as root, so every folder is included." : "Counted as you: folders only root can read are left out"
                + (Flag(r, "partial") ? ", so some totals are low." : "."), 12, Theme.Dim);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 0, 0, 12);
            fSpaceBody.Children.Add(note);
            double inFolders = 0;
            foreach (var row in rows)
            {
                string p = Json.Str(row, "path") ?? "";
                double b = Json.Num(row, "bytes") ?? 0;
                inFolders += b;
                var g = new Grid { Margin = new Thickness(0, 0, 0, 8), Cursor = Cursors.Hand, Background = Brushes.Transparent, ToolTip = "Open " + p };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var name = Text(p.Substring(p.LastIndexOf('/') + 1), 13.5, Theme.Text);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                g.Children.Add(name);
                var sz = Text(Fmt.Bytes(b) + (total > 0 ? "  " + (b / total * 100).ToString("0") + "%" : ""), 13, Theme.Title);
                sz.Margin = new Thickness(10, 0, 0, 0);
                Grid.SetColumn(sz, 1);
                g.Children.Add(sz);
                var barEl = MakeBar(b / top * 100, 6, x => Theme.Accent);
                barEl.Margin = new Thickness(0, 20, 0, 0);
                Grid.SetColumnSpan(barEl, 2);
                g.Children.Add(barEl);
                string target = p;
                g.MouseLeftButtonUp += (s, e) => { Navigate(target); };
                fSpaceBody.Children.Add(g);
            }
            if (rows.Length == 0) fSpaceBody.Children.Add(Text("No folders in here.", 13, Theme.Dim));
            else if (total - inFolders > 0)
            {
                var loose = Text(Fmt.Bytes(total - inFolders) + " in files directly in this folder" + (rows.Length >= 30 ? " and smaller folders" : ""), 12.5, Theme.Dim);
                loose.Margin = new Thickness(0, 4, 0, 0);
                loose.TextWrapping = TextWrapping.Wrap;
                fSpaceBody.Children.Add(loose);
            }
        }
    }
}
