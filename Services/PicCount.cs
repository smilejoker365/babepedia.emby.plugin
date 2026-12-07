using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// 每个演员在 babepedia 上有几张照片（1-4）。抓图时记住，下次就不必为了确认
    /// 「还有没有第 2/3/4 张」再发一遍注定 404 的请求。
    /// </summary>
    public static class PicCount
    {
        public static string Path => Paths.Cache("babepedia-pic-count.json");

        public static int Get(string name)
        {
            var key = (name ?? string.Empty).Trim();
            if (key.Length == 0) return 0;
            try
            {
                var map = MiniJson.FlatFile(Path);
                string raw;
                if (map.TryGetValue(key, out raw))
                {
                    int n;
                    if (int.TryParse(raw, out n) && n >= 0 && n <= 4) return n;
                }
            }
            catch (Exception)
            {
            }

            return 0;
        }

        public static void Set(string name, int count)
        {
            var key = (name ?? string.Empty).Trim();
            if (key.Length == 0) return;
            if (count < 0) count = 0;
            if (count > 4) count = 4;

            try
            {
                var map = MiniJson.FlatFile(Path);
                map[key] = count.ToString();
                var sb = new StringBuilder();
                sb.Append("{\n");
                var first = true;
                foreach (var kv in map)
                {
                    if (!first) sb.Append(",\n");
                    first = false;
                    sb.Append("  \"").Append(MiniJson.Escape(kv.Key)).Append("\": \"").Append(MiniJson.Escape(kv.Value)).Append('"');
                }
                sb.Append("\n}\n");

                var dir = System.IO.Path.GetDirectoryName(Path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(Path, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }
    }
}
