using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// 网址校验结果缓存：同一个网址 30 天内不再重复打开 babepedia。
    /// 校验真的要开页面（还带全局限速），800 条跑一次要半小时；缓存后只查新增和改过的。
    /// </summary>
    public static class VerifyCache
    {
        // 校验一次要看一个页面，成本高；缓存长期有效，只有改了网址才会重查
        private static readonly TimeSpan Ttl = TimeSpan.FromDays(3650);
        private static readonly object Gate = new object();

        public static string Path => Paths.Cache("babepedia-verify-cache.json");

        /// <summary>命中且没过期返回 true；official 是当时记下的官网名。</summary>
        public static bool TryGet(string target, out string official)
        {
            official = null;
            var key = (target ?? string.Empty).Trim();
            if (key.Length == 0) return false;

            try
            {
                var map = MiniJson.FlatFile(Path);
                string raw;
                if (!map.TryGetValue(key, out raw) || string.IsNullOrEmpty(raw)) return false;

                var parts = raw.Split(new[] { '|' }, 3);
                if (parts.Length < 3) return false;

                long ticks;
                if (!long.TryParse(parts[2], out ticks)) return false;
                DateTime at;
                try { at = new DateTime(ticks, DateTimeKind.Utc); }
                catch (Exception) { return false; }

                if (DateTime.UtcNow - at > Ttl) return false;

                official = parts[1] ?? string.Empty;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static void Put(string target, string official)
        {
            var key = (target ?? string.Empty).Trim();
            if (key.Length == 0) return;

            try
            {
                lock (Gate)
                {
                    var map = MiniJson.FlatFile(Path);
                    map[key] = "1|" + (official ?? string.Empty) + "|" + DateTime.UtcNow.Ticks;

                    // 太多了就只留最近 5 万条（每条约 100 字节，5 万条也就 5MB）
                    if (map.Count > 50000)
                    {
                        var byTime = new List<KeyValuePair<string, long>>();
                        foreach (var kv in map)
                        {
                            long ts = 0;
                            var parts = (kv.Value ?? string.Empty).Split(new[] { '|' }, 3);
                            if (parts.Length >= 3) long.TryParse(parts[2], out ts);
                            byTime.Add(new KeyValuePair<string, long>(kv.Key, ts));
                        }
                        byTime.Sort((a, b) => b.Value.CompareTo(a.Value));

                        var keep = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (var i = 0; i < byTime.Count && i < 50000; i++)
                        {
                            keep[byTime[i].Key] = map[byTime[i].Key];
                        }
                        map = keep;
                    }

                    var sb = new StringBuilder();
                    sb.Append("{\n");
                    var first = true;
                    foreach (var kv in map)
                    {
                        if (!first) sb.Append(",\n");
                        first = false;
                        sb.Append("  \"").Append(MiniJson.Escape(kv.Key)).Append("\": \"")
                          .Append(MiniJson.Escape(kv.Value)).Append('"');
                    }
                    sb.Append("\n}\n");

                    var dir = System.IO.Path.GetDirectoryName(Path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(Path, sb.ToString(), new UTF8Encoding(false));
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
