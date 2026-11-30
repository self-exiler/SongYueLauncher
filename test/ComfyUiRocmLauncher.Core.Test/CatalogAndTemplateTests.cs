using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

public class CatalogAndTemplateTests
{
    private static readonly CliArgsCatalog Catalog = CliArgsCatalog.Instance;

    [Fact]
    public void Catalog_MatchesUpstreamArgumentCount()
    {
        // 与 docs/cli_args_upstream.py 逐项核对：110 项
        Assert.Equal(110, Catalog.Count);
    }

    [Theory]
    [InlineData(1, 2)][InlineData(2, 2)][InlineData(3, 7)][InlineData(4, 3)][InlineData(5, 5)]
    [InlineData(6, 5)][InlineData(7, 5)][InlineData(8, 6)][InlineData(9, 2)][InlineData(10, 2)]
    public void MutexGroups_HaveExpectedMembers(int group, int expected)
    {
        Assert.Equal(expected, Catalog.All.Count(a => a.Mutex == group));
    }

    [Fact]
    public void EnforceMutex_ClosesPeers()
    {
        var args = new StructuredArgs();
        args.Enable("use-quad-cross-attention", true);
        args.Enable("use-split-cross-attention", true);

        var closed = Catalog.EnforceMutex(args, "use-ck-attention");

        Assert.Contains("use-quad-cross-attention", closed);
        Assert.Contains("use-split-cross-attention", closed);
        Assert.False(args.IsEnabled("use-quad-cross-attention"));
    }

    [Fact]
    public void StructuredArgs_Clear_RemovesEverything()
    {
        var args = new StructuredArgs();
        args.Enable("cache-lru", true);
        args.SetValue("cache-lru", "20");
        args.Enable("use-ck-attention", true);
        args.SetMulti("reserve-vram", ["0.5"]);
        args.SetLines("verbose", ["INFO"]);

        args.Clear();

        Assert.Empty(args.Enabled);
        Assert.Empty(args.Values);
        Assert.Empty(args.Multi);
        Assert.Empty(args.Lines);
    }

    [Fact]
    public void StructuredArgs_CopyFrom_KeepsInstanceAndDeepCopies()
    {
        var source = new StructuredArgs();
        source.Enable("reserve-vram", true);
        source.SetMulti("reserve-vram", ["0.5", "0.9"]);

        var target = new StructuredArgs();
        target.Enable("port", true);
        target.CopyFrom(source);

        Assert.False(target.IsEnabled("port"));
        Assert.Equal(new[] { "0.5", "0.9" }, target.MultiOf("reserve-vram"));

        // 改源不影响目标（列表是逐项复制的，非共享引用）
        source.MultiOf("reserve-vram").Add("1.0");
        Assert.Equal(2, target.MultiOf("reserve-vram").Count);
    }

    [Fact]
    public void Template_Rdna3_ExcludesRocblasVars()
    {
        var env = TemplateCatalog.Instance.ExpandEnvVars("rdna3", @"D:\AI\comfyui-rocm", @"D:\AI\comfyui-rocm\.venv");
        Assert.False(env.ContainsKey("ROCBLAS_TENSILE_DB_PATH"));
        Assert.False(env.ContainsKey("MIOPEN_SYSTEM_DB_PATH"));
        Assert.True(env.ContainsKey("TORCH_ROCM_AOTRITON_ENABLE_EXPERIMENTAL"));
    }

    [Fact]
    public void Template_ExpandsPlaceholders()
    {
        var env = TemplateCatalog.Instance.ExpandEnvVars("rdna4", @"D:\Comfy", @"D:\Comfy\.venv");
        Assert.Equal(@"D:\Comfy\triton-cache", env["TRITON_CACHE_DIR"]);
        Assert.Equal(@"D:\Comfy\.venv\Lib\site-packages\_rocm_sdk_devel\bin", env["MIOPEN_SYSTEM_DB_PATH"]);
    }

    [Fact]
    public void Template_ApplyArgs_SetsStructured()
    {
        var args = new StructuredArgs();
        TemplateCatalog.Instance.ApplyArgs("rdna12", args);
        Assert.True(args.IsEnabled("use-quad-cross-attention"));
        Assert.Equal("20", args.Value("cache-lru"));
    }

