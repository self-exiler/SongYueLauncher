using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ComfyUiRocmLauncher.Core.Localization;

/// <summary>
/// 界面文案本地化（SRS v3.6）：以中文原文为源语言键，英文界面在显示层统一替换。
///
/// 设计要点：
/// ① 中文模式完全零开销、零行为变化——<see cref="T"/> 原样返回，源码里的 700 余条中文文案
///    一字不改，现有单测与逻辑判断（如日志前缀 "[错误]"）全部保持原状。
/// ② 英文模式才加载内嵌译文表，按「精确键 → 插值模板 → 短语片段」三级匹配；
///    未命中时回退中文，不抛异常、不阻断启动。
/// ③ 翻译只作用于「上屏显示层」，不碰日志缓冲、AI 提示词、导出的 .ps1 与任何字符串比较，
///    因此不存在把中文哨兵字符串翻译掉导致功能失效的问题。
/// ④ 纯 BCL 实现，不引用 WinUI / WindowsAppSDK，Core 保持零 UI 依赖；
///    也不依赖免打包应用的 MRT / .pri 资源链（见 SRS §12.3 的方案取舍）。
/// </summary>
public static class Localizer
{
    public const string Chinese = "zh-CN";
    public const string English = "en-US";
    public const string Auto = "auto";

    // 文件名不含「.en-US.」：否则 MSBuild 会把它当区域性资源生成卫星程序集，主 dll 里找不到
    private const string ResourceSuffix = "StringsEnglish.json";

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static Dictionary<string, string> _exact = new(StringComparer.Ordinal);
    private static Template[] _templates = Array.Empty<Template>();
    private static KeyValuePair<string, string>[] _fragments = Array.Empty<KeyValuePair<string, string>>();
    private static bool _loaded;

    /// <summary>当前生效的语言标签；未初始化时按中文处理。</summary>
    public static string CurrentLanguage { get; private set; } = Chinese;

    /// <summary>是否处于英文界面模式。</summary>
    public static bool IsEnglish => CurrentLanguage == English;

    /// <summary>译文表是否成功加载（供诊断使用；加载失败时英文界面保持中文原文而不是崩溃）。</summary>
    public static bool IsLoaded => _loaded;

    /// <summary>精确键条数与插值模板条数（供覆盖率校验与诊断）。</summary>
    public static int ExactCount => _exact.Count;
    public static int TemplateCount => _templates.Length;

    /// <summary>加载时因正则非法被跳过的模板数；译文表健康时应为 0。</summary>
    public static int InvalidTemplateCount { get; private set; }

    /// <summary>加载时被去重跳过的重复模板数；译文表健康时应为 0。</summary>
    public static int DuplicateTemplateCount { get; private set; }

    private sealed class Template
    {
        public Regex Regex = null!;
        public string Value = string.Empty;
    }

    private sealed class Table
    {
        public Dictionary<string, string>? Exact { get; set; }
        public List<TemplateItem>? Templates { get; set; }
    }

