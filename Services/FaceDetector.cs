using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// 人脸检测服务的客户端。服务单独部署（默认 127.0.0.1:8790），插件里不带模型。
    /// 拿不到结果时返回 null，调用方回退到固定规则裁剪。
    /// </summary>
    public static class FaceDetector
    {
        public const string DefaultUrl = "http://127.0.0.1:8790";

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };

        private static string _cachedUrl;
        private static DateTime _cachedAt = DateTime.MinValue;
        private static readonly object CacheGate = new object();

        /// <summary>
        /// 返回可用的检测服务地址；配置为空时探测本机默认端口，探测不到返回 null。
        /// 探测结果缓存 30 秒：容器重启后最多半分钟内自动恢复，不需要重启 Emby。
        /// </summary>
        public static string Resolve(string configuredUrl)
        {
            if (!string.IsNullOrWhiteSpace(configuredUrl)) return configuredUrl.Trim().TrimEnd('/');

            lock (CacheGate)
            {
                if ((DateTime.UtcNow - _cachedAt).TotalSeconds < 30) return _cachedUrl;
            }

            string found = null;
            try
            {
                using (var resp = Http.GetAsync(DefaultUrl + "/health").GetAwaiter().GetResult())
                {
                    if (resp.IsSuccessStatusCode) found = DefaultUrl;
                }
            }
            catch (Exception)
            {
                found = null;
            }

            lock (CacheGate)
            {
                _cachedUrl = found;
                _cachedAt = DateTime.UtcNow;
            }

            return found;
        }

        /// <summary>检测最大那张脸；返回 (x, y, w, h) 或 null。</summary>
        public static double[] Detect(byte[] image, string serviceUrl)
        {
            if (image == null || image.Length == 0 || string.IsNullOrWhiteSpace(serviceUrl)) return null;

            try
            {
                using (var content = new ByteArrayContent(image))
                {
                    content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                    using (var resp = Http.PostAsync(serviceUrl.TrimEnd('/') + "/detect", content).GetAwaiter().GetResult())
                    {
                        if (!resp.IsSuccessStatusCode) return null;
                        var json = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (string.IsNullOrWhiteSpace(json)) return null;
                        var hasFace = json.IndexOf("\"found\":true", StringComparison.Ordinal) >= 0
                                      || json.IndexOf("\"found\": true", StringComparison.Ordinal) >= 0;
                        if (!hasFace) return null;

                        var x = Num(json, "x");
                        var y = Num(json, "y");
                        var w = Num(json, "w");
                        var h = Num(json, "h");
                        if (double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(w) || double.IsNaN(h) || w <= 0 || h <= 0)
                        {
                            return null;
                        }

                        return new[] { x, y, w, h };
                    }
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static double Num(string json, string key)
        {
            var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(-?[0-9.]+)");
            double v;
            return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out v) ? v : double.NaN;
        }
    }
}
