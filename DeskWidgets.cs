// Desk Widgets - macOS-style desktop widgets for Windows.
// Build with build.ps1 (uses the C# compiler that ships with Windows / .NET Framework 4.8).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using WF = System.Windows.Forms;
using SD = System.Drawing;
using IOPath = System.IO.Path;
using WPath = System.Windows.Shapes.Path;

namespace DeskWidgets
{
    // ------------------------------------------------------------------ settings
    public class WidgetState
    {
        public bool Visible { get; set; }
        public bool Placed { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Scale { get; set; }
    }

    public class AppSettings
    {
        public string ThemeName { get; set; }
        public string City { get; set; }
        public double Lat { get; set; }
        public double Lon { get; set; }
        public bool Celsius { get; set; }
        public bool ClockDigital { get; set; }
        public bool Clock24 { get; set; }
        public string NoteText { get; set; }
        public List<string> CalendarUrls { get; set; }
        public List<string> StockSymbols { get; set; }
        public bool? Glass { get; set; }
        public Dictionary<string, WidgetState> Widgets { get; set; }
    }

    // ------------------------------------------------------------------ calendar (.ics) feeds
    class CalEvent { public string Title, Location; public DateTime Start, End; public bool AllDay; public int Color; }

    static class Ics
    {
        [DllImport("icu.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
        static extern int ucal_getWindowsTimeZoneID(string id, int len, StringBuilder winid, int winidCapacity, ref int status);

        class Prop
        {
            public string Name = "", Value = "";
            public Dictionary<string, string> Params = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string P(string k) { string v; return Params.TryGetValue(k, out v) ? v : null; }
        }
        class Raw
        {
            public string Uid = "", Summary = "", Location = "", Status = "", RRule, Duration;
            public Prop Start, End, RecId;
            public List<Prop> ExDates = new List<Prop>();
        }
        struct T { public DateTime Wall; public bool AllDay, Utc; public TimeZoneInfo Tz; }

        static readonly Dictionary<string, TimeZoneInfo> tzCache = new Dictionary<string, TimeZoneInfo>();

        public static string NormalizeUrl(string url)
        {
            url = url.Trim();
            if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url.Substring(9);
            return url;
        }

        public static List<CalEvent> Parse(string text, int color, DateTime from, DateTime to)
        {
            var raws = new List<Raw>();
            Raw cur = null; int nested = 0;
            foreach (var line in Unfold(text))
            {
                var p = ParseLine(line);
                if (p == null) continue;
                if (p.Name == "BEGIN")
                {
                    if (cur == null && p.Value.Trim().ToUpperInvariant() == "VEVENT") { cur = new Raw(); nested = 0; }
                    else if (cur != null) nested++;
                    continue;
                }
                if (p.Name == "END")
                {
                    if (cur != null) { if (nested == 0) { raws.Add(cur); cur = null; } else nested--; }
                    continue;
                }
                if (cur == null || nested > 0) continue;
                switch (p.Name)
                {
                    case "UID": cur.Uid = p.Value; break;
                    case "SUMMARY": cur.Summary = Unescape(p.Value); break;
                    case "LOCATION": cur.Location = Unescape(p.Value); break;
                    case "STATUS": cur.Status = p.Value.Trim().ToUpperInvariant(); break;
                    case "RRULE": cur.RRule = p.Value; break;
                    case "DTSTART": cur.Start = p; break;
                    case "DTEND": cur.End = p; break;
                    case "DURATION": cur.Duration = p.Value; break;
                    case "RECURRENCE-ID": cur.RecId = p; break;
                    case "EXDATE": cur.ExDates.Add(p); break;
                }
            }

            // single occurrences of a repeating event that were moved/edited replace the original occurrence
            var overridden = new HashSet<string>();
            foreach (var r in raws)
            {
                T rt;
                if (r.RecId != null && TryTime(r.RecId, r.RecId.Value, out rt)) overridden.Add(r.Uid + "|" + Key(ToLocal(rt, rt.Wall), rt.AllDay));
            }

            var list = new List<CalEvent>();
            foreach (var r in raws)
            {
                if (r.Status == "CANCELLED" || r.Start == null) continue;
                T s;
                if (!TryTime(r.Start, r.Start.Value, out s)) continue;
                DateTime s0 = ToLocal(s, s.Wall);
                TimeSpan dur;
                T e;
                if (r.End != null && TryTime(r.End, r.End.Value, out e)) dur = ToLocal(e, e.Wall) - s0;
                else if (r.Duration != null) dur = ParseDuration(r.Duration);
                else dur = s.AllDay ? TimeSpan.FromDays(1) : TimeSpan.Zero;
                if (dur < TimeSpan.Zero) dur = TimeSpan.Zero;

                List<DateTime> starts;
                if (r.RRule != null && r.RecId == null)
                {
                    var rule = ParseRule(r.RRule);
                    bool hasUntil = false; DateTime until = DateTime.MaxValue; string u; T ut;
                    if (rule.TryGetValue("UNTIL", out u) && TryTime(new Prop(), u, out ut)) { hasUntil = true; until = UntilWall(ut, s); }
                    starts = Expand(s.Wall, rule, hasUntil, until, from.AddDays(-2) - dur, to.AddDays(2));
                }
                else starts = new List<DateTime> { s.Wall };

                var ex = new HashSet<string>();
                foreach (var xp in r.ExDates)
                    foreach (var v in xp.Value.Split(','))
                    {
                        T xt;
                        if (TryTime(xp, v, out xt)) ex.Add(Key(ToLocal(xt, xt.Wall), s.AllDay));
                    }

                foreach (var w in starts)
                {
                    DateTime ls = ToLocal(s, w), le = ls + dur;
                    string key = Key(ls, s.AllDay);
                    if (ex.Contains(key)) continue;
                    if (r.RecId == null && r.RRule != null && overridden.Contains(r.Uid + "|" + key)) continue;
                    bool overlaps = dur > TimeSpan.Zero ? (le > from && ls < to) : (ls >= from && ls < to);
                    if (!overlaps) continue;
                    list.Add(new CalEvent { Title = r.Summary.Length > 0 ? r.Summary : "(No title)", Location = r.Location, Start = ls, End = le, AllDay = s.AllDay, Color = color });
                }
            }
            return list;
        }

        static string Key(DateTime local, bool allDay) { return local.ToString(allDay ? "yyyyMMdd" : "yyyyMMddHHmm", CultureInfo.InvariantCulture); }

        static List<string> Unfold(string text)
        {
            var lines = new List<string>();
            foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t') && lines.Count > 0) lines[lines.Count - 1] += raw.Substring(1);
                else lines.Add(raw);
            }
            return lines;
        }

        static Prop ParseLine(string line)
        {
            int colon = -1; bool q = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"') q = !q;
                else if (c == ':' && !q) { colon = i; break; }
            }
            if (colon <= 0) return null;
            var p = new Prop { Value = line.Substring(colon + 1) };
            var head = line.Substring(0, colon).Split(';');
            p.Name = head[0].Trim().ToUpperInvariant();
            for (int i = 1; i < head.Length; i++)
            {
                int eq = head[i].IndexOf('=');
                if (eq > 0) p.Params[head[i].Substring(0, eq)] = head[i].Substring(eq + 1).Trim('"');
            }
            return p;
        }

        static string Unescape(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    char n = s[++i];
                    sb.Append(n == 'n' || n == 'N' ? ' ' : n);
                }
                else sb.Append(s[i]);
            }
            return sb.ToString().Trim();
        }

        static TimeZoneInfo FindTz(string tzid)
        {
            if (string.IsNullOrEmpty(tzid)) return null;
            lock (tzCache)
            {
                TimeZoneInfo r;
                if (tzCache.TryGetValue(tzid, out r)) return r;
                try { r = TimeZoneInfo.FindSystemTimeZoneById(tzid); } catch { }
                if (r == null)
                {
                    try
                    {
                        // Windows 10+ ships ICU, which maps IANA ids ("America/New_York") to Windows ids
                        var sb = new StringBuilder(128); int status = 0;
                        int n = ucal_getWindowsTimeZoneID(tzid, tzid.Length, sb, sb.Capacity, ref status);
                        if (n > 0 && status <= 0) r = TimeZoneInfo.FindSystemTimeZoneById(sb.ToString(0, n));
                    }
                    catch { }
                }
                if (r == null && (tzid == "UTC" || tzid == "Etc/UTC" || tzid == "GMT" || tzid == "Etc/GMT")) r = TimeZoneInfo.Utc;
                tzCache[tzid] = r; // null = treat as local time
                return r;
            }
        }

        static bool TryTime(Prop p, string value, out T t)
        {
            t = new T();
            string v = value.Trim();
            var inv = CultureInfo.InvariantCulture;
            DateTime d;
            if (v.Length == 8 || string.Equals(p.P("VALUE"), "DATE", StringComparison.OrdinalIgnoreCase))
            {
                if (v.Length < 8 || !DateTime.TryParseExact(v.Substring(0, 8), "yyyyMMdd", inv, DateTimeStyles.None, out d)) return false;
                t.Wall = d; t.AllDay = true;
                return true;
            }
            bool utc = v.EndsWith("Z", StringComparison.OrdinalIgnoreCase);
            if (utc) v = v.Substring(0, v.Length - 1);
            if (!DateTime.TryParseExact(v, "yyyyMMdd'T'HHmmss", inv, DateTimeStyles.None, out d) &&
                !DateTime.TryParseExact(v, "yyyyMMdd'T'HHmm", inv, DateTimeStyles.None, out d)) return false;
            t.Wall = d; t.Utc = utc;
            if (!utc) t.Tz = FindTz(p.P("TZID"));
            return true;
        }

