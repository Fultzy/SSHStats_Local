using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>
    /// The page switcher. Shows as many tabs as fit in the width it gets and
    /// moves the rest into a "more" button with a drop-down menu. The selected
    /// tab (Tag == "on") always stays visible.
    /// </summary>
    class TabStrip : Panel
    {
        readonly List<Button> tabs = new List<Button>();
        readonly Button more;
        readonly HashSet<Button> shown = new HashSet<Button>();
        bool moreShown;

        public TabStrip()
        {
            more = new Button
            {
                Content = "•••", FontSize = 11, Padding = new Thickness(12, 4, 12, 5),
                BorderThickness = new Thickness(0), Background = Brushes.Transparent, ToolTip = "More pages",
            };
            more.Click += (s, e) => ShowMenu();
            InternalChildren.Add(more);
        }

        public void AddTab(Button b)
        {
            tabs.Add(b);
            InternalChildren.Insert(InternalChildren.Count - 1, b);
        }

        /// <summary>Smallest width that still shows the selected tab and the more button.</summary>
        public double MinimumWidth { get; private set; }

        static bool IsOn(Button b) { return (b.Tag as string) == "on"; }

        protected override Size MeasureOverride(Size available)
        {
            var inf = new Size(double.PositiveInfinity, double.PositiveInfinity);
            double total = 0, height = 0, widest = 0;
            foreach (var t in tabs)
            {
                t.Measure(inf);
                total += t.DesiredSize.Width;
                widest = Math.Max(widest, t.DesiredSize.Width);
                height = Math.Max(height, t.DesiredSize.Height);
            }
            more.Measure(inf);
            double moreW = more.DesiredSize.Width;
            MinimumWidth = widest + moreW;

            shown.Clear();
            if (total <= available.Width)
            {
                foreach (var t in tabs) shown.Add(t);
                moreShown = false;
                return new Size(total, height);
            }

            moreShown = true;
            double budget = available.Width - moreW;
            var pick = new List<Button>();
            double used = 0;
            foreach (var t in tabs)
            {
                if (used + t.DesiredSize.Width > budget) break;
                pick.Add(t);
                used += t.DesiredSize.Width;
            }
            var sel = tabs.Find(IsOn);
            if (sel != null && !pick.Contains(sel))
            {
                while (pick.Count > 0 && used + sel.DesiredSize.Width > budget)
                {
                    used -= pick[pick.Count - 1].DesiredSize.Width;
                    pick.RemoveAt(pick.Count - 1);
                }
                // keep page order
                int at = 0;
                while (at < pick.Count && tabs.IndexOf(pick[at]) < tabs.IndexOf(sel)) at++;
                pick.Insert(at, sel);
                used += sel.DesiredSize.Width;
            }
            foreach (var t in pick) shown.Add(t);
            return new Size(used + moreW, height);
        }

        protected override Size ArrangeOverride(Size final)
        {
            double x = 0;
            foreach (var t in tabs)
            {
                if (shown.Contains(t))
                {
                    t.Arrange(new Rect(x, 0, t.DesiredSize.Width, final.Height));
                    x += t.DesiredSize.Width;
                }
                else t.Arrange(new Rect(0, 0, 0, 0));
            }
            if (moreShown) more.Arrange(new Rect(x, 0, more.DesiredSize.Width, final.Height));
            else more.Arrange(new Rect(0, 0, 0, 0));
            return final;
        }

        void ShowMenu()
        {
            var menu = new ContextMenu
            {
                Background = Theme.B(Color.FromRgb(0x26, 0x2a, 0x31)), Foreground = Theme.Text, BorderBrush = Theme.CardEdge,
                PlacementTarget = more, Placement = PlacementMode.Bottom,
            };
            foreach (var t in tabs)
            {
                if (shown.Contains(t) || t.Visibility != Visibility.Visible) continue;   // hidden: not on this server
                var tab = t;
                var mi = new MenuItem { Header = t.Content, Foreground = Theme.Text };
                mi.Click += (s, e) => tab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, tab));
                menu.Items.Add(mi);
            }
            menu.IsOpen = true;
        }
    }

    /// <summary>
    /// The title bar row: logo, brand and server on the left, the tab strip in
    /// the middle (centered on the window when there is room), window buttons
    /// on the right. Nothing ever overlaps: as the window narrows the tab strip
    /// folds tabs into its "more" menu, then the brand text goes, then the
    /// server name is trimmed. The window buttons always stay fully visible.
    /// </summary>
    class HeaderBar : Panel
    {
        public FrameworkElement Logo, Brand, Server, Nav, Buttons;
        public TabStrip Tabs;
        const double Gap = 12;
        bool brandShown = true;
        double serverW, navX;

        public void Init()
        {
            foreach (var e in new[] { Logo, Brand, Server, Nav, Buttons }) InternalChildren.Add(e);
        }

        protected override Size MeasureOverride(Size available)
        {
            var inf = new Size(double.PositiveInfinity, double.PositiveInfinity);
            foreach (var e in new[] { Logo, Brand, Server, Nav, Buttons }) e.Measure(inf);
            double lg = Logo.DesiredSize.Width, b = Brand.DesiredSize.Width, s = Server.DesiredSize.Width, bw = Buttons.DesiredSize.Width;
            double W = double.IsInfinity(available.Width) ? lg + b + s + Nav.DesiredSize.Width + bw + 2 * Gap : available.Width;

            // On Home the server path and the tabs are hidden (collapsed, so they measure 0 wide).
            bool navOn = Nav.Visibility == Visibility.Visible;
            double chrome = navOn ? Nav.DesiredSize.Width - Tabs.DesiredSize.Width : 0;   // segment border + padding
            double navMin = navOn ? Tabs.MinimumWidth + chrome : 0;
            double leftRoom = Math.Max(0, W - bw - navMin - 2 * Gap - lg);

            brandShown = b + s <= leftRoom;
            serverW = Math.Max(0, Math.Min(s, leftRoom - (brandShown ? b : 0)));
            Server.Measure(new Size(serverW, double.PositiveInfinity));
            serverW = Math.Min(serverW, Server.DesiredSize.Width);
            double leftUsed = lg + (brandShown ? b : 0) + serverW;

            double navRoom = Math.Max(0, W - leftUsed - bw - 2 * Gap);
            Nav.Measure(new Size(navRoom, double.PositiveInfinity));
            double nw = Nav.DesiredSize.Width;
            // centered on the window unless that would touch either side
            double lo = leftUsed + Gap, hi = W - bw - Gap - nw;
            navX = Math.Max(lo, Math.Min((W - nw) / 2, hi));

            double h = Math.Max(Math.Max(Server.DesiredSize.Height, Nav.DesiredSize.Height), Buttons.DesiredSize.Height);
            return new Size(W, double.IsInfinity(available.Height) ? h : Math.Max(h, available.Height));
        }

        protected override Size ArrangeOverride(Size final)
        {
            double h = final.Height;
            Logo.Arrange(new Rect(0, 0, Logo.DesiredSize.Width, h));
            double x = Logo.DesiredSize.Width;
            if (brandShown) { Brand.Arrange(new Rect(x, 0, Brand.DesiredSize.Width, h)); x += Brand.DesiredSize.Width; }
            else Brand.Arrange(new Rect(0, 0, 0, 0));
            Server.Arrange(new Rect(x, 0, serverW, h));
            Nav.Arrange(new Rect(navX, 0, Nav.DesiredSize.Width, h));
            double bw = Buttons.DesiredSize.Width;
            Buttons.Arrange(new Rect(Math.Max(0, final.Width - bw), 0, bw, h));
            return final;
        }
    }
}
