using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlgerMusicPlayer.WinUI.Models;
using AlgerMusicPlayer.WinUI.Services.Api;
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;

namespace AlgerMusicPlayer.WinUI.Services.Unblock;

/// <summary>
/// 落雪音源 (LX Music) JS 脚本宿主：使用独立离屏消息窗口挂载 CoreWebView2Controller 运行脚本（每个脚本独立 Worker），
/// 不进入主窗口 DirectComposition 视觉树，避免干扰主窗口 144Hz/240Hz 高刷合成；lx.request 由 C# HttpClient 代理以绕过 CORS
/// </summary>
public sealed class LxScriptHostService : IDisposable
{
    private const string HostName = "lxhost.local";
    private static readonly IntPtr HWND_MESSAGE = new(-3);
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    private sealed class RunnerState
    {
        public TaskCompletionSource<JsonElement>? InitTcs;
        public JsonElement Sources;
        public bool Initialized;
        public string? LastMusicUrl;
        public string? LastError;
        public int? LastLatencyMs;
    }

    public sealed record LxScriptUpdateAlert(string Log, string UpdateUrl, DateTime DetectedAt);

    public sealed record LxUpdateOutcome(
        bool Ok,
        bool Updated,
        bool UpToDate,
        bool IsWebpageFallback,
        string? FallbackWebUrl,
        string Message,
        string OldVersion,
        string NewVersion);

    private readonly ThirdPartyMusicService _thirdPartyService;
    private readonly HttpClient _httpClient;
    private readonly TaskCompletionSource<bool> _hostReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, RunnerState> _runners = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingCalls = new();
    private readonly ConcurrentDictionary<string, LxScriptUpdateAlert> _updateAlerts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<string>> _verifiedPlatformsByScript = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _initLock = new(1, 1);

    /// <summary>
    /// 脚本主动推送 updateAlert 更新通知时触发
    /// </summary>
    public event Action<string, LxScriptUpdateAlert>? UpdateAlertReceived;

    public LxScriptUpdateAlert? GetUpdateAlert(string? scriptId) =>
        !string.IsNullOrWhiteSpace(scriptId) && _updateAlerts.TryGetValue(scriptId, out var alert) ? alert : null;

    public void DismissUpdateAlert(string? scriptId)
    {
        if (!string.IsNullOrWhiteSpace(scriptId))
        {
            _updateAlerts.TryRemove(scriptId, out _);
        }
    }

    public IReadOnlyList<string>? GetVerifiedPlatforms(string? scriptId) =>
        !string.IsNullOrWhiteSpace(scriptId) && _verifiedPlatformsByScript.TryGetValue(scriptId, out var list) ? list : null;
    private IntPtr _offscreenHwnd;
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _core;
    private DispatcherQueue? _dispatcher;
    private long _callSeq;

    public LxScriptHostService(ThirdPartyMusicService thirdPartyService)
    {
        _thirdPartyService = thirdPartyService;
        // 落雪脚本代理专用 HttpClient：禁用全局 Cookie 容器避免污染脚本显式 Cookie，关闭自动重定向改由代码安全跟随（支持 HTTPS->HTTP），并兼容部分公益源不完整证书链
        _httpClient = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = global::System.Net.DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public (bool Initialized, int? LatencyMs, string? LastError) GetScriptDiagnostics(string scriptId)
    {
        if (string.IsNullOrWhiteSpace(scriptId) || !_runners.TryGetValue(scriptId, out var st))
            return (false, null, null);
        return (st.Initialized, st.LastLatencyMs, st.LastError);
    }

    public void RemoveScriptRunner(string scriptId)
    {
        if (!string.IsNullOrWhiteSpace(scriptId))
        {
            _runners.TryRemove(scriptId, out _);
            _updateAlerts.TryRemove(scriptId, out _);
            _verifiedPlatformsByScript.TryRemove(scriptId, out _);
            PostToHost(new JsonObject
            {
                ["cmd"] = "dispose",
                ["scriptId"] = scriptId
            });
        }
    }

    /// <summary>
    /// 在独立离屏隐藏窗口上初始化 CoreWebView2Controller（完全脱离 MainWindow 视觉树，需在 UI 线程调用）
    /// </summary>
    public async Task InitializeOffscreenAsync(DispatcherQueue dispatcher)
    {
        if (_core != null) return;
        try
        {
            _dispatcher = dispatcher;
            var env = await App.GetSharedWebViewEnvironmentAsync();

            _offscreenHwnd = CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                "Static",
                "AlgerLxScriptHost",
                WS_POPUP,
                -32000, -32000, 1, 1,
                HWND_MESSAGE,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero);

            if (_offscreenHwnd == IntPtr.Zero)
            {
                _offscreenHwnd = CreateWindowExW(
                    WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                    "Static",
                    "AlgerLxScriptHost",
                    WS_POPUP,
                    -32000, -32000, 1, 1,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero);
            }

            var windowRef = CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)_offscreenHwnd);
            _controller = await env.CreateCoreWebView2ControllerAsync(windowRef);
            _controller.Bounds = new Rect(0, 0, 1, 1);
            _controller.IsVisible = false;

