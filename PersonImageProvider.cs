using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BabepediaEnricher.Models;
using BabepediaEnricher.Services;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;

namespace BabepediaEnricher
{
    /// <summary>
    /// 让演员条目的「编辑图片 → 远程图片」里出现 babepedia 页面顶部那四张图，用户自己挑一张。
    /// Emby 的本地头像只支持一张，所以四选一必须走远程图片这个入口。
    /// </summary>
    public class PersonImageProvider : IRemoteImageProvider, IHasOrder
    {
        public string Name => "Babepedia";

        public int Order => 0;

        public bool Supports(BaseItem item)
        {
            return item is Person;
        }

        public IEnumerable<ImageType> GetSupportedImages(BaseItem item)
        {
            return new[] { ImageType.Primary };
        }

        public async Task<IEnumerable<RemoteImageInfo>> GetImages(BaseItem item, MediaBrowser.Model.Configuration.LibraryOptions options, CancellationToken cancellationToken)
        {
            var list = new List<RemoteImageInfo>();
            var person = item as Person;
            if (person == null || string.IsNullOrWhiteSpace(person.Name)) return list;

            var cfg = Settings.Load();
            if (!cfg.EnableProvider) return list;

            var target = NameMap.Lookup(NameMap.Load(), person.Name);
            string chosenSlug = null;
            if (person.ProviderIds != null) person.ProviderIds.TryGetValue("Babepedia", out chosenSlug);

            BabeProfile profile;
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(20));
                    if (!string.IsNullOrWhiteSpace(chosenSlug))
                    {
                        // 手动识别过、条目里已经记着资料页：直接按它取图
                        profile = await BabepediaClient.FetchSlugAsync(chosenSlug, cts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        profile = target != null
                            ? await BabepediaClient.FetchByTargetAsync(target, cts.Token).ConfigureAwait(false)
                            : await BabepediaClient.FetchAsync(person.Name, cts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception)
            {
                return list;
            }

            if (profile == null) return list;

            // 走 Emby 自己的 8096 端口：手机端会把 127.0.0.1 改写成服务器地址，换成别的端口就连不上了
            // 给客户端显示的地址必须是客户端能访问、且和 Emby 页面同协议（https 页面里塞 http 图会被拦）
            var baseUrl = !string.IsNullOrWhiteSpace(cfg.PublicBaseUrl)
                ? cfg.PublicBaseUrl.TrimEnd('/')
                : (string.IsNullOrWhiteSpace(cfg.EmbyBaseUrl) ? "http://127.0.0.1:8096" : cfg.EmbyBaseUrl.TrimEnd('/'));
            var key = string.IsNullOrWhiteSpace(cfg.EmbyApiKey) ? string.Empty : "?api_key=" + Uri.EscapeDataString(cfg.EmbyApiKey);
            for (var i = 1; i <= 4; i++)
            {
                var local = baseUrl + "/emby/Babepedia/Images/" + Uri.EscapeDataString(profile.Name.Trim()) + "/" + i + key;
                list.Add(new RemoteImageInfo
                {
                    ProviderName = Name,
                    Url = local,
                    ThumbnailUrl = local,
                    Type = ImageType.Primary,
                });
            }

            return list;
        }

        public async Task<HttpResponseInfo> GetImageResponse(string url, CancellationToken cancellationToken)
        {
            // Emby 服务端自己下载时，把对外域名换成本机地址，避免走公网/绕行一圈
            var local = Localize(url);
            var bytes = await BabepediaClient.FetchImageAsync(local, cancellationToken).ConfigureAwait(false);

            // 用户在「远程图片」里挑中的那一张，落盘前也按同一套规则裁成方形
            bytes = SquareCrop.Apply(bytes, Settings.Load());

            var stream = new MemoryStream(bytes ?? new byte[0]);
            return new HttpResponseInfo
            {
                Content = stream,
                ContentType = "image/jpeg",
            };
        }

        /// <summary>把 https://域名/emby/Babepedia/Images/... 换成本机 http://127.0.0.1:8096/emby/Babepedia/Images/...</summary>
        private static string Localize(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return url;

            const string marker = "/emby/Babepedia/Images/";
            var index = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return url;

            var cfg = Settings.Load();
            var localBase = string.IsNullOrWhiteSpace(cfg.EmbyBaseUrl) ? "http://127.0.0.1:8096" : cfg.EmbyBaseUrl.TrimEnd('/');
            return localBase + url.Substring(index);
        }
    }
}
