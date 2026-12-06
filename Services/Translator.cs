using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BabepediaEnricher.Services
{
    public static class Translator
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };

        public static async Task<string[]> TranslateLinesAsync(IList<string> lines, PluginConfiguration cfg, CancellationToken ct)
        {
            if (lines == null || lines.Count == 0) return null;

            var payload = "以下 " + lines.Count + " 条英文片段，逐行翻译成简体中文（国家、城市等地名翻成中文；人名、片商名、网站名保留英文）。只输出 " + lines.Count
                          + " 行译文，每行对应一条，顺序不变，不要编号、不要空行、不要解释：\n" + string.Join("\n", lines);

            // 整批偶尔会少一行/多一行或多出说明，重试几次
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var raw = await TranslateRawAsync(payload, "你是翻译助手，逐行翻译，只输出译文。地名翻成中文，人名、片商名、网站名保留英文。", cfg, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    var parts = raw.Split('\n').Select(x => x.Trim())
                        .Where(x => x.Length > 0
                                    && x.IndexOf("请提供", StringComparison.Ordinal) < 0
                                    && x.IndexOf("需要翻译", StringComparison.Ordinal) < 0)
                        .ToArray();
                    if (parts.Length == lines.Count) return parts;
                }
            }

            Dbg("整批翻译失败，改为逐条：{0} 条", lines.Count);

            // 整批对不齐就逐条翻，失败的保留英文
            var result = new string[lines.Count];
            var ok = 0;
            for (var i = 0; i < lines.Count; i++)
            {
                var one = await TranslateAsync(lines[i], cfg, ct).ConfigureAwait(false);
                result[i] = string.IsNullOrWhiteSpace(one) ? lines[i] : one.Trim();
                if (!string.IsNullOrWhiteSpace(one)) ok++;
            }

            return ok > 0 ? result : null;
        }

        private static void Dbg(string format, params object[] args)
        {
            try
            {
                if (Plugin.Instance == null || !Plugin.Instance.Configuration.DebugLog) return;
                var text = args == null || args.Length == 0 ? format : string.Format(format, args);
                System.IO.File.AppendAllText("/var/lib/emby/plugins/configurations/babepedia-debug.log",
                    DateTime.Now.ToString("HH:mm:ss") + " [translate] " + text + System.Environment.NewLine);
            }
            catch (Exception)
            {
            }
        }

        private static async Task<string> TranslateRawAsync(string text, string system, PluginConfiguration cfg, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(cfg.OpenAIApiKey)) return string.Empty;
            var baseUrl = (string.IsNullOrWhiteSpace(cfg.OpenAIBaseUrl) ? "https://api.openai.com/v1" : cfg.OpenAIBaseUrl).TrimEnd('/');
            var model = string.IsNullOrWhiteSpace(cfg.OpenAIModel) ? "gpt-4o-mini" : cfg.OpenAIModel;

            var payload = new StringBuilder();
            payload.Append("{\"model\":\"").Append(MiniJson.Escape(model)).Append("\",\"temperature\":0,");
            payload.Append("\"messages\":[{\"role\":\"system\",\"content\":\"").Append(MiniJson.Escape(system)).Append("\"},");
            payload.Append("{\"role\":\"user\",\"content\":\"").Append(MiniJson.Escape(text)).Append("\"}]}");

            using (var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions"))
            {
                req.Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json");
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + cfg.OpenAIApiKey);
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) return string.Empty;
                    return (MiniJson.GetString(body, "content") ?? string.Empty).Trim();
                }
            }
        }

        public static async Task<string> TranslateAsync(string text, PluginConfiguration cfg, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            if (string.IsNullOrWhiteSpace(cfg.OpenAIApiKey)) return string.Empty;

            for (var attempt = 0; attempt < 2; attempt++)
            {
                var one = await TranslateOnceAsync(text, cfg, ct).ConfigureAwait(false);
                if (IsUsable(one, text)) return one;
                await Task.Delay(600, ct).ConfigureAwait(false);
            }

            return string.Empty;
        }

        private static bool IsUsable(string result, string source)
        {
            if (string.IsNullOrWhiteSpace(result)) return false;
            var r = result.Trim();
            if (r.IndexOf("请提供", StringComparison.Ordinal) >= 0) return false;
            if (r.IndexOf("无法翻译", StringComparison.Ordinal) >= 0) return false;
            if (r.IndexOf("需要翻译", StringComparison.Ordinal) >= 0) return false;
            if (r.Length > Math.Max(30, source.Length * 5)) return false;
            return true;
        }

        private static async Task<string> TranslateOnceAsync(string text, PluginConfiguration cfg, CancellationToken ct)
        {
            var baseUrl = (string.IsNullOrWhiteSpace(cfg.OpenAIBaseUrl) ? "https://api.openai.com/v1" : cfg.OpenAIBaseUrl).TrimEnd('/');
            var model = string.IsNullOrWhiteSpace(cfg.OpenAIModel) ? "gpt-4o-mini" : cfg.OpenAIModel;
            var userText = text.Length > 1200 ? text.Substring(0, 1200) : text;

            var payload = new StringBuilder();
            payload.Append("{\"model\":\"").Append(MiniJson.Escape(model)).Append("\",\"temperature\":0.2,");
            payload.Append("\"messages\":[{\"role\":\"system\",\"content\":\"把英文翻译成简体中文，只输出译文。人名、片商名、网站名保留英文，不要加解释，不要加引号。\"},");
            payload.Append("{\"role\":\"user\",\"content\":\"").Append(MiniJson.Escape(userText)).Append("\"}]}");

            using (var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions"))
            {
                req.Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json");
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + cfg.OpenAIApiKey);
                using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) return string.Empty;
                    return (MiniJson.GetString(body, "content") ?? string.Empty).Trim();
                }
            }
        }
    }
}
