using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Logging;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// 头像预热队列：页面显示缩略图时，如果本地（Emby / 磁盘缓存）都没有，就把它丢进这个队列
    /// 在后台按节奏慢慢抓，抓完写进缓存。这样页面永远不用等外网，刷新几次图就齐了。
    /// </summary>
    public static class ThumbWarmer
    {
        private static readonly ConcurrentQueue<string> Queue = new ConcurrentQueue<string>();

        // 页面正在看的那些图（缩略图 404 的那张）插队先补，打开页面几秒内就能看到
        private static readonly ConcurrentQueue<string> Priority = new ConcurrentQueue<string>();
        private static readonly HashSet<string> Pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly object Gate = new object();
        private static int _running;
        private static int _done;
        private static ILogger _log;

        public static void SetLogger(ILogger log)
        {
            _log = log;
        }

        public static int DoneCount => _done;

        public static int PendingCount
        {
            get { lock (Gate) { return Pending.Count; } }
        }

        /// <summary>排队抓一张头像；重复的忽略，队列有上限，避免一次灌进来几百个。</summary>
        public static void Enqueue(string name, string picName = null, int index = 1, bool first = false)
        {
            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(picName)) return;
            if (index < 1) index = 1;
            if (index > 4) index = 4;

            var baseKey = string.IsNullOrWhiteSpace(picName) ? name.Trim() : picName.Trim();
            var key = baseKey + "#" + index;

            lock (Gate)
            {
                if (Pending.Count >= 800) return;
                if (!Pending.Add(key)) return;
            }

            var job = key + "\u0001" + (picName ?? string.Empty) + "\u0001" + (name ?? string.Empty) + "\u0001" + index;
            if (first) Priority.Enqueue(job);
            else Queue.Enqueue(job);
            EnsureWorker();
        }

        /// <summary>
        /// 预热一张「只有 slug」的头像：先按资料页拿到官网写法，再抓图；
        /// 直接把 slug 拼进 /pics/&lt;slug&gt;.jpg 是不对的（页面写法常带空格，例如 Hot_404_Found → Hot 404 Found）。
        /// </summary>
        private static byte[] WarmBySlug(string slug, int index, out string official)
        {
            official = slug;
            if (index < 1) index = 1;

            byte[] bytes = null;
            try
            {
                var profile = BabepediaClient.FetchSlugAsync(slug, CancellationToken.None).GetAwaiter().GetResult();
                if (profile != null)
                {
                    if (!string.IsNullOrWhiteSpace(profile.Name)) official = profile.Name;
                    bytes = BabepediaClient.FetchShotAsync(profile, index, CancellationToken.None).GetAwaiter().GetResult();
                }
            }
            catch (Exception)
            {
                bytes = null;
            }

            if (bytes == null)
            {
                // 资料页打不开时兜底：按 slug 和「空格写法」各试一次
                try
                {
                    bytes = ShotCache.GetPic(slug, index);
                    if (bytes == null)
                    {
                        var spaced = slug.Replace('_', ' ').Trim();
                        if (!string.IsNullOrEmpty(spaced) && !string.Equals(spaced, slug, StringComparison.Ordinal))
                        {
                            bytes = ShotCache.GetPic(spaced, index);
                        }
                    }
                }
                catch (Exception)
                {
                    bytes = null;
                }
            }

            if (bytes != null && bytes.Length > 0)
            {
                // 两种写法都存一份：以后按 slug 或按官网写法查都能命中
                ShotCache.SavePic(slug, index, bytes);
                if (!string.IsNullOrWhiteSpace(official) && !string.Equals(official, slug, StringComparison.Ordinal))
                {
                    ShotCache.SavePic(official, index, bytes);
                }
            }

            return bytes;
        }

        private static void EnsureWorker()
        {
            if (Interlocked.Exchange(ref _running, 1) == 1) return;

            Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        string job;
                        if (!Priority.TryDequeue(out job) && !Queue.TryDequeue(out job))
                        {
                            await Task.Delay(1500).ConfigureAwait(false);
                            if (Queue.IsEmpty && Priority.IsEmpty)
                            {
                                break;
                            }

                            continue;
                        }

                        var parts = (job ?? string.Empty).Split('\u0001');
                        var key = parts.Length > 0 ? parts[0] : job;
                        var picName = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null;
                        var personName = parts.Length > 2 ? parts[2] : key;
                        var index = 1;
                        if (parts.Length > 3) int.TryParse(parts[3], out index);
                        if (index < 1) index = 1;

                        try
                        {
                            string official;
                            var bytes = picName != null
                                ? WarmBySlug(picName, index, out official)
                                : ShotCache.Get(personName, index, out official);
                            if (bytes != null)
                            {
                                _done++;
                                if (_log != null && _done % 20 == 0)
                                {
                                    _log.Info("头像缓存预热: 已补 {0} 张", _done);
                                }
                            }
                        }
                        catch (Exception)
                        {
                        }
                        finally
                        {
                            lock (Gate) { Pending.Remove(key); }
                        }

                        // 插队的（刚加进对照表 / 页面正在看的）稍快一点补，普通队列慢慢来，别把 babepedia 惹毛
                        await Task.Delay(Priority.IsEmpty ? 700 : 250).ConfigureAwait(false);
                    }
                }
                catch (Exception)
                {
                }
                finally
                {
                    Interlocked.Exchange(ref _running, 0);
                    if (!Queue.IsEmpty || !Priority.IsEmpty) EnsureWorker();
                }
            });
        }
    }
}
