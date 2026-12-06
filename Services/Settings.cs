namespace BabepediaEnricher.Services
{
    /// <summary>
    /// 设置只有一处来源：Emby「插件 → Babepedia Enricher → 设置」页面。
    /// Emby 把这份设置存成插件配置目录下的“{插件名}.json”，保存后立即生效。
    /// </summary>
    public static class Settings
    {
        public static PluginConfiguration Load()
        {
            return Plugin.Instance?.Configuration ?? new PluginConfiguration();
        }
    }
}
