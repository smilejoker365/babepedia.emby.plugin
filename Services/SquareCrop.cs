using System;
using System.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// 把竖版照片裁成正方形头像。babepedia 顶部那四张图基本是头肩/半身竖构图，
    /// 头部都在画面顶部附近，所以按「顶部留白 + 缩放到画面宽度的一定比例 + 水平居中」裁，
    /// 不依赖原生库，Linux/Windows/ARM 都能用。
    /// </summary>
    public static class SquareCrop
    {
        /// <summary>进程内成功裁剪次数（用于首次生效时打一行日志，便于部署后确认功能真的跑了）。</summary>
        public static int AppliedCount;

        /// <summary>最近一次裁剪失败原因；成功时清空。</summary>
        public static string LastError;

        /// <summary>计算裁剪框：边长 = min(宽,高) × zoom，水平居中，顶部留 height × topFraction。</summary>
        public static Rectangle Box(int width, int height, double zoom, double topFraction)
        {
            if (width <= 0 || height <= 0) return Rectangle.Empty;

            if (double.IsNaN(zoom) || zoom <= 0.1) zoom = 0.1;
            if (zoom > 1) zoom = 1;

            var side = (int)Math.Round(Math.Min(width, height) * zoom);
            if (side < 1) side = 1;
            if (side > width) side = width;
            if (side > height) side = height;

            if (double.IsNaN(topFraction) || topFraction < 0) topFraction = 0;
            if (topFraction > 0.4) topFraction = 0.4;

            var x = (width - side) / 2;
            var top = (int)Math.Round(height * topFraction);
            if (top > height - side) top = height - side;
            if (top < 0) top = 0;

            return new Rectangle(x, top, side, side);
        }

        /// <summary>
        /// 启动自检：现场合成一张 300×400 的竖图，走一遍「编码→解码→裁剪→缩放」，
        /// 用来确认 ImageSharp 在运行时真的能加载、能裁出正方形。返回一句可写进日志的结果，不抛异常。
        /// </summary>
        public static string SelfTest()
        {
            try
            {
                var cfg = new PluginConfiguration();
                byte[] input;
                using (var canvas = new Image<Rgba32>(300, 400))
                {
                    using (var ms = new MemoryStream())
                    {
                        canvas.SaveAsJpeg(ms, new JpegEncoder { Quality = 80 });
                        input = ms.ToArray();
                    }
                }

                var output = Apply(input, cfg);
                if (output == null || output.Length == 0) return "失败：裁剪返回空";

                using (var img = Image.Load(output))
                {
                    if (img.Width != img.Height) return string.Format("失败：输出不是正方形（{0}×{1}）", img.Width, img.Height);

                    return string.Format("OK（ImageSharp 可用，300×400 → {0}×{0}，{1} 字节）", img.Width, output.Length);
                }
            }
            catch (Exception e)
            {
                return "失败：" + e.GetType().Name + ": " + e.Message;
            }
        }

        /// <summary>把小图缩到指定边长（对照表缩略图用），失败原样返回。</summary>
        public static byte[] ResizeJpeg(byte[] source, int size)
        {
            if (source == null || source.Length == 0 || size <= 0) return source;
            try
            {
                using (var image = Image.Load<Rgba32>(source))
                {
                    if (image.Width == size && image.Height == size) return source;
                    image.Mutate(ctx => ctx.Resize(size, size));
                    using (var ms = new MemoryStream())
                    {
                        image.SaveAsJpeg(ms, new JpegEncoder { Quality = 84 });
                        return ms.ToArray();
                    }
                }
            }
            catch (Exception)
            {
                return source;
            }
        }

        /// <summary>最近一次裁剪用的方式：face / rule，便于日志确认人脸服务是否生效。</summary>
        public static string LastMode = "rule";

        /// <summary>最近一次回退固定规则的原因（只在 LastMode=rule 时有意义），写日志用。</summary>
        public static string LastRuleReason = "人脸检测服务未启用";

        /// <summary>本进程累计：用人脸裁了多少张、回退固定规则多少张，用于跑完一批后汇总。</summary>
        public static int FaceCount;
        public static int RuleCount;

        /// <summary>按设置裁成正方形并缩放，输出 JPEG；关闭、解码失败或参数异常时返回原字节。</summary>

        /// <summary>以人脸为中心算正方形框：边长约脸宽的 2.6 倍，且不小于画面的 45%。</summary>
        public static Rectangle FaceBox(int width, int height, double fx, double fy, double fw, double fh)
        {
            if (width <= 0 || height <= 0 || fw <= 0 || fh <= 0) return Rectangle.Empty;

            var minSide = Math.Min(width, height);
            var side = Math.Max(fw * 2.6, minSide * 0.45);
            side = Math.Min(side, minSide);
            if (side < 8) return Rectangle.Empty;

            var cx = fx + fw / 2.0;
            var cy = fy + fh / 2.0 - side * 0.06;

            var left = Math.Max(0, Math.Min(width - side, cx - side / 2.0));
            var top = Math.Max(0, Math.Min(height - side, cy - side / 2.0));

            return new Rectangle((int)Math.Round(left), (int)Math.Round(top), (int)Math.Round(side), (int)Math.Round(side));
        }

        /// <summary>
        /// 用五官点算正方形框：眼距定尺度（边长 = 眼距 × scale），眼睛放在画面上方 40% 处。
        /// 这样每个头像的脸大小、留白都一致，不会因为外框抖动忽大忽小。
        /// </summary>
        public static Rectangle FaceBoxAligned(int width, int height, FaceDetector.FaceHit face, double scale)
        {
            if (width <= 0 || height <= 0 || face == null || !face.HasLandmarks) return Rectangle.Empty;

            var l = face.Landmarks;
            var eyeDist = Math.Sqrt((l[2] - l[0]) * (l[2] - l[0]) + (l[3] - l[1]) * (l[3] - l[1]));
            if (eyeDist < 3) return Rectangle.Empty;

            if (double.IsNaN(scale) || scale < 2.6) scale = 4.0;
            if (scale > 6.0) scale = 6.0;

            var minSide = Math.Min(width, height);
            var side = eyeDist * scale;
            if (side > minSide) side = minSide;
            if (side < 8) return Rectangle.Empty;

            var ex = (l[0] + l[2]) / 2.0;
            var ey = (l[1] + l[3]) / 2.0;

            var left = ex - side / 2.0;
            var top = ey - side * 0.40;   // 眼睛在画面 40% 高度：上面留头发，下面留下巴和一点肩

            left = Math.Max(0, Math.Min(width - side, left));
            top = Math.Max(0, Math.Min(height - side, top));

            return new Rectangle((int)Math.Round(left), (int)Math.Round(top),
                (int)Math.Round(side), (int)Math.Round(side));
        }

        /// <summary>把框以中心为基准放大一点，自检不过时放宽取景用。</summary>
        private static Rectangle Widen(Rectangle box, int width, int height, double factor)
        {
            if (box.Width <= 0) return box;
            var side = Math.Min(Math.Min(width, height), box.Width * factor);
            var left = box.X + box.Width / 2.0 - side / 2.0;
            var top = box.Y + box.Height / 2.0 - side / 2.0;
            left = Math.Max(0, Math.Min(width - side, left));
            top = Math.Max(0, Math.Min(height - side, top));
            return new Rectangle((int)Math.Round(left), (int)Math.Round(top), (int)Math.Round(side), (int)Math.Round(side));
        }

        /// <summary>裁出来的头像自检：还能在里面稳稳找到一张脸、没贴边、没被切掉才算过关。</summary>
        private static bool CropLooksRight(byte[] cropped, string serviceUrl)
        {
            if (cropped == null || cropped.Length == 0) return false;
            var hit = FaceDetector.DetectEx(cropped, serviceUrl);
            if (hit == null) return false;
            if (hit.Score < 0.55) return false;
            if (hit.ImageWidth <= 0 || hit.ImageHeight <= 0) return false;

            var cx = (hit.X + hit.W / 2.0) / hit.ImageWidth;
            var cy = (hit.Y + hit.H / 2.0) / hit.ImageHeight;
            var fx = hit.W / (double)hit.ImageWidth;

            // 脸要在中间区域、占画面 15%–95%，否则就是裁歪了或者裁掉了
            return cx > 0.2 && cx < 0.8 && cy > 0.15 && cy < 0.8 && fx > 0.15 && fx < 0.95;
        }

        /// <summary>把原图按框裁出来、缩到目标边长、编码成 JPEG。</summary>
        private static byte[] Render(Image<Rgba32> source, Rectangle box, int size)
        {
            if (box.Width <= 0 || box.Height <= 0) return null;
            using (var work = source.Clone(x => x.Crop(box)))
            {
                if (work.Width != size || work.Height != size)
                {
                    work.Mutate(x => x.Resize(size, size));
                }

                using (var ms = new MemoryStream())
                {
                    work.SaveAsJpeg(ms, new JpegEncoder { Quality = 90 });
                    var bytes = ms.ToArray();
                    return bytes.Length <= 1024 ? null : bytes;
                }
            }
        }

        public static byte[] Apply(byte[] source, PluginConfiguration cfg)
        {
            if (source == null || source.Length == 0) return source;
            if (cfg == null || !cfg.SquareAvatar) return source;

            var zoom = cfg.AvatarCropZoom <= 0 || cfg.AvatarCropZoom > 1 ? 0.78 : cfg.AvatarCropZoom;
            var top = cfg.AvatarCropTopMargin < 0 || cfg.AvatarCropTopMargin > 0.4 ? 0.02 : cfg.AvatarCropTopMargin;
            var size = cfg.AvatarCropSize < 128 || cfg.AvatarCropSize > 1024 ? 512 : cfg.AvatarCropSize;
            var alignScale = cfg.FaceCropScale <= 0 || cfg.FaceCropScale > 6 ? 4.0 : cfg.FaceCropScale;

            try
            {
                using (var image = Image.Load<Rgba32>(source))
                {
                    // 已经是正方形就不再裁：这层可能被调用两次（图路由 + 下载回调），必须幂等
                    if (image.Width == image.Height)
                    {
                        return source;
                    }

                    // 优先用独立服务检测到的人脸，失败再回退到固定规则
                    var serviceUrl = FaceDetector.Resolve(cfg.FaceDetectorUrl);
                    FaceDetector.FaceHit face = null;
                    if (!string.IsNullOrWhiteSpace(serviceUrl))
                    {
                        face = FaceDetector.DetectEx(source, serviceUrl);
                        if (face == null)
                        {
                            // 分数过低 / 没检测到 / 服务无响应，都回退固定规则，并把真原因带进日志
                            LastRuleReason = FaceDetector.LastReason ?? ("人脸检测服务无响应（" + serviceUrl + "）");
                        }
                    }
                    else
                    {
                        LastRuleReason = "人脸检测服务未启用";
                    }

                    var box = Rectangle.Empty;
                    var usedFace = false;
                    if (face != null)
                    {
                        if (cfg.FaceAlignCrop && face.HasLandmarks)
                        {
                            box = FaceBoxAligned(image.Width, image.Height, face, alignScale);
                        }
                        if (box.Width <= 0)
                        {
                            box = FaceBox(image.Width, image.Height, face.X, face.Y, face.W, face.H);
                        }
                        usedFace = box.Width > 0;
                    }

                    byte[] outBytes = null;
                    if (usedFace)
                    {
                        outBytes = Render(image, box, size);

                        // 裁完再检一次：脸没在里面、贴边、被切了，就放宽 30% 重来；还不行回退固定规则
                        if (outBytes != null && !string.IsNullOrWhiteSpace(serviceUrl))
                        {
                            if (!CropLooksRight(outBytes, serviceUrl))
                            {
                                var wider = Widen(box, image.Width, image.Height, 1.3);
                                if (wider.Width > box.Width)
                                {
                                    box = wider;
                                    outBytes = Render(image, box, size);
                                }
                                if (outBytes == null || !CropLooksRight(outBytes, serviceUrl))
                                {
                                    LastRuleReason = "人脸裁剪自检不通过，改用固定规则";
                                    usedFace = false;
                                }
                            }
                        }
                    }

                    if (!usedFace || outBytes == null)
                    {
                        box = Box(image.Width, image.Height, zoom, top);
                        if (box.Width <= 0) return source;

                        // 比例和尺寸都没必要动的时候原样返回，省一次重编码
                        if (box.Width == image.Width && box.Height == image.Height && image.Width <= size)
                        {
                            return source;
                        }

                        outBytes = Render(image, box, size);
                        if (outBytes == null) return source;
                        LastMode = "rule";
                        RuleCount++;
                    }
                    else
                    {
                        LastMode = "face";
                        LastRuleReason = null;
                        FaceCount++;
                    }

                    System.Threading.Interlocked.Increment(ref AppliedCount);
                    LastError = null;
                    return outBytes;
                }
            }
            catch (Exception e)
            {
                // 解码/裁剪失败一律保留原图，绝不因为头像裁方失败丢了头像
                LastError = e.GetType().Name + ": " + e.Message;
                return source;
            }
        }
    }
}