    [Fact]
    public void Template_ApplyArgs_RespectsMutex()
    {
        var args = new StructuredArgs();
        args.Enable("use-ck-attention", true);
        TemplateCatalog.Instance.ApplyArgs("rdna12", args);
        Assert.False(args.IsEnabled("use-ck-attention"));
        Assert.True(args.IsEnabled("use-quad-cross-attention"));
    }

    private static AppConfig NewConfig() => new()
    {
        ComfyUiDir = @"D:\AI\comfyui-rocm",
        PythonExe = @"D:\AI\comfyui-rocm\.venv\Scripts\python.exe",
    };

    [Fact]
    public void ApplyTo_Builtin_ReplacesEnvAndArgsEntirely()
    {
        var config = NewConfig();
        config.CustomEnvVars["OLD_KEY"] = "x";
        config.Args.Enable("use-ck-attention", true);

        var tpl = TemplateCatalog.Instance.AllTemplates(config).First(t => t.Id == "rdna12");
        TemplateCatalog.Instance.ApplyTo(tpl, config);

        Assert.False(config.CustomEnvVars.ContainsKey("OLD_KEY"));
        Assert.True(config.CustomEnvVars.ContainsKey("TRITON_CACHE_DIR"));
        Assert.True(config.Args.IsEnabled("use-quad-cross-attention"));
        Assert.False(config.Args.IsEnabled("use-ck-attention"));
    }

    [Fact]
    public void Preview_ResolvesTheSameValuesAsApplyWithoutReplacingCurrentSettings()
    {
        var config = NewConfig();
        config.CustomEnvVars["KEEP"] = "old";
        config.Args.Enable("port", true);
        config.ExtraArgs = "--port 9000";
        var catalog = TemplateCatalog.Instance;
        var template = catalog.BuiltinTemplates.First(t => t.Id == "rdna3");
        var (env, args) = catalog.Preview(template, config);

        Assert.Equal("old", Assert.Single(config.CustomEnvVars).Value);
        Assert.Equal("port", Assert.Single(config.Args.Enabled));
        catalog.ApplyTo(template, config);
        Assert.Equal(env, config.CustomEnvVars);
        Assert.True(args.Enabled.SetEquals(config.Args.Enabled));
        Assert.Equal(args.Values, config.Args.Values);
        Assert.Equal("--port 9000", config.ExtraArgs);
    }

    [Fact]
    public void CaptureAsTemplate_WritesPlaceholdersIntoSnapshot()
    {
        var config = NewConfig();
        config.CustomEnvVars["MY_VAR"] = @"D:\AI\comfyui-rocm\some\path";
        config.CustomEnvVars["VENV_VAR"] = @"D:\AI\comfyui-rocm\.venv\Lib";

        var tpl = TemplateCatalog.Instance.CaptureAsTemplate(config, "我的模板", "mine");

        Assert.True(tpl.IsCustom);
        Assert.Equal(@"{comfyUiDir}\some\path", tpl.EnvSnapshot!["MY_VAR"]);
        Assert.Equal(@"{venvDir}\Lib", tpl.EnvSnapshot["VENV_VAR"]);
    }

    [Fact]
    public void ApplyTo_Custom_RestoresWithNewDirsAndClearsJunk()
    {
        var config = NewConfig();
        config.CustomEnvVars["MY_VAR"] = @"D:\AI\comfyui-rocm\some\path";
        config.Args.Enable("cache-lru", true);
        config.Args.SetValue("cache-lru", "20");

        var tpl = TemplateCatalog.Instance.CaptureAsTemplate(config, "mine", "mine");

        // 换目录 + 塞入无关变量/参数后再应用，应恢复快照并整体替换
        config.ComfyUiDir = @"E:\New\comfyui";
        config.PythonExe = @"E:\New\comfyui\.venv\Scripts\python.exe";
        config.CustomEnvVars.Clear();
        config.CustomEnvVars["JUNK"] = "1";
        config.Args.Enable("preview-method", true);
        TemplateCatalog.Instance.ApplyTo(tpl, config);

        Assert.False(config.CustomEnvVars.ContainsKey("JUNK"));
        Assert.Equal(@"E:\New\comfyui\some\path", config.CustomEnvVars["MY_VAR"]);
        Assert.False(config.Args.IsEnabled("preview-method"));
        Assert.True(config.Args.IsEnabled("cache-lru"));
        Assert.Equal("20", config.Args.Value("cache-lru"));
    }

