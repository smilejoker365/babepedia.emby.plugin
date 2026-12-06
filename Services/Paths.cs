using System.IO;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// 插件用到的文件位置，全部按 Emby 自己的安装/配置目录推导，
    /// 不写死任何机器路径，换系统、换安装目录都能用。
    /// </summary>
    public static class Paths
    {
        private const string FallbackConfigDir = "/var/lib/emby/plugins/configurations";
        private const string FallbackCacheDir = "/var/lib/emby/cache";

        /// <summary>Emby 插件配置目录</summary>
        public static string ConfigDir
        {
            get
            {
                var p = Plugin.ConfigPath;
                return string.IsNullOrWhiteSpace(p) ? FallbackConfigDir : p;
            }
        }

        /// <summary>Emby 缓存目录</summary>
        public static string CacheRoot
        {
            get
            {
                var p = Plugin.CachePath;
                return string.IsNullOrWhiteSpace(p) ? FallbackCacheDir : p;
            }
        }

        public static string Config(string fileName)
        {
            return Path.Combine(ConfigDir, fileName);
        }

        public static string Cache(string folderName)
        {
            return Path.Combine(CacheRoot, folderName);
        }
    }
}
