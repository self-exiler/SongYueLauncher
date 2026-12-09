using Windows.UI;

namespace ComfyUiRocmLauncher.GUI.Helpers;

/// <summary>
/// 为深浅界面分别提供可读的 ANSI 标准与高亮色。
/// </summary>
public static class AnsiColors
{
    private static readonly Dictionary<string, Color> Dark = Build(new()
    {
        ["black"] = 0xFF9A9A9A,
        ["red"] = 0xFFFF99A4,
        ["green"] = 0xFF6CCB5F,
        ["yellow"] = 0xFFFCE100,
        ["blue"] = 0xFF76B9ED,
        ["magenta"] = 0xFFD16D9E,
        ["cyan"] = 0xFF4CC2FF,
        ["white"] = 0xFFE8E8E8,
    }, 255);

    private static readonly Dictionary<string, Color> Light = Build(new()
    {
        ["black"] = 0xFF383838,
        ["red"] = 0xFFA4262C,
        ["green"] = 0xFF0F6528,
        ["yellow"] = 0xFF755100,
        ["blue"] = 0xFF00589B,
        ["magenta"] = 0xFF842677,
        ["cyan"] = 0xFF006471,
        ["white"] = 0xFF595959,
    }, 0);

    public static bool TryGet(string color, bool isLight, out Color value) =>
        (isLight ? Light : Dark).TryGetValue(color, out value);

    private static Dictionary<string, Color> Build(Dictionary<string, uint> palette, byte highlightTarget)
    {
        var colors = new Dictionary<string, Color>(StringComparer.Ordinal);
        foreach (var (name, argb) in palette)
        {
            colors[name] = Create(argb);
            colors["bright-" + name] = Color.FromArgb(255, Mix((byte)(argb >> 16)), Mix((byte)(argb >> 8)), Mix((byte)argb));
        }
        return colors;

        byte Mix(byte channel) => (byte)(channel + (highlightTarget - channel) * 0.32);
    }

    private static Color Create(uint argb) =>
        Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
