using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// Emby 演员名 -> babepedia 名字或资料页网址 的对照表。
    /// 文件就是 { "Lena Anderson": "https://www.babepedia.com/babe/Blaire_Ivory" } 这种扁平 JSON，
    /// 网页上改完立即写回，解析时每次都重新读，不需要重启 Emby。
    /// </summary>
    public static class NameMap
    {
        public static string DefaultPath => Paths.Config("babepedia-overrides.json");

        public static string Path
        {
            get
            {
                try
                {
                    var p = Plugin.Instance == null ? null : Plugin.Instance.Configuration.OverridesPath;
                    if (!string.IsNullOrWhiteSpace(p)) return p;
                }
                catch (Exception)
                {
                }

                return DefaultPath;
            }
        }

        public static Dictionary<string, string> Load()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var kv in MiniJson.FlatFile(Path))
                {
                    var k = (kv.Key ?? string.Empty).Trim();
                    var v = (kv.Value ?? string.Empty).Trim();
                    if (k.Length == 0 || v.Length == 0) continue;
                    map[k] = v;
                }
            }
            catch (Exception)
            {
            }

            return map;
        }

        public static void Save(IDictionary<string, string> map)
        {
            var list = (map ?? new Dictionary<string, string>())
                .Where(x => !string.IsNullOrWhiteSpace(x.Key) && !string.IsNullOrWhiteSpace(x.Value))
                .Select(x => new KeyValuePair<string, string>(x.Key.Trim(), x.Value.Trim()))
                .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var sb = new StringBuilder();
            sb.Append("{\n");
            for (var i = 0; i < list.Count; i++)
            {
                sb.Append("  \"").Append(MiniJson.Escape(list[i].Key)).Append("\": \"")
                  .Append(MiniJson.Escape(list[i].Value)).Append("\"");
                if (i < list.Count - 1) sb.Append(',');
                sb.Append('\n');
            }

            sb.Append("}\n");

            var path = Path;
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        /// <summary>
        /// 没有映射时补一条「演员名 -> 资料页地址」，已有映射（含忽略大小写/标点的等价项）就不动。
        /// 返回是否真的新增。
        /// </summary>
        /// <summary>从对照表里删掉某个演员（忽略大小写/标点的等价项一起删）。返回是否真的删了。</summary>
        public static bool Remove(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            try
            {
                var map = Load();
                var key = map.Keys.FirstOrDefault(k => string.Equals(k, name.Trim(), StringComparison.OrdinalIgnoreCase));
                if (key == null)
                {
                    // 名字写法有差异时再按等价比较找一次
                    var norm = BabepediaClient.Normalize(name);
                    key = map.Keys.FirstOrDefault(k => BabepediaClient.Normalize(k) == norm);
                }

                if (key == null) return false;
                map.Remove(key);
                Save(map);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool TryAdd(string name, string target)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(target)) return false;

            name = name.Trim();
            target = target.Trim();
            var map = Load();
            if (Lookup(map, name) != null) return false;

            map[name] = target;
            Save(map);
            return true;
        }

        /// <summary>按名字找映射值：先精确，再忽略大小写/标点，再试剥掉 -tmdb-xxx、(c.2021) 这类后缀。</summary>
        public static string Lookup(Dictionary<string, string> map, string name)
        {
            if (map == null || map.Count == 0 || string.IsNullOrWhiteSpace(name)) return null;

            var n = name.Trim();
            string v;
            if (map.TryGetValue(n, out v) && !string.IsNullOrWhiteSpace(v)) return v;

            var norm = BabepediaClient.Normalize(n);
            foreach (var cand in BabepediaClient.NameCandidates(n))
            {
                if (map.TryGetValue(cand, out v) && !string.IsNullOrWhiteSpace(v)) return v;
                var cn = BabepediaClient.Normalize(cand);
                if (cn.Length == 0) continue;
                foreach (var kv in map)
                {
                    if (BabepediaClient.Normalize(kv.Key) == cn) return kv.Value;
                }
            }

            foreach (var kv in map)
            {
                if (norm.Length > 0 && BabepediaClient.Normalize(kv.Key) == norm) return kv.Value;
            }

            return null;
        }
    }
}
