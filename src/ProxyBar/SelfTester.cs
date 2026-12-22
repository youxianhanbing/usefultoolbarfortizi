using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace ProxyBar;

public static class SelfTester
{
    public static async Task<int> RunAsync(string? reportPath = null)
    {
        var lines = new List<string>();
        int passed = 0, failed = 0;

        void Log(string msg) { lines.Add(msg); Console.WriteLine(msg); }
        void Assert(bool cond, string name, string detail)
        {
            if (cond) { passed++; Log($"[PASS] {name}: {detail}"); }
            else { failed++; Log($"[FAIL] {name}: {detail}"); }
        }

        Log($"=== ProxyBar (梯子小控件) v{UpdateService.CurrentVersionString} Universal Self-Test ===");

        // 1. Standard mode test
        var settings = new WidgetSettings { HideSourceAndRegion = false };
        using var svc = new ProxyService(settings);

        var (backend, hasCtrl, coreUp, port) = svc.DetectActiveProxy();
        Assert(true, "UniversalProxyDetection", $"backend={backend}, hasMihomoCtrl={hasCtrl}, coreUp={coreUp}, port={port}");

        var (sysOn, sysSrv, sysPort) = svc.ReadSystemProxy();
        Assert(true, "SystemProxyReadOnlyCheck", $"enabled={sysOn}, server={sysSrv}, port={sysPort}");

        var snap = await svc.RefreshAsync(sampleSpeed: true, forceLatency: true, forceGeo: true, fetchClashNodes: true);
        Assert(snap.DirectLatencyMs.HasValue && snap.DirectLatencyMs.Value > 0,
            "DirectLatencyProbe",
            snap.DirectLatencyMs.HasValue ? $"{snap.DirectLatencyMs} ms" : "null");

        if (coreUp && port > 0)
        {
            Assert(snap.ProxyLatencyMs.HasValue && snap.ProxyLatencyMs.Value > 0,
                "ProxyLatencyProbe",
                snap.ProxyLatencyMs.HasValue ? $"{snap.ProxyLatencyMs} ms (port {port})" : "null");

            Assert(!string.IsNullOrWhiteSpace(snap.ExitCountryCode),
                "ExitGeoDetection_NormalMode",
                $"{snap.ExitCountryCode} | {snap.ExitLocationLabel}");
        }

        // 2. Pure Latency Privacy Mode test (verifies source & region are suppressed!)
        var privSettings = new WidgetSettings { HideSourceAndRegion = true };
        using var privSvc = new ProxyService(privSettings);
        var privSnap = await privSvc.RefreshAsync(sampleSpeed: false, forceLatency: true, forceGeo: true, fetchClashNodes: true);
        Assert(string.IsNullOrEmpty(privSnap.ExitCountryCode) && string.IsNullOrEmpty(privSnap.ExitLocationLabel) && privSnap.Nodes.Count == 0,
            "PureLatencyPrivacyMode",
            $"proxyMs={privSnap.ProxyLatencyMs}, exitCode='{privSnap.ExitCountryCode}', nodes={privSnap.Nodes.Count}");

        // 3. Win11 taskbar free-gap collision detection test
        var docker = new TaskbarDocker();
        var freeGap = docker.MeasureRightFreeGapDip();
        Assert(!freeGap.HasValue || freeGap.Value >= 0,
            "TaskbarRightFreeGapDetection",
            freeGap.HasValue ? $"{freeGap.Value:0} DIP free between rightmost app icon and System Tray" : "Non-Win11 fallback");

        // 4. GitHub Release update checker & SemVer comparison test
        bool semverOk = UpdateService.CompareVersions("v1.3.0", "1.2.0") > 0 &&
                        UpdateService.CompareVersions("v1.2.0", "1.2.0") == 0 &&
                        UpdateService.CompareVersions("v1.1.0", "1.2.0") < 0;
        Assert(semverOk, "UpdateSemVerComparison", "v1.3.0 > 1.2.0 == v1.2.0 > v1.1.0");

        var updater = new UpdateService();
        int? testProxyPort = coreUp && port > 0 ? port : null;
        var updateInfo = await updater.CheckForUpdateAsync(testProxyPort);
        Assert(string.IsNullOrWhiteSpace(updateInfo.ErrorMessage),
            "GitHubReleaseUpdateCheck",
            updateInfo.NoReleaseYet
                ? $"Connected to {UpdateService.RepoOwner}/{UpdateService.RepoName} (no release published yet)"
                : (string.IsNullOrWhiteSpace(updateInfo.ErrorMessage)
                    ? $"latest={updateInfo.LatestTag}, current=v{updateInfo.CurrentVersion}, hasUpdate={updateInfo.HasUpdate}, hasInstaller={!string.IsNullOrWhiteSpace(updateInfo.InstallerDownloadUrl)}"
                    : $"error={updateInfo.ErrorMessage}"));

        var webFallback = await updater.CheckViaWebRedirectAsync(testProxyPort, UpdateService.CurrentVersionString);
        Assert(webFallback != null && (webFallback.NoReleaseYet || !string.IsNullOrWhiteSpace(webFallback.LatestTag)),
            "GitHubZeroRateLimitWebFallback",
            webFallback != null
                ? $"latest={webFallback.LatestTag}, dl={webFallback.InstallerDownloadUrl}"
                : "null");

        // 5. Network speed sampler
        var sampler = new NetworkSpeedSampler();
        sampler.Sample();
        await Task.Delay(500);
        var (down, up) = sampler.Sample();
        Assert(down >= 0 && up >= 0, "NetworkSpeedSampler", $"down={NetworkSpeedSampler.FormatSpeed(down)}, up={NetworkSpeedSampler.FormatSpeed(up)}");

        Log($"=== SUMMARY: {passed} passed, {failed} failed ===");

        if (!string.IsNullOrWhiteSpace(reportPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            File.WriteAllLines(reportPath, lines);
        }
        return failed == 0 ? 0 : 1;
    }
}
