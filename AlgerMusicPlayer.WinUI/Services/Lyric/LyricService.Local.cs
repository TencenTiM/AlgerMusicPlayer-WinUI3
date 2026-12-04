using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AlgerMusicPlayer.WinUI.Models;
using AlgerMusicPlayer.WinUI.Services.Api;

namespace AlgerMusicPlayer.WinUI.Services.Lyric;

/// <summary>
/// 本地歌词文件读取与多格式解析（lrc / lrcx / yrc / krc / qrc / ttml / srt / vtt / ass / txt），以及本地歌曲在线歌词严格匹配规则
/// </summary>
public partial class LyricService
{
    // 按优先级排列：逐字格式优先，其次逐行，最后字幕与纯文本
    private static readonly string[] LocalLyricExtensions =
        [".yrc", ".krc", ".qrc", ".ttml", ".lrcx", ".lrc", ".srt", ".vtt", ".ass", ".txt"];

    private static readonly string[] LocalLyricSubFolders = ["", "Lyrics", "lyrics", "Lyric", "lrc", "LRC"];

    private static readonly byte[] KrcXorKey =
        [0x40, 0x47, 0x61, 0x77, 0x5e, 0x32, 0x74, 0x47, 0x51, 0x36, 0x31, 0x2d, 0xce, 0xd2, 0x6e, 0x69];

    private const int LocalDurationToleranceMs = 1000;

    static LyricService()
    {
        // 启用 GBK / GB18030 / Big5 等代码页编码，用于识别中文本地歌词文件
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [GeneratedRegex(@"\[offset:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase)]
    private static partial Regex LrcOffsetRegex();

    [GeneratedRegex(@"<(\d{1,3}):(\d{1,2})(?:[\.:](\d{1,3}))?>")]
    private static partial Regex LrcWordTagRegex();

    [GeneratedRegex(@"^\[(\d+),(\d+)\](.*)$")]
    private static partial Regex KrcLineRegex();

    [GeneratedRegex(@"<(\d+),(\d+),\d+>([^<]*)")]
    private static partial Regex KrcWordRegex();

    [GeneratedRegex(@"([^\(\)]*)\((\d+),(\d+)\)")]
    private static partial Regex QrcWordRegex();

    [GeneratedRegex(@"(\d{1,2}:)?(\d{1,2}):(\d{1,2})[,\.](\d{1,3})\s*-->\s*(\d{1,2}:)?(\d{1,2}):(\d{1,2})[,\.](\d{1,3})")]
    private static partial Regex SubtitleTimeRegex();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex AssTagRegex();

    // ==================== 本地歌词入口 ====================

    /// <summary>
    /// 读取本地歌曲的歌词：内嵌歌词 → 同名歌词文件（同目录及 Lyrics/lrc 子目录）；均无时返回 null
    /// </summary>
    private async Task<ParsedLyric?> TryLoadLocalLyricAsync(SongItem song)
    {
        if (!string.IsNullOrWhiteSpace(song.EmbeddedLyric))
        {
            var embedded = ParseLyricText(song.Id, song.EmbeddedLyric, ".lrc", string.Empty);
            if (embedded != null) return embedded;
        }

        if (string.IsNullOrWhiteSpace(song.LocalFilePath)) return null;

        string? dir;
        string baseName;
        try
        {
            dir = Path.GetDirectoryName(song.LocalFilePath);
            baseName = Path.GetFileNameWithoutExtension(song.LocalFilePath);
        }
        catch
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(baseName)) return null;

        foreach (var sub in LocalLyricSubFolders)
        {
            var folder = string.IsNullOrEmpty(sub) ? dir : Path.Combine(dir, sub);
            if (!string.IsNullOrEmpty(sub) && !Directory.Exists(folder)) continue;

            foreach (var ext in LocalLyricExtensions)
            {
                var path = Path.Combine(folder, baseName + ext);
                if (!File.Exists(path)) continue;

                try
                {
                    var text = await ReadLyricFileTextAsync(path, ext);
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    var translation = await TryReadTranslationFileAsync(folder, baseName);
                    var parsed = ParseLyricText(song.Id, text, ext, translation);
                    if (parsed != null) return parsed;
                }
                catch
                {
                    // 单个文件解析失败继续尝试下一个格式
                }
            }
        }

        return null;
    }

    private static async Task<string> TryReadTranslationFileAsync(string folder, string baseName)
    {
        foreach (var name in new[] { $"{baseName}.trans.lrc", $"{baseName}.tlrc", $"{baseName}.translation.lrc" })
        {
            var path = Path.Combine(folder, name);
            if (!File.Exists(path)) continue;
            try
            {
                return await ReadLyricFileTextAsync(path, ".lrc");
            }
            catch
            {
            }
        }
        return string.Empty;
    }

    /// <summary>
    /// 读取歌词文件文本：KRC 先解密解压，其余按 BOM / UTF-8 / GB18030 / Big5 自动识别编码
    /// </summary>
    private static async Task<string> ReadLyricFileTextAsync(string path, string ext)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        if (ext == ".krc" && bytes.Length > 4 && bytes[0] == 'k' && bytes[1] == 'r' && bytes[2] == 'c' && bytes[3] == '1')
        {
            bytes = DecryptKrc(bytes);
        }
        return DecodeTextAuto(bytes);
    }

    private static byte[] DecryptKrc(byte[] raw)
    {
        var data = new byte[raw.Length - 4];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(raw[i + 4] ^ KrcXorKey[i % KrcXorKey.Length]);
        }
        using var input = new MemoryStream(data);
        using var z = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        z.CopyTo(output);
        return output.ToArray();
    }

