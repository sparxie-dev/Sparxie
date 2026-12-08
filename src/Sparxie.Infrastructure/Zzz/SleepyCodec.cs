using System.Text;
using Sparxie.Infrastructure.Configuration;

namespace Sparxie.Infrastructure.Zzz;

/// <summary>
/// 绝区零 LocalStorage（GENERAL_DATA.bin / USD_&lt;uid&gt;.bin）的 Sleepy BinaryFormatter + XOR 编解码。
/// 协议格式对齐 ZZZConfigManager/Sleepy.cs（CollapseLauncher/Collapse#466）。
/// </summary>
public static class SleepyCodec
{
    public static ReadOnlySpan<byte> LocalStorageMagic =>
    [
        85, 110, 209, 150, 116, 209, 131, 206, 149, 110, 103, 105, 110, 208, 181,
        46, 71, 208, 176, 109, 101, 206, 159, 98, 106, 101, 209, 129, 116,
    ];

    // BinaryFormatter 单字符串对象固定头部：SerializedStreamHeader + Object(1) + BinaryReference(-1)
    // + String(1) + Single(0) + ObjectString(6) + ObjectId(1)
    private static ReadOnlySpan<byte> Header =>
    [
        0x00,
        0x01, 0x00, 0x00, 0x00,
        0xFF, 0xFF, 0xFF, 0xFF,
        0x01, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x06,
        0x01, 0x00, 0x00, 0x00,
    ];

    private const byte MessageEnd = 0x0B;
    private const int MaxEncodedPayloadBytes = 64 * 1024 * 1024;

    public static string ReadString(string filePath) => ReadString(filePath, LocalStorageMagic);

    public static string ReadString(string filePath, ReadOnlySpan<byte> magic)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"找不到配置文件：{filePath}", filePath);
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return ReadString(stream, magic);
    }

    public static string ReadString(Stream stream, ReadOnlySpan<byte> magic)
    {
        if (magic.IsEmpty)
        {
            throw new ArgumentException("Magic 不能为空。", nameof(magic));
        }

        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        Span<byte> header = stackalloc byte[Header.Length];
        if (reader.Read(header) != header.Length || !header.SequenceEqual(Header))
        {
            throw new InvalidDataException("Sleepy BinaryFormatter 头部校验失败。");
        }

        var length = reader.Read7BitEncodedInt();
        if (length < 0
            || length > MaxEncodedPayloadBytes
            || (stream.CanSeek && length > stream.Length - stream.Position))
        {
            throw new InvalidDataException($"Sleepy 数据长度非法：{length}");
        }

        var decoded = new byte[length];
        var decodedCount = DecodePayload(magic, reader, length, decoded);

        if (reader.ReadByte() != MessageEnd)
        {
            throw new InvalidDataException("Sleepy BinaryFormatter 尾部校验失败。");
        }

        return Encoding.UTF8.GetString(decoded, 0, decodedCount);
    }

    public static void WriteString(string filePath, string content) =>
        WriteString(filePath, content, LocalStorageMagic);

    public static void WriteString(string filePath, string content, ReadOnlySpan<byte> magic)
    {
        using var buffer = new MemoryStream();
        WriteString(buffer, content, magic);
        AtomicFile.WriteAllBytesAtomic(filePath, buffer.ToArray());
    }

    public static void WriteString(Stream stream, string content, ReadOnlySpan<byte> magic)
    {
        if (magic.IsEmpty)
        {
            throw new ArgumentException("Magic 不能为空。", nameof(magic));
        }

        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Header);

        var plain = Encoding.UTF8.GetBytes(content);
        // 遇到 magic 高两位为 0xC0 的字节时会额外插入 1 字节标志位，编码后最多翻倍。
        var encoded = new byte[plain.Length * 2];
        var encodedCount = EncodePayload(magic, plain, encoded);

        writer.Write7BitEncodedInt(encodedCount);
        writer.Write(encoded, 0, encodedCount);
        writer.Write(MessageEnd);
    }

    private static int DecodePayload(ReadOnlySpan<byte> magic, BinaryReader reader, int length, byte[] output)
    {
        var shiftNext = false;
        var outIndex = 0;

        for (var i = 0; i < length; i++)
        {
            var m = magic[i % magic.Length];
            var ch = (byte)(reader.ReadByte() ^ m);

            if ((m & 0xC0) == 0xC0)
            {
                shiftNext = ch != 0;
            }
            else
            {
                if (shiftNext)
                {
                    ch = unchecked((byte)(ch + 0x40));
                    shiftNext = false;
                }

                output[outIndex++] = ch;
            }
        }

        return outIndex;
    }

    private static int EncodePayload(ReadOnlySpan<byte> magic, ReadOnlySpan<byte> plain, byte[] encoded)
    {
        var outIndex = 0;
        var keyIndex = 0;

        for (var j = 0; j < plain.Length; j++)
        {
            var m = magic[keyIndex % magic.Length];
            var ch = plain[j];
            if ((m & 0xC0) == 0xC0)
            {
                byte flag = 0;
                if (ch > 0x40)
                {
                    ch = unchecked((byte)(ch - 0x40));
                    flag = 1;
                }

                encoded[outIndex++] = (byte)(flag ^ m);
                m = magic[++keyIndex % magic.Length];
            }

            encoded[outIndex++] = (byte)(ch ^ m);
            keyIndex++;
        }

        return outIndex;
    }
}
