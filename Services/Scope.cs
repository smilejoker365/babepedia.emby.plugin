using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;

namespace BabepediaEnricher.Services
{
    /// <summary>一个媒体库的最小信息，给网页下拉框用。</summary>
    public sealed class LibraryEntry
    {
        public long Id;
        public string Name;
    }

    /// <summary>
    /// 处理范围：插件自己的后台任务（巡检、重裁、校验、抓图、演员名单）不是 Emby 刮削调进来的，
    /// 请求里没有媒体库上下文，所以要单独记一个媒体库。
    /// 在对照表网页顶部选，存在 babepedia-scope.json；没选过就自动挑一个。
    /// </summary>
    public static class Scope
    {
        public static string DefaultPath => Paths.Config("babepedia-scope.json");

        private static readonly object Lock = new object();
        private static long _cached;
        private static DateTime _cachedAt = DateTime.MinValue;

        /// <summary>读已保存的选择，0 = 还没存过。</summary>
        public static long Load()
        {
            try
            {
                foreach (var kv in MiniJson.FlatFile(DefaultPath))
                {
                    if (!string.Equals(kv.Key, "libraryId", StringComparison.OrdinalIgnoreCase)) continue;
                    long id;
                    if (long.TryParse((kv.Value ?? string.Empty).Trim().Trim('"'), out id)) return id;
                }
            }
            catch (Exception)
            {
            }

            return 0;
        }