    internal static string DecodeTextAuto(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
        }

        // 非 UTF-8：在 GB18030 与 Big5 中选取替换字符更少的结果
        var gb = Encoding.GetEncoding("GB18030").GetString(bytes);
        try
        {
            var big5 = Encoding.GetEncoding("big5").GetString(bytes);
            if (CountReplacement(big5) < CountReplacement(gb)) return big5;
        }
        catch
        {
        }
        return gb;

        static int CountReplacement(string s) => s.Count(c => c == '\uFFFD');
    }

    // ==================== 多格式解析 ====================

    /// <summary>
    /// 按扩展名（或内容特征）解析歌词文本为 ParsedLyric；无法解析出任何内容时返回 null
    /// </summary>
    private static ParsedLyric? ParseLyricText(string songId, string text, string ext, string translationLrc)
    {
        text = text.Replace("\0", string.Empty);
        var trimmed = text.TrimStart();
        ParsedLyric? parsed = null;

        // 按内容特征兜底识别，兼容扩展名与实际格式不符的文件
        if (ext == ".qrc" || trimmed.StartsWith("<?xml", StringComparison.Ordinal) && text.Contains("LyricContent", StringComparison.Ordinal))
        {
            parsed = Accept(ParseLyric(songId, string.Empty, translationLrc, string.Empty, ConvertQrcToYrc(text)));
        }
        else if (ext == ".ttml" || trimmed.StartsWith("<tt", StringComparison.OrdinalIgnoreCase) || text.Contains("<tt ", StringComparison.OrdinalIgnoreCase))
        {
            var (yrc, lrc) = ConvertTtml(text);
            parsed = Accept(ParseLyric(songId, lrc, translationLrc, string.Empty, yrc));
        }
        else if (ext == ".krc" || KrcWordRegex().IsMatch(text) && KrcLineRegex().IsMatch(trimmed.Split('\n').FirstOrDefault(l => l.StartsWith("[") && char.IsDigit(l.ElementAtOrDefault(1))) ?? string.Empty))
        {
            parsed = Accept(ParseLyric(songId, string.Empty, translationLrc, string.Empty, ConvertKrcToYrc(text)));
        }
        else if (ext == ".yrc")
        {
            parsed = Accept(ParseLyric(songId, string.Empty, translationLrc, string.Empty, text));
        }
        else if (ext is ".srt" or ".vtt" || SubtitleTimeRegex().IsMatch(text))
        {
            parsed = Accept(ParseLyric(songId, ConvertSubtitleToLrc(text), translationLrc, string.Empty, string.Empty));
        }
        else if (ext == ".ass" || text.Contains("Dialogue:", StringComparison.Ordinal))
        {
            parsed = Accept(ParseLyric(songId, ConvertAssToLrc(text), translationLrc, string.Empty, string.Empty));
        }

        if (parsed != null) return parsed;

        // LRC / LRCX / TXT（含增强逐字标签、offset 偏移、同时间戳双语行）
        if (LrcTimeRegex().IsMatch(text))
        {
            var (mainLrc, mainYrc, embeddedTrans) = PreprocessLrc(text);
            var trans = string.IsNullOrWhiteSpace(translationLrc) ? embeddedTrans : translationLrc;
            parsed = Accept(ParseLyric(songId, mainLrc, trans, string.Empty, mainYrc));
            if (parsed != null) return parsed;
        }

        // 无时间戳的纯文本歌词：静态展示（首行常亮，不随播放滚动）
        return BuildStaticLyric(songId, text);

        static ParsedLyric? Accept(ParsedLyric p) =>
            p.Lines.Count > 0 && !(p.Lines.Count == 1 && p.Lines[0].Text == "纯音乐，请欣赏") ? p : null;
    }

    private static ParsedLyric? BuildStaticLyric(string songId, string text)
    {
        var rows = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !(l.StartsWith('[') && l.EndsWith(']') && l.Contains(':')))
            .ToList();
        if (rows.Count == 0) return null;

        var lines = new List<LyricLine>();
        for (int i = 0; i < rows.Count; i++)
        {
            lines.Add(new LyricLine
            {
                Index = i,
                // 仅首行从 0 开始，其余行时间戳置于极远处，保证全文可见但不滚动
                StartTimeMs = i == 0 ? 0 : 1e12 + i,
                DurationMs = i == 0 ? 1e12 : 1,
                Text = rows[i],
                IsCurrent = i == 0
            });
        }
        return new ParsedLyric { SongId = songId, RawLrc = text, Lines = lines };
    }

    /// <summary>
    /// LRC 预处理：应用 [offset:]、增强逐字 &lt;mm:ss.xx&gt; 转 YRC、同时间戳第二行视为翻译
    /// </summary>
    private static (string Lrc, string Yrc, string Translation) PreprocessLrc(string text)
    {
        int offsetMs = 0;
        var om = LrcOffsetRegex().Match(text);
        if (om.Success) int.TryParse(om.Groups[1].Value, out offsetMs);

        var entries = new List<(double Time, string Text, string Raw)>();
        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var matches = LrcTimeRegex().Matches(raw);
            if (matches.Count == 0) continue;
            var content = raw[(matches[^1].Index + matches[^1].Length)..];
            foreach (Match m in matches)
            {
                // LRC 规范：offset 为正表示歌词提前
                double t = Math.Max(0, ParseLrcTagMs(m) - offsetMs);
                entries.Add((t, content, raw));
            }
        }

        var main = new StringBuilder();
        var yrc = new StringBuilder();
        var trans = new StringBuilder();
        bool anyWordTags = false;
        var seen = new HashSet<long>();

        foreach (var group in entries.OrderBy(e => e.Time).GroupBy(e => (long)Math.Round(e.Time / 10.0)))
        {
            var items = group.Where(e => !string.IsNullOrWhiteSpace(LrcWordTagRegex().Replace(e.Text, string.Empty))).ToList();
            if (items.Count == 0) continue;

            var first = items[0];
            var plain = LrcWordTagRegex().Replace(first.Text, string.Empty).Trim();
            var stamp = FormatLrcStamp(first.Time);
            main.Append(stamp).Append(plain).Append('\n');

            if (LrcWordTagRegex().IsMatch(first.Text))
            {
                anyWordTags = true;
                yrc.Append(ConvertEnhancedLrcLineToYrc(first.Time, first.Text, offsetMs)).Append('\n');
            }

            if (items.Count > 1 && seen.Add(group.Key))
            {
                var second = LrcWordTagRegex().Replace(items[1].Text, string.Empty).Trim();
                if (!string.Equals(second, plain, StringComparison.Ordinal))
                {
                    trans.Append(stamp).Append(second).Append('\n');
                }
            }
        }

        return (main.ToString(), anyWordTags ? yrc.ToString() : string.Empty, trans.ToString());
    }

    private static string ConvertEnhancedLrcLineToYrc(double lineStart, string content, int offsetMs)
    {
        var tags = LrcWordTagRegex().Matches(content);
        var words = new List<(double Start, string Text)>();
        string leading = content[..(tags.Count > 0 ? tags[0].Index : content.Length)];
        if (!string.IsNullOrEmpty(leading.Trim())) words.Add((lineStart, leading));

        for (int i = 0; i < tags.Count; i++)
        {
            int start = tags[i].Index + tags[i].Length;
            int end = i + 1 < tags.Count ? tags[i + 1].Index : content.Length;
            var w = content[start..end];
            double t = Math.Max(0, ParseLrcTagMs(tags[i]) - offsetMs);
            if (w.Length > 0) words.Add((t, w));
        }

        if (words.Count == 0) return string.Empty;
        double lastEnd = tags.Count > 0 ? Math.Max(0, ParseLrcTagMs(tags[^1]) - offsetMs) : lineStart;
        var sb = new StringBuilder();
        for (int i = 0; i < words.Count; i++)
        {
            double next = i + 1 < words.Count ? words[i + 1].Start : Math.Max(lastEnd, words[i].Start + 500);
            sb.Append('(').Append((long)words[i].Start).Append(',').Append((long)Math.Max(1, next - words[i].Start)).Append(",0)").Append(words[i].Text);
        }
        double lineDur = Math.Max(1, (words.Count > 0 ? Math.Max(lastEnd, words[^1].Start + 500) : lineStart) - lineStart);
        return $"[{(long)lineStart},{(long)lineDur}]{sb}";
    }

    private static double ParseLrcTagMs(Match m)
    {
        int min = int.Parse(m.Groups[1].Value);
        int sec = int.Parse(m.Groups[2].Value);
        int ms = 0;
        if (m.Groups[3].Success)
        {
            var frac = m.Groups[3].Value;
            ms = frac.Length switch
            {
                1 => int.Parse(frac) * 100,
                2 => int.Parse(frac) * 10,
                _ => int.Parse(frac[..3])
            };
        }
        return (min * 60 + sec) * 1000.0 + ms;
    }

    private static string FormatLrcStamp(double ms)
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        return $"[{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds:D3}]";
    }

    /// <summary>
    /// 酷狗 KRC：[行开始,行时长]&lt;字偏移,字时长,0&gt;字 → YRC（字时间为绝对毫秒）
    /// </summary>
    private static string ConvertKrcToYrc(string text)
    {
        var sb = new StringBuilder();
        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var lm = KrcLineRegex().Match(raw.Trim());
            if (!lm.Success) continue;
            long lineStart = long.Parse(lm.Groups[1].Value);
            long lineDur = long.Parse(lm.Groups[2].Value);
            sb.Append('[').Append(lineStart).Append(',').Append(lineDur).Append(']');
            foreach (Match wm in KrcWordRegex().Matches(lm.Groups[3].Value))
            {
                long ws = lineStart + long.Parse(wm.Groups[1].Value);
                sb.Append('(').Append(ws).Append(',').Append(wm.Groups[2].Value).Append(",0)").Append(wm.Groups[3].Value);
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// QQ 音乐明文 QRC：XML 中 LyricContent 的每行 [行开始,行时长]字(绝对开始,时长) → YRC
    /// </summary>
    private static string ConvertQrcToYrc(string text)
    {
        string content = text;
        try
        {
            var doc = XDocument.Parse(text);
            var attr = doc.Descendants().Attributes("LyricContent").FirstOrDefault();
            if (attr != null) content = attr.Value;
        }
        catch
        {
            var m = Regex.Match(text, "LyricContent=\"([\\s\\S]*?)\"\\s*/>");
            if (m.Success) content = global::System.Net.WebUtility.HtmlDecode(m.Groups[1].Value);
        }

        var sb = new StringBuilder();
        foreach (var raw in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var lm = KrcLineRegex().Match(raw.Trim());
            if (!lm.Success) continue;
            sb.Append('[').Append(lm.Groups[1].Value).Append(',').Append(lm.Groups[2].Value).Append(']');
            foreach (Match wm in QrcWordRegex().Matches(lm.Groups[3].Value))
            {
                sb.Append('(').Append(wm.Groups[2].Value).Append(',').Append(wm.Groups[3].Value).Append(",0)").Append(wm.Groups[1].Value);
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Apple Music TTML：&lt;p begin end&gt; 内 &lt;span begin end&gt; 逐字 → YRC，无逐字时输出 LRC
    /// </summary>
    private static (string Yrc, string Lrc) ConvertTtml(string text)
    {
        var yrc = new StringBuilder();
        var lrc = new StringBuilder();
        try
        {
            var doc = XDocument.Parse(text);
            foreach (var p in doc.Descendants().Where(e => e.Name.LocalName == "p"))
            {
                double pStart = ParseTtmlTime(p.Attribute("begin")?.Value);
                double pEnd = ParseTtmlTime(p.Attribute("end")?.Value);
                if (pStart < 0) continue;

                var spans = p.Elements().Where(e => e.Name.LocalName == "span" && e.Attribute("begin") != null).ToList();
                // 排除背景人声 / 翻译角色的嵌套 span 文本
                var lineText = spans.Count > 0
                    ? string.Concat(spans.Select(s => s.Value))
                    : p.Value;
                lineText = lineText.Trim();
                if (lineText.Length == 0) continue;

                lrc.Append(FormatLrcStamp(pStart)).Append(lineText).Append('\n');

                if (spans.Count > 0)
                {
                    double dur = pEnd > pStart ? pEnd - pStart : 3000;
                    yrc.Append('[').Append((long)pStart).Append(',').Append((long)dur).Append(']');
                    foreach (var s in spans)
                    {
                        double sb = ParseTtmlTime(s.Attribute("begin")?.Value);
                        double se = ParseTtmlTime(s.Attribute("end")?.Value);
                        var word = s.Value;
                        // 保留 span 之间的空格（英文歌词）
                        if (s.NextNode is XText t && t.Value.Contains(' ')) word += " ";
                        yrc.Append('(').Append((long)Math.Max(0, sb)).Append(',').Append((long)Math.Max(1, se - sb)).Append(",0)").Append(word);
                    }
                    yrc.Append('\n');
                }
            }
        }
        catch
        {
        }
        return (yrc.ToString(), lrc.ToString());
    }

    private static double ParseTtmlTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return -1;
        value = value.Trim();
        var inv = global::System.Globalization.CultureInfo.InvariantCulture;
        if (value.EndsWith("ms", StringComparison.OrdinalIgnoreCase) &&
            double.TryParse(value[..^2], global::System.Globalization.NumberStyles.Float, inv, out var msv)) return msv;
        if (value.EndsWith('s') &&
            double.TryParse(value[..^1], global::System.Globalization.NumberStyles.Float, inv, out var sv)) return sv * 1000;

        var parts = value.Split(':');
        double total = 0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, global::System.Globalization.NumberStyles.Float, inv, out var n)) return -1;
            total = total * 60 + n;
        }
        return total * 1000;
    }

    /// <summary>
    /// SRT / WebVTT 字幕 → LRC（多行字幕合并为一行）
    /// </summary>
    private static string ConvertSubtitleToLrc(string text)
    {
        var sb = new StringBuilder();
        var rows = text.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < rows.Length; i++)
        {
            var m = SubtitleTimeRegex().Match(rows[i]);
            if (!m.Success) continue;

            int h = m.Groups[1].Success ? int.Parse(m.Groups[1].Value.TrimEnd(':')) : 0;
            double start = ((h * 60 + int.Parse(m.Groups[2].Value)) * 60 + int.Parse(m.Groups[3].Value)) * 1000.0
                           + int.Parse(m.Groups[4].Value.PadRight(3, '0')[..3]);

            var textLines = new List<string>();
            for (int j = i + 1; j < rows.Length && !string.IsNullOrWhiteSpace(rows[j]); j++)
            {
                textLines.Add(Regex.Replace(rows[j], "<[^>]+>", string.Empty).Trim());
                i = j;
            }
            var line = string.Join(" ", textLines.Where(t => t.Length > 0));
            if (line.Length > 0) sb.Append(FormatLrcStamp(start)).Append(line).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// ASS / SSA 字幕 Dialogue 行 → LRC
    /// </summary>
    private static string ConvertAssToLrc(string text)
    {
        var sb = new StringBuilder();
        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!raw.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
            var fields = raw["Dialogue:".Length..].Split(',', 10);
            if (fields.Length < 10) continue;
            double start = ParseTtmlTime(fields[1].Trim());
            if (start < 0) continue;
            var content = AssTagRegex().Replace(fields[9], string.Empty).Replace("\\N", " ").Replace("\\n", " ").Trim();
            if (content.Length > 0) sb.Append(FormatLrcStamp(start)).Append(content).Append('\n');
        }
        return sb.ToString();
    }

    // ==================== 本地歌曲在线歌词严格匹配 ====================

    /// <summary>
    /// 本地歌曲严格匹配在线歌词：网易云前 5 条与 LRCLIB 搜索结果逐条校验歌名/歌手/时长，均不吻合返回 null
    /// </summary>
    private async Task<ParsedLyric?> TryFetchStrictOnlineLyricForLocalAsync(SongItem song)
    {
        if (!CanStrictMatchOnline(song)) return null;

        // 1. 网易云
        try
        {
            var kw = $"{song.Name} {SplitArtists(song.ArtistText).FirstOrDefault() ?? song.ArtistText}".Trim();
            var matches = await _apiClient.SearchSongsAsync(kw, limit: 5);
            var matched = matches.FirstOrDefault(m =>
                m.NumericId > 0 && IsStrictMatch(song, m.Name, m.ArtistText, m.DurationMs));
            if (matched != null)
            {
                var (lrc, tlrc, roma, yrc) = await _apiClient.GetLyricRawAsync(matched.NumericId);
                var parsed = ParseLyric(song.Id, lrc, tlrc, roma, yrc);
                if (parsed.Lines.Count > 0 && !(parsed.Lines.Count == 1 && parsed.Lines[0].Text == "纯音乐，请欣赏"))
                {
                    return parsed;
                }
            }
        }
        catch
        {
        }

        // 2. LRCLIB
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "AlgerMusicPlayer/1.0");
            var url = $"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(song.Name.Trim())}";
            var json = await http.GetStringAsync(url);
            using var doc = global::System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != global::System.Text.Json.JsonValueKind.Array) return null;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                long durMs = item.TryGetProperty("duration", out var d) && d.TryGetDouble(out var ds) ? (long)(ds * 1000) : 0;
                if (!IsStrictMatch(song, item.GetStringProp("trackName"), item.GetStringProp("artistName"), durMs)) continue;

                var synced = item.GetStringProp("syncedLyrics");
                var raw = !string.IsNullOrWhiteSpace(synced) ? synced : item.GetStringProp("plainLyrics");
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var parsed = ParseLyricText(song.Id, raw, ".lrc", string.Empty);
                if (parsed != null) return parsed;
            }
        }
        catch
        {
        }

        return null;
    }

    private static string NormalizeStrict(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s.Normalize(NormalizationForm.FormKC))
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    private static HashSet<string> SplitArtists(string? artists)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(artists)) return set;
        foreach (var part in Regex.Split(artists, @"\s*(?:/|,|，|、|&|;|；|\bfeat\.?|\bft\.?|\bx\b)\s*", RegexOptions.IgnoreCase))
        {
            var n = NormalizeStrict(part);
            if (n.Length > 0 && n != "未知歌手" && n != "unknownartist") set.Add(n);
        }
        return set;
    }

    /// <summary>
    /// 本地歌曲能否参与在线匹配：必须有歌名、歌手与时长，且文件名中包含相同歌名（防止标签误填他人歌曲信息）
    /// </summary>
    private static bool CanStrictMatchOnline(SongItem song)
    {
        var title = NormalizeStrict(song.Name);
        if (title.Length == 0 || SplitArtists(song.ArtistText).Count == 0 || song.DurationMs <= 0) return false;
        if (string.IsNullOrWhiteSpace(song.LocalFilePath)) return false;

        string fileName;
        try
        {
            fileName = NormalizeStrict(Path.GetFileNameWithoutExtension(song.LocalFilePath));
        }
        catch
        {
            return false;
        }
        return fileName.Contains(title, StringComparison.Ordinal);
    }

    /// <summary>
    /// 严格匹配：歌名标准化后完全一致 + 至少一位歌手完全一致 + 时长相差不超过 1 秒
    /// </summary>
    private static bool IsStrictMatch(SongItem local, string? candTitle, string? candArtists, long candDurationMs)
    {
        if (candDurationMs <= 0 || Math.Abs(candDurationMs - local.DurationMs) > LocalDurationToleranceMs) return false;
        var a = NormalizeStrict(local.Name);
        if (a.Length == 0 || a != NormalizeStrict(candTitle)) return false;
        var localArtists = SplitArtists(local.ArtistText);
        var candSet = SplitArtists(candArtists);
        return localArtists.Overlaps(candSet);
    }
}
