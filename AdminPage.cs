using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BabepediaEnricher.Models;
using BabepediaEnricher.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;

namespace BabepediaEnricher
{
    /// <summary>
    /// 演员对照表网页（http://服务器:18083/map?t=令牌）。
    /// 网页里改的是 babepedia-overrides.json，保存后可以一键立即应用，不用重启 Emby。
    /// </summary>
    public static class AdminPage
    {
        public const int Port = 18083;
        private static string TokenPath => Paths.Config("babepedia-admin-token.txt");
        private static string HtmlPath => Paths.Config("babepedia-admin.html");

        private static HttpListener _listener;
        private static ILogger _log;
        private static ILibraryManager _library;
        private static IProviderManager _providers;
        private static IDirectoryService _dirs;
        private static IItemRepository _repo;
        private static ILogManager _logs;
        private static SemaphoreSlim _gate;

        private static readonly object MissingLock = new object();
        private static DateTime _missingAt = DateTime.MinValue;
        private static DateTime _staleMarkedAt = DateTime.MinValue;
        private static string _missingJson = "[]";
        private static bool _missingBuilding;
        private static DateTime _nextMissingTry = DateTime.MinValue;

        public static string Token { get; private set; }

        public static void Start(ILibraryManager library, IProviderManager providers, IDirectoryService dirs,
            IItemRepository repo, ILogManager logs, SemaphoreSlim gate)
        {
            _library = library;
            _providers = providers;
            _dirs = dirs;
            _repo = repo;
            _logs = logs;
            _gate = gate;
            _log = logs == null ? null : logs.GetLogger("BabepediaEnricher");

            EnsurePage();
            ThumbWarmer.SetLogger(_log);

            try
            {
                Token = LoadToken();
                _listener = new HttpListener();
                _listener.Prefixes.Add("http://*:" + Port + "/");
                _listener.Start();

                Task.Run(async () =>
                {
                    while (true)
                    {
                        HttpListenerContext ctx;
                        try
                        {
                            ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                        }
                        catch (Exception)
                        {
                            return;
                        }

                        var captured = ctx;
                        Task.Run(() => Handle(captured));
                    }
                });

                if (_log != null) _log.Info("对照表网页已启动: http://0.0.0.0:" + Port + "/map");

                Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(180)).ConfigureAwait(false);
                    EnsureMissing(true);
                });
            }
            catch (Exception e)
            {
                if (_log != null) _log.Warn("对照表网页启动失败: " + e.Message);
            }
        }

        public static void Stop()
        {
            try
            {
                if (_listener != null) _listener.Stop();
            }
            catch (Exception)
            {
            }
        }

        private static void Handle(HttpListenerContext ctx)
        {
            try
            {
                var req = ctx.Request;
                var path = (req.Url == null ? "/" : req.Url.AbsolutePath) ?? "/";
                path = path.TrimEnd('/');
                if (path.Length == 0) path = "/";

                // /open：只允许本机/内网访问，种下令牌 cookie 后跳到对照表，省得手拼 ?t=
                if (string.Equals(path, "/open", StringComparison.OrdinalIgnoreCase))
                {
                    if (!IsTrustedClient(req))
                    {
                        Write(ctx, 403, "text/plain; charset=utf-8", "only local network");
                        return;
                    }

                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers["Location"] = "/map?v=" + DateTime.UtcNow.Ticks;
                    ctx.Response.Headers["Set-Cookie"] = "babepedia_t=" + Token + "; Path=/; HttpOnly; Max-Age=31536000; SameSite=Lax";
                    ctx.Response.Headers["Cache-Control"] = "no-store";
                    ctx.Response.ContentLength64 = 0;
                    ctx.Response.Close();
                    return;
                }

                var token = req.QueryString["t"];
                if (string.IsNullOrEmpty(token))
                {
                    var cookie = req.Cookies["babepedia_t"];
                    token = cookie == null ? null : cookie.Value;
                }

                if (!string.Equals(token, Token, StringComparison.Ordinal))
                {
                    Write(ctx, 403, "text/plain; charset=utf-8", "forbidden");
                    return;
                }

                switch (path)
                {
                    case "/":
                    case "/map":
                        {
                            var page = LoadHtml();
                            var injected = page.IndexOf("babepedia-avatar-inject", StringComparison.Ordinal) >= 0;
                            if (_log != null) _log.Info("对照表页面已返回（头像脚本{0}）", injected ? "已注入" : "未注入");
                            Write(ctx, 200, "text/html; charset=utf-8", page);
                            return;
                        }

                    case "/api/state":
                        if (string.Equals(req.QueryString["refresh"], "1", StringComparison.Ordinal)) EnsureMissing(true);
                        Write(ctx, 200, "application/json; charset=utf-8", BuildState());
                        return;

                    case "/api/scope":
                        if (string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                        {
                            long picked;
                            if (!long.TryParse(req.QueryString["id"], out picked) || picked <= 0)
                            {
                                Write(ctx, 200, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"缺少媒体库 id\"}");
                                return;
                            }

                            Scope.Save(picked);
                            MarkMissingStale();
                            if (_log != null) _log.Info("处理范围切换为 {0}", Scope.Describe(_library, picked));
                            Write(ctx, 200, "application/json; charset=utf-8", BuildScopeJson());
                            return;
                        }

                        Write(ctx, 200, "application/json; charset=utf-8", BuildScopeJson());
                        return;

                    case "/api/save":
                        Save(req);
                        InvalidateStateIndex();
                        Write(ctx, 200, "application/json; charset=utf-8", "{\"ok\":true}");
                        return;

                    case "/api/apply":
                        Apply();
                        Write(ctx, 200, "application/json; charset=utf-8", "{\"ok\":true}");
                        return;

                    case "/api/verify":
                        Write(ctx, 200, "application/json; charset=utf-8", Verify(req.QueryString["target"], req.QueryString["force"]));
                        return;

                    case "/api/drop":
                        Write(ctx, 200, "application/json; charset=utf-8", Drop(req.QueryString["name"]));
                        return;

                    case "/api/recropstatus":
                        Write(ctx, 200, "application/json; charset=utf-8", RecropStatus());
                        return;

                    case "/api/warm":
                        Write(ctx, 200, "application/json; charset=utf-8", StartWarmAll());
                        return;

                    case "/api/warmstatus":
                        Write(ctx, 200, "application/json; charset=utf-8", WarmAllStatus());
                        return;

                    case "/api/verifyall":
                        Write(ctx, 200, "application/json; charset=utf-8", StartVerifyAll(req.QueryString["force"]));
                        return;

                    case "/api/verifystatus":
                        Write(ctx, 200, "application/json; charset=utf-8", VerifyAllStatus());
                        return;

                    case "/api/verifyresults":
                        Write(ctx, 200, "application/json; charset=utf-8", VerifyAllResults());
                        return;

                    case "/api/refetch":
                        Write(ctx, 200, "application/json; charset=utf-8", Refetch(req.QueryString["name"]));
                        return;

                    case "/api/thumb":
                        Thumb(ctx, req.QueryString["name"], req.QueryString["i"], req.QueryString["u"], req.QueryString["src"]);
                        return;

                    case "/api/actors":
                        {
                            var enricher = new Enricher(_library, _providers, _dirs, _logs, _repo);
                            Write(ctx, 200, "application/json; charset=utf-8", enricher.ActorsJson(CancellationToken.None));
                        }
                        return;

                    case "/api/photo":
                        {
                            var nm = req.QueryString["name"];
                            int idx;
                            if (!int.TryParse(req.QueryString["i"], out idx) || idx < 1 || idx > 4) idx = 1;

                            var person = FindPerson(nm);
                            if (person == null)
                            {
                                Write(ctx, 200, "application/json; charset=utf-8",
                                    "{\"ok\":false,\"error\":\"库里没有这个演员\"}");
                                return;
                            }

                            var enricher = new Enricher(_library, _providers, _dirs, _logs, _repo);
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            var err = enricher.ApplyPhotoAsync(person, idx, CancellationToken.None).GetAwaiter().GetResult();
                            sw.Stop();
                            if (err != null && _log != null)
                            {
                                // 带上耗时：28 秒左右多半是代理在解 Cloudflare 挑战，与「这张图不存在」区分开
                                _log.Warn(string.Format("头像换图失败: {0} 第 {1} 张（耗时 {2:F1} 秒）: {3}",
                                    nm, idx, sw.Elapsed.TotalSeconds, err));
                            }
                            // 手动换图时直接把「这次用的是人脸还是固定规则、为什么」带回页面，省得翻日志
                            var crop = string.Equals(SquareCrop.LastMode, "face", StringComparison.Ordinal) ? "face" : "rule";
                            var cropReason = SquareCrop.LastRuleReason;
                            var cropJson = ",\"crop\":\"" + crop + "\""
                                           + (string.IsNullOrEmpty(cropReason) ? string.Empty
                                               : ",\"cropReason\":\"" + MiniJson.Escape(cropReason) + "\"");
                            Write(ctx, 200, "application/json; charset=utf-8",
                                err == null
                                    ? "{\"ok\":true,\"index\":" + idx + cropJson + "}"
                                    : "{\"ok\":false,\"error\":\"" + MiniJson.Escape(err) + "\"" + cropJson + "}");
                        }
                        return;

                    case "/api/recrop":
                        Write(ctx, 200, "application/json; charset=utf-8", Recrop(req.QueryString["dry"], req.QueryString["limit"]));
                        return;

                    case "/api/nopage":
                        {
                            var enricher = new Enricher(_library, _providers, _dirs, _logs, _repo);
                            Write(ctx, 200, "application/json; charset=utf-8", enricher.NoPageJson(CancellationToken.None));
                        }
                        return;

                    case "/api/nopage-restore":
                        Write(ctx, 200, "application/json; charset=utf-8", RestoreNoPage(req.QueryString["name"]));
                        return;

                    case "/api/nopage-dismiss":
                        Write(ctx, 200, "application/json; charset=utf-8", DismissNoPage(req.QueryString["name"]));
                        return;

                    case "/api/dupes":
                        Write(ctx, 200, "application/json; charset=utf-8", BuildDupesJson());
                        return;

                    case "/api/merge-dupes":
                        Write(ctx, 200, "application/json; charset=utf-8", MergeDupes(req.QueryString["slug"]));
                        return;

                    case "/api/auto-merge":
                        Write(ctx, 200, "application/json; charset=utf-8", AutoMergeNow());
                        return;

                    case "/api/ignore":
                        Write(ctx, 200, "application/json; charset=utf-8", Ignore(req.QueryString["name"]));
                        return;

                    case "/api/unignore":
                        Write(ctx, 200, "application/json; charset=utf-8", Unignore(req.QueryString["name"]));
                        return;

                    default:
                        Write(ctx, 404, "text/plain; charset=utf-8", "not found");
                        return;
                }
            }
            catch (Exception e)
            {
                if (_log != null) _log.Warn("对照表网页请求失败: " + e.Message);
                try
                {
                    Write(ctx, 500, "text/plain; charset=utf-8", "error: " + e.Message);
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>读取插件自带的对照表页面（嵌在 DLL 里）。</summary>
        private static string EmbeddedPage()
        {
            try
            {
                using (var stream = typeof(AdminPage).Assembly.GetManifestResourceStream("BabepediaEnricher.Resources.babepedia-admin.html"))
                {
                    if (stream == null) return null;
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        return reader.ReadToEnd();
                    }
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>页面版本读不出来时的兜底目标版本。</summary>
        private const int FallbackPageVersion = 39;

        /// <summary>从页面文本里读 babepediaPageVersion=N；读不到当 0，比任何目标版本都旧。</summary>
        private static int PageVersionOf(string html)
        {
            if (string.IsNullOrEmpty(html)) return 0;
            const string marker = "babepediaPageVersion=";
            var at = html.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0) return 0;
            at += marker.Length;
            var end = at;
            while (end < html.Length && html[end] >= '0' && html[end] <= '9') end++;
            if (end == at) return 0;
            int v;
            return int.TryParse(html.Substring(at, end - at), out v) ? v : 0;
        }

        /// <summary>最近一次页面检查的结论，启动日志里打出来，方便确认到底升没升级。</summary>
        public static string PageStatus { get; private set; } = "未检查";

        /// <summary>判断磁盘上这份页面要不要换成插件自带的那一版。</summary>
        private static bool NeedsUpgrade(string current, string desired, out int have, out int want, out string why)
        {
            have = PageVersionOf(current);
            want = PageVersionOf(desired);
            if (want <= 0) want = FallbackPageVersion;
            why = "已是最新";

            if (current == desired) return false;

            // 版本号一样但自带页面里的按钮磁盘那份没有（改页面时忘了升版本），也照样升级
            const string recrop = "onclick=\"recropAll()\"";
            var missingButton = desired.IndexOf(recrop, StringComparison.Ordinal) >= 0
                                && current.IndexOf(recrop, StringComparison.Ordinal) < 0;

            var ours = current.IndexOf("babepediaNativeAvatar", StringComparison.Ordinal) >= 0;
            if (!ours)
            {
                // 不是插件管理的页面就不动，除非它就是旧版官方页面
                if (current.IndexOf("<title>Babepedia 演员对照表</title>", StringComparison.Ordinal) < 0)
                {
                    why = "自定义版，保持不动";
                    return false;
                }
                why = "旧版官方页面";
                return true;
            }

            if (have < want) { why = "插件页面版本旧"; return true; }
            if (missingButton) { why = "缺重裁按钮"; return true; }
            return false;
        }

        /// <summary>
        /// 让配置目录里的 babepedia-admin.html 变成插件自带的那一版：
        /// 没有就写；旧版插件页面或旧版官方页面就备份后升级；用户自己改过的页面不动。
        /// 版本号按数字比大小，不再写死某一个版本串。
        /// </summary>
        private static void EnsurePage()
        {
            try
            {
                var desired = EmbeddedPage();
                if (string.IsNullOrEmpty(desired))
                {
                    PageStatus = "自带页面资源缺失";
                    if (_log != null) _log.Warn("自带对照表页面资源缺失，继续用磁盘上的页面");
                    return;
                }

                if (!File.Exists(HtmlPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(HtmlPath));
                    File.WriteAllText(HtmlPath, desired, new UTF8Encoding(false));
                    PageStatus = string.Format("v{0} 已写入（{1} 字节）", PageVersionOf(desired), desired.Length);
                    if (_log != null) _log.Info("对照表页面 " + PageStatus);
                    return;
                }

                var current = File.ReadAllText(HtmlPath);
                int have, want;
                string why;
                if (!NeedsUpgrade(current, desired, out have, out want, out why))
                {
                    PageStatus = string.Format("v{0} 就位（{1} 字节，{2}）", PageVersionOf(current), current.Length, why);
                    if (_log != null) _log.Info("对照表页面 " + PageStatus);
                    return;
                }

                var backup = HtmlPath + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Copy(HtmlPath, backup, true);
                File.WriteAllText(HtmlPath, desired, new UTF8Encoding(false));
                PageStatus = string.Format("v{0} → v{1} 已升级（{2} 字节，旧版备份 {3}）",
                    have, want, desired.Length, Path.GetFileName(backup));
                if (_log != null) _log.Info("对照表页面 " + PageStatus);
            }
            catch (Exception e)
            {
                PageStatus = "检查失败: " + e.Message;
                if (_log != null) _log.Warn("对照表页面就位失败: " + e.Message);
            }
        }

        private static string LoadHtml()
        {
            try
            {
                if (File.Exists(HtmlPath))
                {
                    var current = File.ReadAllText(HtmlPath);
                    var desired = EmbeddedPage();
                    int have, want;
                    string why;
                    if (!string.IsNullOrEmpty(desired) && NeedsUpgrade(current, desired, out have, out want, out why))
                    {
                        // 磁盘那份写不进去时（比如权限问题），至少别让人对着旧页面
                        return InjectAvatarScript(desired);
                    }
                    return InjectAvatarScript(current);
                }
            }
            catch (Exception)
            {
            }

            // 文件丢了就用自带页面，别让用户对着 404 发愣
            var embedded = EmbeddedPage();
            if (!string.IsNullOrEmpty(embedded)) return InjectAvatarScript(embedded);

            return "<!doctype html><meta charset=\"utf-8\"><h1>找不到 babepedia-admin.html</h1><p>请把网页文件放到 " + HtmlPath + "</p>";
        }

        /// <summary>
        /// 在返回页面时追加一段小脚本：给对照表里已填网址的每一行加一个方形头像预览。
        /// 不改磁盘上的 babepedia-admin.html，避免覆盖用户自己的页面改动。
        /// </summary>
        private static string InjectAvatarScript(string html)
        {
            try
            {
                if (string.IsNullOrEmpty(html)) return html;
                if (html.IndexOf("babepedia-avatar-inject", StringComparison.Ordinal) >= 0) return html;
                // 页面本身已经带头像预览的就不再注入，免得一行挂两张图
                if (html.IndexOf("babepediaNativeAvatar", StringComparison.Ordinal) >= 0) return html;
                // 只要是我们自己版本的页面（带页面版本号），就不再注入：头像预览在独立板块里
                if (html.IndexOf("babepediaPageVersion=", StringComparison.Ordinal) >= 0) return html;

                string js;
                using (var stream = typeof(AdminPage).Assembly.GetManifestResourceStream("BabepediaEnricher.Resources.admin-avatar.js"))
                {
                    if (stream == null) return html;
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        js = reader.ReadToEnd();
                    }
                }

                var tag = "<script id=\"babepedia-avatar-inject\">" + js + "</script>";
                var idx = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0) return html.Substring(0, idx) + tag + html.Substring(idx);
                return html + tag;
            }
            catch (Exception)
            {
                return html;
            }
        }

        private static void Save(HttpListenerRequest req)
        {
            string body;
            using (var reader = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                body = reader.ReadToEnd();
            }

            var map = MiniJson.Flat(body);
            var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in map)
            {
                var k = (kv.Key ?? string.Empty).Trim();
                var v = (kv.Value ?? string.Empty).Trim();
                if (k.Length == 0 || v.Length == 0) continue;
                clean[k] = v;
            }

            var before = NameMap.Load();
            NameMap.Save(clean);
            if (_log != null) _log.Info("演员对照表已保存: {0} 条", clean.Count);

            // 这次新加进对照表的演员：立刻排队抓主图（插队），以后缩略图和裁剪直接走缓存
            try
            {
                var added = clean.Where(x => !before.ContainsKey(x.Key)).ToList();
                foreach (var kv in added)
                {
                    var slug = BabepediaClient.ExtractSlug(kv.Value);
                    ThumbWarmer.Enqueue(kv.Key, string.IsNullOrWhiteSpace(slug) ? null : slug, 1, true);
                }

                if (added.Count > 0 && _log != null)
                {
                    _log.Info(string.Format("新增对照表 {0} 位，已排队抓图: {1}", added.Count,
                        string.Join("、", added.Take(8).Select(x => x.Key))));
                }
            }
            catch (Exception)
            {
            }

            // 保存后立刻重算「还没补到资料」名单，刚填过的演员不会再出现在列表里
            EnsureMissing(true);
        }

        private static string BuildDupesJson()
        {
            var libId = Scope.Resolve(_library, _log);

            var groups = Duplicates.Find(_library, libId, _log);
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"groups\":[");

            for (var i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"slug\":\"").Append(MiniJson.Escape(g.Slug))
                  .Append("\",\"page\":\"").Append(MiniJson.Escape(g.Page))
                  .Append("\",\"confirmed\":").Append(g.Confirmed ? "true" : "false")
                  .Append(",\"total\":").Append(g.Entries.Sum(x => x.Links))
                  .Append(",\"entries\":[");
                for (var j = 0; j < g.Entries.Count; j++)
                {
                    var e = g.Entries[j];
                    if (j > 0) sb.Append(',');
                    sb.Append("{\"id\":").Append(e.Id)
                      .Append(",\"name\":\"").Append(MiniJson.Escape(e.Name))
                      .Append("\",\"links\":").Append(e.Links)
                      .Append(",\"cn\":").Append(e.HasCn ? "true" : "false")
                      .Append(",\"img\":").Append(e.HasImg ? "true" : "false")
                      .Append(",\"source\":\"").Append(MiniJson.Escape(e.Source ?? string.Empty)).Append('"')
                      .Append('}');
                }

                sb.Append("]}");
            }

            sb.Append("]}");
            return sb.ToString();
        }

        private static string MergeDupes(string slug)
        {
            slug = (slug ?? string.Empty).Trim();
            if (slug.Length == 0) return "{\"ok\":false,\"error\":\"缺少页面\"}";

            var libId = Scope.Resolve(_library, _log);
            var res = Duplicates.Merge(_library, _repo, libId, slug, _log);
            EnsureMissing(true);

            return "{\"ok\":true,\"kept\":" + res.Kept
                   + ",\"merged\":" + res.Merged
                   + ",\"movies\":" + res.Movies
                   + ",\"deleted\":" + res.Deleted
                   + ",\"note\":\"" + MiniJson.Escape(res.Note ?? string.Empty) + "\"}";
        }

        private static string AutoMergeNow()
        {
            var libId = Scope.Resolve(_library, _log);
            var n = Duplicates.AutoMerge(_library, _repo, libId, _log, 10);
            EnsureMissing(true);
            return "{\"ok\":true,\"merged\":" + n + "}";
        }

        /// <summary>返回裁剪后的演员头像（JPEG）。给对照表网页每行显示效果用。</summary>
        private static void Thumb(HttpListenerContext ctx, string name, string index, string target, string src)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                Write(ctx, 400, "text/plain; charset=utf-8", "missing name");
                return;
            }

            int i;
            if (!int.TryParse(index, out i) || i < 1) i = 1;

            var size = 160;
            int.TryParse(ctx.Request.QueryString["s"], out size);
            if (size < 48) size = 48;
            if (size > 512) size = 512;

            // 先从 Emby 本地取（已经入库的演员头像就是插件裁好的那张，快且不访问外网），
            // 只有库里没有头像时才回退到 babepedia。
            // src=bb：不要 Emby 里的图，只要 babepedia 原图（头像预览板块用）
            var forceBb = string.Equals(src, "bb", StringComparison.OrdinalIgnoreCase);

            byte[] bytes = null;
            if (!forceBb)
            {
                try
                {
                    bytes = EmbyAvatar(name, size);
                }
                catch (Exception)
                {
                    bytes = null;
                }
            }

            // 对照表里的网址 slug 才是 babepedia 那边的真实名字。
            // 演员在 Emby 里的名字和页面名字不一致时（404Hotfound vs Hot_404_Found），必须按 slug 找图。
            var slug = BabepediaClient.ExtractSlug(target);
            if (string.IsNullOrWhiteSpace(slug) && !string.IsNullOrWhiteSpace(target) && target.IndexOf('/') < 0)
            {
                slug = target.Trim();
            }

            if (bytes == null && !string.IsNullOrWhiteSpace(slug))
            {
                try
                {
                    bytes = ShotCache.TryGetCachedPic(slug, i);
                }
                catch (Exception)
                {
                    bytes = null;
                }
            }

            if (bytes == null)
            {
                // 回退只读磁盘缓存：页面一次开几十张图，绝不能在这里现场抓外网，
                // 否则会把请求线程占满，反代等不到响应就是 502。
                try
                {
                    bytes = ShotCache.TryGetCached(name, i);
                }
                catch (Exception)
                {
                    bytes = null;
                }
            }

            if (bytes != null && bytes.Length > 0)
            {
                try
                {
                    bytes = SquareCrop.Apply(bytes, Settings.Load());
                    bytes = SquareCrop.ResizeJpeg(bytes, size);
                }
                catch (Exception)
                {
                }
            }

            if (bytes == null || bytes.Length == 0)
            {
                // 本地没有：按 slug 插队预热（页面正在看这张，几秒内就补上），本次先 404，
                // 页面会把裂图换成占位块并在几秒后自己重试，不会卡住也不会一直裂着
                ThumbWarmer.Enqueue(name, slug, i, true);
                Write(ctx, 404, "text/plain; charset=utf-8", "no image");
                return;
            }

            // 图片内容不常变，让浏览器自己缓存，别每次打开页面都重来一遍
            string etag;
            using (var md5 = System.Security.Cryptography.MD5.Create())
            {
                etag = "\"" + BitConverter.ToString(md5.ComputeHash(bytes)).Replace("-", string.Empty).Substring(0, 16) + "\"";
            }

            var inm = ctx.Request.Headers["If-None-Match"];
            if (!string.IsNullOrEmpty(inm) && string.Equals(inm, etag, StringComparison.Ordinal))
            {
                ctx.Response.StatusCode = 304;
                ctx.Response.Headers["ETag"] = etag;
                ctx.Response.Headers["Cache-Control"] = "public, max-age=86400";
                ctx.Response.ContentLength64 = 0;
                ctx.Response.Close();
                return;
            }

            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "image/jpeg";
            ctx.Response.Headers["Cache-Control"] = "public, max-age=86400";
            ctx.Response.Headers["ETag"] = etag;
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            ctx.Response.Close();
        }

        private static readonly System.Net.Http.HttpClient EmbyHttp = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(3) };

        /// <summary>从 Emby 自己的图片接口取演员头像（本地回环，不走外网）。库里没图返回 null。</summary>
        private static byte[] EmbyAvatar(string name, int size)
        {
            var person = FindPerson(name);
            if (person == null) return null;

            var cfg = Settings.Load();
            if (string.IsNullOrWhiteSpace(cfg.EmbyApiKey)) return null;

            var baseUrl = string.IsNullOrWhiteSpace(cfg.EmbyBaseUrl) ? "http://127.0.0.1:8096" : cfg.EmbyBaseUrl.TrimEnd('/');
            var url = baseUrl + "/Items/" + person.InternalId + "/Images/Primary?maxWidth=" + size + "&maxHeight=" + size
                      + "&quality=90&api_key=" + Uri.EscapeDataString(cfg.EmbyApiKey);
            try
            {
                using (var resp = EmbyHttp.GetAsync(url).GetAwaiter().GetResult())
                {
                    if (!resp.IsSuccessStatusCode) return null;
                    var bytes = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    return bytes != null && bytes.Length > 512 ? bytes : null;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>只允许本机和内网（10/8、172.16/12、192.168/16）访问免参数入口。</summary>
        private static bool IsTrustedClient(HttpListenerRequest req)
        {
            try
            {
                var ep = req.RemoteEndPoint;
                if (ep == null) return false;

                var ip = ep.Address;
                if (IPAddress.IsLoopback(ip)) return true;
                if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

                var b = ip.GetAddressBytes();
                if (b.Length != 4) return false;
                if (b[0] == 10) return true;
                if (b[0] == 192 && b[1] == 168) return true;
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int _recropRunning;

        /// <summary>
        /// 把库里已有 babepedia 资料页的演员头像按当前裁剪设置重写一遍。
        /// 后台异步跑，接口立刻返回；进度看日志。dry=1 时只统计不写入。
        /// </summary>
        private static int _warmRunning;
        private static int _warmTotal, _warmDone, _warmOk, _warmSkip, _warmNoImage, _warmFailed;
        private static string _warmState = "未开始";
        private static string _warmCurrent = string.Empty;

        /// <summary>
        /// 把对照表里所有已填网址的演员照片抓进本地缓存（1-4 张），抓过的跳过。
        /// 之后页面缩略图和重裁都直接走缓存，不再现场抓外网。
        /// </summary>
        public static string StartWarmAll()
        {
            if (Interlocked.CompareExchange(ref _warmRunning, 1, 0) == 1)
            {
                return "{\"ok\":false,\"error\":\"已经在抓图，等它跑完\"}";
            }

            Task.Run(() =>
            {
                try
                {
                    _warmTotal = _warmDone = _warmOk = _warmSkip = _warmNoImage = _warmFailed = 0;
                    _warmState = "准备中";
                    _warmCurrent = string.Empty;

                    var map = NameMap.Load();
                    var items = map.Where(x => !string.IsNullOrWhiteSpace(x.Value))
                                   .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                                   .ToList();
                    _warmTotal = items.Count;
                    _warmState = "抓图中";
                    var noNames = new List<string>();
                    var failNames = new List<string>();
                    if (_log != null)
                    {
                        var dupes = ShotCache.CleanupLegacyDuplicates();
                        if (dupes > 0) _log.Info("缓存去重：合并掉 " + dupes + " 个重复文件（空格版与下划线版是同一张图）");
                        _log.Info(string.Format("抓图开始：对照表 {0} 位演员，先补缓存", items.Count));
                    }

                    foreach (var kv in items)
                    {
                        _warmDone++;
                        _warmCurrent = kv.Key;

                        try
                        {
                            var slug = BabepediaClient.ExtractSlug(kv.Value);
                            if (string.IsNullOrWhiteSpace(slug)) slug = kv.Value.Trim();

                            var known = PicCount.Get(slug);
                            var allCached = true;
                            for (var i = 1; i <= 4; i++)
                            {
                                if (i > known && known > 0) break;
                                if (ShotCache.TryGetCachedPic(slug, i) == null && ShotCache.TryGetCached(kv.Key, i) == null)
                                {
                                    allCached = false;
                                    break;
                                }
                            }

                            if (allCached && known > 0)
                            {
                                _warmSkip++;
                                continue;
                            }

                            var profile = BabepediaClient.FetchSlugAsync(slug, CancellationToken.None).GetAwaiter().GetResult();
                            if (profile == null)
                            {
                                // 资料页都拿不到才算失败，并带上真实原因，别让它只留在计数里
                                _warmFailed++;
                                failNames.Add(kv.Key + "（" + WarmReason() + "）");
                                continue;
                            }

                            // 记下「对照表名字 / slug → 官网校验名」，之后按名字取图不再猜（括号后缀不能丢）
                            ShotCache.RememberOfficial(kv.Key, profile.Name);
                            ShotCache.RememberOfficial(slug, profile.Name);

                            var got = 0;
                            var count = known;
                            BabepediaClient.LastStatus = 0;
                            BabepediaClient.LastError = null;
                            for (var i = 1; i <= 4; i++)
                            {
                                if (i > count && count > 0) break;   // 已经知道只有这么多张
                                if (ShotCache.TryGetCachedPic(slug, i) != null || ShotCache.TryGetCachedPic(profile.Name, i) != null)
                                {
                                    got++;
                                    continue;
                                }

                                var bytes = BabepediaClient.FetchShotAsync(profile, i, CancellationToken.None).GetAwaiter().GetResult();
                                if (bytes == null)
                                {
                                    count = i - 1;                  // 这张没有，后面的也不用试了
                                    break;
                                }

                                ShotCache.SavePic(slug, i, bytes);
                                if (!string.IsNullOrWhiteSpace(profile.Name)) ShotCache.SavePic(profile.Name, i, bytes);
                                got++;
                                count = i;
                            }

                            if (count > 0) PicCount.Set(slug, count);
                            if (got > 0)
                            {
                                _warmOk++;
                            }
                            else if (BabepediaClient.LastStatus == 404)
                            {
                                // 资料页正常、第一张图就 404：babepedia 上确实没她的照片，不算异常
                                _warmNoImage++;
                                noNames.Add(kv.Key);
                            }
                            else
                            {
                                // 403/429/超时/不是图片：这才是真异常，带上原因和名字
                                _warmFailed++;
                                failNames.Add(kv.Key + "（" + WarmReason() + "）");
                            }
                        }
                        catch (Exception e)
                        {
                            _warmFailed++;
                            if (_log != null) _log.Warn("抓图失败 " + kv.Key + ": " + e.Message);
                        }

                        if (_warmDone % 20 == 0 && _log != null)
                        {
                            _log.Info(string.Format("抓图进度 {0}/{1}：有图 {2}，跳过（已缓存）{3}，无图 {4}，失败 {5}",
                                _warmDone, _warmTotal, _warmOk, _warmSkip, _warmNoImage, _warmFailed));
                        }

                        Thread.Sleep(300);
                    }

                    _warmState = "完成";
                    if (_log != null)
                    {
                        // 名单只写前 30 位，避免日志被几百个名字撑爆
                        _log.Info(string.Format("抓图完成：共 {0} 位，有图 {1}，跳过（已缓存）{2}，无图 {3}，失败 {4}{5}{6}",
                            _warmTotal, _warmOk, _warmSkip, _warmNoImage, _warmFailed,
                            WarmNames("；无图（资料页正常但四张图都 404）: ", noNames),
                            WarmNames("；失败: ", failNames)));
                    }
                }
                catch (Exception e)
                {
                    _warmState = "出错: " + e.Message;
                    if (_log != null) _log.Warn("抓图任务失败: " + e.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref _warmRunning, 0);
                }
            });

            return "{\"ok\":true,\"started\":true}";
        }

        private static string WarmReason()
        {
            var err = BabepediaClient.LastError;
            if (!string.IsNullOrWhiteSpace(err)) return err;
            var status = BabepediaClient.LastStatus;
            return status > 0 ? "HTTP " + status : "没有取到资料页";
        }

        private static string WarmNames(string prefix, List<string> names)
        {
            if (names == null || names.Count == 0) return string.Empty;
            var shown = names.Count <= 30 ? names : names.Take(30).ToList();
            var joined = string.Join("、", shown);
            return prefix + joined + (names.Count > shown.Count ? " 等 " + names.Count + " 位" : string.Empty);
        }

        private static string WarmAllStatus()
        {
            return "{\"ok\":true,\"running\":" + (_warmRunning == 1 ? "true" : "false")
                   + ",\"total\":" + _warmTotal
                   + ",\"done\":" + _warmDone
                   + ",\"okCount\":" + _warmOk
                   + ",\"skipped\":" + _warmSkip
                   + ",\"noImage\":" + _warmNoImage
                   + ",\"failed\":" + _warmFailed
                   + ",\"current\":\"" + MiniJson.Escape(_warmCurrent ?? string.Empty) + "\""
                   + ",\"state\":\"" + MiniJson.Escape(_warmState ?? string.Empty) + "\"}";
        }

        private static string RecropStatus()
        {
            return "{\"ok\":true,\"running\":" + (_recropRunning == 1 ? "true" : "false")
                   + ",\"total\":" + Enricher.RecropTotal
                   + ",\"done\":" + Enricher.RecropDone
                   + ",\"okCount\":" + Enricher.RecropOk
                   + ",\"face\":" + Enricher.RecropFace
                   + ",\"rule\":" + Enricher.RecropRule
                   + ",\"cache\":" + Enricher.RecropCache
                   + ",\"net\":" + Enricher.RecropNet
                   + ",\"noImage\":" + Enricher.RecropNoImage
                   + ",\"failed\":" + Enricher.RecropFailed
                   + ",\"state\":\"" + MiniJson.Escape(Enricher.RecropState ?? string.Empty) + "\"}";
        }

        private static string Recrop(string dry, string limit)
        {
            if (Interlocked.CompareExchange(ref _recropRunning, 1, 0) == 1)
            {
                return "{\"ok\":false,\"error\":\"已经有一次重裁在跑，等它结束再来\"}";
            }

            var dryRun = string.Equals(dry, "1", StringComparison.Ordinal);
            int max;
            if (!int.TryParse(limit, out max)) max = 0;

            Task.Run(async () =>
            {
                try
                {
                    var enricher = new Enricher(_library, _providers, _dirs, _logs, _repo);
                    var result = await enricher.RecropAllAsync(dryRun, max, CancellationToken.None).ConfigureAwait(false);
                    if (_log != null) _log.Info(result);
                }
                catch (Exception e)
                {
                    Enricher.RecropState = "出错: " + e.Message;
                    if (_log != null) _log.Warn("重裁头像任务失败: " + e.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref _recropRunning, 0);
                }
            });

            return "{\"ok\":true,\"started\":true,\"dryRun\":" + (dryRun ? "true" : "false") + "}";
        }

        private static string Refetch(string name)
        {
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0) return "{\"ok\":false,\"error\":\"缺少名字\"}";

            var target = name;
            Task.Run(async () =>
            {
                try
                {
                    var items = _library.GetItemList(new InternalItemsQuery
                    {
                        IncludeItemTypes = new[] { "Person" },
                        Recursive = true,
                        NameStartsWith = target,
                        Limit = 20
                    });

                    if (items == null) return;

                    var enricher = new Enricher(_library, _providers, _dirs, _logs, _repo);
                    foreach (var item in items)
                    {
                        var person = item as Person;
                        if (person == null) continue;
                        if (!string.Equals(person.Name, target, StringComparison.OrdinalIgnoreCase)) continue;
                        var result = await enricher.EnrichOneAsync(person, CancellationToken.None, true).ConfigureAwait(false);
                        if (_log != null) _log.Info("重新抓取 {0}: {1}", person.Name, result);
                    }

                    EnsureMissing(true);
                }
                catch (Exception e)
                {
                    if (_log != null) _log.Warn("重新抓取失败: " + e.Message);
                }
            });

            return "{\"ok\":true}";
        }

        private static string Ignore(string name)
        {
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0) return "{\"ok\":false,\"error\":\"缺少名字\"}";

            var set = IgnoreList.Load();
            set.Add(name);
            IgnoreList.Save(set);

            var libId = Scope.Resolve(_library, _log);
            var res = PersonStripper.Remove(_library, _repo, libId, name, _log);

            EnsureMissing(true);

            if (_log != null)
            {
                _log.Info("忽略演员 {0}: 从 {1} 部影片摘除，删除条目={2}，{3}", name, res.Movies, res.Deleted, res.Note ?? string.Empty);
            }

            return "{\"ok\":true,\"movies\":" + res.Movies
                   + ",\"deleted\":" + (res.Deleted ? "true" : "false")
                   + ",\"note\":\"" + MiniJson.Escape(res.Note ?? string.Empty) + "\"}";
        }

        private static string Unignore(string name)
        {
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0) return "{\"ok\":false,\"error\":\"缺少名字\"}";

            var set = IgnoreList.Load();
            set.RemoveWhere(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
            IgnoreList.Save(set);
            EnsureMissing(true);

            if (_log != null) _log.Info("取消忽略演员: {0}", name);
            return "{\"ok\":true}";
        }

        /// <summary>
        /// 从对照表删掉一个演员：同时清掉条目上记录的 babepedia 页面 id 和已选照片，
        /// 免得删除后他还顶着错误的页面出现在头像预览里。
        /// </summary>
        private static string Drop(string name)
        {
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0) return "{\"ok\":false,\"error\":\"缺少名字\"}";

            var removedMap = false;
            try
            {
                removedMap = NameMap.Remove(name);
            }
            catch (Exception)
            {
            }

            var cleared = false;
            try
            {
                var person = FindPerson(name);
                if (person != null && person.ProviderIds != null && person.ProviderIds.Remove("Babepedia"))
                {
                    Enricher.StampAndSave(_library, person);
                    cleared = true;
                }
            }
            catch (Exception e)
            {
                if (_log != null) _log.Warn("清理 babepedia 页面记录失败: " + e.Message);
            }

            try
            {
                PhotoChoice.Clear(name);
            }
            catch (Exception)
            {
            }

            // 在对照表里删掉条目 = 确认 babepedia 上没有这个人：
            // 记下来，别再让它出现在「还没有 babepedia 页面的演员」里被一键补全编出个错网址
            var dismissed = false;
            try
            {
                // 只对「本来在对照表里、被删掉」的条目下结论；没保存过的临时行删掉不算
                if (removedMap)
                {
                    NoPageDismiss.Add(name);
                    dismissed = true;
                }
            }
            catch (Exception e)
            {
                if (_log != null) _log.Warn("记录「无页面」名单失败: " + e.Message);
            }

            InvalidateStateIndex();
            MarkMissingStale();
            if (_log != null) _log.Info(string.Format("删除对照表条目: {0}（映射 {1}，页面记录 {2}，已记为没有页面）", name, removedMap ? "已删" : "本来没有", cleared ? "已清" : "本来没有"));

            return "{\"ok\":true,\"removed\":" + (removedMap ? "true" : "false")
                   + ",\"cleared\":" + (cleared ? "true" : "false")
                   + ",\"dismissed\":" + (dismissed ? "true" : "false") + "}";
        }

        /// <summary>
        /// 名单里单独把某个人标成「babepedia 上没有页面」：不进补全名单，也不会被一键补全填网址。
        /// </summary>
        private static string DismissNoPage(string name)
        {
            try
            {
                var one = (name ?? string.Empty).Trim();
                if (one.Length == 0) return "{\"ok\":false,\"error\":\"缺少名字\"}";

                NoPageDismiss.Add(one);
                if (_log != null) _log.Info("标记为没有 babepedia 页面: " + one);
                return "{\"ok\":true,\"dismissed\":true}";
            }
            catch (Exception e)
            {
                return "{\"ok\":false,\"error\":\"" + MiniJson.Escape(e.Message) + "\"}";
            }
        }

        /// <summary>
        /// 把「已确认没有 babepedia 页面」的名字放回补全名单：带 name 恢复一位，不带就全部恢复。
        /// </summary>
        private static string RestoreNoPage(string name)
        {
            try
            {
                var one = (name ?? string.Empty).Trim();
                if (one.Length > 0)
                {
                    NoPageDismiss.Remove(one);
                    if (_log != null) _log.Info("「没有页面」名单放回一位: " + one);
                    return "{\"ok\":true,\"restored\":1}";
                }

                var n = NoPageDismiss.ClearAll();
                if (_log != null) _log.Info(string.Format("「没有页面」名单已全部放回（{0} 位）", n));
                return "{\"ok\":true,\"restored\":" + n + "}";
            }
            catch (Exception e)
            {
                return "{\"ok\":false,\"error\":\"" + MiniJson.Escape(e.Message) + "\"}";
            }
        }

        private sealed class VerifyOutcome
        {
            public bool Ok;
            public bool Cached;
            public string Official = string.Empty;
            public string Slug = string.Empty;
            public int Sections;
            public string Error = string.Empty;
        }

        private static VerifyOutcome VerifyCore(string target, bool bypassCache)
        {
            var result = new VerifyOutcome();

            if (string.IsNullOrWhiteSpace(target))
            {
                result.Error = "请先填 babepedia 名字或网址";
                return result;
            }

            string cachedOfficial;
            if (!bypassCache && VerifyCache.TryGet(target, out cachedOfficial))
            {
                result.Ok = true;
                result.Cached = true;
                result.Official = cachedOfficial ?? string.Empty;
                return result;
            }

            BabeProfile profile;
            try
            {
                profile = BabepediaClient.FetchByTargetAsync(target, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                result.Error = e.Message;
                return result;
            }

            if (profile == null)
            {
                var reason = BabepediaClient.LastError;
                result.Error = string.IsNullOrWhiteSpace(reason) ? "打不开这个资料页" : reason;
                return result;
            }

            try
            {
                VerifyCache.Put(target, profile.Name);
            }
            catch (Exception)
            {
            }

            result.Ok = true;
            result.Official = profile.Name ?? string.Empty;
            result.Slug = profile.Slug ?? string.Empty;
            result.Sections = profile.Sections == null ? 0 : profile.Sections.Count;
            return result;
        }

        private static string Verify(string target, string force)
        {
            var r = VerifyCore(target, string.Equals(force, "1", StringComparison.Ordinal));
            if (!r.Ok)
            {
                return "{\"ok\":false,\"error\":\"" + MiniJson.Escape(r.Error) + "\"}";
            }

            return "{\"ok\":true,\"cached\":" + (r.Cached ? "true" : "false")
                   + ",\"official\":\"" + MiniJson.Escape(r.Official)
                   + "\",\"slug\":\"" + MiniJson.Escape(r.Slug)
                   + "\",\"sections\":" + r.Sections + "}";
        }

        // ---- 服务端后台校验全部网址（手机可以锁屏/换 App）----
        private static int _verifyAllRunning;
        private static int _verifyAllTotal, _verifyAllDone, _verifyAllOk, _verifyAllBad;
        private static string _verifyAllState = "未开始";
        private static readonly List<string[]> _verifyAllFails = new List<string[]>();
        private static readonly List<string[]> _verifyAllResults = new List<string[]>(); // name, official, error

        public static string StartVerifyAll(string force)
        {
            if (Interlocked.CompareExchange(ref _verifyAllRunning, 1, 0) == 1)
            {
                return "{\"ok\":false,\"error\":\"已经在后台校验，等它跑完\"}";
            }

            var bypass = string.Equals(force, "1", StringComparison.Ordinal);

            Task.Run(() =>
            {
                try
                {
                    _verifyAllTotal = _verifyAllDone = _verifyAllOk = _verifyAllBad = 0;
                    _verifyAllState = "准备中";
                    lock (_verifyAllFails) { _verifyAllFails.Clear(); }
                    lock (_verifyAllResults) { _verifyAllResults.Clear(); }

                    var map = NameMap.Load();
                    var items = map.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToList();
                    _verifyAllTotal = items.Count;
                    if (_log != null) _log.Info(string.Format("后台校验开始：{0} 条网址{1}", items.Count, bypass ? "（忽略缓存）" : string.Empty));

                    foreach (var kv in items)
                    {
                        _verifyAllDone++;
                        _verifyAllState = kv.Key;

                        var outcome = VerifyCore(kv.Value, bypass);
                        lock (_verifyAllResults)
                        {
                            if (_verifyAllResults.Count < 5000)
                            {
                                _verifyAllResults.Add(new[]
                                {
                                    kv.Key,
                                    outcome.Ok ? (outcome.Official ?? string.Empty) : string.Empty,
                                    outcome.Ok ? string.Empty : (outcome.Error ?? "打不开")
                                });
                            }
                        }

                        if (outcome.Ok)
                        {
                            _verifyAllOk++;
                        }
                        else
                        {
                            _verifyAllBad++;
                            lock (_verifyAllFails)
                            {
                                if (_verifyAllFails.Count < 500)
                                {
                                    _verifyAllFails.Add(new[] { kv.Key, kv.Value ?? string.Empty, outcome.Error ?? string.Empty });
                                }
                            }
                        }

                        if (_verifyAllDone % 10 == 0 && _log != null)
                        {
                            _log.Info(string.Format("后台校验进度 {0}/{1}：失败 {2}", _verifyAllDone, _verifyAllTotal, _verifyAllBad));
                        }
                    }

                    _verifyAllState = "完成";
                    if (_log != null)
                    {
                        _log.Info(string.Format("后台校验完成：共 {0} 条，失败 {1} 条", _verifyAllTotal, _verifyAllBad));
                    }
                }
                catch (Exception e)
                {
                    _verifyAllState = "出错: " + e.Message;
                    if (_log != null) _log.Warn("后台校验失败: " + e.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref _verifyAllRunning, 0);
                }
            });

            return "{\"ok\":true,\"started\":true}";
        }

        public static string VerifyAllResults()
        {
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"running\":").Append(_verifyAllRunning == 1 ? "true" : "false");
            sb.Append(",\"results\":[");
            lock (_verifyAllResults)
            {
                for (var i = 0; i < _verifyAllResults.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    var r = _verifyAllResults[i];
                    sb.Append("{\"name\":\"").Append(MiniJson.Escape(r[0]))
                      .Append("\",\"official\":\"").Append(MiniJson.Escape(r[1]))
                      .Append("\",\"error\":\"").Append(MiniJson.Escape(r[2])).Append("\"}");
                }
            }
            sb.Append("]}");
            return sb.ToString();
        }

        public static string VerifyAllStatus()
        {
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"running\":").Append(_verifyAllRunning == 1 ? "true" : "false");
            sb.Append(",\"total\":").Append(_verifyAllTotal);
            sb.Append(",\"done\":").Append(_verifyAllDone);
            sb.Append(",\"okCount\":").Append(_verifyAllOk);
            sb.Append(",\"bad\":").Append(_verifyAllBad);
            sb.Append(",\"state\":\"").Append(MiniJson.Escape(_verifyAllState ?? string.Empty)).Append("\"");
            sb.Append(",\"failures\":[");
            lock (_verifyAllFails)
            {
                for (var i = 0; i < _verifyAllFails.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    var f = _verifyAllFails[i];
                    sb.Append("{\"name\":\"").Append(MiniJson.Escape(f[0]))
                      .Append("\",\"target\":\"").Append(MiniJson.Escape(f[1]))
                      .Append("\",\"error\":\"").Append(MiniJson.Escape(f[2])).Append("\"}");
                }
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static void Apply()
        {
            Task.Run(async () =>
            {
                if (_gate == null) return;
                if (!await _gate.WaitAsync(TimeSpan.FromMinutes(60)).ConfigureAwait(false)) return;
                try
                {
                    var enricher = new Enricher(_library, _providers, _dirs, _logs, _repo);
                    var stats = await enricher.RunAsync(null, null, CancellationToken.None, null, true).ConfigureAwait(false);
                    if (_log != null)
                    {
                        _log.Info("对照表应用完成: 改名 {0}，更新 {1}，未匹配 {2}，失败 {3}",
                            stats.Renamed, stats.Updated, stats.Unmatched, stats.Failed);
                    }
                }
                catch (Exception e)
                {
                    if (_log != null) _log.Warn("对照表应用失败: " + e.Message);
                }
                finally
                {
                    _gate.Release();
                    EnsureMissing(true);
                }
            });
        }

        private static Dictionary<string, Person> _idxPersons;
        private static Dictionary<long, int> _idxLinks;
        private static DateTime _idxAt = DateTime.MinValue;

        /// <summary>对照表保存/应用后让索引失效，下次打开页面重算。</summary>
        public static void InvalidateStateIndex()
        {
            _idxAt = DateTime.MinValue;
        }

        /// <summary>
        /// 对照表页面要显示「库里有没有、关联几部影片」。
        /// 以前每个条目都去查一次库（两条查询 × 800 条），页面就卡死了；
        /// 现在整库扫一遍建两个字典，60 秒内复用。
        /// </summary>
        private static void EnsureStateIndex()
        {
            if (_idxPersons != null && (DateTime.UtcNow - _idxAt).TotalSeconds < 60) return;

            var persons = new Dictionary<string, Person>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var all = _library.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { "Person" },
                    Recursive = true,
                    Limit = 500000
                });
                if (all != null)
                {
                    foreach (var item in all)
                    {
                        var p = item as Person;
                        if (p == null || string.IsNullOrWhiteSpace(p.Name)) continue;
                        if (!persons.ContainsKey(p.Name)) persons[p.Name] = p;
                    }
                }
            }
            catch (Exception)
            {
            }

            var links = new Dictionary<long, int>();
            try
            {
                var libId = Scope.Resolve(_library, _log);
                var lib = libId > 0 ? _library.GetItemById(libId) : null;
                if (lib != null)
                {
                    var movies = _library.GetItemList(new InternalItemsQuery
                    {
                        ParentIds = new[] { lib.InternalId },
                        Recursive = true,
                        IncludeItemTypes = new[] { "Movie" },
                        Limit = 100000
                    });
                    if (movies != null)
                    {
                        foreach (var m in movies)
                        {
                            var infos = _library.GetItemPeople(m);
                            if (infos == null) continue;

                            var seen = new HashSet<long>();
                            foreach (var pi in infos)
                            {
                                if (pi == null || string.IsNullOrWhiteSpace(pi.Name)) continue;
                                Person p;
                                if (!persons.TryGetValue(pi.Name, out p) || p == null) continue;
                                if (!seen.Add(p.InternalId)) continue;

                                int c;
                                links.TryGetValue(p.InternalId, out c);
                                links[p.InternalId] = c + 1;
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            _idxPersons = persons;
            _idxLinks = links;
            _idxAt = DateTime.UtcNow;
        }

        /// <summary>对照表网页顶部「处理范围」下拉框：当前媒体库 + 所有媒体库。</summary>
        private static string BuildScopeJson()
        {
            var stored = Scope.Load();
            var libs = Scope.Libraries(_library);
            var current = Scope.Resolve(_library, _log);
            var auto = stored <= 0 && current > 0;

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"current\":").Append(current)
              .Append(",\"name\":\"").Append(MiniJson.Escape(Scope.NameOf(_library, current)))
              .Append("\",\"auto\":").Append(auto ? "true" : "false")
              .Append(",\"list\":[");

            for (var i = 0; i < libs.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(libs[i].Id)
                  .Append(",\"name\":\"").Append(MiniJson.Escape(libs[i].Name)).Append("\"}");
            }

            sb.Append("]}");
            return sb.ToString();
        }

        private static string BuildState()
        {
            var startedAt = DateTime.UtcNow;

            var map = NameMap.Load();
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"port\":").Append(Port).Append(",\"mappings\":[");

            var first = true;
            foreach (var kv in map.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!first) sb.Append(',');
                first = false;

                // 页面只关心「演员名 + 网址」，库里关联多少部影片不再查（800 条映射时那样会把页面拖死）
                sb.Append("{\"name\":\"").Append(MiniJson.Escape(kv.Key))
                  .Append("\",\"target\":\"").Append(MiniJson.Escape(kv.Value))
                  .Append("\",\"official\":\"").Append(MiniJson.Escape(GuessOfficial(kv.Value) ?? string.Empty))
                  .Append('"').Append('}');
            }

            sb.Append("],\"ignored\":[");
            var firstIgnored = true;
            foreach (var ig in IgnoreList.Load().OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                if (!firstIgnored) sb.Append(',');
                firstIgnored = false;
                sb.Append('"').Append(MiniJson.Escape(ig)).Append('"');
            }

            sb.Append("],\"missingReady\":").Append(IsMissingFresh() ? "true" : "false");
            sb.Append(",\"missing\":");
            sb.Append(GetMissingJson());
            sb.Append('}');

            var cost = (DateTime.UtcNow - startedAt).TotalMilliseconds;
            if (_log != null && cost > 3000)
            {
                _log.Warn(string.Format("对照表状态生成偏慢: {0}ms（条目 {1} 条）", (int)cost, map.Count));
            }

            return sb.ToString();
        }

        private static bool IsMissingFresh()
        {
            lock (MissingLock)
            {
                return (DateTime.UtcNow - _missingAt).TotalMinutes < 3;
            }
        }

        /// <summary>演员资料变了，让「缺什么」的统计下次打开网页就重算（60 秒内最多一次）。</summary>
        public static void MarkMissingStale()
        {
            lock (MissingLock)
            {
                if ((DateTime.UtcNow - _staleMarkedAt).TotalSeconds < 60) return;
                _staleMarkedAt = DateTime.UtcNow;
                _missingAt = DateTime.MinValue;
            }
        }

        private static void EnsureMissing(bool force)
        {
            lock (MissingLock)
            {
                if (!force)
                {
                    if ((DateTime.UtcNow - _missingAt).TotalMinutes < 30) return;
                    if (DateTime.UtcNow < _nextMissingTry) return;
                }

                if (_missingBuilding) return;
                _missingBuilding = true;
            }

            Task.Run(() =>
            {
                string json = null;
                try
                {
                    json = BuildMissingJson();
                }
                catch (Exception e)
                {
                    if (_log != null) _log.Warn("统计待补演员失败: " + e.Message);
                }

                lock (MissingLock)
                {
                    // 媒体库还没加载完时会是空列表，这种情况不算数，一分钟后再试
                    if (!string.IsNullOrEmpty(json) && json != "[]")
                    {
                        _missingJson = json;
                        _missingAt = DateTime.UtcNow;
                    }
                    else
                    {
                        _nextMissingTry = DateTime.UtcNow.AddMinutes(1);
                    }

                    _missingBuilding = false;
                }
            });
        }

        private static string GetMissingJson()
        {
            if (!IsMissingFresh()) EnsureMissing(false);
            lock (MissingLock)
            {
                return _missingJson;
            }
        }

        private static string BuildMissingJson()
        {
            var libId = Scope.Resolve(_library, _log);
            if (libId <= 0) return "[]";

            var lib = _library.GetItemById(libId);
            if (lib == null) return "[]";

            var movies = _library.GetItemList(new InternalItemsQuery
            {
                ParentIds = new[] { lib.InternalId },
                Recursive = true,
                IncludeItemTypes = new[] { "Movie" },
                Limit = 100000
            });
            if (_log != null) _log.Info("待补统计: 库 {0} 影片 {1} 部", libId, movies == null ? -1 : movies.Length);
            if (movies == null) return "[]";

            var movieIds = new List<long>();
            foreach (var m in movies) movieIds.Add(m.InternalId);

            List<PersonInfo> all = null;
            try
            {
                all = _library.GetItemPeople(new InternalPeopleQuery
                {
                    ItemIds = movieIds.ToArray(),
                    EnableIds = true
                });
            }
            catch (Exception e)
            {
                if (_log != null) _log.Warn("读取演员关联失败: " + e.Message);
            }

            if (all == null) return "[]";

            var counts = new Dictionary<long, int>();
            var names = new Dictionary<long, string>();
            var noId = 0;
            foreach (var pi in all)
            {
                if (pi == null || string.IsNullOrWhiteSpace(pi.Name)) continue;

                var pid = pi.Id;
                if (pid <= 0)
                {
                    noId++;
                    continue;
                }

                int c;
                counts.TryGetValue(pid, out c);
                counts[pid] = c + 1;
                if (!names.ContainsKey(pid)) names[pid] = pi.Name;
            }

            if (_log != null) _log.Info("待补统计: 影片 {0} 部，关联 {1} 条，缺 id {2} 条", movies.Length, all.Count, noId);

            var map = NameMap.Load();
            var sb = new StringBuilder();
            sb.Append('[');
            var first = true;
            var hits = 0;
            foreach (var kv in counts.OrderByDescending(x => x.Value))
            {
                string personName;
                if (!names.TryGetValue(kv.Key, out personName) || string.IsNullOrWhiteSpace(personName)) continue;
                if (NameMap.Lookup(map, personName) != null) continue;
                if (IgnoreList.Contains(personName)) continue;

                Person person = null;
                try
                {
                    person = _library.GetItemById(kv.Key) as Person;
                }
                catch (Exception)
                {
                }

                if (person == null) continue;

                var hasImage = false;
                try
                {
                    var infos = person.ImageInfos;
                    if (infos != null)
                    {
                        foreach (var i in infos) if (i != null && i.Type == ImageType.Primary) { hasImage = true; break; }
                    }
                }
                catch (Exception)
                {
                }

                var hasCn = HasCjk(person.Overview);
                if (hasImage && hasCn) continue;

                var miss = !hasImage && !hasCn ? "无图无简介" : (!hasImage ? "缺图" : "简介还是英文");
                if (!first) sb.Append(',');
                first = false;
                hits++;
                sb.Append("{\"name\":\"").Append(MiniJson.Escape(personName)).Append("\",\"links\":").Append(kv.Value)
                  .Append(",\"miss\":\"").Append(MiniJson.Escape(miss)).Append("\"}");
            }

            sb.Append(']');
            if (_log != null) _log.Info("待补统计完成: {0} 位待补", hits);
            return sb.ToString();
        }

        private static string GuessOfficial(string target)
        {
            var slug = BabepediaClient.ExtractSlug(target);
            if (!string.IsNullOrWhiteSpace(slug)) return slug.Replace('_', ' ').Trim();
            return (target ?? string.Empty).Trim();
        }

        private static Person FindPerson(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || _library == null) return null;
            try
            {
                var list = _library.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { "Person" },
                    Recursive = true,
                    NameStartsWith = name.Trim(),
                    Limit = 10
                });
                if (list == null) return null;
                return list.OfType<Person>().FirstOrDefault(x => string.Equals(x.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static int CountLibraryMovies(long personId)
        {
            try
            {
                var libId = Scope.Resolve(_library, _log);
                if (libId <= 0) return 0;
                var list = _library.GetItemList(new InternalItemsQuery
                {
                    PersonIds = new[] { personId },
                    ParentIds = new[] { libId },
                    Recursive = true,
                    IncludeItemTypes = new[] { "Movie" },
                    Limit = 10000
                });
                return list == null ? 0 : list.Length;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static bool HasCjk(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (var c in s) if (c >= 0x4E00 && c <= 0x9FFF) return true;
            return false;
        }

        private static void Write(HttpListenerContext ctx, int code, string contentType, string body)
        {
            var data = Encoding.UTF8.GetBytes(body ?? string.Empty);
            ctx.Response.StatusCode = code;
            ctx.Response.ContentType = contentType;
            // 手机上没法强制刷新，页面和接口一律不缓存，改完普通刷新就能拿到新版
            ctx.Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
            ctx.Response.Headers["Pragma"] = "no-cache";
            ctx.Response.ContentLength64 = data.Length;
            ctx.Response.OutputStream.Write(data, 0, data.Length);
            ctx.Response.Close();
        }

        private static string LoadToken()
        {
            try
            {
                if (File.Exists(TokenPath))
                {
                    var t = File.ReadAllText(TokenPath).Trim();
                    if (t.Length >= 8) return t;
                }
            }
            catch (Exception)
            {
            }

            var token = Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(TokenPath, token, Encoding.ASCII);
            }
            catch (Exception)
            {
            }

            return token;
        }
    }
}
