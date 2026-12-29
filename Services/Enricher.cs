using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BabepediaEnricher.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Common;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;

namespace BabepediaEnricher.Services
{
    public sealed class RunStats
    {
        public int Movies { get; set; }
        public int People { get; set; }
        public int Updated { get; set; }
        public int Images { get; set; }
        public int Overviews { get; set; }
        public int Renamed { get; set; }
        public int Skipped { get; set; }
        public int Unmatched { get; set; }
        public int Failed { get; set; }
        public List<PersonResult> Details { get; } = new List<PersonResult>();
    }

    public sealed class Enricher
    {
        private readonly ILibraryManager _library;
        private readonly IProviderManager _providers;
        private readonly IDirectoryService _dirs;
        private readonly IItemRepository _repo;
        private readonly ILogger _log;

        // 一批里只打一次「人脸服务无响应」，免得几百行重复
        private bool _faceFallbackWarned;
        private bool _lowScoreWarned;

        public Enricher(ILibraryManager library, IProviderManager providers, IDirectoryService dirs, ILogManager logs, IItemRepository repo = null)
        {
            _library = library;
            _providers = providers;
            _dirs = dirs;
            _repo = repo;
            _log = logs.GetLogger("BabepediaEnricher");
        }

        private static bool _backfilled;

        private static readonly System.Net.Http.HttpClient UploadHttp = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTime> SelfWrites =
            new System.Collections.Concurrent.ConcurrentDictionary<long, DateTime>();

        // 同一个人 30 分钟内不再重复处理，防止「写完触发更新→再补→再写」的循环
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTime> Recent =
            new System.Collections.Concurrent.ConcurrentDictionary<long, DateTime>();

        public static bool IsSelfWrite(long itemId)
        {
            if (!SelfWrites.TryGetValue(itemId, out var t)) return false;
            return (DateTime.UtcNow - t).TotalSeconds < 90;
        }

        private static bool HasPrimaryImage(Person person)
        {
            var infos = person == null ? null : person.ImageInfos;
            if (infos == null) return false;
            foreach (var i in infos)
            {
                if (i != null && i.Type == ImageType.Primary) return true;
            }

            return false;
        }

        /// <summary>已经有中文简介 + 头像 = 补完了，不再重复抓取和写入。</summary>
        public static bool IsComplete(Person person)
        {
            return person != null && HasCjk(person.Overview) && HasPrimaryImage(person);
        }

        /// <summary>资料页地址。</summary>
        private static string PageUrl(string slug)
        {
            return "https://www.babepedia.com/babe/" + (slug ?? string.Empty).Trim();
        }

        /// <summary>演员名和资料页 slug 是不是同一个名字（忽略大小写、空格、下划线、标点）。</summary>
        private static bool NameMatchesSlug(string personName, string slug)
        {
            if (string.IsNullOrWhiteSpace(personName) || string.IsNullOrWhiteSpace(slug)) return false;
            var a = BabepediaClient.Normalize(personName);
            var b = BabepediaClient.Normalize(slug.Replace('_', ' '));
            return a.Length > 0 && string.Equals(a, b, StringComparison.Ordinal);
        }

