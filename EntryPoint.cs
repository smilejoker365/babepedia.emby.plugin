using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BabepediaEnricher.Services;
using MediaBrowser.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Logging;

namespace BabepediaEnricher
{
    public class EntryPoint : IServerEntryPoint
    {
        private readonly ILibraryManager _library;
        private readonly IProviderManager _providers;
        private readonly IApplicationHost _host;
        private readonly ILogManager _logs;
        private readonly ILogger _log;
        private readonly IItemRepository _repo;
        private readonly IDirectoryService _dirs;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private DateTime _lastAutoMerge = DateTime.MinValue;

        public EntryPoint(ILibraryManager library, IProviderManager providers, ILogManager logs, IApplicationHost host)
        {
            _library = library;
            _providers = providers;
            _logs = logs;
            _host = host;
            _log = logs.GetLogger("BabepediaEnricher");
            _repo = Enricher.ResolveRepository(host);
            _dirs = Enricher.ResolveDirectoryService(host);
        }

        public void Run()
        {
            _library.ItemAdded += OnItemAdded;
            _library.ItemUpdated += OnItemUpdated;
            ImageProxy.Start(_log);
            AdminPage.Start(_library, _providers, _dirs, _repo, _logs, _gate);
            StartSweeper();
            _log.Info("BabepediaEnricher 已启动，监听新入库影片");
            _log.Info("方形头像裁剪自检: {0}", Services.SquareCrop.SelfTest());
            var faceUrl = Services.FaceDetector.Resolve(Settings.Load().FaceDetectorUrl);
            _log.Info(faceUrl == null
                ? "人脸检测服务未启用，按固定规则裁剪"
                : "人脸检测服务已连接: " + faceUrl);
            _log.Info("对照表页面: {0}", AdminPage.PageStatus);
        }

        private void StartSweeper()
        {
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
                while (true)
                {
                    try
                    {
                        var cfg = Settings.Load();
                        if (cfg != null && cfg.SweepEnabled)
                        {
                            if (await _gate.WaitAsync(TimeSpan.FromMinutes(20)).ConfigureAwait(false))
                            {
                                try
                                {
                                    var enricher = new Enricher(_library, _providers, _dirs, _logs, _repo);
                                    var stats = await enricher.RunAsync(null, null, CancellationToken.None, Math.Max(1, cfg.SweepBatch)).ConfigureAwait(false);
                                    if (stats.Updated > 0 || stats.Renamed > 0)
                                    {
                                        _log.Info("巡检补全: 更新 {0}（图 {1} / 简介 {2}），改名 {3}", stats.Updated, stats.Images, stats.Overviews, stats.Renamed);
                                    }
                                }
                                finally
                                {
                                    _gate.Release();
                                }
                            }
                        }

                        // 同名且资料页一致的重复演员自动合并（Emby 重刮时会重建）
                        if (cfg != null && cfg.AutoMergeDupes && (DateTime.UtcNow - _lastAutoMerge).TotalMinutes >= 10)
                        {
                            _lastAutoMerge = DateTime.UtcNow;
                            long libId = 0;
                            long.TryParse(Settings.Load().LibraryId, out libId);
                            if (libId > 0 && await _gate.WaitAsync(TimeSpan.FromMinutes(10)).ConfigureAwait(false))
                            {
                                try
                                {
                                    var mergedNow = Duplicates.AutoMerge(_library, _repo, libId, _log);
                                    if (mergedNow > 0) _log.Info("自动合并重复演员 {0} 组", mergedNow);
                                }
                                finally
                                {
                                    _gate.Release();
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Warn("巡检异常: " + ex.Message);
                    }

                    var interval = Settings.Load().SweepIntervalMinutes;
                    await Task.Delay(TimeSpan.FromMinutes(Math.Max(1, interval))).ConfigureAwait(false);
                }
            });
            _log.Info("后台巡检已启动");
        }

        private void OnItemUpdated(object sender, ItemChangeEventArgs e)
        {
            try
            {
                var movie = e.Item as MediaBrowser.Controller.Entities.Movies.Movie;
                if (movie != null)
                {
                    OnMovieUpdated(movie);
                    return;
                }

                var person = e.Item as Person;
                if (person == null) return;

                // 资料变了，网页上「缺什么」的统计要重算
                AdminPage.MarkMissingStale();

                if (IgnoreList.Contains(person.Name)) return;

                // Emby 保存图片/元数据时会把 DateLastRefreshed 清空，条目于是被判成「待刷新」，
                // 每次打开演员页都要重跑所有刮削源（2-5 秒）。这里发现被清空就补回来。
                if (person.DateLastRefreshed.Year < 2000)
                {
                    // Emby 自己写完库之后还会再写一次，把时间戳又清掉，所以延后几秒补
                    var fixId = person.InternalId;
                    Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                            var p = _library.GetItemById(fixId) as Person;
                            if (p == null) return;
                            Enricher.StampAndSave(_library, p);
                            _log.Info("已补回刷新时间戳: {0} -> {1}", p.Name, p.DateLastRefreshed.ToString("HH:mm:ss"));
                        }
                        catch (Exception ex)
                        {
                            _log.Warn("补时间戳失败: " + ex.Message);
                        }
                    });
                    return;
                }

                if (Enricher.IsSelfWrite(person.InternalId)) return;

