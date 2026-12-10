using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Shell;

namespace ServerPerf
{
    /// <summary>
    /// The window's own title bar and border: a thin color stripe on top that
    /// follows the server's state, the logo and name, the page switcher in the
    /// middle, and minimize / maximize / close on the right. WindowChrome keeps
    /// Windows' own dragging, resizing, snapping and shadow.
    /// </summary>
    partial class MainWindow
    {
        Border frame;
        Rectangle stripe;
        Button maxButton;
        readonly TextBlock titleHost = new TextBlock { FontSize = 13, Foreground = Theme.Dim, VerticalAlignment = VerticalAlignment.Center };
        readonly Rectangle[] logoBars = new Rectangle[3];
        Color stateColor = Theme.Accent;
        HeaderBar headerBar;
        FrameworkElement crumbs, navSeg;
        TextBlock brandText;

        const double BarHeight = 44;

        UIElement WrapInChrome(UIElement content, TabStrip nav)
        {
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = BarHeight,
                ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = new Thickness(0, 0, 0, 1),   // keeps the drop shadow
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false,
            });

            var dock = new DockPanel();

            stripe = new Rectangle { Height = 2 };
            DockPanel.SetDock(stripe, Dock.Top);
            dock.Children.Add(stripe);

            var bar = new HeaderBar { Height = BarHeight, Tabs = nav, Background = new LinearGradientBrush(
                Color.FromRgb(0x11, 0x13, 0x17), Color.FromRgb(0x14, 0x16, 0x1a), 90) };