    private sealed class TemplateItem
    {
        public string Pattern { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    /// <summary>
    /// 启动时调用一次（必须在任何窗口/控件创建之前）。
    /// <paramref name="languageOverride"/> 取 <see cref="Auto"/> / <see cref="Chinese"/> / <see cref="English"/>；
    /// 为 auto 或 null 时按 Windows 显示语言二值判定：zh-* 用中文，其余一律英文。
    /// 可重复调用（单测与语言覆盖场景）。
    /// </summary>
    public static void Initialize(string? languageOverride = null)
    {
        var language = Resolve(languageOverride, UserDisplayCulture);
        lock (Gate)
        {
            CurrentLanguage = language;
            if (language == English && !_loaded) Load();
        }
    }

    public static string NormalizePreference(string? preference)
    {
        var value = preference?.Trim();
        if (string.Equals(value, Chinese, StringComparison.OrdinalIgnoreCase)) return Chinese;
        if (string.Equals(value, English, StringComparison.OrdinalIgnoreCase)) return English;
        return Auto;
    }

    internal static string Resolve(string? preference, Func<CultureInfo> displayCulture) =>
        NormalizePreference(preference) switch
        {
            Auto => displayCulture().TwoLetterISOLanguageName == "zh" ? Chinese : English,
            var explicitLanguage => explicitLanguage,
        };

    private static CultureInfo UserDisplayCulture()
    {
        // WinUI 或宿主可覆盖线程 UI 语言；自动模式读取 Windows 当前用户的显示语言。
        if (OperatingSystem.IsWindows())
        {
            try { return CultureInfo.GetCultureInfo(GetUserDefaultUILanguage()); }
            catch (CultureNotFoundException) { } // 没有对应 .NET 区域性的自定义语言包
        }
        return CultureInfo.CurrentUICulture;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern ushort GetUserDefaultUILanguage();

    /// <summary>
    /// 把一个中文源语言字符串转换为当前界面语言的显示文本。
    /// <paramref name="allowFragmentFallback"/> 仅对拼接型日志/异常文本开启（默认）；常规 UI 控件文案传 false，
    /// 未命中精确键或模板时保留完整中文，避免输出半中半英的混杂句。
    /// </summary>
    public static string T(string? text, bool allowFragmentFallback = true)
    {
        if (string.IsNullOrEmpty(text) || !IsEnglish || !ContainsChinese(text)) return text ?? string.Empty;

        // ① 整句精确命中（XAML 静态文案、状态名、按钮、对话框等）
        if (_exact.TryGetValue(text, out var hit)) return hit;

        // ② 插值/拼接产生的运行时字符串：^模板$ 捕获动态片段，再填入英文模板
        foreach (var template in _templates)
        {
            Match match;
            try { match = template.Regex.Match(text); }
            catch (RegexMatchTimeoutException) { continue; }
            if (!match.Success) continue;

            var args = new object[match.Groups.Count - 1];
            for (var i = 1; i < match.Groups.Count; i++)
            {
                // 捕获到的动态值若「整句」就是一条已知文案（如轮子显示名），一并翻译；
                // 只做精确匹配，路径、插件名等用户数据不会被片段替换误伤。
                var captured = match.Groups[i].Value;
                args[i - 1] = _exact.TryGetValue(captured, out var translatedCapture) ? translatedCapture : captured;
            }
            try { return string.Format(CultureInfo.InvariantCulture, template.Value, args); }
            catch (FormatException) { return text; }
        }

        // ③ 兜底：拼接型日志/状态文本（如 "[错误] " + ex.Message）逐短语替换。
        //    只使用短且非整句的中文键，按长度降序，避免长句被当子串误替换。
        if (!allowFragmentFallback || LooksLikePath(text)) return text;
        return ReplaceFragments(text);
    }

    private static string ReplaceFragments(string text)
    {
        var result = text;
        foreach (var pair in _fragments)
        {
            if (result.Contains(pair.Key, StringComparison.Ordinal))
                result = result.Replace(pair.Key, pair.Value, StringComparison.Ordinal);
        }
        return result;
    }

    private static void Load()
    {
        try
        {
            var assembly = typeof(Localizer).Assembly;
            var resourceName = assembly.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(ResourceSuffix, StringComparison.Ordinal));
            if (resourceName is null) return;

            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null) return;

            var table = JsonSerializer.Deserialize<Table>(stream, JsonOptions);
            if (table is null) return;

            _exact = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in table.Exact ?? new Dictionary<string, string>())
            {
                if (string.IsNullOrEmpty(pair.Key) || string.IsNullOrEmpty(pair.Value)) continue;
                _exact[pair.Key] = pair.Value;

                // 提取脚本拿到的是「源码字面量」形式（\n 是反斜杠+n），而运行时字符串里是真实换行。
                // 同时登记两种形态，含转义序列的文案（多行说明、日志）才能精确命中。
                var runtimeKey = Unescape(pair.Key);
                if (!string.Equals(runtimeKey, pair.Key, StringComparison.Ordinal)
                    && !_exact.ContainsKey(runtimeKey))
                    _exact[runtimeKey] = pair.Value;
            }

            var templates = new List<Template>();
            var seenPatterns = new HashSet<string>(StringComparer.Ordinal);
            InvalidTemplateCount = 0;
            DuplicateTemplateCount = 0;
            foreach (var item in table.Templates ?? new List<TemplateItem>())
            {
                if (string.IsNullOrWhiteSpace(item.Pattern) || string.IsNullOrEmpty(item.Value)) continue;
                if (!seenPatterns.Add(item.Pattern))
                {
                    DuplicateTemplateCount++;
                    continue;   // 提取时可能产生重复模板
                }
                try
                {
                    templates.Add(new Template
                    {
                        // 模板正则里的 \\n 是 Regex.Escape 对「源码反斜杠」的结果，
                        // 运行时却是真实换行；归一化为 \n 转义后才能匹配。
                        Regex = new Regex("^" + NormalizePattern(item.Pattern) + "$",
                            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)),
                        Value = Unescape(item.Value),
                    });
                }
                catch (ArgumentException)
                {
                    // 单条坏模板不影响其余文案：跳过即可（覆盖率脚本与单测会报错）
                    InvalidTemplateCount++;
                }
            }
            // 具体模板优先：提取表里存在「(.+?) 项」这类宽泛模式，若不排序，
            // "已选 3 项" 会被它先截获成 "已选 3 items"，而不是 "3 selected"。
            // 用去掉捕获组后的字面长度衡量具体度，字面越多越具体。
            _templates = templates
                .OrderByDescending(t => t.Regex.ToString().Replace("(.+?)", string.Empty, StringComparison.Ordinal).Length)
                .ToArray();

