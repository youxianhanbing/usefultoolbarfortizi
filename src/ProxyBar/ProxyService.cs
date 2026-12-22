using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ProxyBar;

public sealed class NodeItem
{
    public string Name { get; set; } = "";
    public bool IsSelected { get; set; }
    public int? DelayMs { get; set; }
    public string DelayText => DelayMs.HasValue ? $"{DelayMs}ms" : "";
}

public sealed class ProxyStatusSnapshot
{
    public string BackendName { get; set; } = "代理"; // Auto-detected: "Clash", "v2rayN", "sing-box", "Mihomo", "代理", etc.
    public bool HasMihomoController { get; set; }
    public bool CoreRunning { get; set; }
    public bool SystemProxyEnabled { get; set; }
    public string SystemProxyServer { get; set; } = "";
    public int ProxyPort { get; set; }
    public int? ProxyLatencyMs { get; set; }
    public int? DirectLatencyMs { get; set; }
    public string ExitCountryCode { get; set; } = "";
    public string ExitLocationLabel { get; set; } = "";
    public string ExitIsp { get; set; } = "";
    public double DownloadBytesPerSec { get; set; }
    public double UploadBytesPerSec { get; set; }

    // Available when an open Mihomo / Clash Verge controller is detected
    public string ProxyMode { get; set; } = "rule";
    public string ActiveGroupName { get; set; } = "";
    public string ActiveNodeName { get; set; } = "";
    public List<NodeItem> Nodes { get; set; } = new();

    public bool IsProxyActive => CoreRunning && SystemProxyEnabled;
}

public sealed class WidgetSettings
{
    public string DockSide { get; set; } = "Right";          // "Right" | "Left"
    public int HorizontalOffsetDip { get; set; } = 0;
    public string Theme { get; set; } = "Auto";              // "Auto" | "Light" | "IceBlue" | "Mint" | "Dark"
    public string BarDensity { get; set; } = "Auto";         // "Auto" | "Standard" | "Compact" | "Minimal"
    public bool HideSourceAndRegion { get; set; } = false;   // Pure Latency Privacy Mode
    public bool AutoAvoidAppIcons { get; set; } = true;      // Auto-shrink & yield when taskbar icons expand into right space
    public bool AutoCheckUpdates { get; set; } = true;       // Periodically check GitHub Releases for new versions
    public string DismissedUpdateTag { get; set; } = "";     // Tag dismissed by user (e.g. "v1.3.0") so we don't re-nag
}

public sealed class NetworkSpeedSampler
{
    private long _lastRx;
    private long _lastTx;
    private DateTime _lastUtc = DateTime.MinValue;

    public (double downBps, double upBps) Sample()
    {
        try
        {
            long rx = 0, tx = 0;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var desc = ni.Description;
                if (desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Loopback", StringComparison.OrdinalIgnoreCase))
                    continue;

                var stats = ni.GetIPv4Statistics();
                rx += stats.BytesReceived;
                tx += stats.BytesSent;
            }

            var now = DateTime.UtcNow;
            if (_lastUtc == DateTime.MinValue)
            {
                _lastRx = rx;
                _lastTx = tx;
                _lastUtc = now;
                return (0, 0);
            }

            double secs = (now - _lastUtc).TotalSeconds;
            if (secs < 0.25) return (0, 0);

            double down = Math.Max(0, (rx - _lastRx) / secs);
            double up = Math.Max(0, (tx - _lastTx) / secs);
            _lastRx = rx;
            _lastTx = tx;
            _lastUtc = now;
            return (down, up);
        }
        catch { return (0, 0); }
    }

    public static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{bytesPerSec:0} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024.0:0.0} KB/s";
        return $"{bytesPerSec / (1024.0 * 1024.0):0.00} MB/s";
    }
}