        /// <summary>名字与页面一致时写入对照表；返回是否新增。</summary>
        private static bool AutoMap(string personName, BabeProfile profile)
        {
            try
            {
                if (profile == null || string.IsNullOrWhiteSpace(profile.Slug)) return false;
                if (!NameMatchesSlug(personName, profile.Slug)) return false;
                return NameMap.TryAdd(personName, PageUrl(profile.Slug));
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>映射值（可能是网址、/babe/xxx，也可能只是名字）对应的资料页 slug。</summary>
        private static string ExpectedSlug(string target)
        {
            var slug = BabepediaClient.ExtractSlug(target);
            if (!string.IsNullOrWhiteSpace(slug)) return slug;
            return (target ?? string.Empty).Trim().Replace(' ', '_');
        }

        /// <summary>简介指纹：写进 ProviderIds["BabepediaOv"]，用来发现「简介后来被别的 provider 覆盖」。</summary>
        private static string OverviewFingerprint(string overview)
        {
            if (string.IsNullOrWhiteSpace(overview)) return null;
            using (var md5 = System.Security.Cryptography.MD5.Create())
            {
                var bytes = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(overview));
                var sb = new System.Text.StringBuilder(16);
                for (var i = 0; i < 8; i++) sb.Append(bytes[i].ToString("x2"));
                return sb.ToString();
            }
        }

        /// <summary>
        /// 已经按这个资料页补全过：有头像、中文简介、条目里记录的 babepedia slug 与映射目标一致，
        /// 且当前简介仍等于上次写入时的指纹（被 TPDB 等别的 provider 覆盖过指纹就对不上，会重抓覆盖回去）。
        /// </summary>
        private static bool AlreadyApplied(Person person, string expectedSlug)
        {
            if (person == null || string.IsNullOrWhiteSpace(expectedSlug)) return false;
            if (!IsComplete(person)) return false;
            try
            {
                if (person.ProviderIds == null) return false;
                string applied;
                if (!person.ProviderIds.TryGetValue("Babepedia", out applied)) return false;
                var a = BabepediaClient.Normalize(applied);
                var e = BabepediaClient.Normalize(expectedSlug);
                if (!(a.Length > 0 && string.Equals(a, e, StringComparison.Ordinal))) return false;

                string fp;
                if (!person.ProviderIds.TryGetValue("BabepediaOv", out fp)) return false;
                return string.Equals(fp, OverviewFingerprint(person.Overview), StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>手动识别/刷新后补一次；已补完的直接跳过，避免无限循环。</summary>
        public async Task<string> EnrichOneAsync(Person person, CancellationToken ct, bool force = false)
        {
            if (person == null) return "null";

            if (IgnoreList.Contains(person.Name)) return "ignored";

            var cfg = Settings.Load();
            var map = NameMap.Load();
            var target = NameMap.Lookup(map, person.Name);
            var forced = target != null;

            // 有映射的演员一律按映射目标重抓（名字/资料可能之前抓错过）
            if (!forced && !force && HasCjk(person.Name)) return "skip-cjk";
            if (!forced && !force && IsComplete(person)) return "skip-done";

            // 映射命中且已经按同一资料页补全过：不必重复抓取；手动「重新抓取」带 force=true，仍然强制
            if (!force && forced && AlreadyApplied(person, ExpectedSlug(target))) return "skip-done";

            var id = person.InternalId;
            if (!force && Recent.TryGetValue(id, out var at) && (DateTime.UtcNow - at).TotalMinutes < 30) return "cooldown";
            Recent[id] = DateTime.UtcNow;

            var libId = Scope.Resolve(_library, _log);

            try
            {
                BabeProfile profile = null;
                if (target != null)
                {
                    profile = await BabepediaClient.FetchByTargetAsync(target, ct).ConfigureAwait(false);
                    if (profile == null) return "unmatched";

                    if (!string.Equals(profile.Name, person.Name, StringComparison.Ordinal))
                    {
                        var outcome = NameMerger.Apply(_library, _repo, libId, person, profile.Name, _log);
                        if (outcome != null)
                        {
                            _log.Info("演员改名: {0} -> {1}（{2}）", outcome.OldName, outcome.NewName, outcome.Note);
                            if (outcome.Deleted) return "merged";
                        }
                    }
                }

                if (profile == null) profile = await BabepediaClient.FetchAsync(person.Name, ct).ConfigureAwait(false);
                if (profile == null) return "unmatched";

                if (target == null && AutoMap(person.Name, profile))
                {
                    _log.Info("自动补充对照表: {0} -> {1}", person.Name, profile.Slug);
                }

                var changed = false;

                // 先写图（写图接口自己会更新一次条目），再统一写简介并盖章刷新时间
                // 没补过的演员一律换成 babepedia 第一张，不用 TPDB 的图
                {
                    var pickIndex = PickBestPhotoIndex(person.Name, cfg);
                    var bytes = pickIndex > 1
                        ? await BabepediaClient.FetchShotAsync(profile, pickIndex, ct).ConfigureAwait(false)
                        : await BabepediaClient.FetchPortraitAsync(profile, ct).ConfigureAwait(false);
                    if (bytes == null && pickIndex > 1)
                    {
                        bytes = await BabepediaClient.FetchPortraitAsync(profile, ct).ConfigureAwait(false);
                    }
                    if (bytes != null && bytes.Length > 1024)
                    {
                        if (await UploadImageAsync(person, bytes, cfg, ct).ConfigureAwait(false))
                        {
                            _log.Info("手动识别后补头像: {0}", person.Name);
                        }
                    }
                }

                var overview = await ProfileText.BuildAsync(profile, cfg, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(overview) && (forced || force || !string.Equals(overview, person.Overview, StringComparison.Ordinal)))
                {
                    person.Overview = overview;
                    person.ProviderIds["BabepediaOv"] = OverviewFingerprint(overview);
                    changed = true;
                    _log.Info("手动识别后补简介: {0}", person.Name);
                }

                try
                {
                    if (!string.IsNullOrWhiteSpace(profile.Slug))
                    {
                        var old = person.ProviderIds.ContainsKey("Babepedia") ? person.ProviderIds["Babepedia"] : null;
                        if (!string.Equals(old, profile.Slug, StringComparison.Ordinal))
                        {
                            person.ProviderIds["Babepedia"] = profile.Slug;
                            changed = true;
                        }
                    }
                }
                catch (Exception)
                {
                }

                if (changed)
                {
                    Stamp(person);
                    SelfWrites[person.InternalId] = DateTime.UtcNow;
                    _library.UpdateItem(person, null, ItemUpdateType.MetadataEdit, null);
                }

                return "ok";
            }
            catch (Exception e)
            {
                _log.Warn("补 {0} 失败: {1}", person.Name, e.Message);
                return "failed";
            }
        }

        /// <summary>
        /// 走 Emby 的 UpdateItem 会把 DateLastRefreshed 清空，条目就一直被判成「待刷新」，
        /// 每次打开演员页都重跑一遍线上抓取（很卡），所以写库时手动盖上时间戳。
        /// </summary>
        public static void StampAndSave(MediaBrowser.Controller.Library.ILibraryManager library, Person person)
        {
            if (person == null || library == null) return;
            Stamp(person);
            SelfWrites[person.InternalId] = DateTime.UtcNow;
            library.UpdateItem(person, null, ItemUpdateType.MetadataEdit, null);
        }

        private static void Stamp(Person person)
        {
            var now = DateTime.UtcNow;
            try
            {
                person.DateLastRefreshed = now;
                person.DateLastSaved = now;
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// 挑选用 babepedia 的第几张照片：
        /// 手动点过的那张最优先；否则在已缓存的几张里按「检测分数 × 脸占比」挑最正的一张；
        /// 没缓存、没开自动挑图或没有检测服务时，还是第 1 张。
        /// </summary>
        private int PickBestPhotoIndex(string name, PluginConfiguration cfg)
        {
            if (string.IsNullOrWhiteSpace(name)) return 1;
            if (PhotoChoice.Has(name)) return PhotoChoice.Get(name);
            if (cfg == null || !cfg.AutoPickBestPhoto) return 1;

            var url = FaceDetector.Resolve(cfg.FaceDetectorUrl);
            if (string.IsNullOrWhiteSpace(url)) return 1;

            var count = PicCount.Get(name);
            if (count < 2) return 1;

            var bestIndex = 1;
            var bestScore = -1.0;
            for (var i = 1; i <= Math.Min(4, count); i++)
            {
                var bytes = ShotCache.TryGetCached(name, i);
                if (bytes == null) continue;

                var hit = FaceDetector.DetectEx(bytes, url);
                if (hit == null || hit.ImageWidth <= 0 || hit.ImageHeight <= 0) continue;

                var frac = (hit.W * hit.H) / ((double)hit.ImageWidth * hit.ImageHeight);
                var score = hit.Score * (0.6 + Math.Min(1.0, Math.Sqrt(Math.Max(0, frac)) * 3.0));
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIndex = i;
                }
            }

            if (bestScore > 0 && _log != null)
            {
                _log.Debug("自动挑图: {0} -> 第 {1} 张（{2:F2}）", name, bestIndex, bestScore);
            }

            return bestIndex;
        }

        private async Task<bool> UploadImageAsync(Person person, byte[] bytes, PluginConfiguration cfg, CancellationToken ct, int index = 0)
        {
            if (string.IsNullOrWhiteSpace(cfg.EmbyApiKey)) return false;

            // 先裁成正方形头像（关闭或失败时原样返回，绝不丢头像）
            var before = SquareCrop.AppliedCount;
            bytes = SquareCrop.Apply(bytes, cfg);
            if (bytes == null || bytes.Length == 0) return false;
            if (SquareCrop.AppliedCount > before && SquareCrop.AppliedCount == 1 && _log != null)
            {
                _log.Info("方形头像裁剪已生效: {0}", person.Name);
            }
            if (SquareCrop.LastError != null && _log != null)
            {
                _log.Warn("头像裁剪失败，已保留原图: " + SquareCrop.LastError);
                SquareCrop.LastError = null;
            }
            if (_log != null)
            {
                var viaFace = string.Equals(SquareCrop.LastMode, "face", StringComparison.Ordinal);
                // 每张走哪条路只有 debug 级别（几百张会刷屏）；分数过低这种会在批次里单独提醒一次
                _log.Debug("头像裁剪方式: {0}（{1}）{2}", viaFace ? "人脸" : "固定规则", person.Name,
                    viaFace || string.IsNullOrEmpty(SquareCrop.LastRuleReason) ? string.Empty : "，原因: " + SquareCrop.LastRuleReason);
                if (!viaFace && !_lowScoreWarned && SquareCrop.LastRuleReason != null
                    && SquareCrop.LastRuleReason.StartsWith("人脸检测分数过低", StringComparison.Ordinal))
                {
                    _lowScoreWarned = true;
                    _log.Info("人脸检测分数过低，这批里遇到的先按固定规则裁: {0}（{1}）", person.Name, SquareCrop.LastRuleReason);
                }
                if (!viaFace && !_faceFallbackWarned && SquareCrop.LastRuleReason != null
                    && SquareCrop.LastRuleReason.StartsWith("人脸检测服务无响应", StringComparison.Ordinal))
                {
                    _faceFallbackWarned = true;
                    _log.Warn("人脸检测服务无响应，这批头像按固定规则裁剪: " + SquareCrop.LastRuleReason);
                }
            }

            var baseUrl = string.IsNullOrWhiteSpace(cfg.EmbyBaseUrl) ? "http://127.0.0.1:8096" : cfg.EmbyBaseUrl.TrimEnd('/');
            var url = baseUrl + "/Items/" + person.InternalId + "/Images/Primary?api_key=" + Uri.EscapeDataString(cfg.EmbyApiKey)
                      + (index > 0 ? "&Index=" + index : string.Empty);

            // Emby 这个接口只吃 base64 文本；扩展名跟 Content-Type 走，所以必须声明 image/jpeg，否则会存成 folder.txt
            var isPng = bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E;
            var mime = isPng ? "image/png" : "image/jpeg";
            var b64 = Convert.ToBase64String(bytes);
            using (var content = new System.Net.Http.StringContent(b64, System.Text.Encoding.ASCII, mime))
            using (var resp = await UploadHttp.PostAsync(url, content, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode)
                {
                    _log.Warn("上传头像失败 {0}: {1}", person.Name, (int)resp.StatusCode);
                    return false;
                }

                return true;
            }
        }

        private Person ResolvePerson(PersonInfo pi, Dictionary<string, Person> cache)
        {
            if (pi == null || string.IsNullOrWhiteSpace(pi.Name)) return null;
            if (cache.TryGetValue(pi.Name, out var cached)) return cached;

            Person found = null;
            try
            {
                var list = _library.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { "Person" },
                    Recursive = true,
                    NameStartsWith = pi.Name,
                    Limit = 10
                });
                if (list != null)
                {
                    found = list.OfType<Person>().FirstOrDefault(x => string.Equals(x.Name, pi.Name, StringComparison.OrdinalIgnoreCase));
                }
            }
            catch (Exception)
            {
            }

            cache[pi.Name] = found;
            return found;
        }

        public static IDirectoryService ResolveDirectoryService(IApplicationHost host)
        {
            try
            {
                var d = host != null ? host.TryResolve<IDirectoryService>() : null;
                if (d != null) return d;
            }
            catch (Exception)
            {
            }

            try
            {
                var fs = host != null ? host.TryResolve<MediaBrowser.Model.IO.IFileSystem>() : null;
                if (fs != null) return new DirectoryService(fs);
            }
            catch (Exception)
            {
            }

            return null;
        }

        public static IItemRepository ResolveRepository(IApplicationHost host)
        {
            try
            {
                return host == null ? null : host.TryResolve<IItemRepository>();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string personalityHasImage(bool hasImage) => hasImage ? "有" : "无";

        private static bool HasCjk(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (var c in s) if (c >= 0x4E00 && c <= 0x9FFF) return true;
            return false;
        }

        private static void WriteReport(RunStats stats)
        {
            try
            {
                var path = Paths.Config("babepedia-last-run.json");
                var sb = new System.Text.StringBuilder();
                sb.Append("{\n");
                sb.Append("  \"movies\": ").Append(stats.Movies).Append(",\n");
                sb.Append("  \"people\": ").Append(stats.People).Append(",\n");
                sb.Append("  \"updated\": ").Append(stats.Updated).Append(",\n");
                sb.Append("  \"images\": ").Append(stats.Images).Append(",\n");
                sb.Append("  \"overviews\": ").Append(stats.Overviews).Append(",\n");
                sb.Append("  \"renamed\": ").Append(stats.Renamed).Append(",\n");
                sb.Append("  \"skipped\": ").Append(stats.Skipped).Append(",\n");
                sb.Append("  \"unmatched\": ").Append(stats.Unmatched).Append(",\n");
                sb.Append("  \"failed\": ").Append(stats.Failed).Append(",\n");
                sb.Append("  \"details\": [\n");
                for (var i = 0; i < stats.Details.Count; i++)
                {
                    var d0 = stats.Details[i];
                    sb.Append("    {\"name\": \"").Append(MiniJson.Escape(d0.Name)).Append("\", \"status\": \"")
                      .Append(MiniJson.Escape(d0.Status)).Append("\", \"reason\": \"").Append(MiniJson.Escape(d0.Reason ?? string.Empty)).Append("\"}");
                    if (i < stats.Details.Count - 1) sb.Append(',');
                    sb.Append("\n");
                }
                sb.Append("  ]\n}\n");
                System.IO.File.WriteAllText(path, sb.ToString());
            }
            catch (Exception)
            {
                // 报告写不了不影响结果
            }
        }

        /// <summary>
        /// 把库里已经有 babepedia 资料页的演员头像，按当前裁剪设置重写一遍。
        /// 只重下「已知那一页」的头像，不重新识别演员、不动简介，用来把老的竖版头像换成方形。
        /// </summary>
        /// <summary>先从本地缓存找演员原图（slug / 网址里的 slug / 演员名依次试），没有才联网。</summary>
        private static byte[] CachedPortrait(RecropJob job)
        {
            if (job == null) return null;
            try
            {
                var idx = job.Index < 1 ? 1 : job.Index;

                if (!string.IsNullOrWhiteSpace(job.Slug))
                {
                    var hit = ShotCache.TryGetCachedPic(job.Slug, idx);
                    if (hit != null) return hit;
                }

                if (!string.IsNullOrWhiteSpace(job.Target))
                {
                    var slug = BabepediaClient.ExtractSlug(job.Target);
                    if (!string.IsNullOrWhiteSpace(slug))
                    {
                        var hit = ShotCache.TryGetCachedPic(slug, idx);
                        if (hit != null) return hit;
                    }
                }

                return ShotCache.TryGetCached(job.Person.Name, idx);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>某个媒体库里的全部演员（按名字去重），顺带给出影片数和演员条目数。</summary>
        private Dictionary<string, PersonInfo> CollectLibraryPeople(BaseItem lib, CancellationToken ct, out int moviesCount, out int infoCount)
        {
            var movies = _library.GetItemList(new InternalItemsQuery
            {
                ParentIds = new[] { lib.InternalId },
                Recursive = true,
                IncludeItemTypes = new[] { "Movie" },
                Limit = 100000
            }) ?? new BaseItem[0];

            moviesCount = movies.Count();
            infoCount = 0;
            var people = new Dictionary<string, PersonInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in movies)
            {
                if (ct.IsCancellationRequested) break;
                var infos = _library.GetItemPeople(m);
                if (infos == null) continue;
                foreach (var pi in infos)
                {
                    if (pi == null || string.IsNullOrWhiteSpace(pi.Name)) continue;
                    infoCount++;
                    if (!people.ContainsKey(pi.Name)) people[pi.Name] = pi;
                }
            }

            return people;
        }

        /// <summary>名字 → Person 条目：本地一次性查出来做对照，不逐个搜索。</summary>
        private Dictionary<string, Person> PersonIndex()
        {
            var byName = new Dictionary<string, Person>(StringComparer.OrdinalIgnoreCase);
            var all = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Person" },
                Recursive = true,
                Limit = 500000
            });
            if (all == null) return byName;

            foreach (var item in all)
            {
                var p = item as Person;
                if (p == null || string.IsNullOrWhiteSpace(p.Name)) continue;
                if (!byName.ContainsKey(p.Name)) byName[p.Name] = p;
            }

            return byName;
        }

        // 重裁进度（页面轮询用，任务在后台跑，关掉网页也继续）
        public static int RecropTotal, RecropDone, RecropOk, RecropFace, RecropRule, RecropNoImage, RecropFailed, RecropCache, RecropNet;
        public static string RecropState = "未开始";

        private sealed class RecropJob
        {
            public Person Person;
            public string Slug;   // 条目里已经记录的 babepedia 资料页 slug
            public string Target; // 没有 slug 时用对照表里的目标（资料页网址或名字）
            public int Index = 1; // 用 babepedia 的第几张照片（1-4），手动换过就记住
        }

        /// <summary>
        /// 把「插件设置里那个媒体库」的演员头像，按当前裁剪设置重写一遍。
        /// 只重下这些演员已知资料页上的头像，不重新识别演员、不动简介。
        /// 先按库取演员，不扫全库；库里有演员但还没采到 babepedia 页面的，会单独报个数。
        /// </summary>
        public async Task<string> RecropAllAsync(bool dryRun, int limit, CancellationToken ct)
        {
            var cfg = Settings.Load();
            if (!cfg.SquareAvatar)
            {
                return "裁剪已关闭：请先在插件设置里打开「裁成方形头像」。";
            }

            // 范围就是对照表网页顶部选的那个媒体库，不是全库演员
            var libId = Scope.Resolve(_library, _log);
            if (libId <= 0)
            {
                return "还没定下处理范围：打开对照表网页，在顶部选一个媒体库。";
            }

            var lib = _library.GetItemById(libId);
            if (lib == null)
            {
                return "找不到媒体库: " + libId;
            }

            int moviesCount, infoCount;
            var names = CollectLibraryPeople(lib, ct, out moviesCount, out infoCount);
            var byName = PersonIndex();

            // 对照表里忽略掉的演员直接跳过（巡检也不处理他们），不占重裁名额
            var ignoredSet = IgnoreList.Load();
            int ignored = 0;
            if (ignoredSet.Count > 0)
            {
                foreach (var name in new List<string>(names.Keys))
                {
                    if (!IgnoreList.Contains(ignoredSet, name)) continue;
                    names.Remove(name);
                    ignored++;
                }
            }

            var map = NameMap.Load();
            var jobs = new List<RecropJob>();
            int viaMap = 0, noPage = 0;
            foreach (var name in names.Keys)
            {
                if (ct.IsCancellationRequested) break;

                Person person;
                if (!byName.TryGetValue(name, out person) || person == null) continue;

                var job = new RecropJob { Person = person, Index = PickBestPhotoIndex(person.Name, cfg) };
                string slug;
                if (person.ProviderIds != null
                    && person.ProviderIds.TryGetValue("Babepedia", out slug)
                    && !string.IsNullOrWhiteSpace(slug))
                {
                    job.Slug = slug;
                }
                else
                {
                    // 还没采到资料页，但对照表里指定了网址/名字的，也一起裁
                    var target = NameMap.Lookup(map, person.Name);
                    if (string.IsNullOrWhiteSpace(target))
                    {
                        noPage++;
                        continue;
                    }

                    job.Target = target;
                    viaMap++;
                }

                jobs.Add(job);
            }

            if (limit > 0 && jobs.Count > limit) jobs = jobs.Take(limit).ToList();

            int done = 0, ok = 0, failed = 0, noImage = 0, face = 0, rule = 0, fromCache = 0, fromNet = 0;

            RecropTotal = jobs.Count;
            RecropDone = RecropOk = RecropFace = RecropRule = RecropNoImage = RecropFailed = RecropCache = RecropNet = 0;
            var lowScoreStart = FaceDetector.LowScoreCount;
            RecropState = "裁剪中";
            if (_log != null)
            {
                _log.Info(string.Format(
                    "重裁头像开始{0}：媒体库「{1}」影片 {2} 部，演员条目 {3} 条、去重 {4} 位，忽略名单跳过 {5} 位，可重裁 {6} 位（其中对照表补 {7} 位），另有 {8} 位还没有 babepedia 页面",
                    dryRun ? "（dryRun，未写入）" : string.Empty, lib.Name, moviesCount, infoCount, names.Count + ignored, ignored, jobs.Count, viaMap, noPage));
            }

            foreach (var job in jobs)
            {
                if (ct.IsCancellationRequested) break;
                done++;

                var online = false;
                try
                {
                    // 先看本地缓存（babepedia-images 里存的原图），没有再打 babepedia
                    var bytes = CachedPortrait(job);

                    if (bytes == null)
                    {
                        online = true;

                        BabeProfile profile = null;
                        if (!string.IsNullOrEmpty(job.Slug))
                        {
                            profile = await BabepediaClient.FetchSlugAsync(job.Slug, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            profile = await BabepediaClient.FetchByTargetAsync(job.Target, ct).ConfigureAwait(false);
                        }

                        var photoIndex = job.Index < 1 ? 1 : job.Index;
                        bytes = profile == null ? null : await BabepediaClient.FetchShotAsync(profile, photoIndex, ct).ConfigureAwait(false);

                        // 顺手写进缓存，下次重裁直接命中
                        if (bytes != null && bytes.Length >= 1024)
                        {
                            var key = !string.IsNullOrWhiteSpace(job.Slug) ? job.Slug : (profile == null ? null : profile.Slug);
                            if (!string.IsNullOrWhiteSpace(key)) ShotCache.SavePic(key, photoIndex, bytes);
                            if (profile != null && !string.IsNullOrWhiteSpace(profile.Name)) ShotCache.SavePic(profile.Name, photoIndex, bytes);
                        }
                    }
                    else
                    {
                        fromCache++;
                    }

                    if (bytes == null || bytes.Length < 1024)
                    {
                        noImage++;
                    }
                    else if (dryRun)
                    {
                        ok++;
                        if (_log != null) _log.Info("[dryRun] 重裁头像: {0}", job.Person.Name);
                    }
                    else if (await UploadImageAsync(job.Person, bytes, cfg, ct).ConfigureAwait(false))
                    {
                        ok++;
                        if (online) fromNet++;
                        if (string.Equals(SquareCrop.LastMode, "face", StringComparison.Ordinal)) face++;
                        else rule++;
                    }
                    else
                    {
                        failed++;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception e)
                {
                    failed++;
                    if (_log != null) _log.Warn("重裁头像失败 {0}: {1}", job.Person.Name, e.Message);
                }

                RecropDone = done;
                RecropOk = ok;
                RecropFace = face;
                RecropRule = rule;
                RecropNoImage = noImage;
                RecropFailed = failed;
                RecropCache = fromCache;
                RecropNet = fromNet;

                if (_log != null && done % 20 == 0)
                {
                    _log.Info(string.Format("重裁进度 {0}/{1}：成功 {2}（人脸 {3} / 规则 {4}，缓存 {5} / 下载 {6}），无图 {7}，失败 {8}",
                        done, jobs.Count, ok, face, rule, fromCache, fromNet, noImage, failed));
                }

                try
                {
                    // 联网取图的才慢慢来，别把 babepedia 惹毛；缓存命中不用等
                    await Task.Delay(online ? 300 : 20, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            RecropState = "完成";

            var msg = string.Format(
                "重裁头像{0}：媒体库「{1}」，可重裁 {2} 位（忽略名单跳过 {3} 位），本次处理 {4}，成功 {5}（人脸 {6} / 规则 {7}，缓存 {8} / 下载 {9}），无图 {10}，失败 {11}，另有 {12} 位还没有 babepedia 页面{13}",
                dryRun ? "（dryRun，未写入）" : string.Empty, lib.Name, jobs.Count, ignored, done, ok, face, rule, fromCache, fromNet, noImage, failed, noPage,
                FaceDetector.LowScoreCount - lowScoreStart > 0
                    ? string.Format("；规则里 {0} 张是人脸检测分数过低回退的", FaceDetector.LowScoreCount - lowScoreStart)
                    : string.Empty);
            if (_log != null) _log.Info(msg);
            return msg;
        }

        /// <summary>
        /// 把某位演员的 babepedia 第 index 张照片裁好写回 Emby，并记住这个序号。
        /// 返回 null 表示成功，否则是错误说明。
        /// </summary>
        public async Task<string> ApplyPhotoAsync(Person person, int index, CancellationToken ct)
        {
            if (person == null) return "找不到演员";
            if (index < 1 || index > 4) index = 1;

            var cfg = Settings.Load();
            if (string.IsNullOrWhiteSpace(cfg.EmbyApiKey)) return "没配置 Emby API Key，写不了头像";

            string slug;
            if (person.ProviderIds == null
                || !person.ProviderIds.TryGetValue("Babepedia", out slug)
                || string.IsNullOrWhiteSpace(slug))
            {
                slug = null;
            }

            var map = NameMap.Load();
            var target = NameMap.Lookup(map, person.Name);
            if (string.IsNullOrWhiteSpace(slug) && !string.IsNullOrWhiteSpace(target))
            {
                slug = BabepediaClient.ExtractSlug(target);
            }

            // 先看缓存，没有再联网
            BabepediaClient.LastStatus = 0;
            BabepediaClient.LastError = string.Empty;
            byte[] bytes = null;
            if (!string.IsNullOrWhiteSpace(slug)) bytes = ShotCache.TryGetCachedPic(slug, index);
            if (bytes == null) bytes = ShotCache.TryGetCached(person.Name, index);
            var fromCache = bytes != null;

            if (bytes == null)
            {
                BabeProfile profile = null;
                if (!string.IsNullOrWhiteSpace(slug))
                {
                    profile = await BabepediaClient.FetchSlugAsync(slug, ct).ConfigureAwait(false);
                }
                else if (!string.IsNullOrWhiteSpace(target))
                {
                    profile = await BabepediaClient.FetchByTargetAsync(target, ct).ConfigureAwait(false);
                }

                bytes = profile == null ? null : await BabepediaClient.FetchShotAsync(profile, index, ct).ConfigureAwait(false);
                if (bytes == null && !string.IsNullOrWhiteSpace(slug)) bytes = ShotCache.GetPic(slug, index);

                if (bytes != null && bytes.Length >= 1024)
                {
                    if (!string.IsNullOrWhiteSpace(slug)) ShotCache.SavePic(slug, index, bytes);
                    if (profile != null && !string.IsNullOrWhiteSpace(profile.Name)) ShotCache.SavePic(profile.Name, index, bytes);
                }
            }

            if (bytes == null || bytes.Length < 1024)
            {
                var why = BabepediaClient.LastError;
                if (string.IsNullOrWhiteSpace(why))
                {
                    why = BabepediaClient.LastStatus > 0
                        ? "HTTP " + BabepediaClient.LastStatus
                        : "没有取到内容（超时、代理不通，或 babepedia 上没有这张）";
                }
                if (_log != null) _log.Warn(string.Format("取图失败 {0} 第 {1} 张（页面 {2}）: {3}", person.Name, index, slug ?? "未指定", why));
                return "第 " + index + " 张取不到：" + why;
            }

            if (!await UploadImageAsync(person, bytes, cfg, ct).ConfigureAwait(false)) return "写回 Emby 失败";

            PhotoChoice.Set(person.Name, index);
            if (_log != null)
            {
                _log.Info(string.Format("头像换成第 {0} 张: {1}（{2}）", index, person.Name, fromCache ? "缓存" : "新下载"));
            }

            return null;
        }

        private static string _actorsJson;
        private static DateTime _actorsAt = DateTime.MinValue;

        /// <summary>对照表页面「演员头像预览」用：本库里已有 babepedia 页面的演员清单（60 秒内复用）。</summary>
        public string ActorsJson(CancellationToken ct)
        {
            if (_actorsJson != null && (DateTime.UtcNow - _actorsAt).TotalSeconds < 60) return _actorsJson;

            var libId = Scope.Resolve(_library, _log);
            if (libId <= 0)
            {
                return "{\"ok\":false,\"error\":\"还没选处理范围：在对照表网页顶部选媒体库\"}";
            }

            var lib = _library.GetItemById(libId);
            if (lib == null) return "{\"ok\":false,\"error\":\"找不到媒体库\"}";

            int moviesCount, infoCount;
            var names = CollectLibraryPeople(lib, ct, out moviesCount, out infoCount);
            var byName = PersonIndex();
            var map = NameMap.Load();
            var ignoredSet = IgnoreList.Load();
            var choices = PhotoChoice.Load();

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"library\":\"").Append(MiniJson.Escape(lib.Name)).Append("\",\"actors\":[");

            var first = true;
            foreach (var name in names.Keys)
            {
                if (ct.IsCancellationRequested) break;
                if (IgnoreList.Contains(ignoredSet, name)) continue;

                // 头像预览只显示对照表里已填网址的演员：只有他们参与补图和裁剪
                var target = NameMap.Lookup(map, name);
                if (string.IsNullOrWhiteSpace(target)) continue;

                Person person;
                byName.TryGetValue(name, out person);

                string slug = null;
                if (person != null && person.ProviderIds != null)
                {
                    string v;
                    if (person.ProviderIds.TryGetValue("Babepedia", out v)) slug = v;
                }

                if (string.IsNullOrWhiteSpace(slug)) slug = BabepediaClient.ExtractSlug(target);
                if (string.IsNullOrWhiteSpace(slug)) slug = target.Trim();
                if (string.IsNullOrWhiteSpace(slug)) continue;

                var url = target.Trim();
                int idx;
                if (!choices.TryGetValue(name, out idx) || idx < 1 || idx > 4) idx = 1;

                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"name\":\"").Append(MiniJson.Escape(name))
                  .Append("\",\"target\":\"").Append(MiniJson.Escape(url))
                  .Append("\",\"index\":").Append(idx).Append('}');
            }

            sb.Append("]}");

            _actorsJson = sb.ToString();
            _actorsAt = DateTime.UtcNow;
            return _actorsJson;
        }

        private static string _noPageJson;
        private static DateTime _noPageAt = DateTime.MinValue;

        /// <summary>
        /// 本库里「还没有采到 babepedia 页面」的演员名单（对照表页面用）。
        /// 判断标准和重裁一致：条目里没有 babepedia 页 slug，对照表里也没有指定地址。
        /// </summary>
        public string NoPageJson(CancellationToken ct)
        {
            if (_noPageJson != null && (DateTime.UtcNow - _noPageAt).TotalSeconds < 60) return _noPageJson;

            var libId = Scope.Resolve(_library, _log);
            if (libId <= 0)
            {
                return "{\"ok\":false,\"error\":\"还没选处理范围：在对照表网页顶部选媒体库\"}";
            }

            var lib = _library.GetItemById(libId);
            if (lib == null)
            {
                return "{\"ok\":false,\"error\":\"找不到媒体库\"}";
            }

            int moviesCount, infoCount;
            var names = CollectLibraryPeople(lib, ct, out moviesCount, out infoCount);
            var byName = PersonIndex();
            var map = NameMap.Load();
            var ignoredSet = IgnoreList.Load();

            var dismissedSet = NoPageDismiss.Load();
            var noPage = new List<string>();
            var ignored = 0;
            var withPage = 0;
            var dismissed = 0;
            foreach (var name in names.Keys)
            {
                if (ct.IsCancellationRequested) break;

                if (IgnoreList.Contains(ignoredSet, name))
                {
                    ignored++;
                    continue;
                }

                // 用户在对照表里删掉过条目 = 确认这个人 babepedia 上没有页面，
                // 不再列进补全名单，否则一键补全又会按名字编出一个错网址
                if (NoPageDismiss.Contains(dismissedSet, name))
                {
                    dismissed++;
                    continue;
                }

                Person person;
                byName.TryGetValue(name, out person);

                string slug;
                if (person != null && person.ProviderIds != null
                    && person.ProviderIds.TryGetValue("Babepedia", out slug)
                    && !string.IsNullOrWhiteSpace(slug))
                {
                    withPage++;
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(NameMap.Lookup(map, name)))
                {
                    withPage++;
                    continue;
                }

                noPage.Add(name);
            }

            noPage.Sort(StringComparer.OrdinalIgnoreCase);

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"library\":\"").Append(MiniJson.Escape(lib.Name)).Append("\",");
            sb.Append("\"movies\":").Append(moviesCount).Append(',');
            sb.Append("\"entries\":").Append(infoCount).Append(',');
            sb.Append("\"total\":").Append(names.Count).Append(',');
            sb.Append("\"withPage\":").Append(withPage).Append(',');
            sb.Append("\"ignored\":").Append(ignored).Append(',');
            sb.Append("\"dismissed\":").Append(dismissed).Append(',');
            sb.Append("\"noPage\":").Append(noPage.Count).Append(',');
            sb.Append("\"names\":[");
            for (var i = 0; i < noPage.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(MiniJson.Escape(noPage[i])).Append('"');
            }
            sb.Append("]}");

            _noPageJson = sb.ToString();
            _noPageAt = DateTime.UtcNow;
            if (_log != null) _log.Info(string.Format("没有 babepedia 页面的演员: {0} 位（本库演员 {1} 位）", noPage.Count, names.Count));
            return _noPageJson;
        }

        public async Task<RunStats> RunAsync(long? onlyMovieId, IProgress<double> progress, CancellationToken ct, int? maxOverride = null, bool mappedOnly = false)
        {
            var cfg = Settings.Load();
            var map = NameMap.Load();
            var stats = new RunStats();
            _faceFallbackWarned = false;
            var faceStart = SquareCrop.FaceCount;
            var ruleStart = SquareCrop.RuleCount;
            var lowScoreStart = FaceDetector.LowScoreCount;
            _lowScoreWarned = false;

            var libId = Scope.Resolve(_library, _log);
            if (libId <= 0)
            {
                _log.Warn("没有可用的媒体库，本次不处理");
                return stats;
            }
            var lib = _library.GetItemById(libId);
            if (lib == null)
            {
                _log.Warn("找不到媒体库: " + libId);
                return stats;
            }

            var movies = new List<BaseItem>();
            if (onlyMovieId.HasValue)
            {
                var one = _library.GetItemById(onlyMovieId.Value);
                if (one != null) movies.Add(one);
            }
            else
            {
                movies.AddRange(_library.GetItemList(new InternalItemsQuery
                {
                    ParentIds = new[] { lib.InternalId },
                    Recursive = true,
                    IncludeItemTypes = new[] { "Movie" },
                    Limit = 100000
                }));
            }

            stats.Movies = movies.Count;

            var people = new Dictionary<string, PersonInfo>(StringComparer.OrdinalIgnoreCase);
            var infoCount = 0;
            foreach (var m in movies)
            {
                var infos = _library.GetItemPeople(m);
                if (infos == null) continue;
                foreach (var pi in infos)
                {
                    if (pi == null) continue;
                    infoCount++;
                    if (string.IsNullOrWhiteSpace(pi.Name)) continue;
                    if (!people.ContainsKey(pi.Name)) people[pi.Name] = pi;
                }
            }
            _log.Info("演员原始条目 {0} 条，去重后 {1} 位", infoCount, people.Count);

            // 忽略名单里的演员如果被重新刮削带回来，先摘掉
            var ignoredSet = IgnoreList.Load();
            if (ignoredSet.Count > 0)
            {
                foreach (var name in new List<string>(people.Keys))
                {
                    if (!IgnoreList.Contains(ignoredSet, name)) continue;
                    var strip = PersonStripper.Remove(_library, _repo, libId, name, _log);
                    people.Remove(name);
                    if (strip.Movies > 0) _log.Info("重新摘除忽略演员: {0}（影片 {1} 部）", name, strip.Movies);
                }
            }

            var mapped = new List<PersonInfo>();
            var others = new List<PersonInfo>();
            foreach (var pi in people.Values)
            {
                if (NameMap.Lookup(map, pi.Name) != null) mapped.Add(pi);
                else others.Add(pi);
            }

            var limit = maxOverride.HasValue && maxOverride.Value > 0 ? maxOverride.Value : cfg.MaxPerRun;
            var list = new List<PersonInfo>(mapped);
            if (!mappedOnly)
            {
                if (limit <= 0 || others.Count <= limit) list.AddRange(others);
                else list.AddRange(others.Take(limit));
            }

            stats.People = list.Count;
            _log.Info("开始处理演员: {0} 位（映射表命中 {1} 位，影片 {2} 部）", stats.People, mapped.Count, stats.Movies);

            var libOptions = _library.GetLibraryOptions(lib);
            var personCache = new Dictionary<string, Person>(StringComparer.OrdinalIgnoreCase);
            int done = 0;
            int autoMapped = 0;

            // 进程启动后做一次全量回填：库里已经记着 babepedia 页面地址、名字又一致的演员，
            // 直接写进对照表。纯本地数据，不请求 babepedia。
            if (!_backfilled)
            {
                _backfilled = true;
                try
                {
                    var filled = 0;
                    foreach (var pi in people.Values)
                    {
                        var p = ResolvePerson(pi, personCache);
                        if (p == null || string.IsNullOrWhiteSpace(p.Name)) continue;
                        if (NameMap.Lookup(map, p.Name) != null) continue;

                        string slug;
                        if (p.ProviderIds != null
                            && p.ProviderIds.TryGetValue("Babepedia", out slug)
                            && !string.IsNullOrWhiteSpace(slug)
                            && NameMatchesSlug(p.Name, slug)
                            && NameMap.TryAdd(p.Name, PageUrl(slug)))
                        {
                            filled++;
                        }
                    }

                    if (filled > 0)
                    {
                        _log.Info("自动补充对照表 {0} 条（根据库中已有的 babepedia 记录，未发请求）", filled);
                    }
                }
                catch (Exception e)
                {
                    _log.Warn("全量回填对照表失败: " + e.Message);
                }
            }

            foreach (var pi in list)
            {
                ct.ThrowIfCancellationRequested();
                done++;

                var person = ResolvePerson(pi, personCache);
                if (person == null)
                {
                    stats.Skipped++;
                    continue;
                }

                if (IgnoreList.Contains(ignoredSet, person.Name))
                {
                    stats.Skipped++;
                    continue;
                }

                try
                {
                    var target = NameMap.Lookup(map, person.Name);
                    var forced = target != null;

                    // 没有手工映射、但条目里已经记着 babepedia 页面地址：名字一致就顺手补进对照表。
                    // 只用本地数据，不请求 babepedia。
                    if (!forced)
                    {
                        try
                        {
                            string appliedSlug;
                            if (person.ProviderIds != null
                                && person.ProviderIds.TryGetValue("Babepedia", out appliedSlug)
                                && !string.IsNullOrWhiteSpace(appliedSlug)
                                && NameMatchesSlug(person.Name, appliedSlug)
                                && NameMap.TryAdd(person.Name, PageUrl(appliedSlug)))
                            {
                                autoMapped++;
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }

                    // 映射命中、但已经按同一个资料页补全过（头像 + 中文简介 + 记录里的 slug 一致）：
                    // 这一轮没有事情可做，直接跳过，不请求 babepedia。否则每轮巡检都会把这批人重抓一遍。
                    if (forced && AlreadyApplied(person, ExpectedSlug(target)))
                    {
                        stats.Skipped++;
                        continue;
                    }

                    BabeProfile profile = null;

                    if (target != null)
                    {
                        profile = await BabepediaClient.FetchByTargetAsync(target, ct).ConfigureAwait(false);
                        if (profile == null)
                        {
                            stats.Unmatched++;
                            stats.Details.Add(new PersonResult { Name = person.Name, Status = "unmatched", Reason = "映射目标打不开: " + target });
                            _log.Warn("映射目标打不开: {0} -> {1}", person.Name, target);
                            continue;
                        }

                        if (!string.Equals(profile.Name, person.Name, StringComparison.Ordinal))
                        {
                            var outcome = NameMerger.Apply(_library, _repo, libId, person, profile.Name, _log);
                            if (outcome != null)
                            {
                                stats.Renamed++;
                                _log.Info("演员改名: {0} -> {1}（{2}，影片 {3} 部）", outcome.OldName, outcome.NewName, outcome.Note, outcome.Movies);
                                if (outcome.Deleted)
                                {
                                    stats.Updated++;
                                    stats.Details.Add(new PersonResult { Name = outcome.OldName, Status = "merged", Reason = "合并到 " + outcome.NewName });
                                    continue;
                                }
                            }
                        }
                    }

                    // 已经补完（中文简介+头像）的不再重复抓取，否则每轮巡检都会全量重写
                    if (!forced && IsComplete(person))
                    {
                        stats.Skipped++;
                        continue;
                    }

                    var hasImage = person.ImageInfos != null && person.ImageInfos.Length > 0;
                    var hasCn = HasCjk(person.Overview);

                    if (!forced && !cfg.OverwriteExisting && hasImage && hasCn)
                    {
                        stats.Skipped++;
                        continue;
                    }

                    if (profile == null && HasCjk(person.Name))
                    {
                        stats.Unmatched++;
                        stats.Details.Add(new PersonResult { Name = person.Name, Status = "unmatched", Reason = "中文名，babepedia 无对应页面（可在对照表里指定网址）" });
                        continue;
                    }

                    if (profile == null) profile = await BabepediaClient.FetchAsync(person.Name, ct).ConfigureAwait(false);
                    if (profile == null)
                    {
                        stats.Unmatched++;
                        stats.Details.Add(new PersonResult { Name = person.Name, Status = "unmatched", Reason = "babepedia 无同名页面" });
                        continue;
                    }

                    // 演员名和 babepedia 页面名字一致：写进对照表，以后直接按地址取，不再逐个猜名字
                    if (target == null && AutoMap(person.Name, profile))
                    {
                        autoMapped++;
                    }

                    var changed = 0;

                    if (cfg.DryRun)
                    {
                        _log.Info("[dry-run] {0} -> {1}（图={2} 简介={3}）", person.Name, profile.Slug, personalityHasImage(hasImage), profile.Sections.Count);
                        stats.Updated++;
                        stats.Details.Add(new PersonResult { Name = person.Name, Status = "dry-run", Reason = profile.Slug });
                        continue;
                    }

                    try
                    {
                        if (!string.IsNullOrWhiteSpace(profile.Slug))
                        {
                            var oldSlug = person.ProviderIds.ContainsKey("Babepedia") ? person.ProviderIds["Babepedia"] : null;
                            if (!string.Equals(oldSlug, profile.Slug, StringComparison.Ordinal))
                            {
                                person.ProviderIds["Babepedia"] = profile.Slug;
                                changed++;
                            }
                        }
                    }
                    catch (Exception)
                    {
                    }

                    if (!cfg.DryRun)
                    {
                        var bytes = await BabepediaClient.FetchPortraitAsync(profile, ct).ConfigureAwait(false);
                        if (bytes != null && bytes.Length > 1024)
                        {
                            var ok = await UploadImageAsync(person, bytes, cfg, ct).ConfigureAwait(false);
                            if (ok)
                            {
                                stats.Images++;
                                changed++;
                            }
                        }
                    }

                    if (cfg.OverwriteExisting || !hasCn || forced)
                    {
                        var overview = await ProfileText.BuildAsync(profile, cfg, ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(overview))
                        {
                            var same = string.Equals(overview, person.Overview, StringComparison.Ordinal);
                            person.Overview = overview;
                            person.ProviderIds["BabepediaOv"] = OverviewFingerprint(overview);
                            if (!same) stats.Overviews++;
                            changed++;
                        }
                    }

                    if (changed > 0)
                    {
                        Stamp(person);
                        _library.UpdateItem(person, null, ItemUpdateType.MetadataEdit, null);
                    }

                    if (changed > 0)
                    {
                        stats.Updated++;
                        stats.Details.Add(new PersonResult { Name = person.Name, Status = "updated", Reason = profile.Slug });
                    }
                    else
                    {
                        stats.Skipped++;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    stats.Failed++;
                    stats.Details.Add(new PersonResult { Name = person.Name, Status = "failed", Reason = e.Message });
                    _log.Warn("处理 {0} 失败: {1}", person.Name, e.ToString());
                }

                if (done % 25 == 0) WriteReport(stats);
                if (progress != null) progress.Report((double)done / Math.Max(1, list.Count) * 100.0);
                await Task.Delay(700, ct).ConfigureAwait(false);
            }

            if (autoMapped > 0)
            {
                _log.Info("自动补充对照表 {0} 条（名字与 babepedia 页面一致）", autoMapped);
            }

            _log.Info("完成: 更新 {0}（图 {1} / 简介 {2}），改名 {3}，跳过 {4}，无页面 {5}，失败 {6}",
                stats.Updated, stats.Images, stats.Overviews, stats.Renamed, stats.Skipped, stats.Unmatched, stats.Failed);

            var faceRun = SquareCrop.FaceCount - faceStart;
            var ruleRun = SquareCrop.RuleCount - ruleStart;
            var lowScoreRun = FaceDetector.LowScoreCount - lowScoreStart;
            if (faceRun + ruleRun > 0)
            {
                _log.Info("本次头像裁剪: 人脸 {0} 张 / 固定规则 {1} 张{2}", faceRun, ruleRun,
                    lowScoreRun > 0 ? "（其中 " + lowScoreRun + " 张是人脸检测分数过低、回退固定规则）" : string.Empty);
            }

            WriteReport(stats);

            return stats;
        }

    }
}
