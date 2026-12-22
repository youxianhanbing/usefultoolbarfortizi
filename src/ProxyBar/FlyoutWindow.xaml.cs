using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using MediaPoint = System.Windows.Point;

namespace ProxyBar;

public partial class FlyoutWindow : Window
{
    public event Func<Task>? RefreshRequested;
    public event Action? PureLatencyToggleRequested;
    public event Func<string, string, Task>? ClashNodeSwitchRequested;
    public event Func<string, Task>? ClashModeSwitchRequested;
    public event Func<Task>? UpdateInstallRequested;
    public event Action? UpdateDetailsRequested;
    public event Action? UpdateDismissRequested;
    public event Action? FlyoutHidden;

    private string _activeGroupName = "";
    private string _lastNodeRenderKey = "";
    public DateTime LastHiddenUtc { get; private set; } = DateTime.MinValue;

    public FlyoutWindow()
    {
        InitializeComponent();
        Deactivated += (_, _) =>
        {
            if (IsVisible)
            {
                LastHiddenUtc = DateTime.UtcNow;
                Hide();
                FlyoutHidden?.Invoke();
            }
        };
    }

    public void ShowAnchoredAbove(Rect barRectDip, Rect taskbarRectDip)
    {
        var wa = SystemParameters.WorkArea;
        bool isCompactScreen = wa.Width < 1700 || wa.Height < 950;
        FlyoutCardBorder.Width = isCompactScreen ? 286 : 312;
        NodesScrollViewer.MaxHeight = Math.Clamp(wa.Height * 0.16, 102, 148);

        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }
        UpdateLayout();

        double w = ActualWidth > 0 ? ActualWidth : (FlyoutCardBorder.Width + 28);
        double h = ActualHeight > 0 ? ActualHeight : 250;

        double targetLeft = barRectDip.Left + (barRectDip.Width - w) / 2.0;
        double targetTop = (taskbarRectDip != Rect.Empty ? taskbarRectDip.Top : barRectDip.Top) - h + 6;

        targetLeft = Math.Clamp(targetLeft, wa.Left - 6, wa.Right - w + 6);
        targetTop = Math.Clamp(targetTop, wa.Top, wa.Bottom - h + 8);

