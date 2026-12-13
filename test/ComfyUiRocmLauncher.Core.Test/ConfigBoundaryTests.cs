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
    public void FailedExplicitSaveCannotLeakIntoTheNextAutosave()
    {
        Directory.CreateDirectory(_root);
        var store = new ConfigService(_root);
        var live = new AppConfig
        {
            QqBot = new() { AppId = "42", AppSecretCipher = "old-qq" },
            AiApi = new() { BaseUrl = "https://old.example", ApiKeyCipher = "old-api" },
        };
        var blockedPath = Path.Combine(_root, "config.json");
        Directory.CreateDirectory(blockedPath); // 无需依赖平台文件锁，原子替换目录一定失败。
        var cleared = live.QqBot.WithoutSecret();
        var next = new AiApiSettings { BaseUrl = "https://new.example", ApiKeyCipher = "new-api" };
        Assert.True(Record.Exception(() => store.SaveQqBot(live, cleared)) is IOException or UnauthorizedAccessException);
        Assert.True(Record.Exception(() => store.SaveAiApi(live, next)) is IOException or UnauthorizedAccessException);
        Assert.Equal("old-qq", live.QqBot.AppSecretCipher);
        Assert.Equal("old-api", live.AiApi.ApiKeyCipher);

        Directory.Delete(blockedPath);
        live.Language = "en-US";
        store.Save(live);
        Assert.Equal("old-qq", store.Load().QqBot.AppSecretCipher);
        Assert.Equal("old-api", store.Load().AiApi.ApiKeyCipher);
        store.SaveQqBot(live, cleared);
        store.SaveAiApi(live, next);
        var saved = store.Load();
        Assert.Empty(saved.QqBot.AppSecretCipher);
        Assert.Equal("42", saved.QqBot.AppId);
        Assert.Equal("new-api", saved.AiApi.ApiKeyCipher);
        Assert.Equal("en-US", saved.Language);
    }

    [Fact]
    public async Task ConcurrentExplicitSavesKeepBothSectionsOnDiskAndInMemory()
    {
        for (var i = 0; i < 50; i++)
        {
            var root = Path.Combine(_root, "sections-" + i);
            Directory.CreateDirectory(root);
            var store = new ConfigService(root);
            var live = new AppConfig();
            using var gate = new Barrier(2);

            var ai = Task.Run(() =>
            {
                gate.SignalAndWait();
                store.SaveAiApi(live, new AiApiSettings { BaseUrl = "https://ai.example", ApiKeyCipher = "ai" });
            });
            var qq = Task.Run(() =>
            {
                gate.SignalAndWait();
                store.SaveQqBot(live, new QqBotPreferences { AppId = "42", AppSecretCipher = "qq" });
            });
            await Task.WhenAll(ai, qq);

            var saved = store.Load();
            Assert.Equal("ai", saved.AiApi.ApiKeyCipher);
            Assert.Equal("qq", saved.QqBot.AppSecretCipher);
            Assert.Equal("ai", live.AiApi.ApiKeyCipher);
            Assert.Equal("qq", live.QqBot.AppSecretCipher);
        }
    }

    [Fact]
    public async Task ConcurrentInterpreterCommitAndQqSaveKeepBothChanges()
    {
        for (var i = 0; i < 50; i++)
        {
            var root = Path.Combine(_root, "interpreter-" + i);
            Directory.CreateDirectory(root);
            var store = new ConfigService(root);
            var original = Path.Combine(root, ".venv", "Scripts", "python.exe");
            var selected = Path.Combine(root, "candidate", "Scripts", "python.exe");
            var live = new AppConfig
            {
                PythonExe = original,
                CustomEnvVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["MIOPEN_SYSTEM_DB_PATH"] = Path.Combine(root, ".venv", "Lib", "site-packages", "bin"),
                },
            };
            using var gate = new Barrier(2);

            var interpreter = Task.Run(() =>
            {
                gate.SignalAndWait();
                VenvService.UseInterpreter(live, selected, store);
            });
            var qq = Task.Run(() =>
            {
                gate.SignalAndWait();
                store.SaveQqBot(live, new QqBotPreferences { AppId = "42", AppSecretCipher = "qq" });
            });
            await Task.WhenAll(interpreter, qq);

            var saved = store.Load();
            var expected = Path.Combine(root, "candidate", "Lib", "site-packages", "bin");
            Assert.Equal(selected, saved.PythonExe);
            Assert.Equal(expected, saved.CustomEnvVars["MIOPEN_SYSTEM_DB_PATH"]);
            Assert.Equal("qq", saved.QqBot.AppSecretCipher);
            Assert.Equal(selected, live.PythonExe);
            Assert.Equal(expected, live.CustomEnvVars["MIOPEN_SYSTEM_DB_PATH"]);
            Assert.Equal("qq", live.QqBot.AppSecretCipher);
        }
    }

    [Theory]
    [InlineData("https://other.example/v1")]
    [InlineData("http://api.example/v1")]
    [InlineData("https://api.example:8443/")]
    [InlineData("https://other.example@api.example/")]
    public void CredentialsCannotFollowAnotherOrigin(string address)
    {
        var settings = new AiApiSettings
        {
            BaseUrl = "https://api.example/v1", ApiKeyCipher = "api",
            SearchEndpoint = "https://api.example/search", SearchApiKeyCipher = "search",
        };
        Assert.Throws<InvalidOperationException>(() => settings.SavedKeyFor(address));
        Assert.Throws<InvalidOperationException>(() => settings.SavedSearchKeyFor(address));
        Assert.Equal("api", settings.SavedKeyFor("https://API.example:443/v2"));
        Assert.Equal("search", settings.SavedSearchKeyFor("https://api.example/s"));
        Assert.Empty(settings.SavedSearchKeyFor(""));
    }

    [Fact]
    public void NullDocumentIsBackedUpBeforeDefaultsCanBeSaved()
    {
        var live = Load("null");
        new ConfigService(_root).Save(live);
        var preserved = Assert.Single(Directory.GetFiles(_root, "config.broken.*.json"));
        Assert.Equal("null", File.ReadAllText(preserved));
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
    public void DedicatedWheels_UseDefaultsForOldConfigsButRetainEditedAndEmptyCatalogs()
    {
        var config = Load("""{"Language":"zh-CN","EnvUpdate":{"PypiMirror":"https://example.com/simple"}}""");
        var service = new ConfigService(_root);
        var defaults = WheelCatalog.For(config.EnvUpdate);
        Assert.NotEmpty(defaults);
        Assert.Equal("system", config.Theme);

        config.Theme = "dark";
        config.EnvUpdate.SpecialWheels =
        [
            new WheelCatalogEntry
            {
                DisplayName = "Custom",
                ArchRules =
                [
                    new WheelArchRule { Arch = "gfx1201", Spec = @"D:\local wheels\custom.whl" },
                    new WheelArchRule { GhRepo = "example/wheels", Tag = "v1", AssetMatch = "cp312", UseGhMirror = true },
                ],
            },
        ];
        service.Save(config);
        var restored = service.Load();
        var wheel = Assert.Single(WheelCatalog.For(restored.EnvUpdate));
        Assert.Equal(@"D:\local wheels\custom.whl", wheel.ResolveFor("GFX1201")!.Spec);
        var fallback = wheel.ResolveFor(null)!;
        Assert.Equal(("example/wheels", "v1", "cp312", true), (fallback.GhRepo, fallback.Tag, fallback.AssetMatch, fallback.UseGhMirror));
        Assert.Equal("dark", restored.Theme);
        Assert.Equal("zh-CN", restored.Language);

        restored.EnvUpdate.SpecialWheels!.Clear();
        service.Save(restored);
        Assert.Empty(WheelCatalog.For(service.Load().EnvUpdate));
        Assert.NotEmpty(defaults);
    }

    [Fact]
    public void DedicatedWheels_ExternalCatalogKeepsLegacyFixedSpecAndArchitectureOverrides()
    {
        Directory.CreateDirectory(_root);
        var external = Path.Combine(_root, WheelCatalog.ExternalFileName);
        File.WriteAllText(external, """
            {"version":4,"wheels":[{"displayName":"Test","spec":"example==1.2",
             "archRules":[{"arch":"gfx1201","ghRepo":"example/wheels"},null]}]}
            """);

        var catalog = WheelCatalog.Load(external);
        Assert.True(catalog.FromExternalFile);
        var wheel = Assert.Single(catalog.Wheels);
        Assert.Equal("example/wheels", wheel.ResolveFor("gfx1201")!.GhRepo);
        Assert.Equal("example==1.2", wheel.ResolveFor("gfx1100")!.Spec);
        Assert.Equal(2, wheel.Sources().Count());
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
