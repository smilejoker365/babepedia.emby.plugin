using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BabepediaEnricher.Models;

namespace BabepediaEnricher.Services
{
    /// <summary>把 Personal / Body / Performances 三块拼成中文简介（不要 About）。</summary>
    public static class ProfileText
    {
        private static readonly Dictionary<string, string> SectionTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Personal", "个人信息" },
            { "Body", "身材资料" },
            { "Performances", "演出记录" },
        };

        private static readonly Dictionary<string, string> Labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Age", "年龄" }, { "Born", "出生" }, { "Birthplace", "出生地" }, { "Birthday", "生日" },
            { "Years active", "活跃年份" }, { "Professions", "职业" }, { "Sexuality", "性取向" },
            { "Nationality", "国籍" }, { "Ethnicity", "族裔" }, { "Zodiac sign", "星座" },
            { "Hair color", "发色" }, { "Eye color", "瞳色" }, { "Height", "身高" }, { "Weight", "体重" },
            { "Measurements", "三围" }, { "Bra/cup size", "罩杯" }, { "Body type", "体型" },
            { "Tattoos", "纹身" }, { "Piercings", "穿孔" }, { "Breast type", "胸部类型" },
            { "Shoe size", "鞋码" }, { "Boobs", "胸部" }, { "Breast", "胸部" },
            { "Special", "特殊" }, { "Solo", "单人" }, { "Girl/girl", "女女" }, { "Boy/girl", "男女" }, { "Boy/boy", "男男" },
            { "Anal", "肛交" }, { "Oral", "口交" }, { "Fetish", "癖好" }, { "BDSM", "BDSM" },
        };

        private static readonly Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "None", "无" }, { "Yes", "是" }, { "No", "否" }, { "Natural", "天然" },
            { "Real/Natural", "真实自然" }, { "Fake", "人工" }, { "Brown", "棕色" }, { "Black", "黑色" }, { "Blonde", "金发" }, { "Red", "红色" },
            { "Auburn", "赤褐色" }, { "Blue", "蓝色" }, { "Green", "绿色" }, { "Hazel", "淡褐色" }, { "Grey", "灰色" },
            { "American", "美国" }, { "Canadian", "加拿大" }, { "British", "英国" }, { "Czech", "捷克" },
            { "Russian", "俄罗斯" }, { "Ukrainian", "乌克兰" }, { "German", "德国" }, { "French", "法国" },
            { "Spanish", "西班牙" }, { "Italian", "意大利" }, { "Hungarian", "匈牙利" }, { "Polish", "波兰" },
            { "Brazilian", "巴西" }, { "Colombian", "哥伦比亚" }, { "Mexican", "墨西哥" }, { "Japanese", "日本" },
            { "Korean", "韩国" }, { "Chinese", "中国" },
            { "Caucasian", "白人" }, { "Latin", "拉丁裔" }, { "Latina", "拉丁裔" }, { "Asian", "亚裔" },
            { "Ebony", "黑人" }, { "Middle Eastern", "中东" }, { "Indian", "印度" },
            { "Slim", "苗条" }, { "Petite", "娇小" }, { "Athletic", "运动型" }, { "Curvy", "丰满" },
            { "Average", "标准" }, { "Muscular", "肌肉型" }, { "Chubby", "微胖" },
            { "Bisexual", "双性恋" }, { "Heterosexual", "异性恋" }, { "Lesbian", "女同" },
            { "Porn Star", "成人影星" }, { "Adult Model", "成人模特" }, { "Model", "模特" },
        };

        public static async Task<string> BuildAsync(BabeProfile profile, PluginConfiguration cfg, CancellationToken ct)
        {
            if (profile == null || profile.Sections.Count == 0) return string.Empty;

            // 收集需要翻译的英文值
            var todo = new List<string>();
            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var sec in profile.Sections)
            {
                foreach (var f in sec.Fields)
                {
                    if (!NeedsTranslation(f.Label, f.Value)) continue;
                    if (!index.ContainsKey(f.Value))
                    {
                        index[f.Value] = todo.Count;
                        todo.Add(f.Value);
                    }
                }
            }

            string[] translated = null;
            if (todo.Count > 0 && cfg.TranslateOverview && !string.IsNullOrWhiteSpace(cfg.OpenAIApiKey))
            {
                translated = await Translator.TranslateLinesAsync(todo, cfg, ct).ConfigureAwait(false);
            }

            var fixedUp = new Dictionary<string, string>(StringComparer.Ordinal);

            var sb = new StringBuilder();
            foreach (var sec in profile.Sections)
            {
                if (!SectionTitles.ContainsKey(sec.Title)) continue;
                var title = SectionTitles.TryGetValue(sec.Title, out var st) ? st : sec.Title;
                var lines = new List<string>();
                foreach (var f in sec.Fields)
                {
                    var label = Labels.TryGetValue(f.Label, out var lb) ? lb : f.Label;
                    var value = FormatValue(f.Label, f.Value);
                    if (value == null) continue;

                    if (NeedsTranslation(f.Label, f.Value) && translated != null && translated.Length == todo.Count)
                    {
                        var i = index[f.Value];
                        if (i >= 0 && i < translated.Length && !string.IsNullOrWhiteSpace(translated[i])) value = FixTerms(translated[i]);
                    }
                    else if (Values.TryGetValue(f.Value.Trim(), out var v))
                    {
                        value = v;
                    }

                    // 兜底：整批翻译失败时这里可能还是英文，逐条再翻一次
                    if (cfg.TranslateOverview && !string.IsNullOrWhiteSpace(cfg.OpenAIApiKey)
                        && NeedsTranslation(f.Label, f.Value)
                        && Regex.IsMatch(value, "[A-Za-z]{3,}")
                        && !Regex.IsMatch(value, "[\u4e00-\u9fff]"))
                    {
                        string fix;
                        if (!fixedUp.TryGetValue(f.Value, out fix))
                        {
                            fix = await Translator.TranslateAsync(f.Value, cfg, ct).ConfigureAwait(false);
                            fixedUp[f.Value] = fix ?? string.Empty;
                        }

                        if (!string.IsNullOrWhiteSpace(fix)) value = FixTerms(fix);
                    }

                    value = Regex.Replace(value, @"\s*[（(]\s*#\d+\s*[)）]", string.Empty).Trim();
                    lines.Add("· " + label + "：" + value);
                }

                if (lines.Count == 0) continue;
                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append("【").Append(title).Append("】\n").Append(string.Join("\n", lines));
            }

            return sb.ToString().Trim();
        }

        private static readonly HashSet<string> NoTranslateLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Born", "Height", "Weight", "Measurements", "Bra/cup size"
        };

        private static readonly (string En, string Cn)[] Terms =
        {
            ("AV Idol", "AV 女优"), ("Camgirl", "网络主播"), ("Cam Girl", "网络主播"),
            ("Porn Star", "成人影星"), ("Adult Model", "成人模特"), ("Fetish Model", "恋物模特"),
            ("Glamour Model", "写真模特"), ("Webcam Model", "网络主播"), ("TikTok Star", "TikTok 网红"),
            ("YouTuber", "YouTuber 博主"), ("Instagram Model", "Instagram 模特"),
            ("Model", "模特"), ("Actress", "女演员"), ("Director", "导演"), ("Producer", "制片"),
        };

        private static string FixTerms(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return value;
            foreach (var t in Terms)
            {
                value = Regex.Replace(value, @"\b" + Regex.Escape(t.En) + @"\b", t.Cn, RegexOptions.IgnoreCase);
            }
            value = Regex.Replace(value, @"\(\s*former\s*\)", "（前）", RegexOptions.IgnoreCase);
            value = Regex.Replace(value, @"\bformer\b", "前", RegexOptions.IgnoreCase);
            return value;
        }

        private static bool NeedsTranslation(string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            if (NoTranslateLabels.Contains(label)) return false;
            var v = value.Trim();
            if (Values.ContainsKey(v)) return false;
            return Regex.IsMatch(v, "[A-Za-z]{3,}");
        }

        private static string FormatValue(string label, string value)
        {
            var v = value.Trim();
            if (v.Length == 0) return null;

            v = Regex.Replace(v, @"\s*\(#\d+\)", string.Empty);
            if (string.Equals(label, "Bra/cup size", StringComparison.OrdinalIgnoreCase))
            {
                var m = Regex.Match(v, @"(\d{2,3}\s*[A-Za-z]{1,3})");
                return m.Success ? Regex.Replace(m.Groups[1].Value, @"\s+", string.Empty) : v;
            }

            if (string.Equals(label, "Height", StringComparison.OrdinalIgnoreCase)) return CmHeight(v);
            if (string.Equals(label, "Weight", StringComparison.OrdinalIgnoreCase)) return KgWeight(v);
            if (string.Equals(label, "Measurements", StringComparison.OrdinalIgnoreCase)) return CmMeasure(v);
            if (string.Equals(label, "Born", StringComparison.OrdinalIgnoreCase)) return CnDate(v);

            if (Values.TryGetValue(v, out var cn)) return cn;
            return FixTerms(v);
        }

        private static string CnDate(string raw)
        {
            var m = Regex.Match(raw, @"(\d{1,2})(?:st|nd|rd|th)?\s+of\s+([A-Za-z]+)\s+(\d{4})");
            if (!m.Success) return raw;
            var months = new Dictionary<string, string>
            {
                { "January", "1" }, { "February", "2" }, { "March", "3" }, { "April", "4" }, { "May", "5" }, { "June", "6" },
                { "July", "7" }, { "August", "8" }, { "September", "9" }, { "October", "10" }, { "November", "11" }, { "December", "12" }
            };
            var mo = months.TryGetValue(m.Groups[2].Value, out var mm) ? mm : m.Groups[2].Value;
            var text = m.Groups[3].Value + " 年 " + mo + " 月 " + m.Groups[1].Value + " 日";
            return Regex.Replace(text, @"星期[一二三四五六日天]", string.Empty).Trim();
        }

        private static string CmHeight(string v)
        {
            var cm = Regex.Match(v, @"(\d+)\s*cm");
            var ft = Regex.Match(v, @"(\d)'\s*(\d+)");
            if (cm.Success)
                return cm.Groups[1].Value + " cm" + (ft.Success ? "（" + ft.Groups[1].Value + "'" + ft.Groups[2].Value + "\"）" : string.Empty);
            return v;
        }

        private static string KgWeight(string v)
        {
            var kg = Regex.Match(v, @"(\d+)\s*kg");
            var lb = Regex.Match(v, @"(\d+)\s*lbs");
            if (kg.Success)
                return kg.Groups[1].Value + " kg" + (lb.Success ? "（" + lb.Groups[1].Value + " lbs）" : string.Empty);
            return v;
        }

        private static string CmMeasure(string v)
        {
            var nums = Regex.Matches(v, @"(\d{2,3})");
            if (nums.Count < 3) return v;
            var a = new List<string>();
            var b = new List<string>();
            for (int i = 0; i < 3; i++)
            {
                a.Add(nums[i].Value);
                b.Add(Math.Round(int.Parse(nums[i].Value) * 2.54).ToString());
            }
            return string.Join("-", a) + " in（" + string.Join("-", b) + " cm）";
        }
    }
}
