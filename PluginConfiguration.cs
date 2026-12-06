using Emby.Web.GenericEdit;

namespace BabepediaEnricher
{
    public class PluginConfiguration : EditableOptionsBase
    {
        public override string EditorTitle => "Babepedia Enricher";

        /// <summary>要处理的媒体库 item id，留空表示处理所有媒体库</summary>
        public string LibraryId { get; set; } = string.Empty;

        /// <summary>新入库影片自动补演员</summary>
        public bool AutoOnNewItems { get; set; } = true;

        /// <summary>新片入库后等多久再处理（秒），等刮削写完演员</summary>
        public int AutoDelaySeconds { get; set; } = 90;

        /// <summary>true=连已有头像和简介都覆盖；false=只补缺口</summary>
        public bool OverwriteExisting { get; set; } = false;

        /// <summary>把简介翻成中文</summary>
        public bool TranslateOverview { get; set; } = true;

        public string OpenAIBaseUrl { get; set; } = string.Empty;

        public string OpenAIApiKey { get; set; } = string.Empty;

        public string OpenAIModel { get; set; } = string.Empty;

        /// <summary>只处理女演员</summary>
        public bool OnlyFemale { get; set; } = true;

        /// <summary>人工指定对照表（演员名 -> babepedia slug），用于纠正歧义</summary>
        public string OverridesPath { get; set; } = "/var/lib/emby/plugins/configurations/babepedia-overrides.json";

        /// <summary>可选：ngi 的 config.json 绝对路径。填了会在 EmbyApiKey 为空时尝试从里面取 API Key；留空则不尝试。</summary>
        public string NgiConfigPath { get; set; } = string.Empty;

        /// <summary>Emby 本机地址（用于写头像）</summary>
        public string EmbyBaseUrl { get; set; } = "http://127.0.0.1:8096";

        /// <summary>给客户端显示图片用的地址前缀，例如 https://emby.example.com；留空则沿用 EmbyBaseUrl。手机用 https 域名访问 Emby 时必须填 https 域名，否则图片会被浏览器当混合内容拦掉。</summary>
        public string PublicBaseUrl { get; set; } = string.Empty;

        /// <summary>Emby 管理员 API Key；留空则自动从 ngi 配置读取</summary>
        public string EmbyApiKey { get; set; } = string.Empty;

        /// <summary>所有 babepedia 请求（资料页、头像、剧照）走的代理，例如自建 trawl 的 MITM 代理 http://代理地址:8192。留空则直连。</summary>
        public string ProxyUrl { get; set; } = string.Empty;

        /// <summary>走代理时单次请求超时（秒）；trawl 首次过 Cloudflare 挑战约 15 秒</summary>
        public int ProxyTimeoutSeconds { get; set; } = 120;

        /// <summary>后台巡检：每隔一段时间自动补齐未处理的演员</summary>
        public bool SweepEnabled { get; set; } = true;

        // 同名且指向同一 babepedia 资料页的重复演员，巡检时自动合并
        public bool AutoMergeDupes { get; set; } = true;

        /// <summary>巡检间隔（分钟）</summary>
        public int SweepIntervalMinutes { get; set; } = 5;

        /// <summary>每轮巡检最多处理多少人</summary>
        public int SweepBatch { get; set; } = 8;

        /// <summary>允许 Emby 手动「识别/刷新元数据」时调用本插件补演员资料</summary>
        public bool EnableProvider { get; set; } = true;

        /// <summary>只匹配不写入，用来看效果</summary>
        public bool DryRun { get; set; } = false;

        /// <summary>写调试日志（翻译失败等）</summary>
        public bool DebugLog { get; set; } = false;

        /// <summary>每次运行的处理上限，0=不限</summary>
        public int MaxPerRun { get; set; } = 0;
    }
}
