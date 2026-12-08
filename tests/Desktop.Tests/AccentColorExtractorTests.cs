using Sparxie.Desktop.Services;
using Windows.UI;

namespace Desktop.Tests;

public sealed class AccentColorExtractorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sparxie-accent-" + Guid.NewGuid().ToString("N"));

    public AccentColorExtractorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>生成 2×2 未压缩 24 位 BMP，避免测试引入任何外部图片资产或图形库。</summary>
    private string WriteSolidBmp(string name, byte r, byte g, byte b)
    {
        var path = Path.Combine(_dir, name);
        const int width = 2, height = 2;
        const int rowStride = 8; // 每行 6 字节像素 + 2 字节 4 字节对齐填充
        const int pixelBytes = rowStride * height;
        var data = new byte[54 + pixelBytes];

        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BitConverter.TryWriteBytes(data.AsSpan(2, 4), data.Length);
        BitConverter.TryWriteBytes(data.AsSpan(10, 4), 54);
        BitConverter.TryWriteBytes(data.AsSpan(14, 4), 40);
        BitConverter.TryWriteBytes(data.AsSpan(18, 4), width);
        BitConverter.TryWriteBytes(data.AsSpan(22, 4), height);
        BitConverter.TryWriteBytes(data.AsSpan(26, 2), (short)1);
        BitConverter.TryWriteBytes(data.AsSpan(28, 2), (short)24);
        BitConverter.TryWriteBytes(data.AsSpan(34, 4), pixelBytes);

        for (var y = 0; y < height; y++)
        {
            var row = 54 + y * rowStride;
            for (var x = 0; x < width; x++)
            {
                data[row + x * 3] = b;
                data[row + x * 3 + 1] = g;
                data[row + x * 3 + 2] = r;
            }
        }

        File.WriteAllBytes(path, data);
        return path;
    }

    private static (double H, double S, double V) ToHsv(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var d = max - min;
        double h = 0;
        if (d > 0)
        {
            h = max == r ? 60 * (((g - b) / d) % 6)
                : max == g ? 60 * (((b - r) / d) + 2)
                : 60 * (((r - g) / d) + 4);
            if (h < 0)
            {
                h += 360;
            }
        }

        return (h, max <= 0 ? 0 : d / max, max);
    }

    [Theory]
    [InlineData(255, 0, 0, 0)]
    [InlineData(0, 255, 0, 120)]
    [InlineData(0, 0, 255, 240)]
    [InlineData(0, 255, 255, 180)]
    public async Task 纯色图提取保留色相并将饱和度规整为0_6(byte r, byte g, byte b, double expectedHue)
    {
        var path = WriteSolidBmp($"solid-{r}-{g}-{b}.bmp", r, g, b);

        var accent = await AccentColorExtractor.ExtractAsync(path);
        var (h, s, v) = ToHsv(accent);

        Assert.Equal(0xFF, accent.A);
        Assert.InRange(Math.Min(Math.Abs(h - expectedHue), 360 - Math.Abs(h - expectedHue)), 0, 2.5);
        Assert.InRange(s, 0.58, 0.62);
        Assert.InRange(v, 0.70, 0.74);
    }

    [Fact]
    public async Task 暗图得暗色_亮图得亮色_保留明度不刺眼()
    {
        var dark = await AccentColorExtractor.ExtractAsync(WriteSolidBmp("dark.bmp", 0, 0, 80));
        var bright = await AccentColorExtractor.ExtractAsync(WriteSolidBmp("bright.bmp", 0, 0, 240));

        var (_, darkS, darkV) = ToHsv(dark);
        var (_, brightS, brightV) = ToHsv(bright);

        Assert.InRange(darkS, 0.57, 0.63);
        Assert.InRange(brightS, 0.57, 0.63);
        Assert.InRange(darkV, 0.33, 0.37);
        Assert.InRange(brightV, 0.70, 0.74);
        Assert.True(darkV < brightV);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(128, 128, 128)]
    [InlineData(255, 255, 255)]
    public async Task 纯灰黑白无彩色图回退默认主题色(byte r, byte g, byte b)
    {
        var accent = await AccentColorExtractor.ExtractAsync(WriteSolidBmp($"gray-{r}.bmp", r, g, b));

        Assert.Equal(AccentColorExtractor.Fallback, accent);
    }

    [Fact]
    public async Task 缺失空文件或损坏内容回退默认主题色()
    {
        var empty = Path.Combine(_dir, "empty.png");
        File.WriteAllBytes(empty, []);
        var corrupt = Path.Combine(_dir, "corrupt.png");
        File.WriteAllText(corrupt, "not an image");

        Assert.Equal(AccentColorExtractor.Fallback, await AccentColorExtractor.ExtractAsync(Path.Combine(_dir, "missing.png")));
        Assert.Equal(AccentColorExtractor.Fallback, await AccentColorExtractor.ExtractAsync(empty));
        Assert.Equal(AccentColorExtractor.Fallback, await AccentColorExtractor.ExtractAsync(corrupt));
    }

    [Theory]
    [InlineData(240, 60, 60, 0)]
    [InlineData(240, 240, 60, 60)]
    [InlineData(60, 240, 60, 120)]
    [InlineData(60, 240, 240, 180)]
    [InlineData(60, 60, 240, 240)]
    [InlineData(240, 60, 240, 300)]
    public void WithSv跨六色相区间保留色相并重设饱和度与明度(byte r, byte g, byte b, double expectedHue)
    {
        var soft = AccentColorExtractor.WithSv(Color.FromArgb(0xFF, r, g, b), 0.42, 0.97);
        var (h, s, v) = ToHsv(soft);

        Assert.Equal(0xFF, soft.A);
        Assert.InRange(Math.Min(Math.Abs(h - expectedHue), 360 - Math.Abs(h - expectedHue)), 0, 2.5);
        Assert.InRange(s, 0.40, 0.44);
        Assert.InRange(v, 0.95, 0.99);
    }
}
