using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>
    /// What each computer is for: a file/app server (the default) or an AI rig. Picked when it is added,
    /// changed from the server menu, and kept in %USERPROFILE%\serverperf\server-types.txt ("user@host=ai").
    /// </summary>
    static class ServerTypes
    {
        public const string Server = "server", Ai = "ai";
        static Dictionary<string, string> cache;

        static string FilePath { get { return Path.Combine(Config.Dir, "server-types.txt"); } }

        static Dictionary<string, string> Load()
        {
            if (cache != null) return cache;
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(FilePath))
                    foreach (var l in File.ReadAllLines(FilePath))
                    {
                        int eq = l.LastIndexOf('=');
                        if (eq > 0) d[l.Substring(0, eq).Trim()] = l.Substring(eq + 1).Trim();
                    }
            }
            catch (Exception) { }
            return cache = d;
        }

        public static bool IsAi(string server)
        {
            string t;
            return !string.IsNullOrEmpty(server) && Load().TryGetValue(server, out t) && t == Ai;
        }

        public static void Set(string server, string type)
        {
            if (string.IsNullOrEmpty(server) || IsAi(server) == (type == Ai)) return;
            Load()[server] = type;
            try
            {
                Directory.CreateDirectory(Config.Dir);
                File.WriteAllLines(FilePath, Load().Select(kv => kv.Key + "=" + kv.Value));
            }
            catch (Exception) { }
        }

        /// <summary>For the picture-drawing modes: AI rigs without reading or writing the file.</summary>
        public static void Preview(string server)
        {
            cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { server, Ai } };
        }
    }

    /// <summary>AI rigs: the graphics cards come first on Overview and Home, with the loaded models and
    /// the programs using the cards; and Remote Desktop to the computer's own screen.</summary>
    partial class MainWindow
    {
        Button headerDesktop;

        /// <summary>Terminal and Remote desktop, at the right of a server's header.</summary>
        UIElement BuildRemoteButtons()
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var term = SmallButton("Terminal", "Open an SSH terminal on this computer");
            term.Click += (s, e) => OpenServerTerminal();
            sp.Children.Add(term);
            headerDesktop = SmallButton("Remote desktop", "See and use this computer's screen");
            headerDesktop.Visibility = Visibility.Collapsed;
            headerDesktop.Click += (s, e) => OpenHostDesktop();
            sp.Children.Add(headerDesktop);
            return sp;
        }

        /// <summary>Show what fits the current computer's type. Called when the server, its type or its abilities change.</summary>
        void ApplyServerType(Dictionary<string, object> d)
        {
            if (headerDesktop == null || navInst == null || instPage == null) return;
            bool ai = ServerTypes.IsAi(server);
            var on = Json.Get(d == null ? null : Json.Obj(d, "remote_desktop"), "on");
            headerDesktop.Visibility = ai || (on is bool && (bool)on) ? Visibility.Visible : Visibility.Collapsed;
            if (ServerOs.IsWindows(server)) return;   // its tabs are handled by ApplyServerOs
            // An AI rig without Incus or Docker has nothing for the Instances tab.
            var vis = ai && d != null && Json.Get(d, "instances") == null ? Visibility.Collapsed : Visibility.Visible;
            if (navInst.Visibility == vis) return;
            navInst.Visibility = vis;
            if (vis == Visibility.Collapsed && instPage.Visibility == Visibility.Visible) ShowPage(0);
            tabStrip.InvalidateMeasure();
        }

        void ToggleServerType()
        {
            ServerTypes.Set(server, ServerTypes.IsAi(server) ? ServerTypes.Server : ServerTypes.Ai);
            ApplyServerType(lastSample);
            if (lastSample != null) RedrawCards(lastSample);
            RefreshHome();
        }

        /// <summary>Remote Desktop to the computer itself (not to a VM on it).</summary>
        void OpenHostDesktop()
        {
            string srv = server ?? "";
            string host = lastSample != null ? Json.Str(lastSample, "host") ?? srv : srv;
            const string title = "Remote desktop";
            if (lastSample == null) { Tell("Not connected to " + srv + " yet.", title); return; }
            var rd = Json.Obj(lastSample, "remote_desktop");
            if (rd == null)
            {
                Tell("ServerPerf on " + host + " needs an update first. Use the Update button, or \"Install or repair ServerPerf\" in the server menu.", title);
                return;
            }
            var on = Json.Get(rd, "on");
            string kind = Json.Str(rd, "server");
            if (!(on is bool && (bool)on))
            {
                Tell("Remote desktop isn't turned on yet on " + host + ".\n\n" + (ServerOs.IsWindows(srv)
                    ? "On that computer, open Settings > System > Remote Desktop and turn it on (needs Windows Pro or Server)."
                    : "On that computer (Ubuntu 24.04 or newer), open Settings > System > Remote Desktop > Remote Login, press Unlock, turn it on, "
                      + "and choose a user name and password there. Then try this button again after about 10 seconds."), title);
                return;
            }
            // GNOME's Remote Login has its own user name and password, so only fill in the account name for the others.
            int at = srv.IndexOf('@');
            OpenDesktop(host, null, kind == "gnome" || at < 0 ? null : srv.Substring(0, at), true, (int)(Json.Num(rd, "port") ?? 3389), kind == "gnome");
        }

        static double? VramPct(object g)
        {
            double? t = Json.Num(g, "mem_total_bytes"), u = Json.Num(g, "mem_used_bytes");
            return t > 0 && u != null ? 100 * u / t : null;
        }

        /// <summary>Used and total VRAM of all cards together; null when no card tells.</summary>
        static Tuple<double, double> VramSum(object[] gpus)
        {
            var known = gpus.Where(g => VramPct(g) != null).ToList();
            return known.Count == 0 ? null : Tuple.Create(known.Sum(g => Json.Num(g, "mem_used_bytes").Value), known.Sum(g => Json.Num(g, "mem_total_bytes").Value));
        }

        static double? GpuAverage(object[] gpus)
        {
            var u = gpus.Select(g => Json.Num(g, "usage_percent")).Where(v => v != null).ToList();
            return u.Count > 0 ? u.Average() : null;
        }

        static double? GpuHottest(object[] gpus) { return gpus.Select(g => Json.Num(g, "celsius")).Max(); }

        void PushGpus(object[] gpus)
        {
            foreach (var g in gpus)
            {
                string k = "gpu" + Json.Str(g, "index");
                Push(k, Json.Num(g, "usage_percent"));
                Push(k + "_temp", Json.Num(g, "celsius"));
                Push(k + "_vram", VramPct(g));
            }
            if (gpus.Length == 0) return;
            var v = VramSum(gpus);
            Push("gpus", GpuAverage(gpus));
            Push("gpus_vram", v == null ? null : (double?)(100 * v.Item1 / v.Item2));
            Push("gpus_temp", GpuHottest(gpus));
        }

        /// <summary>An AI rig's first tiles: graphics cards, their memory and their temperature.</summary>
        void AddGpuTiles(object[] gpus)
        {
            if (gpus.Length == 0) return;
            string name = Json.Str(gpus[0], "name");
            // One card: its own series, which starts filled from the recorder.
            string k = gpus.Length == 1 ? "gpu" + Json.Str(gpus[0], "index") : "gpus";
            double? use = GpuAverage(gpus), temp = GpuHottest(gpus);
            var watts = gpus.Select(g => Json.Num(g, "power_watts")).Where(w => w != null).ToList();
            if (use != null)
                tiles.Children.Add(Tile(gpus.Length == 1 ? "GPU" : gpus.Length + " GPUs", use, Fmt.Num(use, "0") + "%", Theme.PctColor(use.Value),
                    name, watts.Count > 0 ? Fmt.Num(watts.Sum(w => w.Value), "0") + " W" : "", k, 20, 0, Theme.Green));
            var v = VramSum(gpus);
            if (v != null)
            {
                double p = 100 * v.Item1 / v.Item2;
                tiles.Children.Add(Tile("VRAM", p, Fmt.Num(p, "0") + "%", Theme.PctColor(p), Fmt.Bytes(v.Item1) + " used", "of " + Fmt.Bytes(v.Item2),
                    k + "_vram", 20, 0, Theme.Purple, v.Item2));
            }
            if (temp != null)
                tiles.Children.Add(Tile("GPU temp", temp, Fmt.Num(temp, "0") + "°", Theme.TempColor(temp.Value), TempWord(temp.Value),
                    gpus.Length == 1 ? name : "hottest card", k + "_temp", 50, 0, Theme.Orange));
        }

        Border GpuCard(object g)
        {
            StackPanel body;
            double? use = Json.Num(g, "usage_percent"), temp = Json.Num(g, "celsius"), fan = Json.Num(g, "fan_percent"), limit = Json.Num(g, "power_limit_watts");
            string idx = Json.Str(g, "index"), driver = Json.Str(g, "driver");
            string note = Json.Str(g, "name") + (string.IsNullOrEmpty(driver) ? "" : "  ·  driver " + driver);
            var tempStat = S("Temperature", Fmt.Temp(temp), temp == null ? null : Theme.B(Theme.TempColor(temp.Value)));
            if (driver == "nouveau")
            {
                var open = TitledCard("GPU " + idx, Fmt.Temp(temp), Theme.TempColor(temp ?? 0), out body, note);
                body.Children.Add(Live(90, 50, DegF, L("GPU", "gpu" + idx + "_temp", Theme.Orange)));
                body.Children.Add(Caption("Ubuntu's open driver only reports temperature and fan. Usage, VRAM and power need NVIDIA's driver."));
                double? rpm = Json.Num(g, "fan_rpm");
                body.Children.Add(Stats(tempStat, S("Fan", fan == null && rpm == null ? "?" : (fan != null ? Fmt.Num(fan, "0") + "%" : "")
                    + (rpm > 0 ? (fan != null ? "  " : "") + Fmt.Num(rpm, "0") + " rpm" : ""))));
                return open;
            }
            var card = TitledCard("GPU " + idx, Fmt.Pct(use), Theme.PctColor(use ?? 0), out body, note);
            double? vt = Json.Num(g, "mem_total_bytes"), vu = Json.Num(g, "mem_used_bytes");
            var chart = Live(90, 20, PctF, L("GPU", "gpu" + idx, Theme.Green), L("VRAM", "gpu" + idx + "_vram", Theme.Purple));
            SizeReadout(chart.Series[1], vt);
            body.Children.Add(chart);
            var legend = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            legend.Children.Add(Dot(Theme.Green, "Usage"));
            legend.Children.Add(Dot(Theme.Purple, "VRAM"));
            legend.Children.Add(Caption("last 10 minutes"));
            body.Children.Add(legend);
            body.Children.Add(Stats(
                S("VRAM", vt > 0 && vu != null ? Fmt.Bytes(vu) + " / " + Fmt.Bytes(vt) : "?"),
                tempStat,
                S("Power", Fmt.Num(Json.Num(g, "power_watts"), "0") + (limit != null ? " / " + Fmt.Num(limit, "0") : "") + " W"),
                S("Fan", fan == null ? "?" : Fmt.Num(fan, "0") + "%")));
            return card;
        }

        /// <summary>Loaded models by model server, and the programs holding VRAM.</summary>
        Border AiCard(Dictionary<string, object> ai)
        {
            var servers = Json.Arr(ai, "servers");
            var programs = Json.Arr(ai, "programs");
            int loaded = servers.Sum(s => Json.Arr(s, "models").Length);
            StackPanel body;
            var card = TitledCard("AI models", loaded + " loaded", loaded > 0 ? Theme.Green : Color.FromRgb(0x8b, 0x93, 0x9e), out body,
                "Loaded models and programs on the graphics cards");
            if (servers.Length == 0)
                body.Children.Add(Text("No model server running (looks for Ollama, vLLM, llama.cpp, SGLang and LM Studio)", 13, Theme.Dim));
            foreach (var s in servers)
            {
                body.Children.Add(LoginSection(Json.Str(s, "name").ToUpperInvariant() + "  ·  PORT " + Json.Str(s, "port")));
                string err = Json.Str(s, "error");
                var models = Json.Arr(s, "models");
                if (!string.IsNullOrEmpty(err)) body.Children.Add(Text("Running, but " + err, 13, Theme.B(Theme.Yellow)));
                else if (models.Length == 0) body.Children.Add(Text("Running, no model loaded", 13, Theme.Dim));
                foreach (var m in models)
                {
                    double? size = Json.Num(m, "size_bytes"), vram = Json.Num(m, "vram_bytes"), ctx = Json.Num(m, "context");
                    var bits = new List<string>();
                    if (!string.IsNullOrEmpty(Json.Str(m, "detail"))) bits.Add(Json.Str(m, "detail"));
                    if (ctx > 0) bits.Add(Fmt.Num(ctx, "0") + " context");
                    bool spill = size > 0 && vram != null && vram < size * 0.99;
                    if (size > 0 && vram != null) bits.Add(spill ? Fmt.Num(100 * vram / size, "0") + "% on the GPU" : "all on the GPU");
                    var row = HealthRow(spill ? 1 : 0, Json.Str(m, "name"), size > 0 ? Fmt.Bytes(size) : "", string.Join("  ·  ", bits));
                    if (spill) row.ToolTip = "Doesn't fit in the graphics memory, so part of it runs on the CPU, which is much slower.";
                    body.Children.Add(row);
                }
            }
            if (programs.Length > 0) body.Children.Add(LoginSection("USING THE GRAPHICS CARDS"));
            foreach (var p in programs.Take(8))
            {
                string user = Json.Str(p, "user"), gpu = Json.Str(p, "gpu");
                body.Children.Add(HealthRow(0, Json.Str(p, "name"), Json.Num(p, "mem_bytes") != null ? Fmt.Bytes(Json.Num(p, "mem_bytes")) : "",
                    (string.IsNullOrEmpty(gpu) ? "" : "GPU " + gpu + "  ·  ") + (string.IsNullOrEmpty(user) ? "" : user + "  ·  ") + "pid " + Json.Str(p, "pid")));
            }
            if (programs.Length > 8) body.Children.Add(Text("+ " + (programs.Length - 8) + " more", 12, Theme.Dim));
            return card;
        }

        /// <summary>The GPU cells of a Home card.</summary>
        void AddGpuCells(Panel row, object[] gpus, bool ai)
        {
            if (gpus.Length == 0) return;
            double? use = GpuAverage(gpus), temp = GpuHottest(gpus);
            string label = gpus.Length == 1 ? "GPU" : gpus.Length + " GPUs";
            if (use != null)
                row.Children.Add(Cell(label, Fmt.Num(use, "0") + "%", Theme.B(Theme.PctColor(use.Value)), use, null,
                    temp != null ? Fmt.Num(temp, "0") + "°C" : Json.Str(gpus[0], "name")));
            else
                row.Children.Add(Cell(label + (temp != null ? " temp" : ""), temp != null ? Fmt.Num(temp, "0") + "°C" : "?",
                    temp != null ? Theme.B(Theme.TempColor(temp.Value)) : Theme.Dim, temp, Theme.TempColor, Json.Str(gpus[0], "name")));
            var v = ai ? VramSum(gpus) : null;
            if (v == null) return;
            double p = 100 * v.Item1 / v.Item2;
            row.Children.Add(Cell("VRAM", Fmt.Num(p, "0") + "%", Theme.B(Theme.PctColor(p)), p, null, Fmt.Bytes(v.Item1) + " of " + Fmt.Bytes(v.Item2)));
        }
    }
}
