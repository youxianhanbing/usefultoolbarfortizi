using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace ProxyBar;

public partial class MainWindow : Window
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private double _currentBarWidthDip = 236;
    private double _currentBarHeightDip = 38;
    private string _appliedEffectiveLayout = "";

    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        @"ProxyBar\settings.json");

    private WidgetSettings _settings = new();
    private ProxyService _proxyService = null!;
    private readonly UpdateService _updateService = new();
    private readonly TaskbarDocker _docker = new();
    private FlyoutWindow _flyout = null!;
    private readonly DispatcherTimer _timer;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _updateCheckLock = new(1, 1);
    private readonly Queue<int> _latencyHistory = new();
    private ProxyStatusSnapshot _lastSnapshot = new();
    private UpdateInfo? _latestUpdate;
    private DateTime _lastUpdateCheckUtc = DateTime.MinValue;
    private string _notifiedUpdateTag = "";
    private bool _isUpdating;

    private Forms.NotifyIcon? _trayIcon;
    private Forms.ContextMenuStrip? _contextMenu;
    private Forms.ToolStripMenuItem? _dockRightItem;
    private Forms.ToolStripMenuItem? _dockLeftItem;
    private Forms.ToolStripMenuItem? _pureLatencyMenuItem;
    private Forms.ToolStripMenuItem? _autoAvoidMenuItem;
    private Forms.ToolStripMenuItem? _checkUpdateMenuItem;
    private Forms.ToolStripMenuItem? _autoUpdateMenuItem;
    private double? _lastRightFreeGapDip;
    private readonly Dictionary<string, Forms.ToolStripMenuItem> _themeMenuItems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Forms.ToolStripMenuItem> _densityMenuItems = new(StringComparer.OrdinalIgnoreCase);

    private System.Drawing.Color? _lastTrayColor;
    private bool _lastAutoSystemLight = true;
    private IntPtr _currentTrayHIcon = IntPtr.Zero;
    private string _lastBarRenderSig = "";

    public MainWindow()
    {
        InitializeComponent();
        LoadSettings();
        ThemeManager.ApplyTheme(_settings.Theme);
        _lastAutoSystemLight = ThemeManager.SystemUsesLightTaskbar();
        _proxyService = new ProxyService(_settings);
        SetupFlyout();
        SetupTrayIcon();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += async (_, _) => await TickRefreshAsync();

        SourceInitialized += (_, _) => ApplyResponsiveLayout(forceReposition: true);

        Loaded += async (_, _) =>
        {
            if (Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--pure-latency", StringComparison.OrdinalIgnoreCase)))
                _settings.HideSourceAndRegion = true;

            ApplyResponsiveLayout(forceReposition: true);

            var initial = _proxyService.ReadLocalState(sampleSpeed: false);
            _lastSnapshot = initial;
            ApplySnapshotToUi(initial, forceUi: true);

            await RefreshNowAsync(sampleSpeed: false, forceLatency: true, forceGeo: true, fetchClashNodes: true);
            _timer.Start();

            if (Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--demo-update", StringComparison.OrdinalIgnoreCase)))
            {
                ApplyUpdateResult(new UpdateInfo
                {
                    CurrentVersion = UpdateService.CurrentVersionString,
                    LatestTag = "v1.3.0",
                    LatestVersion = "1.3.0",
                    ReleaseTitle = "v1.3.0 梯子小控件",
                    ReleaseSummary = "示例更新推送：支持自动检测新版本并一键覆盖升级",
                    HtmlUrl = UpdateService.ReleasesPageUrl,
                    InstallerDownloadUrl = UpdateService.ReleasesPageUrl,
                    HasUpdate = true
                }, manual: true);
            }
            else if (_settings.AutoCheckUpdates)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(10));
                    await Dispatcher.InvokeAsync(() => CheckForUpdatesAsync(manual: false));
                });
            }

            if (Environment.GetCommandLineArgs().Any(a => string.Equals(a, "--flyout", StringComparison.OrdinalIgnoreCase)))
                OpenFlyout();
        };

        Closing += (_, _) => SaveSettings();
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var loaded = JsonSerializer.Deserialize<WidgetSettings>(File.ReadAllText(_settingsPath));
                if (loaded != null) _settings = loaded;
            }
        }
        catch { }
    }

    private void SaveSettings()
    {
        try
        {
            var dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private void SetupFlyout()
    {
        _flyout = new FlyoutWindow();
        _flyout.RefreshRequested += async () =>
        {
            LatencyText.Text = "测速中";
            await RefreshNowAsync(sampleSpeed: true, forceLatency: true, forceGeo: true, fetchClashNodes: true);
        };
        _flyout.PureLatencyToggleRequested += TogglePureLatencyMode;
        _flyout.ClashNodeSwitchRequested += async (group, node) =>
        {
            if (await _proxyService.SwitchClashNodeAsync(group, node))
                await RefreshNowAsync(sampleSpeed: true, forceLatency: true, forceGeo: true, fetchClashNodes: true);
        };
        _flyout.ClashModeSwitchRequested += async (mode) =>
        {
            if (await _proxyService.SetClashModeAsync(mode))
                await RefreshNowAsync(sampleSpeed: true, forceLatency: false, forceGeo: false, fetchClashNodes: true);
        };
        _flyout.UpdateInstallRequested += InstallLatestUpdateAsync;
        _flyout.UpdateDetailsRequested += () =>
        {
            UpdateService.OpenUrl(_latestUpdate?.HtmlUrl ?? UpdateService.ReleasesPageUrl);
        };
        _flyout.UpdateDismissRequested += () =>
        {
            if (_latestUpdate != null && !string.IsNullOrWhiteSpace(_latestUpdate.LatestTag))
            {
                _settings.DismissedUpdateTag = _latestUpdate.LatestTag;
                SaveSettings();
            }
            RefreshUpdateIndicators();
        };
        _flyout.FlyoutHidden += () =>
        {
            ChevronRotate.Angle = 0;
            _timer.Interval = TimeSpan.FromSeconds(5);
        };
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Text = "梯子小控件 (ProxyBar)",
            Visible = true
        };
        UpdateTrayIconColor(System.Drawing.Color.FromArgb(34, 197, 94));

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 / 收起面板", null, (_, _) => Dispatcher.Invoke(ToggleFlyout));
        menu.Items.Add("立即重新测速", null, async (_, _) =>
            await Dispatcher.InvokeAsync(() => RefreshNowAsync(sampleSpeed: _flyout.IsVisible, forceLatency: true, forceGeo: true, fetchClashNodes: true)));
        menu.Items.Add(new Forms.ToolStripSeparator());

        // Pure Latency Privacy Toggle
        _pureLatencyMenuItem = new Forms.ToolStripMenuItem("纯延迟简洁模式（隐藏来源与出口地区）")
        {
            Checked = _settings.HideSourceAndRegion
        };
        _pureLatencyMenuItem.Click += (_, _) => Dispatcher.Invoke(TogglePureLatencyMode);
        menu.Items.Add(_pureLatencyMenuItem);

        // Theme Submenu
        var themeMenu = new Forms.ToolStripMenuItem("外观主题");
        (string key, string label)[] themeChoices =
        {
            ("Auto",    "跟随系统（自动明暗）"),
            ("Light",   "纯净浅色（珍珠白）"),
            ("IceBlue", "海盐冰蓝（浅蓝）"),
            ("Mint",    "薄荷青雾（浅绿）"),
            ("Dark",    "深空磨砂（暗夜黑）")
        };
        foreach (var (key, label) in themeChoices)
        {
            var item = new Forms.ToolStripMenuItem(label)
            {
                Checked = string.Equals(_settings.Theme, key, StringComparison.OrdinalIgnoreCase)
            };
            string k = key;
            item.Click += (_, _) => Dispatcher.Invoke(() => SetTheme(k));
            _themeMenuItems[key] = item;
            themeMenu.DropDownItems.Add(item);
        }
        menu.Items.Add(themeMenu);

        // Responsive Capsule Density Submenu
        var densityMenu = new Forms.ToolStripMenuItem("胶囊尺寸");
        (string key, string label)[] densityChoices =
        {
            ("Auto",     "自动适配屏幕与图标数量（推荐）"),
            ("Standard", "标准（名称 + 地区 + 延迟，236px）"),
            ("Compact",  "紧凑（地区 + 延迟，162px）"),
            ("Minimal",  "超窄（仅状态灯 + 延迟，94px）")
        };
        foreach (var (key, label) in densityChoices)
        {
            var item = new Forms.ToolStripMenuItem(label)
            {
                Checked = string.Equals(_settings.BarDensity, key, StringComparison.OrdinalIgnoreCase)
            };
            string k = key;
            item.Click += (_, _) => Dispatcher.Invoke(() => SetBarDensity(k));
            _densityMenuItems[key] = item;
            densityMenu.DropDownItems.Add(item);
        }
        menu.Items.Add(densityMenu);

        // Auto-Avoid App Icons Collision Toggle
        _autoAvoidMenuItem = new Forms.ToolStripMenuItem("图标过多时自动缩窄 / 让位（防遮挡软件图标）")
        {
            Checked = _settings.AutoAvoidAppIcons
        };
        _autoAvoidMenuItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            _settings.AutoAvoidAppIcons = !_settings.AutoAvoidAppIcons;
            _autoAvoidMenuItem.Checked = _settings.AutoAvoidAppIcons;
            SaveSettings();
            if (!_settings.AutoAvoidAppIcons) _docker.SetYieldHidden(false);
            ApplyResponsiveLayout(forceReposition: true);
        });
        menu.Items.Add(_autoAvoidMenuItem);

        // Dock Position Submenu
        var posMenu = new Forms.ToolStripMenuItem("任务栏贴靠位置");
        _dockRightItem = new Forms.ToolStripMenuItem("任务栏右侧（托盘左旁 · 推荐）")
        {
            Checked = !string.Equals(_settings.DockSide, "Left", StringComparison.OrdinalIgnoreCase)
        };
        _dockLeftItem = new Forms.ToolStripMenuItem("任务栏左侧（智能避让左侧组件）")
        {
            Checked = string.Equals(_settings.DockSide, "Left", StringComparison.OrdinalIgnoreCase)
        };
        _dockRightItem.Click += (_, _) => Dispatcher.Invoke(() => SetDockSide("Right"));
        _dockLeftItem.Click += (_, _) => Dispatcher.Invoke(() => SetDockSide("Left"));

        posMenu.DropDownItems.Add(_dockRightItem);
        posMenu.DropDownItems.Add(_dockLeftItem);
        posMenu.DropDownItems.Add(new Forms.ToolStripSeparator());
        posMenu.DropDownItems.Add("← 向左微调 24px", null, (_, _) => Dispatcher.Invoke(() => AdjustOffset(-24)));
        posMenu.DropDownItems.Add("→ 向右微调 24px", null, (_, _) => Dispatcher.Invoke(() => AdjustOffset(24)));
        posMenu.DropDownItems.Add("重置微调偏移", null, (_, _) => Dispatcher.Invoke(() =>
        {
            _settings.HorizontalOffsetDip = 0;
            SaveSettings();
            RepositionInTaskbar();
        }));
        menu.Items.Add(posMenu);

        var startupItem = new Forms.ToolStripMenuItem("开机自动启动") { Checked = IsStartupEnabled() };
        startupItem.Click += (_, _) =>
        {
            bool next = !IsStartupEnabled();
            SetStartupEnabled(next);
            startupItem.Checked = next;
        };
        menu.Items.Add(startupItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        // GitHub Release Auto-Update Push Controls
        _checkUpdateMenuItem = new Forms.ToolStripMenuItem($"检查更新 (当前 v{UpdateService.CurrentVersionString})");
        _checkUpdateMenuItem.Click += async (_, _) =>
            await Dispatcher.InvokeAsync(() => CheckForUpdatesAsync(manual: true));
        menu.Items.Add(_checkUpdateMenuItem);

        _autoUpdateMenuItem = new Forms.ToolStripMenuItem("自动接收新版本推送")
        {
            Checked = _settings.AutoCheckUpdates
        };
        _autoUpdateMenuItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            _settings.AutoCheckUpdates = !_settings.AutoCheckUpdates;
            _autoUpdateMenuItem.Checked = _settings.AutoCheckUpdates;
            SaveSettings();
        });
        menu.Items.Add(_autoUpdateMenuItem);

        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出梯子小控件", null, (_, _) => Dispatcher.Invoke(ExitWidget));

        _contextMenu = menu;
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.BalloonTipClicked += (_, _) => Dispatcher.Invoke(() =>
        {
            if (_latestUpdate?.HasUpdate == true)
            {
                if (_flyout.IsVisible) _flyout.Activate();
                else OpenFlyout();
            }
        });
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                Dispatcher.Invoke(ToggleFlyout);
        };
    }

    private async void TogglePureLatencyMode()
    {
        _settings.HideSourceAndRegion = !_settings.HideSourceAndRegion;
        if (_pureLatencyMenuItem != null) _pureLatencyMenuItem.Checked = _settings.HideSourceAndRegion;
        SaveSettings();
        ApplyResponsiveLayout(forceReposition: true);
        await RefreshNowAsync(sampleSpeed: _flyout.IsVisible, forceLatency: false, forceGeo: !_settings.HideSourceAndRegion, fetchClashNodes: !_settings.HideSourceAndRegion, forceUi: true);
        if (_flyout.IsVisible && _docker.TryGetWidgetScreenRectDip(out var barRect, out var tbRect))
            _flyout.ShowAnchoredAbove(barRect, tbRect);
    }

    private void SetTheme(string themeKey)
    {
        _settings.Theme = themeKey;
        foreach (var kv in _themeMenuItems)
            kv.Value.Checked = string.Equals(kv.Key, themeKey, StringComparison.OrdinalIgnoreCase);
        ThemeManager.ApplyTheme(themeKey);
        SaveSettings();
        ApplySnapshotToUi(_lastSnapshot, forceUi: true);
    }

    private void SetBarDensity(string densityKey)
    {
        _settings.BarDensity = densityKey;
        foreach (var kv in _densityMenuItems)
            kv.Value.Checked = string.Equals(kv.Key, densityKey, StringComparison.OrdinalIgnoreCase);
        SaveSettings();
        ApplyResponsiveLayout(forceReposition: true);
        if (_flyout.IsVisible && _docker.TryGetWidgetScreenRectDip(out var barRect, out var tbRect))
            _flyout.ShowAnchoredAbove(barRect, tbRect);
    }

    private void SetDockSide(string side)
    {
        _settings.DockSide = side;
        _settings.HorizontalOffsetDip = 0;
        if (_dockRightItem != null) _dockRightItem.Checked = side == "Right";
        if (_dockLeftItem != null) _dockLeftItem.Checked = side == "Left";
        SaveSettings();
        RepositionInTaskbar();
    }

    private void AdjustOffset(int deltaDip)
    {
        _settings.HorizontalOffsetDip += deltaDip;
        SaveSettings();
        RepositionInTaskbar();
    }

    private string ResolveEffectiveLayout()
    {
        // Step 1: Determine desired layout before collision check
        string desired;
        if (_settings.HideSourceAndRegion)
        {
            desired = "Minimal";
        }
        else
        {
            string pref = string.IsNullOrWhiteSpace(_settings.BarDensity) ? "Auto" : _settings.BarDensity;
            if (!string.Equals(pref, "Auto", StringComparison.OrdinalIgnoreCase))
            {
                desired = pref;
            }
            else
            {
                double tbWidthDip = _docker.GetTaskbarWidthDip();
                desired = tbWidthDip < 1360 ? "Minimal" : (tbWidthDip < 1800 ? "Compact" : "Standard");
            }
        }

        // Step 2: Elastic auto-shrink & auto-yield on Right dock when opened apps expand toward the tray!
        if (_settings.AutoAvoidAppIcons &&
            !string.Equals(_settings.DockSide, "Left", StringComparison.OrdinalIgnoreCase) &&
            _lastRightFreeGapDip.HasValue)
        {
            double avail = _lastRightFreeGapDip.Value - 16.0; // Keep 16px clean margin from rightmost app icon + tray
            if (avail < 98) return "YieldHidden";
            if (avail < 168) return "Minimal";
            if (avail < 242 && string.Equals(desired, "Standard", StringComparison.OrdinalIgnoreCase))
                return "Compact";
        }

        return desired;
    }

    private void ApplyResponsiveLayout(bool forceReposition = false)
    {
        string effective = ResolveEffectiveLayout();

        if (string.Equals(effective, "YieldHidden", StringComparison.OrdinalIgnoreCase))
        {
            _appliedEffectiveLayout = effective;
            _docker.SetYieldHidden(true);
            return;
        }

        _docker.SetYieldHidden(false);

        if (forceReposition || !string.Equals(effective, _appliedEffectiveLayout, StringComparison.OrdinalIgnoreCase))
        {
            _appliedEffectiveLayout = effective;
            if (string.Equals(effective, "Minimal", StringComparison.OrdinalIgnoreCase))
            {
                // Ultra-slim 94px micro pill: LED + Latency only (click pill body to expand Flyout!)
                _currentBarWidthDip = 94;
                _currentBarHeightDip = 32;
                BackendTitleText.Visibility = Visibility.Collapsed;
                RegionBadgeBorder.Visibility = Visibility.Collapsed;
                FlyoutBtn.Visibility = Visibility.Collapsed;
                CapsuleBar.CornerRadius = new CornerRadius(16);
                LatencyText.FontSize = 10.5;
            }
            else if (string.Equals(effective, "Compact", StringComparison.OrdinalIgnoreCase))
            {
                _currentBarWidthDip = 162;
                _currentBarHeightDip = 34;
                BackendTitleText.Visibility = Visibility.Collapsed;
                RegionBadgeBorder.Visibility = Visibility.Visible;
                FlyoutBtn.Visibility = Visibility.Visible;
                CapsuleBar.CornerRadius = new CornerRadius(17);
                LatencyText.FontSize = 10.5;
            }
            else
            {
                _currentBarWidthDip = 236;
                _currentBarHeightDip = 38;
                BackendTitleText.Visibility = Visibility.Visible;
                RegionBadgeBorder.Visibility = Visibility.Visible;
                FlyoutBtn.Visibility = Visibility.Visible;
                CapsuleBar.CornerRadius = new CornerRadius(19);
                LatencyText.FontSize = 11;
            }

            Width = _currentBarWidthDip;
            Height = _currentBarHeightDip;
            _docker.ForceRepositionNext();
        }

        _docker.EnsureDockedAndPositioned(this, _currentBarWidthDip, _currentBarHeightDip, _settings.DockSide, _settings.HorizontalOffsetDip);
    }

    private void RepositionInTaskbar()
    {
        _docker.ForceRepositionNext();
        _docker.EnsureDockedAndPositioned(this, _currentBarWidthDip, _currentBarHeightDip, _settings.DockSide, _settings.HorizontalOffsetDip);
        if (_flyout.IsVisible && _docker.TryGetWidgetScreenRectDip(out var barRect, out var tbRect))
            _flyout.ShowAnchoredAbove(barRect, tbRect);
    }

    private static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
            return key?.GetValue("ProxyBar") != null;
        }
        catch { return false; }
    }

    private static void SetStartupEnabled(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (key == null) return;
            if (enable)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe)) key.SetValue("ProxyBar", $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue("ProxyBar", false);
            }
        }
        catch { }
    }

    private void UpdateTrayIconColor(System.Drawing.Color dotColor)
    {
        if (_trayIcon == null || (_lastTrayColor.HasValue && _lastTrayColor.Value == dotColor)) return;
        _lastTrayColor = dotColor;

        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(System.Drawing.Color.Transparent);
        using var bgBrush = new SolidBrush(System.Drawing.Color.FromArgb(242, 24, 28, 36));
        g.FillEllipse(bgBrush, 1, 1, 30, 30);
        using var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(95, 255, 255, 255), 1.5f);
        g.DrawEllipse(pen, 2, 2, 28, 28);
        using var dotBrush = new SolidBrush(dotColor);
        g.FillEllipse(dotBrush, 9, 9, 14, 14);

        var oldHIcon = _currentTrayHIcon;
        var oldIcon = _trayIcon.Icon;
        _currentTrayHIcon = bmp.GetHicon();
        _trayIcon.Icon = System.Drawing.Icon.FromHandle(_currentTrayHIcon);
        oldIcon?.Dispose();
        if (oldHIcon != IntPtr.Zero) DestroyIcon(oldHIcon);
    }

    private void ExitWidget()
    {
        _timer.Stop();
        SaveSettings();
        _flyout.Close();
        _proxyService.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Icon?.Dispose();
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        if (_currentTrayHIcon != IntPtr.Zero)
        {
            DestroyIcon(_currentTrayHIcon);
            _currentTrayHIcon = IntPtr.Zero;
        }
        System.Windows.Application.Current.Shutdown();
    }

    private async Task TickRefreshAsync()
    {
        // Background-thread scan of Win11 rightmost taskbar app icon (never blocks UI thread!)
        if (_settings.AutoAvoidAppIcons && !string.Equals(_settings.DockSide, "Left", StringComparison.OrdinalIgnoreCase))
        {
            _lastRightFreeGapDip = await Task.Run(() => _docker.MeasureRightFreeGapDip());
        }

        ApplyResponsiveLayout(forceReposition: false);

        bool themeChanged = false;
        if (string.Equals(_settings.Theme, "Auto", StringComparison.OrdinalIgnoreCase))
        {
            bool curLight = ThemeManager.SystemUsesLightTaskbar();
            if (curLight != _lastAutoSystemLight)
            {
                _lastAutoSystemLight = curLight;
                ThemeManager.ApplyTheme("Auto");
                themeChanged = true;
            }
        }

        await RefreshNowAsync(sampleSpeed: _flyout.IsVisible, forceLatency: false, forceGeo: false, fetchClashNodes: false, forceUi: themeChanged);

        // Background GitHub Release check every 6 hours (zero impact on idle CPU)
        if (_settings.AutoCheckUpdates && (DateTime.UtcNow - _lastUpdateCheckUtc) >= TimeSpan.FromHours(6))
        {
            _ = CheckForUpdatesAsync(manual: false);
        }
    }

    private bool IsCurrentUpdateDismissed()
    {
        return _latestUpdate != null &&
               !string.IsNullOrWhiteSpace(_settings.DismissedUpdateTag) &&
               string.Equals(_settings.DismissedUpdateTag, _latestUpdate.LatestTag, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshUpdateIndicators()
    {
        bool showUpdate = _latestUpdate != null && _latestUpdate.HasUpdate && !IsCurrentUpdateDismissed();
        UpdateBadgeDot.Visibility = showUpdate ? Visibility.Visible : Visibility.Collapsed;
        _flyout.SetUpdateBanner(_latestUpdate, dismissed: IsCurrentUpdateDismissed());

        if (_checkUpdateMenuItem != null)
        {
            _checkUpdateMenuItem.Text = (_latestUpdate != null && _latestUpdate.HasUpdate)
                ? $"发现新版本 {_latestUpdate.LatestTag}（点击查看更新）"
                : $"检查更新 (当前 v{UpdateService.CurrentVersionString})";
        }

        if (_flyout.IsVisible && _docker.TryGetWidgetScreenRectDip(out var barRect, out var tbRect))
            _flyout.ShowAnchoredAbove(barRect, tbRect);
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (!await _updateCheckLock.WaitAsync(0)) return;
        try
        {
            _lastUpdateCheckUtc = DateTime.UtcNow;
            if (manual && _checkUpdateMenuItem != null)
                _checkUpdateMenuItem.Text = "正在检查更新...";

            int? proxyPort = (_lastSnapshot.CoreRunning && _lastSnapshot.ProxyPort > 0)
                ? _lastSnapshot.ProxyPort
                : (int?)null;

            var info = await _updateService.CheckForUpdateAsync(proxyPort);
            ApplyUpdateResult(info, manual);
        }
        finally
        {
            _updateCheckLock.Release();
        }
    }

    private void ApplyUpdateResult(UpdateInfo info, bool manual)
    {
        if (!string.IsNullOrWhiteSpace(info.ErrorMessage))
        {
            RefreshUpdateIndicators();
            if (manual)
                _trayIcon?.ShowBalloonTip(4000, "检查更新失败", $"暂时无法连接 GitHub：{info.ErrorMessage}", Forms.ToolTipIcon.Warning);
            return;
        }

        if (info.NoReleaseYet)
        {
            RefreshUpdateIndicators();
            if (manual)
                _trayIcon?.ShowBalloonTip(3500, "梯子小控件已是最新", $"当前版本 v{info.CurrentVersion}（仓库暂未发布新 Release）", Forms.ToolTipIcon.Info);
            return;
        }

        _latestUpdate = info;

        if (info.HasUpdate)
        {
            // If the user explicitly clicked "检查更新", un-dismiss so they can install right away
            if (manual && IsCurrentUpdateDismissed())
            {
                _settings.DismissedUpdateTag = "";
                SaveSettings();
            }

            RefreshUpdateIndicators();
            ApplySnapshotToUi(_lastSnapshot, forceUi: true);

            if (!IsCurrentUpdateDismissed() &&
                (manual || !string.Equals(_notifiedUpdateTag, info.LatestTag, StringComparison.OrdinalIgnoreCase)))
            {
                _notifiedUpdateTag = info.LatestTag;
                string body = string.IsNullOrWhiteSpace(info.ReleaseSummary)
                    ? "点击通知展开更新面板，支持一键下载并无感覆盖升级。"
                    : $"{info.ReleaseSummary}\n点击通知即可一键更新。";
                _trayIcon?.ShowBalloonTip(7000, $"梯子小控件发现新版本 {info.LatestTag}", body, Forms.ToolTipIcon.Info);
            }

            if (manual && !_flyout.IsVisible)
                OpenFlyout();
        }
        else
        {
            RefreshUpdateIndicators();
            if (manual)
                _trayIcon?.ShowBalloonTip(3500, "梯子小控件已是最新版本", $"当前已是最新版 v{info.CurrentVersion}（远程最新：{info.LatestTag}）", Forms.ToolTipIcon.Info);
        }
    }

    private async Task InstallLatestUpdateAsync()
    {
        if (_isUpdating || _latestUpdate == null || !_latestUpdate.HasUpdate) return;
        _isUpdating = true;
        _flyout.SetUpdateBusyState("准备下载...", isBusy: true);

        try
        {
            int? proxyPort = (_lastSnapshot.CoreRunning && _lastSnapshot.ProxyPort > 0)
                ? _lastSnapshot.ProxyPort
                : (int?)null;

            var (ok, msg) = await _updateService.DownloadAndInstallUpdateAsync(
                _latestUpdate,
                proxyPort,
                pct => Dispatcher.InvokeAsync(() => _flyout.SetUpdateBusyState($"下载中 {pct}%", isBusy: true)));

            if (ok)
            {
                _flyout.SetUpdateBusyState("正在覆盖升级...", isBusy: true);
                _trayIcon?.ShowBalloonTip(3000, "正在升级梯子小控件", $"已下载 {_latestUpdate.LatestTag}，即将自动重启完成更新。", Forms.ToolTipIcon.Info);
            }
            else
            {
                _flyout.SetUpdateBusyState("重试更新", isBusy: false);
                _trayIcon?.ShowBalloonTip(5000, "自动更新未完成", msg, Forms.ToolTipIcon.Warning);
            }
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private async Task RefreshNowAsync(bool sampleSpeed, bool forceLatency, bool forceGeo, bool fetchClashNodes, bool forceUi = false)
    {
        if (!await _refreshLock.WaitAsync(0)) return;
        try
        {
            var snap = await _proxyService.RefreshAsync(
                sampleSpeed: sampleSpeed,
                forceLatency: forceLatency,
                forceGeo: forceGeo,
                fetchClashNodes: fetchClashNodes);
            _lastSnapshot = snap;
            ApplySnapshotToUi(snap, forceUi: forceUi);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private void ApplySnapshotToUi(ProxyStatusSnapshot snap, bool forceUi = false)
    {
        bool activeProxy = snap.IsProxyActive;
        var pal = ThemeManager.CurrentPalette;

        if (snap.CoreRunning && snap.ProxyLatencyMs.HasValue)
        {
            int ms = snap.ProxyLatencyMs.Value;
            if (_latencyHistory.Count == 0 || _latencyHistory.Last() != ms || _latencyHistory.Count < 16)
            {
                _latencyHistory.Enqueue(ms);
                while (_latencyHistory.Count > 16) _latencyHistory.Dequeue();
            }
        }

        string ledHex;
        System.Drawing.Color trayColor;
        if (!snap.CoreRunning)
        {
            ledHex = "#64748B";
            trayColor = System.Drawing.Color.FromArgb(100, 116, 139);
        }
        else if (!snap.SystemProxyEnabled)
        {
            ledHex = "#F59E0B";
            trayColor = System.Drawing.Color.FromArgb(245, 158, 11);
        }
        else if (snap.ProxyLatencyMs == null)
        {
            ledHex = "#EF4444";
            trayColor = System.Drawing.Color.FromArgb(239, 68, 68);
        }
        else
        {
            ledHex = "#22C55E";
            trayColor = System.Drawing.Color.FromArgb(34, 197, 94);
        }

        string regionStr = !snap.CoreRunning ? "离线"
            : !snap.SystemProxyEnabled ? "直连"
            : !string.IsNullOrWhiteSpace(snap.ExitCountryCode) ? snap.ExitCountryCode
            : "已连";

        string latStr = (snap.CoreRunning && snap.ProxyLatencyMs.HasValue)
            ? $"{snap.ProxyLatencyMs} ms"
            : (!snap.CoreRunning ? "-- ms" : (!snap.SystemProxyEnabled ? "待机" : "超时"));

        string updateSuffix = (_latestUpdate != null && _latestUpdate.HasUpdate && !IsCurrentUpdateDismissed())
            ? $" · 有新版本 {_latestUpdate.LatestTag}"
            : "";

        string barSig = $"{snap.BackendName}|{regionStr}|{latStr}|{ledHex}|{pal.CardBg}|{_settings.HideSourceAndRegion}|{updateSuffix}";
        if (forceUi || barSig != _lastBarRenderSig)
        {
            _lastBarRenderSig = barSig;

            BackendTitleText.Text = snap.BackendName;
            RegionBadgeText.Text = regionStr;
            RegionBadgeText.Foreground = ThemeManager.GetFrozenBrush(
                !snap.CoreRunning ? pal.TextSecondary :
                (!snap.SystemProxyEnabled ? pal.LatencyMidText : pal.TextPrimary));

            StatusDot.Fill = ThemeManager.GetFrozenBrush(ledHex);
            StatusHalo.Fill = ThemeManager.GetFrozenBrush(ledHex);

            LatencyText.Text = latStr;
            if (snap.CoreRunning && snap.ProxyLatencyMs.HasValue)
            {
                int ms = snap.ProxyLatencyMs.Value;
                LatencyText.Foreground = ThemeManager.GetFrozenBrush(ms < 150 ? pal.LatencyGoodText : ms < 320 ? pal.LatencyMidText : pal.LatencyBadText);
                LatencyBtn.Background = ThemeManager.GetFrozenBrush(ms < 150 ? pal.LatencyGoodBg : ms < 320 ? pal.LatencyMidBg : pal.LatencyBadBg);
                LatencyBtn.BorderBrush = ThemeManager.GetFrozenBrush(ms < 150 ? pal.LatencyGoodBorder : ms < 320 ? pal.LatencyMidBorder : pal.LatencyBadBorder);
            }
            else
            {
                LatencyText.Foreground = ThemeManager.GetFrozenBrush((!snap.CoreRunning || !snap.SystemProxyEnabled) ? pal.TextSecondary : pal.LatencyBadText);
                LatencyBtn.Background = ThemeManager.GetFrozenBrush(pal.BadgeBg);
                LatencyBtn.BorderBrush = ThemeManager.GetFrozenBrush(pal.BtnBorder);
            }

            if (_trayIcon != null)
            {
                UpdateTrayIconColor(trayColor);
                string tip = _settings.HideSourceAndRegion
                    ? $"梯子小控件 | {latStr}"
                    : $"梯子小控件 ({snap.BackendName}) | {latStr}";
                _trayIcon.Text = tip.Length > 63 ? tip[..63] : tip;
            }

            CapsuleBar.ToolTip = (_settings.HideSourceAndRegion
                ? $"当前延迟：{latStr}"
                : (string.IsNullOrWhiteSpace(snap.ExitLocationLabel)
                    ? $"{snap.BackendName} · {latStr}"
                    : $"{snap.BackendName} · {snap.ExitLocationLabel} · {latStr}")) + updateSuffix;
        }

        if (_flyout.IsVisible)
            _flyout.UpdateView(snap, _latencyHistory.ToArray(), ledHex, _settings.HideSourceAndRegion);
    }

    private async void OpenFlyout()
    {
        _timer.Interval = TimeSpan.FromSeconds(2);
        var snap = _proxyService.ReadLocalState(sampleSpeed: true);
        _lastSnapshot = snap;

        string ledHex = !snap.CoreRunning ? "#64748B"
            : !snap.SystemProxyEnabled ? "#F59E0B"
            : snap.ProxyLatencyMs == null ? "#EF4444" : "#22C55E";
        _flyout.UpdateView(snap, _latencyHistory.ToArray(), ledHex, _settings.HideSourceAndRegion);

        if (_docker.TryGetWidgetScreenRectDip(out var barRect, out var tbRect))
        {
            // If bar is currently yield-hidden due to full taskbar, anchor Flyout cleanly near the right System Tray!
            if (string.Equals(_appliedEffectiveLayout, "YieldHidden", StringComparison.OrdinalIgnoreCase) && tbRect != Rect.Empty)
            {
                barRect = new Rect(tbRect.Right - 340, tbRect.Top, 280, tbRect.Height);
            }
            _flyout.ShowAnchoredAbove(barRect, tbRect);
            ChevronRotate.Angle = 180;
        }

        await RefreshNowAsync(sampleSpeed: true, forceLatency: false, forceGeo: false, fetchClashNodes: true, forceUi: true);
        if (_flyout.IsVisible && _docker.TryGetWidgetScreenRectDip(out var barRect2, out var tbRect2))
            _flyout.ShowAnchoredAbove(barRect2, tbRect2);
    }

    private void ToggleFlyout()
    {
        if (_flyout.IsVisible)
        {
            _flyout.Hide();
            ChevronRotate.Angle = 0;
            _timer.Interval = TimeSpan.FromSeconds(5);
            return;
        }
        if ((DateTime.UtcNow - _flyout.LastHiddenUtc).TotalMilliseconds < 220)
            return;

        OpenFlyout();
    }

    private void CapsuleBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => ToggleFlyout();

    private void CapsuleBar_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _contextMenu?.Show(Forms.Control.MousePosition);
    }

    private void FlyoutBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ToggleFlyout();
    }

    private async void LatencyBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        // In ultra-slim Minimal mode (chevron hidden), clicking the latency pill smoothly opens the Flyout panel!
        if (FlyoutBtn.Visibility != Visibility.Visible)
        {
            ToggleFlyout();
            return;
        }
        LatencyBtn.IsEnabled = false;
        LatencyText.Text = "测速中";
        try
        {
            await RefreshNowAsync(sampleSpeed: _flyout.IsVisible, forceLatency: true, forceGeo: !_settings.HideSourceAndRegion, fetchClashNodes: _flyout.IsVisible, forceUi: true);
        }
        finally
        {
            LatencyBtn.IsEnabled = true;
        }
    }
}
