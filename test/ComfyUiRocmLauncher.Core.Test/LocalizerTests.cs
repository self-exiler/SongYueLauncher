using System.Globalization;
using System.Text.Json;
using ComfyUiRocmLauncher.Core.Localization;

namespace ComfyUiRocmLauncher.Core.Test;

/// <summary>
/// 国际化层回归（SRS v3.6 FR-12）。静态语言状态只在英语/中文之间切换，
/// 用例结束恢复中文，避免影响同程序集里的其它测试。
/// </summary>
public class LocalizerTests : IDisposable
{
    public LocalizerTests() => Localizer.Initialize(Localizer.English);

    public void Dispose() => Localizer.Initialize(Localizer.Chinese);

    [Fact]
    public void 中文模式原样返回且不影响逻辑哨兵()
    {
        Localizer.Initialize(Localizer.Chinese);
        Assert.Equal(Localizer.Chinese, Localizer.CurrentLanguage);
        Assert.False(Localizer.IsEnglish);

        Assert.Equal("启动", Localizer.T("启动"));
        Assert.Equal("[错误] clone 失败", Localizer.T("[错误] clone 失败"));
        Assert.Equal("运行状态：已停止", Localizer.T("运行状态：已停止"));
    }

    [Fact]
    public void 英文模式加载内嵌译文表()
    {
        Assert.Equal(Localizer.English, Localizer.CurrentLanguage);
        Assert.True(Localizer.IsEnglish);
        Assert.True(Localizer.IsLoaded, "StringsEnglish.json 必须作为 EmbeddedResource 打进 Core.dll");
        Assert.True(Localizer.ExactCount >= 590, $"exact 条目过少: {Localizer.ExactCount}");
        Assert.True(Localizer.TemplateCount >= 190, $"templates 条目过少: {Localizer.TemplateCount}");
        Assert.Equal(0, Localizer.InvalidTemplateCount);
        Assert.Equal(0, Localizer.DuplicateTemplateCount);
    }

    /// <summary>运行时样例与 tools/check-i18n.py 共用同一份 JSON，Python 门禁与 C# 单测不会各验一套。</summary>
    public static IEnumerable<object[]> SharedRuntimeSamples
    {
        get
        {
            var path = Path.Combine(AppContext.BaseDirectory, "i18n-runtime-samples.json");
            var samples = JsonSerializer.Deserialize<string[]>(File.ReadAllText(path));
            Assert.NotNull(samples);
            Assert.NotEmpty(samples);
            return samples!.Select(sample => new object[] { sample });
        }
    }

    [Theory]
    [InlineData("启动", "Start")]
    [InlineData("停止", "Stop")]
    [InlineData("已停止", "Stopped")]
    [InlineData("主页", "Home")]
    [InlineData("松月启动器", "Songyue Launcher")]
    [InlineData("任务输出", "Task Output")]
    [InlineData("环境与更新", "Environment & Updates")]
    [InlineData("AI 智能分析", "AI Smart Analysis")]
    public void 静态文案精确翻译(string zh, string en) => Assert.Equal(en, Localizer.T(zh));

    [Theory]
    [InlineData("网络", "Network")]
    [InlineData("设备与后端", "Device & Backend")]
    [InlineData("显存模式", "VRAM Mode")]
    [InlineData("监听端口", "Listen port")]
    public void 数据文件中的分组名与参数说明也会翻译(string zh, string en) => Assert.Equal(en, Localizer.T(zh));

    [Fact]
    public void 模板捕获值整句命中译文表时一并翻译()
    {
        Assert.Equal(
            "Update Triton Windows (pinned version) failed (exit code 1); see task output.",
            Localizer.T("更新 Triton Windows (钉死版本)失败（退出码 1），详见任务输出。"));
    }

    [Fact]
    public void 插值文案走模板并允许英文语序重排()
    {
        Assert.Equal(
            "5 parameters in total (source: ComfyUI cli_args.py snapshot)",
            Localizer.T("共 5 项参数（来源 ComfyUI cli_args.py 快照）"));
        Assert.Contains("30", Localizer.T("磁盘保护：保留最近 30 份，总大小超 200 MB 从最旧开始删除"));
        Assert.StartsWith("Disk protection", Localizer.T("磁盘保护：保留最近 30 份，总大小超 200 MB 从最旧开始删除"));
    }

