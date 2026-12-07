using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// 人脸检测服务的客户端。服务单独部署（默认 127.0.0.1:8790），插件里不带模型。
    /// 拿不到结果时返回 null，调用方回退到固定规则裁剪。
    /// </summary>
    public static class FaceDetector
    {
        public const string DefaultUrl = "http://127.0.0.1:8790";

        /// <summary>
        /// 送检测前把长边压到这个上限以内。原尺寸的竖图（例如 1920 高）交给 YuNet 会被手、
        /// 手肘之类的区域骗出假框，压到 1000 左右稳定命中真脸，检测到的坐标再按比例映射回原图。
        /// </summary>
        private const int DetectMaxEdge = 1000;

        /// <summary>
        /// 低于这个分数就当作没检测到、回退固定规则。原尺寸上的假框分数普遍只有 0.6–0.75，
        /// 正常命中的真脸在 0.9 以上，所以 0.85 不会误伤。
        /// </summary>
        public const double MinScore = 0.85;

        /// <summary>最近一次没拿到人脸的原因，写日志用（分数过低 / 服务无响应 / 图片解不开）。</summary>
        public static string LastReason;

        /// <summary>本进程因为「分数太低」丢掉检测结果的次数，用来算回退比例。</summary>
        public static int LowScoreCount;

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

        /// <summary>检测最大那张脸；返回 (x, y, w, h)（原图坐标）或 null。</summary>
        public static double[] Detect(byte[] image, string serviceUrl)
        {
            LastReason = null;
            if (image == null || image.Length == 0 || string.IsNullOrWhiteSpace(serviceUrl)) return null;

            int origW, origH, sendW, sendH;
            byte[] payload;
            if (!Prepare(image, out payload, out origW, out origH, out sendW, out sendH))
            {
                LastReason = "图片解不开，没法送人脸检测";
                return null;
            }

            try
            {
                using (var content = new ByteArrayContent(payload))
                {
                    content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
                    using (var resp = Http.PostAsync(serviceUrl.TrimEnd('/') + "/detect", content).GetAwaiter().GetResult())
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            LastReason = "人脸检测服务返回 HTTP " + (int)resp.StatusCode;
                            return null;
                        }

                        var json = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (string.IsNullOrWhiteSpace(json))
                        {
                            LastReason = "人脸检测服务没返回内容";
                            return null;
                        }

                        var hasFace = json.IndexOf("\"found\":true", StringComparison.Ordinal) >= 0
                                      || json.IndexOf("\"found\": true", StringComparison.Ordinal) >= 0;
                        if (!hasFace)
                        {
                            LastReason = "这张图没检测到人脸";
                            return null;
                        }

                        var x = Num(json, "x");
                        var y = Num(json, "y");
                        var w = Num(json, "w");
                        var h = Num(json, "h");
                        if (double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(w) || double.IsNaN(h) || w <= 0 || h <= 0)
                        {
                            LastReason = "人脸检测返回的坐标不完整";
                            return null;
                        }

                        var score = Num(json, "score");
                        if (!double.IsNaN(score) && score < MinScore)
                        {
                            // 分数太低多半是把手/手臂当成脸了，宁可回退固定规则，至少保住头
                            System.Threading.Interlocked.Increment(ref LowScoreCount);
                            LastReason = string.Format("人脸检测分数过低（{0:F2} < {1:F2}）", score, MinScore);
                            return null;
                        }

                        // 服务报的是它实际解码出来的尺寸；用它把坐标映射回原图
                        var dw = Num(json, "image_w");
                        var dh = Num(json, "image_h");
                        var sx = dw > 0 ? origW / dw : (double)origW / Math.Max(1, sendW);
                        var sy = dh > 0 ? origH / dh : (double)origH / Math.Max(1, sendH);

                        return new[] { x * sx, y * sy, w * sx, h * sy };
                    }
                }
            }
            catch (Exception e)
            {
                LastReason = "人脸检测服务无响应（" + e.GetType().Name + "）";
                return null;
            }
        }

        /// <summary>
        /// 把图压到长边 ≤ DetectMaxEdge 再送检测；同时给出原图和送检图的尺寸，用来回映射坐标。
        /// </summary>
        private static bool Prepare(byte[] source, out byte[] payload, out int origW, out int origH, out int sendW, out int sendH)
        {
            payload = source;
            origW = origH = sendW = sendH = 0;

            try
            {
                using (var img = Image.Load<Rgba32>(source))
                {
                    origW = sendW = img.Width;
                    origH = sendH = img.Height;

                    var longEdge = Math.Max(img.Width, img.Height);
                    if (longEdge <= DetectMaxEdge) return true;

                    var scale = (double)DetectMaxEdge / longEdge;
                    sendW = Math.Max(1, (int)Math.Round(img.Width * scale));
                    sendH = Math.Max(1, (int)Math.Round(img.Height * scale));

                    var targetW = sendW;
                    var targetH = sendH;
                    img.Mutate(ctx => ctx.Resize(targetW, targetH));
                    using (var ms = new MemoryStream())
                    {
                        img.SaveAsJpeg(ms, new JpegEncoder { Quality = 88 });
                        payload = ms.ToArray();
                    }

                    return true;
                }
            }
            catch (Exception)
            {
                return false;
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
