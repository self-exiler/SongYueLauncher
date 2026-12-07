using Windows.UI;

namespace ComfyUiRocmLauncher.GUI.Helpers;

/// <summary>
/// 深底控制台的 ANSI 调色板：默认色、标准 8 色（30-37）与高亮 8 色（90-97）。
/// </summary>
public static class AnsiColors
{
    private const string DefaultColor = "default";

    /// <summary>高亮色向白混合的比例（终端 90-97 的视觉表现）。</summary>
    private const double BrightenAmount = 0.32;

    private static readonly Dictionary<string, uint> Palette = new(StringComparer.Ordinal)
    {
        [DefaultColor] = 0xFFE8E8E8,
        ["black"] = 0xFF9A9A9A,
        ["red"] = 0xFFFF99A4,
        ["green"] = 0xFF6CCB5F,
        ["yellow"] = 0xFFFCE100,
        ["blue"] = 0xFF76B9ED,
        ["magenta"] = 0xFFD16D9E,
        ["cyan"] = 0xFF4CC2FF,
        ["white"] = 0xFFE8E8E8,
    };

    private static readonly Dictionary<string, Color> Colors = Build();

    public static Color For(string color) =>
        Colors.TryGetValue(color, out var value) ? value : Colors[DefaultColor];

    private static Dictionary<string, Color> Build()
    {
        var colors = new Dictionary<string, Color>(StringComparer.Ordinal);
        foreach (var (name, argb) in Palette)
        {
            colors[name] = Create(argb);
            if (name == DefaultColor) continue;
            colors["bright-" + name] = Create(Brighten(argb));
        }
        return colors;
    }

    private static Color Create(uint argb) =>
        Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private static uint Brighten(uint argb)
    {
        byte Blend(byte channel) => (byte)(channel + (255 - channel) * BrightenAmount);
        return ((uint)(byte)(argb >> 24) << 24)
            | ((uint)Blend((byte)(argb >> 16)) << 16)
            | ((uint)Blend((byte)(argb >> 8)) << 8)
            | Blend((byte)argb);
    }
}
