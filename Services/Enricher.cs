using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

        /// <summary>已经按这个资料页补全过：有头像、中文简介，且条目里记录的 babepedia slug 与映射目标一致。</summary>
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
                return a.Length > 0 && string.Equals(a, e, StringComparison.Ordinal);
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

            long libId = 0;
            long.TryParse(cfg.LibraryId, out libId);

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
                    var bytes = await BabepediaClient.FetchPortraitAsync(profile, ct).ConfigureAwait(false);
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
        public async Task<string> RecropAllAsync(bool dryRun, int limit, CancellationToken ct)
        {
            var cfg = Settings.Load();
            if (!cfg.SquareAvatar)
            {
                return "裁剪已关闭：请先在插件设置里打开「裁成方形头像」。";
            }

            var items = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Person" },
                Recursive = true,
            });

            int scanned = 0, done = 0, ok = 0, failed = 0, noImage = 0;
            if (items == null) items = new BaseItem[0];
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested) break;

                var person = item as Person;
                if (person == null) continue;
                scanned++;

                string slug;
                if (person.ProviderIds == null
                    || !person.ProviderIds.TryGetValue("Babepedia", out slug)
                    || string.IsNullOrWhiteSpace(slug))
                {
                    continue;
                }

                if (limit > 0 && done >= limit) break;
                done++;

                try
                {
                    var profile = await BabepediaClient.FetchSlugAsync(slug, ct).ConfigureAwait(false);
                    var bytes = profile == null ? null : await BabepediaClient.FetchPortraitAsync(profile, ct).ConfigureAwait(false);
                    if (bytes == null || bytes.Length < 1024)
                    {
                        noImage++;
                        continue;
                    }

                    if (dryRun)
                    {
                        ok++;
                        if (_log != null) _log.Info("[dryRun] 重裁头像: {0}", person.Name);
                    }
                    else if (await UploadImageAsync(person, bytes, cfg, ct).ConfigureAwait(false))
                    {
                        ok++;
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
                    if (_log != null) _log.Warn("重裁头像失败 {0}: {1}", person.Name, e.Message);
                }

                try
                {
                    // 慢慢来，别把 babepedia 惹毛
                    await Task.Delay(300, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            var msg = string.Format("重裁头像{0}：扫描 {1}，处理 {2}，成功 {3}，无图 {4}，失败 {5}",
                dryRun ? "（dryRun，未写入）" : string.Empty, scanned, done, ok, noImage, failed);
            if (_log != null) _log.Info(msg);
            return msg;
        }

        public async Task<RunStats> RunAsync(long? onlyMovieId, IProgress<double> progress, CancellationToken ct, int? maxOverride = null, bool mappedOnly = false)
        {
            var cfg = Settings.Load();
            var map = NameMap.Load();
            var stats = new RunStats();

            long libId;
            if (!long.TryParse(cfg.LibraryId, out libId))
            {
                _log.Warn("LibraryId 配置无效: " + cfg.LibraryId);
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

            WriteReport(stats);

            return stats;
        }

    }
}
