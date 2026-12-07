using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BabepediaEnricher.Services;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;

namespace BabepediaEnricher
{
    [Route("/Babepedia/Images/{Name}/{Index}", "GET")]
    [Route("/Babepedia/Images/{Name}/{Index}", "HEAD")]
    public class BabepediaImageRequest
    {
        public string Name { get; set; }

        public int Index { get; set; }
    }

    /// <summary>
    /// babepedia 会拒绝没有浏览器 UA 的请求（Emby 自己下远程图就是这种 UA），
    /// 所以图片先由插件带正常 UA 取回缓存，再通过 IHttpResultFactory 正常返回。
    /// </summary>
    public class BabepediaImageService : IService, IRequiresRequest
    {
        private static string CacheDir => Paths.Cache("babepedia-images");
        private readonly IHttpResultFactory _resultFactory;
        private readonly MediaBrowser.Model.Logging.ILogger _log;

        public BabepediaImageService(IHttpResultFactory resultFactory, MediaBrowser.Model.Logging.ILogManager logs)
        {
            _resultFactory = resultFactory;
            _log = logs == null ? null : logs.GetLogger("BabepediaEnricher");
        }

        public IRequest Request { get; set; }

        public Task<object> Get(BabepediaImageRequest request)
        {
            try
            {
                var idx = request.Index < 1 ? 1 : request.Index;
                var name = request.Name ?? string.Empty;

                string official;
                var content = ShotCache.Get(name, idx, out official);
                if (content == null || content.Length == 0)
                {
                    return Task.FromResult<object>(null);
                }

                // Emby 选「远程图片」时会直接按这个路由取图并落盘，裁剪必须在这里做，
                // 否则拿到的还是竖版原图。缓存里始终留原图，每次按当前设置裁。
                var cropped = SquareCrop.Apply(content, Settings.Load());
                if (!ReferenceEquals(cropped, content) && _log != null)
                {
                    _log.Info("远程图片已裁方: {0} #{1}", official, idx);
                }

                var stream = new MemoryStream(cropped);
                return Task.FromResult(_resultFactory.GetResult(Request, stream, "image/jpeg", null));
            }
            catch (Exception)
            {
                return Task.FromResult<object>(null);
            }
        }

        public Task<object> Head(BabepediaImageRequest request)
        {
            try
            {
                if (_log != null) _log.Info("HEAD 取图 {0} #{1}", request.Name, request.Index);
                return Task.FromResult(_resultFactory.GetResult(Request, new MemoryStream(new byte[0]), "image/jpeg", null));
            }
            catch (Exception)
            {
                return Task.FromResult<object>(null);
            }
        }

    }
}
