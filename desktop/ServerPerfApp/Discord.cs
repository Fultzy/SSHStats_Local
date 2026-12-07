using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ServerPerf
{
    /// <summary>
    /// Discord alerts. The server's recorder sends alerts to a Discord webhook
    /// itself (so they arrive when this PC is off); this file is the Settings
    /// card for that, plus the one alert only the PC can send: "the server
    /// can't be reached".
    /// </summary>
    partial class MainWindow
    {
        readonly TextBox discordHook = new TextBox { Margin = new Thickness(0, 4, 0, 8) };
        readonly StackPanel discordChecks = new StackPanel();
        readonly TextBlock discordStatus = Text("", 13, Theme.Dim);
        readonly Dictionary<string, CheckBox> discordCats = new Dictionary<string, CheckBox>();
        CheckBox discordCleared, discordMention;
        bool discordLoaded;

        Border BuildDiscordCard()
        {
            StackPanel body;
            var card = TitledCard("Discord alerts", null, Theme.Green, out body,
                "Sent by the server itself, so they reach your phone even when this PC is off. Saved on the server.");
            body.Children.Add(Text("Webhook address (Discord channel > Edit channel > Integrations > Webhooks > Copy webhook URL)", 12, Theme.Dim));
            body.Children.Add(discordHook);
            body.Children.Add(Text("SEND THESE TO DISCORD", 11, Theme.Dim, FontWeights.SemiBold));
            body.Children.Add(discordChecks);
            discordCleared = Check("Also send a message when an alert clears", true);
            discordMention = Check("Mention @everyone on critical alerts (louder phone notification)", false);
            body.Children.Add(discordCleared);
            body.Children.Add(discordMention);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            var save = new Button { Content = "Save to server", Tag = "on", Margin = new Thickness(0, 0, 8, 0) };
            save.Click += (s, e) => SaveDiscord(false);
            var test = new Button { Content = "Save and send a test", Margin = new Thickness(0, 0, 12, 0) };
            test.Click += (s, e) => SaveDiscord(true);
            buttons.Children.Add(save);
            buttons.Children.Add(test);
            buttons.Children.Add(discordStatus);
            discordStatus.TextWrapping = TextWrapping.Wrap;
            body.Children.Add(buttons);
            var hint = Text("\"Server offline\" is sent by the server when it shuts down or restarts and when it's back, and by this PC "
                + "(while ServerPerf runs) if the server can't be reached for 5 minutes.", 12, Theme.Dim);
            hint.TextWrapping = TextWrapping.Wrap;
            hint.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(hint);
            FlowPanel.SetWide(card, true);
            return card;
        }

        async void LoadDiscord()
        {
            if (string.IsNullOrEmpty(server)) return;
            string srv = server;
            discordStatus.Text = "Loading from the server ...";
            Dictionary<string, object> cfg;
            try
            {
                cfg = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --discord-config", Config.Python, Config.RemoteScript)));
            }
            catch (Exception e)
            {
                discordStatus.Text = "Could not load: " + e.Message + ". Update the server script (see README).";
                return;
            }
            if (srv != server) return;
            if (Json.Get(cfg, "labels") == null)
            {
                discordStatus.Text = "The server script is too old for Discord alerts. Update it (see README).";
                return;
            }
            discordLoaded = true;
            ShowDiscord(cfg);
            RememberDiscord(srv, cfg);
        }

        void ShowDiscord(Dictionary<string, object> cfg)
        {
            discordHook.Text = Json.Str(cfg, "webhook") ?? "";
            discordChecks.Children.Clear();
            discordCats.Clear();
            var cats = Json.Obj(cfg, "categories");
            foreach (var l in Json.Arr(cfg, "labels"))
            {
                string id = Json.Str(l, "id");
                var cb = Check(Json.Str(l, "label"), Json.Get(cats, id) is bool && (bool)Json.Get(cats, id));
                discordCats[id] = cb;
                discordChecks.Children.Add(cb);
            }
            discordCleared.IsChecked = !(Json.Get(cfg, "cleared") is bool) || (bool)Json.Get(cfg, "cleared");
            discordMention.IsChecked = Json.Get(cfg, "mention_crit") is bool && (bool)Json.Get(cfg, "mention_crit");
            discordStatus.Text = string.IsNullOrEmpty(discordHook.Text) ? "No webhook yet: paste one above and save." : "";
        }

        async void SaveDiscord(bool test)
        {
            if (string.IsNullOrEmpty(server) || !discordLoaded) return;
            string srv = server;
            var cats = discordCats.ToDictionary(kv => kv.Key, kv => (object)(kv.Value.IsChecked == true));
            var data = new Dictionary<string, object>
            {
                { "webhook", (discordHook.Text ?? "").Trim() },
                { "categories", cats },
                { "cleared", discordCleared.IsChecked == true },
                { "mention_crit", discordMention.IsChecked == true },
            };
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(data)));
            discordStatus.Text = "Saving ...";
            Dictionary<string, object> cfg;
            try
            {
                cfg = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --set-discord-config {2}", Config.Python, Config.RemoteScript, b64)));
            }
            catch (Exception e)
            {
                discordStatus.Text = "Could not save: " + e.Message;
                return;
            }
            if (Json.Get(cfg, "labels") == null)
            {
                discordStatus.Text = Json.Str(cfg, "error") ?? "Could not save.";
                return;
            }
            RememberDiscord(srv, cfg);
            if (srv == server) ShowDiscord(cfg);
            string saved = "Saved at " + DateTime.Now.ToString(Fmt.Tf("HH:mm")) + ".";
            if (!test) { discordStatus.Text = saved; return; }
            discordStatus.Text = saved + " Sending a test ...";
            Dictionary<string, object> r;
            try
            {
                r = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --discord-test", Config.Python, Config.RemoteScript)));
            }
            catch (Exception e)
            {
                discordStatus.Text = saved + " Test failed: " + e.Message;
                return;
            }
            bool ok = Json.Get(r, "ok") is bool && (bool)Json.Get(r, "ok");
            discordStatus.Text = saved + " " + (ok ? "Test sent from the server: check Discord." : "Test failed: " + Json.Str(r, "message"));
        }

        // ------------------------------------------------------------ "can't reach the server", from this PC
        class Reach
        {
            public string Host;
            public string Webhook;       // null: not loaded yet; "": none, or offline alerts off
            public bool Asked;
            public DateTime LastSeen = DateTime.Now;
            public bool Posted;          // the "can't reach" message went out
        }
        readonly Dictionary<string, Reach> reach = new Dictionary<string, Reach>();
        DispatcherTimer reachTimer;
        DateTime reachTick = DateTime.Now;
        const int ReachMinutes = 5;

        Reach ReachFor(string srv)
        {
            Reach r;
            if (!reach.TryGetValue(srv, out r)) reach[srv] = r = new Reach { Host = srv };
            if (reachTimer == null)
            {
                reachTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
                reachTimer.Tick += (s, e) => CheckReach();
                reachTimer.Start();
            }
            return r;
        }

        void RememberDiscord(string srv, Dictionary<string, object> cfg)
        {
            var r = ReachFor(srv);
            r.Asked = true;
            var cats = Json.Obj(cfg, "categories");
            bool offline = Json.Get(cats, "offline") is bool && (bool)Json.Get(cats, "offline");
            r.Webhook = offline ? (Json.Str(cfg, "webhook") ?? "") : "";
            if (!string.IsNullOrEmpty(Json.Str(cfg, "host"))) r.Host = Json.Str(cfg, "host");
        }

        /// <summary>Called on every reading from a server (shown or watched in the background).</summary>
        async void ServerSeen(string srv, string host)
        {
            var r = ReachFor(srv);
            if (!string.IsNullOrEmpty(host)) r.Host = host;
            var was = r.LastSeen;
            r.LastSeen = DateTime.Now;
            if (r.Posted)
            {
                r.Posted = false;
                Post(r, string.Format("\U0001F7E2 **{0}** can be reached again from {1} (it was out of reach for about {2}).",
                    r.Host, Environment.MachineName, Ago(DateTime.Now - was)));
            }
            if (r.Asked) return;
            r.Asked = true;
            try
            {
                var cfg = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --discord-config", Config.Python, Config.RemoteScript)));
                if (Json.Get(cfg, "labels") != null) RememberDiscord(srv, cfg);
            }
            catch (Exception) { r.Asked = false; }   // try again on a later reading
        }

        void CheckReach()
        {
            var now = DateTime.Now;
            bool slept = (now - reachTick).TotalSeconds > 120;   // this PC was asleep: nothing was watched
            reachTick = now;
            var servers = Config.Servers;
            foreach (var kv in reach.ToList())
            {
                var r = kv.Value;
                if (!servers.Contains(kv.Key)) { reach.Remove(kv.Key); continue; }
                if (slept) { r.LastSeen = now; continue; }
                if (r.Posted || string.IsNullOrEmpty(r.Webhook)) continue;
                if ((now - r.LastSeen).TotalMinutes < ReachMinutes) continue;
                r.Posted = true;
                long since = (long)(r.LastSeen.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                Post(r, string.Format("⚫ **{0}** can't be reached from {1} since <t:{2}:t>. It may be off, frozen, or off the network.",
                    r.Host, Environment.MachineName, since), () => r.Posted = false);
            }
        }

        static string Ago(TimeSpan t)
        {
            if (t.TotalMinutes < 60) return Math.Max(1, (int)t.TotalMinutes) + " min";
            if (t.TotalHours < 48) return string.Format("{0}h {1:00}m", (int)t.TotalHours, t.Minutes);
            return (int)t.TotalDays + " days";
        }

        /// <summary>Post to the webhook from this PC. onFail runs (on the UI thread) if it didn't go out, so it is tried again.</summary>
        void Post(Reach r, string content, Action onFail = null)
        {
            string hook = r.Webhook;
            if (string.IsNullOrEmpty(hook)) return;
            Task.Run(() =>
            {
                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    var body = new JavaScriptSerializer().Serialize(new Dictionary<string, object>
                    {
                        { "content", content }, { "username", "ServerPerf" },
                        { "allowed_mentions", new Dictionary<string, object> { { "parse", new string[0] } } },
                    });
                    using (var wc = new WebClient())
                    {
                        wc.Headers[HttpRequestHeader.ContentType] = "application/json";
                        wc.Headers[HttpRequestHeader.UserAgent] = "ServerPerf (https://github.com/Fultzy/SSHStats_Local, 1.0)";
                        wc.Encoding = Encoding.UTF8;
                        wc.UploadString(hook, "POST", body);
                    }
                }
                catch (Exception)
                {
                    if (onFail != null) Dispatcher.BeginInvoke(onFail);
                }
            });
        }
    }
}
