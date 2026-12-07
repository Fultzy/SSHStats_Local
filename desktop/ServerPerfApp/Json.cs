using System;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;

namespace ServerPerf
{
    /// <summary>Small helpers over JavaScriptSerializer's dictionaries and arrays.</summary>
    static class Json
    {
        static readonly JavaScriptSerializer Ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 };

        public static Dictionary<string, object> Parse(string s)
        {
            return Ser.DeserializeObject(s) as Dictionary<string, object>;
        }

        public static string Serialize(object o)
        {
            return Ser.Serialize(o);
        }

        public static object Get(object o, string key)
        {
            var d = o as Dictionary<string, object>;
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        public static Dictionary<string, object> Obj(object o, string key)
        {
            return Get(o, key) as Dictionary<string, object>;
        }

        public static object[] Arr(object o, string key)
        {
            return Get(o, key) as object[] ?? new object[0];
        }

        public static string Str(object o, string key)
        {
            var v = Get(o, key);
            return v == null ? null : Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static double? Num(object o, string key)
        {
            return ToNum(Get(o, key));
        }

        public static double? ToNum(object v)
        {
            if (v == null || v is string || v is bool) return null;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); }
            catch (Exception) { return null; }
        }
    }
}
