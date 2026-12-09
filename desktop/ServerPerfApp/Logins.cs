using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>
    /// Login watch: the Overview card listing who logged in over SSH (grouped by
    /// user and address, since this app itself logs in all the time) and failed
    /// attempts by address. The server's recorder keeps the numbers in
    /// ~/serverperf/logins.json; the live stream passes them on as "logins".
    /// </summary>
    partial class MainWindow
    {
        Border LoginsCard(Dictionary<string, object> lg)
        {
            double recent = Json.Num(lg, "failed_recent") ?? 0, day = Json.Num(lg, "failed_24h") ?? 0;
            var news = Json.Arr(lg, "new").OfType<Dictionary<string, object>>().ToList();
            var sources = Json.Arr(lg, "sources").OfType<Dictionary<string, object>>().ToList();
            var failed = Json.Arr(lg, "failed").OfType<Dictionary<string, object>>().ToList();
            string err = Json.Str(lg, "error");
            bool stale = (Json.Num(lg, "age_seconds") ?? 0) > 180;
            int window = (int)((Json.Num(lg, "window") ?? 600) / 60);

            Color head = recent >= 20 ? Theme.Red : recent > 0 || news.Count > 0 ? Theme.Yellow : Theme.Green;
            string value = recent > 0 ? Fmt.Num(recent, "0") + " failed"
                : news.Count > 0 ? news.Count + " new"
                : Fmt.Num(Json.Num(lg, "logins_today") ?? 0, "0") + " today";
            StackPanel body;
            var card = G(TitledCard("SSH logins", err != null || stale ? null : value, head, out body,
                "Who logged in, from where, and failed tries  ·  last " + Fmt.Num(Json.Num(lg, "days") ?? 7, "0") + " days"));

            if (err != null || stale)
            {
                var t = Text(err != null ? "Can't read the login log: " + err
                    : "Not up to date: the server's recorder service last wrote this " + Fmt.Span(Json.Num(lg, "age_seconds") ?? 0)
                      + " ago. Is serverperf-recorder running?", 13, Theme.B(Theme.Yellow));
                t.TextWrapping = TextWrapping.Wrap;
                t.Margin = new Thickness(0, 0, 0, 6);
                body.Children.Add(t);
            }

            foreach (var n in news)
            {
                var row = HealthRow(1, Json.Str(n, "user") + "  from  " + Json.Str(n, "ip"), "new address",
                    Clock(Json.Num(n, "t") ?? 0) + "  ·  " + How(Json.Str(n, "method"), Json.Str(n, "key")));
                row.ToolTip = "The first login by " + Json.Str(n, "user") + " from this address. If that wasn't you, look at it now.";
                body.Children.Add(row);
            }

            body.Children.Add(LoginSection("LOGGED IN"));
            if (sources.Count == 0)
                body.Children.Add(Text("No SSH logins in this time", 13, Theme.Dim));
            foreach (var s in sources.Take(6))
            {
                double today = Json.Num(s, "today") ?? 0, count = Json.Num(s, "count") ?? 0;
                string ip = Json.Str(s, "ip");
                string detail = (today > 0 ? Fmt.Num(today, "0") + " today" : Fmt.Num(count, "0") + " in " + Fmt.Num(Json.Num(lg, "days") ?? 7, "0") + " days")
                    + "  ·  " + How(string.Join("/", Json.Arr(s, "methods").OfType<string>()), Json.Str(s, "key"))
                    + (Json.Str(s, "kind") == "internet" ? "  ·  internet" : "");
                var row = HealthRow(Flag(s, "new") ? 1 : 0, Json.Str(s, "user") + "  from  " + ip,
                    Json.Num(s, "last") == null ? "" : Ago(Json.Num(s, "last").Value), detail);
                var tip = new List<string> { Fmt.Num(count, "0") + " logins in the last " + Fmt.Num(Json.Num(lg, "days") ?? 7, "0") + " days" };
                if (Json.Num(s, "known_since") != null) tip.Add("First seen " + Fmt.Local(Json.Num(s, "known_since").Value).ToString(Fmt.Tf("yyyy-MM-dd HH:mm")));
                if (Json.Str(s, "key") != null) tip.Add("Key: " + Json.Str(s, "key"));
                row.ToolTip = string.Join("\n", tip);
                body.Children.Add(row);
            }
            if (sources.Count > 6)
                body.Children.Add(Text("+ " + (sources.Count - 6) + " more", 12, Theme.Dim));

            body.Children.Add(LoginSection("FAILED TRIES"));
            body.Children.Add(Stats(
                S("Last " + window + " min", Fmt.Num(recent, "0"), recent > 0 ? Theme.B(recent >= 20 ? Theme.Red : Theme.Yellow) : null),
                S("Last 24 h", Fmt.Num(day, "0")),
                S("Addresses", Fmt.Num(Json.Num(lg, "failed_ips_24h") ?? 0, "0"))));
            foreach (var f in failed.Take(5))
            {
                double r = Json.Num(f, "recent") ?? 0, tries = Json.Num(f, "tries") ?? 0;
                var users = Json.Arr(f, "users").OfType<string>().ToList();
                var row = HealthRow(r >= 20 ? 2 : r > 0 ? 1 : (double?)0.5, Json.Str(f, "ip"),
                    Fmt.Num(tries, "0") + (tries == 1 ? " try" : " tries"),
                    (users.Count > 0 ? "as " + string.Join(", ", users.Take(3)) + "  ·  " : "")
                    + "last " + Ago(Json.Num(f, "last") ?? 0)
                    + (Json.Str(f, "kind") == "internet" ? "  ·  internet" : ""));
                row.ToolTip = "User names tried: " + (users.Count > 0 ? string.Join(", ", users) : "?");
                body.Children.Add(row);
            }
            return card;
        }

        static TextBlock LoginSection(string title)
        {
            var t = Text(title, 11, Theme.Dim, FontWeights.SemiBold);
            t.Margin = new Thickness(0, 10, 0, 2);
            return t;
        }

        /// <summary>"key ED25519 ...ijkl", "password".</summary>
        static string How(string method, string key)
        {
            string m = (method ?? "?").Replace("publickey", "key").Replace("keyboard-interactive/pam", "password (PAM)");
            if (string.IsNullOrEmpty(key)) return m;
            var parts = key.Split(' ');
            string fp = parts.Length > 1 ? parts[1] : "";
            return m + " " + parts[0] + (fp.Length > 6 ? " …" + fp.Substring(fp.Length - 6) : "");
        }
    }
}