                // 对照表里点名的演员，即使已经补完也要处理（要改名/合并）
                var hasMapping = NameMap.Lookup(NameMap.Load(), person.Name) != null;
                if (!hasMapping && Enricher.IsComplete(person)) return;

                var cfg = Settings.Load();
                if (cfg == null) return;

                var id = person.InternalId;
                Task.Run(async () =>
                {
                    // 等 Emby 自己的刮削写完（识别/刷新可能连写多次），再补一次；稍后再复核一次防止被覆盖
                    await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                    if (!await _gate.WaitAsync(TimeSpan.FromMinutes(10)).ConfigureAwait(false)) return;
                    try
                    {
                        var enricher = new Enricher(_library, _providers, _dirs, _logs, _repo);
                        var p2 = _library.GetItemById(id) as Person;
                        if (p2 != null && (hasMapping || !Enricher.IsComplete(p2)))
                        {
                            await enricher.EnrichOneAsync(p2, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Warn("演员刷新后补资料失败: " + ex.Message);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                });
            }
            catch (Exception ex)
            {
                _log.Warn("ItemUpdated 处理异常: " + ex.Message);
            }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTime> MovieSeen =
            new System.Collections.Concurrent.ConcurrentDictionary<long, DateTime>();

        /// <summary>影片刮削完成（TPDB 写库）后，把它身上还没补中文资料的演员补一遍。</summary>
        private void OnMovieUpdated(Movie movie)
        {
            var cfg = Settings.Load();
            if (cfg == null || !cfg.AutoOnNewItems) return;

            long libId;
            if (!long.TryParse(cfg.LibraryId, out libId)) return;
            var lib = _library.GetItemById(libId);
            if (lib == null) return;

            if (!IsInLibrary(movie, libId)) return;

            var id = movie.InternalId;
            if (MovieSeen.TryGetValue(id, out var at) && (DateTime.UtcNow - at).TotalMinutes < 3) return;

            MovieSeen[id] = DateTime.UtcNow;

            Task.Run(async () =>
            {
                try
                {
                    // 等 TPDB/其它刮削把演员写完
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(30, cfg.AutoDelaySeconds))).ConfigureAwait(false);
                    if (!await _gate.WaitAsync(TimeSpan.FromMinutes(30)).ConfigureAwait(false)) return;
                    try
                    {
                        var enricher = new Enricher(_library, _providers, _dirs, _logs, _repo);
                        var stats = await enricher.RunAsync(id, null, CancellationToken.None).ConfigureAwait(false);
                        PersonStripper.RemoveIgnoredFromMovie(_library, id, _log);
                        _log.Info("影片刮完后补演员: 影片 {0}，处理 {1} 位，更新 {2}，改名 {3}", movie.Name, stats.People, stats.Updated, stats.Renamed);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                catch (Exception ex)
                {
                    _log.Warn("影片刮完后补演员失败: " + ex.Message);
                }
            });
        }

        private void OnItemAdded(object sender, ItemChangeEventArgs e)
        {
            try
            {
                var cfg = Settings.Load();
                if (cfg == null || !cfg.AutoOnNewItems) return;
                var added = e.Item as Movie;
                if (added == null) return;

                long libId;
                if (!long.TryParse(cfg.LibraryId, out libId)) return;
                var lib = _library.GetItemById(libId);
                if (lib == null) return;
                if (!IsInLibrary(added, libId)) return;

                var id = e.Item.InternalId;
                var delay = Math.Max(10, cfg.AutoDelaySeconds);
                _log.Info("新片入库，{0} 秒后补演员: {1}", delay, e.Item.Name);

                Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(delay)).ConfigureAwait(false);
                    if (!await _gate.WaitAsync(TimeSpan.FromMinutes(30)).ConfigureAwait(false)) return;
                    try
                    {
                        var enricher = new Enricher(_library, _providers, _dirs, _logs, _repo);
                        await enricher.RunAsync(id, null, CancellationToken.None).ConfigureAwait(false);
                        PersonStripper.RemoveIgnoredFromMovie(_library, id, _log);
                    }
                    catch (Exception ex)
                    {
                        _log.Warn("自动补演员失败: " + ex.Message);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                });
            }
            catch (Exception ex)
            {
                _log.Warn("ItemAdded 处理异常: " + ex.Message);
            }
        }

        /// <summary>媒体库条目是虚拟目录，没有 Path，只能看影片的祖先里有没有这个库。</summary>
        private bool IsInLibrary(BaseItem item, long libId)
        {
            if (item == null) return false;
            try
            {
                var folders = _library.GetCollectionFolders(item);
                if (folders != null)
                {
                    foreach (var f in folders)
                    {
                        if (f != null && f.InternalId == libId) return true;
                    }
                }
            }
            catch (Exception)
            {
            }

            try
            {
                var lib = _library.GetItemById(libId);
                var root = lib == null ? string.Empty : (lib.Path ?? string.Empty);
                var path = item.Path ?? string.Empty;
                if (root.Length > 0 && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (Exception)
            {
            }

            return false;
        }

        public void Dispose()
        {
            _library.ItemAdded -= OnItemAdded;
            _library.ItemUpdated -= OnItemUpdated;
            ImageProxy.Stop();
            AdminPage.Stop();
        }
    }
}
