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

                var token = req.QueryString["t"];
                if (!string.Equals(token, Token, StringComparison.Ordinal))
                {
                    Write(ctx, 403, "text/plain; charset=utf-8", "forbidden");
                    return;
                }

                switch (path)
                {
                    case "/":
                    case "/map":
                        Write(ctx, 200, "text/html; charset=utf-8", LoadHtml());
                        return;

                    case "/api/state":
                        if (string.Equals(req.QueryString["refresh"], "1", StringComparison.Ordinal)) EnsureMissing(true);
                        Write(ctx, 200, "application/json; charset=utf-8", BuildState());
                        return;

                    case "/api/save":
                        Save(req);
                        Write(ctx, 200, "application/json; charset=utf-8", "{\"ok\":true}");
                        return;

                    case "/api/apply":
                        Apply();
                        Write(ctx, 200, "application/json; charset=utf-8", "{\"ok\":true}");
                        return;

                    case "/api/verify":
                        Write(ctx, 200, "application/json; charset=utf-8", Verify(req.QueryString["target"]));
                        return;

                    case "/api/refetch":
                        Write(ctx, 200, "application/json; charset=utf-8", Refetch(req.QueryString["name"]));
                        return;

                    case "/api/recrop":
                        Write(ctx, 200, "application/json; charset=utf-8", Recrop(req.QueryString["dry"], req.QueryString["limit"]));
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

        private static string LoadHtml()
        {
            try
            {
                if (File.Exists(HtmlPath)) return File.ReadAllText(HtmlPath);
            }
            catch (Exception)
            {
            }

            return "<!doctype html><meta charset=\"utf-8\"><h1>找不到 babepedia-admin.html</h1><p>请把网页文件放到 " + HtmlPath + "</p>";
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

            NameMap.Save(clean);
            if (_log != null) _log.Info("演员对照表已保存: {0} 条", clean.Count);

            // 保存后立刻重算「还没补到资料」名单，刚填过的演员不会再出现在列表里
            EnsureMissing(true);
        }

        private static string BuildDupesJson()
        {
            long libId = 0;
            long.TryParse(Settings.Load().LibraryId, out libId);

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

            long libId = 0;
            long.TryParse(Settings.Load().LibraryId, out libId);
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
            long libId = 0;
            long.TryParse(Settings.Load().LibraryId, out libId);
            var n = Duplicates.AutoMerge(_library, _repo, libId, _log, 10);
            EnsureMissing(true);
            return "{\"ok\":true,\"merged\":" + n + "}";
        }

        private static int _recropRunning;

        /// <summary>
        /// 把库里已有 babepedia 资料页的演员头像按当前裁剪设置重写一遍。
        /// 后台异步跑，接口立刻返回；进度看日志。dry=1 时只统计不写入。
        /// </summary>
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

            long libId = 0;
            long.TryParse(Settings.Load().LibraryId, out libId);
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

        private static string Verify(string target)
        {
            if (string.IsNullOrWhiteSpace(target))
            {
                return "{\"ok\":false,\"error\":\"请先填 babepedia 名字或网址\"}";
            }

            BabeProfile profile;
            try
            {
                profile = BabepediaClient.FetchByTargetAsync(target, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                return "{\"ok\":false,\"error\":\"" + MiniJson.Escape(e.Message) + "\"}";
            }

            if (profile == null)
            {
                var reason = BabepediaClient.LastError;
                if (string.IsNullOrWhiteSpace(reason))
                {
                    reason = "打不开这个资料页";
                }

                return "{\"ok\":false,\"error\":\"" + MiniJson.Escape(reason) + "\"}";
            }

            return "{\"ok\":true,\"official\":\"" + MiniJson.Escape(profile.Name) + "\",\"slug\":\""
                   + MiniJson.Escape(profile.Slug) + "\",\"sections\":" + profile.Sections.Count + "}";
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

        private static string BuildState()
        {
            var map = NameMap.Load();
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"port\":").Append(Port).Append(",\"mappings\":[");

            var first = true;
            foreach (var kv in map.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!first) sb.Append(',');
                first = false;

                var person = FindPerson(kv.Key);
                var applied = false;
                var official = GuessOfficial(kv.Value);

                if (person == null && !string.IsNullOrWhiteSpace(official))
                {
                    var merged = FindPerson(official);
                    if (merged != null)
                    {
                        person = merged;
                        applied = true;
                    }
                }

                var links = person == null ? 0 : CountLibraryMovies(person.InternalId);

                sb.Append("{\"name\":\"").Append(MiniJson.Escape(kv.Key))
                  .Append("\",\"target\":\"").Append(MiniJson.Escape(kv.Value))
                  .Append("\",\"found\":").Append(person != null ? "true" : "false")
                  .Append(",\"applied\":").Append(applied ? "true" : "false")
                  .Append(",\"official\":\"").Append(MiniJson.Escape(official ?? string.Empty))
                  .Append("\",\"links\":").Append(links)
                  .Append('}');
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
            var cfg = Settings.Load();
            long libId;
            if (!long.TryParse(cfg.LibraryId, out libId)) return "[]";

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
                var cfg = Settings.Load();
                long libId;
                if (!long.TryParse(cfg.LibraryId, out libId)) return 0;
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