/// <summary>
/// Universal Windows proxy detector & monitor:
/// - Automatically monitors ANY proxy client configured via Windows System Proxy (Clash, Mihomo, v2rayN, sing-box, Hiddify, FlClash, custom clients).
/// - Automatically unlocks native Mode Switching & 1-click Node Selection when Clash Verge Rev (Named Pipe or TCP) is active.
/// - Respects Pure Latency Privacy Mode (skips all external IP geo lookups when enabled).
/// </summary>
public sealed class ProxyService : IDisposable
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    private readonly WidgetSettings _settings;
    private readonly HttpClient _directClient;
    private HttpClient? _proxyClient;
    private int _proxyClientPort;
    private HttpClient? _pipeClient;
    private string _activePipeName = "";
    private readonly NetworkSpeedSampler _speedSampler = new();

    private readonly string _clashVergeConfigDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"io.github.clash-verge-rev.clash-verge-rev");

    private string _clashController = "127.0.0.1:9097";
    private string _clashSecret = "";
    private int _clashMixedPort = 7897;
    private DateTime _clashConfigReadUtc = DateTime.MinValue;
    private DateTime _pipeScanUtc = DateTime.MinValue;

    private int? _lastProxyLatencyMs;
    private int? _lastDirectLatencyMs;
    private string _cachedCountryCode = "";
    private string _cachedLocationLabel = "";
    private string _cachedIsp = "";
    private DateTime _lastGeoFetchUtc = DateTime.MinValue;
    private DateTime _lastLatencyFetchUtc = DateTime.MinValue;

    private string _cachedProxyMode = "rule";
    private string _cachedGroupName = "";
    private string _cachedNodeName = "";
    private List<NodeItem> _cachedNodes = new();
    private DateTime _lastClashNodesUtc = DateTime.MinValue;

    public ProxyService(WidgetSettings settings)
    {
        _settings = settings;

        var directHandler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            ConnectTimeout = TimeSpan.FromSeconds(3)
        };
        _directClient = new HttpClient(directHandler) { Timeout = TimeSpan.FromSeconds(4) };
        _directClient.DefaultRequestHeaders.UserAgent.ParseAdd("ProxyBar/1.0");

        RefreshClashVergeConfigIfNeeded(force: true);
    }

    private HttpClient GetProxyClientForPort(int port)
    {
        if (_proxyClient == null || port != _proxyClientPort)
        {
            var old = _proxyClient;
            _proxyClientPort = port;
            var proxyHandler = new SocketsHttpHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{port}"),
                UseProxy = true,
                PooledConnectionLifetime = TimeSpan.FromMinutes(3),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
                ConnectTimeout = TimeSpan.FromSeconds(3)
            };
            var client = new HttpClient(proxyHandler) { Timeout = TimeSpan.FromSeconds(4) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ProxyBar/1.0");
            _proxyClient = client;
            old?.Dispose();
        }
        return _proxyClient;
    }

    private void RefreshClashVergeConfigIfNeeded(bool force = false)
    {
        if (!force && (DateTime.UtcNow - _clashConfigReadUtc).TotalSeconds < 60) return;
        _clashConfigReadUtc = DateTime.UtcNow;
        try
        {
            string cfgPath = Path.Combine(_clashVergeConfigDir, "config.yaml");
            if (File.Exists(cfgPath))
            {
                string text = File.ReadAllText(cfgPath, Encoding.UTF8);
                var ec = Regex.Match(text, @"^external-controller:\s*['""]?([^\s'""]+)", RegexOptions.Multiline);
                var sec = Regex.Match(text, @"^secret:\s*['""]?([^\r\n'""]*)", RegexOptions.Multiline);
                var mp = Regex.Match(text, @"^mixed-port:\s*(\d+)", RegexOptions.Multiline);
                if (ec.Success) _clashController = ec.Groups[1].Value.Trim();
                if (sec.Success) _clashSecret = sec.Groups[1].Value.Trim();
                if (mp.Success && int.TryParse(mp.Groups[1].Value, out int p) && p > 0) _clashMixedPort = p;
            }

            string vergePath = Path.Combine(_clashVergeConfigDir, "verge.yaml");
            if (File.Exists(vergePath))
            {
                string vtext = File.ReadAllText(vergePath, Encoding.UTF8);
                var vmp = Regex.Match(vtext, @"^verge_mixed_port:\s*(\d+)", RegexOptions.Multiline);
                if (vmp.Success && int.TryParse(vmp.Groups[1].Value, out int vp) && vp > 0) _clashMixedPort = vp;
            }
        }
        catch { }
    }

    public string DetectClashNamedPipe(bool force = false)
    {
        if (!force && (DateTime.UtcNow - _pipeScanUtc).TotalSeconds < 10) return _activePipeName;
        _pipeScanUtc = DateTime.UtcNow;
        try
        {
            var pipes = Directory.GetFiles(@"\\.\pipe\", "verge-mihomo*");
            string found = pipes.Length > 0 ? pipes[0].Replace(@"\\.\pipe\", "", StringComparison.OrdinalIgnoreCase) : "";
            if (!string.Equals(found, _activePipeName, StringComparison.OrdinalIgnoreCase))
            {
                _activePipeName = found;
                var old = _pipeClient;
                _pipeClient = string.IsNullOrEmpty(found) ? null : CreateNamedPipeHttpClient(found);
                old?.Dispose();
            }
        }
        catch { }
        return _activePipeName;
    }

    private static HttpClient CreateNamedPipeHttpClient(string pipeName)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            ConnectCallback = async (_, ct) =>
            {
                var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(2500, ct);
                return pipe;
            }
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
    }

    private async Task<HttpResponseMessage?> SendClashApiAsync(HttpMethod method, string path, string? jsonBody, CancellationToken ct)
    {
        string pipeName = DetectClashNamedPipe();
        if (!string.IsNullOrEmpty(pipeName) && _pipeClient != null)
        {
            try
            {
                using var req = new HttpRequestMessage(method, $"http://localhost{path}");
                if (jsonBody != null) req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                var resp = await _pipeClient.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return resp;
                resp.Dispose();
            }
            catch
            {
                _pipeScanUtc = DateTime.MinValue;
            }
        }

        try
        {
            using var req = new HttpRequestMessage(method, $"http://{_clashController}{path}");
            if (!string.IsNullOrEmpty(_clashSecret))
                req.Headers.Add("Authorization", $"Bearer {_clashSecret}");
            if (jsonBody != null) req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            var resp = await _directClient.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode) return resp;
            resp.Dispose();
        }
        catch { }

        return null;
    }

    public HashSet<int> GetListeningPorts()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Select(ep => ep.Port)
                .ToHashSet();
        }
        catch { return new HashSet<int>(); }
    }

    /// <summary>
    /// Parses Windows System Proxy (handles both "127.0.0.1:7897" and "http=127.0.0.1:10809;https=127.0.0.1:10809").
    /// </summary>
    public (bool enabled, string server, int? localPort) ReadSystemProxy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false);
            if (key == null) return (false, "", null);
            bool en = Convert.ToInt32(key.GetValue("ProxyEnable", 0)) == 1;
            string srv = key.GetValue("ProxyServer", "")?.ToString() ?? "";
            int? port = null;
            var m = Regex.Match(srv, @"(?:127\.0\.0\.1|localhost):(\d+)", RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int p) && p > 0 && p < 65536)
                port = p;
            return (en, srv, port);
        }
        catch { return (false, "", null); }
    }

    /// <summary>
    /// Universal proxy auto-detection:
    /// 1. Checks active Windows System Proxy port (works with ALL proxy clients: Clash, v2rayN, sing-box, Hiddify, FlClash, airport clients).
    /// 2. Detects if Clash Verge Rev controller (Named Pipe or TCP 9097) matches the active port.
    /// 3. Falls back to well-known local proxy ports if System Proxy is off (TUN / standby detection).
    /// </summary>
    public (string backendName, bool hasMihomoController, bool coreUp, int port) DetectActiveProxy()
    {
        RefreshClashVergeConfigIfNeeded();
        var ports = GetListeningPorts();
        var (sysOn, _, sysPort) = ReadSystemProxy();

        int clashCtrlPort = 9097;
        var cm = Regex.Match(_clashController, @":(\d+)$");
        if (cm.Success && int.TryParse(cm.Groups[1].Value, out int cp)) clashCtrlPort = cp;

        bool hasClashController = !string.IsNullOrEmpty(DetectClashNamedPipe()) || ports.Contains(clashCtrlPort);
        bool clashCoreUp = ports.Contains(_clashMixedPort) && hasClashController;

        // Priority 1: Active Windows System Proxy points to a live local port (UNIVERSAL!)
        if (sysOn && sysPort.HasValue && ports.Contains(sysPort.Value))
        {
            if (clashCoreUp && sysPort.Value == _clashMixedPort)
                return ("Clash", true, true, _clashMixedPort);

            string label = InferFriendlyClientName(sysPort.Value);
            return (label, false, true, sysPort.Value);
        }

        // Priority 2: Clash Verge running in TUN or standby mode
        if (clashCoreUp)
            return ("Clash", true, true, _clashMixedPort);

        // Priority 3: Check common local proxy ports in standby/TUN (7890, 7897, 10808, 10809, 2080, 10090)
        int[] commonPorts = { 7897, 7890, 10809, 10808, 2080, 10090 };
        foreach (int p in commonPorts)
        {
            if (ports.Contains(p))
                return (InferFriendlyClientName(p), false, true, p);
        }

        return ("代理", false, false, sysPort ?? 0);
    }

    private static string InferFriendlyClientName(int port) => port switch
    {
        7890 or 7897 => "Clash",
        10808 or 10809 => "v2rayN",
        2080 or 2081 => "Nekoray",
        12334 => "Hiddify",
        _ => "代理"
    };

    public ProxyStatusSnapshot ReadLocalState(bool sampleSpeed)
    {
        var (backendName, hasController, coreUp, port) = DetectActiveProxy();
        var (sysOn, sysSrv, _) = ReadSystemProxy();
        var (downBps, upBps) = sampleSpeed ? _speedSampler.Sample() : (0, 0);

        if (!coreUp)
        {
            _lastProxyLatencyMs = null;
            _cachedCountryCode = "";
            _cachedLocationLabel = "";
            _cachedIsp = "";
        }

        return new ProxyStatusSnapshot
        {
            BackendName = backendName,
            HasMihomoController = hasController,
            CoreRunning = coreUp,
            SystemProxyEnabled = sysOn,
            SystemProxyServer = sysSrv,
            ProxyPort = port,
            ProxyLatencyMs = _lastProxyLatencyMs,
            DirectLatencyMs = _lastDirectLatencyMs,
            ExitCountryCode = _settings.HideSourceAndRegion ? "" : _cachedCountryCode,
            ExitLocationLabel = _settings.HideSourceAndRegion ? "" : _cachedLocationLabel,
            ExitIsp = _settings.HideSourceAndRegion ? "" : _cachedIsp,
            DownloadBytesPerSec = downBps,
            UploadBytesPerSec = upBps,
            ProxyMode = _cachedProxyMode,
            ActiveGroupName = hasController ? _cachedGroupName : "",
            ActiveNodeName = hasController ? _cachedNodeName : "",
            Nodes = hasController ? _cachedNodes : new List<NodeItem>()
        };
    }

    public async Task<ProxyStatusSnapshot> RefreshAsync(
        bool sampleSpeed = false,
        bool forceLatency = false,
        bool forceGeo = false,
        bool fetchClashNodes = false,
        CancellationToken ct = default)
    {
        var snap = ReadLocalState(sampleSpeed);
        var now = DateTime.UtcNow;

        if (snap.HasMihomoController && snap.CoreRunning && !_settings.HideSourceAndRegion)
        {
            bool needNodes = fetchClashNodes || string.IsNullOrEmpty(_cachedGroupName) || (now - _lastClashNodesUtc).TotalSeconds >= 20;
            if (needNodes)
            {
                await RefreshClashVergeStateAsync(ct);
                snap.ProxyMode = _cachedProxyMode;
                snap.ActiveGroupName = _cachedGroupName;
                snap.ActiveNodeName = _cachedNodeName;
                snap.Nodes = _cachedNodes;
            }
        }

        bool shouldProbeLatency = forceLatency || (now - _lastLatencyFetchUtc).TotalSeconds >= 15;
        if (shouldProbeLatency)
        {
            var directTask = MeasureDirectLatencyAsync(ct);
            Task<int?> proxyTask = (snap.CoreRunning && snap.ProxyPort > 0 && (snap.SystemProxyEnabled || forceLatency))
                ? MeasureProxyLatencyAsync(snap.ProxyPort, ct)
                : Task.FromResult<int?>(null);

            await Task.WhenAll(directTask, proxyTask);
            _lastDirectLatencyMs = directTask.Result;
            _lastProxyLatencyMs = proxyTask.Result;
            _lastLatencyFetchUtc = DateTime.UtcNow;

            snap.DirectLatencyMs = _lastDirectLatencyMs;
            snap.ProxyLatencyMs = _lastProxyLatencyMs;
        }

        // Skip external IP geo lookups completely when Pure Latency Privacy Mode is ON!
        if (!_settings.HideSourceAndRegion && snap.CoreRunning && snap.ProxyPort > 0 && snap.ProxyLatencyMs.HasValue)
        {
            bool shouldFetchGeo = forceGeo || string.IsNullOrEmpty(_cachedCountryCode) || (now - _lastGeoFetchUtc).TotalSeconds >= 180;
            if (shouldFetchGeo)
            {
                await RefreshExitGeoAsync(snap.ProxyPort, ct);
            }
            snap.ExitCountryCode = _cachedCountryCode;
            snap.ExitLocationLabel = _cachedLocationLabel;
            snap.ExitIsp = _cachedIsp;
        }

        return snap;
    }

    private async Task RefreshClashVergeStateAsync(CancellationToken ct)
    {
        try
        {
            using (var cfgResp = await SendClashApiAsync(HttpMethod.Get, "/configs", null, ct))
            {
                if (cfgResp != null)
                {
                    using var doc = JsonDocument.Parse(await cfgResp.Content.ReadAsStringAsync(ct));
                    if (doc.RootElement.TryGetProperty("mode", out var m))
                        _cachedProxyMode = (m.GetString() ?? "rule").ToLowerInvariant();
                }
            }

            using var resp = await SendClashApiAsync(HttpMethod.Get, "/proxies", null, ct);
            if (resp == null) return;

            using var pDoc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!pDoc.RootElement.TryGetProperty("proxies", out var proxies)) return;

            string bestGroup = "";
            string bestNow = "";
            List<string> bestAll = new();

            foreach (var prop in proxies.EnumerateObject())
            {
                if (string.Equals(prop.Name, "GLOBAL", StringComparison.OrdinalIgnoreCase)) continue;
                var val = prop.Value;
                if (val.TryGetProperty("type", out var t) && t.GetString() == "Selector" &&
                    val.TryGetProperty("all", out var allArr) && allArr.ValueKind == JsonValueKind.Array)
                {
                    var items = allArr.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => !string.IsNullOrEmpty(x)).ToList();
                    if (items.Count > bestAll.Count)
                    {
                        bestGroup = prop.Name;
                        bestNow = val.TryGetProperty("now", out var nEl) ? (nEl.GetString() ?? "") : "";
                        bestAll = items;
                    }
                }
            }

            if (!string.IsNullOrEmpty(bestGroup))
            {
                _cachedGroupName = bestGroup;
                _cachedNodeName = bestNow;
                _cachedNodes = bestAll.Select(n =>
                {
                    int? delay = null;
                    if (proxies.TryGetProperty(n, out var nodeEl) &&
                        nodeEl.TryGetProperty("history", out var hist) &&
                        hist.ValueKind == JsonValueKind.Array && hist.GetArrayLength() > 0)
                    {
                        var last = hist[hist.GetArrayLength() - 1];
                        if (last.TryGetProperty("delay", out var dEl) && dEl.TryGetInt32(out var dVal) && dVal > 0)
                            delay = dVal;
                    }
                    return new NodeItem { Name = n, IsSelected = n == bestNow, DelayMs = delay };
                }).ToList();
                _lastClashNodesUtc = DateTime.UtcNow;
            }
        }
        catch { }
    }

    public async Task<bool> SwitchClashNodeAsync(string groupName, string nodeName)
    {
        try
        {
            string path = $"/proxies/{Uri.EscapeDataString(groupName)}";
            string body = JsonSerializer.Serialize(new { name = nodeName });
            using var resp = await SendClashApiAsync(HttpMethod.Put, path, body, CancellationToken.None);
            if (resp != null)
            {
                _cachedNodeName = nodeName;
                _lastGeoFetchUtc = DateTime.MinValue;
                _lastClashNodesUtc = DateTime.MinValue;
                return true;
            }
        }
        catch { }
        return false;
    }

    public async Task<bool> SetClashModeAsync(string mode)
    {
        try
        {
            string body = JsonSerializer.Serialize(new { mode });
            using var resp = await SendClashApiAsync(HttpMethod.Patch, "/configs", body, CancellationToken.None);
            if (resp != null)
            {
                _cachedProxyMode = mode;
                return true;
            }
        }
        catch { }
        return false;
    }

    public async Task<int?> MeasureProxyLatencyAsync(int port, CancellationToken ct = default)
    {
        if (port <= 0) return null;
        var client = GetProxyClientForPort(port);
        string[] targets =
        {
            "http://www.gstatic.com/generate_204",
            "http://cp.cloudflare.com/generate_204"
        };

        foreach (var url in targets)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                sw.Stop();
                if ((int)resp.StatusCode >= 200 && (int)resp.StatusCode < 400)
                    return Math.Max(1, (int)sw.ElapsedMilliseconds);
            }
            catch { }
        }
        return null;
    }

    public async Task<int?> MeasureDirectLatencyAsync(CancellationToken ct = default)
    {
        string[] targets =
        {
            "http://connect.rom.miui.com/generate_204",
            "http://www.baidu.com"
        };

        foreach (var url in targets)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                using var req = new HttpRequestMessage(HttpMethod.Head, url);
                using var resp = await _directClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                sw.Stop();
                if ((int)resp.StatusCode >= 200 && (int)resp.StatusCode < 400)
                    return Math.Max(1, (int)sw.ElapsedMilliseconds);
            }
            catch { }
        }
        return null;
    }

    public async Task<bool> RefreshExitGeoAsync(int port, CancellationToken ct = default)
    {
        if (port <= 0) return false;
        var client = GetProxyClientForPort(port);

        try
        {
            var json = await client.GetStringAsync(
                "http://ip-api.com/json/?lang=zh-CN&fields=status,countryCode,country,city,isp", ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("status", out var st) && st.GetString() == "success")
            {
                string cc = root.TryGetProperty("countryCode", out var cce) ? (cce.GetString() ?? "") : "";
                string country = root.TryGetProperty("country", out var ce) ? (ce.GetString() ?? "") : "";
                string city = root.TryGetProperty("city", out var cie) ? (cie.GetString() ?? "") : "";
                string isp = root.TryGetProperty("isp", out var ispe) ? (ispe.GetString() ?? "") : "";

                _cachedCountryCode = cc;
                _cachedLocationLabel = string.IsNullOrWhiteSpace(city) || city == country ? country : $"{country} · {city}";
                _cachedIsp = isp;
                _lastGeoFetchUtc = DateTime.UtcNow;
                return true;
            }
        }
        catch { }

        try
        {
            var json = await client.GetStringAsync("https://api.ip.sb/geoip", ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string cc = root.TryGetProperty("country_code", out var cce) ? (cce.GetString() ?? "") : "";
            string country = root.TryGetProperty("country", out var ce) ? (ce.GetString() ?? "") : "";
            string city = root.TryGetProperty("city", out var cie) ? (cie.GetString() ?? "") : "";
            string isp = root.TryGetProperty("isp", out var ispe) ? (ispe.GetString() ?? "") : "";

            if (!string.IsNullOrEmpty(cc))
            {
                _cachedCountryCode = cc;
                _cachedLocationLabel = string.IsNullOrWhiteSpace(city) || city == country ? country : $"{country} · {city}";
                _cachedIsp = isp;
                _lastGeoFetchUtc = DateTime.UtcNow;
                return true;
            }
        }
        catch { }

        return false;
    }

    public void Dispose()
    {
        _directClient.Dispose();
        _proxyClient?.Dispose();
        _pipeClient?.Dispose();
    }
}
