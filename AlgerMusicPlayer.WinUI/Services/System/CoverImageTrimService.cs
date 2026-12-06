using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace AlgerMusicPlayer.WinUI.Services.System;

/// <summary>
/// 专辑封面纯白扫描边自动裁切与按 URL 缓存服务（对齐交接文档 5.1：仅在后台线程执行一次并落盘缓存，严禁每帧重算）
/// </summary>
public sealed class CoverImageTrimService
{
    private readonly HttpClient _httpClient;
    private readonly string _cacheDir;
    private readonly ConcurrentDictionary<string, string> _resultCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<string>> _inflight = new(StringComparer.OrdinalIgnoreCase);

    public CoverImageTrimService(ConfigService configService)
    {
        _cacheDir = Path.Combine(configService.CacheDirectory, "TrimmedCovers");
        Directory.CreateDirectory(_cacheDir);
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36");
    }

    /// <summary>
    /// 异步检测并裁切封面纯白扫描边；若无需裁切或为极简白底封面则返回原 URL，若成功裁切则返回本地缓存路径
    /// </summary>
    public Task<string> GetTrimmedCoverOrOriginalAsync(string? coverUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(coverUrl)) return Task.FromResult(string.Empty);
        var trimmed = coverUrl.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(trimmed);
        }

        if (_resultCache.TryGetValue(trimmed, out var cached))
        {
            return Task.FromResult(cached);
        }

        return _inflight.GetOrAdd(trimmed, key => ProcessCoverCoreAsync(key, ct));
    }

    private async Task<string> ProcessCoverCoreAsync(string url, CancellationToken ct)
    {
        try
        {
            var hash = ComputeShortHash(url);
            var trimmedFile = Path.Combine(_cacheDir, $"{hash}.jpg");
            var noTrimMarker = Path.Combine(_cacheDir, $"{hash}.ok");

            if (File.Exists(trimmedFile))
            {
                _resultCache[url] = trimmedFile;
                return trimmedFile;
            }
            if (File.Exists(noTrimMarker))
            {
                _resultCache[url] = url;
                return url;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (url.Contains("bilivideo", StringComparison.OrdinalIgnoreCase) || url.Contains("hdslb", StringComparison.OrdinalIgnoreCase))
                req.Headers.Referrer = new Uri("https://www.bilibili.com/");
            else if (url.Contains("qq.com", StringComparison.OrdinalIgnoreCase) || url.Contains("gtimg.cn", StringComparison.OrdinalIgnoreCase))
                req.Headers.Referrer = new Uri("https://y.qq.com/");

            using var resp = await _httpClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return url;

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length < 512 || bytes.Length > 12 * 1024 * 1024)
            {
                _resultCache[url] = url;
                return url;
            }

            using var memStream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(memStream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            memStream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(memStream);
            uint width = decoder.PixelWidth;
            uint height = decoder.PixelHeight;
            if (width < 40 || height < 40 || width > 3000 || height > 3000)
            {
                _resultCache[url] = url;
                return url;
            }

            var pixelProvider = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                new BitmapTransform(),
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);
            var pixels = pixelProvider.DetachPixelData();

            var cropRect = DetectWhiteBorderCropRect(pixels, (int)width, (int)height);
            if (cropRect == null)
            {
                try { File.WriteAllText(noTrimMarker, "0"); } catch { }
                _resultCache[url] = url;
                return url;
            }

            var (cropX, cropY, cropW, cropH) = cropRect.Value;
            var croppedPixels = ExtractSubRegion(pixels, (int)width, cropX, cropY, cropW, cropH);

            var tempPath = trimmedFile + ".tmp";
            using (var fs = File.Open(tempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var ras = fs.AsRandomAccessStream())
            {
                var props = new BitmapPropertySet
                {
                    ["ImageQuality"] = new BitmapTypedValue(0.92f, Windows.Foundation.PropertyType.Single)
                };
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ras, props);
                encoder.SetPixelData(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Ignore,
                    (uint)cropW,
                    (uint)cropH,
                    96,
                    96,
                    croppedPixels);
                await encoder.FlushAsync();
            }

            File.Move(tempPath, trimmedFile, overwrite: true);
            _resultCache[url] = trimmedFile;
            return trimmedFile;
        }
        catch
        {
            return url;
        }
        finally
        {
            _inflight.TryRemove(url, out _);
        }
    }

    /// <summary>
    /// 按文档 5.1 算法检测四边纯白扫描边：
    /// 单像素纯白 R>=242 & G>=242 & B>=242 & A>=250；单行/列纯白占比>=96%；四边上限 8%；中心内缩 10% 近白占比>=80% 保护极简白底封面
    /// </summary>
    private static (int X, int Y, int W, int H)? DetectWhiteBorderCropRect(byte[] bgra, int width, int height)
    {
        static bool IsWhite(byte[] data, int idx) =>
            data[idx + 2] >= 242 && data[idx + 1] >= 242 && data[idx] >= 242 && data[idx + 3] >= 250;

        // 1. 极简白底封面保护：中心内缩 10% 区域采样，若本身近白占比 >= 80% 直接返回 null 不裁切
        int marginX = Math.Max(1, (int)(width * 0.10));
        int marginY = Math.Max(1, (int)(height * 0.10));
        int stepX = Math.Max(1, (width - 2 * marginX) / 48);
        int stepY = Math.Max(1, (height - 2 * marginY) / 48);
        int centerTotal = 0;
        int centerWhite = 0;
        for (int y = marginY; y < height - marginY; y += stepY)
        {
            int rowOff = y * width * 4;
            for (int x = marginX; x < width - marginX; x += stepX)
            {
                centerTotal++;
                if (IsWhite(bgra, rowOff + x * 4)) centerWhite++;
            }
        }
        if (centerTotal > 0 && (double)centerWhite / centerTotal >= 0.80)
        {
            return null;
        }

        int maxTrimX = Math.Max(1, (int)(width * 0.08));
        int maxTrimY = Math.Max(1, (int)(height * 0.08));

        bool IsWhiteRow(int y)
        {
            int rowOff = y * width * 4;
            int whiteCount = 0;
            for (int x = 0; x < width; x++)
            {
                if (IsWhite(bgra, rowOff + x * 4)) whiteCount++;
            }
            return (double)whiteCount / width >= 0.96;
        }

        bool IsWhiteCol(int x)
        {
            int whiteCount = 0;
            int colByteOff = x * 4;
            int stride = width * 4;
            for (int y = 0; y < height; y++)
            {
                if (IsWhite(bgra, y * stride + colByteOff)) whiteCount++;
            }
            return (double)whiteCount / height >= 0.96;
        }

        int top = 0;
        while (top < maxTrimY && IsWhiteRow(top)) top++;

        int bottom = 0;
        while (bottom < maxTrimY && IsWhiteRow(height - 1 - bottom)) bottom++;

        int left = 0;
        while (left < maxTrimX && IsWhiteCol(left)) left++;

        int right = 0;
        while (right < maxTrimX && IsWhiteCol(width - 1 - right)) right++;

        if (top == 0 && bottom == 0 && left == 0 && right == 0)
            return null;

        int newW = width - left - right;
        int newH = height - top - bottom;
        if (newW < width * 0.80 || newH < height * 0.80 || newW < 32 || newH < 32)
            return null;

        return (left, top, newW, newH);
    }

    private static byte[] ExtractSubRegion(byte[] src, int srcWidth, int cropX, int cropY, int cropW, int cropH)
    {
        var dst = new byte[cropW * cropH * 4];
        int srcStride = srcWidth * 4;
        int dstStride = cropW * 4;
        for (int row = 0; row < cropH; row++)
        {
            global::System.Buffer.BlockCopy(src, (cropY + row) * srcStride + cropX * 4, dst, row * dstStride, dstStride);
        }
        return dst;
    }

    private static string ComputeShortHash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes)[..24].ToLowerInvariant();
    }
}
