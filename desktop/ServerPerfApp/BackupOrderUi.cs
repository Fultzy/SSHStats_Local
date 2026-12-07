using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ServerPerf
{
    /// <summary>The "Backup order" card on the Backups tab: the backups as a row of tiles that run left to right,
    /// one at a time. Drag a tile to move it; click the arrow between two tiles to set a wait between them.</summary>
    partial class MainWindow
    {
        const string OrderDrag = "serverperf-order-index";
        readonly ContentControl orderHost = new ContentControl();
        BackupOrder currentOrder;
        string orderMigrateNote, orderError;
        DispatcherTimer orderTimer;
        DateTime orderFileAt;
        int orderIndexSeen = -2;

        /// <summary>Called by RenderBackups: make or update the order, and show its card (if there is one).</summary>
        Border OrderCardHolder()
        {
            bool migrated;
            string err;
            currentOrder = Orders.Ensure(server, out migrated, out err);
            orderError = err;
            if (migrated)
            {
                int n = currentOrder.Items.Count;
                orderMigrateNote = n > 1
                    ? "Your " + n + " PC backups had their own start times and could get in each other's way (they share the server). "
                      + "They now run one after another, starting " + WordsText(currentOrder.Schedule).ToLowerInvariant() + ". Drag them to change the order."
                    : null;
            }
            if (currentOrder == null && err == null) return null;
            RenderOrderCard();
            StartOrderTimer();
            // orderHost is reused on every redraw: take it out of the previous holder first,
            // or WPF throws "already the child of another element" (that crashed the app).
            var old = orderHost.Parent as Border;
            if (old != null) old.Child = null;
            var holder = new Border { Child = orderHost };
            FlowPanel.SetWide(holder, true);
            return holder;
        }

        List<object> ServerTimerJobs()
        {
            return Json.Arr(lastBackups, "jobs").Where(q => Json.Str(q, "kind") == "timer" && !string.IsNullOrEmpty(Json.Str(q, "timer"))
                && !string.IsNullOrEmpty(Json.Str(q, "unit"))).ToList();
        }

        void RenderOrderCard()
        {
            var o = currentOrder;
            StackPanel body;
            if (o == null)
            {
                var ec = TitledCard("Backup order", "Problem", Theme.Red, out body);
                var et = Text(orderError ?? "", 13, Theme.B(Theme.Red));
                et.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(et);
                orderHost.Content = ec;
                return;
            }
            var st = Orders.Status(o.Server);
            bool running = Orders.IsRunning(st);
            var task = PcBackup.TaskStateOf(Orders.TaskName(o.Server));
            bool paused = task != null && !task.Item1;
            var last = st.Runs.LastOrDefault();
            string head; Color hc;
            if (running) { head = "Running"; hc = Theme.Accent; }
            else if (task == null) { head = "No schedule"; hc = Theme.Yellow; }
            else if (paused) { head = "Paused"; hc = Color.FromRgb(0x8b, 0x93, 0x9e); }
            else if (last == null) { head = "Not run yet"; hc = Color.FromRgb(0x8b, 0x93, 0x9e); }
            else if (last.Ok) { head = "All OK"; hc = Theme.Green; }
            else { head = "Something failed"; hc = Theme.Red; }
            var card = TitledCard("Backup order", head, hc, out body,
                "One at a time, left to right  ·  starts " + WordsText(o.Schedule).ToLowerInvariant() + (paused ? " (paused)" : "") + "  ·  this PC's clock");

            if (orderMigrateNote != null)
            {
                var note = new Border
                {
                    Background = Theme.B(Color.FromArgb(0x22, Theme.Accent.R, Theme.Accent.G, Theme.Accent.B)), BorderBrush = Theme.B(Theme.Accent),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 12),
                };
                var nt = Text(orderMigrateNote, 13, Theme.Text);
                nt.TextWrapping = TextWrapping.Wrap;
                note.Child = nt;
                body.Children.Add(note);
            }
            if (orderError != null)
            {
                var et = Text(orderError, 12.5, Theme.B(Theme.Yellow));
                et.TextWrapping = TextWrapping.Wrap;
                et.Margin = new Thickness(0, 0, 0, 8);
                body.Children.Add(et);
            }

            // ---- what it's doing / did
            string now;
            Brush nowBrush = Theme.Title;
            if (running)
            {
                int active = o.Items.Count(i => !i.Skip);
                int pos = o.Items.Take(Math.Max(0, st.Index) + 1).Count(i => !i.Skip);
                now = st.WaitUntil > 0
                    ? "Waiting before " + st.Current + ": starts " + Clock(st.WaitUntil) + " (" + In(st.WaitUntil) + ")"
                    : "Step " + pos + " of " + active + ": " + st.Current + "  ·  order started " + Clock(st.Since);
                nowBrush = Theme.B(Theme.Accent);
            }
            else if (last != null)
            {
                int bad = last.Steps.Count(x => !x.Ok);
                now = "Last run " + Clock(last.Start) + ", took " + Fmt.Span(Math.Max(0, last.End - last.Start)) + "  ·  "
                    + (bad == 0 ? "all " + last.Steps.Count(x => !x.Skipped) + " OK" : bad + " failed: " + string.Join(", ", last.Steps.Where(x => !x.Ok).Select(x => x.Label)));
                if (bad > 0) nowBrush = Theme.B(Theme.Red);
            }
            else now = "Hasn't run yet.";
            if (!running && task != null && task.Item2 != null && !paused)
                now += "  ·  next " + Clock(new DateTimeOffset(task.Item2.Value).ToUnixTimeSeconds());
            var nowT = Text(now, 13.5, nowBrush, FontWeights.SemiBold);
            nowT.TextWrapping = TextWrapping.Wrap;
            nowT.Margin = new Thickness(0, 0, 0, 10);
            body.Children.Add(nowT);

            // ---- the bar
            var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
            for (int i = 0; i < o.Items.Count; i++)
            {
                if (i > 0) bar.Children.Add(OrderGap(o, i));
                bar.Children.Add(OrderTile(o, i, st, running));
            }
            bar.Children.Add(OrderAddTile(o));
            body.Children.Add(new Border
            {
                Background = Theme.ChartBack, BorderBrush = Theme.CardEdge, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 10, 8), Child = bar,
            });

            // ---- buttons
            var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            var run = SmallButton("Run the order now", "Run every backup in the order now, one after another");
            run.Tag = "on";
            run.IsEnabled = !running && o.Items.Any(i => !i.Skip);
            run.Click += async (s, e) =>
            {
                Orders.RunNow(o.Server);
                await System.Threading.Tasks.Task.Delay(1500);
                RenderOrderCard();
            };
            buttons.Children.Add(run);
            var when = SmallButton("Start time...", "When the order starts");
            when.Click += (s, e) => EditOrderSchedule(o);
            buttons.Children.Add(when);
            var pause = SmallButton(paused ? "Resume" : "Pause", paused ? "Start the order on schedule again" : "Don't start the order on schedule until you resume it");
            pause.IsEnabled = task != null;
            pause.Click += (s, e) =>
            {
                try { PcBackup.Schtasks("/Change /TN " + PcBackup.Quote(Orders.TaskName(o.Server)) + (paused ? " /ENABLE" : " /DISABLE")); }
                catch (Exception ex) { Tell(ex.Message, "Backup order"); }
                RenderOrderCard();
            };
            buttons.Children.Add(pause);
            var logb = SmallButton("Log", "What each run of the order did");
            logb.Click += (s, e) => { try { System.Diagnostics.Process.Start("notepad.exe", PcBackup.Quote(Orders.LogFile(o.Server))); } catch (Exception) { } };
            buttons.Children.Add(logb);
            var hint = Text("Drag a backup to move it. Click an arrow to wait between two.", 12, Theme.Dim);
            hint.Margin = new Thickness(8, 0, 0, 0);
            buttons.Children.Add(hint);
            body.Children.Add(buttons);
            orderHost.Content = card;
        }

        /// <summary>One draggable tile.</summary>
        Border OrderTile(BackupOrder o, int index, OrderStatus st, bool running)
        {
            var it = o.Items[index];
            bool pc = it.Kind == "pc";
            Color kindColor = pc ? Theme.Teal : Theme.Purple;
            bool now = running && st.Index == index;
            bool waiting = now && st.WaitUntil > 0;
            var done = running ? st.Done.LastOrDefault(x => x.Label == Orders.Label(it)) : null;

            // Result of this step in the last finished run (or the PC job's own last run).
            string result = null; Color rc = Theme.Green;
            if (it.Skip) { result = "skipped"; rc = Color.FromRgb(0x8b, 0x93, 0x9e); }
            else if (waiting) { result = "waiting"; rc = Theme.Yellow; }
            else if (now) { result = "running"; rc = Theme.Accent; }
            else if (done != null) { result = done.Ok ? "done" : "failed"; rc = done.Ok ? Theme.Green : Theme.Red; }
            else if (running && st.Index < index) { result = "up next"; rc = Color.FromRgb(0x8b, 0x93, 0x9e); }
            else
            {
                var lr = st.Runs.LastOrDefault();
                var step = lr == null ? null : lr.Steps.LastOrDefault(x => x.Label == Orders.Label(it));
                if (step != null && !step.Skipped) { result = (step.Ok ? "OK" : "failed") + "  ·  " + Fmt.Span(Math.Max(0, step.End - step.Start)); rc = step.Ok ? Theme.Green : Theme.Red; }
                else if (pc)
                {
                    var r = PcBackup.Status(it.Name).Runs.LastOrDefault();
                    if (r != null) { result = (r.Ok ? "OK" : "failed") + "  ·  " + Fmt.Span(Math.Max(0, r.End - r.Start)); rc = r.Ok ? Theme.Green : Theme.Red; }
                }
            }

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var grip = Text("⋮⋮", 14, Theme.Dim);
            grip.Margin = new Thickness(0, 0, 8, 0);
            grid.Children.Add(grip);
            var num = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = Theme.B(it.Skip ? Color.FromRgb(0x4a, 0x50, 0x5a) : kindColor),
                Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = (index + 1).ToString(), FontSize = 12.5, FontWeight = FontWeights.Bold, Foreground = Theme.B(Color.FromRgb(0x14, 0x16, 0x1a)),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            Grid.SetColumn(num, 1);
            grid.Children.Add(num);
            var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = Text(Orders.Label(it), 14, Theme.Text, FontWeights.SemiBold);
            name.MaxWidth = 210;
            name.ToolTip = Orders.Label(it);
            words.Children.Add(name);
            string tool = pc ? "restic" : Json.Str(ServerTimerJobs().FirstOrDefault(q => Json.Str(q, "unit") == it.Name), "tool") ?? "server job";
            words.Children.Add(Text((pc ? "This PC" : "Server") + "  ·  " + tool, 11.5, Theme.B(kindColor)));
            if (result != null)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
                line.Children.Add(new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Fill = Theme.B(rc), Margin = new Thickness(0, 1, 6, 0), VerticalAlignment = VerticalAlignment.Center });
                line.Children.Add(Text(result, 11.5, Theme.B(rc)));
                words.Children.Add(line);
            }
            Grid.SetColumn(words, 2);
            grid.Children.Add(words);
            var more = new Button
            {
                Content = "⋯", FontSize = 14, Padding = new Thickness(6, 0, 6, 2), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Run just this one, skip it, or take it out of the order",
            };
            more.Click += (s, e) => OrderTileMenu(o, it, more, running);
            Grid.SetColumn(more, 3);
            grid.Children.Add(more);

            Brush edge = now ? Theme.B(Theme.Accent) : Theme.CardEdge;
            Thickness normal = new Thickness(now ? 2 : 1);
            var tile = new Border
            {
                Child = grid, Background = Theme.Card, BorderBrush = edge, BorderThickness = normal, CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 8, 8), Margin = new Thickness(0, 4, 0, 4), MinWidth = 170, Cursor = Cursors.SizeAll, AllowDrop = true,
                Opacity = it.Skip ? 0.55 : 1, ToolTip = "Drag to move it in the order",
            };

            // ---- drag and drop
            Point? downAt = null;
            tile.PreviewMouseLeftButtonDown += (s, e) =>
            {
                var src = e.OriginalSource as DependencyObject;
                while (src != null && src != tile) { if (src is Button) return; src = VisualTreeHelper.GetParent(src); }
                downAt = e.GetPosition(tile);
            };
            tile.PreviewMouseLeftButtonUp += (s, e) => downAt = null;
            tile.PreviewMouseMove += (s, e) =>
            {
                if (downAt == null || e.LeftButton != MouseButtonState.Pressed) return;
                var p = e.GetPosition(tile);
                if (Math.Abs(p.X - downAt.Value.X) < SystemParameters.MinimumHorizontalDragDistance
                    && Math.Abs(p.Y - downAt.Value.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                downAt = null;
                tile.Opacity = 0.35;
                try { DragDrop.DoDragDrop(tile, new DataObject(OrderDrag, index), DragDropEffects.Move); }
                finally { tile.Opacity = it.Skip ? 0.55 : 1; }
            };
            Action unmark = () => { tile.BorderBrush = edge; tile.BorderThickness = normal; };
            Func<DragEventArgs, bool> after = e => e.GetPosition(tile).X > tile.ActualWidth / 2;
            tile.DragOver += (s, e) =>
            {
                e.Handled = true;
                if (!e.Data.GetDataPresent(OrderDrag)) { e.Effects = DragDropEffects.None; return; }
                e.Effects = DragDropEffects.Move;
                bool a = after(e);
                tile.BorderBrush = Theme.B(Theme.Accent);
                tile.BorderThickness = a ? new Thickness(1, 1, 5, 1) : new Thickness(5, 1, 1, 1);
            };
            tile.DragLeave += (s, e) => unmark();
            tile.Drop += (s, e) =>
            {
                e.Handled = true;
                unmark();
                if (!e.Data.GetDataPresent(OrderDrag)) return;
                int from = (int)e.Data.GetData(OrderDrag);
                int to = index + (after(e) ? 1 : 0);
                if (from < to) to--;
                MoveOrderItem(o, from, to);
            };
            return tile;
        }

        /// <summary>Move a step. The waits stay where they are (they belong to the gaps, not the backups).</summary>
        void MoveOrderItem(BackupOrder o, int from, int to)
        {
            if (from == to || from < 0 || from >= o.Items.Count) return;
            to = Math.Max(0, Math.Min(o.Items.Count - 1, to));
            var waits = o.Items.Select(i => i.WaitMin).ToList();
            var it = o.Items[from];
            o.Items.RemoveAt(from);
            o.Items.Insert(to, it);
            for (int i = 0; i < o.Items.Count; i++) o.Items[i].WaitMin = i == 0 ? 0 : waits[i];
            SaveOrder(o);
        }

        void SaveOrder(BackupOrder o)
        {
            try { Orders.Save(o); }
            catch (Exception e) { Tell("Couldn't save the backup order: " + e.Message, "Backup order"); }
            orderMigrateNote = null;
            RenderOrderCard();
        }

        /// <summary>The arrow between two tiles; click to set the wait.</summary>
        UIElement OrderGap(BackupOrder o, int index)
        {
            var it = o.Items[index];
            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0) };
            var arrow = Text("⟶", 20, it.WaitMin > 0 ? Theme.B(Theme.Yellow) : Theme.Dim);
            arrow.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(arrow);
            var w = Text(it.WaitMin > 0 ? "wait " + WaitText(it.WaitMin) : "no wait", 11, it.WaitMin > 0 ? Theme.B(Theme.Yellow) : Theme.Dim);
            w.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(w);
            var gap = new Border
            {
                Child = sp, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(4, 4, 4, 4), CornerRadius = new CornerRadius(6), MinWidth = 66,
                Background = Brushes.Transparent, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Click to wait between " + Orders.Label(o.Items[index - 1]) + " and " + Orders.Label(it),
            };
            gap.MouseEnter += (s, e) => gap.Background = Theme.CardEdge;
            gap.MouseLeave += (s, e) => gap.Background = Brushes.Transparent;
            gap.MouseLeftButtonUp += (s, e) =>
            {
                string v = DarkWindow.Input(this, "Minutes to wait after " + Orders.Label(o.Items[index - 1]) + " finishes, before " + Orders.Label(it)
                    + " starts.\n\n0 means start right away. Up to 720 (12 hours).", "ServerPerf - Wait between backups", it.WaitMin.ToString(), "Save");
                if (v == null) return;
                int m;
                if (!int.TryParse(v.Trim(), out m) || m < 0 || m > 720) { Tell("Use a whole number of minutes from 0 to 720.", "Backup order"); return; }
                it.WaitMin = m;
                SaveOrder(o);
            };
            return gap;
        }

        static string WaitText(int min)
        {
            return min < 60 ? min + " min" : min % 60 == 0 ? (min / 60) + " h" : (min / 60) + " h " + (min % 60) + " min";
        }

        /// <summary>The "+" tile: put a PC job on its own schedule, or a server job, into the order.</summary>
        UIElement OrderAddTile(BackupOrder o)
        {
            var pcs = PcBackup.Load().Where(j => j.Server == o.Server && Orders.ItemFor(o, "pc", j.Name) == null).ToList();
            var srv = ServerTimerJobs().Where(q => Orders.ItemFor(o, "server", Json.Str(q, "unit")) == null).ToList();
            var add = new Button
            {
                Content = "+  Add", FontSize = 13, Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(12, 4, 0, 4), VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = pcs.Count + srv.Count > 0,
                ToolTip = pcs.Count + srv.Count > 0 ? "Add a PC backup or a server backup job to the order" : "Every backup is in the order already",
            };
            ToolTipService.SetShowOnDisabled(add, true);
            add.Click += (s, e) =>
            {
                var menu = new ContextMenu
                {
                    Background = Theme.B(Color.FromRgb(0x26, 0x2a, 0x31)), Foreground = Theme.Text, BorderBrush = Theme.CardEdge,
                    PlacementTarget = add, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                };
                foreach (var j in pcs)
                {
                    var job = j;
                    var mi = new MenuItem { Header = "This PC: " + j.Name + "  (now " + WordsText(j.Schedule).ToLowerInvariant() + ")", Foreground = Theme.Text };
                    mi.Click += (s2, e2) =>
                    {
                        var all = PcBackup.Load();
                        var x = all.FirstOrDefault(q => q.Name == job.Name && q.Server == job.Server);
                        if (x == null) return;
                        x.OwnSchedule = false;
                        PcBackup.Save(all);
                        bool m; string err;
                        currentOrder = Orders.Ensure(o.Server, out m, out err);
                        orderError = err;
                        RenderOrderCard();
                        LoadBackups();
                    };
                    menu.Items.Add(mi);
                }
                if (pcs.Count > 0 && srv.Count > 0) menu.Items.Add(new Separator());
                foreach (var q in srv)
                {
                    object job = q;
                    var mi = new MenuItem { Header = "Server: " + (Json.Str(q, "name") ?? Json.Str(q, "unit")), Foreground = Theme.Text, ToolTip = Json.Str(q, "unit") };
                    mi.Click += async (s2, e2) =>
                    {
                        string unit = Json.Str(job, "unit"), timer = Json.Str(job, "timer"), nm = Json.Str(job, "name") ?? unit;
                        if (!Confirm("Add " + nm + " to the backup order?\n\nIts own schedule on the server is paused, and this PC starts it in its turn instead, "
                            + "then waits for it to finish before the next one.\n\nThat means it only runs when this PC is on (Windows catches up when it's next on). "
                            + "Take it out of the order to give it its own schedule back.", "Backup order", null, "Add to the order")) return;
                        if (!Flag(job, "paused") && !await BackupAdmin("backup-timer " + timer + " off", "Backup order")) return;
                        var cur = Orders.For(o.Server) ?? o;
                        cur.Items.Add(new OrderItem { Kind = "server", Name = unit, Timer = timer, Label = nm, WaitMin = cur.Items.Count > 0 ? cur.Items.Last().WaitMin : 0 });
                        currentOrder = cur;
                        SaveOrder(cur);
                    };
                    menu.Items.Add(mi);
                }
                TrackMenu(menu);
                menu.IsOpen = true;
            };
            return add;
        }

        void OrderTileMenu(BackupOrder o, OrderItem it, Button anchor, bool running)
        {
            var menu = new ContextMenu
            {
                Background = Theme.B(Color.FromRgb(0x26, 0x2a, 0x31)), Foreground = Theme.Text, BorderBrush = Theme.CardEdge,
                PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            };
            Action<string, bool, string, Action> item = (label, enabled, tip, act) =>
            {
                var mi = new MenuItem { Header = label, Foreground = Theme.Text, IsEnabled = enabled, ToolTip = tip };
                ToolTipService.SetShowOnDisabled(mi, true);
                mi.Click += (s, e) => act();
                menu.Items.Add(mi);
            };
            int idx = o.Items.IndexOf(it);
            item("Run just this one now", true, "Outside the order", () =>
            {
                if (it.Kind == "pc") PcBackup.RunNow(it.Name);
                else RunBackupNow(it.Name, Orders.Label(it));
                if (it.Kind == "pc") LoadBackups();
            });
            item("Move left", idx > 0, null, () => MoveOrderItem(o, idx, idx - 1));
            item("Move right", idx < o.Items.Count - 1, null, () => MoveOrderItem(o, idx, idx + 1));
            item(it.Skip ? "Include it again" : "Skip it for now", true, it.Skip ? null : "It stays in its place but doesn't run until you include it again", () =>
            {
                it.Skip = !it.Skip;
                SaveOrder(o);
                LoadBackups();
            });
            menu.Items.Add(new Separator());
            item("Take it out of the order...", true, "Give it its own schedule again", () => TakeOutOfOrder(o, it));
            TrackMenu(menu);
            menu.IsOpen = true;
        }

        async void TakeOutOfOrder(BackupOrder o, OrderItem it)
        {
            if (it.Kind == "pc")
            {
                var all = PcBackup.Load();
                var job = all.FirstOrDefault(q => q.Name == it.Name && q.Server == o.Server);
                if (job == null) return;
                if (!Confirm("Take " + it.Name + " out of the backup order?\n\nIt goes back to its own schedule: " + WordsText(job.Schedule).ToLowerInvariant()
                    + ". It can then run at the same time as the others. You can change that schedule with its Change... button.", "Backup order", null, "Take it out")) return;
                try { PcBackup.InstallTask(job); }
                catch (Exception e) { Tell("Couldn't schedule it on its own: " + e.Message, "Backup order"); return; }
                job.OwnSchedule = true;
                PcBackup.Save(all);
            }
            else
            {
                if (!Confirm("Take " + Orders.Label(it) + " out of the backup order?\n\nIts own schedule on the server is turned back on, so it runs even when this PC is off.",
                    "Backup order", null, "Take it out")) return;
                if (!string.IsNullOrEmpty(it.Timer) && !await BackupAdmin("backup-timer " + it.Timer + " on", "Backup order")) return;
            }
            var cur = Orders.For(o.Server) ?? o;
            cur.Items.RemoveAll(x => x.Kind == it.Kind && x.Name == it.Name);
            if (cur.Items.Count > 0) cur.Items[0].WaitMin = 0;
            currentOrder = cur;
            SaveOrder(cur);
            LoadBackups();
        }

        void EditOrderSchedule(BackupOrder o)
        {
            var picker = new SchedulePicker(false, o.Schedule);
            var box = new StackPanel();
            box.Children.Add(FormRow("Starts", picker.Panel, "This PC's clock. If the PC is off or asleep then, Windows starts it as soon as it's back."));
            string words = null;
            if (!FormDialog("Backup order start time", box, () => { var v = picker.Value; if (v.StartsWith("!")) return v.Substring(1); words = v; return null; })) return;
            o.Schedule = words;
            try { Orders.InstallTask(o); }
            catch (Exception e) { Tell("Couldn't update the schedule: " + e.Message, "Backup order"); }
            SaveOrder(o);
        }

        /// <summary>While the Backups tab is open, redraw the order card when the runner writes its status,
        /// and reload the tab when it moves on to another backup (so that one's card shows its progress).</summary>
        void StartOrderTimer()
        {
            if (orderTimer != null) return;
            orderTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            orderTimer.Tick += (s, e) =>
            {
                if (currentOrder == null || backupsPage == null || backupsPage.Visibility != Visibility.Visible || HoldRender()) return;
                DateTime at;
                try { at = System.IO.File.GetLastWriteTimeUtc(Orders.StatusFile(currentOrder.Server)); } catch (Exception) { return; }
                var st = Orders.Status(currentOrder.Server);
                bool waiting = st.Running && st.WaitUntil > 0;
                if (at == orderFileAt && !waiting) return;
                orderFileAt = at;
                RenderOrderCard();
                int idx = Orders.IsRunning(st) ? st.Index : -1;
                if (idx != orderIndexSeen)
                {
                    bool first = orderIndexSeen == -2;
                    orderIndexSeen = idx;
                    if (!first && !backupsLoading) LoadBackups();
                }
            };
            orderTimer.Start();
        }

        /// <summary>"#2 of 3 in the backup order, after Desktop".</summary>
        string OrderPlace(OrderItem it)
        {
            var o = currentOrder;
            int i = o == null ? -1 : o.Items.IndexOf(it);
            if (i < 0) return "In the backup order";
            string s = "#" + (i + 1) + " of " + o.Items.Count + " in the backup order";
            if (i > 0) s += ", after " + Orders.Label(o.Items[i - 1]) + (it.WaitMin > 0 ? " + " + WaitText(it.WaitMin) : "");
            else s += ", starts " + WordsText(o.Schedule).ToLowerInvariant();
            return s + (it.Skip ? " (skipped for now)" : "");
        }
    }
}
