using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using Microsoft.Win32;

namespace ProxyBar;

public sealed class TaskbarDocker
{
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_CHILD = 0x40000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint WS_CLIPCHILDREN = 0x02000000;

    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;

    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _dockedTrayHwnd = IntPtr.Zero;
    private int _lastX = int.MinValue;
    private int _lastY = int.MinValue;
    private int _lastW = int.MinValue;
    private int _lastH = int.MinValue;
    private bool _isBarHiddenForYield;

    public double GetDpiScale()
    {
        IntPtr target = _dockedTrayHwnd != IntPtr.Zero ? _dockedTrayHwnd : FindWindow("Shell_TrayWnd", null);
        if (target == IntPtr.Zero) return 1.0;
        try
        {
            uint dpi = GetDpiForWindow(target);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch { return 1.0; }
    }

    public double GetTaskbarWidthDip()
    {
        IntPtr tray = _dockedTrayHwnd != IntPtr.Zero ? _dockedTrayHwnd : FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero || !GetWindowRect(tray, out RECT tr) || tr.Width <= 0)
            return SystemParameters.PrimaryScreenWidth;
        return tr.Width / GetDpiScale();
    }

    /// <summary>
    /// Measures the exact horizontal free gap (in DIPs) between the rightmost Windows 11 taskbar app icon
    /// and the left edge of the System Tray (TrayNotifyWnd). Returns null if unavailable (e.g. non-Win11 shell).
    /// Designed to be called on a background thread so UI never stalls.
    /// </summary>
    public double? MeasureRightFreeGapDip()
    {
        try
        {
            IntPtr tray = _dockedTrayHwnd != IntPtr.Zero ? _dockedTrayHwnd : FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero || !IsWindow(tray)) return null;

            IntPtr notify = FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
            if (notify == IntPtr.Zero || !GetWindowRect(notify, out RECT notifyRect) || notifyRect.Left <= 0)
                return null;

            var root = AutomationElement.FromHandle(tray);
            if (root == null) return null;

            var cond = new OrCondition(
                new PropertyCondition(AutomationElement.ClassNameProperty, "Taskbar.TaskListButtonAutomationPeer"),
                new PropertyCondition(AutomationElement.ClassNameProperty, "Taskbar.OverflowButtonAutomationPeer"));

            var buttons = root.FindAll(TreeScope.Descendants, cond);
            if (buttons == null || buttons.Count == 0) return null;

            double maxAppRightPx = 0;
            for (int i = 0; i < buttons.Count; i++)
            {
                try
                {
                    var rect = buttons[i].Current.BoundingRectangle;
                    if (!rect.IsEmpty && rect.Width > 0 && rect.Right < notifyRect.Left && rect.Right > maxAppRightPx)
                        maxAppRightPx = rect.Right;
                }
                catch { }
            }

            if (maxAppRightPx <= 0) return null;
            double scale = GetDpiScale();
            double gapPx = notifyRect.Left - maxAppRightPx;
            return Math.Max(0, gapPx / scale);
        }
        catch
        {
            return null;
        }
    }

    public void SetYieldHidden(bool hidden)
    {
        if (_hwnd == IntPtr.Zero || _isBarHiddenForYield == hidden) return;
        _isBarHiddenForYield = hidden;
        uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | (hidden ? SWP_HIDEWINDOW : SWP_SHOWWINDOW);
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, flags);
    }

    private static double DetectSmartLeftStartDip()
    {
        // Avoid left-docked taskbar bars (e.g. Melos/AFMediaBar) if present
        if (Process.GetProcessesByName("AFMediaBar").Length > 0)
        {
            try
            {
                string cfg = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"AFMediaBar\settings.json");
                if (File.Exists(cfg))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(cfg));
                    if (doc.RootElement.TryGetProperty("settings", out var s))
                    {
                        bool enabled = !s.TryGetProperty("taskbarBarEnabled", out var en) || en.GetBoolean();
                        string pos = s.TryGetProperty("position", out var pe) ? (pe.GetString() ?? "Start") : "Start";
                        if (enabled && string.Equals(pos, "Start", StringComparison.OrdinalIgnoreCase))
                        {
                            double len = 376;
                            if (s.TryGetProperty("taskbarExperience", out var te) &&
                                te.TryGetProperty("fixedLengthDip", out var fl) &&
                                fl.TryGetDouble(out var parsed) && parsed > 100 && parsed < 900)
                                len = parsed;
                            return len + 16;
                        }
                    }
                }
            }
            catch { }
            return 392;
        }

        // Avoid Windows 11 Widgets button if enabled
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", false);
            if (key != null && Convert.ToInt32(key.GetValue("TaskbarDa", 0)) == 1)
                return 176;
        }
        catch { }

        return 12;
    }

    public bool EnsureDockedAndPositioned(Window window, double widthDip, double heightDip, string dockSide, int horizontalOffsetDip)
    {
        var helper = new WindowInteropHelper(window);
        _hwnd = helper.Handle;
        if (_hwnd == IntPtr.Zero) return false;

        IntPtr tray = FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero || !IsWindow(tray)) return false;

        if (_dockedTrayHwnd != tray || GetParent(_hwnd) != tray)
        {
            long style = GetWindowLongPtr64(_hwnd, GWL_STYLE).ToInt64();
            style = (style & ~(long)WS_POPUP) | (long)WS_CHILD | (long)WS_CLIPSIBLINGS | (long)WS_CLIPCHILDREN;
            SetWindowLongPtr64(_hwnd, GWL_STYLE, new IntPtr(style));

            long exStyle = GetWindowLongPtr64(_hwnd, GWL_EXSTYLE).ToInt64();
            exStyle |= (long)(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_LAYERED);
            SetWindowLongPtr64(_hwnd, GWL_EXSTYLE, new IntPtr(exStyle));

            SetParent(_hwnd, tray);
            _dockedTrayHwnd = tray;
            _lastX = int.MinValue;
        }

        if (!GetWindowRect(tray, out RECT trayRect) || trayRect.Width <= 0 || trayRect.Height <= 0)
            return false;

        double scale = GetDpiScale();
        double trayWidthDip = trayRect.Width / scale;
        int wPx = (int)Math.Round(widthDip * scale);
        int hPx = Math.Min((int)Math.Round(heightDip * scale), Math.Max(26, trayRect.Height - (int)Math.Round(8 * scale)));
        int yPx = Math.Max(0, (trayRect.Height - hPx) / 2);
        int offsetPx = (int)Math.Round(horizontalOffsetDip * scale);

        int xPx;
        if (string.Equals(dockSide, "Left", StringComparison.OrdinalIgnoreCase))
        {
            xPx = (int)Math.Round(DetectSmartLeftStartDip() * scale) + offsetPx;
        }
        else
        {
            IntPtr notify = FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
            int rightAnchorPx = (notify != IntPtr.Zero && GetWindowRect(notify, out RECT notifyRect) && notifyRect.Left > trayRect.Left)
                ? (notifyRect.Left - trayRect.Left)
                : (trayRect.Width - (int)Math.Round(280 * scale));

            double gapDip = trayWidthDip < 1700 ? 6.0 : 10.0;
            xPx = rightAnchorPx - wPx - (int)Math.Round(gapDip * scale) + offsetPx;
        }

        int minX = (int)Math.Round(8 * scale);
        int maxX = Math.Max(minX, trayRect.Width - wPx - (int)Math.Round(8 * scale));
        xPx = Math.Clamp(xPx, minX, maxX);

        if (!_isBarHiddenForYield && (xPx != _lastX || yPx != _lastY || wPx != _lastW || hPx != _lastH))
        {
            SetWindowPos(_hwnd, HWND_TOP, xPx, yPx, wPx, hPx, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            _lastX = xPx;
            _lastY = yPx;
            _lastW = wPx;
            _lastH = hPx;
        }
        return true;
    }

    public void ForceRepositionNext() => _lastX = int.MinValue;

    public bool TryGetWidgetScreenRectDip(out Rect screenRectDip, out Rect taskbarRectDip)
    {
        screenRectDip = Rect.Empty;
        taskbarRectDip = Rect.Empty;
        if (_hwnd == IntPtr.Zero || !GetWindowRect(_hwnd, out RECT wr)) return false;

        double scale = GetDpiScale();
        screenRectDip = new Rect(wr.Left / scale, wr.Top / scale, wr.Width / scale, wr.Height / scale);

        IntPtr tray = _dockedTrayHwnd != IntPtr.Zero ? _dockedTrayHwnd : FindWindow("Shell_TrayWnd", null);
        if (tray != IntPtr.Zero && GetWindowRect(tray, out RECT tr))
            taskbarRectDip = new Rect(tr.Left / scale, tr.Top / scale, tr.Width / scale, tr.Height / scale);

        return true;
    }
}