            _fragments = _exact
                .Where(kv => kv.Key.Length is >= 2 and <= 24
                             && ContainsChinese(kv.Key)
                             && !IsSentence(kv.Key))
                .OrderByDescending(kv => kv.Key.Length)
                .ToArray();

            _loaded = true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or ArgumentException)
        {
            // 译文表损坏/缺失时保持中文原文，绝不因本地化阻断启动
            _loaded = false;
        }
    }

    /// <summary>
    /// 译文表由源码提取而来，键与模板值里保存的是「源码字面量」形态的转义
    /// （反斜杠 + n），而运行时拿到的是真实换行。这里还原为运行时形态。
    /// 用 (char)92 表示反斜杠，避免多层转义把正则本身写坏。
    /// </summary>
    private static string Unescape(string value)
    {
        var builder = new StringBuilder(value.Length);
        const char slash = (char)92;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == slash && i + 1 < value.Length)
            {
                var next = value[i + 1];
                if (next is 'n' or 'r' or 't' or '"' or slash)
                {
                    builder.Append(next switch
                    {
                        'n' => (char)10,
                        'r' => (char)13,
                        't' => (char)9,
                        _ => next,
                    });
                    i++;
                    continue;
                }
            }
            builder.Append(value[i]);
        }
        return builder.ToString();
    }

    /// <summary>
    /// 模板正则里的「两个反斜杠 + n」是 Regex.Escape 作用于源码反斜杠的产物，
    /// 会去匹配字面 "\n"；归一化为「一个反斜杠 + n」后才是匹配真实换行的转义。
    /// 其余正则转义（\[、\. 等）保持不动。
    /// </summary>
    private static string NormalizePattern(string pattern)
    {
        var slash = ((char)92).ToString();
        return pattern
            .Replace(slash + slash + "n", slash + "n")
            .Replace(slash + slash + "r", slash + "r")
            .Replace(slash + slash + "t", slash + "t");
    }

    private static bool IsSentence(string key) =>
        key.Length > 12 && key.Any(c => c is '，' or '。' or '：' or '；' or '、' or ',' or ':' or '（' or '(');

    private static bool LooksLikePath(string text) =>
        text.Length >= 2
        && (text[1] == ':'
            || text.StartsWith("\\\\", StringComparison.Ordinal)
            || text.StartsWith("//", StringComparison.Ordinal));

    private static bool ContainsChinese(string text)
    {
        foreach (var c in text)
            if (c is >= '\u4e00' and <= '\u9fff') return true;
        return false;
    }
}
