using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace BabepediaEnricher.Services
{
    /// <summary>
    /// 设置来源（优先级从高到低）：
    /// 1) /var/lib/emby/plugins/configurations/babepedia-enricher.json（手工覆盖，改完下次运行生效）
    /// 2) 插件设置页保存的配置
    /// 翻译 API 的 Key/地址/模型为空时自动沿用 ThePornDB 插件那份；
    /// Emby API Key 留空时自动从 ngi 的 config.json 里取。
    /// </summary>
    public static class Settings
    {
        public const string OverridePath = "/var/lib/emby/plugins/configurations/babepedia-enricher.json";
        private const string TpdbPath = "/var/lib/emby/plugins/configurations/ThePornDB.json";
        private static string NgiConfigPath
        {
            get { return Plugin.Instance?.Configuration?.NgiConfigPath ?? string.Empty; }
        }

        public static PluginConfiguration Load()
        {
            var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var file = MiniJson.FlatFile(OverridePath);

            if (file.Count > 0)
            {
                cfg.LibraryId = Pick(file, "LibraryId", cfg.LibraryId);
                cfg.AutoOnNewItems = PickBool(file, "AutoOnNewItems", cfg.AutoOnNewItems);
                cfg.AutoDelaySeconds = PickInt(file, "AutoDelaySeconds", cfg.AutoDelaySeconds);
                cfg.OverwriteExisting = PickBool(file, "OverwriteExisting", cfg.OverwriteExisting);
                cfg.TranslateOverview = PickBool(file, "TranslateOverview", cfg.TranslateOverview);
                cfg.DryRun = PickBool(file, "DryRun", cfg.DryRun);
                cfg.EnableProvider = PickBool(file, "EnableProvider", cfg.EnableProvider);
                cfg.SweepEnabled = PickBool(file, "SweepEnabled", cfg.SweepEnabled);
                cfg.SweepIntervalMinutes = PickInt(file, "SweepIntervalMinutes", cfg.SweepIntervalMinutes);
                cfg.SweepBatch = PickInt(file, "SweepBatch", cfg.SweepBatch);
                cfg.AutoMergeDupes = PickBool(file, "AutoMergeDupes", cfg.AutoMergeDupes);
                cfg.MaxPerRun = PickInt(file, "MaxPerRun", cfg.MaxPerRun);
                cfg.EmbyBaseUrl = Pick(file, "EmbyBaseUrl", cfg.EmbyBaseUrl);
                cfg.PublicBaseUrl = Pick(file, "PublicBaseUrl", cfg.PublicBaseUrl, true);
                cfg.EmbyApiKey = Pick(file, "EmbyApiKey", cfg.EmbyApiKey, true);
                cfg.NgiConfigPath = Pick(file, "NgiConfigPath", cfg.NgiConfigPath, true);
                cfg.ProxyUrl = Pick(file, "ProxyUrl", cfg.ProxyUrl, true);
                var proxyTimeout = Pick(file, "ProxyTimeoutSeconds", "0", true);
                if (int.TryParse(proxyTimeout, out var proxyTimeoutSeconds) && proxyTimeoutSeconds > 0)
                {
                    cfg.ProxyTimeoutSeconds = proxyTimeoutSeconds;
                }

                cfg.OpenAIBaseUrl = Pick(file, "OpenAIBaseUrl", cfg.OpenAIBaseUrl, true);
                cfg.OpenAIApiKey = Pick(file, "OpenAIApiKey", cfg.OpenAIApiKey, true);
                cfg.OpenAIModel = Pick(file, "OpenAIModel", cfg.OpenAIModel, true);
            }

            if (string.IsNullOrWhiteSpace(cfg.EmbyApiKey))
            {
                cfg.EmbyApiKey = FindEmbyApiKey();
            }

            if (string.IsNullOrWhiteSpace(cfg.OpenAIApiKey))
            {
                var t = MiniJson.FlatFile(TpdbPath);
                cfg.OpenAIApiKey = Pick(t, "OpenAIApiKey", string.Empty, true);
                cfg.OpenAIBaseUrl = Pick(t, "OpenAIBaseUrl", cfg.OpenAIBaseUrl, true);
                cfg.OpenAIModel = Pick(t, "OpenAIModel", cfg.OpenAIModel, true);
            }

            return cfg;
        }

        private static string FindEmbyApiKey()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(NgiConfigPath) || !File.Exists(NgiConfigPath)) return string.Empty;
                var text = File.ReadAllText(NgiConfigPath);
                var m = Regex.Match(text, "\"api_key\"\\s*:\\s*\"([0-9a-zA-Z]{16,})\"");
                if (m.Success) return m.Groups[1].Value;
            }
            catch (Exception)
            {
            }

            return string.Empty;
        }

        private static string Pick(Dictionary<string, string> d, string key, string fallback, bool allowEmpty = false)
        {
            if (!d.TryGetValue(key, out var v)) return fallback;
            if (!allowEmpty && string.IsNullOrWhiteSpace(v)) return fallback;
            if (string.IsNullOrWhiteSpace(v)) return fallback;
            return v;
        }

        private static bool PickBool(Dictionary<string, string> d, string key, bool fallback)
        {
            if (!d.TryGetValue(key, out var v)) return fallback;
            return string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static int PickInt(Dictionary<string, string> d, string key, int fallback)
        {
            if (!d.TryGetValue(key, out var v)) return fallback;
            return int.TryParse(v, out var i) ? i : fallback;
        }
    }
}
