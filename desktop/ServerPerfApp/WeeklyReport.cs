using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;

namespace ServerPerf
{
    /// <summary>
    /// Settings card for the weekly health report. The server's recorder posts
    /// it to the Discord alert webhook on the chosen day and time, so it comes
    /// whether or not this PC is on. Saved on the server in ~/serverperf/weekly.json.
    /// </summary>
    partial class MainWindow
    {
        CheckBox weeklyOn;
        readonly ComboBox weeklyDay = new ComboBox { Width = 120, Margin = new Thickness(0, 0, 8, 0) };
        readonly ComboBox weeklyTime = new ComboBox { Width = 100, Margin = new Thickness(0, 0, 8, 0) };
        readonly ComboBox weeklyZone = new ComboBox { Width = 170, Margin = new Thickness(0, 0, 8, 0) };
        readonly TextBlock weeklyStatus = Text("", 13, Theme.Dim);
        readonly TextBlock weeklyNext = Text("", 13, Theme.Dim);
        bool weeklyLoaded;

        static readonly string[] WeeklyDayIds = { "mon", "tue", "wed", "thu", "fri", "sat", "sun" };
        static readonly string[] WeeklyDayNames = { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" };

        Border BuildWeeklyCard()
        {
            StackPanel body;
            var card = TitledCard("Weekly health report", null, Theme.Green, out body,
                "A summary posted to the Discord alert channel once a week: disk growth, RAID and drive trends, "
                + "the hottest temperatures, alerts and updates waiting. Sent by the server. Saved on the server.");
            weeklyOn = Check("Send a weekly health report to Discord", true);
            body.Children.Add(weeklyOn);
            for (int i = 0; i < WeeklyDayIds.Length; i++)
                weeklyDay.Items.Add(new ComboBoxItem { Content = WeeklyDayNames[i], Tag = WeeklyDayIds[i] });
            FillWeeklyTimes();
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            row.Children.Add(Text("Every", 13, Theme.Dim));
            ((TextBlock)row.Children[0]).Margin = new Thickness(0, 0, 8, 0);
            ((TextBlock)row.Children[0]).VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(weeklyDay);
            var at = Text("at", 13, Theme.Dim);
            at.Margin = new Thickness(0, 0, 8, 0);
            at.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(at);
            row.Children.Add(weeklyTime);
            row.Children.Add(weeklyZone);
            body.Children.Add(row);
            weeklyNext.Margin = new Thickness(0, 6, 0, 0);
            body.Children.Add(weeklyNext);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            var save = new Button { Content = "Save to server", Tag = "on", Margin = new Thickness(0, 0, 8, 0) };
            save.Click += (s, e) => SaveWeekly(false);
            var now = new Button { Content = "Save and send one now", Margin = new Thickness(0, 0, 12, 0) };
            now.Click += (s, e) => SaveWeekly(true);
            buttons.Children.Add(save);
            buttons.Children.Add(now);
            buttons.Children.Add(weeklyStatus);
            weeklyStatus.TextWrapping = TextWrapping.Wrap;
            body.Children.Add(buttons);
            var hint = Text("Uses the webhook from \"Discord alerts\" above. If the server is off at report time, "
                + "the report goes out when it's back (up to 12 hours late), otherwise it waits for next week.", 12, Theme.Dim);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(hint);
            FlowPanel.SetWide(card, true);
            return card;
        }

        /// <summary>Half-hour steps, written in the chosen 12/24-hour style.</summary>
        void FillWeeklyTimes()
        {
            object keep = weeklyTime.SelectedItem is ComboBoxItem ? ((ComboBoxItem)weeklyTime.SelectedItem).Tag : null;
            weeklyTime.Items.Clear();
            for (int m = 0; m < 24 * 60; m += 30)
            {
                var dt = new DateTime(2000, 1, 1, m / 60, m % 60, 0);
                var item = new ComboBoxItem { Content = dt.ToString(Fmt.Tf("HH:mm"), CultureInfo.InvariantCulture), Tag = dt.ToString("HH:mm") };
                weeklyTime.Items.Add(item);
                if ((string)item.Tag == (string)keep) weeklyTime.SelectedItem = item;
            }
        }

        static void SelectTag(ComboBox box, string tag)
        {
            foreach (ComboBoxItem it in box.Items)
                if ((string)it.Tag == tag) { box.SelectedItem = it; return; }
        }

        static string SelectedTag(ComboBox box)
        {
            var it = box.SelectedItem as ComboBoxItem;
            return it == null ? null : (string)it.Tag;
        }

        async void LoadWeekly()
        {
            if (string.IsNullOrEmpty(server)) return;
            string srv = server;
            weeklyStatus.Text = "Loading from the server ...";
            Dictionary<string, object> cfg;
            try
            {
                cfg = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --weekly-config", Config.Python, Config.RemoteScript)));
            }
            catch (Exception e)
            {
                weeklyStatus.Text = "Could not load: " + e.Message + ". Update the server script (see README).";
                return;
            }
            if (srv != server) return;
            if (Json.Get(cfg, "zones") == null)
            {
                weeklyStatus.Text = "The server script is too old for weekly reports. Update it (see README).";
                return;
            }
            weeklyLoaded = true;
            ShowWeekly(cfg);
        }

        void ShowWeekly(Dictionary<string, object> cfg)
        {
            weeklyOn.IsChecked = !(Json.Get(cfg, "enabled") is bool) || (bool)Json.Get(cfg, "enabled");
            SelectTag(weeklyDay, Json.Str(cfg, "day") ?? "mon");
            FillWeeklyTimes();
            SelectTag(weeklyTime, Json.Str(cfg, "time") ?? "08:00");
            weeklyZone.Items.Clear();
            foreach (var z in Json.Arr(cfg, "zones"))
                weeklyZone.Items.Add(new ComboBoxItem { Content = Json.Str(z, "label"), Tag = Json.Str(z, "id") ?? "" });
            string tz = Json.Str(cfg, "tz") ?? "";
            SelectTag(weeklyZone, tz);
            if (weeklyZone.SelectedItem == null)
            {
                weeklyZone.Items.Add(new ComboBoxItem { Content = tz, Tag = tz });
                SelectTag(weeklyZone, tz);
            }
            bool hook = Json.Get(cfg, "webhook_set") is bool && (bool)Json.Get(cfg, "webhook_set");
            bool on = weeklyOn.IsChecked == true;
            var next = Json.Num(cfg, "next");
            if (!hook) weeklyNext.Text = "No Discord webhook saved yet: set one in \"Discord alerts\" above.";
            else if (!on) weeklyNext.Text = "Weekly report is off.";
            else if (next != null)
                weeklyNext.Text = "Next report: " + new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(next.Value)
                    .ToLocalTime().ToString(Fmt.Tf("dddd MMM d, HH:mm")) + " (this PC's time).";
            else weeklyNext.Text = "";
            weeklyStatus.Text = "";
            if (Json.Get(cfg, "zoneinfo") is bool && !(bool)Json.Get(cfg, "zoneinfo"))
                weeklyStatus.Text = "This server's Python can't use time zones, so the server's own clock is used.";
        }

        async void SaveWeekly(bool sendNow)
        {
            if (string.IsNullOrEmpty(server) || !weeklyLoaded) return;
            string srv = server;
            var data = new Dictionary<string, object>
            {
                { "enabled", weeklyOn.IsChecked == true },
                { "day", SelectedTag(weeklyDay) ?? "mon" },
                { "time", SelectedTag(weeklyTime) ?? "08:00" },
                { "tz", SelectedTag(weeklyZone) ?? "" },
            };
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(data)));
            weeklyStatus.Text = "Saving ...";
            Dictionary<string, object> cfg;
            try
            {
                cfg = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --set-weekly-config {2}", Config.Python, Config.RemoteScript, b64)));
            }
            catch (Exception e)
            {
                weeklyStatus.Text = "Could not save: " + e.Message;
                return;
            }
            if (Json.Get(cfg, "zones") == null)
            {
                weeklyStatus.Text = Json.Str(cfg, "error") ?? "Could not save.";
                return;
            }
            if (srv == server) ShowWeekly(cfg);
            string saved = "Saved at " + DateTime.Now.ToString(Fmt.Tf("HH:mm")) + ".";
            if (!sendNow) { weeklyStatus.Text = saved; return; }
            weeklyStatus.Text = saved + " Building and sending the report ...";
            Dictionary<string, object> r;
            try
            {
                r = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --weekly-send", Config.Python, Config.RemoteScript)));
            }
            catch (Exception e)
            {
                weeklyStatus.Text = saved + " Sending failed: " + e.Message;
                return;
            }
            bool ok = Json.Get(r, "ok") is bool && (bool)Json.Get(r, "ok");
            weeklyStatus.Text = saved + " " + (ok ? "Report sent: check Discord." : "Sending failed: " + Json.Str(r, "message"));
        }
    }
}
