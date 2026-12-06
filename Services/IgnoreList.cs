using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// 忽略名单：确定不要的演员（男演员、厂牌、刮错的假名）记在这里，
    /// 待补列表不再显示，插件也不会再给他们补资料。
    /// </summary>
    public static class IgnoreList
    {
        public const string DefaultPath = "/var/lib/emby/plugins/configurations/babepedia-ignore.json";

        public static HashSet<string> Load()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var kv in MiniJson.FlatFile(DefaultPath))
                {
                    var k = (kv.Key ?? string.Empty).Trim();
                    if (k.Length > 0) set.Add(k);
                }
            }
            catch (Exception)
            {
            }

            return set;
        }

        public static void Save(IEnumerable<string> names)
        {
            var list = (names ?? Enumerable.Empty<string>())
                .Select(x => (x ?? string.Empty).Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var sb = new StringBuilder();
            sb.Append("{\n");
            for (var i = 0; i < list.Count; i++)
            {
                sb.Append("  \"").Append(MiniJson.Escape(list[i])).Append("\": \"true\"");
                if (i < list.Count - 1) sb.Append(',');
                sb.Append('\n');
            }

            sb.Append("}\n");

            var dir = Path.GetDirectoryName(DefaultPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(DefaultPath, sb.ToString(), new UTF8Encoding(false));
        }

        public static bool Contains(string name)
        {
            return Contains(Load(), name);
        }

        public static bool Contains(HashSet<string> set, string name)
        {
            if (set == null || set.Count == 0 || string.IsNullOrWhiteSpace(name)) return false;
            if (set.Contains(name.Trim())) return true;

            var norm = BabepediaClient.Normalize(name);
            foreach (var x in set)
            {
                if (BabepediaClient.Normalize(x) == norm) return true;
            }

            return false;
        }
    }
}
