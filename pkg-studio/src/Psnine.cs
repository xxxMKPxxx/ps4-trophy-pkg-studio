using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace PkgStudio
{
    /// <summary>
    /// psnine.com（奖杯百科）个人奖杯页时间轴解析与匹配（规则参考 Trophy Unlocker Pro Form7）：
    ///   链接形如 https://www.psnine.com/psngame/25224?psnid=XXXX，/psngame/ 编号对应 NPWR25224_00。
    ///   只取网页上「已获得」的杯（图片带 imbg earned 且解析出 tips 时间），时间精确到分钟。
    ///   两轮匹配：先按奖杯名完全一致，剩下按页面 #编号（trophyid + 1）且等级一致。
    ///   同一分钟内的多个杯按 trophyid 顺序分配 0,1,2… 秒、白金排最后，避免时间倒挂。
    ///   最后对全部匹配时间做统一的偏移（正数向后推迟、负数向前提前），并限制在合法时间窗内。
    /// </summary>
    internal static class Psnine
    {
        public static readonly DateTime MinTime = new DateTime(2013, 11, 15, 0, 0, 0);

        public sealed class WebTrophy
        {
            public string Name;
            public bool Earned;
            public DateTime? Time;
            public int Number;   // 页面 tr id，1 起
            public int Grade;    // 1=白金 2=金 3=银 4=铜
        }

        public sealed class LocalItem
        {
            public int TrophyId;
            public int Grade;
            public string Name;
            public bool Unlocked;
        }

        public sealed class MatchStats
        {
            public int ByName;
            public int ByNumber;
            public int Applied;
            public int LockedSkipped;
            public int PlatinumSkipped;
            public int NoTimeOrUnmatched;
            public int GradeMismatch;
            public int Clamped;
        }

        public static string ExtractGameNumber(string url)
        {
            Match m = Regex.Match(url ?? "", @"/psngame/(\d+)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : null;
        }

        public static string FetchUrl(string url)
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) PkgStudio";
            request.Timeout = 20000;
            request.ReadWriteTimeout = 20000;
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (Stream stream = response.GetResponseStream())
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        public static List<WebTrophy> Parse(string html)
        {
            List<WebTrophy> list = new List<WebTrophy>();
            MatchCollection rows = Regex.Matches(html ?? "", @"<tr id=""(\d+)"" class=""trophy"">(.*?)</tr>", RegexOptions.Singleline);
            foreach (Match row in rows)
            {
                string body = row.Groups[2].Value;
                Match nameMatch = Regex.Match(body,
                    @"<a href=""https://www\.psnine\.com/trophy/\d+"" class=""text-(platinum|gold|silver|bronze)"">([^<]+)</a>");
                if (!nameMatch.Success) continue;

                WebTrophy item = new WebTrophy();
                int number;
                item.Number = int.TryParse(row.Groups[1].Value, out number) ? number : 0;
                item.Grade = GradeFromWord(nameMatch.Groups[1].Value);
                item.Name = WebUtility.HtmlDecode(nameMatch.Groups[2].Value).Trim();
                item.Earned = body.IndexOf("imgbg earned", StringComparison.OrdinalIgnoreCase) >= 0;

                Match timeMatch = Regex.Match(body,
                    @"tips=""(\d{4})年"">\s*(\d{1,2})-(\d{1,2})<br\s*/?>(\d{1,2}):(\d{2})");
                if (item.Earned && timeMatch.Success)
                {
                    try
                    {
                        item.Time = new DateTime(
                            int.Parse(timeMatch.Groups[1].Value, CultureInfo.InvariantCulture),
                            int.Parse(timeMatch.Groups[2].Value, CultureInfo.InvariantCulture),
                            int.Parse(timeMatch.Groups[3].Value, CultureInfo.InvariantCulture),
                            int.Parse(timeMatch.Groups[4].Value, CultureInfo.InvariantCulture),
                            int.Parse(timeMatch.Groups[5].Value, CultureInfo.InvariantCulture),
                            0);
                    }
                    catch { item.Time = null; }
                }
                list.Add(item);
            }
            return list;
        }

        private static int GradeFromWord(string word)
        {
            switch ((word ?? "").ToLowerInvariant())
            {
                case "platinum": return 1;
                case "gold": return 2;
                case "silver": return 3;
                case "bronze": return 4;
                default: return 0;
            }
        }

        /// <summary>匹配网页时间并加整体偏移，返回 本地 trophyid → 新时间（本机时区）。</summary>
        public static Dictionary<int, DateTime> MatchAndOffset(List<WebTrophy> list, IList<LocalItem> local,
            bool includePlatinum, TimeSpan offset, out MatchStats stats)
        {
            stats = new MatchStats();
            Dictionary<int, DateTime> result = new Dictionary<int, DateTime>();
            if (list == null || local == null || local.Count == 0) return result;

            bool[] used = new bool[list.Count];
            DateTime?[] assigned = new DateTime?[local.Count];

            // 第一轮：奖杯名完全一致（等级不冲突）
            Dictionary<string, int> byTitle = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < list.Count; i++)
            {
                string key = (list[i].Name ?? "").Trim();
                if (key.Length == 0 || byTitle.ContainsKey(key)) continue;
                byTitle[key] = i;
            }
            for (int i = 0; i < local.Count; i++)
            {
                string key = (local[i].Name ?? "").Trim();
                int wi;
                if (key.Length == 0 || !byTitle.TryGetValue(key, out wi) || used[wi] || !list[wi].Time.HasValue) continue;
                if (!GradeOk(list[wi].Grade, local[i].Grade)) continue;
                assigned[i] = list[wi].Time;
                used[wi] = true;
                stats.ByName++;
            }

            // 第二轮：页面 #编号 == trophyid + 1，且等级一致
            for (int i = 0; i < local.Count; i++)
            {
                if (assigned[i].HasValue) continue;
                for (int k = 0; k < list.Count; k++)
                {
                    if (used[k] || !list[k].Time.HasValue || list[k].Number != local[i].TrophyId + 1) continue;
                    if (!GradeOk(list[k].Grade, local[i].Grade)) { stats.GradeMismatch++; break; }
                    assigned[i] = list[k].Time;
                    used[k] = true;
                    stats.ByNumber++;
                    break;
                }
            }

            // 先决定哪些行会真正写入（未解锁 / 白金排除的行不占分钟内的秒位）
            bool[] willWrite = new bool[local.Count];
            for (int i = 0; i < local.Count; i++)
            {
                if (!assigned[i].HasValue) { stats.NoTimeOrUnmatched++; continue; }
                if (!local[i].Unlocked) { stats.LockedSkipped++; continue; }
                if (!includePlatinum && local[i].Grade == 1) { stats.PlatinumSkipped++; continue; }
                willWrite[i] = true;
            }

            // 同分钟分组分配秒数：非白金按 trophyid 排序在前，白金在最后，避免倒挂
            int[] seconds = new int[local.Count];
            Dictionary<long, List<int>> minutes = new Dictionary<long, List<int>>();
            for (int i = 0; i < local.Count; i++)
            {
                if (!willWrite[i]) continue;
                long key = assigned[i].Value.Ticks / TimeSpan.TicksPerMinute;
                List<int> bucket;
                if (!minutes.TryGetValue(key, out bucket)) { bucket = new List<int>(); minutes[key] = bucket; }
                bucket.Add(i);
            }
            foreach (KeyValuePair<long, List<int>> kv in minutes)
            {
                List<int> plain = new List<int>();
                List<int> platinum = new List<int>();
                foreach (int i in kv.Value)
                {
                    if (local[i].Grade == 1) platinum.Add(i); else plain.Add(i);
                }
                plain.Sort(delegate (int a, int b) { return local[a].TrophyId.CompareTo(local[b].TrophyId); });
                platinum.Sort(delegate (int a, int b) { return local[a].TrophyId.CompareTo(local[b].TrophyId); });
                int n = 0;
                foreach (int i in plain) { seconds[i] = Math.Min(n, 59); n++; }
                foreach (int i in platinum) { seconds[i] = Math.Min(n, 59); n++; }
            }

            DateTime maxTime = DateTime.Now;
            for (int i = 0; i < local.Count; i++)
            {
                if (!willWrite[i]) continue;
                DateTime dt = assigned[i].Value.AddSeconds(seconds[i]).Add(offset);
                DateTime clamped = ClampTime(dt, maxTime);
                if (clamped != dt) stats.Clamped++;
                result[local[i].TrophyId] = clamped;
                stats.Applied++;
            }
            return result;
        }

        private static bool GradeOk(int a, int b) { return a == 0 || b == 0 || a == b; }

        public static DateTime ClampTime(DateTime dt, DateTime maxTime)
        {
            if (dt < MinTime) return MinTime;
            if (dt > maxTime) return maxTime;
            return dt;
        }
    }
}
