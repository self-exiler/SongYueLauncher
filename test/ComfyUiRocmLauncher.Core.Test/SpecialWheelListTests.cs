using System.Text.Json;
using ComfyUiRocmLauncher.Core.Models;
using ComfyUiRocmLauncher.Core.Services;

namespace ComfyUiRocmLauncher.Core.Test;

public class SpecialWheelListTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "special-wheels-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Archs_WildcardPrefixAndNullScopeBehaveAsExpected()
    {
        var rdna2 = new WheelCatalogEntry { Archs = "gfx103*" };
        Assert.True(rdna2.MatchesArch("gfx1030"));
        Assert.True(rdna2.MatchesArch("gfx1031"));
        Assert.True(rdna2.MatchesArch("gfx1032"));
        Assert.True(rdna2.MatchesArch("gfx1034"));
        Assert.False(rdna2.MatchesArch("gfx1100"));
        Assert.False(rdna2.MatchesArch("gfx1201"));
        Assert.False(rdna2.MatchesArch(null));

        var all1 = new WheelCatalogEntry { Archs = null };
        var all2 = new WheelCatalogEntry { Archs = "  " };
        var all3 = new WheelCatalogEntry { Archs = "*" };
        Assert.True(all1.MatchesArch("gfx1100"));
        Assert.True(all2.MatchesArch(null));
        Assert.True(all3.MatchesArch("gfx803"));

        var multi = new WheelCatalogEntry { Archs = "gfx1030, gfx1100" };
        Assert.True(multi.MatchesArch("gfx1100"));
        Assert.True(multi.MatchesArch("gfx1030"));
        Assert.False(multi.MatchesArch("gfx1031"));
    }

    [Fact]
    public void ResolveFor_PrefersExactThenLongestWildcardThenStar()
    {
        var entry = new WheelCatalogEntry
        {
            ArchRules = new List<WheelArchRule>
            {
                new() { Arch = "gfx103*", GhRepo = "owner/wild" },
                new() { Arch = "gfx1030", GhRepo = "owner/exact" },
                new() { Arch = "*", GhRepo = "owner/any" },
            },
        };

        Assert.Equal("owner/exact", entry.ResolveFor("gfx1030")!.GhRepo);
        Assert.Equal("owner/wild", entry.ResolveFor("gfx1031")!.GhRepo);
        Assert.Equal("owner/any", entry.ResolveFor("gfx1100")!.GhRepo);
    }

    [Fact]
    public void BuiltinCatalog_IncludesComfyKitchenRdna2ForkMatchingInstallBat()
    {
        // 对齐 install.bat：arch:~0,6=="gfx103" → 安装 patientx/comfy-kitchen（win_amd64，--no-deps --force-reinstall，失败仅警告）
        var entry = WheelCatalog.Instance.Wheels.Single(w => w.Key == "comfy-kitchen-rdna2");
        Assert.True(entry.Optional);
        Assert.True(entry.ForceReinstall);
        Assert.True(entry.MatchesArch("gfx1030"));
        Assert.True(entry.MatchesArch("gfx1031"));
        Assert.True(entry.MatchesArch("gfx1034"));
        Assert.False(entry.MatchesArch("gfx1100"));
        Assert.False(entry.MatchesArch("gfx1201"));

        var rule = entry.ResolveFor("gfx1030");
        Assert.NotNull(rule);
        Assert.Equal("patientx/comfy-kitchen", rule!.GhRepo);
        Assert.Equal("win_amd64", rule.AssetMatch);
        Assert.Null(rule.Tag); // 脚本取 releases/latest
        Assert.True(rule.UseGhMirror);
    }

    [Fact]
    public void FlattenEditableWheels_SplitsMultiRuleEntriesWithoutSharingReferences()
    {
        var flat = WheelService.FlattenEditableWheels(WheelCatalog.Instance.Wheels);

        Assert.Equal(flat.Count, flat.Select(f => f.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var item in flat)
        {
            if (item.Spec is not null) Assert.Empty(item.ArchRules);
            else Assert.Single(item.ArchRules);
        }

        // SageAttention 拆成 gfx1201 专用与通用两条
        var sage = flat.Where(w => w.Key.StartsWith("sageattention", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(2, sage.Count);
        Assert.Contains(sage, s => s.Archs == "gfx1201" &&
            s.ArchRules[0].GhRepo == "thehybrid1337/sageattention-rocm-gfx1201-win");
        Assert.Contains(sage, s => s.Archs is null &&
            s.ArchRules[0].GhRepo == "patientx/sageattention-autotune");

        // comfy-kitchen 展开后仍只在 gfx103* 生效
        var kitchen = flat.Single(w => w.Key == "comfy-kitchen-rdna2");
        Assert.Equal("gfx103*", kitchen.Archs);
        Assert.Null(kitchen.Spec);
        Assert.Equal("patientx/comfy-kitchen", kitchen.ArchRules[0].GhRepo);
        Assert.True(kitchen.MatchesArch("gfx1030"));
        Assert.False(kitchen.MatchesArch("gfx1100"));

        // 深拷贝：修改用户条目不影响全局内置清单
        kitchen.ArchRules[0].GhRepo = "modified/repo";
        var originalKitchen = WheelCatalog.Instance.Wheels.Single(w => w.Key == "comfy-kitchen-rdna2");
        Assert.Equal("patientx/comfy-kitchen", originalKitchen.ResolveFor("gfx1030")!.GhRepo);
    }

    [Fact]
    public void ConfigService_SpecialWheelsDistinguishesUninitializedFromEmptyList()
    {
        // 未配置（null）保持 null；用户删空后为空列表 []，重载不能把空列表当成未初始化再填回默认项
        var cfg = new AppConfig { ComfyUiDir = _tempDir };
        Assert.Null(cfg.EnvUpdate.SpecialWheels);
        new ConfigService(_tempDir).Save(cfg);
        Assert.Null(new ConfigService(_tempDir).Load().EnvUpdate.SpecialWheels);

        cfg.EnvUpdate.SpecialWheels = new List<WheelCatalogEntry>();
        new ConfigService(_tempDir).Save(cfg);
        var reloaded = new ConfigService(_tempDir).Load();
        Assert.NotNull(reloaded.EnvUpdate.SpecialWheels);
        Assert.Empty(reloaded.EnvUpdate.SpecialWheels!);
    }

    [Fact]
    public void ConfigService_SpecialWheelsRoundTripsCustomFields()
    {
        var cfg = new AppConfig
        {
            EnvUpdate = new EnvUpdateSettings
            {
                SpecialWheels = new List<WheelCatalogEntry>
                {
                    new()
                    {
                        Key = "my-kitchen",
                        DisplayName = "自定义 kitchen",
                        Optional = true,
                        ForceReinstall = true,
                        Archs = "gfx103*",
                        ArchRules = new List<WheelArchRule>
                        {
                            new() { Arch = "*", GhRepo = "patientx/comfy-kitchen", Tag = "v1.2", AssetMatch = "win_amd64", UseGhMirror = false },
                        },
                    },
                },
            },
        };
        new ConfigService(_tempDir).Save(cfg);
        var loaded = new ConfigService(_tempDir).Load().EnvUpdate.SpecialWheels!;
        var item = Assert.Single(loaded);
        Assert.Equal("my-kitchen", item.Key);
        Assert.Equal("gfx103*", item.Archs);
        Assert.True(item.Optional);
        Assert.True(item.ForceReinstall);
        Assert.Equal("v1.2", item.ArchRules[0].Tag);
        Assert.False(item.ArchRules[0].UseGhMirror);

        // JSON 里混入 null 元素时 OnDeserialized 清理掉，界面遍历不会空引用
        var dirty = JsonSerializer.Deserialize<AppConfig>("""{"EnvUpdate":{"SpecialWheels":[null]}}""");
        Assert.NotNull(dirty!.EnvUpdate.SpecialWheels);
        Assert.Empty(dirty.EnvUpdate.SpecialWheels!);
    }
}
