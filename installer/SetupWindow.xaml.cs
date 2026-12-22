using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Forms = System.Windows.Forms;

namespace ProxyBarSetup;

public partial class SetupWindow : Window
{
    public SetupWindow()
    {
        InitializeComponent();
        PathBox.Text = InstallerEngine.DefaultInstallDir;
        UninstallBtn.Visibility = Directory.Exists(InstallerEngine.DefaultInstallDir)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void BrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog
        {
            Description = "选择梯子小控件安装目录",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(PathBox.Text) ? PathBox.Text : InstallerEngine.DefaultInstallDir
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            PathBox.Text = dlg.SelectedPath;
    }

    private async void InstallBtn_Click(object sender, RoutedEventArgs e)
    {
        InstallBtn.IsEnabled = false;
        UninstallBtn.IsEnabled = false;
        StatusText.Text = "正在安装并创建快捷方式...";

        var opts = new InstallOptions
        {
            InstallDir = string.IsNullOrWhiteSpace(PathBox.Text) ? InstallerEngine.DefaultInstallDir : PathBox.Text.Trim(),
            CreateDesktopShortcut = DesktopCheck.IsChecked == true,
            CreateStartMenuShortcut = StartMenuCheck.IsChecked == true,
            EnableAutoStart = AutoStartCheck.IsChecked == true,
            LaunchAfterInstall = LaunchCheck.IsChecked == true
        };

        try
        {
            await Task.Run(() => InstallerEngine.Install(opts));
            StatusText.Text = "安装成功！桌面快捷方式和开始菜单均已就绪。";
            InstallBtn.Content = "完成";
            InstallBtn.IsEnabled = true;
            InstallBtn.Click -= InstallBtn_Click;
            InstallBtn.Click += (_, _) => System.Windows.Application.Current.Shutdown(0);
            UninstallBtn.Visibility = Visibility.Visible;
            UninstallBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"安装失败：{ex.Message}";
            InstallBtn.IsEnabled = true;
            UninstallBtn.IsEnabled = true;
        }
    }

    private void UninstallBtn_Click(object sender, RoutedEventArgs e)
    {
        var r = System.Windows.MessageBox.Show("确定要卸载已安装的「梯子小控件」吗？", "确认卸载", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;

        InstallerEngine.Uninstall();
        StatusText.Text = "已彻底卸载并清理所有快捷方式与自启项。";
        UninstallBtn.Visibility = Visibility.Collapsed;
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => System.Windows.Application.Current.Shutdown(0);
}
