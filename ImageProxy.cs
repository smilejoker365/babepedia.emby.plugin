using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BabepediaEnricher.Services;
using MediaBrowser.Model.Logging;

namespace BabepediaEnricher
{
    /// <summary>
    /// 独立的本地图片代理：babepedia 会拒绝没有浏览器 UA 的请求，
    /// 而 Emby 下远程图时正是这种 UA。走这个监听端口就不会被 403，
    /// 也不用把 api_key 放进 URL 查询串（客户端拼接时容易出问题）。
    /// </summary>
    public static class ImageProxy
    {
        public const int Port = 18999;
        private static string CacheDir => Paths.Cache("babepedia-images");
        private static string TokenPath => Paths.Config("babepedia-img-token.txt");

        private static HttpListener _listener;
        private static ILogger _log;

        public static string Token { get; private set; }

        public static void Start(ILogger log)
        {
            _log = log;
            try
            {
                Token = LoadToken();
                _listener = new HttpListener();
                _listener.Prefixes.Add("http://127.0.0.1:" + Port + "/");
                _listener.Start();

                Task.Run(async () =>
                {
                    while (true)
                    {
                        HttpListenerContext ctx;
                        try
                        {
                            ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                        }
                        catch (Exception)
                        {
                            return;
                        }

                        var captured = ctx;
                        Task.Run(() => Handle(captured));
                    }
                });

                if (_log != null) _log.Info("图片代理已启动: http://127.0.0.1:" + Port);
            }
            catch (Exception e)
            {
                if (_log != null) _log.Warn("图片代理启动失败: " + e.Message);
            }
        }

        public static void Stop()
        {
            try
            {
                if (_listener != null) _listener.Stop();
            }
            catch (Exception)
            {
            }
        }

        public static string Url(string name, int index)
        {
            return "http://127.0.0.1:" + Port + "/i/" + Token + "/" + Uri.EscapeDataString(name ?? string.Empty) + "/" + index;
        }

        private static void Handle(HttpListenerContext ctx)
        {
            try
            {
                var path = ctx.Request.Url.AbsolutePath.Trim('/');
                var parts = path.Split('/');
                if (parts.Length != 4 || parts[0] != "i" || parts[1] != Token || string.IsNullOrEmpty(parts[2]))
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    return;
                }

                var name = Uri.UnescapeDataString(parts[2]);
                int index;
                if (!int.TryParse(parts[3], out index) || index < 1) index = 1;

                var file = Path.Combine(CacheDir, Safe(name) + "-" + index + ".jpg");
                if (!File.Exists(file) || new FileInfo(file).Length < 2048)
                {
                    var suffix = index == 1 ? string.Empty : index.ToString();
                    var url = "https://www.babepedia.com/pics/" + Uri.EscapeDataString(name) + suffix + ".jpg";
                    var bytes = Services.BabepediaClient.FetchImageAsync(url, CancellationToken.None).GetAwaiter().GetResult();
                    if (bytes == null || bytes.Length == 0)
                    {
                        ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
                        return;
                    }

                    Directory.CreateDirectory(CacheDir);
                    File.WriteAllBytes(file, bytes);
                }

                var data = File.ReadAllBytes(file);
                ctx.Response.ContentType = "image/jpeg";
                ctx.Response.ContentLength64 = data.Length;
                ctx.Response.OutputStream.Write(data, 0, data.Length);
                ctx.Response.Close();
            }
            catch (Exception)
            {
                try
                {
                    ctx.Response.StatusCode = 500;
                    ctx.Response.Close();
                }
                catch (Exception)
                {
                }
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

        private static string LoadToken()
        {
            try
            {
                if (File.Exists(TokenPath))
                {
                    var t = File.ReadAllText(TokenPath).Trim();
                    if (t.Length >= 8) return t;
                }
            }
            catch (Exception)
            {
            }

            var token = Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(TokenPath, token, Encoding.ASCII);
            }
            catch (Exception)
            {
            }

            return token;
        }
    }
}