        public static void Save(long id)
        {
            try
            {
                var dir = Path.GetDirectoryName(DefaultPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(DefaultPath,
                    "{\n  \"libraryId\": \"" + id + "\"\n}\n",
                    new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }

            lock (Lock)
            {
                _cached = id;
                _cachedAt = DateTime.UtcNow;
            }
        }

        /// <summary>所有媒体库（Emby 里叫 CollectionFolder），按名字排序。</summary>
        public static List<LibraryEntry> Libraries(ILibraryManager library)
        {
            var result = new List<LibraryEntry>();
            if (library == null) return result;

            List<BaseItem> folders = null;
            try
            {
                var root = library.RootFolder;
                if (root != null)
                {
                    folders = library.GetItemList(new InternalItemsQuery
                    {
                        ParentIds = new[] { root.InternalId },
                        Recursive = true,
                        IncludeItemTypes = new[] { "CollectionFolder" },
                        Limit = 500
                    })?.ToList();
                }
            }
            catch (Exception)
            {
            }

            if (folders == null || folders.Count == 0)
            {
                try
                {
                    folders = library.GetItemList(new InternalItemsQuery
                    {
                        Recursive = true,
                        IncludeItemTypes = new[] { "CollectionFolder" },
                        Limit = 500
                    })?.ToList();
                }
                catch (Exception)
                {
                    folders = null;
                }
            }

            if (folders == null) return result;

            foreach (var f in folders)
            {
                if (f == null || f.InternalId <= 0) continue;
                result.Add(new LibraryEntry { Id = f.InternalId, Name = f.Name ?? ("库 " + f.InternalId) });
            }

            return result.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static string NameOf(ILibraryManager library, long id)
        {
            if (id <= 0 || library == null) return string.Empty;
            try
            {
                var item = library.GetItemById(id);
                return item == null ? string.Empty : (item.Name ?? string.Empty);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        /// <summary>当前生效的媒体库内部 ID；0 = 定不下来（这时后台任务不干活）。</summary>
        public static long Resolve(ILibraryManager library, ILogger log, bool autoDetect = true)
        {
            if (library == null) return 0;

            long id;
            lock (Lock)
            {
                if (_cached > 0 && (DateTime.UtcNow - _cachedAt).TotalSeconds < 30) id = _cached;
                else id = 0;
            }

            if (id <= 0) id = Load();

            if (id > 0 && Exists(library, id))
            {
                Cache(library, id);
                return id;
            }

            if (!autoDetect) return 0;

            lock (Lock)
            {
                // 同一个进程里只自动识别一次，避免并发重复扫库
                if (_cached > 0 && Exists(library, _cached))
                {
                    Cache(library, _cached);
                    return _cached;
                }

                var legacy = LegacyLibraryId();
                if (legacy > 0 && Exists(library, legacy))
                {
                    Save(legacy);
                    if (log != null) log.Info("处理范围沿用旧的媒体库设置: {0}", Describe(library, legacy));
                    return legacy;
                }

                var pick = AutoDetect(library, log);
                if (pick > 0)
                {
                    Save(pick);
                    if (log != null) log.Info("处理范围自动识别为 {0}", Describe(library, pick));
                }
                else if (log != null)
                {
                    log.Warn("没有可用的媒体库，处理范围没定下来");
                }

                return pick;
            }
        }

        public static string Describe(ILibraryManager library, long id)
        {
            var name = NameOf(library, id);
            return string.IsNullOrEmpty(name) ? ("库 " + id) : (name + "（" + id + "）");
        }

        private static void Cache(ILibraryManager library, long id)
        {
            lock (Lock)
            {
                _cached = id;
                _cachedAt = DateTime.UtcNow;
            }
        }

        private static bool Exists(ILibraryManager library, long id)
        {
            try
            {
                return library.GetItemById(id) != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 0.108 及以前设置页里那项「媒体库 ID」。直接从配置 JSON 里读出来，迁移一次；
        /// 设置项已经删掉，这里只是不让老配置白丢。
        /// </summary>
        private static long LegacyLibraryId()
        {
            var names = new[] { "Babepedia Enricher.json", "BabepediaEnricher.json" };
            foreach (var name in names)
            {
                try
                {
                    var path = Paths.Config(name);
                    if (!File.Exists(path)) continue;
                    var text = File.ReadAllText(path);
                    var key = text.IndexOf("\"LibraryId\"", StringComparison.OrdinalIgnoreCase);
                    if (key < 0) continue;
                    var colon = text.IndexOf(':', key);
                    if (colon < 0) continue;
                    var end = text.IndexOfAny(new[] { ',', '}', '\r', '\n' }, colon);
                    if (end < 0) end = text.Length;
                    var raw = text.Substring(colon + 1, end - colon - 1).Trim().Trim('"');
                    long id;
                    if (long.TryParse(raw, out id) && id > 0) return id;
                }
                catch (Exception)
                {
                }
            }

            return 0;
        }

        /// <summary>
        /// 没选过时自动挑：哪个库的演员跟对照表重合最多就选哪个（欧美库一眼就分辨出来了）。
        /// 对照表还空着就取名字排第一个的库，用户可以在网页顶部改。
        /// </summary>
        private static long AutoDetect(ILibraryManager library, ILogger log)
        {
            var libs = Libraries(library);
            if (libs.Count == 0) return 0;
            if (libs.Count == 1) return libs[0].Id;

            var map = NameMap.Load();
            if (map.Count == 0) return libs[0].Id;

            long best = 0;
            var bestScore = -1;
            foreach (var entry in libs)
            {
                var item = library.GetItemById(entry.Id);
                if (item == null) continue;

                var score = 0;
                try
                {
                    var movies = library.GetItemList(new InternalItemsQuery
                    {
                        ParentIds = new[] { item.InternalId },
                        Recursive = true,
                        IncludeItemTypes = new[] { "Movie" },
                        Limit = 300
                    });
                    if (movies != null)
                    {
                        foreach (var m in movies)
                        {
                            var people = library.GetItemPeople(m);
                            if (people == null) continue;
                            foreach (var pi in people)
                            {
                                if (pi == null || string.IsNullOrWhiteSpace(pi.Name)) continue;
                                if (map.ContainsKey(pi.Name)) score++;
                            }
                        }
                    }
                }
                catch (Exception)
                {
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    best = entry.Id;
                }
            }

            if (log != null && best > 0)
            {
                log.Info("自动识别处理范围: {0}（对照表重合 {1} 条演员记录）", Describe(library, best), Math.Max(0, bestScore));
            }

            return best;
        }
    }
}
