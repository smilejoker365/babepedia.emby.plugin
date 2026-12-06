using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BabepediaEnricher.Services;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Providers;

namespace BabepediaEnricher
{
    /// <summary>
    /// 让 Emby 的识别窗口能搜到 babepedia 条目，并返回简介。
    /// 只处理纯英文名；整体限时 20 秒，避免拖慢 Emby 的刷新流程。
    /// 有对照表的演员按对照表里的名字/网址抓。
    /// </summary>
    public class PersonProvider : IRemoteMetadataProvider<Person, PersonLookupInfo>, IHasOrder
    {
        private readonly ILogger _log;

        public PersonProvider(ILogManager logs)
        {
            _log = logs == null ? null : logs.GetLogger("BabepediaEnricher");
        }

        public string Name => "Babepedia";

        /// <summary>排最后执行，避免好不容易抓到的中文简介被 TPDB/其它源的英文覆盖。</summary>
        public int Order => -1000;

        public async Task<IEnumerable<RemoteSearchResult>> GetSearchResults(PersonLookupInfo searchInfo, CancellationToken cancellationToken)
        {
            var list = new List<RemoteSearchResult>();
            if (searchInfo == null || string.IsNullOrWhiteSpace(searchInfo.Name) || !IsLatinName(searchInfo.Name)) return list;

            var cfg = Settings.Load();
            if (!cfg.EnableProvider) return list;

            // 识别窗口里可以直接粘资料页网址：https://www.babepedia.com/babe/Hot_404_Found
            var inputSlug = UrlSlug(searchInfo.Name);
            var target = inputSlug == null ? NameMap.Lookup(NameMap.Load(), searchInfo.Name) : null;

            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(20));
                    var profile = inputSlug != null
                        ? await BabepediaClient.FetchSlugAsync(inputSlug, cts.Token).ConfigureAwait(false)
                        : (target != null
                            ? await BabepediaClient.FetchByTargetAsync(target, cts.Token).ConfigureAwait(false)
                            : await BabepediaClient.FetchAsync(searchInfo.Name, cts.Token).ConfigureAwait(false));
                    if (profile == null) return list;

                    var item = new RemoteSearchResult
                    {
                        Name = profile.Name,
                        ImageUrl = profile.PortraitUrl,
                        SearchProviderName = "Babepedia",
                    };
                    item.ProviderIds["Babepedia"] = profile.Slug;
                    list.Add(item);
                    if (_log != null) _log.Info("搜索命中 babepedia: {0} -> {1}", searchInfo.Name, profile.Slug);
                }
            }
            catch (Exception e)
            {
                if (_log != null) _log.Warn("搜索异常 " + searchInfo.Name + ": " + e.Message);
            }

            return list;
        }

        public async Task<MetadataResult<Person>> GetMetadata(PersonLookupInfo info, CancellationToken cancellationToken)
        {
            var result = new MetadataResult<Person>
            {
                HasMetadata = false,
                Item = new Person(),
            };

            if (info == null || string.IsNullOrWhiteSpace(info.Name) || !IsLatinName(info.Name)) return result;

            var cfg = Settings.Load();
            if (!cfg.EnableProvider) return result;

            // 手动识别时 Emby 会把选中条目的 ProviderIds 带进来；没带的话再看名字里是不是网址
            string chosenSlug = null;
            if (info.ProviderIds != null) info.ProviderIds.TryGetValue("Babepedia", out chosenSlug);
            var inputSlug = string.IsNullOrWhiteSpace(chosenSlug) ? UrlSlug(info.Name) : null;
            if (string.IsNullOrWhiteSpace(chosenSlug)) chosenSlug = inputSlug;
            var explicitChoice = !string.IsNullOrWhiteSpace(chosenSlug);

            var target = explicitChoice ? null : NameMap.Lookup(NameMap.Load(), info.Name);

            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(20));
                    var profile = explicitChoice
                        ? await BabepediaClient.FetchSlugAsync(chosenSlug, cts.Token).ConfigureAwait(false)
                        : (target != null
                            ? await BabepediaClient.FetchByTargetAsync(target, cts.Token).ConfigureAwait(false)
                            : await BabepediaClient.FetchAsync(info.Name, cts.Token).ConfigureAwait(false));
                    if (profile == null)
                    {
                        if (_log != null) _log.Info("provider 未命中 {0}", info.Name);
                        return result;
                    }

                    var overview = await ProfileText.BuildAsync(profile, cfg, cts.Token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(overview))
                    {
                        // 名字统一成 babepedia 官网写法（比如 Lena Anderson -> Blaire Ivory）
                        if (!string.IsNullOrWhiteSpace(profile.Name))
                        {
                            result.Item.Name = profile.Name;
                            result.Item.SortName = profile.Name;
                        }

                        result.Item.Overview = overview;
                        result.HasMetadata = true;
                        if (!string.IsNullOrWhiteSpace(profile.Slug))
                        {
                            result.Item.ProviderIds["Babepedia"] = profile.Slug;
                        }

                        // 手动识别（选了某个结果，或名字里粘的是网址）：把“演员名 -> 资料页地址”写进对照表。
                        // 名字不一致的情况（比如 404 Hotfound -> Hot_404_Found）正是这里补上的。
                        if (explicitChoice && !string.IsNullOrWhiteSpace(profile.Slug))
                        {
                            var url = PageUrl(profile.Slug);
                            var added = 0;
                            if (UrlSlug(info.Name) == null && NameMap.TryAdd(info.Name, url)) added++;
                            if (!string.IsNullOrWhiteSpace(profile.Name) && NameMap.TryAdd(profile.Name, url)) added++;
                            if (added > 0 && _log != null)
                            {
                                _log.Info("手动识别回填对照表: {0} -> {1}", info.Name, profile.Slug);
                            }
                        }

                        if (_log != null) _log.Info("provider 命中 {0} -> {1}", info.Name, profile.Slug);
                    }
                }
            }
            catch (Exception e)
            {
                if (_log != null) _log.Warn("provider 异常 " + info.Name + ": " + e.Message);
            }

            return result;
        }

        public Task<HttpResponseInfo> GetImageResponse(string url, CancellationToken cancellationToken)
            => Task.FromResult<HttpResponseInfo>(null);

        /// <summary>识别窗口里粘的网址（完整地址、/babe/xxx 都行）解析成资料页 slug；不是网址返回 null。</summary>
        private static string UrlSlug(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var t = text.Trim();
            if (t.IndexOf("babepedia.com", StringComparison.OrdinalIgnoreCase) < 0
                && !t.StartsWith("babe/", StringComparison.OrdinalIgnoreCase)
                && !t.StartsWith("/babe/", StringComparison.OrdinalIgnoreCase)
                && !t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return BabepediaClient.ExtractSlug(t);
        }

        private static string PageUrl(string slug)
        {
            return "https://www.babepedia.com/babe/" + (slug ?? string.Empty).Trim();
        }

        private static bool IsLatinName(string s)
        {
            foreach (var c in s)
            {
                if (c > 127) return false;
            }

            return s.Trim().Length > 0;
        }
    }
}
