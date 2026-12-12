using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// 每个演员选中的 babepedia 照片序号（1-4），默认第 1 张。
    /// 重裁、补全、手动切换都按这个序号取图，这样换过的照片不会被下一轮覆盖回去。
    /// </summary>
    public static class PhotoChoice
    {
        public static string Path => Paths.Cache("babepedia-photo-choice.json");

        public static Dictionary<string, int> Load()
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var kv in MiniJson.FlatFile(Path))
                {
                    int v;
                    if (int.TryParse((kv.Value ?? string.Empty).Trim(), out v) && v >= 1 && v <= 4)
                    {
                        var k = (kv.Key ?? string.Empty).Trim();
                        if (k.Length > 0) map[k] = v;
                    }
                }
            }
            catch (Exception)
            {
            }

            return map;
        }

        /// <summary>用户手动选过没有（没选过才允许自动挑图）。</summary>
        public static bool Has(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            return Load().ContainsKey(name.Trim());
        }

        public static int Get(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return 1;
            int v;
            return Load().TryGetValue(name.Trim(), out v) ? v : 1;
        }

        public static void Clear(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            try
            {
                var map = Load();
                var key = map.Keys.FirstOrDefault(k => string.Equals(k, name.Trim(), StringComparison.OrdinalIgnoreCase));
                if (key == null) return;
                map.Remove(key);

                var sb = new StringBuilder();
                sb.Append("{\n");
                var first = true;
                foreach (var kv in map)
                {
                    if (!first) sb.Append(",\n");
                    first = false;
                    sb.Append("  \"").Append(MiniJson.Escape(kv.Key)).Append("\": ").Append(kv.Value);
                }
                sb.Append("\n}\n");

                var path = Path;
                var dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }

        public static void Set(string name, int index)
        {
            if (string.IsNullOrWhiteSpace(name) || index < 1 || index > 4) return;
            var map = Load();
            map[name.Trim()] = index;

            try
            {
                var sb = new StringBuilder();
                sb.Append("{\n");
                var first = true;
                foreach (var kv in map)
                {
                    if (!first) sb.Append(",\n");
                    first = false;
                    sb.Append("  \"").Append(MiniJson.Escape(kv.Key)).Append("\": ").Append(kv.Value);
                }
                sb.Append("\n}\n");

                var path = Path;
                var dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }
    }
}
