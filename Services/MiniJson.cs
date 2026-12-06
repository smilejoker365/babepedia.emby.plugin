using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BabepediaEnricher.Services
{
    /// <summary>够用的最小 JSON 处理：扁平对象读取 + 字符串转义 + 取值。</summary>
    public static class MiniJson
    {
        public static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length + 16);
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        public static string Unescape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (c != '\\' || i + 1 >= s.Length)
                {
                    sb.Append(c);
                    continue;
                }
                i++;
                switch (s[i])
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'u':
                        if (i + 4 < s.Length)
                        {
                            int code;
                            if (int.TryParse(s.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                            {
                                sb.Append((char)code);
                                i += 4;
                            }
                        }
                        break;
                    default: sb.Append(s[i]); break;
                }
            }
            return sb.ToString();
        }

        /// <summary>取第一个 "key":"..." 的值（已反转义）。</summary>
        public static string GetString(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return null;
            var token = "\"" + key + "\"";
            int idx = json.IndexOf(token, StringComparison.Ordinal);
            if (idx < 0) return null;
            int colon = json.IndexOf(':', idx + token.Length);
            if (colon < 0) return null;
            int i = colon + 1;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            if (i >= json.Length || json[i] != '"') return null;
            i++;
            var sb = new StringBuilder();
            while (i < json.Length)
            {
                var c = json[i];
                if (c == '\\')
                {
                    sb.Append(c);
                    if (i + 1 < json.Length) sb.Append(json[i + 1]);
                    i += 2;
                    continue;
                }
                if (c == '"') break;
                sb.Append(c);
                i++;
            }
            return Unescape(sb.ToString());
        }

        /// <summary>扁平对象转字典（值一律转成字符串）。</summary>
        public static Dictionary<string, string> Flat(string json)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(json)) return d;
            int i = json.IndexOf('{');
            if (i < 0) return d;
            i++;
            while (i < json.Length)
            {
                while (i < json.Length && (char.IsWhiteSpace(json[i]) || json[i] == ',')) i++;
                if (i >= json.Length || json[i] == '}') break;
                if (json[i] != '"') { i++; continue; }
                int keyStart = ++i;
                var key = new StringBuilder();
                while (i < json.Length && json[i] != '"')
                {
                    if (json[i] == '\\') { i++; if (i < json.Length) key.Append(json[i]); i++; continue; }
                    key.Append(json[i]); i++;
                }
                i++;
                while (i < json.Length && json[i] != ':') i++;
                i++;
                while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
                if (i < json.Length && json[i] == '"')
                {
                    i++;
                    var val = new StringBuilder();
                    while (i < json.Length)
                    {
                        if (json[i] == '\\') { val.Append(json[i]); if (i + 1 < json.Length) val.Append(json[i + 1]); i += 2; continue; }
                        if (json[i] == '"') break;
                        val.Append(json[i]); i++;
                    }
                    i++;
                    d[key.ToString()] = Unescape(val.ToString());
                }
                else
                {
                    int start = i;
                    while (i < json.Length && json[i] != ',' && json[i] != '}') i++;
                    d[key.ToString()] = json.Substring(start, i - start).Trim();
                }
            }
            return d;
        }

        public static Dictionary<string, string> FlatFile(string path)
        {
            try
            {
                if (!System.IO.File.Exists(path)) return new Dictionary<string, string>();
                return Flat(System.IO.File.ReadAllText(path));
            }
            catch (Exception)
            {
                return new Dictionary<string, string>();
            }
        }
    }
}
