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
        public const double MinScore = 0.72;

        /// <summary>
        /// 老服务（不返回五官点）没有几何自检，假框分数 0.6–0.75，门槛仍是 0.85；
        /// 新服务会丢掉五官关系不对的框，门槛降到 0.72 少误杀真脸。
        /// </summary>
        public const double MinScoreLegacy = 0.85;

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

        /// <summary>一次检测的结果：脸框 + 5 个五官点（都在原图坐标里）。</summary>
        public sealed class FaceHit
        {
            public double X, Y, W, H, Score;
            public int ImageWidth, ImageHeight;

            /// <summary>10 个数：右眼、左眼、鼻尖、右嘴角、左嘴角，按 x,y 成对；没有五官点时是 null。</summary>
            public double[] Landmarks;

            public bool HasLandmarks
            {
                get { return Landmarks != null && Landmarks.Length >= 10; }
            }
        }

        /// <summary>检测最大那张脸；返回 (x, y, w, h)（原图坐标）或 null。</summary>
        /// <summary>只取脸框的老接口，内部走 DetectEx。</summary>
        public static double[] Detect(byte[] image, string serviceUrl)
        {
            var hit = DetectEx(image, serviceUrl);
            return hit == null ? null : new[] { hit.X, hit.Y, hit.W, hit.H, hit.Score };
        }

        /// <summary>检测最大那张脸（含五官点）；失败返回 null，原因写在 LastReason。</summary>
        public static FaceHit DetectEx(byte[] image, string serviceUrl)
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

                        var kpsRaw = Numbers(json, "landmarks");
                        var hasKps = kpsRaw != null && kpsRaw.Length >= 10;
                        var floor = hasKps ? MinScore : MinScoreLegacy;

                        var score = Num(json, "score");
                        if (!double.IsNaN(score) && score < floor)
                        {
                            // 分数太低多半是把手/手臂当成脸了，宁可回退固定规则，至少保住头
                            System.Threading.Interlocked.Increment(ref LowScoreCount);
                            LastReason = string.Format("人脸检测分数过低（{0:F2} < {1:F2}）", score, floor);
                            return null;
                        }

                        // 服务报的是它实际解码出来的尺寸；用它把坐标映射回原图
                        var dw = Num(json, "image_w");
                        var dh = Num(json, "image_h");
                        var sx = dw > 0 ? origW / dw : (double)origW / Math.Max(1, sendW);
                        var sy = dh > 0 ? origH / dh : (double)origH / Math.Max(1, sendH);

                        var hit = new FaceHit
                        {
                            X = x * sx, Y = y * sy, W = w * sx, H = h * sy,
                            Score = double.IsNaN(score) ? 1.0 : score,
                            ImageWidth = origW, ImageHeight = origH
                        };

                        if (hasKps)
                        {
                            var mapped = new double[10];
                            for (var i = 0; i < 5; i++)
                            {
                                mapped[i * 2] = kpsRaw[i * 2] * sx;
                                mapped[i * 2 + 1] = kpsRaw[i * 2 + 1] * sy;
                            }
                            hit.Landmarks = mapped;
                        }

                        return hit;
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

        /// <summary>读 JSON 里一个数字数组，例如 "landmarks":[1.0,2.0,...]；读不到返回 null。</summary>
        private static double[] Numbers(string json, string key)
        {
            try
            {
                var at = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
                if (at < 0) return null;
                var open = json.IndexOf('[', at);
                if (open < 0) return null;
                var close = json.IndexOf(']', open);
                if (close < 0) return null;
                var body = json.Substring(open + 1, close - open - 1);
                if (body.Trim().Length == 0) return null;
                var parts = body.Split(',');
                var list = new System.Collections.Generic.List<double>(parts.Length);
                foreach (var p in parts)
                {
                    double v;
                    if (!double.TryParse(p.Trim(), System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out v)) return null;
                    list.Add(v);
                }
                return list.ToArray();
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
