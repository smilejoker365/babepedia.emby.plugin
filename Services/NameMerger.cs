using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Logging;

namespace BabepediaEnricher.Services
{
    public sealed class MergeOutcome
    {
        public string OldName { get; set; }
        public string NewName { get; set; }
        public bool Merged { get; set; }
        public bool Deleted { get; set; }
        public int Movies { get; set; }
        public string Note { get; set; }
    }

    /// <summary>
    /// 把 Emby 里的演员改成 babepedia 官方写法。
    /// 如果官方名字在同一个媒体库里已经有了，就把影片挂到已有条目上并删掉旧条目，
    /// 否则直接改名（影片挂的还是同一个 id，演员页立刻显示新名字）。
    /// </summary>
    public static class NameMerger
    {
        public static MergeOutcome Apply(ILibraryManager library, IItemRepository repo, long libId, Person person, string official, ILogger log)
        {
            if (library == null || person == null || string.IsNullOrWhiteSpace(official)) return null;
            official = Clean(official);
            if (official.Length == 0) return null;

            if (string.Equals(person.Name, official, StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(person.Name, official, StringComparison.Ordinal)) return null;
                var o = new MergeOutcome { OldName = person.Name, NewName = official, Note = "统一成官网大小写" };
                Rename(library, person, official, log);
                return o;
            }

            var canonical = FindCanonical(library, libId, person, official);
            if (canonical == null)
            {
                var renamed = new MergeOutcome { OldName = person.Name, NewName = official, Note = "改名" };
                Rename(library, person, official, log);
                return renamed;
            }

            var movies = ListLibraryMovies(library, libId, person.InternalId, log);
            var moved = 0;
            foreach (var movie in movies)
            {
                if (MoveOne(library, movie, person, canonical, log)) moved++;
            }

            var outcome = new MergeOutcome
            {
                OldName = person.Name,
                NewName = official,
                Merged = true,
                Movies = moved,
                Note = "合并到已有条目 " + canonical.InternalId
            };

            var remain = CountLinks(library, person.InternalId, log);
            if (remain == 0)
            {
                try
                {
                    if (repo != null)
                    {
                        repo.DeleteItems(new[] { person.InternalId });
                        outcome.Deleted = true;
                        outcome.Note += "，旧条目已删除";
                    }
                    else
                    {
                        outcome.Note += "，repository 不可用，旧条目暂留";
                    }
                }
                catch (Exception e)
                {
                    outcome.Note += "，删除旧条目失败: " + e.Message;
                }
            }
            else
            {
                outcome.Note += "，仍有 " + remain + " 处引用未动";
            }

            return outcome;
        }

        /// <summary>在同一个媒体库里找已经叫这个名字、且至少挂着一部片的演员条目。</summary>
        private static Person FindCanonical(ILibraryManager library, long libId, Person person, string official)
        {
            try
            {
                var list = library.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { "Person" },
                    Recursive = true,
                    NameStartsWith = official,
                    Limit = 30
                });
                if (list == null) return null;

                foreach (var item in list)
                {
                    var p = item as Person;
                    if (p == null || p.InternalId == person.InternalId) continue;
                    if (!string.Equals(p.Name, official, StringComparison.OrdinalIgnoreCase)) continue;
                    if (ListLibraryMovies(library, libId, p.InternalId).Count > 0) return p;
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

        public static List<BaseItem> ListLibraryMovies(ILibraryManager library, long libId, long personId, ILogger log = null)
        {
            var result = new List<BaseItem>();
            try
            {
                var movies = library.GetItemList(new InternalItemsQuery
                {
                    ParentIds = new[] { libId },
                    Recursive = true,
                    IncludeItemTypes = new[] { "Movie" },
                    Limit = 100000
                });
                if (movies == null || movies.Length == 0) return result;

                var ids = new List<long>(movies.Length);
                foreach (var m in movies) ids.Add(m.InternalId);

                var links = library.GetItemPeople(new InternalPeopleQuery
                {
                    ItemIds = ids.ToArray(),
                    EnableIds = true
                });
                if (links == null) return result;

                var seen = new HashSet<long>();
                foreach (var pi in links)
                {
                    if (pi == null || pi.Id != personId) continue;
                    if (!seen.Add(pi.ItemId)) continue;
                    var item = library.GetItemById(pi.ItemId);
                    if (item != null) result.Add(item);
                }

                if (log != null) log.Info("合并查询: 演员 {0} 在库内影片 {1} 部（共查 {2} 部）", personId, result.Count, movies.Length);
            }
            catch (Exception e)
            {
                if (log != null) log.Warn("查询演员影片失败: " + e.Message);
            }

            return result;
        }

        public static int CountLinks(ILibraryManager library, long personId, ILogger log = null)
        {
            try
            {
                var list = library.GetItemList(new InternalItemsQuery
                {
                    PersonIds = new[] { personId },
                    Recursive = true,
                    Limit = 50
                });
                var n = list == null ? 0 : list.Length;
                if (log != null) log.Info("合并检查: 演员 {0} 剩余引用 {1} 处", personId, n);
                return n;
            }
            catch (Exception e)
            {
                if (log != null) log.Warn("检查剩余引用失败: " + e.Message);
                return 99;
            }
        }

        private static bool MoveOne(ILibraryManager library, BaseItem movie, Person oldPerson, Person canonical, ILogger log = null)
        {
            try
            {
                var people = library.GetItemPeople(new InternalPeopleQuery
                {
                    ItemIds = new[] { movie.InternalId },
                    EnableIds = true
                });
                if (people == null || people.Count == 0) return false;

                var idx = people.FindIndex(x => x != null && x.Id == oldPerson.InternalId);
                if (idx < 0) return false;

                var role = people[idx].Role;
                var type = people[idx].Type;
                var hasCanon = people.Any(x => x != null && x.Id == canonical.InternalId);

                people.RemoveAll(x => x != null && x.Id == oldPerson.InternalId);
                if (!hasCanon)
                {
                    var np = new PersonInfo { Id = canonical.InternalId, Name = canonical.Name, Role = role, Type = type };
                    if (idx > people.Count) idx = people.Count;
                    people.Insert(idx, np);
                }

                library.UpdatePeople(movie, people, false);
                return true;
            }
            catch (Exception e)
            {
                if (log != null) log.Warn("挂接影片 {0} 到 {1} 失败: {2}", movie.InternalId, canonical.InternalId, e.Message);
                return false;
            }
        }

        private static void Rename(ILibraryManager library, Person person, string official, ILogger log)
        {
            var old = person.Name;
            try
            {
                person.Name = official;
                person.SortName = official;
                if (string.IsNullOrWhiteSpace(person.OriginalTitle)) person.OriginalTitle = old;
            }
            catch (Exception)
            {
            }

            Enricher.StampAndSave(library, person);
            if (log != null) log.Info("演员改名 {0} -> {1}", old, official);
        }

        private static string Clean(string s)
        {
            s = (s ?? string.Empty).Trim();
            while (s.IndexOf("  ", StringComparison.Ordinal) >= 0) s = s.Replace("  ", " ");
            return s;
        }
    }
}
