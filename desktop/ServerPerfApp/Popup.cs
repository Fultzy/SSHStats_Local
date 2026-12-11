using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;

namespace ServerPerf
{
    /// <summary>
    /// A pop-up window with the same dark title bar and thin border as the main window.
    /// Set Content as usual; it is placed inside the frame. WindowChrome keeps Windows'
    /// own dragging, resizing, snapping and shadow.
    /// </summary>
    class DarkWindow : Window
    {
        const double BarHeight = 36;
        readonly Border frame;
        readonly ContentControl body = new ContentControl { Focusable = false };
        readonly TextBlock titleText;
        readonly Button maxButton;
        bool wrapping;

        public DarkWindow(string title, bool resizable = true)
        {
            Title = title;
            Background = Theme.Back;
            Foreground = Theme.Text;
            ShowInTaskbar = false;
            ResizeMode = resizable ? ResizeMode.CanResize : ResizeMode.NoResize;
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = BarHeight,
                ResizeBorderThickness = new Thickness(resizable ? 6 : 0),
                GlassFrameThickness = new Thickness(0, 0, 0, 1),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false,
            });

            var bar = new DockPanel { Height = BarHeight, Background = new LinearGradientBrush(
                Color.FromRgb(0x11, 0x13, 0x17), Color.FromRgb(0x14, 0x16, 0x1a), 90) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            if (resizable)
            {
                maxButton = Caption("", "Maximize", () => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
                buttons.Children.Add(maxButton);
            }
            var close = Caption("", "Close", Close);
            close.Tag = "close";
            buttons.Children.Add(close);
            DockPanel.SetDock(buttons, Dock.Right);
            bar.Children.Add(buttons);
            var logo = new System.Windows.Shapes.Rectangle { Width = 3, Height = 14, RadiusX = 1, RadiusY = 1, Fill = Theme.B(Theme.Accent),
                Margin = new Thickness(14, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            bar.Children.Add(logo);
            titleText = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Theme.Title,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            TextOptions.SetTextFormattingMode(titleText, TextFormattingMode.Display);
            bar.Children.Add(titleText);

            var dock = new DockPanel();
            DockPanel.SetDock(bar, Dock.Top);
            dock.Children.Add(bar);
            dock.Children.Add(body);
            frame = new Border { BorderThickness = new Thickness(1), Child = dock, Background = Theme.Back };
            wrapping = true;
            Content = frame;
            wrapping = false;

            Activated += (s, e) => UpdateFrame();
            Deactivated += (s, e) => UpdateFrame();
            StateChanged += (s, e) => UpdateFrame();
            KeyDown += (s, e) => { if (e.Key == Key.Escape) Close(); };
            UpdateFrame();
        }

        /// <summary>Anything set as Content goes inside the frame, under the title bar.</summary>
        protected override void OnContentChanged(object oldContent, object newContent)
        {
            if (wrapping || newContent == frame) { base.OnContentChanged(oldContent, newContent); return; }
            wrapping = true;
            body.Content = newContent;
            Content = frame;
            wrapping = false;
        }

        Button Caption(string glyph, string tip, Action click)
        {
            var b = new Button { Content = glyph, ToolTip = tip, Height = BarHeight };
            b.SetResourceReference(StyleProperty, "CaptionButton");
            WindowChrome.SetIsHitTestVisibleInChrome(b, true);
            b.Click += (s, e) => click();
            return b;
        }

        void UpdateFrame()
        {
            bool max = WindowState == WindowState.Maximized;
            frame.Padding = max ? new Thickness(7) : new Thickness(0);
            frame.BorderThickness = max ? new Thickness(0) : new Thickness(1);
            var c = Theme.Accent;
            frame.BorderBrush = IsActive ? Theme.B(Color.FromArgb(0x90, c.R, c.G, c.B)) : Theme.B(Color.FromRgb(0x2a, 0x2e, 0x36));
            if (maxButton != null)
            {
                maxButton.Content = max ? "" : "";
                maxButton.ToolTip = max ? "Restore" : "Maximize";
            }
        }

        // ------------------------------------------------------------ dialogs

        /// <summary>A dark message box. Returns the index of the button pressed, or -1 if closed.
        /// The first button is the default (Enter); the last is Cancel (Escape) when there are two or more.</summary>
        public static int Ask(Window owner, string text, string title, params string[] buttons)
        {
            return Ask(owner, text, title, false, buttons);
        }

        /// <summary>As Ask; with danger the first button is red (for deleting or cutting power).</summary>
        public static int Ask(Window owner, string text, string title, bool danger, params string[] buttons)
        {
            if (buttons == null || buttons.Length == 0) buttons = new[] { "OK" };
            var dlg = new DarkWindow(title, false) { Width = 460, SizeToContent = SizeToContent.Height, MaxHeight = 700 };
            if (owner != null && owner.IsVisible) { dlg.Owner = owner; dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            int result = -1;
            var sp = new StackPanel { Margin = new Thickness(20, 14, 20, 18) };
            var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13.5, Foreground = Theme.Text, LineHeight = 20 };
            sp.Children.Add(new ScrollViewer { Content = t, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 520 });
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
            for (int i = 0; i < buttons.Length; i++)
            {
                int k = i;
                var b = new Button { Content = buttons[i], MinWidth = 86, Padding = new Thickness(12, 4, 12, 5), Margin = new Thickness(8, 0, 0, 0),
                    IsDefault = i == 0, IsCancel = buttons.Length > 1 && i == buttons.Length - 1 };
                if (i == 0) b.Tag = danger ? "danger" : "on";
                b.Click += (s, e) => { result = k; dlg.Close(); };
                row.Children.Add(b);
            }
            sp.Children.Add(row);
            dlg.Content = sp;
            dlg.ShowDialog();
            return result;
        }

        /// <summary>A dark one-line question. Returns the text, or null if cancelled.</summary>
        public static string Input(Window owner, string text, string title, string initial, string ok)
        {
            var dlg = new DarkWindow(title, false) { Width = 460, SizeToContent = SizeToContent.Height };
            if (owner != null && owner.IsVisible) { dlg.Owner = owner; dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            string result = null;
            var sp = new StackPanel { Margin = new Thickness(20, 14, 20, 18) };
            sp.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13.5, Foreground = Theme.Text, LineHeight = 20 });
            var box = new TextBox { Text = initial ?? "", Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(4) };
            sp.Children.Add(box);
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
            var go = new Button { Content = ok, MinWidth = 86, Padding = new Thickness(12, 4, 12, 5), IsDefault = true, Tag = ok == "Delete" ? "danger" : "on" };
            var no = new Button { Content = "Cancel", MinWidth = 86, Padding = new Thickness(12, 4, 12, 5), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
            go.Click += (s, e) => { result = box.Text; dlg.Close(); };
            no.Click += (s, e) => dlg.Close();
            row.Children.Add(go);
            row.Children.Add(no);
            sp.Children.Add(row);
            dlg.Content = sp;
            dlg.Loaded += (s, e) => { box.Focus(); box.SelectAll(); };
            dlg.ShowDialog();
            return result;
        }

        /// <summary>A dark password question. Returns the password, or null if cancelled. Nothing is kept.</summary>
        public static string Password(Window owner, string text, string title, string ok)
        {
            var dlg = new DarkWindow(title, false) { Width = 460, SizeToContent = SizeToContent.Height };
            if (owner != null && owner.IsVisible) { dlg.Owner = owner; dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
            else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            string result = null;
            var sp = new StackPanel { Margin = new Thickness(20, 14, 20, 18) };
            sp.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13.5, Foreground = Theme.Text, LineHeight = 20 });
            var box = new PasswordBox { Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(4), Background = Theme.ChartBack,
                Foreground = Theme.Text, BorderBrush = Theme.CardEdge, CaretBrush = Theme.Text };
            sp.Children.Add(box);
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
            var go = new Button { Content = ok, MinWidth = 86, Padding = new Thickness(12, 4, 12, 5), IsDefault = true, Tag = "on" };
            var no = new Button { Content = "Cancel", MinWidth = 86, Padding = new Thickness(12, 4, 12, 5), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
            go.Click += (s, e) => { result = box.Password; dlg.Close(); };
            no.Click += (s, e) => dlg.Close();
            row.Children.Add(go);
            row.Children.Add(no);
            sp.Children.Add(row);
            dlg.Content = sp;
            dlg.Loaded += (s, e) => box.Focus();
            dlg.ShowDialog();
            box.Clear();
            return result;
        }

        public static void Tell(Window owner, string text, string title)
        {
            Ask(owner, text, title, "OK");
        }
    }

    partial class MainWindow
    {
        /// <summary>A plain dark pop-up owned by the main window, for logs, lists and progress.</summary>
        Window ToolWindow(string title, double w, double h)
        {
            return new DarkWindow(title)
            {
                Width = w, Height = h, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = FontFamily,
            };
        }

        /// <summary>Ask before doing something. The OK button says what happens (yes, or the title).</summary>
        bool Confirm(string question, string action, Window owner = null, string yes = null)
        {
            string y = yes ?? action;
            bool danger = new[] { "Delete", "Force", "Stop", "Shut down", "Restore", "Trim", "Remove", "Clean" }.Any(w => y.StartsWith(w));
            return DarkWindow.Ask(owner ?? this, question, "ServerPerf - " + action, danger, y, "Cancel") == 0;
        }

        void Tell(string text, string title, Window owner = null)
        {
            DarkWindow.Tell(owner ?? this, text, "ServerPerf - " + title);
        }
    }
}
