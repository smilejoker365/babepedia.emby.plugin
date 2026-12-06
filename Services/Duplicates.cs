using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;

namespace BabepediaEnricher.Services
{
    public sealed class DupeEntry
    {
        public long Id { get; set; }
        public string Name { get; set; }
        public int Links { get; set; }
        public bool HasCn { get; set; }
        public bool HasImg { get; set; }
        public string Slug { get; set; }
        public string Source { get; set; }
    }

    public sealed class DupeGroup
    {
        public string Slug { get; set; }
        public string Page { get; set; }
        public bool Confirmed { get; set; }
        public List<DupeEntry> Entries { get; } = new List<DupeEntry>();
    }

    public sealed class DupeMergeResult
    {
        public string Slug { get; set; }
        public long Kept { get; set; }
        public int Merged { get; set; }
        public int Movies { get; set; }
        public int Deleted { get; set; }
        public string Note { get; set; }
    }

    /// <summary>
    /// 库里同一个 babepedia 资料页有多条演员条目（以前别名/垃圾后缀造成的分裂）。
    /// 判定依据是资料页地址一致，不是名字一致：
    /// 每个演员条目的页面 = 插件记录过的页面 > 对照表里填的网址 > 按名字推出来的页面。
    /// 页面不同的同名条目不会被归到一组，也不会被合并。
    /// </summary>
    public static class Duplicates
    {
        public static List<DupeGroup> Find(ILibraryManager library, long libId, ILogger log = null)
        {
            var groups = new List<DupeGroup>();
            if (library == null) return groups;

            try
            {
                var movies = library.GetItemList(new InternalItemsQuery
                {
                    ParentIds = new[] { libId },
                    Recursive = true,
                    IncludeItemTypes = new[] { "Movie" },
                    Limit = 100000
                });
                if (movies == null || movies.Length == 0) return groups;

                var ids = movies.Select(m => m.InternalId).ToArray();
                var links = library.GetItemPeople(new InternalPeopleQuery
                {
                    ItemIds = ids,
                    EnableIds = true
                });
                if (links == null) return groups;

                var counts = new Dictionary<long, int>();
                var names = new Dictionary<long, string>();
                foreach (var pi in links)
                {
                    if (pi == null || pi.Id <= 0) continue;
                    int c;
                    counts.TryGetValue(pi.Id, out c);
                    counts[pi.Id] = c + 1;
                    if (!names.ContainsKey(pi.Id)) names[pi.Id] = pi.Name;
                }

                var map = NameMap.Load();
                var bySlug = new Dictionary<string, DupeGroup>(StringComparer.OrdinalIgnoreCase);

                foreach (var kv in counts)
                {
                    string personName;
                    if (!names.TryGetValue(kv.Key, out personName) || string.IsNullOrWhiteSpace(personName)) continue;

                    Person person;
                    try
                    {
                        person = library.GetItemById(kv.Key) as Person;
                    }
                    catch (Exception)
                    {
                        person = null;
                    }

                    if (person == null) continue;

                    string slug, source;
                    ResolveIdentity(person, map, out slug, out source);
                    if (string.IsNullOrWhiteSpace(slug)) continue;

                    var key = BabepediaClient.Normalize(slug);
                    if (key.Length == 0) continue;

                    DupeGroup group;
                    if (!bySlug.TryGetValue(key, out group))
                    {
                        group = new DupeGroup
                        {
                            Slug = slug,
                            Page = "https://www.babepedia.com/babe/" + Uri.EscapeDataString(slug)
                        };
                        bySlug[key] = group;
                    }

                    group.Entries.Add(new DupeEntry
                    {
                        Id = person.InternalId,
                        Name = person.Name,
                        Links = kv.Value,
                        HasCn = HasCjk(person.Overview),
                        HasImg = HasImage(person),
                        Slug = slug,
                        Source = source
                    });
                }

                foreach (var g in bySlug.Values)
                {
                    if (g.Entries.Count < 2) continue;
                    // 至少要有一条是明确的页面（插件记录或你填的网址），
                    // 两条都只是按名字推出来的，不算「指向同一网址」，不给合并
                    foreach (var e in g.Entries)
                    {
                        if (!string.Equals(e.Source, "按名字", StringComparison.Ordinal)) { g.Confirmed = true; break; }
                    }

                    g.Entries.Sort((a, b) =>
                    {
                        var c = b.Links.CompareTo(a.Links);
                        if (c != 0) return c;
                        c = b.HasCn.CompareTo(a.HasCn);
                        if (c != 0) return c;
                        c = b.HasImg.CompareTo(a.HasImg);
                        if (c != 0) return c;
                        return a.Id.CompareTo(b.Id);
                    });
                    groups.Add(g);
                }

                groups.Sort((a, b) => b.Entries.Sum(x => x.Links).CompareTo(a.Entries.Sum(x => x.Links)));
            }
            catch (Exception e)
            {
                if (log != null) log.Warn("查找同名演员失败: " + e.Message);
            }

            return groups;
        }

