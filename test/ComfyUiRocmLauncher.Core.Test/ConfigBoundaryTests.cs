using System.Text.Json;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

public class ConfigBoundaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "crl-config-boundary-" + Guid.NewGuid().ToString("N"));

    private AppConfig Load(string json)
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "config.json"), json);
        return new ConfigService(_root).Load();
    }

    [Fact]
    public void Load_NullNodes_RestoresDefaultsWithoutLosingValidFields()
    {
        var config = Load("""
            {"ComfyUiDir":"D:\\comfy","PythonExe":null,"ExtraArgs":null,
             "Args":null,"CustomEnvVars":null,"CustomTemplates":null,"EnvUpdate":null,"AiApi":null,"Language":null}
            """);

        Assert.Equal(@"D:\comfy", config.ComfyUiDir);
        Assert.Equal(string.Empty, config.PythonExe);
        Assert.Equal(string.Empty, config.ExtraArgs);
        Assert.NotNull(config.Args);
        Assert.NotNull(config.CustomEnvVars);
        Assert.NotNull(config.CustomTemplates);
        Assert.NotNull(config.EnvUpdate);
        Assert.NotNull(config.AiApi);
        Assert.Equal("auto", config.Language);
        Assert.Empty(Directory.GetFiles(_root, "config.broken.*.json"));
    }

    [Fact]
    public void StructuredArgs_Deserialization_RemovesNullCollectionsAndEntries()
    {
        var empty = JsonSerializer.Deserialize<StructuredArgs>(
            """{"Enabled":null,"Values":null,"Multi":null,"Lines":null}""")!;
        empty.Clear();
        Assert.Empty(empty.Enabled);

        var args = JsonSerializer.Deserialize<StructuredArgs>("""
            {"Enabled":[null,"port"],"Values":{"port":"9000","listen":null},
             "Multi":{"fast":null,"cache-ram":[null,"4"]},"Lines":{"feature-flag":[null,"x"]}}
            """)!;
        Assert.DoesNotContain(null!, args.Enabled);
        Assert.Equal(string.Empty, args.Value("listen"));
        Assert.Empty(args.MultiOf("fast"));
        Assert.Equal(["4"], args.MultiOf("cache-ram"));
        Assert.Equal(["x"], args.LinesOf("feature-flag"));
        Assert.Equal("9000", args.Clone().Value("port"));
    }

    [Fact]
    public void Load_EnvironmentKeys_RemainCaseInsensitiveAndLastValueWins()
    {
        var config = Load("""{"CustomEnvVars":{"TEST_VAR":"first","test_var":"last","EMPTY":null}}""");

        Assert.Single(config.CustomEnvVars);
        Assert.Equal("last", config.CustomEnvVars["Test_Var"]);
        config.CustomEnvVars["TEST_VAR"] = "changed";
        Assert.Single(config.CustomEnvVars);
    }

    [Fact]
    public void Load_CustomTemplate_NullMembersCanStillBeApplied()
    {
        var config = Load("""
            {"CustomTemplates":[null,{"Id":"mine","Title":"Mine","ExcludeCommonEnvVars":null,
             "ExtraEnvVars":null,"Args":null,"EnvSnapshot":{"CACHE":null,"CACHE_OK":"x"},"ArgsSnapshot":null}]}
            """);

        var template = Assert.Single(config.CustomTemplates);
        TemplateCatalog.Instance.ApplyTo(template, config);
        Assert.Single(config.CustomEnvVars);
        Assert.Equal("x", config.CustomEnvVars["cache_ok"]);
        Assert.Empty(config.Args.Enabled);
    }

    [Fact]
    public void Load_MissingRoot_DoesNotRequireCreatingADirectory()
    {
        var config = new ConfigService(_root).Load();

        Assert.Equal(string.Empty, config.ComfyUiDir);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void Load_RootIsAFile_ReturnsDefaultsWithoutThrowing()
    {
        File.WriteAllText(_root, "not a directory");
        try
        {
            var config = new ConfigService(_root).Load();

            Assert.Equal(string.Empty, config.ComfyUiDir);
            Assert.Equal("not a directory", File.ReadAllText(_root));
        }
        finally { File.Delete(_root); }
    }

    [Fact]
    public void Load_ReadFailure_DoesNotMoveAnUnbrokenConfig()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, """{"ComfyUiDir":"D:\\comfy"}""");
        var service = new ConfigService(_root);
        // 阻止读取，但允许改名：旧版会把这个有效配置误移入 broken 备份。
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete))
        {
            var config = service.Load();

            Assert.Equal(string.Empty, config.ComfyUiDir);
            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(_root, "config.broken.*.json"));
        }
        // 读取恢复前也不能把默认配置存回去，覆盖用户原来的有效配置。
        var error = Assert.Throws<IOException>(() => service.Save(new AppConfig()));
        Assert.Contains("已阻止覆盖保存", error.Message);
        var recovered = service.Load();
        Assert.Equal(@"D:\comfy", recovered.ComfyUiDir);
        service.Save(recovered);
    }

    [Fact]
    public void Load_BackupFailure_DoesNotAllowOverwritingTheOriginal()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, "{ broken but still worth preserving");
        var service = new ConfigService(_root);
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            service.Load();

        Assert.Throws<IOException>(() => service.Save(new AppConfig()));
        Assert.Equal("{ broken but still worth preserving", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_root, "config.broken.*.json"));

        // 显式重新读取并成功保全旧文件后，保存恢复可用。
        service.Save(service.Load());
        Assert.Single(Directory.GetFiles(_root, "config.broken.*.json"));
    }

    [Fact]
    public void Load_RepeatedBrokenConfigs_KeepEveryBackup()
    {
        Load("{ broken");
        Load("{ also broken");

        var backups = Directory.GetFiles(_root, "config.broken.*.json");
        Assert.Equal(2, backups.Length);
        Assert.Contains(backups, path => File.ReadAllText(path) == "{ broken");
        Assert.Contains(backups, path => File.ReadAllText(path) == "{ also broken");
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(0)]
    [InlineData(-1)]
    public void Save_InvalidDrawerRatio_IsNormalizedAndCanRoundTrip(double ratio)
    {
        var service = new ConfigService(_root);
        var config = new AppConfig { TaskDrawerWidthRatio = ratio };

        service.Save(config);

        Assert.Equal(0.36, service.Load().TaskDrawerWidthRatio);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void StructuredArgs_CopyFromSelf_IsANoOp()
    {
        var args = new StructuredArgs();
        args.Enable("port", true);
        args.SetValue("port", "9000");
        args.SetMulti("fast", ["autotune"]);
        args.SetLines("feature-flag", ["x"]);

        args.CopyFrom(args);

        Assert.True(args.IsEnabled("port"));
        Assert.Equal("9000", args.Value("port"));
        Assert.Equal(["autotune"], args.MultiOf("fast"));
        Assert.Equal(["x"], args.LinesOf("feature-flag"));
    }

    public void Dispose() => PathHelpers.TryDeleteDirectory(_root);
}