        static DateTime ToLocal(T t, DateTime wall)
        {
            if (t.AllDay) return wall.Date;
            if (t.Utc) return DateTime.SpecifyKind(wall, DateTimeKind.Utc).ToLocalTime();
            if (t.Tz == null) return wall;
            try { return TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), t.Tz, TimeZoneInfo.Local); }
            catch (ArgumentException)
            {   // wall time falls in a daylight-saving gap
                try { return TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(wall.AddHours(1), DateTimeKind.Unspecified), t.Tz, TimeZoneInfo.Local); }
                catch { return wall; }
            }
        }

        static DateTime UntilWall(T ut, T s)
        {
            if (s.AllDay) return ut.AllDay ? ut.Wall.Date : DateTime.SpecifyKind(ut.Wall, DateTimeKind.Utc).ToLocalTime().Date;
            if (ut.AllDay) return ut.Wall.Date.AddDays(1).AddTicks(-1);
            if (!ut.Utc) return ut.Wall;
            if (s.Utc) return ut.Wall;
            if (s.Tz != null) return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(ut.Wall, DateTimeKind.Utc), s.Tz);
            return DateTime.SpecifyKind(ut.Wall, DateTimeKind.Utc).ToLocalTime();
        }

        static TimeSpan ParseDuration(string v)
        {
            var m = Regex.Match(v.Trim(), @"^([+-])?P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$");
            if (!m.Success) return TimeSpan.Zero;
            Func<int, int> g = i => m.Groups[i].Success ? int.Parse(m.Groups[i].Value) : 0;
            var ts = new TimeSpan(g(2) * 7 + g(3), g(4), g(5), g(6));
            return m.Groups[1].Value == "-" ? -ts : ts;
        }

        static Dictionary<string, string> ParseRule(string rule)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in rule.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0) d[part.Substring(0, eq).Trim()] = part.Substring(eq + 1).Trim();
            }
            return d;
        }

        static string Get(Dictionary<string, string> d, string k) { string v; return d.TryGetValue(k, out v) ? v : null; }

        static List<int> Ints(string s)
        {
            var r = new List<int>();
            if (s == null) return r;
            foreach (var x in s.Split(',')) { int n; if (int.TryParse(x, out n)) r.Add(n); }
            return r;
        }

        static readonly string[] DayCodes = { "SU", "MO", "TU", "WE", "TH", "FR", "SA" };

        // (ordinal, weekday) pairs: "MO" -> (0, Monday), "2TU" -> (2, Tuesday), "-1FR" -> (-1, Friday)
        static List<KeyValuePair<int, DayOfWeek>> ByDay(string s)
        {
            var r = new List<KeyValuePair<int, DayOfWeek>>();
            if (s == null) return r;
            foreach (var x in s.Split(','))
            {
                var m = Regex.Match(x.Trim().ToUpperInvariant(), @"^([+-]?\d+)?(SU|MO|TU|WE|TH|FR|SA)$");
                if (!m.Success) continue;
                int ord = m.Groups[1].Success ? int.Parse(m.Groups[1].Value) : 0;
                r.Add(new KeyValuePair<int, DayOfWeek>(ord, (DayOfWeek)Array.IndexOf(DayCodes, m.Groups[2].Value)));
            }
            return r;
        }

        static List<DateTime> Expand(DateTime dt, Dictionary<string, string> r, bool hasUntil, DateTime until, DateTime from, DateTime to)
        {
            var res = new List<DateTime>();
            string freq = (Get(r, "FREQ") ?? "").ToUpperInvariant();
            int interval = Math.Max(1, Ints(Get(r, "INTERVAL")).DefaultIfEmpty(1).First());
            int count = Ints(Get(r, "COUNT")).DefaultIfEmpty(-1).First();
            var byday = ByDay(Get(r, "BYDAY"));
            var bymd = Ints(Get(r, "BYMONTHDAY"));
            var bymonth = Ints(Get(r, "BYMONTH"));
            var setpos = Ints(Get(r, "BYSETPOS"));
            TimeSpan tod = dt.TimeOfDay;
            int produced = 0;

            long k0 = 0;
            if (count < 0)
            {   // no COUNT, so we can jump straight to the window instead of walking from DTSTART
                double days = (from - dt).TotalDays;
                if (days > 0)
                {
                    switch (freq)
                    {
                        case "DAILY": k0 = (long)(days / interval) - 1; break;
                        case "WEEKLY": k0 = (long)(days / 7 / interval) - 1; break;
                        case "MONTHLY": k0 = (long)(days / 31 / interval) - 1; break;
                        case "YEARLY": k0 = (long)(days / 366 / interval) - 1; break;
                    }
                    if (k0 < 0) k0 = 0;
                }
            }

            for (long k = k0; k < k0 + 20000; k++)
            {
                var cands = new List<DateTime>();
                DateTime periodStart;
                switch (freq)
                {
                    case "DAILY":
                        {
                            var d = dt.Date.AddDays(k * interval);
                            periodStart = d;
                            bool ok = (byday.Count == 0 || byday.Any(b => b.Value == d.DayOfWeek))
                                   && (bymonth.Count == 0 || bymonth.Contains(d.Month))
                                   && (bymd.Count == 0 || bymd.Contains(d.Day));
                            if (ok) cands.Add(d + tod);
                            break;
                        }
                    case "WEEKLY":
                        {
                            var ws = dt.Date.AddDays(-(((int)dt.DayOfWeek + 6) % 7)).AddDays(7 * k * interval);
                            periodStart = ws;
                            if (byday.Count == 0) cands.Add(ws.AddDays(((int)dt.DayOfWeek + 6) % 7) + tod);
                            else foreach (var b in byday) cands.Add(ws.AddDays(((int)b.Value + 6) % 7) + tod);
                            break;
                        }
                    case "MONTHLY":
                        {
                            var m = new DateTime(dt.Year, dt.Month, 1).AddMonths((int)(k * interval));
                            periodStart = m;
                            if (bymonth.Count == 0 || bymonth.Contains(m.Month)) MonthDays(m, dt, byday, bymd, setpos, cands, tod);
                            break;
                        }
                    case "YEARLY":
                        {
                            int y = dt.Year + (int)(k * interval);
                            if (y > 9998) return res;
                            periodStart = new DateTime(y, 1, 1);
                            foreach (var mo in (bymonth.Count > 0 ? bymonth : new List<int> { dt.Month }))
                                if (mo >= 1 && mo <= 12) MonthDays(new DateTime(y, mo, 1), dt, byday, bymd, setpos, cands, tod);
                            break;
                        }
                    default:
                        res.Add(dt); // unsupported rule: show the first occurrence only
                        return res;
                }
                cands.Sort();
                foreach (var c in cands)
                {
                    if (c < dt) continue;
                    if (hasUntil && c > until) return res;
                    if (count >= 0 && produced >= count) return res;
                    produced++;
                    if (c > to) return res;
                    if (c >= from) res.Add(c);
                }
                if (periodStart > to) return res;
            }
            return res;
        }

        static void MonthDays(DateTime m, DateTime dt, List<KeyValuePair<int, DayOfWeek>> byday, List<int> bymd, List<int> setpos, List<DateTime> cands, TimeSpan tod)
        {
            int dim = DateTime.DaysInMonth(m.Year, m.Month);
            var days = new List<DateTime>();
            if (bymd.Count > 0)
            {
                foreach (var d in bymd)
                {
                    int dd = d > 0 ? d : dim + d + 1;
                    if (dd < 1 || dd > dim) continue;
                    var date = new DateTime(m.Year, m.Month, dd);
                    if (byday.Count == 0 || byday.Any(b => b.Value == date.DayOfWeek)) days.Add(date);
                }
            }
            else if (byday.Count > 0)
            {
                foreach (var b in byday)
                {
                    var matches = new List<DateTime>();
                    for (int d = 1; d <= dim; d++) { var date = new DateTime(m.Year, m.Month, d); if (date.DayOfWeek == b.Value) matches.Add(date); }
                    if (b.Key == 0) days.AddRange(matches);
                    else
                    {
                        int idx = b.Key > 0 ? b.Key - 1 : matches.Count + b.Key;
                        if (idx >= 0 && idx < matches.Count) days.Add(matches[idx]);
                    }
                }
            }
            else if (dt.Day <= dim) days.Add(new DateTime(m.Year, m.Month, dt.Day));

            days = days.Distinct().OrderBy(x => x).ToList();
            if (setpos.Count > 0)
            {
                var picked = new List<DateTime>();
                foreach (var sp in setpos)
                {
                    int idx = sp > 0 ? sp - 1 : days.Count + sp;
                    if (idx >= 0 && idx < days.Count) picked.Add(days[idx]);
                }
                days = picked;
            }
            foreach (var d in days) cands.Add(d + tod);
        }
    }

    // ------------------------------------------------------------------ theme / ui helpers
    static class UI
    {
        public static Color C(string hex) { return (Color)ColorConverter.ConvertFromString(hex); }
        public static SolidColorBrush Hex(string hex) { var b = new SolidColorBrush(C(hex)); b.Freeze(); return b; }
        public static LinearGradientBrush Grad(string top, string bottom)
        {
            var g = new LinearGradientBrush(C(top), C(bottom), new Point(0.2, 0), new Point(0.8, 1));
            g.Freeze();
            return g;
        }
        public static TextBlock T(string text, double size, Brush fg, FontWeight weight)
        {
            return new TextBlock { Text = text, FontSize = size, Foreground = fg, FontWeight = weight };
        }
        public static TextBlock TC(string text, double size, Brush fg, FontWeight weight)
        {
            var t = T(text, size, fg, weight);
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.TextAlignment = TextAlignment.Center;
            return t;
        }
    }

    static class Theme
    {
        public static bool Dark;
        public static readonly FontFamily Font = new FontFamily("Segoe UI");
        public static Brush CardBg { get { return Dark ? UI.Hex("#F21E1E20") : UI.Hex("#F5FBFBFD"); } }
        public static Brush CardBorder { get { return Dark ? UI.Hex("#30FFFFFF") : UI.Hex("#14000000"); } }
        public static Brush GlassTint { get { return Dark ? UI.Hex("#991C1C1E") : UI.Hex("#8CF7F7FA"); } }
        public static Brush GlassBorder { get { return Dark ? UI.Hex("#38FFFFFF") : UI.Hex("#80FFFFFF"); } }
        public static Brush Fg { get { return Dark ? UI.Hex("#FFF5F5F7") : UI.Hex("#FF1D1D1F"); } }
        public static Brush Fg2 { get { return Dark ? UI.Hex("#FF98989F") : UI.Hex("#FF86868B"); } }
        public static Brush Track { get { return Dark ? UI.Hex("#38FFFFFF") : UI.Hex("#1C000000"); } }
        public static Brush Red { get { return Dark ? UI.Hex("#FFFF453A") : UI.Hex("#FFFF3B30"); } }
        public static Brush Orange { get { return Dark ? UI.Hex("#FFFF9F0A") : UI.Hex("#FFFF9500"); } }
        public static Brush Green { get { return Dark ? UI.Hex("#FF30D158") : UI.Hex("#FF34C759"); } }
        public static Brush Blue { get { return Dark ? UI.Hex("#FF0A84FF") : UI.Hex("#FF007AFF"); } }
        public static Brush Purple { get { return Dark ? UI.Hex("#FFBF5AF2") : UI.Hex("#FFAF52DE"); } }
        public static Brush Yellow { get { return Dark ? UI.Hex("#FFFFD60A") : UI.Hex("#FFFFCC00"); } }
        public static Brush NotesAccent { get { return Dark ? UI.Hex("#FFFFD60A") : UI.Hex("#FFD9A400"); } }
        public static SolidColorBrush CalColor(int i)
        {
            var all = new[] { Blue, Red, Green, Orange, Purple, Yellow };
            return (SolidColorBrush)all[Math.Abs(i) % all.Length];
        }
        public static readonly FontFamily IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        public static bool SystemPrefersDark()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("AppsUseLightTheme");
                        if (v is int) return (int)v == 0;
                    }
                }
            }
            catch { }
            return false;
        }
    }

    // ------------------------------------------------------------------ win32
    static class Native
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string name);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr64(IntPtr h, int i);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr64(IntPtr h, int i, IntPtr v);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong32(IntPtr h, int i);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong32(IntPtr h, int i, int v);
        [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")] public static extern ulong GetTickCount64();
        [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX m);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);

        public static IntPtr GetLong(IntPtr h, int i) { return IntPtr.Size == 8 ? GetWindowLongPtr64(h, i) : new IntPtr(GetWindowLong32(h, i)); }
        public static void SetLong(IntPtr h, int i, IntPtr v) { if (IntPtr.Size == 8) SetWindowLongPtr64(h, i, v); else SetWindowLong32(h, i, v.ToInt32()); }

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPOS { public IntPtr hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

        [StructLayout(LayoutKind.Sequential)]
        public class MEMORYSTATUSEX
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            public uint dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
    }

    // ------------------------------------------------------------------ magnetic snapping (pure functions, on card rectangles)
    public static class Magnet
    {
        public const double Gap = 16;     // space between neighbouring widgets
        public const double Margin = 24;  // space from the screen edges
        public const double Pull = 14;    // how close (px) before a widget gets pulled into line
        public const double Grid = 8;     // free-floating widgets settle on this grid

        public class Result
        {
            public double X, Y;
            public bool SnappedX, SnappedY;
            public List<Rect> Guides = new List<Rect>(); // zero-width (vertical) or zero-height (horizontal) lines
        }

        public static Result Snap(Rect me, IList<Rect> others, Rect wa)
        {
            double x = me.X, y = me.Y, w = me.Width, h = me.Height;
            var res = new Result { X = x, Y = y };
            double bdx = Pull, bdy = Pull;
            double? lineX = null, lineY = null; Rect gxTarget = Rect.Empty, gyTarget = Rect.Empty;

            Action<double, double?, Rect> tryX = (c, line, target) =>
            {
                double d = Math.Abs(c - x);
                if (d < bdx) { bdx = d; res.X = c; res.SnappedX = true; lineX = line; gxTarget = target; }
            };
            Action<double, double?, Rect> tryY = (c, line, target) =>
            {
                double d = Math.Abs(c - y);
                if (d < bdy) { bdy = d; res.Y = c; res.SnappedY = true; lineY = line; gyTarget = target; }
            };

            tryX(wa.Left + Margin, null, Rect.Empty); tryX(wa.Right - Margin - w, null, Rect.Empty);
            tryY(wa.Top + Margin, null, Rect.Empty); tryY(wa.Bottom - Margin - h, null, Rect.Empty);
            foreach (var r in others)
            {
                bool besideV = y < r.Bottom + Gap + Pull && y + h > r.Top - Gap - Pull;   // same row-ish
                bool besideH = x < r.Right + Gap + Pull && x + w > r.Left - Gap - Pull;   // same column-ish
                tryX(r.Left, r.Left, r);              // left edges line up
                tryX(r.Right - w, r.Right, r);        // right edges line up
                if (besideV) { tryX(r.Right + Gap, null, r); tryX(r.Left - Gap - w, null, r); }   // sit beside it, evenly spaced
                tryY(r.Top, r.Top, r);
                tryY(r.Bottom - h, r.Bottom, r);
                if (besideH) { tryY(r.Bottom + Gap, null, r); tryY(r.Top - Gap - h, null, r); }
            }

            // guide lines spanning this widget and the one it lines up with
            if (lineX.HasValue)
            {
                double top = Math.Min(res.Y, gxTarget.Top), bottom = Math.Max(res.Y + h, gxTarget.Bottom);
                res.Guides.Add(new Rect(lineX.Value, top, 0, bottom - top));
            }
            if (lineY.HasValue)
            {
                double left = Math.Min(res.X, gyTarget.Left), right = Math.Max(res.X + w, gyTarget.Right);
                res.Guides.Add(new Rect(left, lineY.Value, right - left, 0));
            }
            return res;
        }

        // Pure: top-left of a card of `size` placed one even gap from `anchor` (right, below, left, above,
        // then along the edges), not overlapping `others` and inside the screen margin; else the nearest settled spot.
        public static Point FreeSpotNear(Rect anchor, Size size, IList<Rect> others, Rect wa)
        {
            double g = Magnet.Gap, w = size.Width, h = size.Height;
            var inner = new Rect(wa.X + Magnet.Margin, wa.Y + Magnet.Margin,
                                 Math.Max(0, wa.Width - 2 * Magnet.Margin), Math.Max(0, wa.Height - 2 * Magnet.Margin));
            var tries = new List<Point>
            {
                new Point(anchor.Right + g, anchor.Top), new Point(anchor.Left, anchor.Bottom + g),
                new Point(anchor.Left - g - w, anchor.Top), new Point(anchor.Left, anchor.Top - g - h),
                new Point(anchor.Right + g, anchor.Bottom - h), new Point(anchor.Right - w, anchor.Bottom + g),
                new Point(anchor.Left - g - w, anchor.Bottom - h), new Point(anchor.Right - w, anchor.Top - g - h),
            };
            foreach (var p in tries)
            {
                var r = new Rect(p, size);
                if (!inner.Contains(r)) continue;
                var pad = new Rect(r.X - g + 0.01, r.Y - g + 0.01, w + 2 * g - 0.02, h + 2 * g - 0.02);
                if (others.All(o => !o.IntersectsWith(pad))) return p;
            }
            var s = Magnet.Settle(new Rect(new Point(anchor.Right + g, anchor.Top), size), others, wa);
            return s;
        }

        // Resizing from the bottom-right corner (top-left stays put). Returns the snapped scale.
        public static double SnapScale(Point topLeft, double bw, double bh, double desired, double startScale,
                                       double minScale, double maxScale, IList<Rect> others, Rect wa, List<Rect> guides)
        {
            double x = topLeft.X, y = topLeft.Y;
            double s = Math.Max(minScale, Math.Min(maxScale, desired));
            double right = x + bw * s, bottom = y + bh * s;
            double best = Pull, snapped = s;
            Rect? guide = null;

            Action<double, Rect?> tryRight = (edge, g) =>
            {
                double cs = (edge - x) / bw, d = Math.Abs(edge - right);
                if (d < best && cs >= minScale && cs <= maxScale) { best = d; snapped = cs; guide = g; }
            };
            Action<double, Rect?> tryBottom = (edge, g) =>
            {
                double cs = (edge - y) / bh, d = Math.Abs(edge - bottom);
                if (d < best && cs >= minScale && cs <= maxScale) { best = d; snapped = cs; guide = g; }
            };

            tryRight(wa.Right - Margin, null);
            tryBottom(wa.Bottom - Margin, null);
            foreach (var r in others)
            {
                bool sameRow = y < r.Bottom && bottom > r.Top;
                bool sameCol = x < r.Right && right > r.Left;
                if (sameRow) tryRight(r.Left - Gap, null);   // stop an even gap before the neighbour
                else
                {
                    double top = Math.Min(y, r.Top), bot = Math.Max(bottom, r.Bottom);
                    tryRight(r.Right, new Rect(r.Right, top, 0, bot - top));   // right edges line up across rows
                    tryRight(r.Left - Gap, null);
                }
                if (sameCol) tryBottom(r.Top - Gap, null);
                else
                {
                    double left = Math.Min(x, r.Left), rgt = Math.Max(right, r.Right);
                    tryBottom(r.Bottom, new Rect(left, r.Bottom, rgt - left, 0));  // bottom edges line up across columns
                }
            }
            // a gentle pull back to the original size
            if (Math.Abs(s - 1) * Math.Max(bw, bh) < best) { snapped = 1; guide = null; }

            // never grow into another widget: stop where the even gap begins
            Func<double, bool> clear = sc =>
            {
                var rr = new Rect(x - Gap + 0.01, y - Gap + 0.01, bw * sc + 2 * Gap - 0.02, bh * sc + 2 * Gap - 0.02);
                return others.All(o => !o.IntersectsWith(rr));
            };
            if (clear(Math.Min(startScale, snapped)) && !clear(snapped))
            {
                double lo = Math.Min(startScale, snapped), hi = snapped;
                for (int i = 0; i < 24; i++) { double mid = (lo + hi) / 2; if (clear(mid)) lo = mid; else hi = mid; }
                snapped = lo; guide = null;
            }

            if (guide.HasValue) guides.Add(guide.Value);
            return snapped;
        }

        static bool Free(Rect r, IList<Rect> others)
        {
            var s = new Rect(r.X + 1, r.Y + 1, Math.Max(0, r.Width - 2), Math.Max(0, r.Height - 2));
            return others.All(o => !o.IntersectsWith(s));
        }

        // Where a dropped widget should settle: snapped, tidied to the grid, and pushed out of any overlap.
        public static Point Settle(Rect me, IList<Rect> others, Rect wa)
        {
            var s = Snap(me, others, wa);
            double x = s.SnappedX ? s.X : Math.Round(me.X / Grid) * Grid;
            double y = s.SnappedY ? s.Y : Math.Round(me.Y / Grid) * Grid;
            var r = new Rect(x, y, me.Width, me.Height);
            if (Free(r, others)) return r.Location;

            // overlapping: slide to the nearest open slot next to a widget, keeping the even gap
            var cands = new List<Point>();
            foreach (var o in others)
            {
                cands.Add(new Point(o.Right + Gap, y));
                cands.Add(new Point(o.Left - Gap - me.Width, y));
                cands.Add(new Point(x, o.Bottom + Gap));
                cands.Add(new Point(x, o.Top - Gap - me.Height));
            }
            Point best = r.Location; double bestD = double.MaxValue;
            foreach (var c in cands)
            {
                var rr = new Rect(c, me.Size);
                if (rr.Left < wa.Left || rr.Top < wa.Top || rr.Right > wa.Right || rr.Bottom > wa.Bottom) continue;
                // line the new spot up with its neighbours too, if that doesn't cause a new overlap
                var s2 = Snap(rr, others, wa);
                var aligned = new Rect(s2.X, s2.Y, me.Width, me.Height);
                if (Free(aligned, others)) rr = aligned;
                else if (!Free(rr, others)) continue;
                double d = (rr.Location - r.Location).Length;
                if (d < bestD) { bestD = d; best = rr.Location; }
            }
            return best;
        }
    }

    // ------------------------------------------------------------------ frosted glass backdrop
    // Widgets live on the desktop, so what's behind them is the wallpaper. We render the wallpaper the way
    // Windows lays it out, blur it heavily and boost its colour, then each widget shows the part behind it.
    static class Backdrop
    {
        public static BitmapSource Image;
        public static Rect Bounds;              // area covered, in screen units (DIPs)
        const double Over = 80;                 // mirrored padding so the blur doesn't darken the screen edges
        const double Res = 0.2;                 // render at 20%: it's blurred anyway, and that keeps it cheap

        public static Rect ViewboxFor(Rect card)
        {
            return new Rect(card.X - Bounds.X + Over, card.Y - Bounds.Y + Over, card.Width, card.Height);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool SystemParametersInfo(int action, int param, StringBuilder buf, int winIni);

        public static void FromWallpaper()
        {
            var bounds = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            string path = WallpaperPath();
            string style = "10", tile = "0";
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop"))
                {
                    if (k != null) { style = (k.GetValue("WallpaperStyle") ?? "10").ToString(); tile = (k.GetValue("TileWallpaper") ?? "0").ToString(); }
                }
            }
            catch { }
            Color bg = BackgroundColor();

            BitmapSource img = null; double nativeW = 0, nativeH = 0;
            if (path != null)
            {
                try
                {
                    using (var fs = File.OpenRead(path))
                    {
                        var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                        nativeW = dec.Frames[0].PixelWidth; nativeH = dec.Frames[0].PixelHeight;
                    }
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.UriSource = new Uri(path);
                    bi.DecodePixelWidth = (int)Math.Min(nativeW, 1600);
                    bi.EndInit();
                    bi.Freeze();
                    img = bi;
                }
                catch { img = null; }
            }

            double dipPerPx;
            using (var g = SD.Graphics.FromHwnd(IntPtr.Zero)) dipPerPx = 96.0 / g.DpiX;
            var screens = WF.Screen.AllScreens.Select(s => new Rect(s.Bounds.X * dipPerPx - bounds.X, s.Bounds.Y * dipPerPx - bounds.Y, s.Bounds.Width * dipPerPx, s.Bounds.Height * dipPerPx)).ToList();

            Build(dc =>
            {
                dc.DrawRectangle(new SolidColorBrush(bg), null, new Rect(0, 0, bounds.Width, bounds.Height));
                if (img == null) return;
                if (style == "22") { DrawStyled(dc, img, new Rect(0, 0, bounds.Width, bounds.Height), "10", tile, nativeW * dipPerPx, nativeH * dipPerPx); return; }
                foreach (var sr in screens) DrawStyled(dc, img, sr, style, tile, nativeW * dipPerPx, nativeH * dipPerPx);
            }, bounds);
        }

        static string WallpaperPath()
        {
            try
            {
                var sb = new StringBuilder(520);
                if (SystemParametersInfo(0x73 /*SPI_GETDESKWALLPAPER*/, sb.Capacity, sb, 0))
                {
                    string p = sb.ToString();
                    if (p.Length > 0 && File.Exists(p)) return p;
                }
            }
            catch { }
            string t = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Themes\TranscodedWallpaper");
            return File.Exists(t) ? t : null;
        }

        static Color BackgroundColor()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors"))
                {
                    var parts = ((k != null ? k.GetValue("Background") : null) ?? "0 0 0").ToString().Split(' ');
                    return Color.FromRgb(byte.Parse(parts[0]), byte.Parse(parts[1]), byte.Parse(parts[2]));
                }
            }
            catch { return Colors.Black; }
        }

        static void DrawStyled(DrawingContext dc, BitmapSource img, Rect area, string style, string tile, double natW, double natH)
        {
            double iw = img.PixelWidth, ih = img.PixelHeight;
            dc.PushClip(new RectangleGeometry(area));
            Rect r;
            switch (style)
            {
                case "2": r = area; break;                                                // stretch
                case "6": { double k = Math.Min(area.Width / iw, area.Height / ih); r = Centered(area, iw * k, ih * k); break; }  // fit
                case "0":
                    if (tile == "1")
                    {
                        var tb = new ImageBrush(img) { TileMode = TileMode.Tile, Stretch = Stretch.Fill, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(area.X, area.Y, natW, natH) };
                        dc.DrawRectangle(tb, null, area);
                        dc.Pop();
                        return;
                    }
                    r = Centered(area, natW, natH); break;                                 // center
                default: { double k = Math.Max(area.Width / iw, area.Height / ih); r = Centered(area, iw * k, ih * k); break; }    // fill
            }
            dc.DrawImage(img, r);
            dc.Pop();
        }

        static Rect Centered(Rect area, double w, double h) { return new Rect(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h); }

        // draw(dc) paints the desktop in coordinates relative to bounds' top-left
        public static void Build(Action<DrawingContext> draw, Rect bounds)
        {
            double W = bounds.Width, H = bounds.Height;
            // 1. the desktop, small
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen()) { dc.PushTransform(new ScaleTransform(Res, Res)); draw(dc); }
            var desk = new RenderTargetBitmap(Math.Max(1, (int)(W * Res)), Math.Max(1, (int)(H * Res)), 96, 96, PixelFormats.Pbgra32);
            desk.Render(dv);

            // 2. pad it with mirrored copies, so blurring near the screen edge has real colour to sample
            double PW = W + 2 * Over, PH = H + 2 * Over;
            var pad = new DrawingVisual();
            using (var dc = pad.RenderOpen())
            {
                dc.PushTransform(new ScaleTransform(Res, Res));
                for (int i = -1; i <= 1; i++)
                    for (int j = -1; j <= 1; j++)
                    {
                        double ax = i < 0 ? Over : Over + W, ay = j < 0 ? Over : Over + H;
                        var m = new Matrix(i == 0 ? 1 : -1, 0, 0, j == 0 ? 1 : -1, i == 0 ? 0 : 2 * ax, j == 0 ? 0 : 2 * ay);
                        dc.PushTransform(new MatrixTransform(m));
                        dc.DrawImage(desk, new Rect(Over, Over, W, H));
                        dc.Pop();
                    }
            }
            int pw = Math.Max(1, (int)(PW * Res)), ph = Math.Max(1, (int)(PH * Res));
            var padded = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
            padded.Render(pad);

            // 3. heavy blur
            var imgEl = new System.Windows.Controls.Image { Source = padded, Width = pw, Height = ph, Stretch = Stretch.Fill, Effect = new BlurEffect { Radius = 12, KernelType = KernelType.Gaussian } };
            imgEl.Measure(new Size(pw, ph)); imgEl.Arrange(new Rect(0, 0, pw, ph));
            var blurred = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
            blurred.Render(imgEl);

            // 4. boost saturation a little, like macOS vibrancy
            int stride = pw * 4;
            var px = new byte[stride * ph];
            blurred.CopyPixels(px, stride, 0);
            for (int i = 0; i < px.Length; i += 4)
            {
                double b = px[i], g = px[i + 1], r = px[i + 2];
                double l = 0.299 * r + 0.587 * g + 0.114 * b;
                px[i] = Clamp(l + (b - l) * 1.45); px[i + 1] = Clamp(l + (g - l) * 1.45); px[i + 2] = Clamp(l + (r - l) * 1.45); px[i + 3] = 255;
            }
            // DPI chosen so the bitmap's size in DIPs equals the padded desktop size
            var outBmp = BitmapSource.Create(pw, ph, 96 * pw / PW, 96 * ph / PH, PixelFormats.Bgra32, null, px, stride);
            outBmp.Freeze();
            Image = outBmp;
            Bounds = bounds;
        }

        static byte Clamp(double v) { return (byte)(v < 0 ? 0 : v > 255 ? 255 : v); }
    }

    // A click-through layer that draws alignment guides while a widget is dragged.
    class GuideOverlay : Window
    {
        readonly Canvas canvas = new Canvas();
        static readonly Brush LineBrush = UI.Hex("#F2FFD60A");

        public GuideOverlay()
        {
            WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
            ShowInTaskbar = false; ShowActivated = false; Topmost = true; IsHitTestVisible = false; Focusable = false;
            ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.Manual;
            Content = canvas;
            SourceInitialized += delegate
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                long ex = Native.GetLong(hwnd, -20).ToInt64();
                Native.SetLong(hwnd, -20, new IntPtr(ex | 0x20 | 0x80 | 0x08000000)); // transparent to clicks, tool window, no-activate
            };
        }

        public void ShowGuides(IList<Rect> lines)
        {
            Left = SystemParameters.VirtualScreenLeft; Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth; Height = SystemParameters.VirtualScreenHeight;
            canvas.Children.Clear();
            foreach (var g in lines)
            {
                canvas.Children.Add(new Line
                {
                    X1 = g.Left - Left, Y1 = g.Top - Top, X2 = g.Right - Left, Y2 = g.Bottom - Top,
                    Stroke = LineBrush, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 4, 3 },
                    Effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 0, Opacity = 0.6 }
                });
            }
            if (!IsVisible) Show();
        }

        public void Clear() { canvas.Children.Clear(); if (IsVisible) Hide(); }
    }

    // ------------------------------------------------------------------ base widget window
    abstract class WidgetWindow : Window
    {
        public const double Pad = 18;      // transparent room around the card for its shadow
        public const double MinScale = 0.6, MaxScale = 2.0;
        public readonly string Id;
        public readonly double BaseW, BaseH;  // card size at 100%
        public double Scale = 1;
        public double CardW { get { return BaseW * Scale; } }
        public double CardH { get { return BaseH * Scale; } }
        protected readonly WidgetHost Host;
        readonly Grid root;
        readonly Border shadow, glassLayer, card;
        readonly Grid body;
        readonly ScaleTransform bodyScale = new ScaleTransform(1, 1);
        readonly FrameworkElement handle;
        ImageBrush glassBrush;

        protected WidgetWindow(WidgetHost host, string id, double w, double h)
        {
            Host = host; Id = id; BaseW = w; BaseH = h;
            Title = "Desk Widget";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.Manual;
            FontFamily = Theme.Font;
            UseLayoutRounding = true;

            root = new Grid();
            shadow = new Border
            {
                Margin = new Thickness(Pad),
                Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 5, Direction = 270, Opacity = 0.30, Color = Colors.Black }
            };
            glassLayer = new Border { Margin = new Thickness(Pad), Visibility = Visibility.Collapsed };
            card = new Border { Margin = new Thickness(Pad), BorderThickness = new Thickness(0.8) };
            // widgets lay out at 100% and are scaled as a whole, so every widget resizes the same way
            body = new Grid
            {
                Margin = new Thickness(Pad), Width = w, Height = h, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Clip = new RectangleGeometry(new Rect(0, 0, w, h), 22, 22), LayoutTransform = bodyScale
            };
            handle = BuildResizeHandle();
            root.Children.Add(shadow);
            root.Children.Add(glassLayer);
            root.Children.Add(card);
            root.Children.Add(body);
            root.Children.Add(handle);
            Content = root;
            ApplyScale();

            MouseLeftButtonDown += OnMouseDown;
            MouseMove += OnDragMove;
            MouseLeftButtonUp += delegate { EndDrag(); };
            LostMouseCapture += delegate { EndDrag(); };
            MouseEnter += delegate { FadeHandle(1); };
            MouseLeave += delegate { if (!resizing) FadeHandle(0); };
            LocationChanged += delegate { UpdateGlass(); };
            SourceInitialized += OnSourceInitialized;
            ContextMenu = new ContextMenu();
            ContextMenuOpening += delegate { BuildMenu(); };
        }

        protected abstract void Build(Grid g);
        protected virtual Brush CardBackground() { return Theme.CardBg; }
        protected virtual bool UsesGlass { get { return true; } }   // widgets with their own artwork (weather, music) opt out
        protected virtual void AddMenuItems(ContextMenu m) { }
        protected virtual void OnClicked() { }

        bool GlassOn { get { return Host.GlassOn && UsesGlass && Backdrop.Image != null; } }

        public void Rebuild()
        {
            bool glass = GlassOn;
            var bg = glass ? Theme.GlassTint : CardBackground();
            card.Background = bg;
            card.BorderBrush = glass ? Theme.GlassBorder : Theme.CardBorder;
            shadow.Background = glass ? Theme.CardBg : bg;
            UpdateGlass();
            body.Children.Clear();
            Build(body);
        }

        // ---- frosted glass: a blurred copy of the wallpaper that sits exactly behind the card
        public void UpdateGlass()
        {
            bool on = GlassOn;
            glassLayer.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (!on) return;
            if (glassBrush == null || glassBrush.ImageSource != Backdrop.Image)
            {
                glassBrush = new ImageBrush(Backdrop.Image) { ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill };
                glassLayer.Background = glassBrush;
            }
            if (!double.IsNaN(Left) && !double.IsNaN(Top)) glassBrush.Viewbox = Backdrop.ViewboxFor(CardRect);
        }

        // ---- size
        public void ApplyScale()
        {
            Width = CardW + Pad * 2; Height = CardH + Pad * 2;
            root.Width = Width; root.Height = Height;
            var cr = new CornerRadius(22 * Scale);
            shadow.CornerRadius = cr; glassLayer.CornerRadius = cr; card.CornerRadius = cr;
            bodyScale.ScaleX = bodyScale.ScaleY = Scale;
            UpdateGlass();
        }

        bool resizing;
        Point resizeMouse;
        double resizeScale;

        FrameworkElement BuildResizeHandle()
        {
            // a short curved stroke that follows the card's bottom-right corner
            var fig = new PathFigure { StartPoint = new Point(23, 7), IsClosed = false };
            fig.Segments.Add(new ArcSegment(new Point(7, 23), new Size(16, 16), 0, false, SweepDirection.Clockwise, true));
            var geo = new PathGeometry(); geo.Figures.Add(fig);
            var stroke = new WPath { Data = geo, StrokeThickness = 4, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Stroke = UI.Hex("#B3FFFFFF"), Effect = new DropShadowEffect { BlurRadius = 4, ShadowDepth = 0, Opacity = 0.55 } };
            var g = new Grid
            {
                Width = 30, Height = 30, Background = Brushes.Transparent, Cursor = Cursors.SizeNWSE, Opacity = 0, IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, Pad + 2, Pad + 2),
                ToolTip = "Drag to resize"
            };
            g.Children.Add(stroke);
            g.PreviewMouseLeftButtonDown += (s, e) =>
            {
                e.Handled = true;
                StopAnimation();
                resizing = true;
                resizeMouse = CursorDip();
                resizeScale = Scale;
                g.CaptureMouse();
            };
            g.MouseMove += (s, e) =>
            {
                if (!resizing) return;
                var p = CursorDip();
                double dx = p.X - resizeMouse.X, dy = p.Y - resizeMouse.Y;
                double desired = ((BaseW * resizeScale + dx) / BaseW + (BaseH * resizeScale + dy) / BaseH) / 2;
                Scale = Host.SnapScale(this, desired, resizeScale);
                ApplyScale();
            };
            MouseButtonEventHandler up = (s, e) => EndResize();
            g.MouseLeftButtonUp += up;
            g.LostMouseCapture += delegate { EndResize(); };
            return g;
        }

        void EndResize()
        {
            if (!resizing) return;
            resizing = false;
            if (handle.IsMouseCaptured) handle.ReleaseMouseCapture();
            if (!IsMouseOver) FadeHandle(0);
            Host.EndResize(this);
        }

        void FadeHandle(double to)
        {
            handle.IsHitTestVisible = to > 0;
            handle.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(to, TimeSpan.FromMilliseconds(160)));
        }

        void BuildMenu()
        {
            ContextMenu.Items.Clear();
            // Add Widget ▸ every widget that isn't on the desktop yet; it appears next to this one
            var add = new MenuItem { Header = "Add Widget" };
            foreach (var wid in WidgetHost.Ids)
            {
                if (Host.State(wid).Visible) continue;
                string cid = wid;
                add.Items.Add(MI(WidgetHost.Name(cid), delegate { Host.AddWidget(cid, this); }));
            }
            if (add.Items.Count == 0) add.Items.Add(new MenuItem { Header = "All widgets are already out", IsEnabled = false });
            ContextMenu.Items.Add(add);
            ContextMenu.Items.Add(new Separator());
            AddMenuItems(ContextMenu);
            if (!(ContextMenu.Items[ContextMenu.Items.Count - 1] is Separator)) ContextMenu.Items.Add(new Separator());
            if (Math.Abs(Scale - 1) > 0.001) ContextMenu.Items.Add(MI("Reset Size", delegate { Scale = 1; ApplyScale(); Host.EndResize(this); }));
            ContextMenu.Items.Add(MICheck("Glass Background", Host.GlassOn, delegate { Host.SetGlass(!Host.GlassOn); }));
            ContextMenu.Items.Add(MI(Theme.Dark ? "Switch to Light Mode" : "Switch to Dark Mode", delegate { Host.SetDark(!Theme.Dark); }));
            ContextMenu.Items.Add(MI("Remove Widget", delegate { Host.SetVisible(Id, false); }));
        }

        protected static MenuItem MI(string header, Action a)
        {
            var m = new MenuItem { Header = header };
            m.Click += delegate { a(); };
            return m;
        }

        protected static MenuItem MICheck(string header, bool isChecked, Action a)
        {
            var m = MI(header, a);
            m.IsChecked = isChecked;
            return m;
        }

        // ---- dragging with magnetic snapping
        bool dragging, moved;
        Point dragMouse;
        double dragLeft, dragTop;
        EventHandler anim;

        public Rect CardRect { get { return new Rect(Left + Pad, Top + Pad, CardW, CardH); } }

        Point CursorDip()
        {
            var pt = WF.Control.MousePosition;
            var src = PresentationSource.FromVisual(this);
            var m = src != null && src.CompositionTarget != null ? src.CompositionTarget.TransformFromDevice : Matrix.Identity;
            return m.Transform(new Point(pt.X, pt.Y));
        }

        void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            StopAnimation();
            dragging = true; moved = false;
            dragMouse = CursorDip(); dragLeft = Left; dragTop = Top;
            CaptureMouse();
            e.Handled = true;
        }

        void OnDragMove(object sender, MouseEventArgs e)
        {
            if (!dragging) return;
            if (e.LeftButton != MouseButtonState.Pressed) { EndDrag(); return; }
            var p = CursorDip();
            double dx = p.X - dragMouse.X, dy = p.Y - dragMouse.Y;
            if (!moved)
            {
                if (Math.Abs(dx) < 4 && Math.Abs(dy) < 4) return; // small wiggle = still a click
                moved = true;
            }
            var snap = Host.SnapWhileDragging(this, new Rect(dragLeft + dx + Pad, dragTop + dy + Pad, CardW, CardH));
            Left = snap.X - Pad; Top = snap.Y - Pad;
        }

        void EndDrag()
        {
            if (!dragging) return;
            dragging = false;
            if (IsMouseCaptured) ReleaseMouseCapture();
            if (!moved) { OnClicked(); return; }
            Host.DropWidget(this);
        }

        // ease into place with a slight overshoot, like a rubber band settling
        public void AnimateTo(double left, double top, Action done)
        {
            StopAnimation();
            double sx = Left, sy = Top;
            if (Math.Abs(left - sx) < 0.5 && Math.Abs(top - sy) < 0.5) { Left = left; Top = top; if (done != null) done(); return; }
            var clock = Stopwatch.StartNew();
            const double ms = 260;
            anim = delegate
            {
                double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / ms);
                const double c1 = 1.4, c3 = c1 + 1;
                double k = 1 + c3 * Math.Pow(t - 1, 3) + c1 * Math.Pow(t - 1, 2); // easeOutBack
                Left = sx + (left - sx) * k; Top = sy + (top - sy) * k;
                if (t >= 1)
                {
                    StopAnimation();
                    Left = left; Top = top;
                    if (done != null) done();
                }
            };
            CompositionTarget.Rendering += anim;
        }

        void StopAnimation()
        {
            if (anim != null) { CompositionTarget.Rendering -= anim; anim = null; }
        }

        void OnSourceInitialized(object sender, EventArgs e)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            // tool window: no Alt+Tab entry
            long ex = Native.GetLong(hwnd, -20).ToInt64();
            Native.SetLong(hwnd, -20, new IntPtr(ex | 0x80));
            // owned by the desktop so the widgets survive "Show desktop" (Win+D)
            IntPtr progman = Native.FindWindow("Progman", null);
            if (progman != IntPtr.Zero) Native.SetLong(hwnd, -8, progman);
            HwndSource.FromHwnd(hwnd).AddHook(WndProc);
        }

        static IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == 0x0046) // WM_WINDOWPOSCHANGING: always stay at the bottom of the z-order, on the desktop
            {
                var wp = (Native.WINDOWPOS)Marshal.PtrToStructure(l, typeof(Native.WINDOWPOS));
                wp.hwndInsertAfter = new IntPtr(1); // HWND_BOTTOM
                wp.flags &= ~0x0004u;               // clear SWP_NOZORDER
                Marshal.StructureToPtr(wp, l, false);
            }
            return IntPtr.Zero;
        }
    }

    // ------------------------------------------------------------------ clock
    class ClockWidget : WidgetWindow
    {
        RotateTransform hr, mn, sc;
        TextBlock dDay, dTime, dAmPm, dDate;
        int lastSec = -1;

        public ClockWidget(WidgetHost h) : base(h, "clock", 170, 170)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            t.Tick += delegate { Tick(false); };
            t.Start();
        }

        protected override Brush CardBackground()
        {
            if (Host.Settings.ClockDigital) return Theme.CardBg;
            return Theme.Dark ? UI.Hex("#F22A2A2D") : UI.Hex("#F5E6E6EB");
        }

        protected override void Build(Grid g)
        {
            hr = mn = sc = null; dTime = null;
            if (Host.Settings.ClockDigital) BuildDigital(g); else BuildAnalog(g);
            Tick(true);
        }

        void BuildAnalog(Grid g)
        {
            double S = 170, cx = 85, cy = 85, R = 73;
            var c = new Canvas { Width = S, Height = S };
            var faceFill = Theme.Dark ? UI.Hex("#FF0E0E10") : Brushes.White;
            var face = new Ellipse { Width = R * 2, Height = R * 2, Fill = faceFill };
            Canvas.SetLeft(face, cx - R); Canvas.SetTop(face, cy - R);
            c.Children.Add(face);

            for (int i = 0; i < 60; i++)
            {
                bool major = i % 5 == 0;
                double a = i * Math.PI / 30, r1 = R - 5, r0 = r1 - (major ? 5 : 2.5);
                c.Children.Add(new Line
                {
                    X1 = cx + r0 * Math.Sin(a), Y1 = cy - r0 * Math.Cos(a),
                    X2 = cx + r1 * Math.Sin(a), Y2 = cy - r1 * Math.Cos(a),
                    Stroke = major ? Theme.Fg : Theme.Fg2, StrokeThickness = major ? 1.8 : 1,
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
                });
            }
            for (int n = 1; n <= 12; n++)
            {
                double a = n * Math.PI / 6, rr = R - 22;
                var tb = new TextBlock { Text = n.ToString(), FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Theme.Fg, Width = 30, TextAlignment = TextAlignment.Center };
                Canvas.SetLeft(tb, cx + rr * Math.Sin(a) - 15);
                Canvas.SetTop(tb, cy - rr * Math.Cos(a) - 10.5);
                c.Children.Add(tb);
            }
            hr = new RotateTransform(); mn = new RotateTransform(); sc = new RotateTransform();
            c.Children.Add(Hand(cx, cy, 5, 33, 6, Theme.Fg, hr));
            c.Children.Add(Hand(cx, cy, 3.6, 57, 8, Theme.Fg, mn));
            c.Children.Add(Dot(cx, cy, 4.5, Theme.Fg));
            c.Children.Add(Hand(cx, cy, 1.5, 63, 15, Theme.Orange, sc));
            c.Children.Add(Dot(cx, cy, 3.4, Theme.Orange));
            c.Children.Add(Dot(cx, cy, 1.3, faceFill));
            g.Children.Add(c);
        }

        static Rectangle Hand(double cx, double cy, double w, double len, double tail, Brush b, RotateTransform rt)
        {
            var r = new Rectangle
            {
                Width = w, Height = len + tail, RadiusX = w / 2, RadiusY = w / 2, Fill = b,
                RenderTransform = rt, RenderTransformOrigin = new Point(0.5, len / (len + tail))
            };
            Canvas.SetLeft(r, cx - w / 2); Canvas.SetTop(r, cy - len);
            return r;
        }

        static Ellipse Dot(double cx, double cy, double r, Brush b)
        {
            var e = new Ellipse { Width = r * 2, Height = r * 2, Fill = b };
            Canvas.SetLeft(e, cx - r); Canvas.SetTop(e, cy - r);
            return e;
        }

        void BuildDigital(Grid g)
        {
            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            dDay = UI.TC("", 12, Theme.Red, FontWeights.Bold);
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            dTime = UI.T("", 46, Theme.Fg, FontWeights.Light);
            dAmPm = UI.T("", 13, Theme.Fg2, FontWeights.SemiBold);
            dAmPm.VerticalAlignment = VerticalAlignment.Bottom;
            dAmPm.Margin = new Thickness(3, 0, 0, 12);
            row.Children.Add(dTime); row.Children.Add(dAmPm);
            dDate = UI.TC("", 13, Theme.Fg2, FontWeights.SemiBold);
            dDate.Margin = new Thickness(0, -4, 0, 0);
            sp.Children.Add(dDay); sp.Children.Add(row); sp.Children.Add(dDate);
            g.Children.Add(sp);
        }

        void Tick(bool force)
        {
            var now = DateTime.Now;
            if (!force && now.Second == lastSec) return;
            lastSec = now.Second;
            if (sc != null)
            {
                sc.Angle = now.Second * 6;
                mn.Angle = now.Minute * 6 + now.Second * 0.1;
                hr.Angle = (now.Hour % 12) * 30 + now.Minute * 0.5;
            }
            if (dTime != null)
            {
                bool h24 = Host.Settings.Clock24;
                dTime.Text = now.ToString(h24 ? "HH:mm" : "h:mm");
                dAmPm.Text = h24 ? "" : now.ToString("tt", CultureInfo.InvariantCulture);
                dDay.Text = now.ToString("dddd").ToUpper();
                dDate.Text = now.ToString("MMMM d");
            }
        }

        protected override void AddMenuItems(ContextMenu m)
        {
            m.Items.Add(MICheck("Analog Clock", !Host.Settings.ClockDigital, delegate { Host.Settings.ClockDigital = false; Host.SaveSoon(); Rebuild(); }));
            m.Items.Add(MICheck("Digital Clock", Host.Settings.ClockDigital, delegate { Host.Settings.ClockDigital = true; Host.SaveSoon(); Rebuild(); }));
            m.Items.Add(MICheck("24-Hour Time", Host.Settings.Clock24, delegate { Host.Settings.Clock24 = !Host.Settings.Clock24; Host.SaveSoon(); Host.RebuildAll(); }));
        }
    }

    // ------------------------------------------------------------------ calendar
    class CalendarWidget : WidgetWindow
    {
        DateTime shown;

        public CalendarWidget(WidgetHost h) : base(h, "calendar", 170, 170)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            t.Tick += delegate { if (DateTime.Today != shown) Rebuild(); };
            t.Start();
        }

        protected override void Build(Grid g)
        {
            shown = DateTime.Today;
            var today = shown;
            var dtf = CultureInfo.CurrentCulture.DateTimeFormat;
            var sp = new StackPanel { Margin = new Thickness(12, 12, 12, 8) };
            var head = UI.T(dtf.GetMonthName(today.Month).ToUpper(), 11.5, Theme.Red, FontWeights.Bold);
            head.Margin = new Thickness(5, 0, 0, 4);
            sp.Children.Add(head);

            int fdow = (int)dtf.FirstDayOfWeek;
            var first = new DateTime(today.Year, today.Month, 1);
            int off = ((int)first.DayOfWeek - fdow + 7) % 7;
            int dim = DateTime.DaysInMonth(today.Year, today.Month);
            int rows = (off + dim + 6) / 7;
            double rh = rows >= 6 ? 18.5 : 21.5;

            var grid = new Grid();
            for (int c = 0; c < 7; c++) grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(17) });
            for (int r = 0; r < rows; r++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(rh) });

            for (int c = 0; c < 7; c++)
            {
                int dow = (fdow + c) % 7;
                var tb = UI.TC(dtf.ShortestDayNames[dow].Substring(0, 1).ToUpper(), 10, Theme.Fg2, FontWeights.SemiBold);
                tb.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(tb, c);
                grid.Children.Add(tb);
            }
            // days of this month that have events (from the connected calendars)
            var busy = new HashSet<int>();
            var monthEnd = first.AddMonths(1).AddDays(-1);
            foreach (var ev in Host.Events)
            {
                DateTime a = ev.Start.Date;
                DateTime b = ev.AllDay ? ev.End.AddDays(-1).Date : (ev.End > ev.Start ? ev.End.AddTicks(-1).Date : ev.Start.Date);
                if (b < a) b = a;
                if (a < first) a = first;
                if (b > monthEnd) b = monthEnd;
                for (var x = a; x <= b; x = x.AddDays(1)) busy.Add(x.Day);
            }

            double dotSize = Math.Min(rh - 1.5, 19);
            for (int d = 1; d <= dim; d++)
            {
                int idx = off + d - 1;
                var date = first.AddDays(d - 1);
                bool weekend = date.DayOfWeek == DayOfWeek.Saturday || date.DayOfWeek == DayOfWeek.Sunday;
                bool isToday = d == today.Day;
                var cell = new Grid();
                if (isToday) cell.Children.Add(new Ellipse { Width = dotSize, Height = dotSize, Fill = Theme.Red });
                var tb = UI.TC(d.ToString(), 11, isToday ? Brushes.White : (weekend ? Theme.Fg2 : Theme.Fg), isToday ? FontWeights.Bold : FontWeights.SemiBold);
                tb.VerticalAlignment = VerticalAlignment.Center;
                cell.Children.Add(tb);
                if (busy.Contains(d) && !isToday)
                {
                    tb.Margin = new Thickness(0, -3, 0, 0);
                    cell.Children.Add(new Ellipse { Width = 3.4, Height = 3.4, Fill = Theme.Fg2, VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 0.5) });
                }
                Grid.SetRow(cell, idx / 7 + 1);
                Grid.SetColumn(cell, idx % 7);
                grid.Children.Add(cell);
            }
            sp.Children.Add(grid);
            g.Children.Add(sp);
        }
    }

    // ------------------------------------------------------------------ up next (calendar events)
    class UpNextWidget : WidgetWindow
    {
        int lastMinute = -1;
        DateTime lastDay = DateTime.Today;

        public UpNextWidget(WidgetHost h) : base(h, "events", 356, 170)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            t.Tick += delegate
            {
                var now = DateTime.Now;
                if (now.Date != lastDay) { lastDay = now.Date; Host.RefreshCalendars(); }
                if (now.Minute != lastMinute) Rebuild();
            };
            t.Start();
        }

        protected override void OnClicked() { if (!Host.HasCalendars) Host.PromptCalendars(); }

        protected override void AddMenuItems(ContextMenu m)
        {
            m.Items.Add(MI(Host.HasCalendars ? "Calendar Links…" : "Connect Google Calendar…", Host.PromptCalendars));
            if (Host.HasCalendars) m.Items.Add(MI("Refresh", Host.RefreshCalendars));
        }

        string Fmt(DateTime d)
        {
            return Host.Settings.Clock24 ? d.ToString("HH:mm") : d.ToString("h:mm tt", CultureInfo.InvariantCulture);
        }

        protected override void Build(Grid g)
        {
            var now = DateTime.Now;
            lastMinute = now.Minute;
            var today = now.Date;
            var root = new Grid { Margin = new Thickness(16, 13, 14, 12) };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
            root.ColumnDefinitions.Add(new ColumnDefinition());

            int todayCount = Host.Events.Count(e => e.Start < today.AddDays(1) && (e.End > today || e.Start >= today));
            var left = new StackPanel();
            left.Children.Add(UI.T(today.ToString("dddd").ToUpper(), 12, Theme.Red, FontWeights.Bold));
            var big = UI.T(today.Day.ToString(), 46, Theme.Fg, FontWeights.Light);
            big.Margin = new Thickness(-2, -6, 0, -4);
            left.Children.Add(big);
            left.Children.Add(UI.T(today.ToString("MMMM"), 12, Theme.Fg2, FontWeights.SemiBold));
            if (Host.HasCalendars)
            {
                var c = UI.T(todayCount == 0 ? "No events today" : todayCount == 1 ? "1 event today" : todayCount + " events today", 11, Theme.Fg2, FontWeights.Normal);
                c.Margin = new Thickness(0, 12, 0, 0);
                left.Children.Add(c);
            }
            root.Children.Add(left);

            var upcoming = Host.Events
                .Where(e => (e.End > now || e.Start >= now) && e.Start < today.AddDays(14))
                .OrderBy(e => e.Start.Date < today ? today : e.Start.Date)
                .ThenBy(e => e.AllDay ? 0 : 1).ThenBy(e => e.Start).ThenBy(e => e.Title)
                .ToList();

            FrameworkElement right;
            if (!Host.HasCalendars) right = Center("Connect Google Calendar", "Click here to show your events");
            else if (upcoming.Count == 0)
            {
                if (Host.CalLoading) right = Center("Loading events…", "");
                else if (Host.CalError != null) right = Center("Couldn't load calendar", "Right-click → Refresh to try again");
                else right = Center("No upcoming events", "Enjoy the free time");
            }
            else right = BuildList(upcoming, today, now);
            Grid.SetColumn(right, 1);
            root.Children.Add(right);
            g.Children.Add(root);
        }

        static FrameworkElement Center(string title, string sub)
        {
            var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            sp.Children.Add(UI.TC(title, 13.5, Theme.Fg, FontWeights.SemiBold));
            if (sub.Length > 0) sp.Children.Add(UI.TC(sub, 11.5, Theme.Fg2, FontWeights.Normal));
            return sp;
        }

        FrameworkElement BuildList(List<CalEvent> evs, DateTime today, DateTime now)
        {
            const double rowH = 41, headH = 18, limit = 146;
            var sp = new StackPanel();
            double used = 0;
            DateTime? group = null;
            foreach (var e in evs)
            {
                var day = e.Start.Date < today ? today : e.Start.Date;
                if (group == null || day != group.Value)
                {
                    if (group != null || day != today)
                    {
                        if (used + headH + rowH > limit) break;
                        string label = day == today ? "TODAY" : day == today.AddDays(1) ? "TOMORROW" : day.ToString("ddd, MMM d").ToUpper();
                        var h = UI.T(label, 10.5, Theme.Fg2, FontWeights.Bold);
                        h.Margin = new Thickness(2, used > 0 ? 1 : 0, 0, 3);
                        sp.Children.Add(h);
                        used += headH;
                    }
                    group = day;
                }
                if (used + rowH > limit) break;
                sp.Children.Add(Row(e, now));
                used += rowH;
            }
            return sp;
        }

        FrameworkElement Row(CalEvent e, DateTime now)
        {
            var color = Theme.CalColor(e.Color);
            var tint = new SolidColorBrush(Color.FromArgb((byte)(Theme.Dark ? 0x38 : 0x22), color.Color.R, color.Color.G, color.Color.B));
            var b = new Border { Background = tint, CornerRadius = new CornerRadius(7), Padding = new Thickness(0, 3, 8, 3), Margin = new Thickness(0, 0, 0, 3) };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.Children.Add(new Border { Width = 3.5, CornerRadius = new CornerRadius(1.75), Background = color, Margin = new Thickness(5, 1, 7, 1) });
            var sp = new StackPanel();
            Grid.SetColumn(sp, 1);
            var title = UI.T(e.Title, 12.5, Theme.Fg, FontWeights.SemiBold);
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            sp.Children.Add(title);
            string when;
            if (e.AllDay) when = "All-day";
            else if (e.Start <= now && now < e.End) when = "Now · until " + Fmt(e.End);
            else if (e.End <= e.Start) when = Fmt(e.Start);
            else when = Fmt(e.Start) + " – " + Fmt(e.End);
            if (!string.IsNullOrEmpty(e.Location)) when += "  ·  " + e.Location;
            var t = UI.T(when, 11, Theme.Fg2, FontWeights.Normal);
            t.TextTrimming = TextTrimming.CharacterEllipsis;
            sp.Children.Add(t);
            grid.Children.Add(sp);
            b.Child = grid;
            return b;
        }
    }

    class CalendarDialog : Window
    {
        public List<string> Urls = new List<string>();

        public CalendarDialog(List<string> current)
        {
            Title = "Connect a calendar"; Width = 540; SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterScreen; ResizeMode = ResizeMode.NoResize; Topmost = true;
            FontFamily = Theme.Font; FontSize = 13;
            var sp = new StackPanel { Margin = new Thickness(18) };
            sp.Children.Add(new TextBlock { Text = "Show your Google Calendar on the desktop", FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) });
            sp.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, LineHeight = 20,
                Text = "1.  Open Google Calendar settings with the button below.\n" +
                       "2.  On the left, under “Settings for my calendars”, click the calendar you want.\n" +
                       "3.  Scroll to “Integrate calendar” and copy “Secret address in iCal format”.\n" +
                       "4.  Paste it below. Add one link per line to show several calendars."
            });
            var open = new Button { Content = "Open Google Calendar Settings", Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 12) };
            open.Click += delegate { try { Process.Start("https://calendar.google.com/calendar/r/settings"); } catch { } };
            sp.Children.Add(open);
            var box = new TextBox
            {
                Text = string.Join(Environment.NewLine, current ?? new List<string>()), Height = 84, AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Consolas"), FontSize = 12, Padding = new Thickness(4)
            };
            sp.Children.Add(box);
            sp.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, FontSize = 11.5, Margin = new Thickness(0, 8, 0, 0),
                Text = "Works with any iCal (.ics) link, including Outlook and iCloud. The link is saved only on this PC. Anyone who has it can read that calendar, so don't share it."
            });
            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            var ok = new Button { Content = "Save", Width = 84, Height = 28, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            ok.Click += delegate
            {
                var lines = box.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                var bad = lines.Where(x => !(x.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || x.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || x.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase))).ToList();
                if (bad.Count > 0) { MessageBox.Show(this, "This doesn't look like a calendar link:\n\n" + bad[0] + "\n\nIt should start with https:// and usually ends in .ics", "Desk Widgets"); return; }
                Urls = lines;
                DialogResult = true;
            };
            btns.Children.Add(ok);
            btns.Children.Add(new Button { Content = "Cancel", Width = 84, Height = 28, IsCancel = true });
            sp.Children.Add(btns);
            Content = sp;
            Loaded += delegate { box.Focus(); };
        }
    }

    // ------------------------------------------------------------------ weather
    class HourItem { public DateTime Time; public double Temp; public int Code; public bool IsDay; public bool Now; }
    class WeatherData { public string Place; public double Temp, Hi, Lo; public int Code; public bool IsDay; public List<HourItem> Hours = new List<HourItem>(); }

    enum Sky { Clear, Partly, Cloudy, Fog, Drizzle, Rain, Snow, Thunder }

    static class Http
    {
        public static string Get(string url) { return Get(url, "DeskWidgets/1.0"); }
        public static string Get(string url, string userAgent)
        {
            using (var wc = new WebClient())
            {
                wc.Encoding = Encoding.UTF8;
                wc.Headers[HttpRequestHeader.UserAgent] = userAgent;
                return wc.DownloadString(url);
            }
        }
        public static Dictionary<string, object> Json(string url) { return Json(url, "DeskWidgets/1.0"); }
        public static Dictionary<string, object> Json(string url, string userAgent)
        {
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            return (Dictionary<string, object>)js.DeserializeObject(Get(url, userAgent));
        }
        public static IList Arr(object o) { return (IList)o; }
        public static double Num(object o) { return o == null ? 0 : Convert.ToDouble(o, CultureInfo.InvariantCulture); }
        public static string Str(Dictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) && v != null ? v.ToString() : ""; }
    }

    static class WeatherIcons
    {
        public static Sky Kind(int code)
        {
            if (code == 0) return Sky.Clear;
            if (code == 1 || code == 2) return Sky.Partly;
            if (code == 3) return Sky.Cloudy;
            if (code == 45 || code == 48) return Sky.Fog;
            if (code >= 51 && code <= 57) return Sky.Drizzle;
            if ((code >= 61 && code <= 67) || (code >= 80 && code <= 82)) return Sky.Rain;
            if ((code >= 71 && code <= 77) || code == 85 || code == 86) return Sky.Snow;
            if (code >= 95) return Sky.Thunder;
            return Sky.Cloudy;
        }

        public static string Describe(int code, bool day)
        {
            switch (code)
            {
                case 0: return day ? "Sunny" : "Clear";
                case 1: return day ? "Mostly Sunny" : "Mostly Clear";
                case 2: return "Partly Cloudy";
                case 3: return "Cloudy";
                case 45: case 48: return "Foggy";
                case 51: case 53: case 55: return "Drizzle";
                case 56: case 57: return "Freezing Drizzle";
                case 61: return "Light Rain";
                case 63: return "Rain";
                case 65: return "Heavy Rain";
                case 66: case 67: return "Freezing Rain";
                case 71: return "Light Snow";
                case 73: return "Snow";
                case 75: return "Heavy Snow";
                case 77: return "Snow Grains";
                case 80: case 81: return "Showers";
                case 82: return "Heavy Showers";
                case 85: case 86: return "Snow Showers";
                case 95: case 96: case 99: return "Thunderstorms";
            }
            return "Cloudy";
        }

        public static Brush Background(Sky k, bool day)
        {
            if (k == Sky.Thunder) return UI.Grad("#FF4A4D5A", "#FF25272E");
            bool gloomy = k != Sky.Clear && k != Sky.Partly;
            if (day) return gloomy ? UI.Grad("#FF7A8CA3", "#FF4D5E73") : UI.Grad("#FF4D9BEA", "#FF2763BD");
            return gloomy ? UI.Grad("#FF353C4B", "#FF1B1F28") : UI.Grad("#FF14244F", "#FF2E4478");
        }

        static readonly Brush SunB = UI.Hex("#FFFFD60A");
        static readonly Brush CloudB = UI.Hex("#FFFFFFFF");
        static readonly Brush MoonB = UI.Hex("#FFF2F2F7");
        static readonly Brush RainB = UI.Hex("#FF64D2FF");

        public static FrameworkElement Make(int code, bool day, double size)
        {
            var c = new Canvas { Width = 24, Height = 24 };
            Sky k = Kind(code);
            switch (k)
            {
                case Sky.Clear:
                    if (day) Sun(c, 12, 12, 4.6, 1); else Moon(c, 0, 0, 1);
                    break;
                case Sky.Partly:
                    if (day) Sun(c, 9, 8.5, 3.6, 0.8); else Moon(c, -2.5, -3, 0.75);
                    Cloud(c, 1.5, 2.5, 0.92);
                    break;
                case Sky.Cloudy:
                    Cloud(c, -1, -1.5, 1.08);
                    break;
                case Sky.Fog:
                    for (int i = 0; i < 3; i++)
                        c.Children.Add(new Line { X1 = 4 + (i % 2) * 2, X2 = 20 - (i % 2) * 2, Y1 = 8 + i * 4.5, Y2 = 8 + i * 4.5, Stroke = CloudB, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
                    break;
                case Sky.Drizzle:
                case Sky.Rain:
                    Cloud(c, 0, -3.5, 1);
                    int n = k == Sky.Rain ? 3 : 2;
                    for (int i = 0; i < n; i++)
                    {
                        double x = n == 3 ? 9 + i * 4 : 10.5 + i * 4;
                        c.Children.Add(new Line { X1 = x, Y1 = 17.5, X2 = x - 1.2, Y2 = 21, Stroke = RainB, StrokeThickness = 1.7, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
                    }
                    break;
                case Sky.Snow:
                    Cloud(c, 0, -3.5, 1);
                    foreach (var p in new[] { new Point(9, 18.5), new Point(13, 21), new Point(17, 18.5) })
                    {
                        var e = new Ellipse { Width = 2.4, Height = 2.4, Fill = CloudB };
                        Canvas.SetLeft(e, p.X - 1.2); Canvas.SetTop(e, p.Y - 1.2);
                        c.Children.Add(e);
                    }
                    break;
                case Sky.Thunder:
                    Cloud(c, 0, -3.5, 1);
                    var bolt = new Polygon { Fill = SunB, Points = new PointCollection { new Point(13.5, 14.5), new Point(10, 19.5), new Point(12.4, 19.5), new Point(11, 23.5), new Point(15.6, 17.6), new Point(13.2, 17.6), new Point(14.8, 14.5) } };
                    c.Children.Add(bolt);
                    break;
            }
            return new Viewbox { Width = size, Height = size, Child = c };
        }

        static void Sun(Canvas c, double cx, double cy, double r, double s)
        {
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4, r0 = r + 2 * s, r1 = r + 4.4 * s;
                c.Children.Add(new Line { X1 = cx + r0 * Math.Cos(a), Y1 = cy + r0 * Math.Sin(a), X2 = cx + r1 * Math.Cos(a), Y2 = cy + r1 * Math.Sin(a), Stroke = SunB, StrokeThickness = 1.7 * s, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            }
            var e = new Ellipse { Width = r * 2, Height = r * 2, Fill = SunB };
            Canvas.SetLeft(e, cx - r); Canvas.SetTop(e, cy - r);
            c.Children.Add(e);
        }

        static void Moon(Canvas c, double ox, double oy, double s)
        {
            var g = new CombinedGeometry(GeometryCombineMode.Exclude,
                new EllipseGeometry(new Point(11, 12.5), 7.5, 7.5),
                new EllipseGeometry(new Point(16, 8), 6.5, 6.5));
            var tg = new TransformGroup();
            tg.Children.Add(new ScaleTransform(s, s, 12, 12));
            tg.Children.Add(new TranslateTransform(ox, oy));
            g.Transform = tg;
            c.Children.Add(new WPath { Data = g, Fill = MoonB });
        }

        static void Cloud(Canvas c, double ox, double oy, double s)
        {
            var gg = new GeometryGroup { FillRule = FillRule.Nonzero };
            gg.Children.Add(new EllipseGeometry(new Point(8, 14), 4.5, 4.5));
            gg.Children.Add(new EllipseGeometry(new Point(13, 11), 5.6, 5.6));
            gg.Children.Add(new EllipseGeometry(new Point(18, 14.6), 3.9, 3.9));
            gg.Children.Add(new RectangleGeometry(new Rect(8, 13, 10, 5.5)));
            var tg = new TransformGroup();
            tg.Children.Add(new ScaleTransform(s, s, 12, 12));
            tg.Children.Add(new TranslateTransform(ox, oy));
            gg.Transform = tg;
            c.Children.Add(new WPath { Data = gg, Fill = CloudB, Effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 0.6, Direction = 270, Opacity = 0.18 } });
        }
    }

    class WeatherWidget : WidgetWindow
    {
        static readonly Brush White = Brushes.White;
        static readonly Brush White80 = UI.Hex("#CCFFFFFF");
        WeatherData data;
        string error;
        bool loading;

        public WeatherWidget(WidgetHost h) : base(h, "weather", 356, 170)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
            t.Tick += delegate { FetchAsync(); };
            if (h.Persist) { t.Start(); FetchAsync(); }
        }

        bool HasCity { get { return !string.IsNullOrEmpty(Host.Settings.City); } }
        protected override bool UsesGlass { get { return false; } }

        public void LoadNow()
        {
            var s = Host.Settings;
            try { data = Fetch(s.Lat, s.Lon, s.Celsius, s.City); } catch (Exception ex) { error = ex.Message; }
        }

        public void FetchAsync()
        {
            if (!HasCity || loading) return;
            loading = true;
            var s = Host.Settings;
            double lat = s.Lat, lon = s.Lon; bool cel = s.Celsius; string place = s.City;
            Task.Factory.StartNew(delegate
            {
                WeatherData d = null; string err = null;
                try { d = Fetch(lat, lon, cel, place); }
                catch (Exception ex) { err = ex.Message; }
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    loading = false;
                    if (place != Host.Settings.City || cel != Host.Settings.Celsius) { FetchAsync(); return; }
                    if (d != null) { data = d; error = null; } else error = err;
                    Rebuild();
                }));
            });
        }

        static WeatherData Fetch(double lat, double lon, bool celsius, string place)
        {
            var inv = CultureInfo.InvariantCulture;
            string url = string.Format(inv,
                "https://api.open-meteo.com/v1/forecast?latitude={0:0.####}&longitude={1:0.####}" +
                "&current=temperature_2m,weather_code,is_day&hourly=temperature_2m,weather_code,is_day" +
                "&daily=temperature_2m_max,temperature_2m_min&temperature_unit={2}&timezone=auto&forecast_days=2",
                lat, lon, celsius ? "celsius" : "fahrenheit");
            var root = Http.Json(url);
            var cur = (Dictionary<string, object>)root["current"];
            var d = new WeatherData
            {
                Place = place,
                Temp = Http.Num(cur["temperature_2m"]),
                Code = (int)Http.Num(cur["weather_code"]),
                IsDay = Http.Num(cur["is_day"]) > 0
            };
            var daily = (Dictionary<string, object>)root["daily"];
            d.Hi = Http.Num(Http.Arr(daily["temperature_2m_max"])[0]);
            d.Lo = Http.Num(Http.Arr(daily["temperature_2m_min"])[0]);
            DateTime now = ParseT((string)cur["time"]);
            d.Hours.Add(new HourItem { Now = true, Temp = d.Temp, Code = d.Code, IsDay = d.IsDay });
            var hourly = (Dictionary<string, object>)root["hourly"];
            IList times = Http.Arr(hourly["time"]), temps = Http.Arr(hourly["temperature_2m"]), codes = Http.Arr(hourly["weather_code"]), days = Http.Arr(hourly["is_day"]);
            for (int i = 0; i < times.Count && d.Hours.Count < 6; i++)
            {
                var t = ParseT((string)times[i]);
                if (t <= now) continue;
                d.Hours.Add(new HourItem { Time = t, Temp = Http.Num(temps[i]), Code = (int)Http.Num(codes[i]), IsDay = Http.Num(days[i]) > 0 });
            }
            return d;
        }

        static DateTime ParseT(string s) { return DateTime.ParseExact(s, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture); }

        public static bool Geocode(string query, out string name, out double lat, out double lon)
        {
            name = null; lat = lon = 0;
            string q = query.Trim(), hint = null;
            int comma = q.IndexOf(',');
            if (comma > 0) { hint = q.Substring(comma + 1).Trim().ToLowerInvariant(); q = q.Substring(0, comma).Trim(); }
            var root = Http.Json("https://geocoding-api.open-meteo.com/v1/search?count=10&language=en&format=json&name=" + Uri.EscapeDataString(q));
            if (!root.ContainsKey("results")) return false;
            IList res = Http.Arr(root["results"]);
            if (res.Count == 0) return false;
            var pick = (Dictionary<string, object>)res[0];
            if (!string.IsNullOrEmpty(hint))
            {
                foreach (object o in res)
                {
                    var r = (Dictionary<string, object>)o;
                    string a = Http.Str(r, "admin1").ToLowerInvariant(), c = Http.Str(r, "country").ToLowerInvariant(), cc = Http.Str(r, "country_code").ToLowerInvariant();
                    if ((a.Length > 0 && (a.StartsWith(hint) || hint.StartsWith(a))) || (c.Length > 0 && (c.StartsWith(hint) || hint.StartsWith(c))) || cc == hint) { pick = r; break; }
                }
            }
            name = Http.Str(pick, "name");
            lat = Http.Num(pick["latitude"]);
            lon = Http.Num(pick["longitude"]);
            return true;
        }

        void PromptCity()
        {
            var dlg = new InputDialog("Weather location", "Enter a city (for example \"Chicago\" or \"Paris, France\"):", Host.Settings.City);
            if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.Value)) return;
            string q = dlg.Value;
            Task.Factory.StartNew(delegate
            {
                string name; double lat, lon; bool ok = false; string err = null;
                try { ok = Geocode(q, out name, out lat, out lon); }
                catch (Exception ex) { err = ex.Message; name = null; lat = lon = 0; }
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (!ok)
                    {
                        MessageBox.Show(err != null ? "Couldn't reach the weather service:\n" + err : "No city named \"" + q + "\" was found.", "Desk Widgets");
                        return;
                    }
                    Host.Settings.City = name; Host.Settings.Lat = lat; Host.Settings.Lon = lon;
                    Host.SaveSoon();
                    data = null; error = null;
                    Rebuild();
                    FetchAsync();
                }));
            });
        }

        protected override void OnClicked() { if (!HasCity) PromptCity(); }

        protected override void AddMenuItems(ContextMenu m)
        {
            m.Items.Add(MI("Change Location…", PromptCity));
            m.Items.Add(MI("Refresh", FetchAsync));
            m.Items.Add(MICheck("Use Celsius", Host.Settings.Celsius, delegate
            {
                Host.Settings.Celsius = !Host.Settings.Celsius; Host.SaveSoon();
                data = null; Rebuild(); FetchAsync();
            }));
        }

        protected override Brush CardBackground()
        {
            if (data == null) return Theme.Dark ? UI.Grad("#FF1F3A66", "#FF14244F") : UI.Grad("#FF4D9BEA", "#FF2763BD");
            return WeatherIcons.Background(WeatherIcons.Kind(data.Code), data.IsDay);
        }

        static string Deg(double v) { return ((int)Math.Round(v)).ToString() + "°"; }

        protected override void Build(Grid g)
        {
            if (!HasCity || data == null)
            {
                var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
                var ic = WeatherIcons.Make(2, true, 40);
                ic.HorizontalAlignment = HorizontalAlignment.Center;
                sp.Children.Add(ic);
                string title = HasCity ? Host.Settings.City : "Weather";
                string sub = !HasCity ? "Click to set your city" : (error != null ? "Couldn't load weather — right-click to retry" : "Loading…");
                var t1 = UI.TC(title, 16, White, FontWeights.SemiBold); t1.Margin = new Thickness(0, 6, 0, 0);
                sp.Children.Add(t1);
                sp.Children.Add(UI.TC(sub, 12, White80, FontWeights.Normal));
                g.Children.Add(sp);
                return;
            }

            var d = data;
            var root = new Grid { Margin = new Thickness(16, 12, 16, 12) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var left = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left };
            var place = UI.T(d.Place, 15, White, FontWeights.SemiBold);
            place.TextTrimming = TextTrimming.CharacterEllipsis; place.MaxWidth = 190;
            place.HorizontalAlignment = HorizontalAlignment.Left;
            left.Children.Add(place);
            var big = UI.T(Deg(d.Temp), 42, White, FontWeights.Light);
            big.Margin = new Thickness(-1, -6, 0, 0);
            left.Children.Add(big);
            root.Children.Add(left);

            var right = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right };
            var icon = WeatherIcons.Make(d.Code, d.IsDay, 24);
            icon.HorizontalAlignment = HorizontalAlignment.Right;
            right.Children.Add(icon);
            var cond = UI.T(WeatherIcons.Describe(d.Code, d.IsDay), 12.5, White, FontWeights.SemiBold);
            cond.HorizontalAlignment = HorizontalAlignment.Right; cond.Margin = new Thickness(0, 4, 0, 0);
            right.Children.Add(cond);
            var hilo = UI.T("H:" + Deg(d.Hi) + "  L:" + Deg(d.Lo), 12.5, White, FontWeights.SemiBold);
            hilo.HorizontalAlignment = HorizontalAlignment.Right;
            right.Children.Add(hilo);
            root.Children.Add(right);

            var hours = new Grid();
            for (int i = 0; i < d.Hours.Count; i++)
            {
                hours.ColumnDefinitions.Add(new ColumnDefinition());
                var hItem = d.Hours[i];
                var col = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                string label = hItem.Now ? "Now" : (Host.Settings.Clock24 ? hItem.Time.ToString("HH:00") : hItem.Time.ToString("htt", CultureInfo.InvariantCulture));
                col.Children.Add(UI.TC(label, 11, White80, FontWeights.SemiBold));
                var hi = WeatherIcons.Make(hItem.Code, hItem.IsDay, 20);
                hi.Margin = new Thickness(0, 3, 0, 3);
                hi.HorizontalAlignment = HorizontalAlignment.Center;
                col.Children.Add(hi);
                col.Children.Add(UI.TC(Deg(hItem.Temp), 13, White, FontWeights.SemiBold));
                Grid.SetColumn(col, i);
                hours.Children.Add(col);
            }
            Grid.SetRow(hours, 2);
            root.Children.Add(hours);
            g.Children.Add(root);
        }
    }

    // ------------------------------------------------------------------ system stats
    class SystemWidget : WidgetWindow
    {
        const double D = 62, TH = 7;
        readonly WPath[] arcs = new WPath[4];
        readonly TextBlock[] vals = new TextBlock[4], labels = new TextBlock[4], subs = new TextBlock[4];
        long pIdle, pKern, pUser;
        double cpu;

        public SystemWidget(WidgetHost h) : base(h, "system", 356, 170)
        {
            SampleCpu();
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            t.Tick += delegate { UpdateStats(); };
            t.Start();
        }

        protected override void Build(Grid g)
        {
            var grid = new Grid { Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            for (int i = 0; i < 4; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                var ring = new Grid { Width = D, Height = D, HorizontalAlignment = HorizontalAlignment.Center };
                ring.Children.Add(new Ellipse { Width = D, Height = D, Stroke = Theme.Track, StrokeThickness = TH });
                arcs[i] = new WPath { StrokeThickness = TH, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                ring.Children.Add(arcs[i]);
                vals[i] = UI.TC("", 13.5, Theme.Fg, FontWeights.SemiBold);
                vals[i].VerticalAlignment = VerticalAlignment.Center;
                ring.Children.Add(vals[i]);
                sp.Children.Add(ring);
                labels[i] = UI.TC("", 12, Theme.Fg, FontWeights.SemiBold);
                labels[i].Margin = new Thickness(0, 9, 0, 0);
                sp.Children.Add(labels[i]);
                subs[i] = UI.TC("", 10.5, Theme.Fg2, FontWeights.Normal);
                sp.Children.Add(subs[i]);
                Grid.SetColumn(sp, i);
                grid.Children.Add(sp);
            }
            g.Children.Add(grid);
            UpdateStats();
        }

        void SampleCpu()
        {
            long i, k, u;
            if (!Native.GetSystemTimes(out i, out k, out u)) return;
            long tot = (k - pKern) + (u - pUser);
            if (pKern != 0 && tot > 0) cpu = Math.Max(0, Math.Min(1, 1.0 - (double)(i - pIdle) / tot));
            pIdle = i; pKern = k; pUser = u;
        }

        static string GB(double bytes) { return (bytes / 1073741824.0).ToString(bytes < 10 * 1073741824.0 ? "0.0" : "0"); }

        static string Dur(TimeSpan t)
        {
            if (t.TotalDays >= 1) return (int)t.TotalDays + "d " + t.Hours + "h";
            if (t.TotalHours >= 1) return (int)t.TotalHours + "h " + t.Minutes + "m";
            return t.Minutes + "m";
        }

        void Set(int i, double p, Brush color, string center, string label, string sub)
        {
            arcs[i].Data = Arc(D / 2, D / 2, (D - TH) / 2, p);
            arcs[i].Stroke = color;
            vals[i].Text = center ?? ((int)Math.Round(p * 100)).ToString() + "%";
            labels[i].Text = label;
            subs[i].Text = sub;
        }

        void UpdateStats()
        {
            if (arcs[0] == null) return;
            SampleCpu();
            Set(0, cpu, Theme.Blue, null, "CPU", Environment.ProcessorCount + " threads");

            var ms = new Native.MEMORYSTATUSEX();
            if (Native.GlobalMemoryStatusEx(ms))
            {
                double used = ms.ullTotalPhys - ms.ullAvailPhys;
                Set(1, used / ms.ullTotalPhys, Theme.Purple, null, "Memory", GB(used) + " of " + GB(ms.ullTotalPhys) + " GB");
            }

            try
            {
                var di = new DriveInfo(IOPath.GetPathRoot(Environment.SystemDirectory));
                Set(2, 1 - (double)di.AvailableFreeSpace / di.TotalSize, Theme.Orange, null, "Disk " + di.Name.TrimEnd('\\'), GB(di.AvailableFreeSpace) + " GB free");
            }
            catch { }

            var ps = WF.SystemInformation.PowerStatus;
            bool noBattery = (ps.BatteryChargeStatus & WF.BatteryChargeStatus.NoSystemBattery) != 0 || ps.BatteryChargeStatus == WF.BatteryChargeStatus.Unknown;
            if (noBattery)
            {
                var up = TimeSpan.FromMilliseconds(Native.GetTickCount64());
                string shortUp = up.TotalDays >= 1 ? (int)up.TotalDays + "d" : up.TotalHours >= 1 ? (int)up.TotalHours + "h" : up.Minutes + "m";
                Set(3, 1, Theme.Green, shortUp, "Uptime", Dur(up));
            }
            else
            {
                double p = ps.BatteryLifePercent;
                bool plugged = ps.PowerLineStatus == WF.PowerLineStatus.Online;
                string sub = plugged ? (p >= 0.995 ? "Fully charged" : "Charging")
                                     : (ps.BatteryLifeRemaining > 0 ? Dur(TimeSpan.FromSeconds(ps.BatteryLifeRemaining)) + " left" : "On battery");
                Set(3, p, (!plugged && p < 0.2) ? Theme.Red : Theme.Green, null, "Battery", sub);
            }
        }

        static Geometry Arc(double cx, double cy, double r, double p)
        {
            p = Math.Max(0, Math.Min(1, p));
            if (p >= 0.9999) return new EllipseGeometry(new Point(cx, cy), r, r);
            if (p < 0.005) p = 0.005; // draw a dot for ~0%
            double a = p * 2 * Math.PI;
            var fig = new PathFigure { StartPoint = new Point(cx, cy - r), IsClosed = false };
            fig.Segments.Add(new ArcSegment(new Point(cx + r * Math.Sin(a), cy - r * Math.Cos(a)), new Size(r, r), 0, p > 0.5, SweepDirection.Clockwise, true));
            var pg = new PathGeometry();
            pg.Figures.Add(fig);
            return pg;
        }
    }

    // ------------------------------------------------------------------ stocks
    class Quote { public string Symbol, Name, Error; public double Price, Prev; public List<double> Points = new List<double>(); }

    class StocksWidget : WidgetWindow
    {
        const string BrowserUA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";
        List<Quote> quotes;
        bool loading;

        public StocksWidget(WidgetHost h) : base(h, "stocks", 356, 170)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
            t.Tick += delegate { FetchAsync(); };
            if (h.Persist) { t.Start(); FetchAsync(); }
        }

        List<string> Symbols { get { return Host.Settings.StockSymbols; } }

        public void LoadNow() { quotes = FetchAll(Symbols); }

        void FetchAsync()
        {
            if (loading) return;
            loading = true;
            var syms = new List<string>(Symbols);
            Task.Factory.StartNew(delegate
            {
                var q = FetchAll(syms);
                Dispatcher.BeginInvoke(new Action(delegate { loading = false; quotes = q; Rebuild(); }));
            });
        }

        static List<Quote> FetchAll(List<string> syms)
        {
            var list = new List<Quote>();
            foreach (var s in syms.Take(4))
            {
                try { list.Add(FetchOne(s)); }
                catch (Exception ex) { list.Add(new Quote { Symbol = s.ToUpperInvariant(), Error = ex is WebException ? "Unavailable" : "Not found" }); }
            }
            return list;
        }

        static Quote FetchOne(string sym)
        {
            var root = Http.Json("https://query1.finance.yahoo.com/v8/finance/chart/" + Uri.EscapeDataString(sym.Trim()) + "?range=1d&interval=5m", BrowserUA);
            var chart = (Dictionary<string, object>)root["chart"];
            var result = (Dictionary<string, object>)Http.Arr(chart["result"])[0];
            var meta = (Dictionary<string, object>)result["meta"];
            var q = new Quote { Symbol = Http.Str(meta, "symbol"), Name = Http.Str(meta, "shortName") };
            if (q.Name.Length == 0) q.Name = Http.Str(meta, "longName");
            q.Price = Http.Num(meta["regularMarketPrice"]);
            object prev;
            q.Prev = meta.TryGetValue("chartPreviousClose", out prev) && prev != null ? Http.Num(prev) : Http.Num(meta["previousClose"]);
            try
            {
                var ind = (Dictionary<string, object>)result["indicators"];
                var qd = (Dictionary<string, object>)Http.Arr(ind["quote"])[0];
                foreach (var c in Http.Arr(qd["close"])) if (c != null) q.Points.Add(Http.Num(c));
            }
            catch { }
            return q;
        }

        void EditSymbols()
        {
            var dlg = new InputDialog("Stocks", "Stock symbols, separated by commas (up to 4).\nExamples: AAPL, TSLA, ^GSPC (S&P 500), ^IXIC (Nasdaq), BTC-USD (Bitcoin)", string.Join(", ", Symbols));
            if (dlg.ShowDialog() != true) return;
            var list = (dlg.Value ?? "").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim().ToUpperInvariant()).Where(x => x.Length > 0).Distinct().Take(4).ToList();
            if (list.Count == 0) return;
            Host.Settings.StockSymbols = list;
            Host.SaveSoon();
            quotes = null; Rebuild(); FetchAsync();
        }

        protected override void OnClicked() { if (quotes == null && !loading) FetchAsync(); }

        protected override void AddMenuItems(ContextMenu m)
        {
            m.Items.Add(MI("Edit Symbols…", EditSymbols));
            m.Items.Add(MI("Refresh", FetchAsync));
        }

        protected override void Build(Grid g)
        {
            if (quotes == null)
            {
                var c = UI.TC("Loading stocks…", 13, Theme.Fg2, FontWeights.SemiBold);
                c.VerticalAlignment = VerticalAlignment.Center;
                g.Children.Add(c);
                return;
            }
            var list = new Grid { Margin = new Thickness(16, 10, 14, 10) };
            for (int i = 0; i < quotes.Count; i++)
            {
                list.RowDefinitions.Add(new RowDefinition());
                var row = BuildRow(quotes[i]);
                Grid.SetRow(row, i);
                list.Children.Add(row);
                if (i > 0)
                {
                    var line = new Border { Height = 0.8, Background = Theme.Track, VerticalAlignment = VerticalAlignment.Top };
                    Grid.SetRow(line, i);
                    list.Children.Add(line);
                }
            }
            g.Children.Add(list);
        }

        FrameworkElement BuildRow(Quote q)
        {
            var grid = new Grid { VerticalAlignment = VerticalAlignment.Stretch };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            bool index = q.Symbol.StartsWith("^");
            var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var t1 = UI.T(index && !string.IsNullOrEmpty(q.Name) ? q.Name : q.Symbol, 13, Theme.Fg, FontWeights.Bold);
            t1.TextTrimming = TextTrimming.CharacterEllipsis;
            names.Children.Add(t1);
            var t2 = UI.T(q.Error ?? (index ? "Index" : q.Name), 10.5, Theme.Fg2, FontWeights.Normal);
            t2.TextTrimming = TextTrimming.CharacterEllipsis;
            names.Children.Add(t2);
            grid.Children.Add(names);
            if (q.Error != null) return grid;

            double change = q.Prev > 0 ? (q.Price - q.Prev) / q.Prev : 0;
            var color = change >= 0 ? Theme.Green : Theme.Red;
            var spark = Spark(q, color);
            Grid.SetColumn(spark, 1);
            grid.Children.Add(spark);

            var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            var price = UI.T(q.Price.ToString(q.Price < 10 ? "N3" : "N2"), 13, Theme.Fg, FontWeights.SemiBold);
            price.HorizontalAlignment = HorizontalAlignment.Right;
            right.Children.Add(price);
            var pill = new Border { Background = color, CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 0, 6, 1), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 1, 0, 0) };
            pill.Child = UI.T((change >= 0 ? "+" : "") + (change * 100).ToString("0.00") + "%", 11, Brushes.White, FontWeights.SemiBold);
            right.Children.Add(pill);
            Grid.SetColumn(right, 2);
            grid.Children.Add(right);
            return grid;
        }

        static FrameworkElement Spark(Quote q, Brush color)
        {
            const double W = 62, H = 22;
            var c = new Canvas { Width = W, Height = H, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            if (q.Points.Count < 2) return c;
            double min = Math.Min(q.Points.Min(), q.Prev), max = Math.Max(q.Points.Max(), q.Prev);
            if (max - min < 1e-9) max = min + 1;
            Func<double, double> Y = v => H - 1 - (v - min) / (max - min) * (H - 2);
            c.Children.Add(new Line { X1 = 0, X2 = W, Y1 = Y(q.Prev), Y2 = Y(q.Prev), Stroke = Theme.Fg2, StrokeThickness = 0.8, StrokeDashArray = new DoubleCollection { 2, 2 }, Opacity = 0.7 });
            var pl = new Polyline { Stroke = color, StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round };
            // spread the day's points across the full trading day (78 five-minute bars), so a morning chart doesn't stretch
            double n = Math.Max(q.Points.Count - 1, 77);
            for (int i = 0; i < q.Points.Count; i++) pl.Points.Add(new Point(i / n * W, Y(q.Points[i])));
            c.Children.Add(pl);
            return c;
        }
    }

    // ------------------------------------------------------------------ now playing (Spotify or any app using Windows media controls)
    static class WinRT
    {
        public static Task<T> Wait<T>(global::Windows.Foundation.IAsyncOperation<T> op)
        {
            var tcs = new TaskCompletionSource<T>();
            op.Completed = (o, s) =>
            {
                try
                {
                    if (s == global::Windows.Foundation.AsyncStatus.Completed) tcs.TrySetResult(o.GetResults());
                    else tcs.TrySetException(new Exception("Windows media request " + s));
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            };
            return tcs.Task;
        }
    }

    class NowPlayingWidget : WidgetWindow
    {
        static readonly Brush White70 = UI.Hex("#B3FFFFFF");
        static readonly Brush White55 = UI.Hex("#8CFFFFFF");
        global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager mgr;
        global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession session;
        bool hasSession, playing, polling;
        string title = "", artist = "", app = "", key;
        BitmapSource art;
        TimeSpan pos, dur;
        DateTime posAt;
        Border progFill; Grid progTrack;
        TextBlock tElapsed, tRemain, playGlyph;

        public NowPlayingWidget(WidgetHost h) : base(h, "music", 356, 170)
        {
            if (!h.Persist) return;
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            t.Tick += delegate { Poll(); };
            t.Start();
            // start once the dispatcher is running, so awaits resume on the UI thread
            Dispatcher.BeginInvoke(new Action(Poll), DispatcherPriority.Background);
        }

        public void Demo(string demoTitle, string demoArtist, BitmapSource demoArt)
        {
            hasSession = true; playing = true; title = demoTitle; artist = demoArtist; app = "Spotify"; art = demoArt;
            dur = TimeSpan.FromSeconds(221); pos = TimeSpan.FromSeconds(84); posAt = DateTime.Now;
        }

        static string AppName(string aumid)
        {
            string a = (aumid ?? "").ToLowerInvariant();
            if (a.Contains("spotify")) return "Spotify";
            if (a.Contains("chrome")) return "Chrome";
            if (a.Contains("msedge")) return "Edge";
            if (a.Contains("firefox")) return "Firefox";
            if (a.Contains("zunemusic") || a.Contains("media player")) return "Media Player";
            if (a.Contains("applemusic") || a.Contains("itunes")) return "Apple Music";
            if (a.Contains("vlc")) return "VLC";
            int bang = (aumid ?? "").LastIndexOf('!');
            string n = bang >= 0 ? aumid.Substring(bang + 1) : (aumid ?? "");
            return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n.Substring(0, n.Length - 4) : n;
        }

        global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession PickSession()
        {
            foreach (var s in mgr.GetSessions())
                if ((s.SourceAppUserModelId ?? "").IndexOf("spotify", StringComparison.OrdinalIgnoreCase) >= 0) return s;
            return mgr.GetCurrentSession();
        }

        async void Poll()
        {
            if (polling) return;
            polling = true;
            try
            {
                if (mgr == null) mgr = await WinRT.Wait(global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                var s = PickSession();
                if (s == null)
                {
                    session = null;
                    if (hasSession) { hasSession = false; playing = false; key = null; art = null; Rebuild(); }
                    return;
                }
                session = s;
                bool pl = s.GetPlaybackInfo().PlaybackStatus == global::Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                var tl = s.GetTimelineProperties();
                var mp = await WinRT.Wait(s.TryGetMediaPropertiesAsync());
                string k = s.SourceAppUserModelId + "|" + mp.Title + "|" + mp.Artist + "|" + (mp.Thumbnail != null);
                dur = tl.EndTime - tl.StartTime;
                pos = tl.Position;
                posAt = tl.LastUpdatedTime.LocalDateTime;
                if (k != key || !hasSession)
                {
                    key = k; hasSession = true; playing = pl;
                    title = string.IsNullOrEmpty(mp.Title) ? "Unknown title" : mp.Title;
                    artist = mp.Artist ?? "";
                    app = AppName(s.SourceAppUserModelId);
                    art = null;
                    if (mp.Thumbnail != null) { try { art = await LoadArt(mp.Thumbnail); } catch { } }
                    Rebuild();
                }
                else if (pl != playing) { playing = pl; Rebuild(); }
                UpdateProgress();
            }
            catch (Exception ex) { Host.Log("media: " + ex.Message); }
            finally { polling = false; }
        }

        static async Task<BitmapSource> LoadArt(global::Windows.Storage.Streams.IRandomAccessStreamReference r)
        {
            var st = await WinRT.Wait(r.OpenReadAsync());
            using (st)
            {
                uint size = (uint)st.Size;
                var bytes = new byte[size];
                using (var reader = new global::Windows.Storage.Streams.DataReader(st.GetInputStreamAt(0)))
                {
                    await WinRT.Wait(reader.LoadAsync(size));
                    reader.ReadBytes(bytes);
                }
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.DecodePixelWidth = 300;
                bi.StreamSource = new MemoryStream(bytes);
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
        }

        void Control(Func<global::Windows.Media.Control.GlobalSystemMediaTransportControlsSession, global::Windows.Foundation.IAsyncOperation<bool>> op)
        {
            var s = session;
            if (s == null) return;
            try { WinRT.Wait(op(s)); } catch (Exception ex) { Host.Log("media control: " + ex.Message); }
        }

        static void OpenSpotify()
        {
            try { Process.Start("spotify:"); }
            catch { try { Process.Start("https://open.spotify.com"); } catch { } }
        }

        protected override void OnClicked() { if (!hasSession) OpenSpotify(); }

        protected override void AddMenuItems(ContextMenu m) { m.Items.Add(MI("Open Spotify", OpenSpotify)); }

        protected override Brush CardBackground() { return UI.Grad("#FF2B2B30", "#FF161618"); }
        protected override bool UsesGlass { get { return false; } }

        TimeSpan CurrentPos()
        {
            var p = pos;
            if (playing && posAt > DateTime.MinValue.AddDays(1)) p += DateTime.Now - posAt;
            if (p < TimeSpan.Zero) p = TimeSpan.Zero;
            if (dur > TimeSpan.Zero && p > dur) p = dur;
            return p;
        }

        static string Mmss(TimeSpan t) { return (int)t.TotalMinutes + ":" + t.Seconds.ToString("00"); }

        void UpdateProgress()
        {
            if (progFill == null || progTrack == null) return;
            if (dur <= TimeSpan.Zero) { progTrack.Visibility = Visibility.Hidden; tElapsed.Text = ""; tRemain.Text = ""; return; }
            progTrack.Visibility = Visibility.Visible;
            var p = CurrentPos();
            progFill.Width = Math.Max(4, progTrack.Width * p.TotalSeconds / dur.TotalSeconds);
            tElapsed.Text = Mmss(p);
            tRemain.Text = "-" + Mmss(dur - p);
        }

        FrameworkElement IconBtn(string glyph, double size, Action a)
        {
            var tb = new TextBlock { Text = glyph, FontFamily = Theme.IconFont, FontSize = size, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var b = new Border { Width = size + 20, Height = size + 12, Background = Brushes.Transparent, CornerRadius = new CornerRadius(8), Cursor = Cursors.Hand, Child = tb };
            var hover = UI.Hex("#26FFFFFF");
            b.MouseEnter += delegate { b.Background = hover; };
            b.MouseLeave += delegate { b.Background = Brushes.Transparent; };
            b.PreviewMouseLeftButtonDown += (s, e) => { e.Handled = true; a(); };
            return b;
        }

        protected override void Build(Grid g)
        {
            progFill = null; progTrack = null;
            // blurred album art fills the background, like the macOS music widget
            if (art != null)
            {
                g.Children.Add(new Image { Source = art, Stretch = Stretch.UniformToFill, Margin = new Thickness(-50), Effect = new BlurEffect { Radius = 60, KernelType = KernelType.Gaussian } });
                g.Children.Add(new Border { Background = UI.Hex("#73000000") });
            }

            var root = new Grid { Margin = new Thickness(14) };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(142) });
            root.ColumnDefinitions.Add(new ColumnDefinition());

            var cover = new Border { Width = 142, Height = 142, CornerRadius = new CornerRadius(10) };
            if (art != null) cover.Background = new ImageBrush(art) { Stretch = Stretch.UniformToFill };
            else
            {
                cover.Background = UI.Grad("#FF1DB954", "#FF0F5C2C");
                cover.Child = new TextBlock { Text = "", FontFamily = Theme.IconFont, FontSize = 52, Foreground = UI.Hex("#E6FFFFFF"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            }
            cover.Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Direction = 270, Opacity = 0.35 };
            root.Children.Add(cover);

            var info = new Grid { Margin = new Thickness(14, 0, 0, 0) };
            Grid.SetColumn(info, 1);
            var top = new StackPanel();
            top.Children.Add(UI.T(hasSession ? (playing ? "NOW PLAYING · " : "PAUSED · ") + app.ToUpper() : "SPOTIFY", 10, White55, FontWeights.Bold));
            var tTitle = UI.T(hasSession ? title : "Not Playing", 15, Brushes.White, FontWeights.SemiBold);
            tTitle.TextWrapping = TextWrapping.Wrap; tTitle.TextTrimming = TextTrimming.CharacterEllipsis; tTitle.MaxHeight = 42;
            tTitle.Margin = new Thickness(0, 3, 0, 1);
            top.Children.Add(tTitle);
            var tArtist = UI.T(hasSession ? artist : "Click to open Spotify", 12.5, White70, FontWeights.Normal);
            tArtist.TextTrimming = TextTrimming.CharacterEllipsis;
            top.Children.Add(tArtist);
            info.Children.Add(top);

            var bottom = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
            if (hasSession)
            {
                progTrack = new Grid { Height = 4, Width = 172, HorizontalAlignment = HorizontalAlignment.Left };
                progTrack.Children.Add(new Border { Background = UI.Hex("#40FFFFFF"), CornerRadius = new CornerRadius(2) });
                progFill = new Border { Background = Brushes.White, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Width = 4 };
                progTrack.Children.Add(progFill);
                bottom.Children.Add(progTrack);
                var times = new Grid { Margin = new Thickness(0, 3, 0, 2) };
                tElapsed = UI.T("", 10, White55, FontWeights.SemiBold);
                tRemain = UI.T("", 10, White55, FontWeights.SemiBold);
                tRemain.HorizontalAlignment = HorizontalAlignment.Right;
                times.Children.Add(tElapsed); times.Children.Add(tRemain);
                bottom.Children.Add(times);
                var controls = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
                controls.Children.Add(IconBtn("", 17, delegate { Control(s => s.TrySkipPreviousAsync()); }));
                var pp = IconBtn(playing ? "" : "", 22, delegate
                {
                    Control(s => s.TryTogglePlayPauseAsync());
                    playing = !playing;
                    if (playGlyph != null) playGlyph.Text = playing ? "" : "";
                });
                playGlyph = (TextBlock)((Border)pp).Child;
                controls.Children.Add(pp);
                controls.Children.Add(IconBtn("", 17, delegate { Control(s => s.TrySkipNextAsync()); }));
                bottom.Children.Add(controls);
            }
            info.Children.Add(bottom);
            root.Children.Add(info);
            g.Children.Add(root);
            UpdateProgress();
        }
    }

    // ------------------------------------------------------------------ system audio (WASAPI loopback: what's coming out of the speakers)
    static class Wasapi
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] public class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
            [PreserveSig] int GetBufferSize(out uint frames);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out uint padding);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr handle);
            [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
            [PreserveSig] int ReleaseBuffer(uint frames);
            [PreserveSig] int GetNextPacketSize(out uint frames);
        }
    }

    // Reads the default output device's mix in the background and keeps the last few thousand mono samples.
    class LoopbackCapture
    {
        readonly float[] ring = new float[8192];
        int write;
        readonly object gate = new object();
        volatile bool running;
        public volatile int SampleRate = 48000;
        public volatile string LastError;

        public void Start()
        {
            if (running) return;
            running = true;
            var t = new Thread(Run) { IsBackground = true, Name = "DeskWidgets audio" };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
        }

        public void Stop() { running = false; }

        // newest samples, oldest first
        public void Copy(float[] dest)
        {
            lock (gate)
            {
                int n = dest.Length, start = (write - n + ring.Length * 4) % ring.Length;
                for (int i = 0; i < n; i++) dest[i] = ring[(start + i) % ring.Length];
            }
        }

        // high-rate devices (96/192 kHz) are averaged down to <= 48 kHz so the FFT keeps its bass resolution
        int decim = 1, accN; float acc;
        void Push(float v)
        {
            acc += v;
            if (++accN < decim) return;
            ring[write] = acc / decim; write = (write + 1) % ring.Length;
            acc = 0; accN = 0;
        }

        static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

        void Run()
        {
            while (running)
            {
                try { Capture(); LastError = null; }
                catch (Exception ex) { LastError = ex.Message; }
                // device unplugged / changed, or nothing to capture yet: try again shortly
                for (int i = 0; i < 10 && running; i++) Thread.Sleep(100);
            }
        }

        void Capture()
        {
            var en = (Wasapi.IMMDeviceEnumerator)new Wasapi.MMDeviceEnumerator();
            Wasapi.IMMDevice dev;
            Check(en.GetDefaultAudioEndpoint(0 /*render*/, 1 /*multimedia*/, out dev));
            string devId; dev.GetId(out devId);
            var iid = typeof(Wasapi.IAudioClient).GUID;
            object o;
            Check(dev.Activate(ref iid, 23 /*CLSCTX_ALL*/, IntPtr.Zero, out o));
            var client = (Wasapi.IAudioClient)o;
            IntPtr fmt;
            Check(client.GetMixFormat(out fmt));
            try
            {
                int tag = (ushort)Marshal.ReadInt16(fmt, 0), ch = Marshal.ReadInt16(fmt, 2), bits = Marshal.ReadInt16(fmt, 14);
                int rawRate = Marshal.ReadInt32(fmt, 4);
                decim = Math.Max(1, (rawRate + 47999) / 48000); acc = 0; accN = 0;
                SampleRate = rawRate / decim;
                bool isFloat = tag == 3 || (tag == 0xFFFE && Marshal.ReadInt32(fmt, 24) == 3);
                Check(client.Initialize(0 /*shared*/, 0x00020000 /*loopback*/, 1000000 /*100 ms*/, 0, fmt, IntPtr.Zero));
                var cid = typeof(Wasapi.IAudioCaptureClient).GUID;
                object co;
                Check(client.GetService(ref cid, out co));
                var cap = (Wasapi.IAudioCaptureClient)co;
                Check(client.Start());
                var floats = new float[0]; var shorts = new short[0];
                var lastCheck = DateTime.UtcNow;
                try
                {
                    while (running)
                    {
                        Thread.Sleep(10);
                        uint packet;
                        Check(cap.GetNextPacketSize(out packet));
                        while (packet > 0)
                        {
                            IntPtr data; uint frames, flags; ulong p1, p2;
                            Check(cap.GetBuffer(out data, out frames, out flags, out p1, out p2));
                            int n = (int)frames * ch;
                            bool silent = (flags & 2) != 0;
                            lock (gate)
                            {
                                if (silent || data == IntPtr.Zero) { for (int f = 0; f < frames; f++) Push(0); }
                                else if (isFloat && bits == 32)
                                {
                                    if (floats.Length < n) floats = new float[n];
                                    Marshal.Copy(data, floats, 0, n);
                                    for (int f = 0; f < frames; f++) { float s = 0; for (int c = 0; c < ch; c++) s += floats[f * ch + c]; Push(s / ch); }
                                }
                                else if (bits == 16)
                                {
                                    if (shorts.Length < n) shorts = new short[n];
                                    Marshal.Copy(data, shorts, 0, n);
                                    for (int f = 0; f < frames; f++) { float s = 0; for (int c = 0; c < ch; c++) s += shorts[f * ch + c] / 32768f; Push(s / ch); }
                                }
                            }
                            cap.ReleaseBuffer(frames);
                            Check(cap.GetNextPacketSize(out packet));
                        }
                        // follow the default device (e.g. headphones plugged in)
                        if ((DateTime.UtcNow - lastCheck).TotalSeconds > 2)
                        {
                            lastCheck = DateTime.UtcNow;
                            Wasapi.IMMDevice cur; string curId = null;
                            if (en.GetDefaultAudioEndpoint(0, 1, out cur) >= 0 && cur != null) { cur.GetId(out curId); Marshal.ReleaseComObject(cur); }
                            if (curId != null && curId != devId) break;
                        }
                    }
                }
                finally { client.Stop(); Marshal.ReleaseComObject(cap); }
            }
            finally
            {
                Marshal.FreeCoTaskMem(fmt);
                Marshal.ReleaseComObject(client);
                Marshal.ReleaseComObject(dev);
                Marshal.ReleaseComObject(en);
            }
        }
    }

    // Turns raw samples into log-spaced frequency bands, 0..1 each.
    static class Spectrum
    {
        public const int N = 1024;
        static readonly double[] hann = Enumerable.Range(0, N).Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (N - 1))).ToArray();

        public static double Rms(float[] s) { double a = 0; foreach (var v in s) a += v * v; return Math.Sqrt(a / s.Length); }

        public static double[] Bands(float[] samples, int rate, int count)
        {
            var re = new double[N]; var im = new double[N];
            for (int i = 0; i < N; i++) re[i] = samples[samples.Length - N + i] * hann[i];
            FFT(re, im);
            var outp = new double[count];
            double lo = 45, hi = Math.Min(16000, rate / 2.0 - 1);
            for (int b = 0; b < count; b++)
            {
                double f0 = lo * Math.Pow(hi / lo, (double)b / count), f1 = lo * Math.Pow(hi / lo, (double)(b + 1) / count);
                int k0 = Math.Max(1, (int)(f0 * N / rate)), k1 = Math.Min(N / 2, Math.Max(k0 + 1, (int)(f1 * N / rate)));
                double m = 0;
                for (int k = k0; k < k1; k++) m = Math.Max(m, Math.Sqrt(re[k] * re[k] + im[k] * im[k]));
                double amp = m / (N / 4.0);                              // Hann-windowed amplitude
                double db = 20 * Math.Log10(amp + 1e-9) + b * 0.45;      // tilt: highs carry less energy
                outp[b] = Math.Max(0, Math.Min(1, (db + 58) / 52));
            }
            return outp;
        }

        static void FFT(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { double t = re[i]; re[i] = re[j]; re[j] = t; t = im[i]; im[i] = im[j]; im[j] = t; }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2 * Math.PI / len, wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double cr = 1, ci = 0;
                    for (int k = 0; k < len / 2; k++)
                    {
                        int a = i + k, b = i + k + len / 2;
                        double xr = re[b] * cr - im[b] * ci, xi = re[b] * ci + im[b] * cr;
                        re[b] = re[a] - xr; im[b] = im[a] - xi; re[a] += xr; im[a] += xi;
                        double ncr = cr * wr - ci * wi; ci = cr * wi + ci * wr; cr = ncr;
                    }
                }
            }
        }
    }

    // ------------------------------------------------------------------ sound visualizer
    class VisualizerWidget : WidgetWindow
    {
        const int Bars = 30;
        readonly LoopbackCapture capture;
        readonly float[] buf = new float[Spectrum.N];
        readonly double[] level = new double[Bars];
        readonly Stopwatch clock = Stopwatch.StartNew();
        double lastT, lastDraw, hue = 200, bass, quietFor = 99;
        Rectangle[] rects;
        GradientStop[] topStops, midStops, botStops;
        GradientStop glowStop;
        ScaleTransform glowScale, barsScale;
        TextBlock idle;

        public VisualizerWidget(WidgetHost h) : base(h, "visualizer", 356, 170)
        {
            if (!h.Persist) return;
            capture = new LoopbackCapture();
            capture.Start();
            CompositionTarget.Rendering += OnFrame;
            Closed += delegate { CompositionTarget.Rendering -= OnFrame; capture.Stop(); };
        }

        public void Demo()
        {
            for (int i = 0; i < Bars; i++) level[i] = 0.18 + 0.62 * Math.Pow(Math.Sin((i + 2) * 0.33), 2) * (1 - i / (double)Bars * 0.45) + 0.12 * Math.Sin(i * 1.7);
            bass = 0.7; hue = 285; quietFor = 0;
            Draw();
        }

        protected override void Build(Grid g)
        {
            var c = new Canvas { Width = BaseW, Height = BaseH };
            // soft glow that pulses with the bass
            glowStop = new GradientStop(Colors.Transparent, 0);
            var glowBrush = new RadialGradientBrush(new GradientStopCollection { glowStop, new GradientStop(Colors.Transparent, 1) });
            glowScale = new ScaleTransform(1, 1, BaseW / 2, BaseH / 2);
            var glow = new Ellipse { Width = BaseW * 0.95, Height = BaseH * 1.1, Fill = glowBrush, RenderTransform = glowScale };
            Canvas.SetLeft(glow, BaseW * 0.025); Canvas.SetTop(glow, -BaseH * 0.05);
            glow.RenderTransformOrigin = new Point(0.5, 0.5);
            glowScale.CenterX = 0; glowScale.CenterY = 0;
            c.Children.Add(glow);

            var bars = new Canvas { Width = BaseW, Height = BaseH };
            barsScale = new ScaleTransform(1, 1, BaseW / 2, BaseH / 2);
            bars.RenderTransform = barsScale;
            rects = new Rectangle[Bars]; topStops = new GradientStop[Bars]; midStops = new GradientStop[Bars]; botStops = new GradientStop[Bars];
            double margin = 22, slot = (BaseW - 2 * margin) / Bars, w = slot * 0.62;
            for (int i = 0; i < Bars; i++)
            {
                topStops[i] = new GradientStop(Colors.White, 0); midStops[i] = new GradientStop(Colors.White, 0.5); botStops[i] = new GradientStop(Colors.White, 1);
                rects[i] = new Rectangle
                {
                    Width = w, RadiusX = w / 2, RadiusY = w / 2,
                    Fill = new LinearGradientBrush(new GradientStopCollection { topStops[i], midStops[i], botStops[i] }, 90)
                };
                Canvas.SetLeft(rects[i], margin + i * slot + (slot - w) / 2);
                bars.Children.Add(rects[i]);
            }
            c.Children.Add(bars);
            idle = UI.TC("Play something to see it move", 11, Theme.Fg2, FontWeights.SemiBold);
            idle.Width = BaseW;
            Canvas.SetTop(idle, BaseH - 26);
            c.Children.Add(idle);
            g.Children.Add(c);
            Draw();
        }

        void OnFrame(object sender, EventArgs e)
        {
            double t = clock.Elapsed.TotalSeconds, dt = Math.Min(0.1, t - lastT);
            lastT = t;
            bool active = quietFor < 1.5;
            if (!active && t - lastDraw < 1 / 24.0) return;   // idle: draw less often
            lastDraw = t;

            capture.Copy(buf);
            double rms = Spectrum.Rms(buf);
            double[] target;
            if (rms > 0.0008)
            {
                quietFor = 0;
                target = Spectrum.Bands(buf, capture.SampleRate, Bars);
            }
            else
            {
                quietFor += dt;
                target = new double[Bars];
                for (int i = 0; i < Bars; i++) target[i] = 0.03 + 0.025 * (1 + Math.Sin(t * 2.2 + i * 0.45));   // gentle idle wave
            }
            for (int i = 0; i < Bars; i++)
                level[i] = target[i] > level[i] ? level[i] + (target[i] - level[i]) * 0.6   // jump up fast
                                                : Math.Max(target[i], level[i] - dt * 1.5); // fall back slower
            double b = (level[0] + level[1] + level[2] + level[3] + level[4]) / 5;
            bass += (b - bass) * 0.35;
            hue = (hue + dt * (14 + bass * 150)) % 360;                                     // colours drift faster with the beat
            Draw();
        }

        void Draw()
        {
            if (rects == null) return;
            double cy = BaseH / 2 - 6, maxH = BaseH - 52;
            for (int i = 0; i < Bars; i++)
            {
                double h = Math.Max(rects[i].Width, 4 + level[i] * maxH);
                rects[i].Height = h;
                Canvas.SetTop(rects[i], cy - h / 2);
                double hi = (hue + i * 6) % 360;
                topStops[i].Color = Hsv(hi + 30, 0.70, 1.0);
                midStops[i].Color = Hsv(hi, 0.80, 1.0);
                botStops[i].Color = Hsv(hi - 30, 0.85, 0.95);
            }
            var gc = Hsv(hue, 0.85, 1.0);
            glowStop.Color = Color.FromArgb((byte)(Math.Min(1, 0.10 + bass * 0.75) * 255), gc.R, gc.G, gc.B);
            glowScale.ScaleX = glowScale.ScaleY = 0.85 + bass * 0.3;
            barsScale.ScaleY = 1 + bass * 0.06;   // the whole thing bounces a little on the beat
            idle.Opacity = Math.Max(0, Math.Min(1, (quietFor - 1.5) / 1.0)) * 0.9;
        }

        static Color Hsv(double h, double s, double v)
        {
            h = ((h % 360) + 360) % 360;
            double c = v * s, x = c * (1 - Math.Abs((h / 60) % 2 - 1)), m = v - c, r = 0, g = 0, b = 0;
            if (h < 60) { r = c; g = x; } else if (h < 120) { r = x; g = c; } else if (h < 180) { g = c; b = x; }
            else if (h < 240) { g = x; b = c; } else if (h < 300) { r = x; b = c; } else { r = c; b = x; }
            return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
        }
    }

    // ------------------------------------------------------------------ notes
    class NotesWidget : WidgetWindow
    {
        public NotesWidget(WidgetHost h) : base(h, "notes", 356, 170) { }

        protected override void Build(Grid g)
        {
            var dock = new DockPanel { Margin = new Thickness(16, 12, 12, 10) };
            var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6), Background = Brushes.Transparent };
            var badge = new Border { Width = 15, Height = 15, CornerRadius = new CornerRadius(4), Background = Theme.Yellow, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            var lines = new StackPanel { Margin = new Thickness(3.5, 4, 3.5, 0) };
            for (int i = 0; i < 2; i++) lines.Children.Add(new Border { Height = 1.4, Background = Brushes.White, Margin = new Thickness(0, 0, 0, 2.2), CornerRadius = new CornerRadius(0.7) });
            badge.Child = lines;
            header.Children.Add(badge);
            header.Children.Add(UI.T("Notes", 13.5, Theme.NotesAccent, FontWeights.Bold));
            DockPanel.SetDock(header, Dock.Top);
            dock.Children.Add(header);

            var area = new Grid();
            var ph = UI.T("Click here to write a note…", 13, Theme.Fg2, FontWeights.Normal);
            ph.IsHitTestVisible = false;
            ph.Margin = new Thickness(2, 0, 0, 0);
            var box = new TextBox
            {
                Text = Host.Settings.NoteText ?? "",
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
                Foreground = Theme.Fg, CaretBrush = Theme.Fg, SelectionBrush = Theme.Blue,
                FontFamily = Theme.Font, FontSize = 13,
                AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, FocusVisualStyle = null
            };
            ph.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            box.TextChanged += delegate
            {
                Host.Settings.NoteText = box.Text;
                ph.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                Host.SaveSoon();
            };
            area.Children.Add(ph);
            area.Children.Add(box);
            dock.Children.Add(area);
            g.Children.Add(dock);
        }
    }

    // ------------------------------------------------------------------ small input dialog
    class InputDialog : Window
    {
        public string Value;

        public InputDialog(string title, string prompt, string initial)
        {
            Title = title; Width = 400; SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterScreen; ResizeMode = ResizeMode.NoResize; Topmost = true;
            FontFamily = Theme.Font; FontSize = 13;
            var sp = new StackPanel { Margin = new Thickness(16) };
            sp.Children.Add(new TextBlock { Text = prompt, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
            var box = new TextBox { Text = initial ?? "", Padding = new Thickness(4) };
            sp.Children.Add(box);
            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            var ok = new Button { Content = "OK", Width = 84, Height = 28, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            ok.Click += delegate { Value = box.Text; DialogResult = true; };
            btns.Children.Add(ok);
            btns.Children.Add(new Button { Content = "Cancel", Width = 84, Height = 28, IsCancel = true });
            sp.Children.Add(btns);
            Content = sp;
            Loaded += delegate { box.Focus(); box.SelectAll(); };
        }
    }

    // ------------------------------------------------------------------ host: windows, settings, tray
    class WidgetHost
    {
        public static readonly string[] Ids = { "clock", "calendar", "weather", "music", "system", "notes", "stocks", "events", "visualizer" };
        public bool GlassOn { get { return Settings.Glass ?? true; } }
        public AppSettings Settings;
        public List<CalEvent> Events = new List<CalEvent>();
        public string CalError;
        bool calLoading;
        public bool CalLoading { get { return calLoading; } }
        public bool HasCalendars { get { return Settings.CalendarUrls != null && Settings.CalendarUrls.Count > 0; } }
        public readonly bool Persist;
        readonly Dictionary<string, WidgetWindow> windows = new Dictionary<string, WidgetWindow>();
        readonly string dir = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DeskWidgets");
        string SettingsPath { get { return IOPath.Combine(dir, "settings.json"); } }
        DispatcherTimer saveTimer;
        WF.NotifyIcon tray;
        bool exiting;

        public WidgetHost(bool persist) { Persist = persist; }

        public static string Name(string id)
        {
            switch (id)
            {
                case "clock": return "Clock";
                case "calendar": return "Calendar";
                case "weather": return "Weather";
                case "system": return "System Stats";
                case "music": return "Now Playing (Spotify)";
                case "stocks": return "Stocks";
                case "events": return "Up Next (Google Calendar)";
                case "visualizer": return "Sound Visualizer";
                default: return "Notes";
            }
        }

        // ---- calendar feeds
        public void RefreshCalendars()
        {
            if (!Persist) return;
            if (!HasCalendars) { Events = new List<CalEvent>(); CalError = null; NotifyCalendar(); return; }
            if (calLoading) return;
            calLoading = true;
            var urls = new List<string>(Settings.CalendarUrls);
            var today = DateTime.Today;
            var from = new DateTime(today.Year, today.Month, 1);
            var to = from.AddMonths(1);
            if (to < today.AddDays(15)) to = today.AddDays(15);
            Task.Factory.StartNew(delegate
            {
                var all = new List<CalEvent>();
                string err = null;
                for (int i = 0; i < urls.Count; i++)
                {
                    try { all.AddRange(Ics.Parse(Http.Get(Ics.NormalizeUrl(urls[i])), i, from, to)); }
                    catch (Exception ex) { err = ex.Message; Log("calendar " + (i + 1) + ": " + ex.Message); }
                }
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate
                {
                    calLoading = false; Events = all; CalError = err;
                    NotifyCalendar();
                }));
            });
            NotifyCalendar();
        }

        void NotifyCalendar()
        {
            foreach (var w in windows.Values.ToList())
                if (w is CalendarWidget || w is UpNextWidget) w.Rebuild();
        }

        public void PromptCalendars()
        {
            var dlg = new CalendarDialog(Settings.CalendarUrls);
            if (dlg.ShowDialog() != true) return;
            Settings.CalendarUrls = dlg.Urls;
            SaveSoon();
            Events = new List<CalEvent>(); CalError = null;
            if (dlg.Urls.Count > 0 && !State("events").Visible) SetVisible("events", true);
            RefreshCalendars();
        }

        public void Start()
        {
            LoadSettings();
            if (Settings.ThemeName == null) Settings.ThemeName = Theme.SystemPrefersDark() ? "dark" : "light";
            Theme.Dark = Settings.ThemeName == "dark";
            saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            saveTimer.Tick += delegate { saveTimer.Stop(); SaveNow(); };
            if (GlassOn) RefreshBackdrop();
            foreach (var id in Ids) if (State(id).Visible) ShowWidget(id);
            CreateTray();
            SystemEvents.UserPreferenceChanged += (s, e) =>
            {
                if (e.Category == UserPreferenceCategory.Desktop || e.Category == UserPreferenceCategory.General)
                    Application.Current.Dispatcher.BeginInvoke(new Action(WallpaperChangedSoon));
            };
            RefreshCalendars();
            var calTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
            calTimer.Tick += delegate { RefreshCalendars(); };
            calTimer.Start();
            SystemEvents.DisplaySettingsChanged += delegate
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate
                {
                    foreach (var w in windows.Values)
                        if (!OnScreen(w.Left, w.Top, w)) { var p = DefaultPos(w.Id); w.Left = p.X; w.Top = p.Y; }
                    WallpaperChangedSoon();
                }));
            };
            SaveNow();
        }

        // ---- settings
        void LoadSettings()
        {
            try { if (File.Exists(SettingsPath)) Settings = new JavaScriptSerializer().Deserialize<AppSettings>(File.ReadAllText(SettingsPath)); }
            catch (Exception ex)
            {
                // never let a bad read wipe the user's layout: keep a copy before defaults get saved over it
                Log("settings load failed: " + ex.Message);
                try { File.Copy(SettingsPath, IOPath.Combine(dir, "settings.backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json"), true); }
                catch { }
            }
            if (Settings == null)
            {
                Settings = new AppSettings
                {
                    Celsius = RegionInfo.CurrentRegion.IsMetric,
                    Clock24 = CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern.Contains("H")
                };
            }
            if (Settings.CalendarUrls == null) Settings.CalendarUrls = new List<string>();
            if (Settings.StockSymbols == null || Settings.StockSymbols.Count == 0) Settings.StockSymbols = new List<string> { "^GSPC", "^IXIC", "AAPL", "MSFT" };
            if (Settings.Widgets == null) Settings.Widgets = new Dictionary<string, WidgetState>();
            foreach (var id in Ids)
                if (!Settings.Widgets.ContainsKey(id)) Settings.Widgets[id] = new WidgetState { Visible = true };
        }

        public WidgetState State(string id) { return Settings.Widgets[id]; }

        public void SaveSoon()
        {
            if (!Persist || saveTimer == null) return;
            saveTimer.Stop(); saveTimer.Start();
        }

        readonly object saveGate = new object();

        public void SaveNow()
        {
            if (!Persist) return;
            try
            {
                Directory.CreateDirectory(dir);
                string tmp = SettingsPath + ".tmp";
                lock (saveGate)
                {
                    File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(Settings));
                    if (File.Exists(SettingsPath)) File.Replace(tmp, SettingsPath, null);   // atomic swap: never a moment with no file
                    else File.Move(tmp, SettingsPath);
                }
            }
            catch (Exception ex) { Log("settings save failed: " + ex.Message); }
        }

        public void Log(string msg)
        {
            try { Directory.CreateDirectory(dir); File.AppendAllText(IOPath.Combine(dir, "error.log"), DateTime.Now.ToString("s") + "  " + msg + Environment.NewLine); }
            catch { }
        }

        // ---- widgets
        public WidgetWindow CreateWidget(string id)
        {
            switch (id)
            {
                case "clock": return new ClockWidget(this);
                case "calendar": return new CalendarWidget(this);
                case "weather": return new WeatherWidget(this);
                case "system": return new SystemWidget(this);
                case "music": return new NowPlayingWidget(this);
                case "stocks": return new StocksWidget(this);
                case "events": return new UpNextWidget(this);
                case "visualizer": return new VisualizerWidget(this);
                default: return new NotesWidget(this);
            }
        }

        public const double LayoutW = 3 * 356 + 2 * 16, LayoutH = 3 * 170 + 2 * 16;

        public static Point DefaultPos(string id)
        {
            // Layout in the top-right of the screen:  [Clock][Calendar][ Weather  ][ Now Playing ]
            //                                         [ System Stats ][  Notes   ][   Stocks    ]
            //                                         [   Up Next    ][Visualizer]
            var wa = SystemParameters.WorkArea;
            double gap = Magnet.Gap, s = 170, m = 356;
            double x0 = Math.Max(wa.Left + Magnet.Margin, wa.Right - Magnet.Margin - LayoutW), y0 = wa.Top + Magnet.Margin;
            double cx = 0, cy = 0, row = s + gap, col = m + gap;
            switch (id)
            {
                case "calendar": cx = s + gap; break;
                case "weather": cx = col; break;
                case "music": cx = 2 * col; break;
                case "system": cy = row; break;
                case "notes": cx = col; cy = row; break;
                case "stocks": cx = 2 * col; cy = row; break;
                case "events": cy = 2 * row; break;
                case "visualizer": cx = col; cy = 2 * row; break;
            }
            return new Point(x0 + cx - WidgetWindow.Pad, y0 + cy - WidgetWindow.Pad);
        }

        // ---- magnetic placement
        GuideOverlay guides;

        List<Rect> OtherCards(WidgetWindow me)
        {
            return windows.Values.Where(w => w != me && w.IsVisible).Select(w => w.CardRect).ToList();
        }

        // work area (taskbar excluded) of the monitor under a point, in WPF units
        static Rect WorkAreaAt(Point dip, Visual v)
        {
            var src = v != null ? PresentationSource.FromVisual(v) : null;
            if (src == null || src.CompositionTarget == null) return SystemParameters.WorkArea;
            var toDev = src.CompositionTarget.TransformToDevice;
            var fromDev = src.CompositionTarget.TransformFromDevice;
            var dev = toDev.Transform(dip);
            var wa = WF.Screen.FromPoint(new SD.Point((int)dev.X, (int)dev.Y)).WorkingArea;
            return new Rect(fromDev.Transform(new Point(wa.Left, wa.Top)), fromDev.Transform(new Point(wa.Right, wa.Bottom)));
        }

        public Point SnapWhileDragging(WidgetWindow me, Rect card)
        {
            var wa = WorkAreaAt(new Point(card.X + card.Width / 2, card.Y + card.Height / 2), me);
            var s = Magnet.Snap(card, OtherCards(me), wa);
            if (guides == null) guides = new GuideOverlay();
            if (s.Guides.Count > 0) guides.ShowGuides(s.Guides); else guides.Clear();
            return new Point(s.X, s.Y);
        }

        public double SnapScale(WidgetWindow me, double desired, double startScale)
        {
            var card = me.CardRect;
            var wa = WorkAreaAt(new Point(card.X + 10, card.Y + 10), me);
            var lines = new List<Rect>();
            double s = Magnet.SnapScale(card.TopLeft, me.BaseW, me.BaseH, desired, startScale, WidgetWindow.MinScale, WidgetWindow.MaxScale, OtherCards(me), wa, lines);
            if (guides == null) guides = new GuideOverlay();
            if (lines.Count > 0) guides.ShowGuides(lines); else guides.Clear();
            return s;
        }

        public void EndResize(WidgetWindow me)
        {
            if (guides != null) guides.Clear();
            State(me.Id).Scale = me.Scale;
            SavePosition(me);
        }

        // ---- glass
        public void SetGlass(bool on)
        {
            Settings.Glass = on;
            if (on && Backdrop.Image == null) RefreshBackdrop();
            RebuildAll();
            SaveSoon();
        }

        void RefreshBackdrop()
        {
            try { Backdrop.FromWallpaper(); }
            catch (Exception ex) { Log("wallpaper: " + ex.Message); }
        }

        DispatcherTimer wallpaperTimer;
        void WallpaperChangedSoon()
        {
            if (wallpaperTimer == null)
            {
                wallpaperTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
                wallpaperTimer.Tick += delegate
                {
                    wallpaperTimer.Stop();
                    if (!GlassOn) return;
                    RefreshBackdrop();
                    foreach (var w in windows.Values) w.UpdateGlass();
                };
            }
            wallpaperTimer.Stop(); wallpaperTimer.Start();
        }

        public void DropWidget(WidgetWindow me)
        {
            if (guides != null) guides.Clear();
            var card = me.CardRect;
            var wa = WorkAreaAt(new Point(card.X + card.Width / 2, card.Y + card.Height / 2), me);
            var p = Magnet.Settle(card, OtherCards(me), wa);
            me.AnimateTo(p.X - WidgetWindow.Pad, p.Y - WidgetWindow.Pad, delegate { SavePosition(me); });
        }

        static bool OnScreen(double x, double y, WidgetWindow w)
        {
            var vs = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            return vs.Contains(new Point(x + WidgetWindow.Pad + w.CardW / 2, y + WidgetWindow.Pad + w.CardH / 2));
        }

        // From a widget's right-click menu: bring a widget out, in the nearest open spot beside `near`.
        public void AddWidget(string id, WidgetWindow near)
        {
            if (windows.ContainsKey(id)) return;
            State(id).Visible = true;
            ShowWidget(id, delegate(WidgetWindow w)
            {
                var me = near.CardRect;
                var size = new Size(w.CardW, w.CardH);
                var wa = WorkAreaAt(new Point(me.X + me.Width / 2, me.Y + me.Height / 2), near);
                var spot = Magnet.FreeSpotNear(me, size, OtherCards(w), wa);
                SavePosition(w, spot.X - WidgetWindow.Pad, spot.Y - WidgetWindow.Pad);
                return new Point(spot.X - WidgetWindow.Pad, spot.Y - WidgetWindow.Pad);
            }, true);
            SaveSoon();
        }

        void ShowWidget(string id) { ShowWidget(id, null, false); }

        void ShowWidget(string id, Func<WidgetWindow, Point> place, bool fadeIn)
        {
            if (windows.ContainsKey(id)) return;
            var w = CreateWidget(id);
            var st = State(id);
            w.Scale = st.Scale >= WidgetWindow.MinScale && st.Scale <= WidgetWindow.MaxScale ? st.Scale : 1;
            w.ApplyScale();
            Point p = st.Placed ? new Point(st.X, st.Y) : DefaultPos(id);
            if (!OnScreen(p.X, p.Y, w)) p = DefaultPos(id);
            if (place != null) p = place(w);
            w.Left = p.X; w.Top = p.Y;
            if (fadeIn)
            {
                w.Opacity = 0;
                w.Loaded += delegate { w.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, TimeSpan.FromMilliseconds(260))); };
            }
            w.Rebuild();
            w.Closed += delegate
            {
                windows.Remove(id);
                // If Explorer restarts, the desktop window that owns us is destroyed and takes the widget with it: bring it back.
                if (!exiting && State(id).Visible) Later(TimeSpan.FromSeconds(3), delegate { if (!exiting && State(id).Visible) ShowWidget(id); });
            };
            windows[id] = w;
            w.Show();
        }

        static void Later(TimeSpan delay, Action a)
        {
            var t = new DispatcherTimer { Interval = delay };
            t.Tick += delegate { t.Stop(); a(); };
            t.Start();
        }

        public void SetVisible(string id, bool visible)
        {
            State(id).Visible = visible;
            if (visible) ShowWidget(id);
            else { WidgetWindow w; if (windows.TryGetValue(id, out w)) w.Close(); }
            SaveSoon();
        }

        public void SavePosition(WidgetWindow w) { SavePosition(w, w.Left, w.Top); }

        void SavePosition(WidgetWindow w, double x, double y)
        {
            var st = State(w.Id);
            st.X = x; st.Y = y; st.Placed = true;
            SaveSoon();
        }

        public void SetDark(bool dark)
        {
            Theme.Dark = dark;
            Settings.ThemeName = dark ? "dark" : "light";
            RebuildAll();
            SaveSoon();
        }

        public void RebuildAll() { foreach (var w in windows.Values) w.Rebuild(); }

        void ResetLayout()
        {
            foreach (var w in windows.Values)
            {
                var p = DefaultPos(w.Id);
                w.Scale = 1; w.ApplyScale();
                w.AnimateTo(p.X, p.Y, null);
                State(w.Id).Placed = false;
                State(w.Id).Scale = 1;
            }
            SaveSoon();
        }

        // ---- start with Windows
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static string ExePath { get { return System.Reflection.Assembly.GetExecutingAssembly().Location; } }

        static bool StartupEnabled()
        {
            try { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("DeskWidgets") != null; }
            catch { return false; }
        }

        void SetStartup(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue("DeskWidgets", "\"" + ExePath + "\"");
                    else k.DeleteValue("DeskWidgets", false);
                }
            }
            catch (Exception ex) { MessageBox.Show("Couldn't change the startup setting:\n" + ex.Message, "Desk Widgets"); }
        }

        // ---- tray icon
        void CreateTray()
        {
            tray = new WF.NotifyIcon { Icon = MakeTrayIcon(), Text = "Desk Widgets", Visible = true };
            var menu = new WF.ContextMenuStrip();
            BuildTrayMenu(menu);
            menu.Opening += (s, e) => { BuildTrayMenu(menu); e.Cancel = false; };
            tray.ContextMenuStrip = menu;
            tray.MouseUp += (s, e) =>
            {
                if (e.Button != WF.MouseButtons.Left) return;
                var mi = typeof(WF.NotifyIcon).GetMethod("ShowContextMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (mi != null) mi.Invoke(tray, null);
            };
        }

        void BuildTrayMenu(WF.ContextMenuStrip m)
        {
            m.Items.Clear();
            var title = new WF.ToolStripMenuItem("Desk Widgets") { Enabled = false };
            m.Items.Add(title);
            m.Items.Add(new WF.ToolStripSeparator());
            foreach (var id in Ids)
            {
                string cid = id;
                var it = new WF.ToolStripMenuItem(Name(id)) { Checked = State(id).Visible };
                it.Click += delegate { SetVisible(cid, !State(cid).Visible); };
                m.Items.Add(it);
            }
            m.Items.Add(new WF.ToolStripSeparator());
            var cal = new WF.ToolStripMenuItem(HasCalendars ? "Calendar Links…" : "Connect Google Calendar…");
            cal.Click += delegate { PromptCalendars(); };
            m.Items.Add(cal);
            var glass = new WF.ToolStripMenuItem("Glass Background") { Checked = GlassOn };
            glass.Click += delegate { SetGlass(!GlassOn); };
            m.Items.Add(glass);
            var dark = new WF.ToolStripMenuItem("Dark Mode") { Checked = Theme.Dark };
            dark.Click += delegate { SetDark(!Theme.Dark); };
            m.Items.Add(dark);
            var reset = new WF.ToolStripMenuItem("Reset Layout");
            reset.Click += delegate { ResetLayout(); };
            m.Items.Add(reset);
            var startup = new WF.ToolStripMenuItem("Start with Windows") { Checked = StartupEnabled() };
            startup.Click += delegate { SetStartup(!StartupEnabled()); };
            m.Items.Add(startup);
            m.Items.Add(new WF.ToolStripSeparator());
            var quit = new WF.ToolStripMenuItem("Quit Desk Widgets");
            quit.Click += delegate { Exit(); };
            m.Items.Add(quit);
        }

        void Exit()
        {
            exiting = true;
            SaveNow();
            tray.Visible = false;
            tray.Dispose();
            Application.Current.Shutdown();
        }

        // four colored rounded tiles, drawn at the tray's icon size
        public static SD.Bitmap DrawLogo(int s)
        {
            var bmp = new SD.Bitmap(s, s);
            using (var g = SD.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SD.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(SD.Color.Transparent);
                float pad = s * 0.04f, gap = s * 0.1f, tile = (s - 2 * pad - gap) / 2f, r = tile * 0.3f;
                var colors = new[] { SD.Color.FromArgb(10, 132, 255), SD.Color.FromArgb(255, 159, 10), SD.Color.FromArgb(48, 209, 88), SD.Color.FromArgb(191, 90, 242) };
                for (int i = 0; i < 4; i++)
                {
                    float x = pad + (i % 2) * (tile + gap), y = pad + (i / 2) * (tile + gap);
                    using (var path = RoundRect(x, y, tile, tile, r))
                    using (var b = new SD.SolidBrush(colors[i]))
                        g.FillPath(b, path);
                }
            }
            return bmp;
        }

        static SD.Drawing2D.GraphicsPath RoundRect(float x, float y, float w, float h, float r)
        {
            var p = new SD.Drawing2D.GraphicsPath();
            float d = r * 2;
            p.AddArc(x, y, d, d, 180, 90);
            p.AddArc(x + w - d, y, d, d, 270, 90);
            p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            p.AddArc(x, y + h - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static SD.Icon MakeTrayIcon()
        {
            int s = Math.Max(16, WF.SystemInformation.SmallIconSize.Width);
            using (var bmp = DrawLogo(s))
            {
                IntPtr h = bmp.GetHicon();
                var icon = (SD.Icon)SD.Icon.FromHandle(h).Clone();
                Native.DestroyIcon(h);
                return icon;
            }
        }
    }

    // ------------------------------------------------------------------ preview image (DeskWidgets.exe --snapshot out.png [dark])
    static class Snapshot
    {
        public static void Render(string path, bool dark)
        {
            var host = new WidgetHost(false);
            host.Settings = new AppSettings
            {
                City = "San Francisco", Lat = 37.7749, Lon = -122.4194,
                NoteText = "Groceries: oat milk, coffee beans, lemons\nCall the dentist before Friday\nFinish the widget project ✓",
                CalendarUrls = new List<string> { "demo" },
                StockSymbols = new List<string> { "^GSPC", "^IXIC", "AAPL", "MSFT" },
                Widgets = new Dictionary<string, WidgetState>()
            };
            // sample events for the preview image
            var now = DateTime.Now;
            var nextHour = now.Date.AddHours(now.Hour + 1);
            var today = DateTime.Today;
            host.Events = new List<CalEvent>
            {
                new CalEvent { Title = "Design review", Location = "Zoom", Start = nextHour, End = nextHour.AddHours(1), Color = 0 },
                new CalEvent { Title = "Gym", Start = nextHour.AddHours(3), End = nextHour.AddHours(4), Color = 2 },
                new CalEvent { Title = "Mom's birthday", Start = today.AddDays(1), End = today.AddDays(2), AllDay = true, Color = 1 },
                new CalEvent { Title = "Dentist", Start = today.AddDays(3).AddHours(9.5), End = today.AddDays(3).AddHours(10.5), Color = 3 },
                new CalEvent { Title = "Team lunch", Start = today.AddDays(-2).AddHours(12), End = today.AddDays(-2).AddHours(13), Color = 0 },
            };
            Theme.Dark = dark;
            double m = 48, W = WidgetHost.LayoutW + 2 * m, H = WidgetHost.LayoutH + 2 * m;
            host.Settings.Glass = true;
            Action<DrawingContext> wall = delegate(DrawingContext dc) { DemoWallpaper(dc, W, H, dark); };
            Backdrop.Build(wall, new Rect(0, 0, W, H));
            var wallVisual = new DrawingVisual();
            using (var dc = wallVisual.RenderOpen()) wall(dc);
            var wallBmp = new RenderTargetBitmap((int)W, (int)H, 96, 96, PixelFormats.Pbgra32);
            wallBmp.Render(wallVisual);
            var canvas = new Canvas { Width = W, Height = H, Background = new ImageBrush(wallBmp) };
            var origin = WidgetHost.DefaultPos("clock");
            foreach (var id in WidgetHost.Ids)
            {
                var w = host.CreateWidget(id);
                var p = WidgetHost.DefaultPos(id);
                w.Left = m + p.X - origin.X - WidgetWindow.Pad;
                w.Top = m + p.Y - origin.Y - WidgetWindow.Pad;
                var ww = w as WeatherWidget;
                if (ww != null) ww.LoadNow();
                var sw = w as StocksWidget;
                if (sw != null) sw.LoadNow();
                var np = w as NowPlayingWidget;
                if (np != null) np.Demo("Neon Skyline", "Lumen Avenue", DemoArt());
                var vz = w as VisualizerWidget;
                if (vz != null) vz.Demo();
                w.Rebuild();
                w.UpdateGlass();
                var root = (FrameworkElement)w.Content;
                w.Content = null;
                Canvas.SetLeft(root, w.Left);
                Canvas.SetTop(root, w.Top);
                canvas.Children.Add(root);
            }
            canvas.Measure(new Size(W, H));
            canvas.Arrange(new Rect(0, 0, W, H));
            canvas.UpdateLayout();
            var rtb = new RenderTargetBitmap((int)(W * 2), (int)(H * 2), 192, 192, PixelFormats.Pbgra32);
            rtb.Render(canvas);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(path)) enc.Save(fs);
        }

        // a colourful made-up wallpaper, so the glass has something to blur
        static void DemoWallpaper(DrawingContext dc, double W, double H, bool dark)
        {
            dc.DrawRectangle(dark ? UI.Grad("#FF101A3A", "#FF2A1240") : UI.Grad("#FF7FB8F5", "#FFE4C1F5"), null, new Rect(0, 0, W, H));
            var blobs = dark
                ? new[] { "#CC2E6BFF", "#CCFF3D7F", "#B300C2A8", "#CCFF9F0A", "#B39B5CFF" }
                : new[] { "#CC4F9CFF", "#CCFF7AA2", "#B33FE0C0", "#CCFFC145", "#B3B07CFF" };
            double[,] pos = { { 0.12, 0.2, 0.22 }, { 0.55, 0.15, 0.2 }, { 0.85, 0.6, 0.26 }, { 0.3, 0.8, 0.2 }, { 0.68, 0.9, 0.16 } };
            for (int i = 0; i < blobs.Length; i++)
            {
                var c = ((SolidColorBrush)UI.Hex(blobs[i])).Color;
                var g = new RadialGradientBrush(c, Color.FromArgb(0, c.R, c.G, c.B));
                double r = pos[i, 2] * Math.Max(W, H);
                dc.DrawEllipse(g, null, new Point(pos[i, 0] * W, pos[i, 1] * H), r, r);
            }
        }

        // a made-up "album cover" for the preview
        static BitmapSource DemoArt()
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(UI.Grad("#FFFF5E62", "#FF6A3093"), null, new Rect(0, 0, 300, 300));
                dc.DrawEllipse(UI.Hex("#66FFD27F"), null, new Point(210, 95), 70, 70);
                var hills = new StreamGeometry();
                using (var g = hills.Open())
                {
                    g.BeginFigure(new Point(0, 300), true, true);
                    g.LineTo(new Point(0, 215), true, false);
                    g.BezierTo(new Point(80, 170), new Point(150, 250), new Point(300, 190), true, false);
                    g.LineTo(new Point(300, 300), true, false);
                }
                dc.DrawGeometry(UI.Hex("#B31B1035"), null, hills);
            }
            var rtb = new RenderTargetBitmap(300, 300, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            if (args.Length >= 2 && args[0] == "--snapshot")
            {
                new Application();
                Snapshot.Render(args[1], args.Length > 2 && args[2] == "dark");
                return 0;
            }
            if (args.Length >= 2 && args[0] == "--audiotest")
            {
                // self-check: spectrum of known tones, then 3 s of live loopback levels
                var sb = new System.Text.StringBuilder();
                foreach (var f in new[] { 60, 1000, 8000 })
                {
                    var s = new float[Spectrum.N];
                    for (int i = 0; i < s.Length; i++) s[i] = (float)(0.5 * Math.Sin(2 * Math.PI * f * i / 48000.0));
                    var b = Spectrum.Bands(s, 48000, 30);
                    int max = 0; for (int i = 1; i < b.Length; i++) if (b[i] > b[max]) max = i;
                    sb.AppendLine(string.Format("{0,5} Hz -> peak band {1} of 30 (level {2:N2})", f, max, b[max]));
                }
                var cap = new LoopbackCapture();
                cap.Start();
                var buf = new float[Spectrum.N];
                for (int k = 0; k < 6; k++)
                {
                    Thread.Sleep(500);
                    cap.Copy(buf);
                    sb.AppendLine(string.Format("t={0:N1}s rate {1} rms {2:N4} err '{3}'", (k + 1) * 0.5, cap.SampleRate, Spectrum.Rms(buf), cap.LastError));
                }
                cap.Stop();
                File.WriteAllText(args[1], sb.ToString());
                return 0;
            }

            bool created;
            var mutex = new Mutex(true, @"Local\DeskWidgets.SingleInstance", out created);
            if (!created)
            {
                MessageBox.Show("Desk Widgets is already running.\n\nLook for its icon (four colored squares) in the system tray, near the clock.", "Desk Widgets");
                return 0;
            }

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
            var host = new WidgetHost(true);
            app.DispatcherUnhandledException += (s, e) => { host.Log(e.Exception.ToString()); e.Handled = true; };
            app.SessionEnding += delegate { host.SaveNow(); };             // shutdown / restart / sign out
            AppDomain.CurrentDomain.ProcessExit += delegate { host.SaveNow(); };
            host.Start();
            app.Run();
            GC.KeepAlive(mutex);
            return 0;
        }
    }
}
