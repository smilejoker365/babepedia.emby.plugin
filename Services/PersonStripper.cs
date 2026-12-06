using System;
using System.Collections.Generic;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Logging;

namespace BabepediaEnricher.Services
{
    public sealed class StripResult
    {
        public string Name { get; set; }
        public int Movies { get; set; }
        public bool Deleted { get; set; }
        public string Note { get; set; }
    }

    /// <summary>
    /// 把一个演员从欧美库所有影片的演员表里摘掉（忽略按钮用），
    /// 摘空了就把演员条目本身也删掉。
    /// </summary>
    public static class PersonStripper
    {
        public static StripResult Remove(ILibraryManager library, IItemRepository repo, long libId, string name, ILogger log)
        {
            var result = new StripResult { Name = name };
            if (library == null || string.IsNullOrWhiteSpace(name)) return result;

            var persons = FindPersons(library, name);
            if (persons.Count == 0)
            {
                result.Note = "库里已经没有这个演员";
                return result;
            }

            foreach (var person in persons)
            {
                var movies = NameMerger.ListLibraryMovies(library, libId, person.InternalId, log);
                foreach (var movie in movies)
                {
                    if (StripOne(library, movie.InternalId, person.InternalId)) result.Movies++;
                }

                if (NameMerger.CountLinks(library, person.InternalId, log) == 0)
                {
                    try
                    {
                        if (repo != null)
                        {
                            repo.DeleteItems(new[] { person.InternalId });
                            result.Deleted = true;
                        }
                    }
                    catch (Exception e)
                    {
                        if (log != null) log.Warn("删除演员条目失败: " + e.Message);
                    }
                }
            }

            return result;
        }

        /// <summary>影片被重新刮削后，把它身上属于忽略名单的演员再摘掉。</summary>
        public static int RemoveIgnoredFromMovie(ILibraryManager library, long movieId, ILogger log)
        {
            var ignored = IgnoreList.Load();
            if (ignored.Count == 0) return 0;

            try
            {
                var movie = library.GetItemById(movieId);
                if (movie == null) return 0;

                var people = library.GetItemPeople(new InternalPeopleQuery
                {
                    ItemIds = new[] { movie.InternalId },
                    EnableIds = true
                });
                if (people == null || people.Count == 0) return 0;

                var before = people.Count;
                people.RemoveAll(x => x != null && IgnoreList.Contains(ignored, x.Name));
                if (people.Count == before) return 0;

                library.UpdatePeople(movie, people, false);
                if (log != null) log.Info("已把忽略名单里的演员从影片 {0} 摘掉 {1} 位", movie.Name, before - people.Count);
                return before - people.Count;
            }
            catch (Exception e)
            {
                if (log != null) log.Warn("摘除忽略演员失败: " + e.Message);
                return 0;
            }
        }

        private static bool StripOne(ILibraryManager library, long movieId, long personId)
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

                var before = people.Count;
                people.RemoveAll(x => x != null && x.Id == personId);
                if (people.Count == before) return false;

                library.UpdatePeople(movie, people, false);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static List<Person> FindPersons(ILibraryManager library, string name)
        {
            var list = new List<Person>();
            try
            {
                var items = library.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { "Person" },
                    Recursive = true,
                    NameStartsWith = name.Trim(),
                    Limit = 20
                });
                if (items == null) return list;

                foreach (var item in items)
                {
                    var p = item as Person;
                    if (p != null && string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)) list.Add(p);
                }
            }
            catch (Exception)
            {
            }

            return list;
        }
    }
}
