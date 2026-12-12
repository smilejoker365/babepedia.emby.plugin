using System.ComponentModel;
using Emby.Web.GenericEdit;

namespace BabepediaEnricher
{
    public class PluginConfiguration : EditableOptionsBase
    {
        public override string EditorTitle => "Babepedia Enricher";

        [DisplayName("Emby API Key")]
        [Description("Emby 控制台 → API 密钥里新建，写演员头像必须填。")]
        public string EmbyApiKey { get; set; } = string.Empty;

        [DisplayName("代理地址")]
        [Description("所有 babepedia 请求走的代理，例如自建 trawl 的 http://代理地址:8192。留空=直连。机房 IP 会被 Cloudflare 拦，通常需要代理。")]
        public string ProxyUrl { get; set; } = string.Empty;

        [DisplayName("代理超时（秒）")]
        [Description("走代理时单次请求超时。首次过 Cloudflare 挑战可能要约 15 秒，建议 120。")]
        public int ProxyTimeoutSeconds { get; set; } = 120;

        [DisplayName("Emby 本机地址")]
        [Description("插件在服务器上写头像用的本机地址，一般保持 http://127.0.0.1:8096 即可。")]
        public string EmbyBaseUrl { get; set; } = "http://127.0.0.1:8096";

        [DisplayName("公网访问地址")]
        [Description("给客户端显示头像用的 https 地址，例如 https://emby.example.com。手机用 https 域名访问 Emby 时必填，否则图片会被当成混合内容拦掉；留空则沿用本机地址。")]
        public string PublicBaseUrl { get; set; } = string.Empty;

        [DisplayName("新片自动补全")]
        [Description("新片入库后自动补演员资料。")]
        public bool AutoOnNewItems { get; set; } = true;

        [DisplayName("新片延迟（秒）")]
        [Description("入库后等多久再处理，等 Emby 先把演员列表刮出来。")]
        public int AutoDelaySeconds { get; set; } = 90;

        [DisplayName("覆盖已有信息")]
        [Description("开启=连已有头像和简介都替换；关闭=只补缺的部分。")]
        public bool OverwriteExisting { get; set; } = false;

        [DisplayName("只处理女演员")]
        [Description("关闭则男女演员都尝试匹配。")]
        public bool OnlyFemale { get; set; } = true;

        [DisplayName("后台巡检")]
        [Description("每隔一段时间自动补齐还没处理过的演员。")]
        public bool SweepEnabled { get; set; } = true;

        [DisplayName("巡检间隔（分钟）")]
        [Description("两轮巡检之间隔多久。建议 30 分钟，太快容易被 babepedia 封。")]
        public int SweepIntervalMinutes { get; set; } = 30;

        [DisplayName("每轮处理人数")]
        [Description("每轮最多处理多少个演员。对 babepedia 请求越少越安全，建议 4。")]
        public int SweepBatch { get; set; } = 4;

        [DisplayName("自动合并重名")]
        [Description("同名且指向同一个资料页的演员，巡检时自动合并成一个。")]
        public bool AutoMergeDupes { get; set; } = true;

        [DisplayName("允许手动识别调用")]
        [Description("允许在 Emby 里手动「识别 / 刷新元数据」时调用本插件补演员资料。")]
        public bool EnableProvider { get; set; } = true;

        [DisplayName("翻译简介为中文")]
        [Description("把 babepedia 的简介翻成简体中文。需要填下面的翻译接口。")]
        public bool TranslateOverview { get; set; } = true;

        [DisplayName("翻译接口地址")]
        [Description("任何 OpenAI 兼容的 /v1 地址，例如 https://api.openai.com/v1。")]
        public string OpenAIBaseUrl { get; set; } = string.Empty;

        [DisplayName("翻译接口密钥")]
        [Description("填上面接口的 API Key。")]
        public string OpenAIApiKey { get; set; } = string.Empty;

        [DisplayName("翻译模型")]
        [Description("模型名，例如 gpt-4o-mini，或你自己网关里的模型名。")]
        public string OpenAIModel { get; set; } = string.Empty;

        [DisplayName("对照表文件路径")]
        [Description("演员名到 babepedia 资料页的人工映射表。留空=用插件配置目录下的 babepedia-overrides.json（推荐留空）。")]
        public string OverridesPath { get; set; } = string.Empty;

        [DisplayName("每次运行上限")]
        [Description("单次自动运行最多处理多少个演员，0 = 不限。")]
        public int MaxPerRun { get; set; } = 0;

        [DisplayName("裁成方形头像")]
        [Description("把 babepedia 的竖版照片裁成正方形再当头像，脸更大更居中。关闭则按原图写。")]
        public bool SquareAvatar { get; set; } = true;

        [DisplayName("按五官对齐裁剪")]
        [Description("用人脸检测返回的双眼、鼻尖、嘴角来取景：眼距决定脸的大小，眼线决定上下位置。所有人头像的脸大小和留白就统一了。关闭则只按脸的外框裁。")]
        public bool FaceAlignCrop { get; set; } = true;

        [DisplayName("人脸取景倍率")]
        [Description("2.6–6.0，裁剪边长 = 眼距 × 这个数。越小脸越大（特写），越大越像半身。默认 4.0。")]
        public double FaceCropScale { get; set; } = 4.0;

        [DisplayName("自动挑最正的照片")]
        [Description("补头像、重裁时在已缓存的几张 babepedia 照片里挑分数最高、脸最大的一张。你手动点过的那张优先，不会被自动覆盖。")]
        public bool AutoPickBestPhoto { get; set; } = true;

        [DisplayName("人脸检测服务地址")]
        [Description("单独部署的人脸检测服务，例如 http://127.0.0.1:8790。留空则自动探测本机 8790；探测不到就用固定规则裁剪。")]
        public string FaceDetectorUrl { get; set; } = string.Empty;

        [DisplayName("裁剪缩放")]
        [Description("0.5–1.0。1.0 = 取满画面宽度；越小越放大脸部（0.78 为实测默认值）。")]
        public double AvatarCropZoom { get; set; } = 0.78;

        [DisplayName("裁剪顶部留白")]
        [Description("0–0.4。从画面顶部往下让出多少比例再开始裁，避免切到头发（0.02 为实测默认值）。")]
        public double AvatarCropTopMargin { get; set; } = 0.02;

        [DisplayName("头像输出边长")]
        [Description("裁好后缩放到这个像素边长，128–1024，默认 512。")]
        public int AvatarCropSize { get; set; } = 512;

        [DisplayName("只匹配不写入")]
        [Description("开启后只打印会怎么改，不真正写头像和简介，用来先看效果。")]
        public bool DryRun { get; set; } = false;

        [DisplayName("调试日志")]
        [Description("把抓取和翻译的细节写进插件配置目录下的 babepedia-debug.log。")]
        public bool DebugLog { get; set; } = false;
    }
}
