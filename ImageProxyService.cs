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
        private const string CacheDir = "/var/lib/emby/cache/babepedia-images";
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

                // 名字大小写可能和官网不一致（Emby 里是 "Hazel moore"、官网是 "Hazel Moore"），先解析成官网写法
                var profile = BabepediaClient.FetchAsync(name, CancellationToken.None).GetAwaiter().GetResult();
                if (profile != null && !string.IsNullOrWhiteSpace(profile.Name)) name = profile.Name;
                if (_log != null) _log.Info("取图 {0} #{1}", name, idx);
                var file = Path.Combine(CacheDir, Safe(name) + "-" + idx + ".jpg");

                if (!File.Exists(file) || new FileInfo(file).Length < 2048)
                {
                    var suffix = idx == 1 ? string.Empty : idx.ToString();
                    var url = "https://www.babepedia.com/pics/" + Uri.EscapeDataString(name) + suffix + ".jpg";
                    var bytes = BabepediaClient.FetchImageAsync(url, CancellationToken.None).GetAwaiter().GetResult();
                    if (bytes == null || bytes.Length == 0)
                    {
                        return Task.FromResult<object>(null);
                    }

                    Directory.CreateDirectory(CacheDir);
                    File.WriteAllBytes(file, bytes);
                }

                var content = File.ReadAllBytes(file);
                var stream = new MemoryStream(content);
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

        private static string Safe(string s)
        {
            var chars = (s ?? string.Empty).ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (!char.IsLetterOrDigit(chars[i]) && chars[i] != '-' && chars[i] != '_' && chars[i] != ' ')
                {
                    chars[i] = '_';
                }
            }

            return new string(chars);
        }
    }
}
