using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AlgerMusicPlayer.WinUI.Models;
using AlgerMusicPlayer.WinUI.Services.Audio;

namespace AlgerMusicPlayer.WinUI.Services.System;

/// <summary>
/// 局域网远程控制服务（基于 TcpListener 绑定 0.0.0.0，无需管理员权限即可支持同局域网手机自动发现与控制）
/// </summary>
public class RemoteControlService : IDisposable
{
    private readonly ConfigService _configService;
    private readonly AudioPlayerService _playerService;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    public bool IsRunning { get; private set; }
    public string AccessUrl { get; private set; } = string.Empty;

    public RemoteControlService(ConfigService configService, AudioPlayerService playerService)
    {
        _configService = configService;
        _playerService = playerService;

        if (_configService.Settings.EnableRemoteControl)
        {
            Start();
        }
    }

    public bool Start()
    {
        Stop();
        try
        {
            int port = _configService.Settings.RemoteControlPort;
            if (port is < 1 or > 65535) port = 31888;

            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();

            _cts = new CancellationTokenSource();
            IsRunning = true;
            var localIp = GetLocalIpAddress();
            AccessUrl = $"http://{localIp}:{port}/";

            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
            return true;
        }
        catch
        {
            IsRunning = false;
            return false;
        }
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
            _listener?.Stop();
        }
        catch
        {
            // 忽略关闭异常
        }
        finally
        {
            _listener = null;
            _cts?.Dispose();
            _cts = null;
            IsRunning = false;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch
            {
                break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 3000;
                client.SendTimeout = 3000;

                var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.MapToIPv4().ToString() ?? "";
                using var stream = client.GetStream();

                // 读取 HTTP 请求头（单次请求不超过 8KB）
                var buffer = new byte[8192];
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
                if (read <= 0) return;

                var rawRequest = Encoding.ASCII.GetString(buffer, 0, read);
                var firstLineEnd = rawRequest.IndexOf("\r\n", StringComparison.Ordinal);
                var requestLine = firstLineEnd > 0 ? rawRequest[..firstLineEnd] : rawRequest;
                var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) return;

                var method = parts[0].ToUpperInvariant();
                var rawTarget = parts[1];

                // CORS 预检直接放行
                if (method == "OPTIONS")
                {
                    await WriteHttpResponseAsync(stream, 204, "No Content", "", "text/plain; charset=utf-8", ct);
                    return;
                }

                // 检查允许的 IP 白名单（留空允许所有局域网设备）
                var allowedIps = _configService.Settings.RemoteControlAllowedIps;
                if (allowedIps != null && allowedIps.Count > 0 && !IsIpAllowed(remoteIp, allowedIps))
                {
                    await WriteHttpResponseAsync(stream, 403, "Forbidden", "{\"error\":\"IP not allowed\"}", "application/json; charset=utf-8", ct);
                    return;
                }

                var qIdx = rawTarget.IndexOf('?');
                var path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
                var query = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : "";

                if (path == "/api/state")
                {
                    var curSong = _playerService.CurrentSong;
                    var queueSnapshot = _playerService.Queue.ToList();
                    var curIdx = curSong != null ? queueSnapshot.FindIndex(s => s.Id == curSong.Id) : -1;
                    var posMs = (long)Math.Max(0, _playerService.Position.TotalMilliseconds);
                    var durMs = (long)Math.Max(0, _playerService.Duration.TotalMilliseconds);
                    if (durMs <= 0 && curSong != null && curSong.DurationMs > 0)
                    {
                        durMs = curSong.DurationMs;
                    }
                    var mode = _configService.Settings.PlayMode;
                    var stateObj = new
                    {
                        songId = curSong?.Id ?? "",
                        songName = curSong?.Name ?? "未在播放",
                        artist = curSong?.ArtistText ?? "",
                        cover = curSong?.PicUrl ?? "",
                        isPlaying = _playerService.IsPlaying,
                        lyric = _playerService.CurrentLyricLine?.Text ?? "",
                        lyricIndex = _playerService.CurrentLyricLine?.Index ?? -1,
                        positionMs = posMs,
                        durationMs = durMs,
                        volume = (int)Math.Round(_configService.Settings.Volume * 100),
                        playMode = mode.ToString(),
                        playModeLabel = FormatPlayModeLabel(mode),
                        queueCount = queueSnapshot.Count,
                        currentIndex = curIdx
                    };
                    await WriteHttpResponseAsync(stream, 200, "OK", JsonSerializer.Serialize(stateObj), "application/json; charset=utf-8", ct);
                    return;
                }

                if (path == "/api/toggle")
                {
                    _playerService.TogglePlayPause();
                    await WriteHttpResponseAsync(stream, 200, "OK", "{\"ok\":true}", "application/json; charset=utf-8", ct);
                    return;
                }

                if (path == "/api/next")
                {
                    await _playerService.NextAsync();
                    await WriteHttpResponseAsync(stream, 200, "OK", "{\"ok\":true}", "application/json; charset=utf-8", ct);
                    return;
                }

                if (path == "/api/prev")
                {
                    await _playerService.PreviousAsync();
                    await WriteHttpResponseAsync(stream, 200, "OK", "{\"ok\":true}", "application/json; charset=utf-8", ct);
                    return;
                }

                if (path == "/api/seek")
                {
                    var msStr = GetQueryParam(query, "ms");
                    if (long.TryParse(msStr, out var ms) && ms >= 0)
                    {
                        _playerService.Seek(TimeSpan.FromMilliseconds(ms));
                    }
                    await WriteHttpResponseAsync(stream, 200, "OK", "{\"ok\":true}", "application/json; charset=utf-8", ct);
                    return;
                }

                if (path == "/api/mode")
                {
                    var nextMode = _configService.Settings.PlayMode switch
                    {
                        PlayMode.LoopAll => PlayMode.LoopOne,
                        PlayMode.LoopOne => PlayMode.Random,
                        PlayMode.Random => PlayMode.Sequence,
                        _ => PlayMode.LoopAll
                    };
                    _configService.Settings.PlayMode = nextMode;
                    _configService.SaveSettingsSync();
                    var respObj = new
                    {
                        ok = true,
                        playMode = nextMode.ToString(),
                        playModeLabel = FormatPlayModeLabel(nextMode)
                    };
                    await WriteHttpResponseAsync(stream, 200, "OK", JsonSerializer.Serialize(respObj), "application/json; charset=utf-8", ct);
                    return;
                }

                if (path == "/api/queue/move")
                {
                    var fromStr = GetQueryParam(query, "from");
                    var toStr = GetQueryParam(query, "to");
                    if (int.TryParse(fromStr, out var fromIdx) && int.TryParse(toStr, out var toIdx))
                    {
                        _playerService.MoveQueueItemAt(fromIdx, toIdx);
                    }
                    await WriteHttpResponseAsync(stream, 200, "OK", "{\"ok\":true}", "application/json; charset=utf-8", ct);
                    return;
                }

                if (path == "/api/queue")
                {
                    var curId = _playerService.CurrentSong?.Id ?? "";
                    var queueSnapshot = _playerService.Queue.ToList();
                    var curIdx = queueSnapshot.FindIndex(s => s.Id == curId);
                    var items = queueSnapshot.Select((s, idx) => new
                    {
                        index = idx,
                        id = s.Id,
                        name = s.Name,
                        artist = s.ArtistText,
                        cover = s.PicUrl,
                        durationMs = s.DurationMs
                    }).ToList();
                    var respObj = new { currentIndex = curIdx, items };
                    await WriteHttpResponseAsync(stream, 200, "OK", JsonSerializer.Serialize(respObj), "application/json; charset=utf-8", ct);
                    return;
                }

                if (path == "/api/play")
                {
                    var idxStr = GetQueryParam(query, "index");
                    var queueSnapshot = _playerService.Queue.ToList();
                    if (int.TryParse(idxStr, out var idx) && idx >= 0 && idx < queueSnapshot.Count)
                    {
                        var target = queueSnapshot[idx];
                        _ = Task.Run(() => _playerService.PlaySongAsync(target));
                    }
                    await WriteHttpResponseAsync(stream, 200, "OK", "{\"ok\":true}", "application/json; charset=utf-8", ct);
                    return;
                }

                if (path == "/api/lyrics")
                {
                    var parsed = _playerService.CurrentLyric;
                    var lines = (parsed?.Lines ?? []).Select(l => new
                    {
                        index = l.Index,
                        timeMs = (long)Math.Max(0, l.StartTimeMs),
                        text = l.Text ?? "",
                        translation = l.TranslationText ?? ""
                    }).ToList();
                    var respObj = new
                    {
                        songId = _playerService.CurrentSong?.Id ?? "",
                        activeIndex = _playerService.CurrentLyricLine?.Index ?? -1,
                        lines
                    };
                    await WriteHttpResponseAsync(stream, 200, "OK", JsonSerializer.Serialize(respObj), "application/json; charset=utf-8", ct);
                    return;
                }

                if (path == "/api/volume")
                {
                    var vStr = GetQueryParam(query, "v");
                    if (int.TryParse(vStr, out var v))
                    {
                        _playerService.SetVolume(Math.Clamp(v, 0, 100) / 100f);
                    }
                    await WriteHttpResponseAsync(stream, 200, "OK", "{\"ok\":true}", "application/json; charset=utf-8", ct);
                    return;
                }

                await WriteHttpResponseAsync(stream, 200, "OK", GetMobileRemoteHtml(), "text/html; charset=utf-8", ct);
            }
            catch
            {
                // 忽略单次客户端连接异常
            }
        }
    }

    private static string FormatPlayModeLabel(PlayMode mode) => mode switch
    {
        PlayMode.LoopOne => "单曲循环",
        PlayMode.Random => "随机播放",
        PlayMode.Sequence => "顺序播放",
        PlayMode.Intelligence => "心动模式",
        _ => "列表循环"
    };

    private static bool IsIpAllowed(string remoteIp, List<string> allowedIps)
    {
        if (string.IsNullOrWhiteSpace(remoteIp) || remoteIp is "127.0.0.1" or "::1")
        {
            return true;
        }
        foreach (var raw in allowedIps)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;
            if (trimmed == "*" || string.Equals(trimmed, remoteIp, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string? GetQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var k = Uri.UnescapeDataString(pair[..eq]);
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }
        return null;
    }

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        string body,
        string contentType,
        CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var header = new StringBuilder()
            .Append($"HTTP/1.1 {statusCode} {reasonPhrase}\r\n")
            .Append($"Content-Type: {contentType}\r\n")
            .Append($"Content-Length: {bodyBytes.Length}\r\n")
            .Append("Access-Control-Allow-Origin: *\r\n")
            .Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n")
            .Append("Connection: close\r\n\r\n")
            .ToString();
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, ct);
        }
        await stream.FlushAsync(ct);
    }

    private static string GetLocalIpAddress()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            if (socket.LocalEndPoint is IPEndPoint endPoint)
            {
                return endPoint.Address.ToString();
            }
        }
        catch
        {
            // 回退到 localhost
        }
        return "127.0.0.1";
    }

    private static string GetMobileRemoteHtml() => """
        <!DOCTYPE html>
        <html lang="zh-CN">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width,initial-scale=1" />
          <title>Alger Music 远程控制</title>
          <style>
            body { background:#121212; color:#fff; font-family:system-ui,sans-serif; display:flex; flex-direction:column; align-items:center; justify-content:center; min-height:92vh; margin:0; padding:16px; }
            .card { background:#1e1e1e; border-radius:20px; padding:28px; width:100%; max-width:340px; text-align:center; box-shadow:0 12px 32px rgba(0,0,0,.5); }
            .title { font-size:20px; font-weight:700; margin:12px 0 4px; }
            .artist { font-size:14px; color:#9ca3af; margin-bottom:14px; }
            .lyric { font-size:15px; color:#22c55e; min-height:24px; margin-bottom:20px; }
            .btns { display:flex; justify-content:center; gap:18px; margin-bottom:20px; }
            button { background:#22c55e; color:#fff; border:none; border-radius:50px; padding:12px 22px; font-size:15px; font-weight:600; cursor:pointer; }
            input[type=range] { width:100%; accent-color:#22c55e; }
          </style>
        </head>
        <body>
          <div class="card">
            <div class="title" id="song">加载中...</div>
            <div class="artist" id="artist"></div>
            <div class="lyric" id="lyric"></div>
            <div class="btns">
              <button onclick="act('/api/prev')">上一首</button>
              <button onclick="act('/api/toggle')" id="playBtn">播放/暂停</button>
              <button onclick="act('/api/next')">下一首</button>
            </div>
            <div>音量: <input type="range" min="0" max="100" id="vol" oninput="setVol(this.value)" /></div>
          </div>
          <script>
            async function act(u){ await fetch(u); sync(); }
            async function setVol(v){ await fetch('/api/volume?v='+v); }
            async function sync(){
              try {
                const r = await (await fetch('/api/state')).json();
                document.getElementById('song').innerText = r.songName;
                document.getElementById('artist').innerText = r.artist;
                document.getElementById('lyric').innerText = r.lyric;
                document.getElementById('vol').value = r.volume;
              } catch(e){}
            }
            setInterval(sync, 1000); sync();
          </script>
        </body>
        </html>
        """;

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }
}