        Left = targetLeft;
        Top = targetTop;
        Opacity = 1;
        Activate();
    }

    public void UpdateView(ProxyStatusSnapshot snap, int[] latencyHistory, string ledHex, bool hideSourceAndRegion)
    {
        bool activeProxy = snap.IsProxyActive;
        var pal = ThemeManager.CurrentPalette;

        StatusDot.Fill = ThemeManager.GetFrozenBrush(ledHex);
        StatusHalo.Fill = ThemeManager.GetFrozenBrush(ledHex);

        if (hideSourceAndRegion)
        {
            DetailStatusText.Text = activeProxy ? "代理已连接" : (snap.CoreRunning ? "代理待机中" : "未检测到代理");
            DetailGeoText.Text = "简洁模式 · 已隐藏节点来源与出口地区";
            CoreStateBadge.Text = snap.CoreRunning ? "代理在线" : "代理离线";
            PureLatencyBtnText.Text = "显示地区";
        }
        else
        {
            DetailStatusText.Text = activeProxy
                ? $"{snap.BackendName} 已连接 · :{snap.ProxyPort}"
                : (snap.CoreRunning ? $"{snap.BackendName} 待机中（直连）" : "未检测到系统代理");

            if (snap.CoreRunning && !string.IsNullOrWhiteSpace(snap.ExitLocationLabel))
            {
                DetailGeoText.Text = string.IsNullOrWhiteSpace(snap.ExitIsp)
                    ? $"当前出口：{snap.ExitLocationLabel}"
                    : $"当前出口：{snap.ExitLocationLabel} · {snap.ExitIsp}";
            }
            else if (snap.CoreRunning)
            {
                DetailGeoText.Text = "点击「立即测速」刷新出口地区";
            }
            else
            {
                DetailGeoText.Text = "自动适配所有开启系统代理的客户端";
            }
            CoreStateBadge.Text = snap.CoreRunning ? $"端口在线 · :{snap.ProxyPort}" : "未监听代理端口";
            PureLatencyBtnText.Text = "纯延迟模式";
        }

        if (activeProxy && snap.ProxyLatencyMs.HasValue)
        {
            StatePillText.Text = "已连接";
            StatePillText.Foreground = ThemeManager.GetFrozenBrush(pal.LatencyGoodText);
            StatePill.Background = ThemeManager.GetFrozenBrush(pal.LatencyGoodBg);
            StatePill.BorderBrush = ThemeManager.GetFrozenBrush(pal.LatencyGoodBorder);
        }
        else if (activeProxy && !snap.ProxyLatencyMs.HasValue)
        {
            StatePillText.Text = "超时";
            StatePillText.Foreground = ThemeManager.GetFrozenBrush(pal.LatencyBadText);
            StatePill.Background = ThemeManager.GetFrozenBrush(pal.LatencyBadBg);
            StatePill.BorderBrush = ThemeManager.GetFrozenBrush(pal.LatencyBadBorder);
        }
        else if (snap.CoreRunning)
        {
            StatePillText.Text = "直连中";
            StatePillText.Foreground = ThemeManager.GetFrozenBrush(pal.LatencyMidText);
            StatePill.Background = ThemeManager.GetFrozenBrush(pal.LatencyMidBg);
            StatePill.BorderBrush = ThemeManager.GetFrozenBrush(pal.LatencyMidBorder);
        }
        else
        {
            StatePillText.Text = "离线";
            StatePillText.Foreground = ThemeManager.GetFrozenBrush(pal.TextSecondary);
            StatePill.Background = ThemeManager.GetFrozenBrush(pal.BadgeBg);
            StatePill.BorderBrush = ThemeManager.GetFrozenBrush(pal.BtnBorder);
        }

        if (snap.CoreRunning && snap.ProxyLatencyMs.HasValue)
        {
            int ms = snap.ProxyLatencyMs.Value;
            CardProxyDelay.Text = $"{ms} ms";
            CardProxyDelay.Foreground = ThemeManager.GetFrozenBrush(ms < 150 ? pal.LatencyGoodText : ms < 320 ? pal.LatencyMidText : pal.LatencyBadText);
        }
        else
        {
            CardProxyDelay.Text = !snap.CoreRunning ? "--" : (activeProxy ? "超时" : "待机");
            CardProxyDelay.Foreground = ThemeManager.GetFrozenBrush((!snap.CoreRunning || !activeProxy) ? pal.TextSecondary : pal.LatencyBadText);
        }

        CardDirectDelay.Text = snap.DirectLatencyMs.HasValue ? $"{snap.DirectLatencyMs} ms" : "-- ms";
        DownSpeedText.Text = NetworkSpeedSampler.FormatSpeed(snap.DownloadBytesPerSec);
        UpSpeedText.Text = NetworkSpeedSampler.FormatSpeed(snap.UploadBytesPerSec);

        // Show native Clash/Mihomo node controls ONLY when available and not in Privacy/Pure-Latency mode
        if (!hideSourceAndRegion && snap.HasMihomoController && snap.CoreRunning && snap.Nodes.Count > 0)
        {
            ClashSection.Visibility = Visibility.Visible;
            _activeGroupName = snap.ActiveGroupName;
            ClashGroupHeader.Text = $"{snap.ActiveGroupName} · 当前: {snap.ActiveNodeName}";

            HighlightModeButton(ModeRuleBtn, snap.ProxyMode == "rule", pal);
            HighlightModeButton(ModeGlobalBtn, snap.ProxyMode == "global", pal);
            HighlightModeButton(ModeDirectBtn, snap.ProxyMode == "direct", pal);

            string renderKey = $"{snap.ActiveGroupName}|{snap.ActiveNodeName}|{snap.Nodes.Count}";
            if (renderKey != _lastNodeRenderKey)
            {
                _lastNodeRenderKey = renderKey;
                NodesItemsControl.ItemsSource = snap.Nodes;
            }
        }
        else
        {
            ClashSection.Visibility = Visibility.Collapsed;
            _lastNodeRenderKey = "";
        }

        UpdateSparkline(latencyHistory);
    }

    private static void HighlightModeButton(System.Windows.Controls.Button btn, bool active, ThemePalette pal)
    {
        if (active)
        {
            btn.Background = ThemeManager.GetFrozenBrush(pal.LatencyGoodBg);
            btn.BorderBrush = ThemeManager.GetFrozenBrush(pal.LatencyGoodBorder);
            btn.Foreground = ThemeManager.GetFrozenBrush(pal.LatencyGoodText);
        }
        else
        {
            btn.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
            btn.ClearValue(System.Windows.Controls.Control.BorderBrushProperty);
            btn.ClearValue(System.Windows.Controls.Control.ForegroundProperty);
        }
    }

    private void UpdateSparkline(int[] arr)
    {
        if (arr.Length < 2) return;
        var pts = new PointCollection();
        double w = SparklineCanvas.Width;
        double h = SparklineCanvas.Height;
        int maxVal = Math.Max(120, arr.Max());
        int minVal = Math.Max(0, arr.Min() - 20);
        double span = Math.Max(1, maxVal - minVal);

        for (int i = 0; i < arr.Length; i++)
        {
            double x = (double)i / (arr.Length - 1) * w;
            double norm = (arr[i] - minVal) / span;
            double y = h - 2 - norm * (h - 4);
            pts.Add(new MediaPoint(x, y));
        }
        LatencySparkline.Points = pts;
    }

    public void SetUpdateBanner(UpdateInfo? info, bool dismissed)
    {
        if (info != null && info.HasUpdate && !dismissed)
        {
            UpdateBanner.Visibility = Visibility.Visible;
            UpdateTitleText.Text = $"发现新版本 {info.LatestTag}";
            UpdateSummaryText.Text = string.IsNullOrWhiteSpace(info.ReleaseSummary)
                ? "支持一键自动下载并无感覆盖升级"
                : info.ReleaseSummary;
            UpdateNowBtn.IsEnabled = true;
            UpdateNowBtnText.Text = string.IsNullOrWhiteSpace(info.InstallerDownloadUrl) ? "前往下载" : "一键更新";
        }
        else
        {
            UpdateBanner.Visibility = Visibility.Collapsed;
        }
    }

    public void SetUpdateBusyState(string buttonText, bool isBusy)
    {
        UpdateNowBtnText.Text = buttonText;
        UpdateNowBtn.IsEnabled = !isBusy;
        UpdateDismissBtn.IsEnabled = !isBusy;
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshBtn.IsEnabled = false;
        try { if (RefreshRequested != null) await RefreshRequested.Invoke(); }
        finally { RefreshBtn.IsEnabled = true; }
    }

    private async void UpdateNowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (UpdateInstallRequested != null) await UpdateInstallRequested.Invoke();
    }

    private void UpdateDetailsBtn_Click(object sender, RoutedEventArgs e) => UpdateDetailsRequested?.Invoke();

    private void UpdateDismissBtn_Click(object sender, RoutedEventArgs e) => UpdateDismissRequested?.Invoke();

    private void PureLatencyBtn_Click(object sender, RoutedEventArgs e) => PureLatencyToggleRequested?.Invoke();

    private async void ModeRuleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ClashModeSwitchRequested != null) await ClashModeSwitchRequested.Invoke("rule");
    }

    private async void ModeGlobalBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ClashModeSwitchRequested != null) await ClashModeSwitchRequested.Invoke("global");
    }

    private async void ModeDirectBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ClashModeSwitchRequested != null) await ClashModeSwitchRequested.Invoke("direct");
    }

    private async void NodeItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string nodeName && !string.IsNullOrEmpty(_activeGroupName))
        {
            btn.IsEnabled = false;
            try { if (ClashNodeSwitchRequested != null) await ClashNodeSwitchRequested.Invoke(_activeGroupName, nodeName); }
            finally { btn.IsEnabled = true; }
        }
    }
}
