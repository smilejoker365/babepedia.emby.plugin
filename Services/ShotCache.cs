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
                var file = Path.Combine(Dir, Safe(name) + "-" + index + ".jpg");
                if (!File.Exists(file)) return null;
                var cached = File.ReadAllBytes(file);
                return cached.Length >= 2048 ? cached : null;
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
                File.WriteAllBytes(Path.Combine(Dir, Safe(name) + "-" + index + ".jpg"), bytes);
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

        /// <summary>文件名安全化，与旧缓存命名保持一致。</summary>
        public static string Safe(string s)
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
    }
}