    [Fact]
    public void 含换行转义的文案需按运行时形态命中()
    {
        // exact 键在译文表里是「反斜杠+n」的源码形态，Load 时会额外登记运行时形态
        Assert.Equal("\n(Content truncated)", Localizer.T("\n（内容已截断）"));

        // 模板正则里的 \\n 归一化后应匹配真实换行
        var translated = Localizer.T("将把仓库克隆到：\n/tmp/foo\n\n");
        Assert.StartsWith("Clone the repository to:", translated);
        Assert.Contains("/tmp/foo", translated);
        Assert.DoesNotContain("克隆", translated);
    }

    [Fact]
    public void 拼接型日志走短语兜底但不破坏逻辑前缀语义()
    {
        var translated = Localizer.T("[错误] 未找到 uv");
        Assert.StartsWith("[Error]", translated);
        Assert.DoesNotContain("错误", translated);
        // 逻辑层比较用的中文原文不经 Localizer，保持 "[错误]" 不变
        Assert.StartsWith("[错误]", "[错误] clone 失败");
    }

    [Fact]
    public void UI模式禁用片段兜底后不产生中英混杂句且状态行走模板()
    {
        Assert.Equal("ComfyUI status: Stopped · Environment: Sandbox",
            Localizer.T("ComfyUI 当前状态：已停止 · 网关环境：沙箱", allowFragmentFallback: false));
        Assert.Equal("More options", Localizer.T("更多选项", allowFragmentFallback: false));
        // 未命中整句/模板时整句保留中文，不把「状态」单独换成 Status
        const string unknown = "未收录的自定义状态XYZ状态";
        Assert.Equal(unknown, Localizer.T(unknown, allowFragmentFallback: false));
    }

    [Fact]
    public void 纯英文与路径不被改写()
    {
        Assert.Equal("ComfyUI", Localizer.T("ComfyUI"));
        Assert.Equal("https://github.com/a/b", Localizer.T("https://github.com/a/b"));
        Assert.Equal(@"C:\用户\项目", Localizer.T(@"C:\用户\项目"));
        Assert.Equal(string.Empty, Localizer.T(string.Empty));
    }

    [Theory]
    [InlineData(null, "zh-CN", Localizer.Chinese)]
    [InlineData("auto", "zh-TW", Localizer.Chinese)]
    [InlineData("auto", "zh-Hans-CN", Localizer.Chinese)]
    [InlineData("invalid", "ja-JP", Localizer.English)]
    [InlineData("auto", "en-GB", Localizer.English)]
    public void 自动模式跟随用户显示语言而非线程语言(string? preference, string display, string expected)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(expected == Localizer.Chinese ? "en-US" : "zh-CN");
            Assert.Equal(expected, Localizer.Resolve(preference, () => CultureInfo.GetCultureInfo(display)));
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Theory]
    [InlineData(" en-us ", Localizer.English)]
    [InlineData("zh-cn", Localizer.Chinese)]
    public void 显式覆盖不查询系统语言(string preference, string expected)
    {
        Assert.Equal(expected, Localizer.Resolve(preference, () => throw new InvalidOperationException()));
    }

    [Fact]
    public void 未命中文案回退中文而不抛异常()
    {
        // 用译文表里不可能出现的生僻 CJK 字，确保真正走到「未命中回退」分支
        const string unknown = "龘靐齉爩";
        Assert.Equal(unknown, Localizer.T(unknown));
    }

    /// <summary>
    /// 端到端回归：逐条喂入真实运行时拼接出的文案，英文模式下不得残留汉字。
    /// 样例来自 tools/i18n-runtime-samples.json，与 Python 覆盖率门禁共用。
    /// </summary>
    [Theory]
    [MemberData(nameof(SharedRuntimeSamples))]
    public void 运行时拼接文案在英文模式无汉字残留(string zh)
    {
        var translated = Localizer.T(zh);
        Assert.False(
            translated.Any(c => c is >= '\u4e00' and <= '\u9fff'),
            $"仍有汉字残留: {zh} => {translated}");
    }
}
