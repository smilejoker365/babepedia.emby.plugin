using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// 用户已经确认「babepedia 上没有这个人」的演员：在对照表里删掉条目时自动记下来。
    /// 「还没有 babepedia 页面的演员」名单会跳过这些名字，避免下次读取后「一键补全网址」
    /// 又按名字规律编出一个不存在的网址填进对照表。要放回名单可以在页面上一键恢复。
    /// </summary>
    public static class NoPageDismiss
    {
        public static string Path => Paths.Cache("babepedia-nopage-dismissed.json");

        private static string Key(string name)
        {
            return (name ?? string.Empty).Trim();
        }

        public static HashSet<string> Load()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var k in MiniJson.FlatFile(Path).Keys)
                {
                    var key = Key(k);
                    if (key.Length > 0) set.Add(key);
                }
            }
            catch (Exception)
            {
            }

            return set;
        }

        public static bool Contains(HashSet<string> set, string name)
        {
            if (set == null) return false;
            var key = Key(name);
            return key.Length > 0 && set.Contains(key);
        }

        public static void Add(string name)
        {
            var key = Key(name);
            if (key.Length == 0) return;
            var set = Load();
            set.Add(key);
            Save(set);
        }

        public static void Remove(string name)
        {
            var key = Key(name);
            if (key.Length == 0) return;
            var set = Load();
            if (!set.Remove(key)) return;
            Save(set);
        }

        public static int ClearAll()
        {
            var set = Load();
            Save(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return set.Count;
        }

        private static void Save(HashSet<string> set)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            var first = true;
            foreach (var name in set)
            {
                if (!first) sb.Append(",\n");
                first = false;
                sb.Append("  \"").Append(MiniJson.Escape(name)).Append("\": \"1\"");
            }
            sb.Append("\n}\n");

            try
            {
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
