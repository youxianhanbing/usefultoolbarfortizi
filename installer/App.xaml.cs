using System;
using System.Linq;
using System.Windows;

namespace ProxyBarSetup;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool isUninstall = e.Args.Any(a => string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase));
        bool isSilent = e.Args.Any(a => string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase));
        bool isUpgrade = e.Args.Any(a => string.Equals(a, "--upgrade", StringComparison.OrdinalIgnoreCase));
        bool noLaunch = e.Args.Any(a => string.Equals(a, "--no-launch", StringComparison.OrdinalIgnoreCase));

        if (isUninstall)
        {
            if (!isSilent)
            {
                var r = System.Windows.MessageBox.Show(
                    "确定要卸载「梯子小控件 (ProxyBar)」吗？\n\n将会自动关闭小控件并清理桌面/开始菜单快捷方式与开机自启项。",
                    "卸载梯子小控件",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (r != MessageBoxResult.Yes) { Shutdown(0); return; }
            }

            InstallerEngine.Uninstall();
            if (!isSilent)
                System.Windows.MessageBox.Show("已成功卸载「梯子小控件」。", "卸载完成", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        if (isSilent)
        {
            string installDir = InstallerEngine.DefaultInstallDir;
            bool enableAutoStart = true;
            bool createDesktop = true;

            if (isUpgrade)
            {
                try
                {
                    using var uKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(InstallerEngine.UninstallRegPath, false);
                    var existingDir = uKey?.GetValue("InstallLocation")?.ToString();
                    if (!string.IsNullOrWhiteSpace(existingDir)) installDir = existingDir;

                    using var rKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(InstallerEngine.RunRegPath, false);
                    enableAutoStart = rKey?.GetValue(InstallerEngine.AppId) != null;

                    createDesktop = System.IO.File.Exists(InstallerEngine.DesktopShortcutPath);
                }
                catch { }
            }

            InstallerEngine.Install(new InstallOptions
            {
                InstallDir = installDir,
                CreateDesktopShortcut = createDesktop,
                CreateStartMenuShortcut = true,
                EnableAutoStart = enableAutoStart,
                LaunchAfterInstall = !noLaunch
            });
            Shutdown(0);
            return;
        }

        var win = new SetupWindow();
        MainWindow = win;
        win.Show();
    }
}
