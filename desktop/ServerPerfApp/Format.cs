using System;
using System.Globalization;

namespace ServerPerf
{
    static class Fmt
    {
        static readonly CultureInfo C = CultureInfo.InvariantCulture;

        /// <summary>windows (1024, KB/MB/GB), binary (1024, KiB/MiB/GiB) or decimal (1000, KB/MB/GB). Set from AppSettings.</summary>
        public static string Units = "windows";
        /// <summary>"24" (14:05) or "12" (2:05 PM). Set from AppSettings.</summary>
        public static string Clock = "24";

        public static readonly string[] UnitChoices = { "windows", "binary", "decimal" };

        public static double UnitStep { get { return Units == "decimal" ? 1000 : 1024; } }

        public static string Bytes(double? n)
        {
            if (n == null) return "?";
            double v = n.Value, step = UnitStep;
            string[] units = Units == "binary" ? new[] { "B", "KiB", "MiB", "GiB", "TiB", "PiB" } : new[] { "B", "KB", "MB", "GB", "TB", "PB" };
            int u = 0;
            while (Math.Abs(v) >= step && u < units.Length - 1) { v /= step; u++; }
            return u == 0 ? v.ToString("0", C) + " B" : v.ToString("0.0", C) + " " + units[u];
        }

        /// <summary>A date/time format written for 24-hour time ("ddd HH:mm"), turned 12-hour ("ddd h:mm tt") when chosen.</summary>
        public static string Tf(string format)
        {
            if (Clock != "12" || format.IndexOf("HH", StringComparison.Ordinal) < 0) return format;
            return format.Replace("HH:mm:ss", "h:mm:ss tt").Replace("HH:mm", "h:mm tt").Replace("HH", "h tt");
        }

        public static string Rate(double? n) { return Bytes(n) + "/s"; }

        public static string Pct(double? p) { return p == null ? "?" : p.Value.ToString("0.0", C) + "%"; }

        public static string Temp(double? c) { return c == null ? "?" : c.Value.ToString("0", C) + "°C"; }

        public static string Num(double? v, string f) { return v == null ? "?" : v.Value.ToString(f, C); }

        public static string Span(double sec)
        {
            if (sec < 120) return sec.ToString("0", C) + "s";
            if (sec < 7200) return (sec / 60).ToString("0", C) + "m";
            if (sec < 172800) return (sec / 3600).ToString("0.#", C) + "h";
            return (sec / 86400).ToString("0.#", C) + "d";
        }

        public static DateTime Local(double unix)
        {
            return DateTimeOffset.FromUnixTimeSeconds((long)unix).ToLocalTime().DateTime;
        }
    }
}
