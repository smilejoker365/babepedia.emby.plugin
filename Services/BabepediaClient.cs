using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BabepediaEnricher.Models;

namespace BabepediaEnricher.Services
{
    public static class BabepediaClient
    {
        private const string Base = "https://www.babepedia.com";
        private const string Ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36";

        private static readonly object HttpSync = new object();
        private static HttpClient _http;
        private static string _httpProxy;

        /// <summary>
        /// babepedia 对机房 IP 常常直接给 Cloudflare 1020 硬封，配置了 ProxyUrl 就统一走代理
        /// （例如自建 trawl 的 MITM 代理，能过挑战，图片和 HTML 都走它）。配置变了会自动重建。
        /// </summary>
        private static HttpClient Http
        {
            get
            {
                string proxy;
                int timeout;
                try
                {
                    var cfg = Settings.Load();
                    proxy = (cfg.ProxyUrl ?? string.Empty).Trim();
                    timeout = cfg.ProxyTimeoutSeconds;
                }
                catch (Exception)
                {
                    proxy = string.Empty;
                    timeout = 0;
                }

                lock (HttpSync)
                {
                    if (_http != null && string.Equals(_httpProxy, proxy, StringComparison.OrdinalIgnoreCase))
                    {
                        return _http;
                    }

                    var handler = new HttpClientHandler
                    {
                        UseProxy = proxy.Length > 0,

                        // 走 trawl 代理时响应是 gzip 的（Content-Encoding: gzip），不解压会把压缩字节当字符串解析
                        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                    };
                    if (proxy.Length > 0)
                    {
                        // 本机地址（Emby 自己的 8096 路由，远程图片选择时会回调）绝不能走代理
                        handler.Proxy = new WebProxy(proxy)
                        {
                            BypassProxyOnLocal = true,
                            BypassList = new[] { @"127\.0\.0\.1", @"localhost", @"::1" },
                        };
                    }

                    var seconds = proxy.Length > 0 ? (timeout > 0 ? timeout : 120) : 20;
                    var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(Math.Max(20, seconds)) };
                    client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Ua);
                    client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");

                    if (_http != null)
                    {
                        try { _http.Dispose(); } catch (Exception) { }
                    }

                    _http = client;
                    _httpProxy = proxy;
                    Dbg("HTTP proxy=" + (proxy.Length > 0 ? proxy : "(direct)")
                        + " timeout=" + (int)client.Timeout.TotalSeconds + "s");
                    return _http;
                }
            }
        }

        public static string Normalize(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            var d = s.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder();
            foreach (var c in d)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        private static void Dbg(string message)
        {
            try
            {
                System.IO.File.AppendAllText(Paths.Config("babepedia-debug.log"),
                    DateTime.Now.ToString("HH:mm:ss") + " " + message + System.Environment.NewLine);
            }
            catch (Exception)
            {
            }
        }

        private sealed class CacheEntry
        {
            public BabeProfile Profile;
            public DateTime At;
        }

        // 同一个名字 60 分钟内只抓一次，避免 Emby 每次刷新页面都去请求 babepedia
        private static readonly ConcurrentDictionary<string, CacheEntry> Cache =
            new ConcurrentDictionary<string, CacheEntry>();

        // 负缓存：babepedia 上确实没有的演员（404/搜到的是结果页），24 小时内不再重试，
        // 免得每轮巡检都白跑一遍，把出口 IP 的请求量堆高。
        private static readonly ConcurrentDictionary<string, DateTime> NegCache =
            new ConcurrentDictionary<string, DateTime>();

        /// <summary>Emby/TPDB 有时把演员名存成 "Melody Marks-tmdb-6121029" 或 "Verlonis (c.2021, Ukraine)"，先剥干净再查。</summary>
        public static IList<string> NameCandidates(string name)
        {
            var list = new List<string>();
            var n = (name ?? string.Empty).Trim();
            if (n.Length == 0) return list;

            void Add(string value)
            {
                var s = (value ?? string.Empty).Trim().Trim(' ', '-', '_', '.');
                s = Regex.Replace(s, @"\s+", " ");
                if (s.Length == 0) return;
                foreach (var x in list)
                {
                    if (string.Equals(x, s, StringComparison.OrdinalIgnoreCase)) return;
                }

                list.Add(s);
            }

            // 先按原样试：括号里的内容（例如「Jill Taylor (Pornstar)」）是 babepedia 用来区分
            // 同名不同人的，剥掉会命中另一个人，取到别人的照片和简介，所以绝不能当候选。
            Add(n);

            var noProvider = Regex.Replace(n, @"\s*-(?:tmdb|imdb|tvdb|themoviedb|tpdb)-[A-Za-z0-9]+$", string.Empty, RegexOptions.IgnoreCase);
            Add(noProvider);

            return list;
        }

        /// <summary>从用户粘贴的网址里取资料页 slug：https://www.babepedia.com/babe/Lady_Dee?x=1 -> Lady_Dee。</summary>
        public static string ExtractSlug(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return null;
            var t = target.Trim();

            var m = Regex.Match(t, @"babepedia\.com/babe/([^/?#]+)", RegexOptions.IgnoreCase);
            if (m.Success) return Uri.UnescapeDataString(m.Groups[1].Value);

            m = Regex.Match(t, @"^/?babe/([^/?#]+)", RegexOptions.IgnoreCase);
            if (m.Success) return Uri.UnescapeDataString(m.Groups[1].Value);

            return null;
        }

        /// <summary>映射表里的值：可能是完整网址、/babe/xxx，也可能只是一个名字。</summary>
        public static async Task<BabeProfile> FetchByTargetAsync(string target, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(target)) return null;
            var slug = ExtractSlug(target);
            if (!string.IsNullOrWhiteSpace(slug)) return await FetchSlugAsync(slug, ct).ConfigureAwait(false);
            return await FetchAsync(target, ct).ConfigureAwait(false);
        }

        public static async Task<BabeProfile> FetchAsync(string name, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;

            var missKey = Normalize(name);
            if (missKey.Length > 0 && NegCache.TryGetValue(missKey, out var missAt)
                && (DateTime.UtcNow - missAt).TotalHours < 24)
            {
                LastStatus = 404;
                LastError = "babepedia 上没有这个演员（24 小时内不再重试）";
                return null;
            }

            var definitiveMiss = false;

            foreach (var candidate in NameCandidates(name))
            {
                var key = Normalize(candidate);
                if (key.Length == 0) continue;

                if (Cache.TryGetValue(key, out var hit) && (DateTime.UtcNow - hit.At).TotalMinutes < 60)
                {
                    if (hit.Profile != null) return hit.Profile;
                    continue;
                }

                BabeProfile profile;
                var slug = candidate.Trim().Replace(' ', '_');
                try
                {
                    profile = await FetchOneAsync(candidate, slug, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }

                // 只缓存命中结果：babepedia 偶尔 403，失败缓存住会让这个演员一小时都补不出来
                if (profile != null)
                {
                    Cache[key] = new CacheEntry { Profile = profile, At = DateTime.UtcNow };
                    NegCache.TryRemove(missKey, out _);
                    return profile;
                }

                // 只有"页面拿到了但名字对不上"或"404"才算确认没有；403/超时不能算
                if (LastStatus == 200 || LastStatus == 404) definitiveMiss = true;
            }

            if (definitiveMiss && missKey.Length > 0)
            {
                NegCache[missKey] = DateTime.UtcNow;
                Dbg("NEG " + name + " (24h 内不再重试)");
            }

            return null;
        }

        /// <summary>按资料页 slug 抓，不校验 h1 和输入是否同名（用于人工指定的网址）。</summary>
        /// <summary>
        /// babepedia 找不到演员时会跳到搜索结果页，标题是 “Results for 'XXX'”，
        /// 那不是资料页，不能当成演员资料用（否则校验会被假通过）。
        /// </summary>
        public static bool IsSearchPage(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return false;
            var t = title.Trim();
            if (t.StartsWith("Results for", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.StartsWith("No results", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.IndexOf("Search results", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        public static async Task<BabeProfile> FetchSlugAsync(string slug, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(slug)) return null;
            var key = "slug:" + Normalize(slug);
            if (Cache.TryGetValue(key, out var hit) && (DateTime.UtcNow - hit.At).TotalMinutes < 60)
            {
                if (hit.Profile != null) return hit.Profile;
            }

            var page = await GetPageAsync(slug, ct).ConfigureAwait(false);
            if (page == null) return null;

            var h1 = Regex.Match(page, @"<h1[^>]*>(.*?)</h1>", RegexOptions.Singleline);
            var title = h1.Success ? StripTags(h1.Groups[1].Value) : string.Empty;
            if (string.IsNullOrWhiteSpace(title)) return null;

            if (IsSearchPage(title))
            {
                LastStatus = 404;
                LastError = "babepedia 上没有这个演员（只返回了搜索结果）";
                return null;
            }

            var profile = Parse(page, title, slug);
            Cache[key] = new CacheEntry { Profile = profile, At = DateTime.UtcNow };
            return profile;
        }

        private static async Task<BabeProfile> FetchOneAsync(string name, string slug, CancellationToken ct)
        {
            var page = await GetPageAsync(slug, ct).ConfigureAwait(false);
            if (page == null) return null;

            var h1 = Regex.Match(page, @"<h1[^>]*>(.*?)</h1>", RegexOptions.Singleline);
            var title = h1.Success ? StripTags(h1.Groups[1].Value) : string.Empty;
            if (IsSearchPage(title))
            {
                LastStatus = 404;
                LastError = "babepedia 上没有这个演员（只返回了搜索结果）";
                return null;
            }
            if (Normalize(title) != Normalize(name))
            {
                Dbg("h1 mismatch name=" + name + " h1=" + title);
                return null;
            }

            // 用页面 h1 的写法（大小写跟官网一致），否则拼图片地址会 404
            return Parse(page, string.IsNullOrWhiteSpace(title) ? name : title, slug);
        }

        /// <summary>最近一次请求的 HTTP 状态码（0 表示没发出去），给后台页面显示真正的原因。</summary>
        public static int LastStatus { get; set; }

        /// <summary>最近一次失败原因，后台页面直接显示这句话。</summary>
        public static string LastError { get; set; }

        private static readonly object ThrottleSync = new object();

        private static DateTime _nextAllowedUtc = DateTime.MinValue;

        /// <summary>被 Cloudflare 拒过之后，一段时间内不再发请求，免得把封禁越拖越长。</summary>
        private static DateTime _cooldownUntilUtc = DateTime.MinValue;

        private static int _consecutiveReject;

        /// <summary>两次请求之间至少隔 1.2 秒；babepedia 是 Cloudflare 站点，刷太快会直接封 IP。</summary>
        private static void WaitThrottle()
        {
            while (true)
            {
                TimeSpan wait;
                lock (ThrottleSync)
                {
                    var now = DateTime.UtcNow;
                    if (now >= _nextAllowedUtc)
                    {
                        _nextAllowedUtc = now.AddMilliseconds(1200);
                        return;
                    }

                    wait = _nextAllowedUtc - now;
                }

                if (wait > TimeSpan.FromSeconds(3)) wait = TimeSpan.FromSeconds(3);
                Thread.Sleep(wait);
            }
        }

        private static async Task<string> GetPageAsync(string slug, CancellationToken ct)
        {
            if (DateTime.UtcNow < _cooldownUntilUtc)
            {
                LastStatus = 403;
                LastError = "被拒后冷却中（" + (int)(_cooldownUntilUtc - DateTime.UtcNow).TotalMinutes + " 分钟后重试）";
                Dbg("SKIP " + slug + " (cooldown)");
                return null;
            }

            WaitThrottle();
            try
            {
                using (var resp = await Http.GetAsync(Base + "/babe/" + Uri.EscapeDataString(slug).Replace("%5F", "_"), ct).ConfigureAwait(false))
                {
                    var code = (int)resp.StatusCode;
                    LastStatus = code;
                    Dbg("GET " + slug + " -> " + code);

                    if (resp.StatusCode == HttpStatusCode.OK)
                    {
                        _consecutiveReject = 0;
                        LastError = string.Empty;
                        return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    }

                    if (code == 403 || code == 429)
                    {
                        _consecutiveReject++;
                        LastError = "HTTP " + code + "：babepedia 的 Cloudflare 拒绝了这个请求"
                            + (code == 403 ? "（服务器 IP 可能已被封）" : "（请求太频繁）");
                        if (_consecutiveReject >= 3)
                        {
                            _cooldownUntilUtc = DateTime.UtcNow.AddMinutes(10);
                            _consecutiveReject = 0;
                            Dbg("COOLDOWN 10min after repeated " + code);
                        }
                    }
                    else if (code == 404)
                    {
                        LastError = "HTTP 404：这个资料页不存在（检查演员名/网址拼写）";
                    }
                    else
                    {
                        LastError = "HTTP " + code;
                    }

                    return null;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                LastStatus = 0;
                LastError = "请求失败：" + e.Message;
                Dbg("GET " + slug + " 异常 " + e.Message);
                return null;
            }
        }

        private static string StripTags(string s)
        {
            s = Regex.Replace(s, "(?is)<script.*?</script>|<style.*?</style>", " ");
            s = Regex.Replace(s, "<[^>]+>", " ");
            return Regex.Replace(WebUtility.HtmlDecode(s), @"\s+", " ").Trim();
        }

        private static BabeProfile Parse(string page, string name, string slug)
        {
            var profile = new BabeProfile
            {
                Name = name,
                Slug = slug,
                PortraitUrl = Base + "/user-uploads/" + Uri.EscapeDataString(name.Trim()) + ".jpg",
            };

            // 只取 Personal / Body / Performances 三块，跳过 About 段落
            var grid = Regex.Match(page, @"(?is)<div class=""info-grid"">(.*?)(?:<div class=""separate|<div class=""panel|<h2>About)", RegexOptions.Singleline);
            var body = grid.Success ? grid.Groups[1].Value : page;

            ProfileSection current = null;
            foreach (Match m in Regex.Matches(body, @"(?is)<h3>(?<title>.*?)</h3>|<span class=""label"">(?<label>.*?)</span>\s*<span class=""value"">(?<value>.*?)</span>"))
            {
                if (m.Groups["title"].Success)
                {
                    var t = StripTags(m.Groups["title"].Value);
                    if (string.IsNullOrWhiteSpace(t)) continue;
                    current = new ProfileSection { Title = t };
                    profile.Sections.Add(current);
                    continue;
                }

                if (current == null) continue;
                var label = StripTags(m.Groups["label"].Value).Trim().TrimEnd(':');
                var value = StripTags(m.Groups["value"].Value);
                if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(value)) continue;
                current.Fields.Add(new ProfileField { Label = label, Value = value });
            }

            return profile;
        }

        public static async Task<byte[]> FetchShotAsync(BabeProfile p, int index, CancellationToken ct)
        {
            try
            {
                var suffix = index <= 1 ? string.Empty : index.ToString();
                var url = Base + "/pics/" + Uri.EscapeDataString(p.Name.Trim()) + suffix + ".jpg";
                using (var resp = await Http.GetAsync(url, ct).ConfigureAwait(false))
                {
                    var code = (int)resp.StatusCode;
                    LastStatus = code;
                    if (!resp.IsSuccessStatusCode)
                    {
                        // 让调用方能把原因写进日志/页面：403 是被 Cloudflare 拒，404 是这张图不存在
                        LastError = code == 403 || code == 429
                            ? "HTTP " + code + "：babepedia 的 Cloudflare 拒绝了这个请求" + (code == 403 ? "（服务器 IP 可能已被封）" : "（请求太频繁）")
                            : "HTTP " + code + (code == 404 ? "：这张图不存在" : string.Empty);
                        return null;
                    }

                    LastError = string.Empty;
                    var data = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    if (data == null || data.Length <= 2048)
                    {
                        LastError = "这张图太小或不是图片（" + (data == null ? 0 : data.Length) + " 字节）";
                        return null;
                    }

                    return data;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static readonly HttpClient LocalHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };

        /// <summary>本机/回环地址（Emby 自己 8096 上的图片路由）不能走 babepedia 代理，否则会被发到代理端 去连 127.0.0.1。</summary>
        private static bool IsLocalUrl(string url)
        {
            try
            {
                var uri = new Uri(url, UriKind.Absolute);
                return uri.IsLoopback
                    || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(uri.Host, "::1", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static async Task<byte[]> FetchImageAsync(string url, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            try
            {
                using (var resp = await (IsLocalUrl(url) ? LocalHttp : Http).GetAsync(url, ct).ConfigureAwait(false))
                {
                    var code = (int)resp.StatusCode;
                    LastStatus = code;
                    if (!resp.IsSuccessStatusCode)
                    {
                        LastError = code == 403 || code == 429
                            ? "HTTP " + code + "：babepedia 的 Cloudflare 拒绝了这个请求" + (code == 403 ? "（服务器 IP 可能已被封）" : "（请求太频繁）")
                            : "HTTP " + code + (code == 404 ? "：这张图不存在" : string.Empty);
                        return null;
                    }

                    LastError = string.Empty;
                    var data = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    if (data == null || data.Length <= 2048)
                    {
                        LastError = "返回的不是图片（" + (data == null ? 0 : data.Length) + " 字节）";
                        return null;
                    }

                    return data;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                LastStatus = 0;
                LastError = "取图请求没完成（超时或代理不通）: " + e.Message;
                return null;
            }
        }

        public static async Task<byte[]> FetchPortraitAsync(BabeProfile p, CancellationToken ct)
        {
            if (p == null) return null;

            // 用页面顶部四张图里的第一张（/pics/名字.jpg），和远程图列表里的第一张是同一张
            var first = await FetchShotAsync(p, 1, ct).ConfigureAwait(false);
            if (first != null) return first;

            try
            {
                using (var resp = await Http.GetAsync(p.PortraitUrl, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    return await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
