using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ProxyBar;

public sealed class UpdateInfo
{
    public string CurrentVersion { get; set; } = "";
    public string LatestTag { get; set; } = "";
    public string LatestVersion { get; set; } = "";
    public string ReleaseTitle { get; set; } = "";
    public string ReleaseSummary { get; set; } = "";
    public string HtmlUrl { get; set; } = "";
    public string InstallerDownloadUrl { get; set; } = "";
    public long InstallerSizeBytes { get; set; }
    public DateTime? PublishedAtUtc { get; set; }
    public bool HasUpdate { get; set; }
    public bool NoReleaseYet { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Lightweight GitHub Releases update checker & 1-click installer downloader.
/// Routes via active local system proxy first (fast & reliable in mainland China),
/// and automatically falls back to direct connection if proxy is unavailable.
/// </summary>
public sealed class UpdateService
{
    public const string RepoOwner = "youxianhanbing";
    public const string RepoName = "usefultoolbarfortizi";
    public static string LatestReleaseApiUrl => $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public static string ReleasesPageUrl => $"https://github.com/{RepoOwner}/{RepoName}/releases";

    public static string CurrentVersionString
    {
        get
        {
            var asm = Assembly.GetExecutingAssembly();
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                if (plus > 0) info = info[..plus];
                return NormalizeVersionText(info);
            }
            var v = asm.GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.2.0";
        }
    }

    public static string NormalizeVersionText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "0.0.0";
        string s = raw.Trim().TrimStart('v', 'V');
        int dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];
        return s.Trim();
    }

    public static int CompareVersions(string leftRaw, string rightRaw)
    {
        var l = ParseSemVer(leftRaw);
        var r = ParseSemVer(rightRaw);
        return l.CompareTo(r);
    }

    private static Version ParseSemVer(string raw)
    {
        string clean = NormalizeVersionText(raw);
        var m = Regex.Match(clean, @"(\d+)\.(\d+)(?:\.(\d+))?(?:\.(\d+))?");
        if (!m.Success) return new Version(0, 0, 0, 0);
        int maj = int.Parse(m.Groups[1].Value);
        int min = int.Parse(m.Groups[2].Value);
        int pat = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        int rev = m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : 0;
        return new Version(maj, min, pat, rev);
    }

    private static HttpClient CreateClient(int? proxyPort, TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(6),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 6
        };
        if (proxyPort.HasValue && proxyPort.Value > 0)
        {
            handler.Proxy = new WebProxy($"http://127.0.0.1:{proxyPort.Value}");
            handler.UseProxy = true;
        }
        else
        {
            handler.UseProxy = false;
        }

        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"ProxyBar/{CurrentVersionString}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public async Task<UpdateInfo> CheckForUpdateAsync(int? activeProxyPort, CancellationToken ct = default)
    {
        string curVer = CurrentVersionString;
        Exception? lastErr = null;

        // Try via active local proxy first (if running), then direct connection as fallback
        int?[] attempts = (activeProxyPort.HasValue && activeProxyPort.Value > 0)
            ? new int?[] { activeProxyPort.Value, null }
            : new int?[] { null };

        foreach (var port in attempts)
        {
            try
            {
                using var client = CreateClient(port, TimeSpan.FromSeconds(10));
                using var resp = await client.GetAsync(LatestReleaseApiUrl, ct);

                if (resp.StatusCode == HttpStatusCode.NotFound)
                {
                    return new UpdateInfo
                    {
                        CurrentVersion = curVer,
                        HtmlUrl = ReleasesPageUrl,
                        HasUpdate = false,
                        NoReleaseYet = true
                    };
                }

                if (!resp.IsSuccessStatusCode)
                {
                    lastErr = new HttpRequestException($"GitHub API HTTP {(int)resp.StatusCode}");
                    continue;
                }

                string json = await resp.Content.ReadAsStringAsync(ct);
                return ParseReleaseJson(json, curVer);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastErr = ex;
            }
        }

        return new UpdateInfo
        {
            CurrentVersion = curVer,
            HtmlUrl = ReleasesPageUrl,
            HasUpdate = false,
            ErrorMessage = lastErr?.Message ?? "无法连接到 GitHub"
        };
    }

    public static UpdateInfo ParseReleaseJson(string json, string currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string tag = root.TryGetProperty("tag_name", out var tEl) ? (tEl.GetString() ?? "") : "";
        string title = root.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
        string body = root.TryGetProperty("body", out var bEl) ? (bEl.GetString() ?? "") : "";
        string htmlUrl = root.TryGetProperty("html_url", out var uEl) ? (uEl.GetString() ?? ReleasesPageUrl) : ReleasesPageUrl;

        DateTime? publishedUtc = null;
        if (root.TryGetProperty("published_at", out var pEl) && pEl.ValueKind == JsonValueKind.String &&
            DateTime.TryParse(pEl.GetString(), out var dt))
        {
            publishedUtc = dt.ToUniversalTime();
        }

        string installerUrl = "";
        long installerSize = 0;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            // Prefer ProxyBar_Setup.exe; fall back to any *Setup*.exe
            foreach (var asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                string dl = asset.TryGetProperty("browser_download_url", out var ad) ? (ad.GetString() ?? "") : "";
                long sz = asset.TryGetProperty("size", out var asz) && asz.TryGetInt64(out var v) ? v : 0;

                if (string.Equals(name, "ProxyBar_Setup.exe", StringComparison.OrdinalIgnoreCase))
                {
                    installerUrl = dl;
                    installerSize = sz;
                    break;
                }
                if (string.IsNullOrEmpty(installerUrl) &&
                    name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                {
                    installerUrl = dl;
                    installerSize = sz;
                }
            }
        }

        string latestVer = NormalizeVersionText(tag);
        bool hasUpdate = !string.IsNullOrWhiteSpace(latestVer) && CompareVersions(latestVer, currentVersion) > 0;

        return new UpdateInfo
        {
            CurrentVersion = currentVersion,
            LatestTag = string.IsNullOrWhiteSpace(tag) ? $"v{latestVer}" : tag,
            LatestVersion = latestVer,
            ReleaseTitle = string.IsNullOrWhiteSpace(title) ? tag : title,
            ReleaseSummary = SummarizeReleaseNotes(body),
            HtmlUrl = htmlUrl,
            InstallerDownloadUrl = installerUrl,
            InstallerSizeBytes = installerSize,
            PublishedAtUtc = publishedUtc,
            HasUpdate = hasUpdate
        };
    }

    private static string SummarizeReleaseNotes(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "包含功能优化与体验改进，支持一键无感覆盖升级。";
        var lines = body.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => Regex.Replace(l.Trim(), @"^[#*\-\d\.\s>`]+", "").Trim())
            .Select(l => Regex.Replace(l, @"\*\*|__|`|\[([^\]]+)\]\([^\)]+\)", "$1").Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l) &&
                        !l.StartsWith("Full Changelog", StringComparison.OrdinalIgnoreCase) &&
                        !l.StartsWith("What's Changed", StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToArray();

        if (lines.Length == 0) return "包含功能优化与体验改进，支持一键无感覆盖升级。";
        string joined = string.Join(" · ", lines);
        return joined.Length > 72 ? joined[..71] + "…" : joined;
    }

    /// <summary>
    /// Downloads ProxyBar_Setup.exe into LocalAppData\ProxyBar\updates and launches silent overwrite upgrade.
    /// </summary>
    public async Task<(bool ok, string message)> DownloadAndInstallUpdateAsync(
        UpdateInfo info,
        int? activeProxyPort,
        Action<int>? onProgressPercent = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.InstallerDownloadUrl))
        {
            OpenUrl(info.HtmlUrl);
            return (false, "该版本未附带安装包，已打开 GitHub 下载页");
        }

        string updateDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"ProxyBar\updates");
        Directory.CreateDirectory(updateDir);

        string safeTag = Regex.Replace(info.LatestTag, @"[^a-zA-Z0-9._\-]", "_");
        string targetPath = Path.Combine(updateDir, $"ProxyBar_Setup_{safeTag}.exe");
        string tempPath = targetPath + ".downloading";

        int?[] attempts = (activeProxyPort.HasValue && activeProxyPort.Value > 0)
            ? new int?[] { activeProxyPort.Value, null }
            : new int?[] { null };

        Exception? lastErr = null;
        bool downloaded = false;

        foreach (var port in attempts)
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);

                using var client = CreateClient(port, TimeSpan.FromMinutes(3));
                using var resp = await client.GetAsync(info.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();

                long totalBytes = resp.Content.Headers.ContentLength ?? info.InstallerSizeBytes;
                await using (var netStream = await resp.Content.ReadAsStreamAsync(ct))
                await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    long readSoFar = 0;
                    int lastReported = -1;
                    int n;
                    while ((n = await netStream.ReadAsync(buffer, ct)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, n), ct);
                        readSoFar += n;
                        if (totalBytes > 0)
                        {
                            int pct = (int)Math.Clamp((readSoFar * 100L) / totalBytes, 0, 100);
                            if (pct != lastReported)
                            {
                                lastReported = pct;
                                onProgressPercent?.Invoke(pct);
                            }
                        }
                    }
                }

                // Basic integrity check: must be a valid Windows PE executable (>100 KB, starts with 'MZ')
                var fi = new FileInfo(tempPath);
                if (fi.Length < 100 * 1024)
                    throw new InvalidDataException($"下载的安装包体积异常 ({fi.Length} bytes)");

                byte[] header = new byte[2];
                using (var fs = File.OpenRead(tempPath))
                    _ = fs.Read(header, 0, 2);
                if (header[0] != (byte)'M' || header[1] != (byte)'Z')
                    throw new InvalidDataException("下载的文件不是有效的 Windows 安装程序");

                File.Move(tempPath, targetPath, overwrite: true);
                downloaded = true;
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastErr = ex;
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        if (!downloaded)
            return (false, $"下载失败：{lastErr?.Message ?? "网络异常"}");

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = targetPath,
                Arguments = "--silent --upgrade",
                UseShellExecute = true
            });
            return (true, "正在自动覆盖升级并重启小控件...");
        }
        catch (Exception ex)
        {
            return (false, $"无法启动安装程序：{ex.Message}");
        }
    }

    public static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { }
    }
}