            _core = _controller.CoreWebView2;
            var folder = Path.Combine(AppContext.BaseDirectory, "LxHost");
            _core.SetVirtualHostNameToFolderMapping(HostName, folder, CoreWebView2HostResourceAccessKind.Allow);
            _core.WebMessageReceived += OnWebMessageReceived;
            _core.Navigate($"https://{HostName}/lx-host.html");
        }
        catch (Exception ex)
        {
            _hostReady.TrySetException(ex);
        }
    }

    public void Dispose()
    {
        try { _controller?.Close(); } catch { }
        _controller = null;
        _core = null;
        if (_offscreenHwnd != IntPtr.Zero)
        {
            try { DestroyWindow(_offscreenHwnd); } catch { }
            _offscreenHwnd = IntPtr.Zero;
        }
        _httpClient.Dispose();
    }

    /// <summary>
    /// 全部已启用脚本同时并发竞速（单脚本内部频控不变）+ 首选脚本优先采用；acceptLossyImmediately 为 true 时首个可播结果立即返回（先播后升级）
    /// </summary>
    public async Task<(string? Url, string Quality, string ScriptName)> GetMusicUrlFromScriptsAsync(
        IReadOnlyList<LxScriptItem> allScripts,
        string? activeScriptId,
        SongItem song,
        string preferQuality,
        Func<string, Task<bool>>? urlValidator,
        CancellationToken ct,
        bool acceptLossyImmediately = false)
    {
        if (allScripts == null || allScripts.Count == 0) return (null, "", "");

        var ordered = allScripts
            .Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.ScriptContent))
            .OrderByDescending(s => !string.IsNullOrWhiteSpace(activeScriptId) && s.Id == activeScriptId)
            .ToList();

        if (ordered.Count == 0) return (null, "", "");

        bool wantsLossless = preferQuality.StartsWith("flac", StringComparison.OrdinalIgnoreCase) && !acceptLossyImmediately;
        (string? Url, string Quality, string ScriptName)? fallback = null;

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = ordered
            .Select(s => EvaluateSingleScriptAsync(s, song, preferQuality, urlValidator, raceCts.Token))
            .ToList();

        bool startedLosslessGraceWindow = false;
        while (tasks.Count > 0)
        {
            var finished = await Task.WhenAny(tasks);
            tasks.Remove(finished);

            (string? Url, string Quality, string ScriptName) res;
            try
            {
                res = await finished;
            }
            catch
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(res.Url)) continue;

            bool isLossless = res.Quality.StartsWith("flac", StringComparison.OrdinalIgnoreCase) ||
                              res.Url.Contains(".flac", StringComparison.OrdinalIgnoreCase);
            if (!wantsLossless || isLossless)
            {
                raceCts.Cancel();
                return res;
            }

            fallback ??= res;
            if (!startedLosslessGraceWindow && tasks.Count > 0)
            {
                startedLosslessGraceWindow = true;
                raceCts.CancelAfter(TimeSpan.FromMilliseconds(1200));
            }
        }

        return fallback ?? (null, "", "");
    }

    /// <summary>
    /// 单独调用指定脚本解析歌曲直链（在其独立专区标签或底栏指定源时，未勾选全局自动轮询也允许直连测试）
    /// </summary>
    public async Task<(string? Url, string Quality, string ScriptName)> GetMusicUrlFromSingleScriptAsync(
        LxScriptItem script,
        SongItem song,
        string preferQuality,
        Func<string, Task<bool>>? urlValidator,
        CancellationToken ct)
    {
        if (script == null || string.IsNullOrWhiteSpace(script.ScriptContent))
        {
            return (null, "", "");
        }

        return await EvaluateSingleScriptAsync(script, song, preferQuality, urlValidator, ct);
    }

    private async Task<(string? Url, string Quality, string ScriptName)> EvaluateSingleScriptAsync(
        LxScriptItem script,
        SongItem song,
        string preferQuality,
        Func<string, Task<bool>>? urlValidator,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return (null, "", "");

        var (url, quality) = await GetMusicUrlAsync(script, song, preferQuality, ct);
        if (string.IsNullOrWhiteSpace(url)) return (null, "", "");

        if (urlValidator != null && !await urlValidator(url))
        {
            return (null, "", "");
        }

        return (url, quality, script.Name);
    }

    /// <summary>
    /// 读取指定洛雪脚本支持的子平台与最高音质摘要（已初始化优先读真实 Sources，未初始化先静态识别）
    /// </summary>
    public (IReadOnlyList<string> SupportedPlatforms, string QualitySummary) GetScriptCapabilitiesSummary(LxScriptItem script)
    {
        string[] knownPlatforms = ["tx", "kg", "kw", "mg", "wy"];
        string[] knownQualities = ["master", "atmos_plus", "atmos", "hires", "flac24bit", "flac", "320k", "128k"];
        var platforms = new List<string>();
        var qualities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (script != null &&
            _verifiedPlatformsByScript.TryGetValue(script.Id, out var verified) &&
            verified.Count > 0)
        {
            platforms.AddRange(verified);
        }

        if (script != null &&
            _runners.TryGetValue(script.Id, out var state) &&
            state.Initialized &&
            state.Sources.ValueKind == JsonValueKind.Object)
        {
            bool useDeclaredPlatforms = platforms.Count == 0;
            foreach (var key in knownPlatforms)
            {
                if (!state.Sources.TryGetProperty(key, out var cfg) || !HasArrayValue(cfg, "actions", "musicUrl"))
                {
                    continue;
                }

                if (useDeclaredPlatforms)
                {
                    platforms.Add(key);
                }
                foreach (var q in knownQualities)
                {
                    if (HasArrayValue(cfg, "qualitys", q))
                    {
                        qualities.Add(q);
                    }
                }
            }
        }
        else if (script != null && !string.IsNullOrWhiteSpace(script.ScriptContent))
        {
            var content = script.ScriptContent;
            // 优先静态匹配 MUSIC_QUALITY / sources 配置块中的平台声明，避免注释或杂项字符串造成误判
            var blockMatch = global::System.Text.RegularExpressions.Regex.Match(
                content,
                @"(?:MUSIC_QUALITY|sources)\s*[:=]\s*\{[\s\S]{0,2000}?\}",
                global::System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var scanScope = blockMatch.Success ? blockMatch.Value : content;

            foreach (var key in knownPlatforms)
            {
                if (global::System.Text.RegularExpressions.Regex.IsMatch(
                        scanScope,
                        $@"(?:[""']{key}[""']|\b{key}\b)\s*:",
                        global::System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    platforms.Add(key);
                }
            }

            foreach (var q in knownQualities)
            {
                if (content.Contains($"\"{q}\"", StringComparison.OrdinalIgnoreCase) ||
                    content.Contains($"'{q}'", StringComparison.OrdinalIgnoreCase))
                {
                    qualities.Add(q);
                }
            }
        }

        // 若脚本文本经混淆导致静态扫描未提取到标签，提供通用默认全平台能力并触发后台预热
        if (platforms.Count == 0)
        {
            platforms.AddRange(["tx", "wy", "kg", "kw", "mg"]);
        }

        string qualitySummary = qualities.Contains("master")
            ? "最高母带 / Hi-Res / FLAC"
            : (qualities.Contains("flac24bit") || qualities.Contains("hires")
                ? "最高 24bit Hi-Res / FLAC"
                : (qualities.Contains("flac")
                    ? "最高无损 FLAC / 320k"
                    : (qualities.Contains("320k")
                        ? "最高极高 320k"
                        : "Hi-Res / FLAC / 320k")));

        return (platforms, qualitySummary);
    }

    /// <summary>
    /// 后台静默预热已导入脚本，消除切换专区标签与首次点播时的 Worker 冷启动延迟
    /// </summary>
    public void PreWarmScripts(IEnumerable<LxScriptItem> scripts)
    {
        var list = scripts?
            .Where(s => s != null && !string.IsNullOrWhiteSpace(s.ScriptContent))
            .ToList();
        if (list == null || list.Count == 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await _hostReady.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch
            {
                return;
            }

            foreach (var script in list)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    await EnsureInitializedAsync(script, cts.Token);
                    await Task.Delay(120);
                }
                catch
                {
                    // 单脚本预热失败不影响后续脚本与主流程
                }
            }
        });
    }

    /// <summary>
    /// 使用指定脚本解析歌曲直链，自动匹配最佳子源（tx/kg/kw/mg/wy）并补齐原生 ID/Hash，返回 (url, 实际音质)
    /// </summary>
    public async Task<(string? Url, string Quality)> GetMusicUrlAsync(
        LxScriptItem script, SongItem song, string preferQuality, CancellationToken ct)
    {
        if (script == null || string.IsNullOrWhiteSpace(script.ScriptContent)) return (null, "");

        var state = await EnsureInitializedAsync(script, ct);
        if (state == null || state.Sources.ValueKind != JsonValueKind.Object) return (null, "");

        var nativeLxSource = MapSongSourceToLxKey(song.Source);
        bool wantsLossless = preferQuality.StartsWith("flac", StringComparison.OrdinalIgnoreCase) ||
                             preferQuality.Equals("hires", StringComparison.OrdinalIgnoreCase) ||
                             preferQuality.Equals("master", StringComparison.OrdinalIgnoreCase) ||
                             preferQuality.StartsWith("atmos", StringComparison.OrdinalIgnoreCase);

        // 收集该脚本支持 musicUrl 的全部子源并按匹配度与无损能力排序
        var candidates = new List<(string Key, JsonElement Cfg, int Score)>();
        foreach (var key in new[] { "tx", "kg", "kw", "mg", "wy" })
        {
            if (!state.Sources.TryGetProperty(key, out var cfg) || !HasArrayValue(cfg, "actions", "musicUrl"))
            {
                continue;
            }

            int score = 0;
            if (key == nativeLxSource) score += 100;
            if (HasArrayValue(cfg, "qualitys", "master") || HasArrayValue(cfg, "qualitys", "flac24bit") || HasArrayValue(cfg, "qualitys", "hires")) score += 30;
            else if (HasArrayValue(cfg, "qualitys", "flac")) score += 20;
            else if (HasArrayValue(cfg, "qualitys", "320k")) score += 10;

            // 普通网易云歌曲若脚本本身对 wy 支持无损，无需跨平台搜歌，小幅优先
            if (nativeLxSource == "wy" && key == "wy" &&
                (HasArrayValue(cfg, "qualitys", "flac") || HasArrayValue(cfg, "qualitys", "flac24bit") || HasArrayValue(cfg, "qualitys", "hires") || HasArrayValue(cfg, "qualitys", "master")))
            {
                score += 15;
            }

            candidates.Add((key, cfg, score));
        }

        if (candidates.Count == 0) return (null, "");

        (string? Url, string Quality)? fallback = null;
        foreach (var (source, srcCfg, _) in candidates.OrderByDescending(c => c.Score))
        {
            if (ct.IsCancellationRequested) break;

            // 确保歌曲具备当前子源所需的原生 songmid / hash（第三方专区歌曲本身已带，0 开销直接通过）
            if (!await _thirdPartyService.EnsurePlatformMetaAsync(song, source, ct))
            {
                continue;
            }

            var qualityCandidates = BuildQualityFallbackChain(srcCfg, song, source, preferQuality);
            foreach (var quality in qualityCandidates)
            {
                if (ct.IsCancellationRequested) break;

                var url = await InvokeMusicUrlOnceAsync(script.Id, state, song, source, quality, ct);
                if (string.IsNullOrWhiteSpace(url)) continue;

                bool gotLossless = quality.StartsWith("flac", StringComparison.OrdinalIgnoreCase) ||
                                   quality.Equals("hires", StringComparison.OrdinalIgnoreCase) ||
                                   quality.Equals("master", StringComparison.OrdinalIgnoreCase) ||
                                   quality.StartsWith("atmos", StringComparison.OrdinalIgnoreCase) ||
                                   url.Contains(".flac", StringComparison.OrdinalIgnoreCase);
                if (!wantsLossless || gotLossless)
                {
                    return (url, quality);
                }

                fallback ??= (url, quality);
                break; // 当前子源仅拿到有损，继续看下一个子源是否有无损
            }
        }

        return fallback ?? (null, "");
    }

    private async Task<string?> InvokeMusicUrlOnceAsync(
        string scriptId, RunnerState state, SongItem song, string source, string quality, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["source"] = source,
            ["action"] = "musicUrl",
            ["info"] = new JsonObject
            {
                ["type"] = quality,
                ["musicInfo"] = BuildMusicInfo(song, source, quality)
            }
        };

        JsonElement result;
        try
        {
            var sw = global::System.Diagnostics.Stopwatch.StartNew();
            result = await InvokeAsync(scriptId, payload, ct);
            sw.Stop();
            state.LastLatencyMs = (int)Math.Max(1, sw.ElapsedMilliseconds);
            state.LastError = null;
        }
        catch (Exception ex)
        {
            state.LastError = ex.Message;
            return null;
        }

        string? url = null;
        if (result.ValueKind == JsonValueKind.String) url = result.GetString();
        else if (result.ValueKind == JsonValueKind.Object)
        {
            if (result.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String) url = u.GetString();
            else if (result.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String) url = d.GetString();
        }
        if (string.IsNullOrWhiteSpace(url)) url = state.LastMusicUrl;
        state.LastMusicUrl = null;
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;

        var finalUrl = await ResolveAudioUrlAsync(url, ct);
        if (string.IsNullOrWhiteSpace(finalUrl)) return null;

        // 执行防短提示音 / 试听广告与非音频内容校验（对齐交接文档 3.1）
        var (valid, reason, _) = await ValidateAudioStreamSizeAsync(_httpClient, finalUrl, song.DurationMs, ct);
        if (!valid)
        {
            state.LastError = string.IsNullOrWhiteSpace(reason) ? "音频直链校验未通过" : reason;
            return null;
        }

        return finalUrl;
    }

    private static List<string> BuildQualityFallbackChain(
        JsonElement srcCfg, SongItem song, string source, string preferQuality)
    {
        string[] order = (preferQuality ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "master" => ["master", "atmos_plus", "atmos", "hires", "flac24bit", "flac", "320k", "128k"],
            "atmos_plus" or "atmos" or "dolby" => ["atmos_plus", "atmos", "master", "hires", "flac24bit", "flac", "320k", "128k"],
            "flac24bit" or "hires" => ["hires", "flac24bit", "master", "flac", "320k", "128k"],
            "flac" => ["flac", "hires", "flac24bit", "320k", "128k"],
            "320k" => ["320k", "128k"],
            _ => ["128k"]
        };

        var result = new List<string>();
        foreach (var q in order)
        {
            if (!HasArrayValue(srcCfg, "qualitys", q)) continue;
            // 酷狗必须具备对应档位的真实文件 hash 才能请求该档位
            if (source == "kg" && string.IsNullOrWhiteSpace(GetKugouHashForQuality(song, q, strict: true)))
            {
                continue;
            }
            result.Add(q);
        }

        if (result.Count == 0)
        {
            var anySupported = new[] { "master", "atmos_plus", "atmos", "hires", "flac24bit", "flac", "320k", "128k" }
                .FirstOrDefault(q => HasArrayValue(srcCfg, "qualitys", q));
            if (anySupported != null) result.Add(anySupported);
        }
        return result;
    }

    private static string MapSongSourceToLxKey(string? songSource) =>
        (songSource ?? string.Empty).ToLowerInvariant() switch
        {
            "qq" or "tx" => "tx",
            "kugou" or "kg" => "kg",
            "kuwo" or "kw" => "kw",
            "migu" or "mg" => "mg",
            _ => "wy"
        };

    /// <summary>
    /// 同步无阻塞查询当前已启用落雪脚本对指定歌曲支持的音质标识集合（全音质白名单 128k ~ master，严禁发并发探测请求以防 429）
    /// </summary>
    public HashSet<string> GetSupportedQualitiesForSong(IReadOnlyList<LxScriptItem>? allScripts, SongItem song)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (allScripts == null || allScripts.Count == 0 || song == null) return result;

        var nativeKey = MapSongSourceToLxKey(song.Source);
        bool restrictToNative = nativeKey != "wy";
        string[] knownQualities = ["128k", "320k", "flac", "flac24bit", "hires", "atmos", "atmos_plus", "master"];

        foreach (var script in allScripts)
        {
            if (!script.Enabled || string.IsNullOrWhiteSpace(script.ScriptContent)) continue;

            if (_runners.TryGetValue(script.Id, out var state) &&
                state.Initialized &&
                state.Sources.ValueKind == JsonValueKind.Object)
            {
                int addedForNative = 0;
                if (restrictToNative &&
                    state.Sources.TryGetProperty(nativeKey, out var nativeCfg) &&
                    HasArrayValue(nativeCfg, "actions", "musicUrl"))
                {
                    foreach (var q in knownQualities)
                    {
                        if (HasArrayValue(nativeCfg, "qualitys", q))
                        {
                            result.Add(q);
                            addedForNative++;
                        }
                    }
                }

                // 若歌曲无对应原生平台支持（或本身为 wy 跨源匹配），回退汇总该脚本所有声明平台的 qualitys
                if (!restrictToNative || addedForNative == 0)
                {
                    foreach (var key in new[] { "wy", "tx", "kw", "kg", "mg" })
                    {
                        if (!state.Sources.TryGetProperty(key, out var cfg) ||
                            !HasArrayValue(cfg, "actions", "musicUrl"))
                        {
                            continue;
                        }

                        foreach (var q in knownQualities)
                        {
                            if (HasArrayValue(cfg, "qualitys", q))
                            {
                                result.Add(q);
                            }
                        }
                    }
                }
            }
            else
            {
                foreach (var q in knownQualities)
                {
                    if (script.ScriptContent.Contains($"\"{q}\"", StringComparison.OrdinalIgnoreCase) ||
                        script.ScriptContent.Contains($"'{q}'", StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(q);
                    }
                }
            }
        }

        return result;
    }

    private async Task<RunnerState?> EnsureInitializedAsync(LxScriptItem script, CancellationToken ct)
    {
        try
        {
            using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readyCts.CancelAfter(TimeSpan.FromSeconds(15));
            await _hostReady.Task.WaitAsync(readyCts.Token);
        }
        catch
        {
            return null;
        }

        var state = _runners.GetOrAdd(script.Id, _ => new RunnerState());
        if (state.Initialized) return state;

        Task<JsonElement> initTask;
        await _initLock.WaitAsync(ct);
        try
        {
            if (state.Initialized) return state;
            if (state.InitTcs == null)
            {
                var homepage = script.Homepage;
                if (string.IsNullOrWhiteSpace(homepage))
                {
                    var hm = global::System.Text.RegularExpressions.Regex.Match(
                        script.ScriptContent[..Math.Min(script.ScriptContent.Length, 2048)],
                        @"@homepage\s+([^\r\n\*]+)",
                        global::System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (hm.Success) homepage = hm.Groups[1].Value.Trim();
                }
                state.LastError = null;
                state.InitTcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                var msg = new JsonObject
                {
                    ["cmd"] = "init",
                    ["scriptId"] = script.Id,
                    ["script"] = script.ScriptContent,
                    ["scriptInfo"] = new JsonObject
                    {
                        ["name"] = script.Name,
                        ["description"] = script.Description,
                        ["version"] = script.Version,
                        ["author"] = script.Author,
                        ["homepage"] = homepage ?? "",
                        ["rawScript"] = script.ScriptContent
                    }
                };
                PostToHost(msg);
            }
            initTask = state.InitTcs.Task;
        }
        finally
        {
            _initLock.Release();
        }

        try
        {
            // 部分脚本初始化会先联网校验更新/密钥，放宽至 15 秒
            var sources = await initTask.WaitAsync(TimeSpan.FromSeconds(15), ct);
            state.Sources = sources;
            state.Initialized = true;
            state.LastError = null;
            return state;
        }
        catch (Exception ex)
        {
            // 初始化失败则记录原因并重置，允许下次重试
            state.LastError = ex is TimeoutException ? "脚本初始化超时（未调用 inited）" : ex.Message;
            state.InitTcs = null;
            return null;
        }
    }

    /// <summary>
    /// 对指定落雪脚本执行全平台并发双参考曲目探活（对齐交接文档 4.3：测出真实可用平台列表 VerifiedPlatformsByScript，坏平台不露出）
    /// </summary>
    public async Task<(bool Ok, int LatencyMs, string Detail)> TestScriptLatencyAsync(LxScriptItem script, CancellationToken ct)
    {
        if (script == null || string.IsNullOrWhiteSpace(script.ScriptContent))
            return (false, -1, "脚本内容为空");

        try
        {
            using var testCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            testCts.CancelAfter(TimeSpan.FromSeconds(18));

            var state = await EnsureInitializedAsync(script, testCts.Token);
            if (state == null || state.Sources.ValueKind != JsonValueKind.Object)
            {
                var err = _runners.TryGetValue(script.Id, out var failedSt) && !string.IsNullOrWhiteSpace(failedSt.LastError)
                    ? failedSt.LastError!
                    : "脚本初始化失败";
                _verifiedPlatformsByScript.TryRemove(script.Id, out _);
                return (false, -1, err);
            }

            // 双参考曲目：避免单曲下架/版权特殊性导致整个平台被误杀
            SongItem CreateProbeSong1() => new()
            {
                Id = "186016",
                Name = "晴天",
                Artists = [new ArtistItem { Name = "周杰伦" }],
                Album = new AlbumItem { Name = "叶惠美" },
                DurationMs = 269000,
                Source = "netease",
                QqSongMid = "0039MnYb0qxYhV",
                QqSongId = 97773,
                KuwoRid = "228908"
            };

            SongItem CreateProbeSong2() => new()
            {
                Id = "1330348068",
                Name = "起风了",
                Artists = [new ArtistItem { Name = "买辣椒也用券" }],
                Album = new AlbumItem { Name = "起风了" },
                DurationMs = 325000,
                Source = "netease",
                QqSongMid = "001xd0HI0X9GNq",
                KuwoRid = "59705776"
            };

            var declaredPlatforms = new List<(string Key, JsonElement Cfg)>();
            foreach (var srcKey in new[] { "wy", "tx", "kw", "kg", "mg" })
            {
                if (state.Sources.TryGetProperty(srcKey, out var cfg) && HasArrayValue(cfg, "actions", "musicUrl"))
                {
                    declaredPlatforms.Add((srcKey, cfg));
                }
            }

            if (declaredPlatforms.Count == 0)
            {
                _verifiedPlatformsByScript.TryRemove(script.Id, out _);
                state.LastLatencyMs = -1;
                state.LastError = "脚本未声明任何支持 musicUrl 的音源平台";
                return (false, -1, state.LastError);
            }

            // 对全部声明平台并发双曲探活
            var probeTasks = declaredPlatforms.Select(async entry =>
            {
                var (srcKey, cfg) = entry;
                var q = new[] { "320k", "128k", "flac", "flac24bit", "hires", "master" }
                    .FirstOrDefault(x => HasArrayValue(cfg, "qualitys", x)) ?? "128k";

                string? lastErr = null;
                foreach (var probeSong in new[] { CreateProbeSong1(), CreateProbeSong2() })
                {
                    if (testCts.IsCancellationRequested) break;
                    if (srcKey is "kg" or "mg")
                    {
                        if (!await _thirdPartyService.EnsurePlatformMetaAsync(probeSong, srcKey, testCts.Token))
                        {
                            continue;
                        }
                    }

                    var swPlat = global::System.Diagnostics.Stopwatch.StartNew();
                    var url = await InvokeMusicUrlOnceAsync(script.Id, state, probeSong, srcKey, q, testCts.Token);
                    swPlat.Stop();
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        return (Platform: srcKey, Ok: true, LatencyMs: (int)Math.Max(1, swPlat.ElapsedMilliseconds), Error: (string?)null);
                    }
                    if (!string.IsNullOrWhiteSpace(state.LastError))
                    {
                        lastErr = state.LastError;
                    }
                }
                return (Platform: srcKey, Ok: false, LatencyMs: -1, Error: lastErr);
            }).ToList();

            var results = await Task.WhenAll(probeTasks);
            var verified = results.Where(r => r.Ok).OrderBy(r => r.LatencyMs).ToList();

            if (verified.Count > 0)
            {
                var verifiedKeys = verified.Select(v => v.Platform).ToList();
                _verifiedPlatformsByScript[script.Id] = verifiedKeys;
                int bestMs = verified[0].LatencyMs;
                state.LastLatencyMs = bestMs;
                state.LastError = null;
                return (true, bestMs, $"直链已验证 ({string.Join("/", verifiedKeys)}) · 延迟 {bestMs}ms");
            }

            _verifiedPlatformsByScript.TryRemove(script.Id, out _);
            var firstErr = results.Select(r => r.Error).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e))
                ?? (!string.IsNullOrWhiteSpace(state.LastError)
                    ? state.LastError!
                    : "脚本已初始化，但全部平台双曲探活均未返回有效完整音频（可能额度用完、接口失效或需卡密）");
            state.LastError = firstErr;
            state.LastLatencyMs = -1;
            return (false, -1, firstErr);
        }
        catch (OperationCanceledException)
        {
            return (false, -1, "测速超时");
        }
        catch (Exception ex)
        {
            return (false, -1, ex.Message);
        }
    }

    /// <summary>
    /// 精准校验音频直链是否有效且非短提示音/试听广告（对齐交接文档 3.1 validateAudioStreamSize，绝不误杀高音质与严格 CDN）
    /// </summary>
    public static async Task<(bool IsValid, string? FailureReason, long? TotalBytes)> ValidateAudioStreamSizeAsync(
        HttpClient httpClient, string url, long durationMs, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "无效的音频链接", null);
        }

        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(5));

            string currentUrl = url;
            HttpResponseMessage? resp = null;
            try
            {
                for (int hop = 0; hop <= 5; hop++)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, currentUrl);
                    req.Headers.Range = new global::System.Net.Http.Headers.RangeHeaderValue(0, 0);
                    req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36");
                    ApplyRefererForAudioUrl(req, currentUrl);

                    resp?.Dispose();
                    resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);
                    int code = (int)resp.StatusCode;

                    if (hop < 5 && code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
                    {
                        var nextUri = resp.Headers.Location.IsAbsoluteUri
                            ? resp.Headers.Location
                            : new Uri(new Uri(currentUrl), resp.Headers.Location);
                        currentUrl = nextUri.AbsoluteUri;
                        continue;
                    }
                    break;
                }

                if (resp == null) return (true, null, null);
                int statusCode = (int)resp.StatusCode;

                // 405 / 416 表示服务器不支持 Range=0-0，直接放行绝不误杀
                if (statusCode is 405 or 416)
                {
                    return (true, null, null);
                }

                if (statusCode >= 400)
                {
                    return (false, $"音频链接不可用 (HTTP {statusCode})", null);
                }

                var contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase) ||
                    contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase) ||
                    contentType.Contains("text/plain", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, $"返回了非音频内容 ({contentType})", null);
                }

                long? totalBytes = resp.Content.Headers.ContentRange?.Length;
                if (!totalBytes.HasValue && resp.StatusCode == global::System.Net.HttpStatusCode.OK)
                {
                    totalBytes = resp.Content.Headers.ContentLength;
                }

                // 无法得知总字节数或歌曲原时长 < 60s 时放行
                if (!totalBytes.HasValue || totalBytes.Value <= 0 || durationMs < 60_000)
                {
                    return (true, null, totalBytes);
                }

                long durationSec = durationMs / 1000L;
                long minBytes = Math.Min(600_000L, Math.Max(320_000L, durationSec * 4000L));
                if (totalBytes.Value < minBytes)
                {
                    long kb = Math.Max(1L, totalBytes.Value / 1024L);
                    return (false, $"返回了短提示音频/试听（仅 {kb} KB），可能公益额度已用完或需赞助版卡密", totalBytes);
                }

                return (true, null, totalBytes);
            }
            finally
            {
                resp?.Dispose();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, "请求已取消", null);
        }
        catch
        {
            // 网络探测超时或瞬时错误放行，不误杀高音质和严格 CDN
            return (true, null, null);
        }
    }

    private static void ApplyRefererForAudioUrl(HttpRequestMessage req, string url)
    {
        if (url.Contains("126.net", StringComparison.OrdinalIgnoreCase) || url.Contains("163.com", StringComparison.OrdinalIgnoreCase))
            req.Headers.Referrer = new Uri("https://music.163.com/");
        else if (url.Contains("qq.com", StringComparison.OrdinalIgnoreCase))
            req.Headers.Referrer = new Uri("https://y.qq.com/");
        else if (url.Contains("bilivideo", StringComparison.OrdinalIgnoreCase) || url.Contains("hdslb", StringComparison.OrdinalIgnoreCase))
            req.Headers.Referrer = new Uri("https://www.bilibili.com/");
        else if (url.Contains("douyin", StringComparison.OrdinalIgnoreCase) || url.Contains("byte", StringComparison.OrdinalIgnoreCase))
            req.Headers.Referrer = new Uri("https://music.douyin.com/");
        else if (url.Contains("music.gdstudio.org", StringComparison.OrdinalIgnoreCase))
            req.Headers.Referrer = new Uri("https://music.gdstudio.org/");
    }

    /// <summary>
    /// 安全更新或追加 URL 的 ?key= 查询参数（保持原有其他参数完整）
    /// </summary>
    public static string ApplyQueryKeyToUrl(string sourceUrl, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl)) return sourceUrl;
        var trimmedKey = (apiKey ?? string.Empty).Trim();
        if (!Uri.TryCreate(sourceUrl.Trim(), UriKind.Absolute, out var uri))
            return sourceUrl;

        var parts = new List<(string Key, string Value)>();
        bool replaced = false;
        var rawQuery = uri.Query.TrimStart('?');
        if (!string.IsNullOrEmpty(rawQuery))
        {
            foreach (var seg in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = seg.IndexOf('=');
                string k = eq >= 0 ? Uri.UnescapeDataString(seg[..eq]) : Uri.UnescapeDataString(seg);
                string v = eq >= 0 ? Uri.UnescapeDataString(seg[(eq + 1)..]) : string.Empty;
                if (k.Equals("key", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("apikey", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("api_key", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("token", StringComparison.OrdinalIgnoreCase))
                {
                    if (!replaced)
                    {
                        if (!string.IsNullOrEmpty(trimmedKey))
                        {
                            parts.Add((k, trimmedKey));
                        }
                        replaced = true;
                    }
                }
                else
                {
                    parts.Add((k, v));
                }
            }
        }

        if (!replaced && !string.IsNullOrEmpty(trimmedKey))
        {
            parts.Add(("key", trimmedKey));
        }

        var builder = new UriBuilder(uri)
        {
            Query = string.Join("&", parts.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"))
        };
        return builder.Uri.AbsoluteUri;
    }

    /// <summary>
    /// 按需更新脚本卡密：在线脚本安全更新 ?key= 后带 lx-music-desktop UA 重新拉取完整脚本，本地脚本替换内联 API_KEY 常量，完成后销毁旧沙箱
    /// </summary>
    public async Task<(bool Ok, string Message)> UpdateScriptApiKeyAsync(LxScriptItem script, string apiKey, CancellationToken ct = default)
    {
        if (script == null) return (false, "无效的脚本对象");
        var key = (apiKey ?? string.Empty).Trim();

        if (!string.IsNullOrWhiteSpace(script.SourceUrl) &&
            script.SourceUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var updatedUrl = ApplyQueryKeyToUrl(script.SourceUrl, key);
            var (fetchedOk, fetchedContent, fetchErr) = await FetchOnlineScriptAsync(updatedUrl, ct);
            if (!fetchedOk || string.IsNullOrWhiteSpace(fetchedContent))
            {
                return (false, fetchErr ?? "重新拉取在线脚本失败");
            }

            ApplyFetchedScriptMetadata(script, fetchedContent, updatedUrl);
            RemoveScriptRunner(script.Id);
            script.NotifyApiKeyUiChanged();
            return (true, string.IsNullOrEmpty(key) ? "已清除卡密并重新拉取脚本" : "卡密已更新并重新拉取最新脚本");
        }

        // 本地导入脚本：替换内联 API_KEY / apiKey / SECRET_KEY 常量
        var inlineRegex = new global::System.Text.RegularExpressions.Regex(
            @"((?:const|let|var)\s+(?:API_KEY|apiKey|SECRET_KEY)\s*=\s*)([""'])([^""']*)\2");
        if (!inlineRegex.IsMatch(script.ScriptContent))
        {
            return (false, "该本地脚本未检测到内联 API_KEY/apiKey/SECRET_KEY 声明，无法自动写入卡密");
        }

        var escapedKey = key.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("'", "\\'");
        script.ScriptContent = inlineRegex.Replace(script.ScriptContent, m => $"{m.Groups[1].Value}{m.Groups[2].Value}{escapedKey}{m.Groups[2].Value}", 1);
        RemoveScriptRunner(script.Id);
        script.NotifyApiKeyUiChanged();
        return (true, string.IsNullOrEmpty(key) ? "已清空脚本内联卡密" : "已更新本地脚本卡密");
    }

    /// <summary>
    /// 完整在线更新流程（对齐交接文档 2.2–2.4）：
    /// 按 sourceUrl → 头部声明 → updateAlert.updateUrl 直连拉取，主地址无变化时补探 updateAlert，
    /// 响应为网页时返回 WebpageFallback 供前端跳浏览器，合法脚本原地覆盖并自动保留原卡密/ID/启用状态
    /// </summary>
    public async Task<LxUpdateOutcome> RefreshOnlineScriptWithDetailsAsync(
        LxScriptItem script, string? overrideUrl = null, CancellationToken ct = default)
    {
        if (script == null)
        {
            return new LxUpdateOutcome(false, false, false, false, null, "无效的脚本对象", "", "");
        }

        var oldVer = script.Version;
        var alert = GetUpdateAlert(script.Id);
        var alertUrl = !string.IsNullOrWhiteSpace(alert?.UpdateUrl) ? alert!.UpdateUrl : script.UpdateAlertUrl;
        var primaryUrl = !string.IsNullOrWhiteSpace(overrideUrl)
            ? overrideUrl.Trim()
            : LxScriptItem.ResolveEffectiveUpdateUrl(script, alertUrl);

        if (string.IsNullOrWhiteSpace(primaryUrl))
        {
            return new LxUpdateOutcome(false, false, false, false, null, "该本地脚本未绑定在线更新链接", oldVer, oldVer);
        }

        // 若旧 SourceUrl 带 ?key= 而目标更新链接未带 key，自动沿用原卡密
        var oldQueryKey = LxScriptItem.ExtractQueryApiKey(script.SourceUrl);
        if (!string.IsNullOrWhiteSpace(oldQueryKey) && string.IsNullOrWhiteSpace(LxScriptItem.ExtractQueryApiKey(primaryUrl)))
        {
            primaryUrl = ApplyQueryKeyToUrl(primaryUrl, oldQueryKey);
        }

        var (ok, content, err, isWebpage) = await FetchOnlineScriptInternalAsync(primaryUrl, ct);
        string usedUrl = primaryUrl;

        // 次地址自动补探：若主地址拉回的内容与本地完全一致，且 updateAlert.updateUrl 是不同的合法 HTTP(S) 链接，再补探一次
        if (ok &&
            !string.IsNullOrWhiteSpace(content) &&
            string.Equals(content.Trim(), (script.ScriptContent ?? string.Empty).Trim(), StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(alertUrl) &&
            Uri.TryCreate(alertUrl.Trim(), UriKind.Absolute, out var alertUri) &&
            alertUri.Scheme is "http" or "https" &&
            !string.Equals(alertUri.AbsoluteUri, primaryUrl, StringComparison.OrdinalIgnoreCase))
        {
            var secondaryUrl = alertUri.AbsoluteUri;
            if (!string.IsNullOrWhiteSpace(oldQueryKey) && string.IsNullOrWhiteSpace(LxScriptItem.ExtractQueryApiKey(secondaryUrl)))
            {
                secondaryUrl = ApplyQueryKeyToUrl(secondaryUrl, oldQueryKey);
            }
            var sec = await FetchOnlineScriptInternalAsync(secondaryUrl, ct);
            if (sec.Ok && !string.IsNullOrWhiteSpace(sec.Content))
            {
                content = sec.Content;
                usedUrl = secondaryUrl;
            }
            else if (sec.IsWebpage)
            {
                return new LxUpdateOutcome(false, false, false, true, secondaryUrl,
                    "作者推送的新版本位于网页下载页（蓝奏云 / Releases / 发卡网等），请前往浏览器下载后原地覆盖。", oldVer, oldVer);
            }
        }

        if (isWebpage)
        {
            return new LxUpdateOutcome(false, false, false, true, primaryUrl,
                "更新链接指向网页下载页而非直链脚本，请前往浏览器下载新版脚本后通过「文件覆盖」完成更新。", oldVer, oldVer);
        }

        if (!ok || string.IsNullOrWhiteSpace(content))
        {
            return new LxUpdateOutcome(false, false, false, false, null, err ?? "在线拉取脚本失败", oldVer, oldVer);
        }

        return ReplaceScriptContentInPlace(script, content, usedUrl, saveBoundSourceUrl: !string.IsNullOrWhiteSpace(overrideUrl) || !string.IsNullOrWhiteSpace(script.SourceUrl) || usedUrl != primaryUrl);
    }

    /// <summary>
    /// 原地覆盖脚本源码（兼容在线更新、本地 .js 覆盖与粘贴新版覆盖）：严格保留原 ID/启用状态，自动回填原内联卡密，清除更新提醒并销毁旧沙箱
    /// </summary>
    public LxUpdateOutcome ReplaceScriptContentInPlace(
        LxScriptItem script, string newContent, string? newSourceUrl = null, bool saveBoundSourceUrl = true)
    {
        var oldVer = script.Version ?? "1.0.0";
        var oldContent = (script.ScriptContent ?? string.Empty).Trim();
        var oldInlineKey = LxScriptItem.ExtractInlineApiKeyValue(script.ScriptContent);

        var cleaned = (newContent ?? string.Empty).TrimStart('\uFEFF');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return new LxUpdateOutcome(false, false, false, false, null, "新脚本内容为空", oldVer, oldVer);
        }

        // 若旧脚本含内联卡密而新版为空占位符，自动回填原卡密
        cleaned = LxScriptItem.RestoreInlineApiKeyIfEmpty(cleaned, oldInlineKey);

        bool sourceUrlChanged = saveBoundSourceUrl &&
                                !string.IsNullOrWhiteSpace(newSourceUrl) &&
                                !string.Equals(script.SourceUrl, newSourceUrl, StringComparison.Ordinal);
        if (sourceUrlChanged)
        {
            script.SourceUrl = newSourceUrl!;
        }

        bool contentSame = string.Equals(cleaned.Trim(), oldContent, StringComparison.Ordinal);
        var parsed = NeteaseApiClient.ParseLxScriptHeader(cleaned, script.Name);
        var newVer = !string.IsNullOrWhiteSpace(parsed.Version) ? parsed.Version : oldVer;

        if (contentSame && string.Equals(oldVer, newVer, StringComparison.OrdinalIgnoreCase))
        {
            DismissUpdateAlert(script.Id);
            script.UpdateAlertLog = string.Empty;
            script.UpdateAlertUrl = string.Empty;
            script.NotifyApiKeyUiChanged();
            var upMsg = sourceUrlChanged
                ? $"「{script.Name}」已绑定更新链接，当前已是最新版本（v{oldVer}）"
                : $"「{script.Name}」已是最新版本（v{oldVer}）";
            return new LxUpdateOutcome(true, false, true, false, null, upMsg, oldVer, newVer);
        }

        ApplyFetchedScriptMetadata(script, cleaned, saveBoundSourceUrl && !string.IsNullOrWhiteSpace(newSourceUrl) ? newSourceUrl! : script.SourceUrl);
        RemoveScriptRunner(script.Id);
        script.UpdateAlertLog = string.Empty;
        script.UpdateAlertUrl = string.Empty;
        script.NotifyApiKeyUiChanged();

        string msg = !string.Equals(oldVer, script.Version, StringComparison.OrdinalIgnoreCase)
            ? $"「{script.Name}」已更新：v{oldVer} → v{script.Version}"
            : $"「{script.Name}」脚本内容已更新（v{script.Version}）";
        return new LxUpdateOutcome(true, true, false, false, null, msg, oldVer, script.Version ?? oldVer);
    }

    /// <summary>
    /// 重新拉取在线脚本最新版本并热销毁旧沙箱（兼容旧调用签名）
    /// </summary>
    public async Task<(bool Ok, string Message)> RefreshOnlineScriptAsync(LxScriptItem script, CancellationToken ct = default)
    {
        var outcome = await RefreshOnlineScriptWithDetailsAsync(script, null, ct);
        return (outcome.Ok, outcome.Message);
    }

    /// <summary>
    /// 携带 lx-music-desktop/2.0.0 UA 拉取在线脚本并校验返回体非 HTML/JSON 错误页
    /// </summary>
    public async Task<(bool Ok, string? Content, string? Error)> FetchOnlineScriptAsync(string url, CancellationToken ct = default)
    {
        var (ok, content, err, _) = await FetchOnlineScriptInternalAsync(url, ct);
        return (ok, content, err);
    }

    private async Task<(bool Ok, string? Content, string? Error, bool IsWebpage)> FetchOnlineScriptInternalAsync(string url, CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));

            string currentUrl = url.Trim();
            HttpResponseMessage? resp = null;
            try
            {
                for (int hop = 0; hop <= 5; hop++)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, currentUrl);
                    req.Headers.TryAddWithoutValidation("User-Agent", "lx-music-desktop/2.0.0");
                    req.Headers.CacheControl = new global::System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
                    resp?.Dispose();
                    resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
                    int code = (int)resp.StatusCode;
                    if (hop < 5 && code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
                    {
                        var nextUri = resp.Headers.Location.IsAbsoluteUri
                            ? resp.Headers.Location
                            : new Uri(new Uri(currentUrl), resp.Headers.Location);
                        currentUrl = nextUri.AbsoluteUri;
                        continue;
                    }
                    break;
                }

                if (resp == null) return (false, null, "网络请求无响应", false);
                var text = await resp.Content.ReadAsStringAsync(cts.Token);
                var headSample = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
                var head300 = headSample[..Math.Min(headSample.Length, 300)].ToLowerInvariant();
                bool looksHtml = head300.Contains("<!doctype html", StringComparison.Ordinal) ||
                                 head300.Contains("<html", StringComparison.Ordinal) ||
                                 head300.Contains("<head>", StringComparison.Ordinal) ||
                                 head300.Contains("<head ", StringComparison.Ordinal);

                if (looksHtml)
                {
                    return (false, null, "服务器返回了 HTML 网页而非脚本直链", true);
                }

                if (!resp.IsSuccessStatusCode)
                {
                    return (false, null, $"拉取失败 (HTTP {(int)resp.StatusCode})：{TrimShortError(text)}", false);
                }

                if (string.IsNullOrWhiteSpace(headSample))
                {
                    return (false, null, "拉取结果为空", false);
                }

                if (headSample.StartsWith('{'))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(headSample);
                        var r = doc.RootElement;
                        var msg = GetStr(r, "msg") ?? GetStr(r, "message") ?? GetStr(r, "error") ?? TrimShortError(headSample);
                        return (false, null, $"服务器拒绝返回脚本：{msg}", false);
                    }
                    catch
                    {
                    }
                }

                return (true, text.TrimStart('\uFEFF'), null, false);
            }
            finally
            {
                resp?.Dispose();
            }
        }
        catch (Exception ex)
        {
            return (false, null, $"拉取脚本异常：{ex.Message}", false);
        }
    }

    private static string TrimShortError(string text)
    {
        var single = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length > 120 ? single[..120] + "..." : single;
    }

    private static void ApplyFetchedScriptMetadata(LxScriptItem script, string content, string sourceUrl)
    {
        script.ScriptContent = content;
        script.SourceUrl = sourceUrl;
        var parsed = NeteaseApiClient.ParseLxScriptHeader(content, script.Name);
        if (!string.IsNullOrWhiteSpace(parsed.Name)) script.Name = parsed.Name;
        if (!string.IsNullOrWhiteSpace(parsed.Version)) script.Version = parsed.Version;
        if (!string.IsNullOrWhiteSpace(parsed.Author)) script.Author = parsed.Author;
        if (!string.IsNullOrWhiteSpace(parsed.Description)) script.Description = parsed.Description;
        if (!string.IsNullOrWhiteSpace(parsed.Homepage)) script.Homepage = parsed.Homepage;
        if (!string.IsNullOrWhiteSpace(parsed.UpdateUrl)) script.UpdateUrl = parsed.UpdateUrl;
    }

    private async Task<JsonElement> InvokeAsync(string scriptId, JsonObject payload, CancellationToken ct)
    {
        var callId = $"call_{Interlocked.Increment(ref _callSeq)}";
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCalls[callId] = tcs;
        try
        {
            PostToHost(new JsonObject
            {
                ["cmd"] = "invoke",
                ["scriptId"] = scriptId,
                ["callId"] = callId,
                ["payload"] = payload
            });
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        }
        finally
        {
            _pendingCalls.TryRemove(callId, out _);
        }
    }

    /// <summary>
    /// 在离屏 WebView2 宿主中动态执行 GD 音乐台 crc32.min.js 的 md5 签名函数（401 自愈兜底）
    /// </summary>
    public async Task<string?> EvaluateGdStudioMd5Async(string crcJsCode, string crcTag, string rawInput, CancellationToken ct)
    {
        if (_core == null || string.IsNullOrWhiteSpace(crcJsCode)) return null;

        try
        {
            await _hostReady.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        catch
        {
            return null;
        }

        var callId = $"gd_{Interlocked.Increment(ref _callSeq)}";
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCalls[callId] = tcs;
        try
        {
            PostToHost(new JsonObject
            {
                ["cmd"] = "gd-md5",
                ["scriptId"] = "__gd__",
                ["callId"] = callId,
                ["crcJs"] = crcJsCode,
                ["crcTag"] = crcTag,
                ["raw"] = rawInput
            });

            var res = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return res.ValueKind == JsonValueKind.String ? res.GetString() : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            _pendingCalls.TryRemove(callId, out _);
        }
    }

    private void PostToHost(JsonObject msg)
    {
        var json = msg.ToJsonString();
        void Send()
        {
            try { _core?.PostWebMessageAsJson(json); } catch { }
        }

        if (_dispatcher == null || _dispatcher.HasThreadAccess) Send();
        else _dispatcher.TryEnqueue(Send);
    }

    private void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(args.WebMessageAsJson);
            root = doc.RootElement.Clone();
        }
        catch
        {
            return;
        }

        var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
        var scriptId = root.TryGetProperty("scriptId", out var s) ? s.GetString() ?? "" : "";

        switch (type)
        {
            case "host-ready":
                _hostReady.TrySetResult(true);
                break;

            case "initialized":
                if (_runners.TryGetValue(scriptId, out var st1) && root.TryGetProperty("data", out var data))
                {
                    // 兼容脚本发送 { status: false, message: "..." } 主动宣告初始化失败
                    if (data.ValueKind == JsonValueKind.Object &&
                        data.TryGetProperty("status", out var statusEl) &&
                        statusEl.ValueKind == JsonValueKind.False)
                    {
                        var failMsg = data.TryGetProperty("message", out var fm) && fm.ValueKind == JsonValueKind.String
                            ? fm.GetString()
                            : "脚本返回初始化失败 (status=false)";
                        st1.LastError = failMsg;
                        st1.InitTcs?.TrySetException(new InvalidOperationException(failMsg));
                    }
                    else
                    {
                        var sources = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("sources", out var src)
                            ? src.Clone()
                            : default;
                        st1.InitTcs?.TrySetResult(sources);
                    }
                }
                break;

            case "script-error":
                if (_runners.TryGetValue(scriptId, out var st2))
                {
                    var msg = root.TryGetProperty("message", out var m) ? m.GetString() : "脚本错误";
                    st2.LastError = msg;
                    st2.InitTcs?.TrySetException(new InvalidOperationException(msg));
                }
                break;

            case "invoke-result":
                if (root.TryGetProperty("callId", out var c1) && _pendingCalls.TryGetValue(c1.GetString() ?? "", out var p1))
                {
                    p1.TrySetResult(root.TryGetProperty("result", out var r) ? r.Clone() : default);
                }
                break;

            case "invoke-error":
                if (root.TryGetProperty("callId", out var c2) && _pendingCalls.TryGetValue(c2.GetString() ?? "", out var p2))
                {
                    var msg = root.TryGetProperty("message", out var m) ? m.GetString() : "调用失败";
                    p2.TrySetException(new InvalidOperationException(msg));
                }
                break;

            case "http-request":
                _ = HandleHttpRequestAsync(scriptId, root);
                break;

            case "update-alert":
                if (!string.IsNullOrWhiteSpace(scriptId) && root.TryGetProperty("data", out var alertData))
                {
                    string log = string.Empty;
                    string updateUrl = string.Empty;
                    if (alertData.ValueKind == JsonValueKind.Object)
                    {
                        log = GetStr(alertData, "log") ?? string.Empty;
                        updateUrl = GetStr(alertData, "updateUrl") ?? string.Empty;
                    }
                    else if (alertData.ValueKind == JsonValueKind.String)
                    {
                        log = alertData.GetString() ?? string.Empty;
                    }
                    if (log.Length > 1024) log = log[..1024];
                    if (!string.IsNullOrWhiteSpace(log) || !string.IsNullOrWhiteSpace(updateUrl))
                    {
                        var alert = new LxScriptUpdateAlert(log.Trim(), updateUrl.Trim(), DateTime.UtcNow);
                        _updateAlerts[scriptId] = alert;
                        UpdateAlertReceived?.Invoke(scriptId, alert);
                    }
                }
                break;
        }
    }

    /// <summary>
    /// 代理脚本发起的 lx.request 网络请求（对齐真 LX needle 行为：默认 lx-music-request UA、Cookie 透传、支持跨协议重定向）
    /// </summary>
    private async Task HandleHttpRequestAsync(string scriptId, JsonElement msg)
    {
        var requestId = msg.GetProperty("requestId").GetString() ?? "";
        var url = msg.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
        var options = msg.TryGetProperty("options", out var o) ? o : default;

        var reply = new JsonObject
        {
            ["cmd"] = "http-response",
            ["scriptId"] = scriptId,
            ["requestId"] = requestId
        };

        try
        {
            var methodStr = GetStr(options, "method")?.ToUpperInvariant() ?? "GET";
            int timeoutMs = 15000;
            if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("timeout", out var to))
            {
                if (to.ValueKind == JsonValueKind.Number && to.TryGetInt32(out var tv)) timeoutMs = tv;
                else if (to.ValueKind == JsonValueKind.String && int.TryParse(to.GetString(), out var sv)) timeoutMs = sv;
            }

            int followMax = 5;
            if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("follow_max", out var fm) &&
                fm.ValueKind == JsonValueKind.Number && fm.TryGetInt32(out var fmv))
            {
                followMax = Math.Clamp(fmv, 0, 10);
            }

            bool isInitializing = _runners.TryGetValue(scriptId, out var runnerState) && !runnerState.Initialized;
            int maxTimeout = isInitializing ? 15000 : 12000;
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 1000, maxTimeout)));

            HttpRequestMessage BuildRequest(string targetUrl, HttpMethod httpMethod, bool includeBody)
            {
                var req = new HttpRequestMessage(httpMethod, targetUrl);
                string? contentType = null;

                if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Object)
                {
                    foreach (var h in headers.EnumerateObject())
                    {
                        var val = h.Value.ValueKind == JsonValueKind.String ? h.Value.GetString() ?? "" : h.Value.GetRawText();
                        if (h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) { contentType = val; continue; }
                        if (h.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                            h.Name.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                        req.Headers.TryAddWithoutValidation(h.Name, val);
                    }
                }
                if (!req.Headers.Contains("User-Agent"))
                {
                    req.Headers.TryAddWithoutValidation("User-Agent", "lx-music-request/2.0.0");
                }

                if (includeBody && options.ValueKind == JsonValueKind.Object)
                {
                    if (options.TryGetProperty("body", out var body) && body.ValueKind != JsonValueKind.Null && body.ValueKind != JsonValueKind.Undefined)
                    {
                        var text = body.ValueKind == JsonValueKind.String ? body.GetString() ?? "" : body.GetRawText();
                        var fallbackCt = body.ValueKind == JsonValueKind.String ? "text/plain" : "application/json";
                        req.Content = new StringContent(text, Encoding.UTF8);
                        if (!string.IsNullOrWhiteSpace(contentType) &&
                            global::System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var parsedCt))
                        {
                            req.Content.Headers.ContentType = parsedCt;
                        }
                        else
                        {
                            req.Content.Headers.ContentType = new global::System.Net.Http.Headers.MediaTypeHeaderValue(fallbackCt) { CharSet = "utf-8" };
                        }
                    }
                    else if (options.TryGetProperty("form", out var form) && form.ValueKind == JsonValueKind.Object)
                    {
                        req.Content = new FormUrlEncodedContent(form.EnumerateObject()
                            .Select(p => new KeyValuePair<string, string>(p.Name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText())));
                    }
                    else if (options.TryGetProperty("formData", out var fd) && fd.ValueKind == JsonValueKind.Object)
                    {
                        var mp = new MultipartFormDataContent();
                        foreach (var p in fd.EnumerateObject())
                            mp.Add(new StringContent(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText()), p.Name);
                        req.Content = mp;
                    }
                }

                return req;
            }

            var sw = global::System.Diagnostics.Stopwatch.StartNew();
            string currentUrl = url;
            var currentMethod = new HttpMethod(methodStr);
            bool includeBody = true;
            HttpResponseMessage? resp = null;
            try
            {
                for (int hop = 0; hop <= followMax; hop++)
                {
                    using var req = BuildRequest(currentUrl, currentMethod, includeBody);
                    resp?.Dispose();
                    resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                    int code = (int)resp.StatusCode;
                    if (hop < followMax &&
                        code is 301 or 302 or 303 or 307 or 308 &&
                        resp.Headers.Location != null)
                    {
                        var nextUri = resp.Headers.Location.IsAbsoluteUri
                            ? resp.Headers.Location
                            : new Uri(new Uri(currentUrl), resp.Headers.Location);
                        currentUrl = nextUri.AbsoluteUri;
                        if (code == 303 || ((code is 301 or 302) && currentMethod == HttpMethod.Post))
                        {
                            currentMethod = HttpMethod.Get;
                            includeBody = false;
                        }
                        continue;
                    }
                    break;
                }

                var raw = await resp!.Content.ReadAsStringAsync(cts.Token);
                sw.Stop();
                if (_runners.TryGetValue(scriptId, out var stLatency))
                {
                    stLatency.LastLatencyMs = (int)Math.Max(1, sw.ElapsedMilliseconds);
                }

                JsonNode? bodyNode;
                var trimmed = raw.TrimStart();
                if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
                {
                    try { bodyNode = JsonNode.Parse(raw); } catch { bodyNode = JsonValue.Create(raw); }
                }
                else
                {
                    bodyNode = JsonValue.Create(raw);
                }

                var headerObj = new JsonObject();
                foreach (var h in resp.Headers.Concat(resp.Content.Headers))
                {
                    if (h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase))
                    {
                        var arr = new JsonArray();
                        foreach (var v in h.Value) arr.Add(v);
                        headerObj["set-cookie"] = arr;
                    }
                    else
                    {
                        headerObj[h.Key.ToLowerInvariant()] = string.Join(", ", h.Value);
                    }
                }

                reply["response"] = new JsonObject
                {
                    ["statusCode"] = (int)resp.StatusCode,
                    ["statusMessage"] = resp.ReasonPhrase ?? "",
                    ["headers"] = headerObj,
                    ["raw"] = raw,
                    ["body"] = bodyNode?.DeepClone()
                };
                reply["body"] = bodyNode;
            }
            finally
            {
                resp?.Dispose();
            }
        }
        catch (Exception ex)
        {
            reply["error"] = ex.Message;
            if (_runners.TryGetValue(scriptId, out var stErr))
            {
                stErr.LastError = $"请求异常: {ex.Message}";
            }
        }

        PostToHost(reply);
    }

    /// <summary>
    /// 若脚本返回的是 JSON API 端点，则继续提取真实音频地址；对普通 CDN/一次性 Token 媒体直链避免额外请求或误杀
    /// </summary>
    private async Task<string?> ResolveAudioUrlAsync(string url, CancellationToken ct)
    {
        var lower = url.ToLowerInvariant();
        if (lower.Contains(".flac") || lower.Contains(".mp3") || lower.Contains(".m4a") ||
            lower.Contains(".ogg") || lower.Contains(".aac") || lower.Contains(".wav") ||
            lower.Contains(".webm") || lower.Contains("music.126.net") || lower.Contains("stream.qqmusic.qq.com") ||
            lower.Contains("sycdn.kuwo.cn") || lower.Contains("fs.ios.kugou.com") || lower.Contains("m801.") ||
            lower.Contains("m701.") || lower.Contains("freetyst.nf.migu.cn"))
        {
            return url;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new global::System.Net.Http.Headers.RangeHeaderValue(0, 0);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            // 若返回 302 跳转音频流或 403/405（可能需要播放器自定义 Referer），保持乐观直接交给播放器，不误杀
            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location != null)
            {
                var next = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location.AbsoluteUri
                    : new Uri(new Uri(url), resp.Headers.Location).AbsoluteUri;
                return next;
            }
            if (!resp.IsSuccessStatusCode) return url;

            var ctype = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (ctype.StartsWith("audio", StringComparison.OrdinalIgnoreCase) || ctype.Contains("octet-stream")) return url;

            if (ctype.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                var text = await resp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(text);
                var r = doc.RootElement;
                string? found = null;
                if (r.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String) found = u.GetString();
                else if (r.TryGetProperty("data", out var d))
                {
                    if (d.ValueKind == JsonValueKind.String) found = d.GetString();
                    else if (d.ValueKind == JsonValueKind.Object && d.TryGetProperty("url", out var du) && du.ValueKind == JsonValueKind.String) found = du.GetString();
                }
                return !string.IsNullOrWhiteSpace(found) && found.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? found : null;
            }
            return url;
        }
        catch
        {
            // 探测失败时保持乐观，直接使用原地址
            return url;
        }
    }

    private static JsonObject BuildMusicInfo(SongItem song, string source, string quality)
    {
        var dur = song.DurationMs;
        var interval = $"{dur / 60000:00}:{dur % 60000 / 1000:00}";
        var albumName = song.Album?.Name ?? "";
        var albumId = song.Album?.Id > 0 ? song.Album.Id.ToString() : "";
        var singer = string.Join("、", song.Artists.Select(a => a.Name));

        var info = new JsonObject
        {
            ["name"] = song.Name,
            ["singer"] = singer,
            ["album"] = albumName,
            ["albumName"] = albumName,
            ["albumId"] = albumId,
            ["source"] = source,
            ["interval"] = interval,
            ["img"] = song.PicUrl ?? ""
        };

        var meta = new JsonObject
        {
            ["albumName"] = albumName,
            ["picUrl"] = song.PicUrl ?? ""
        };

        switch (source)
        {
            case "tx":
                var txMid = song.QqSongMid ?? "";
                info["id"] = $"tx_{txMid}";
                info["songmid"] = txMid;
                info["strMediaMid"] = txMid;
                if (song.QqSongId > 0) info["songId"] = song.QqSongId;
                meta["songId"] = txMid;
                meta["strMediaMid"] = txMid;
                break;

            case "kg":
                var activeHash = GetKugouHashForQuality(song, quality, strict: false);
                info["id"] = $"kg_{activeHash}";
                info["hash"] = activeHash;
                info["songmid"] = activeHash;
                info["albumId"] = song.KugouAlbumId ?? albumId;
                meta["songId"] = activeHash;
                meta["hash"] = activeHash;
                meta["albumId"] = song.KugouAlbumId ?? albumId;
                var kgTypes = new JsonObject();
                if (!string.IsNullOrWhiteSpace(song.KugouHash))
                    kgTypes["128k"] = new JsonObject { ["size"] = "", ["hash"] = song.KugouHash };
                if (!string.IsNullOrWhiteSpace(song.Kugou320Hash))
                    kgTypes["320k"] = new JsonObject { ["size"] = "", ["hash"] = song.Kugou320Hash };
                if (!string.IsNullOrWhiteSpace(song.KugouSqHash))
                    kgTypes["flac"] = new JsonObject { ["size"] = "", ["hash"] = song.KugouSqHash };
                if (!string.IsNullOrWhiteSpace(song.KugouResHash))
                    kgTypes["flac24bit"] = new JsonObject { ["size"] = "", ["hash"] = song.KugouResHash };
                info["_types"] = kgTypes;
                break;

            case "kw":
                var kwRid = song.KuwoRid ?? "";
                info["id"] = $"kw_{kwRid}";
                info["songmid"] = kwRid;
                meta["songId"] = kwRid;
                break;

            case "mg":
                var mgCid = song.MiguCopyrightId ?? "";
                var mgId = !string.IsNullOrWhiteSpace(song.MiguContentId) ? song.MiguContentId : mgCid;
                info["copyrightId"] = mgCid;
                info["songmid"] = mgCid;
                info["id"] = mgId;
                info["lrcUrl"] = song.MiguLrcUrl ?? "";
                meta["songId"] = mgCid;
                meta["copyrightId"] = mgCid;
                break;

            default: // wy
                var wyIdStr = song.NumericId > 0 ? song.NumericId.ToString() : (song.Id ?? string.Empty);
                info["id"] = $"wy_{wyIdStr}";
                // songmid 必须保持 String 类型，防止脚本调用 .trim() / .replace() 时因数字类型崩溃
                info["songmid"] = wyIdStr;
                if (song.NumericId > 0) info["songId"] = song.NumericId;
                meta["songId"] = wyIdStr;
                break;
        }

        if (!info.ContainsKey("_types"))
        {
            info["_types"] = new JsonObject
            {
                ["128k"] = new JsonObject { ["size"] = "" },
                ["320k"] = new JsonObject { ["size"] = "" },
                ["flac"] = new JsonObject { ["size"] = "" },
                ["flac24bit"] = new JsonObject { ["size"] = "" }
            };
        }

        meta["_qualitys"] = info["_types"]!.DeepClone();
        info["meta"] = meta;

        return info;
    }

    private static string GetKugouHashForQuality(SongItem song, string quality, bool strict)
    {
        if (strict)
        {
            return quality switch
            {
                "master" or "hires" or "flac24bit" => song.KugouResHash ?? "",
                "flac" => song.KugouSqHash ?? "",
                "320k" => song.Kugou320Hash ?? "",
                "128k" => song.KugouHash ?? "",
                _ => ""
            };
        }

        return quality switch
        {
            "master" or "hires" or "flac24bit" => FirstNonEmpty(song.KugouResHash, song.KugouSqHash, song.Kugou320Hash, song.KugouHash),
            "flac" => FirstNonEmpty(song.KugouSqHash, song.KugouResHash, song.Kugou320Hash, song.KugouHash),
            "320k" => FirstNonEmpty(song.Kugou320Hash, song.KugouHash, song.KugouSqHash),
            _ => FirstNonEmpty(song.KugouHash, song.Kugou320Hash, song.KugouSqHash)
        };
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

    private static bool HasArrayValue(JsonElement obj, string prop, string value)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in arr.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() == value) return true;
        return false;
    }

    private static string? GetStr(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