            // Left: logo, app name, server. HeaderBar drops the name and trims
            // the server when the window gets narrow.
            var logoArt = new Canvas { Width = 16, Height = 14, VerticalAlignment = VerticalAlignment.Center };
            double[] hs = { 6, 10, 14 };
            for (int i = 0; i < 3; i++)
            {
                logoBars[i] = new Rectangle { Width = 4, Height = hs[i], RadiusX = 1, RadiusY = 1 };
                Canvas.SetLeft(logoBars[i], i * 6);
                Canvas.SetTop(logoBars[i], 14 - hs[i]);
                logoArt.Children.Add(logoBars[i]);
            }
            // Logo and name are the way Home (the card per server). The padding makes them easy to hit.
            var logo = new Border { Background = Brushes.Transparent, Padding = new Thickness(16, 0, 10, 0), Child = logoArt };
            brandText = new TextBlock
            {
                Text = "SERVERPERF", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = Theme.Title,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 0, 0),
            };
            TextOptions.SetTextFormattingMode(brandText, TextFormattingMode.Display);
            var brand = new Border { Background = Brushes.Transparent, Child = brandText };
            foreach (var el in new FrameworkElement[] { logo, brand })
            {
                WindowChrome.SetIsHitTestVisibleInChrome(el, true);
                el.Cursor = Cursors.Hand;
                el.ToolTip = "Home: all servers";
                el.MouseEnter += (s, e) => brandText.Foreground = Theme.Text;
                el.MouseLeave += (s, e) => brandText.Foreground = onHome ? Theme.Text : Theme.Title;
                el.MouseLeftButtonUp += (s, e) => ShowPage(-1);
            }
            var left = new DockPanel { VerticalAlignment = VerticalAlignment.Center, LastChildFill = true };
            var term = new Button
            {
                Content = new TextBlock { Text = ">_", FontFamily = new FontFamily("Consolas"), FontSize = 13, FontWeight = FontWeights.Bold, Foreground = Theme.Title },
                BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(8, 3, 8, 4), Margin = new Thickness(2, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, ToolTip = "Open an SSH terminal to the server",
            };
            WindowChrome.SetIsHitTestVisibleInChrome(term, true);
            term.Click += (s, e) => OpenServerTerminal();
            // terminal button docks right so the server name is what gets trimmed
            DockPanel.SetDock(term, Dock.Right);
            left.Children.Add(term);
            titleHost.Margin = new Thickness(0, 1, 0, 0);
            titleHost.TextTrimming = TextTrimming.CharacterEllipsis;
            // A path: SERVERPERF > server. The server part keeps its menu.
            var chevron = new TextBlock
            {
                Text = "\u203A", FontSize = 18, Foreground = Theme.Dim, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, -2, 0, 0),
            };
            DockPanel.SetDock(chevron, Dock.Left);
            left.Children.Add(chevron);
            var serverBtn = BuildServerButton();
            serverBtn.HorizontalContentAlignment = HorizontalAlignment.Left;
            left.Children.Add(serverBtn);
            crumbs = left;
            TextOptions.SetTextFormattingMode(left, TextFormattingMode.Display);

            // Middle: page tabs as a segmented switch (folds into a menu when narrow)
            var seg = new Border
            {
                Background = Theme.B(Color.FromRgb(0x1b, 0x1e, 0x24)), BorderBrush = Theme.CardEdge, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(3), VerticalAlignment = VerticalAlignment.Center, Child = nav,
            };
            WindowChrome.SetIsHitTestVisibleInChrome(seg, true);
            navSeg = seg;

            // Right: window buttons
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
            var min = CaptionButton("\uE921", "Minimize", () => WindowState = WindowState.Minimized);
            maxButton = CaptionButton("\uE922", "Maximize", ToggleMaximize);
            var close = CaptionButton("\uE8BB", "Close to tray", Close);
            close.Tag = "close";
            // The Update button only shows when GitHub has something newer (SelfUpdate.cs).
            buttons.Children.Add(BuildUpdateButton());
            buttons.Children.Add(min);
            buttons.Children.Add(maxButton);
            buttons.Children.Add(close);

            bar.Logo = logo; bar.Brand = brand; bar.Server = left; bar.Nav = seg; bar.Buttons = buttons;
            bar.Init();
            headerBar = bar;

            DockPanel.SetDock(bar, Dock.Top);
            dock.Children.Add(bar);
            dock.Children.Add(content);

            frame = new Border { BorderThickness = new Thickness(1), Child = dock, Background = Theme.Back };
            Activated += (s, e) => UpdateFrame();
            Deactivated += (s, e) => UpdateFrame();
            StateChanged += (s, e) => UpdateFrame();
            SetChromeState("lost");
            return frame;
        }

        /// <summary>On Home the title bar shows only the logo and name: no server path, no page tabs.</summary>
        void SetHomeChrome(bool home)
        {
            if (crumbs == null) return;
            crumbs.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
            navSeg.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
            brandText.Foreground = home ? Theme.Text : Theme.Title;
            headerBar.InvalidateMeasure();
        }

        Button CaptionButton(string glyph, string tip, Action click)
        {
            var b = new Button { Content = glyph, ToolTip = tip };
            b.SetResourceReference(StyleProperty, "CaptionButton");
            WindowChrome.SetIsHitTestVisibleInChrome(b, true);
            b.Click += (s, e) => click();
            return b;
        }

        void ToggleMaximize()
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        /// <summary>Let the page header drag the window too (double-click maximizes).</summary>
        void MakeDraggable(FrameworkElement header)
        {
            header.MouseLeftButtonDown += (s, e) =>
            {
                if (e.OriginalSource is Button) return;
                if (e.ClickCount == 2) { ToggleMaximize(); return; }
                try { DragMove(); } catch (InvalidOperationException) { }
            };
        }

        void UpdateFrame()
        {
            bool max = WindowState == WindowState.Maximized;
            // A maximized WindowChrome window hangs over the screen edge by the
            // resize border; pad it back in.
            frame.Padding = max ? MaximizedInset() : new Thickness(0);
            frame.BorderThickness = max ? new Thickness(0) : new Thickness(1);
            var c = stateColor;
            frame.BorderBrush = IsActive
                ? Theme.B(Color.FromArgb(0x90, c.R, c.G, c.B))
                : Theme.B(Color.FromRgb(0x2a, 0x2e, 0x36));
            stripe.Opacity = IsActive ? 1 : 0.45;
            if (maxButton != null)
            {
                maxButton.Content = max ? "" : "";
                maxButton.ToolTip = max ? "Restore" : "Maximize";
            }
        }

        /// <summary>Stripe, logo and border color for: ok, warn, crit, lost.</summary>
        void SetChromeState(string state)
        {
            Color a, b;
            switch (state)
            {
                case "crit": a = Theme.Red; b = Theme.Pink; break;
                case "warn": a = Theme.Yellow; b = Theme.Orange; break;
                case "lost": a = Color.FromRgb(0x6b, 0x73, 0x7e); b = Color.FromRgb(0x3a, 0x40, 0x4a); break;
                default: a = Theme.Accent; b = Theme.Purple; break;
            }
            stateColor = a;
            if (stripe == null) return;
            stripe.Fill = new LinearGradientBrush(new GradientStopCollection
            {
                new GradientStop(a, 0), new GradientStop(b, 0.6), new GradientStop(Color.FromArgb(0, b.R, b.G, b.B), 1),
            }, 0);
            for (int i = 0; i < 3; i++)
            {
                double t = i / 2.0;
                logoBars[i].Fill = Theme.B(Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t)));
            }
            UpdateFrame();
        }

        Thickness MaximizedInset()
        {
            try
            {
                int px = GetSystemMetrics(SM_CXFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER);
                double scale = 1;
                var src = PresentationSource.FromVisual(this);
                if (src != null && src.CompositionTarget != null) scale = src.CompositionTarget.TransformToDevice.M11;
                double d = px / scale;
                return new Thickness(d);
            }
            catch (Exception) { return new Thickness(7); }
        }

        const int SM_CXFRAME = 32, SM_CXPADDEDBORDER = 92;
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    }
}
