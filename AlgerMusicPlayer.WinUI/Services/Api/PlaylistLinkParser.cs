using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AlgerMusicPlayer.WinUI.Services.Api;

/// <summary>
/// 在线歌单分享链接与文案解析器（对齐交接文档 3.1/3.2：支持网易云 / QQ / 汽水 / 酷我，防中文粘连、精确参数名比对、短链逐跳与 HTML 全扫描）
/// </summary>
public static class PlaylistLinkParser
{
    public sealed record ParsedPlaylistLink(string Platform, string PlaylistId);

    // 严格仅匹配 ASCII URL 字符，避免把分享文案中的中文字符吃进 URL
    private static readonly Regex AsciiUrlRegex =
        new(@"https?://[A-Za-z0-9\-._~:/?#\[\]@!$&'()*+,;=%]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 无 https:// 前缀的已知音乐域名裸链提取
    private static readonly Regex BareMusicDomainUrlRegex =
        new(@"(?:music\.163\.com|y\.music\.163\.com|163cn\.tv|y\.qq\.com|c6\.y\.qq\.com|i\.y\.qq\.com|qishui\.douyin\.com|music\.douyin\.com|v\.douyin\.com|(?:www\.|m\.)?kuwo\.cn)/[A-Za-z0-9\-._~:/?#\[\]@!$&'()*+,;=%]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CustomSchemeRegex =
        new(@"(?:orpheus|qqmusic|luna)://[A-Za-z0-9\-._~:/?#\[\]@!$&'()*+,;=%]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PureDigitsRegex = new(@"^\d{5,}$", RegexOptions.Compiled);

    private const string MobileUserAgent =
        "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1";

    private const string DesktopUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";

    private static readonly HttpClient ManualRedirectClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    /// <summary>
    /// 从任意用户输入（纯歌单 ID、完整 URL、短链或带中文的 App 分享文案）解析出目标平台与歌单 ID
    /// </summary>
    public static async Task<ParsedPlaylistLink?> ResolveAsync(string? rawInput, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return null;
        var trimmed = rawInput.Trim();

        // 纯 >=5 位数字默认按网易云歌单 ID 处理
        if (PureDigitsRegex.IsMatch(trimmed))
        {
            return new ParsedPlaylistLink("netease", trimmed);
        }

        // 1. 提取文本中全部候选 URL（完整 http/https 链接、自定义协议链接、无协议已知域名裸链）
        var candidates = ExtractCandidateUrls(trimmed);

        // 2. 先对所有候选 URL 做零网络静态解析
        foreach (var candidate in candidates)
        {
            var direct = TryParseSingleUrl(candidate);
            if (direct != null) return direct;
        }

        // 3. 若未直接命中，对所有 HTTP(S) 候选 URL 做短链逐跳重定向与 HTML 全扫描
        foreach (var candidate in candidates)
        {
            if (!candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var expanded = await ResolveShortUrlAsync(candidate, MobileUserAgent, ct);
            if (expanded != null) return expanded;

            // 移动端 UA 未命中时回退桌面 UA 再试一次
            expanded = await ResolveShortUrlAsync(candidate, DesktopUserAgent, ct);
            if (expanded != null) return expanded;
        }

        return null;
    }

    public static List<string> ExtractCandidateUrls(string text)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddClean(string raw)
        {
            var cleaned = raw.Trim().TrimEnd('.', ',', ';', '!', '?', ')', ']', '}', '\'', '"');
            if (!string.IsNullOrWhiteSpace(cleaned) && seen.Add(cleaned))
            {
                result.Add(cleaned);
            }
        }

        foreach (Match m in AsciiUrlRegex.Matches(text))
            AddClean(m.Value);

        foreach (Match m in CustomSchemeRegex.Matches(text))
            AddClean(m.Value);

        foreach (Match m in BareMusicDomainUrlRegex.Matches(text))
        {
            // 若该裸链已被 http(s):// 提取过则跳过
            bool alreadyCovered = result.Any(u => u.EndsWith(m.Value, StringComparison.OrdinalIgnoreCase));
            if (!alreadyCovered)
            {
                AddClean("https://" + m.Value);
            }
        }

        return result;
    }

    /// <summary>
    /// 解析单条 URL 或自定义协议（严格使用精确参数名比对，绝不把 userid=/appid= 误当 id=）
    /// </summary>
    public static ParsedPlaylistLink? TryParseSingleUrl(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        var clean = rawUrl.Trim().TrimEnd('.', ',', ';', '!', '?', ')', ']', '}', '\'', '"');

        if (!Uri.TryCreate(clean, UriKind.Absolute, out var uri))
            return null;

        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.Host.ToLowerInvariant();
        var pathAndFrag = uri.AbsolutePath + uri.Fragment;
        var pathLower = pathAndFrag.ToLowerInvariant();
        var allParams = ParseExactQueryAndFragmentParams(uri);

        // 1. 网易云音乐（163.com / music.163 / orpheus://）
        if (scheme == "orpheus" || host.Contains("163.com", StringComparison.Ordinal) || host.Contains("music.163", StringComparison.Ordinal))
        {
            if (pathLower.Contains("/song?", StringComparison.Ordinal) ||
                pathLower.Contains("/album?", StringComparison.Ordinal) ||
                pathLower.Contains("/artist?", StringComparison.Ordinal) ||
                pathLower.Contains("/user/home?", StringComparison.Ordinal))
            {
                return null;
            }

            if (TryGetNumericParam(allParams, out var neId, "playlistid", "id"))
            {
                return new ParsedPlaylistLink("netease", neId);
            }
            var nePath = Regex.Match(pathAndFrag, @"/(?:m/)?playlist/(\d{5,})", RegexOptions.IgnoreCase);
            if (nePath.Success)
            {
                return new ParsedPlaylistLink("netease", nePath.Groups[1].Value);
            }
        }

        // 2. QQ 音乐（y.qq.com / qq.com / qqmusic://）
        if (scheme == "qqmusic" || host.Contains("qq.com", StringComparison.Ordinal))
        {
            // 处理 qqmusic://...?p=<URL-encoded JSON>
            if (scheme == "qqmusic" && allParams.TryGetValue("p", out var pJsonRaw) && !string.IsNullOrWhiteSpace(pJsonRaw))
            {
                var fromP = TryExtractQqIdFromJsonParam(pJsonRaw);
                if (!string.IsNullOrWhiteSpace(fromP))
                {
                    return new ParsedPlaylistLink("qq", fromP);
                }
            }

            // 优先级：disstid > tid > id（精确参数名，免疫 appid=）
            if (TryGetNumericParam(allParams, out var qqId, "disstid", "tid", "id"))
            {
                return new ParsedPlaylistLink("qq", qqId);
            }
            var qqPath = Regex.Match(pathAndFrag, @"/(?:playlist|taoge|diss)/(\d{5,})", RegexOptions.IgnoreCase);
            if (qqPath.Success)
            {
                return new ParsedPlaylistLink("qq", qqPath.Groups[1].Value);
            }
        }

        // 3. 汽水音乐（qishui / douyin.com / luna.music / luna://）
        if (scheme == "luna" ||
            host.Contains("qishui", StringComparison.Ordinal) ||
            host.Contains("douyin.com", StringComparison.Ordinal) ||
            host.Contains("luna.music", StringComparison.Ordinal))
        {
            if (TryGetNumericParam(allParams, out var qsId, "playlist_id", "playlistid"))
            {
                return new ParsedPlaylistLink("qishui", qsId);
            }
            if (pathLower.Contains("playlist", StringComparison.Ordinal) &&
                TryGetNumericParam(allParams, out var qsPathParamId, "id"))
            {
                return new ParsedPlaylistLink("qishui", qsPathParamId);
            }
            var qsPath = Regex.Match(pathAndFrag, @"/playlist/(\d{5,})", RegexOptions.IgnoreCase);
            if (qsPath.Success)
            {
                return new ParsedPlaylistLink("qishui", qsPath.Groups[1].Value);
            }
        }

        // 4. 酷我音乐（kuwo.cn）
        if (host.Contains("kuwo.cn", StringComparison.Ordinal))
        {
            if (TryGetNumericParam(allParams, out var kwPid, "pid"))
            {
                return new ParsedPlaylistLink("kuwo", kwPid);
            }
            if (pathLower.Contains("playlist", StringComparison.Ordinal) &&
                TryGetNumericParam(allParams, out var kwId, "id"))
            {
                return new ParsedPlaylistLink("kuwo", kwId);
            }
            var kwPath = Regex.Match(pathAndFrag, @"/(?:playlist_detail|playlist)/(\d{5,})", RegexOptions.IgnoreCase);
            if (kwPath.Success)
            {
                return new ParsedPlaylistLink("kuwo", kwPath.Groups[1].Value);
            }
        }

        return null;
    }

    private static async Task<ParsedPlaylistLink?> ResolveShortUrlAsync(string startUrl, string userAgent, CancellationToken ct)
    {
        string currentUrl = startUrl;
        for (int hop = 0; hop < 8; hop++)
        {
            if (ct.IsCancellationRequested) return null;

            var direct = TryParseSingleUrl(currentUrl);
            if (direct != null) return direct;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, currentUrl);
                req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                using var resp = await ManualRedirectClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                int code = (int)resp.StatusCode;

                if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
                {
                    var rawLocation = resp.Headers.Location.OriginalString.Trim();
                    // 优先直接解析自定义协议（orpheus:// / qqmusic:// / luna://）或重定向目标
                    var parsedLoc = TryParseSingleUrl(rawLocation);
                    if (parsedLoc != null) return parsedLoc;

                    if (rawLocation.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        rawLocation.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        currentUrl = rawLocation;
                        continue;
                    }
                    if (Uri.TryCreate(new Uri(currentUrl), rawLocation, out var resolvedNext) &&
                        resolvedNext.Scheme is "http" or "https")
                    {
                        currentUrl = resolvedNext.AbsoluteUri;
                        continue;
                    }
                    return null;
                }

                // 落到最终 HTML 页面：反转义并扫描页面全部 URL 与 JSON 字段（避免被第一个 w3.org 链接骗走）
                if ((int)resp.StatusCode < 400)
                {
                    var html = await resp.Content.ReadAsStringAsync(ct);
                    return ScanHtmlForPlaylistLink(html, currentUrl);
                }
                return null;
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    private static ParsedPlaylistLink? ScanHtmlForPlaylistLink(string html, string pageUrl)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        var unescaped = html
            .Replace("\\/", "/", StringComparison.Ordinal)
            .Replace("\\u002F", "/", StringComparison.OrdinalIgnoreCase)
            .Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase)
            .Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase);

        foreach (var candidate in ExtractCandidateUrls(unescaped))
        {
            var parsed = TryParseSingleUrl(candidate);
            if (parsed != null) return parsed;
        }

        // JSON 字段兜底扫描（限定当前页面所属平台，避免误抓无关数字）
        var lowerUrl = pageUrl.ToLowerInvariant();
        if (lowerUrl.Contains("douyin.com", StringComparison.Ordinal) || lowerUrl.Contains("qishui", StringComparison.Ordinal))
        {
            var m = Regex.Match(unescaped, @"""playlist_?id""\s*:\s*""?(\d{5,})""?", RegexOptions.IgnoreCase);
            if (m.Success) return new ParsedPlaylistLink("qishui", m.Groups[1].Value);
        }
        if (lowerUrl.Contains("qq.com", StringComparison.Ordinal))
        {
            var m = Regex.Match(unescaped, @"""(?:disstid|tid)""\s*:\s*""?(\d{5,})""?", RegexOptions.IgnoreCase);
            if (m.Success) return new ParsedPlaylistLink("qq", m.Groups[1].Value);
        }
        if (lowerUrl.Contains("163.com", StringComparison.Ordinal) || lowerUrl.Contains("163cn.tv", StringComparison.Ordinal))
        {
            var m = Regex.Match(unescaped, @"""playlist""\s*:\s*\{[^\{\}]{0,300}""id""\s*:\s*(\d{5,})", RegexOptions.IgnoreCase);
            if (m.Success) return new ParsedPlaylistLink("netease", m.Groups[1].Value);
        }
        if (lowerUrl.Contains("kuwo.cn", StringComparison.Ordinal))
        {
            var m = Regex.Match(unescaped, @"""pid""\s*:\s*""?(\d{5,})""?", RegexOptions.IgnoreCase);
            if (m.Success) return new ParsedPlaylistLink("kuwo", m.Groups[1].Value);
        }

        return null;
    }

    private static Dictionary<string, string> ParseExactQueryAndFragmentParams(Uri uri)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void CollectQueryString(string queryStr)
        {
            if (string.IsNullOrWhiteSpace(queryStr)) return;
            var cleaned = queryStr.TrimStart('?');
            foreach (var seg in cleaned.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = seg.IndexOf('=');
                if (eq <= 0) continue;
                var key = Uri.UnescapeDataString(seg[..eq]).Trim().ToLowerInvariant();
                var val = Uri.UnescapeDataString(seg[(eq + 1)..]).Trim();
                if (!string.IsNullOrEmpty(key) && !dict.ContainsKey(key))
                {
                    dict[key] = val;
                }
            }
        }

        CollectQueryString(uri.Query);

        // 同时提取 hash 路由参数（例如 #/playlist?id=3778678）
        if (!string.IsNullOrWhiteSpace(uri.Fragment))
        {
            int qIdx = uri.Fragment.IndexOf('?');
            if (qIdx >= 0 && qIdx + 1 < uri.Fragment.Length)
            {
                CollectQueryString(uri.Fragment[(qIdx + 1)..]);
            }
        }

        return dict;
    }

    private static bool TryGetNumericParam(Dictionary<string, string> allParams, out string value, params string[] exactKeys)
    {
        foreach (var key in exactKeys)
        {
            if (allParams.TryGetValue(key, out var raw) && PureDigitsRegex.IsMatch(raw))
            {
                value = raw;
                return true;
            }
        }
        value = string.Empty;
        return false;
    }

    private static string? TryExtractQqIdFromJsonParam(string rawParam)
    {
        try
        {
            var decoded = Uri.UnescapeDataString(rawParam);
            using var doc = JsonDocument.Parse(decoded);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            foreach (var key in new[] { "disstid", "tid", "id" })
            {
                var val = root.GetStringProp(key);
                if (PureDigitsRegex.IsMatch(val)) return val;
            }
            if (root.TryGetProperty("param", out var paramEl) && paramEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "disstid", "tid", "id" })
                {
                    var val = paramEl.GetStringProp(key);
                    if (PureDigitsRegex.IsMatch(val)) return val;
                }
            }
        }
        catch
        {
        }
        return null;
    }
}