        /// <summary>只有资料页一致的条目才会被合并。</summary>
        public static DupeMergeResult Merge(ILibraryManager library, IItemRepository repo, long libId, string slug, ILogger log)
        {
            var result = new DupeMergeResult { Slug = slug };
            if (string.IsNullOrWhiteSpace(slug)) return result;

            var key = BabepediaClient.Normalize(slug);
            var group = Find(library, libId, log).FirstOrDefault(g => BabepediaClient.Normalize(g.Slug) == key);
            if (group == null)
            {
                result.Note = "没有指向同一资料页的重复条目";
                return result;
            }

            if (!group.Confirmed)
            {
                result.Note = "两条都只是按名字推出的页面，先在对照表里填上 babepedia 网址再合并";
                return result;
            }

            return MergeGroup(library, repo, libId, group, key, result, log);
        }

        /// <summary>合并一个已经确定的分组；key 是归一化后的资料页。</summary>
        private static DupeMergeResult MergeGroup(ILibraryManager library, IItemRepository repo, long libId, DupeGroup group, string key, DupeMergeResult result, ILogger log)
        {
            // Emby 会把同名演员归一到一个条目上：往另一个 id 写影片会被它改回来。
            // 先探出 Emby 实际认的 id，否则迁移影片是空转、旧条目也永远删不掉。
            var canonicalId = group.Entries[0].Id;
            foreach (var entry in group.Entries)
            {
                var probed = ProbeCanonical(library, libId, entry.Id, entry.Name, log);
                if (probed != entry.Id)
                {
                    canonicalId = probed;
                    break;
                }
            }

            var keep = group.Entries.FirstOrDefault(x => x.Id == canonicalId) ?? group.Entries[0];
            result.Kept = keep.Id;

            Person canonical;
            try
            {
                canonical = library.GetItemById(keep.Id) as Person;
            }
            catch (Exception)
            {
                canonical = null;
            }

            if (canonical == null)
            {
                result.Note = "保留条目读取失败";
                return result;
            }

            foreach (var entry in group.Entries.Where(x => x.Id != keep.Id))
            {
                Person old;
                try
                {
                    old = library.GetItemById(entry.Id) as Person;
                }
                catch (Exception)
                {
                    old = null;
                }

                if (old == null) continue;

                // 再确认一次页面一致，防止中间被改过
                string oldSlug, oldSource;
                ResolveIdentity(old, NameMap.Load(), out oldSlug, out oldSource);
                if (BabepediaClient.Normalize(oldSlug) != key) continue;

                var movies = NameMerger.ListLibraryMovies(library, libId, old.InternalId, log);
                foreach (var movie in movies)
                {
                    if (MoveOne(library, movie.InternalId, old.InternalId, canonical.InternalId, canonical.Name)) result.Movies++;
                }

                CopyMetadata(library, canonical, old, log);

                result.Merged++;

                if (NameMerger.CountLinks(library, old.InternalId, log) == 0)
                {
                    try
                    {
                        if (repo != null)
                        {
                            repo.DeleteItems(new[] { old.InternalId });
                            result.Deleted++;
                        }
                    }
                    catch (Exception e)
                    {
                        if (log != null) log.Warn("删除重复演员失败: " + e.Message);
                    }
                }
            }

            if (log != null)
            {
                log.Info("合并同名演员 {0}（页面 {1}）: 保留 {2}，合并 {3} 条，迁移影片 {4} 部，删除 {5} 条",
                    keep.Name, group.Page, canonical.InternalId, result.Merged, result.Movies, result.Deleted);
            }

            return result;
        }

