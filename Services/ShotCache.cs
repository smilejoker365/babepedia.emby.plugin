using System;
using System.IO;
using System.Threading;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// babepedia 头像的本地缓存：按「演员名 + 第几张」存原始字节，先查缓存再抓。
    /// 缓存里永远放原图，裁剪在取用时按当前设置实时做，改参数立刻生效。
    /// </summary>
    public static class ShotCache
    {
        public static string Dir => Paths.Cache("babepedia-images");

        /// <summary>
        /// 取某位演员第 index 张图的原始字节；失败返回 null。
        /// 顺序：本地缓存 → 直接按名字拼 /pics/<名字>.jpg 取 → 才去抓资料页解析官方写法。
        /// 早期版本每次都先抓资料页，几百行对照表就是几百次页面请求，慢到没法用。
        /// </summary>
        public static byte[] Get(string name, int index, out string officialName)
        {
            officialName = name;
            if (string.IsNullOrWhiteSpace(name)) return null;
            if (index < 1) index = 1;

            try
            {
                var hit = ReadFile(name, index);
                if (hit != null) return hit;

                // 对照表里指定过资料页的：以官网校验名为准。括号里的内容（如「Jill Taylor (Pornstar)」）
                // 是 babepedia 用来区分同名不同人的，用 Emby 里的名字去猜会取到另一个人的照片。
                var mapped = MappedOfficialName(name);
                if (!string.IsNullOrWhiteSpace(mapped) && !string.Equals(mapped, name, StringComparison.Ordinal))
                {
                    officialName = mapped;
                    hit = ReadFile(mapped, index);
                    if (hit != null) return hit;

                    var mappedBytes = FetchPics(mapped, index);
                    if (mappedBytes != null)
                    {
                        SaveFile(mapped, index, mappedBytes);
                        return mappedBytes;
                    }
                }

                // 直接按当前写法取，绝大多数名字大小写本来就对
                var bytes = FetchPics(name, index);
                if (bytes != null)
                {
                    SaveFile(name, index, bytes);
                    return bytes;
                }

                // 取不到才解析官方写法（结果记住，下次不再抓页面）
                var official = ResolveOfficialName(name);
                if (string.IsNullOrWhiteSpace(official) || string.Equals(official, name, StringComparison.Ordinal)) return null;

                officialName = official;
                hit = ReadFile(official, index);
                if (hit != null) return hit;

                bytes = FetchPics(official, index);
                if (bytes == null) return null;
                SaveFile(official, index, bytes);
                return bytes;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static byte[] ReadFile(string name, int index)
        {
            try
            {
                var key = Safe(name);
                if (string.IsNullOrEmpty(key)) return null;

                var file = Path.Combine(Dir, key + "-" + index + ".jpg");
                if (File.Exists(file))
                {
                    var cached = File.ReadAllBytes(file);
                    if (cached.Length >= 2048) return cached;
                }

                // 旧版按原样保留空格写过一份，读的时候兜底认一下，下次写入会归到新键
                var legacy = LegacySafe(name);
                if (!string.Equals(legacy, key, StringComparison.Ordinal) && !string.IsNullOrEmpty(legacy))
                {
                    var old = Path.Combine(Dir, legacy + "-" + index + ".jpg");
                    if (File.Exists(old))
                    {
                        var cached = File.ReadAllBytes(old);
                        if (cached.Length >= 2048) return cached;
                    }
                }

                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void SaveFile(string name, int index, byte[] bytes)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var key = Safe(name);
                if (string.IsNullOrEmpty(key)) return;

                File.WriteAllBytes(Path.Combine(Dir, key + "-" + index + ".jpg"), bytes);

                // 空格版与下划线版是同一张图，只留一个文件，别把缓存和下载量翻倍
                var legacy = LegacySafe(name);
                if (!string.Equals(legacy, key, StringComparison.Ordinal) && !string.IsNullOrEmpty(legacy))
                {
                    var old = Path.Combine(Dir, legacy + "-" + index + ".jpg");
                    if (File.Exists(old))
                    {
                        try { File.Delete(old); } catch (Exception) { }
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private static byte[] FetchPics(string name, int index)
        {
            try
            {
                var suffix = index == 1 ? string.Empty : index.ToString();
                var url = "https://www.babepedia.com/pics/" + Uri.EscapeDataString(name) + suffix + ".jpg";
                var bytes = BabepediaClient.FetchImageAsync(url, CancellationToken.None).GetAwaiter().GetResult();
                return bytes != null && bytes.Length >= 2048 ? bytes : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string NamesPath => Paths.Cache("babepedia-official-names.json");

        /// <summary>
        /// 对照表里这位演员指定的资料页 → 官网校验名（优先读本地记下的，没有就按 slug 的空格写法）。
        /// 只用本地数据，不发请求，图路由上可以放心调用。
        /// </summary>
        private static string MappedOfficialName(string name)
        {
            try
            {
                var target = NameMap.Lookup(NameMap.Load(), name);
                if (string.IsNullOrWhiteSpace(target)) return null;

                var slug = BabepediaClient.ExtractSlug(target);
                if (string.IsNullOrWhiteSpace(slug)) return null;

                var names = MiniJson.FlatFile(NamesPath);
                string known;
                if (names.TryGetValue(slug, out known) && !string.IsNullOrWhiteSpace(known)) return known;
                if (names.TryGetValue(name, out known) && !string.IsNullOrWhiteSpace(known)) return known;

                // 资料页 slug 的空格写法就是 babepedia 的图片文件名（Jill_Taylor_(Pornstar) → Jill Taylor (Pornstar)）
                return slug.Replace('_', ' ').Trim();
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>记下「某个键 → 官网校验名」，抓图/重裁之后写一次，之后按名字取图不再猜。</summary>
        public static void RememberOfficial(string key, string official)
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(official)) return;
            if (string.Equals(key.Trim(), official.Trim(), StringComparison.Ordinal)) return;

            try
            {
                var names = MiniJson.FlatFile(NamesPath);
                string exist;
                if (names.TryGetValue(key, out exist) && string.Equals(exist, official, StringComparison.Ordinal)) return;

                names[key] = official.Trim();
                Directory.CreateDirectory(Path.GetDirectoryName(NamesPath));
                File.WriteAllText(NamesPath, WriteJson(names));
            }
            catch (Exception)
            {
            }
        }

        private static string WriteJson(System.Collections.Generic.Dictionary<string, string> map)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append('{');
            var first = true;
            foreach (var kv in map)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(MiniJson.Escape(kv.Key)).Append("\":\"").Append(MiniJson.Escape(kv.Value)).Append('"');
            }

            sb.Append('}');
            return sb.ToString();
        }

        /// <summary>名字 → 官网写法。命中过就不再抓资料页。</summary>
        private static string ResolveOfficialName(string name)
        {
            try
            {
                var map = MiniJson.FlatFile(NamesPath);
                string known;
                if (map.TryGetValue(name, out known) && !string.IsNullOrWhiteSpace(known)) return known;

                var profile = BabepediaClient.FetchAsync(name, CancellationToken.None).GetAwaiter().GetResult();
                if (profile == null || string.IsNullOrWhiteSpace(profile.Name)) return null;

                map[name] = profile.Name;
                Directory.CreateDirectory(Path.GetDirectoryName(NamesPath));
                File.WriteAllText(NamesPath, WriteJson(map));
                return profile.Name;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>按「图片名」（官方写法或 slug，可直接拼进 /pics/&lt;名字&gt;.jpg）取图并写缓存。</summary>
        public static byte[] GetPic(string picName, int index)
        {
            if (string.IsNullOrWhiteSpace(picName)) return null;
            if (index < 1) index = 1;

            var hit = ReadFile(picName, index);
            if (hit != null) return hit;

            var bytes = FetchPics(picName, index);
            if (bytes == null) return null;
            SaveFile(picName, index, bytes);
            return bytes;
        }

        /// <summary>按图片名只看缓存，不联网。slug 和官网写法（下划线/空格）两边都试一下。</summary>
        public static byte[] TryGetCachedPic(string picName, int index)
        {
            if (string.IsNullOrWhiteSpace(picName)) return null;
            if (index < 1) index = 1;

            var hit = ReadFile(picName, index);
            if (hit != null) return hit;

            // 缓存多半按官网写法存（例如「Hot 404 Found」），而对照表里的是 slug（Hot_404_Found）
            var spaced = picName.Replace('_', ' ').Trim();
            if (!string.IsNullOrEmpty(spaced) && !string.Equals(spaced, picName, StringComparison.Ordinal))
            {
                hit = ReadFile(spaced, index);
            }

            return hit;
        }

        /// <summary>把已经拿到的图片字节写进缓存（预热用）。</summary>
        public static void SavePic(string picName, int index, byte[] bytes)
        {
            if (string.IsNullOrWhiteSpace(picName) || bytes == null || bytes.Length == 0) return;
            SaveFile(picName, index < 1 ? 1 : index, bytes);
        }

        /// <summary>只看磁盘缓存，不发任何网络请求。页面缩略图用这个，保证不会把页面拖死。</summary>
        public static byte[] TryGetCached(string name, int index)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            if (index < 1) index = 1;

            var hit = ReadFile(name, index);
            if (hit != null) return hit;

            // 名字写法不一致时，官方写法那份也可能已经缓存过
            try
            {
                var official = ResolveOfficialNameCached(name);
                if (!string.IsNullOrWhiteSpace(official) && !string.Equals(official, name, StringComparison.Ordinal))
                {
                    hit = ReadFile(official, index);
                }
            }
            catch (Exception)
            {
            }

            return hit;
        }

        /// <summary>名字 → 官网写法，仅查本地缓存文件，不抓页面。</summary>
        private static string ResolveOfficialNameCached(string name)
        {
            try
            {
                var map = MiniJson.FlatFile(NamesPath);
                string known;
                return map.TryGetValue(name, out known) ? known : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>取并裁成方形（关闭裁剪时返回原图）；失败返回 null。</summary>
        public static byte[] GetCropped(string name, int index)
        {
            string official;
            var raw = Get(name, index, out official);
            if (raw == null) return null;
            return SquareCrop.Apply(raw, Settings.Load());
        }

        /// <summary>
        /// 缓存文件名：空格、下划线、标点一律收成单个下划线，去掉首尾的下划线。
        /// 这样「Melanie Marie」和「Melanie_Marie」是同一个键，一张图只落一个文件。
        /// </summary>
        public static string Safe(string s)
        {
            var src = s ?? string.Empty;
            var sb = new System.Text.StringBuilder(src.Length);
            var lastSep = false;
            foreach (var ch in src)
            {
                if (char.IsLetterOrDigit(ch) || ch == '-')
                {
                    sb.Append(ch);
                    lastSep = false;
                    continue;
                }

                if (!lastSep)
                {
                    sb.Append('_');
                    lastSep = true;
                }
            }

            while (sb.Length > 0 && sb[sb.Length - 1] == '_') sb.Length--;
            return sb.ToString();
        }

        /// <summary>旧版命名（保留空格），只用来认以前的缓存文件。</summary>
        private static string LegacySafe(string s)
        {
            var chars = (s ?? string.Empty).ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (!char.IsLetterOrDigit(chars[i]) && chars[i] != '-' && chars[i] != '_' && chars[i] != ' ')
                {
                    chars[i] = '_';
                }
            }

            return new string(chars);
        }

        /// <summary>
        /// 把旧缓存里「同一张图存了两份」的文件合成一个键（空格版改名/删掉）。
        /// 返回处理掉的重复文件数，只在后台抓图开始时跑一次。
        /// </summary>
        public static int CleanupLegacyDuplicates()
        {
            var n = 0;
            try
            {
                if (!Directory.Exists(Dir)) return 0;
                foreach (var path in Directory.GetFiles(Dir, "*.jpg"))
                {
                    try
                    {
                        var file = Path.GetFileName(path);
                        var dash = file.LastIndexOf('-');
                        if (dash <= 0) continue;

                        var tail = file.Substring(dash + 1);            // 例如 "2.jpg"
                        if (!tail.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) continue;
                        var digits = tail.Substring(0, tail.Length - 4);
                        int idx;
                        if (!int.TryParse(digits, out idx) || idx < 1) continue;

                        var namePart = file.Substring(0, dash);
                        var key = Safe(namePart);
                        if (string.IsNullOrEmpty(key) || string.Equals(key, namePart, StringComparison.Ordinal)) continue;

                        var canonical = Path.Combine(Dir, key + "-" + idx + ".jpg");
                        if (File.Exists(canonical))
                        {
                            File.Delete(path);                       // 两份同一张图，留标准键那份
                        }
                        else
                        {
                            File.Move(path, canonical);              // 只有旧键，改名归位
                        }

                        n++;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }

            return n;
        }
    }
}
