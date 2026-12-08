using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.UI;

namespace Sparxie.Desktop.Services;

/// <summary>
/// 背景图主题色与亮度分析：取整张图的平均色（保留色相、固定饱和度 0.6、明度限制在可读区间），
/// 同时计算平均相对亮度，为浅色/高亮度自定义背景提供遮罩强度与满足 WCAG 对比度的前景配色。
/// </summary>
public static class AccentColorExtractor
{
    public static readonly Color Fallback = Color.FromArgb(0xFF, 0x5B, 0x8D, 0xEF);
    public static readonly Color DarkInk = Color.FromArgb(0xFF, 0x14, 0x16, 0x1A);
    public static readonly Color WarmDarkInk = Color.FromArgb(0xFF, 0x2B, 0x21, 0x18);
    public static readonly Color WhiteInk = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);

    /// <summary>平均色饱和度低于此值视为无彩色（纯灰/黑白图），色相无意义，回退默认色。</summary>
    private const double AchromaticSaturation = 0.05;

    private const double MinAccentValue = 0.35;
    private const double MaxAccentValue = 0.72;
    private const double BrightBackgroundLuminance = 0.62;
    private const double ScrimStartLuminance = 0.55;
    private const double ScrimFullLuminance = 0.90;
    private const double MaxBrightScrimOpacity = 0.85;

    public sealed record Analysis(Color Accent, double AverageLuminance, bool IsBrightBackground, double ScrimOpacity);

    public sealed record StartButtonPalette(
        Color Background,
        Color Hover,
        Color Pressed,
        Color Foreground,
        Color HoverForeground,
        Color PressedForeground);

    public static Analysis DefaultAnalysis { get; } = new(Fallback, 0, false, 0);

    public static async Task<Color> ExtractAsync(string path) =>
        (await ExtractAnalysisAsync(path).ConfigureAwait(false)).Accent;

    public static async Task<Analysis> ExtractAnalysisAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var transform = new BitmapTransform
            {
                ScaledWidth = 96,
                ScaledHeight = 96,
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            var pixels = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.ColorManageToSRgb);
            return AnalyzePixels(pixels.DetachPixelData());
        }
        catch
        {
            return DefaultAnalysis;
        }
    }

    public static Analysis AnalyzePixels(ReadOnlySpan<byte> bgra)
    {
        long b = 0, g = 0, r = 0;
        var count = bgra.Length / 4;
        if (count == 0)
        {
            return DefaultAnalysis;
        }

        double luminanceSum = 0;
        for (var i = 0; i + 3 < bgra.Length; i += 4)
        {
            var pb = bgra[i];
            var pg = bgra[i + 1];
            var pr = bgra[i + 2];
            b += pb;
            g += pg;
            r += pr;
            luminanceSum += RelativeLuminance(pr, pg, pb);
        }

        var (h, s, v) = ToHsv((byte)(r / count), (byte)(g / count), (byte)(b / count));
        var accent = s < AchromaticSaturation
            ? Fallback
            : FromHsv(h, 0.6, Math.Clamp(v, MinAccentValue, MaxAccentValue));
        var avgLuminance = luminanceSum / count;
        return new Analysis(
            accent,
            avgLuminance,
            avgLuminance >= BrightBackgroundLuminance,
            ComputeBrightScrimOpacity(avgLuminance));
    }

    public static double ComputeBrightScrimOpacity(double averageLuminance) =>
        averageLuminance <= ScrimStartLuminance
            ? 0
            : Math.Clamp((averageLuminance - ScrimStartLuminance) / (ScrimFullLuminance - ScrimStartLuminance), 0, 1) * MaxBrightScrimOpacity;

    public static double RelativeLuminance(Color color) => RelativeLuminance(color.R, color.G, color.B);

    private static double RelativeLuminance(byte r, byte g, byte b)
    {
        static double Linear(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b);
    }

    public static double ContrastRatio(Color a, Color b)
    {
        var la = RelativeLuminance(a);
        var lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>在白字与深色字之间选择对比度更高的前景色；若落在中间亮度死区，轻压底色明度以保证达到目标对比度。</summary>
    public static (Color Background, Color Foreground) EnsureReadablePair(Color background, double minContrast = 4.5, Color? darkInk = null)
    {
        var dark = darkInk ?? DarkInk;
        var whiteContrast = ContrastRatio(background, WhiteInk);
        var darkContrast = ContrastRatio(background, dark);
        var bestInk = whiteContrast >= darkContrast ? WhiteInk : dark;
        if (Math.Max(whiteContrast, darkContrast) >= minContrast)
        {
            return (background, bestInk);
        }

        var (h, s, v) = ToHsv(background.R, background.G, background.B);
        var adjusted = background;
        while (v > 0.15 && ContrastRatio(adjusted, WhiteInk) < minContrast)
        {
            v = Math.Max(0.15, v - 0.04);
            adjusted = FromHsv(h, s, v);
        }

        return (adjusted, WhiteInk);
    }

    /// <summary>
    /// 启动按钮配色：暗/常规背景保持柔色胶囊配深字；浅色/高亮度背景切为更深饱和的胶囊，避免浅按钮融进白色壁纸。
    /// 每个交互态均保证文字满足 WCAG AA 对比度。
    /// </summary>
    public static StartButtonPalette ComputeStartButtonPalette(Color accent, bool isBrightBackground)
    {
        var (normal, hover, pressed) = isBrightBackground
            ? (
                EnsureReadablePair(WithSv(accent, 0.65, 0.56), 4.5, DarkInk),
                EnsureReadablePair(WithSv(accent, 0.68, 0.48), 4.5, DarkInk),
                EnsureReadablePair(WithSv(accent, 0.70, 0.40), 4.5, DarkInk))
            : (
                EnsureReadablePair(WithSv(accent, 0.42, 0.97), 4.5, WarmDarkInk),
                EnsureReadablePair(WithSv(accent, 0.52, 0.90), 4.5, WarmDarkInk),
                EnsureReadablePair(WithSv(accent, 0.58, 0.80), 4.5, WarmDarkInk));

        return new StartButtonPalette(
            normal.Background,
            hover.Background,
            pressed.Background,
            normal.Foreground,
            hover.Foreground,
            pressed.Foreground);
    }

    /// <summary>保留颜色的色相，重设饱和度与明度（官方启动器的“开始游戏”按钮是该游戏色相的浅色/柔色填充）。</summary>
    public static Color WithSv(Color color, double s, double v)
    {
        var (h, _, _) = ToHsv(color.R, color.G, color.B);
        return FromHsv(h, s, v);
    }

    private static (double H, double S, double V) ToHsv(byte r, byte g, byte b)
    {
        double rf = r / 255.0, gf = g / 255.0, bf = b / 255.0;
        var max = Math.Max(rf, Math.Max(gf, bf));
        var min = Math.Min(rf, Math.Min(gf, bf));
        var d = max - min;
        double h = 0;
        if (d > 0)
        {
            h = max == rf ? 60 * (((gf - bf) / d) % 6)
                : max == gf ? 60 * (((bf - rf) / d) + 2)
                : 60 * (((rf - gf) / d) + 4);
            if (h < 0)
            {
                h += 360;
            }
        }

        return (h, max <= 0 ? 0 : d / max, max);
    }

    private static Color FromHsv(double h, double s, double v)
    {
        var c = v * s;
        var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        var m = v - c;
        var (r, g, b) = (int)(h / 60) switch
        {
            0 => (c, x, 0.0),
            1 => (x, c, 0.0),
            2 => (0.0, c, x),
            3 => (0.0, x, c),
            4 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return Color.FromArgb(0xFF, (byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }
}
