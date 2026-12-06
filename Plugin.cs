using System;
using System.IO;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Drawing;

namespace BabepediaEnricher
{
    public class Plugin : BasePluginSimpleUI<PluginConfiguration>, IHasThumbImage
    {
        public static Plugin Instance { get; private set; }

        /// <summary>Emby 的插件配置目录（随安装位置变化，不写死）</summary>
        public static string ConfigPath { get; private set; }

        /// <summary>Emby 的缓存目录（随安装位置变化，不写死）</summary>
        public static string CachePath { get; private set; }

        public Plugin(IApplicationHost applicationHost, IApplicationPaths applicationPaths)
            : base(applicationHost)
        {
            Instance = this;
            if (applicationPaths != null)
            {
                ConfigPath = applicationPaths.PluginConfigurationsPath;
                CachePath = applicationPaths.CachePath;
            }
        }

        public override string Name => "Babepedia Enricher";

        public override Guid Id => Guid.Parse("7a3f2c11-2f6d-4a51-9c8e-1b5f0a6d9e42");

        public PluginConfiguration Configuration => this.GetOptions();

        public ImageFormat ThumbImageFormat => ImageFormat.Png;

        public Stream GetThumbImage() => this.GetType().Assembly.GetManifestResourceStream($"{this.GetType().Namespace}.Resources.logo.png");
    }
}
