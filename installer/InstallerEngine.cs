using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using Microsoft.Win32;

namespace ProxyBarSetup;

public sealed class InstallOptions
{
    public string InstallDir { get; set; } = InstallerEngine.DefaultInstallDir;
    public bool CreateDesktopShortcut { get; set; } = true;
    public bool CreateStartMenuShortcut { get; set; } = true;
    public bool EnableAutoStart { get; set; } = true;
    public bool LaunchAfterInstall { get; set; } = true;
}

public static class InstallerEngine
{
    public const string AppId = "ProxyBar";
    public const string DisplayName = "梯子小控件";
    public const string DisplayVersion = "1.2.1";
    public const string UninstallRegPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ProxyBar";
    public const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static string DefaultInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\ProxyBar");

    public static string DesktopShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{DisplayName}.lnk");

    public static string StartMenuDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), @"Programs\梯子小控件");

    public static string StartMenuShortcutPath =>
        Path.Combine(StartMenuDir, $"{DisplayName}.lnk");

    public static string StartMenuUninstallShortcutPath =>
        Path.Combine(StartMenuDir, $"卸载 {DisplayName}.lnk");

    public static void StopRunningWidget()
    {
        foreach (var procName in new[] { "ProxyBar", "MaoMaoWidget" })
        {
            foreach (var p in Process.GetProcessesByName(procName))
            {
                try { p.Kill(true); p.WaitForExit(2000); } catch { }
            }
        }
        Thread.Sleep(250);
    }

    public static void Install(InstallOptions opts)
    {
        StopRunningWidget();

        Directory.CreateDirectory(opts.InstallDir);
        string targetExe = Path.Combine(opts.InstallDir, "ProxyBar.exe");
        string targetIco = Path.Combine(opts.InstallDir, "app.ico");
        string targetUninst = Path.Combine(opts.InstallDir, "Uninstall.exe");

        ExtractEmbeddedResource("ProxyBar.exe", targetExe);
        ExtractEmbeddedResource("app.ico", targetIco);

        string? selfExe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(selfExe) && File.Exists(selfExe) &&
            !string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(targetUninst), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(selfExe, targetUninst, overwrite: true);
        }

        if (opts.CreateDesktopShortcut)
            CreateShortcut(DesktopShortcutPath, targetExe, opts.InstallDir, targetIco, "Windows 11 任务栏通用代理监控小控件");

        if (opts.CreateStartMenuShortcut)
        {
            Directory.CreateDirectory(StartMenuDir);
            CreateShortcut(StartMenuShortcutPath, targetExe, opts.InstallDir, targetIco, "Windows 11 任务栏通用代理监控小控件");
            if (File.Exists(targetUninst))
                CreateShortcut(StartMenuUninstallShortcutPath, targetUninst, opts.InstallDir, targetIco, "卸载梯子小控件", "--uninstall");
        }

        using (var runKey = Registry.CurrentUser.CreateSubKey(RunRegPath))
        {
            if (opts.EnableAutoStart)
                runKey.SetValue(AppId, $"\"{targetExe}\"");
            else
                runKey.DeleteValue(AppId, false);
        }

        using (var uninstKey = Registry.CurrentUser.CreateSubKey(UninstallRegPath))
        {
            long sizeKb = Math.Max(100, new FileInfo(targetExe).Length / 1024);
            uninstKey.SetValue("DisplayName", DisplayName);
            uninstKey.SetValue("DisplayVersion", DisplayVersion);
            uninstKey.SetValue("Publisher", "ProxyBar Open Source");
            uninstKey.SetValue("InstallLocation", opts.InstallDir);
            uninstKey.SetValue("DisplayIcon", targetIco);
            uninstKey.SetValue("UninstallString", $"\"{targetUninst}\" --uninstall");
            uninstKey.SetValue("QuietUninstallString", $"\"{targetUninst}\" --uninstall --silent");
            uninstKey.SetValue("NoModify", 1, RegistryValueKind.DWord);
            uninstKey.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            uninstKey.SetValue("EstimatedSize", (int)sizeKb, RegistryValueKind.DWord);
        }

        if (opts.LaunchAfterInstall)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{targetExe}\"",
                UseShellExecute = true
            });
        }
    }

    public static void Uninstall()
    {
        StopRunningWidget();

        string? installDir = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegPath, false);
            installDir = key?.GetValue("InstallLocation")?.ToString();
        }
        catch { }
        if (string.IsNullOrWhiteSpace(installDir)) installDir = DefaultInstallDir;

        TryDeleteFile(DesktopShortcutPath);
        TryDeleteDir(StartMenuDir);

        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(RunRegPath, true);
            runKey?.DeleteValue(AppId, false);
        }
        catch { }

        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallRegPath, false); } catch { }

        TryDeleteFile(Path.Combine(installDir, "ProxyBar.exe"));
        TryDeleteFile(Path.Combine(installDir, "app.ico"));

        if (Directory.Exists(installDir))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/C ping 127.0.0.1 -n 3 > nul & rmdir /S /Q \"{installDir}\"",
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true
                });
            }
            catch { }
        }
    }

    private static void ExtractEmbeddedResource(string resourceName, string outputPath)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource: {resourceName}");
        using var fs = File.Create(outputPath);
        stream.CopyTo(fs);
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string iconPath, string description, string arguments = "")
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return;
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic lnk = shell.CreateShortcut(shortcutPath);
        lnk.TargetPath = targetPath;
        lnk.WorkingDirectory = workingDir;
        lnk.IconLocation = iconPath;
        lnk.Description = description;
        if (!string.IsNullOrEmpty(arguments)) lnk.Arguments = arguments;
        lnk.Save();
    }

    private static void TryDeleteFile(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
    private static void TryDeleteDir(string path) { try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { } }
}