    [Fact]
    public void UpdateCustomTemplate_ReplacesOnlySelectedSnapshotAndKeepsItPortable()
    {
        var catalog = TemplateCatalog.Instance;
        var config = NewConfig();
        config.CustomEnvVars["OLD"] = "1";
        config.Args.Enable("use-ck-attention", true);
        var first = catalog.CaptureAsTemplate(config, "Daily", "daily");
        var selected = catalog.CaptureAsTemplate(config, "Daily", "daily_2");
        config.CustomTemplates.AddRange([first, selected]);

        config.CustomEnvVars.Clear();
        config.CustomEnvVars["CACHE"] = Path.Combine(config.ComfyUiDir, "cache");
        config.Args.Clear();
        config.Args.Enable("port", true);
        config.Args.SetValue("port", "9000");
        Assert.True(catalog.TryUpdateCustomTemplate(config, selected));

        config.ComfyUiDir = @"E:\Moved";
        config.Args.SetValue("port", "8080");
        var (env, args) = catalog.Preview(selected, config);
        Assert.Equal(Path.Combine(config.ComfyUiDir, "cache"), Assert.Single(env).Value);
        Assert.Equal("port", Assert.Single(args.Enabled));
        Assert.Equal("9000", args.Value("port"));
        Assert.Equal("OLD", Assert.Single(catalog.Preview(first, config).Env).Key);
        Assert.Collection(config.CustomTemplates, t => Assert.Same(first, t), t => Assert.Same(selected, t));
        Assert.Equal(("daily_2", "Daily"), (selected.Id, selected.Title));
    }

    [Fact]
    public void UpdateCustomTemplate_RejectsBuiltInAndRemovedTemplates()
    {
        var catalog = TemplateCatalog.Instance;
        var config = NewConfig();
        var removed = catalog.CaptureAsTemplate(config, "Daily", "daily");
        config.CustomEnvVars["NEW"] = "1";

        Assert.False(catalog.TryUpdateCustomTemplate(config, catalog.BuiltinTemplates[0]));
        Assert.False(catalog.TryUpdateCustomTemplate(config, removed));
        Assert.Empty(removed.EnvSnapshot!);
    }

    [Fact]
    public void CaptureArgs_IsDeepCopy()
    {
        var config = NewConfig();
        config.Args.Enable("port", true);
        config.Args.SetValue("port", "8188");

        // CaptureAsTemplate 内部即 config.Args.Clone()
        var snapshot = TemplateCatalog.Instance.CaptureAsTemplate(config, "t", "t").ArgsSnapshot!;
        config.Args.Enable("port", false);

        Assert.True(snapshot.IsEnabled("port"));
        Assert.Equal("8188", snapshot.Value("port"));
    }

    [Fact]
    public void CaptureId_DeduplicatesBySuffix()
    {
        var config = new AppConfig();
        config.CustomTemplates.Add(new GpuTemplate { Id = "My-Tpl", Title = "My Tpl" });

        Assert.Equal("My-Tpl_2", TemplateCatalog.CaptureId("My Tpl", config));
        Assert.Equal("RDNA3_2", TemplateCatalog.CaptureId("RDNA3", config));
    }

    [Fact]
    public void AllTemplates_MergesBuiltinAndCustom()
    {
        var config = new AppConfig();
        var custom = new GpuTemplate { Id = "zz", Title = "zz", EnvSnapshot = new() { ["A"] = "1" } };
        config.CustomTemplates.Add(custom);

        var all = TemplateCatalog.Instance.AllTemplates(config);
        Assert.Contains(all, t => t.Id == "rdna3");
        Assert.Contains(all, t => ReferenceEquals(t, custom));
        Assert.Equal(4, all.Count);
    }
}
