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

            var target = NameMap.Lookup(NameMap.Load(), searchInfo.Name);

            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(20));
                    var profile = target != null
                        ? await BabepediaClient.FetchByTargetAsync(target, cts.Token).ConfigureAwait(false)
                        : await BabepediaClient.FetchAsync(searchInfo.Name, cts.Token).ConfigureAwait(false);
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

            var target = NameMap.Lookup(NameMap.Load(), info.Name);

            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(20));
                    var profile = target != null
                        ? await BabepediaClient.FetchByTargetAsync(target, cts.Token).ConfigureAwait(false)
                        : await BabepediaClient.FetchAsync(info.Name, cts.Token).ConfigureAwait(false);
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
