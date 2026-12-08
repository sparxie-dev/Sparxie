using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Sparxie.Infrastructure.Update;

/// <summary>多源下载器：支持 HTTP Range 断点续传、SHA-256 校验与镜像自动故障转移。</summary>
public sealed class PackageDownloader
{
    private readonly HttpClient _httpClient;
    private readonly Action<string>? _log;

    public PackageDownloader(HttpClient? httpClient = null, Action<string>? log = null)
    {
        _httpClient = httpClient ?? MultiSourceUpdateClient.CreateDefaultHttpClient();
        _log = log;
    }

    public async Task<string> DownloadWithFailoverAsync(
        string originalUrl,
        string destinationFilePath,
        long expectedSize,
        string expectedSha256,
        IReadOnlyList<UpdateMirrorInfo> mirrors,
        UpdateSourcePreference sourcePreference,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var parentDir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        if (File.Exists(destinationFilePath))
        {
            progress?.Report(new UpdateProgress(UpdateState.Verifying, expectedSize, expectedSize, "正在校验已缓存文件…"));
            if (await VerifySha256Async(destinationFilePath, expectedSha256, cancellationToken).ConfigureAwait(false))
            {
                return destinationFilePath;
            }

            TryDeleteFile(destinationFilePath);
        }

        var partPath = destinationFilePath + ".part";
        List<Exception>? errors = null;

        foreach (var (name, url) in BuildCandidateUrls(originalUrl, mirrors, sourcePreference))
        {
            try
            {
                _log?.Invoke($"尝试下载更新（{name}）：{url}");
                await DownloadSingleAsync(url, partPath, expectedSize, progress, cancellationToken).ConfigureAwait(false);

                progress?.Report(new UpdateProgress(UpdateState.Verifying, expectedSize, expectedSize, "正在校验文件完整性…"));
                if (!await VerifySha256Async(partPath, expectedSha256, cancellationToken).ConfigureAwait(false))
                {
                    TryDeleteFile(partPath);
                    throw new InvalidDataException($"文件校验失败（SHA-256 不匹配，源：{name}）。");
                }

                File.Move(partPath, destinationFilePath, overwrite: true);
                return destinationFilePath;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"下载源 {name} 失败：{ex.Message}");
                errors ??= [];
                errors.Add(ex);
            }
        }

        throw new AggregateException("所有下载源均失败，请稍后重试或前往发布页手动下载。", errors ?? []);
    }

    internal static IReadOnlyList<(string Name, string Url)> BuildCandidateUrls(
        string originalUrl,
        IReadOnlyList<UpdateMirrorInfo> mirrors,
        UpdateSourcePreference preference)
    {
        var result = new List<(string Name, string Url)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string name, string url)
        {
            if (seen.Add(url))
            {
                result.Add((name, url));
            }
        }

        if (preference == UpdateSourcePreference.GitHub)
        {
            Add("GitHub", originalUrl);
        }

        var ordered = (mirrors.Count > 0 ? mirrors : UpdateConstants.DefaultMirrors).OrderBy(m => m.Priority);
        foreach (var mirror in ordered)
        {
            Add(string.IsNullOrWhiteSpace(mirror.Name) ? mirror.Id : mirror.Name, mirror.BuildUrl(originalUrl));
        }

        Add("GitHub", originalUrl);
        return result;
    }

    private async Task DownloadSingleAsync(
        string url,
        string partPath,
        long expectedSize,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        long existingBytes = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        if (expectedSize > 0 && existingBytes > expectedSize)
        {
            TryDeleteFile(partPath);
            existingBytes = 0;
        }

        if (expectedSize > 0 && existingBytes == expectedSize)
        {
            progress?.Report(new UpdateProgress(UpdateState.Downloading, existingBytes, expectedSize, "正在下载更新…"));
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existingBytes > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingBytes, null);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        // 416 表示本地 .part 超出远端长度，删掉后交给外层重试。
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            TryDeleteFile(partPath);
            throw new IOException("断点续传偏移无效，已重置缓存。");
        }

        response.EnsureSuccessStatusCode();

        var isPartial = response.StatusCode == HttpStatusCode.PartialContent && existingBytes > 0;
        var totalBytes = expectedSize > 0
            ? expectedSize
            : response.Content.Headers.ContentRange?.Length
              ?? (response.Content.Headers.ContentLength is { } len ? (isPartial ? existingBytes + len : len) : 0);

        await using var fileStream = new FileStream(
            partPath,
            isPartial ? FileMode.OpenOrCreate : FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            65536,
            useAsync: true);

        long downloaded = 0;
        if (isPartial)
        {
            fileStream.Seek(existingBytes, SeekOrigin.Begin);
            downloaded = existingBytes;
        }

        await using var networkStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[65536];
        var lastReportTick = Environment.TickCount64;
        progress?.Report(new UpdateProgress(UpdateState.Downloading, downloaded, totalBytes, "正在下载更新…"));

        int read;
        while ((read = await networkStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            downloaded += read;

            var now = Environment.TickCount64;
            if (now - lastReportTick >= 100)
            {
                lastReportTick = now;
                progress?.Report(new UpdateProgress(UpdateState.Downloading, downloaded, totalBytes, "正在下载更新…"));
            }
        }

        await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        progress?.Report(new UpdateProgress(UpdateState.Downloading, downloaded, totalBytes > 0 ? totalBytes : downloaded, "正在下载更新…"));
    }

    public static async Task<bool> VerifySha256Async(string filePath, string expectedSha256, CancellationToken cancellationToken = default)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
        return string.Equals(Convert.ToHexStringLower(hash), expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static string ComputeSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清理失败不掩盖主流程
        }
    }
}