        /// <summary>
        /// 自动合并：同名、指向同一 babepedia 资料页，并且至少有一条是明确页面来源的分组。
        /// Emby 在没有 nfo 的片重刮时会重建重复条目，靠这里兜住。
        /// </summary>
        public static int AutoMerge(ILibraryManager library, IItemRepository repo, long libId, ILogger log, int maxGroups = 5)
        {
            var merged = 0;

            try
            {
                var groups = Find(library, libId, log);
                if (groups == null || groups.Count == 0) return 0;

                foreach (var group in groups)
                {
                    if (merged >= maxGroups) break;
                    if (group == null || !group.Confirmed || group.Entries == null || group.Entries.Count < 2) continue;

                    var key = BabepediaClient.Normalize(group.Slug);
                    if (string.IsNullOrWhiteSpace(key)) continue;

                    try
                    {
                        var r = MergeGroup(library, repo, libId, group, key, new DupeMergeResult { Slug = group.Slug }, log);
                        if (r.Merged > 0)
                        {
                            merged++;
                            if (log != null)
                            {
                                log.Info("自动合并重复演员 {0}: 保留 {1}，合并 {2} 条，迁移影片 {3} 部，删除 {4} 条",
                                    group.Slug, r.Kept, r.Merged, r.Movies, r.Deleted);
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        if (log != null) log.Warn("自动合并 " + group.Slug + " 失败: " + e.Message);
                    }
                }
            }
            catch (Exception e)
            {
                if (log != null) log.Warn("自动合并异常: " + e.Message);
            }

            return merged;
        }

        /// <summary>
        /// 探出 Emby 实际认的条目 id：重新保存一次挂着该演员的影片，看它把演员落到哪个 id 上。
        /// </summary>
        private static long ProbeCanonical(ILibraryManager library, long libId, long personId, string name, ILogger log)
        {
            if (string.IsNullOrWhiteSpace(name)) return personId;

            try
            {
                var movies = NameMerger.ListLibraryMovies(library, libId, personId, log);
                if (movies == null || movies.Count == 0) return personId;

                var movie = movies[0];
                var before = library.GetItemPeople(new InternalPeopleQuery
                {
                    ItemIds = new[] { movie.InternalId },
                    EnableIds = true
                });
                if (before == null || !before.Any(x => x != null && x.Id == personId)) return personId;

                library.UpdatePeople(movie, before, false);

                var after = library.GetItemPeople(new InternalPeopleQuery
                {
                    ItemIds = new[] { movie.InternalId },
                    EnableIds = true
                });
                if (after == null) return personId;

                foreach (var p in after)
                {
                    if (p != null && p.Id != personId && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                        return p.Id;
                }
            }
            catch (Exception e)
            {
                if (log != null) log.Warn("探测演员条目失败: " + e.Message);
            }

            return personId;
        }

        /// <summary>把旧条目上的中文简介和提供方 id 补到保留条目上。</summary>
        private static void CopyMetadata(ILibraryManager library, Person target, Person source, ILogger log)
        {
            try
            {
                var changed = false;

                if (!HasCjk(target.Overview) && HasCjk(source.Overview))
                {
                    target.Overview = source.Overview;
                    changed = true;
                }

                if (target.ProviderIds != null && source.ProviderIds != null)
                {
                    foreach (var kv in source.ProviderIds)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                        var exists = target.ProviderIds.Any(x => string.Equals(x.Key, kv.Key, StringComparison.OrdinalIgnoreCase));
                        if (exists) continue;
                        target.ProviderIds[kv.Key] = kv.Value;
                        changed = true;
                    }
                }

                if (changed) library.UpdateItem(target, null, ItemUpdateType.MetadataEdit, null);
            }
            catch (Exception e)
            {
                if (log != null) log.Warn("复制演员资料到保留条目失败: " + e.Message);
            }
        }

        private static void ResolveIdentity(Person person, Dictionary<string, string> map, out string slug, out string source)
        {
            slug = string.Empty;
            source = string.Empty;

            try
            {
                if (person.ProviderIds != null && person.ProviderIds.ContainsKey("Babepedia"))
                {
                    var s = person.ProviderIds["Babepedia"];
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        slug = s.Trim();
                        source = "插件记录";
                        return;
                    }
                }
            }
            catch (Exception)
            {
            }

            var target = NameMap.Lookup(map, person.Name);
            if (!string.IsNullOrWhiteSpace(target))
            {
                var s = BabepediaClient.ExtractSlug(target);
                if (string.IsNullOrWhiteSpace(s)) s = target.Trim().Replace(' ', '_');
                slug = s.Trim();
                source = "对照表";
                return;
            }

            var name = (person.Name ?? string.Empty).Trim();
            if (name.Length == 0) return;
            slug = name.Replace(' ', '_');
            source = "按名字";
        }

        private static bool MoveOne(ILibraryManager library, long movieId, long oldPersonId, long canonicalId, string canonicalName)
        {
            try
            {
                var movie = library.GetItemById(movieId);
                if (movie == null) return false;

                var people = library.GetItemPeople(new InternalPeopleQuery
                {
                    ItemIds = new[] { movieId },
                    EnableIds = true
                });
                if (people == null || people.Count == 0) return false;

                var idx = people.FindIndex(x => x != null && x.Id == oldPersonId);
                if (idx < 0) return false;

                var role = people[idx].Role;
                var type = people[idx].Type;
                var hasCanon = people.Any(x => x != null && x.Id == canonicalId);

                people.RemoveAll(x => x != null && x.Id == oldPersonId);
                if (!hasCanon)
                {
                    var np = new PersonInfo { Id = canonicalId, Name = canonicalName, Role = role, Type = type };
                    if (idx > people.Count) idx = people.Count;
                    people.Insert(idx, np);
                }

                library.UpdatePeople(movie, people, false);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool HasCjk(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (var c in s) if (c >= 0x4E00 && c <= 0x9FFF) return true;
            return false;
        }

        private static bool HasImage(Person person)
        {
            try
            {
                var infos = person.ImageInfos;
                if (infos == null) return false;
                foreach (var i in infos) if (i != null && i.Type == ImageType.Primary) return true;
            }
            catch (Exception)
            {
            }

            return false;
        }
    }
}
