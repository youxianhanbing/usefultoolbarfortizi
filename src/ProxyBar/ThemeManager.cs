using System;
using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using MediaColor = System.Windows.Media.Color;
using MediaColorConverter = System.Windows.Media.ColorConverter;

namespace ProxyBar;

public sealed class ThemePalette
{
    public bool IsDark { get; init; }
    public string CardBg { get; init; } = "";
    public string FlyoutBg { get; init; } = "";
    public string BorderTop { get; init; } = "";
    public string BorderBottom { get; init; } = "";
    public string SubCardBg { get; init; } = "";
    public string SubCardBorder { get; init; } = "";
    public string Divider { get; init; } = "";
    public string TextPrimary { get; init; } = "";
    public string TextSecondary { get; init; } = "";
    public string BadgeBg { get; init; } = "";
    public string BtnBg { get; init; } = "";
    public string BtnHoverBg { get; init; } = "";
    public string BtnBorder { get; init; } = "";
    public string IconMuted { get; init; } = "";
    public string LatencyGoodText { get; init; } = "";
    public string LatencyGoodBg { get; init; } = "";
    public string LatencyGoodBorder { get; init; } = "";
    public string LatencyMidText { get; init; } = "";
    public string LatencyMidBg { get; init; } = "";
    public string LatencyMidBorder { get; init; } = "";
    public string LatencyBadText { get; init; } = "";
    public string LatencyBadBg { get; init; } = "";
    public string LatencyBadBorder { get; init; } = "";
    public string SparklineStroke { get; init; } = "";
}

public static class ThemeManager
{
    public static ThemePalette CurrentPalette { get; private set; }

    static ThemeManager()
    {
        CurrentPalette = LightPalette;
    }

    public static bool SystemUsesLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false);
            if (key == null) return true;
            return Convert.ToInt32(key.GetValue("SystemUsesLightTheme", 1)) == 1;
        }
        catch { return true; }
    }

    public static ThemePalette ResolvePalette(string? themeName)
    {
        string key = string.IsNullOrWhiteSpace(themeName) ? "Auto" : themeName!;
        if (string.Equals(key, "Auto", StringComparison.OrdinalIgnoreCase))
            return SystemUsesLightTaskbar() ? LightPalette : DarkPalette;

        return key.ToLowerInvariant() switch
        {
            "dark" => DarkPalette,
            "iceblue" => IceBluePalette,
            "mint" => MintPalette,
            _ => LightPalette
        };
    }

    public static ThemePalette ApplyTheme(string? themeName)
    {
        var p = ResolvePalette(themeName);
        CurrentPalette = p;

        var res = System.Windows.Application.Current.Resources;
        res["CardBgBrush"] = GetFrozenBrush(p.CardBg);
        res["FlyoutBgBrush"] = GetFrozenBrush(p.FlyoutBg);
        var borderGrad = new LinearGradientBrush(
            (MediaColor)MediaColorConverter.ConvertFromString(p.BorderTop),
            (MediaColor)MediaColorConverter.ConvertFromString(p.BorderBottom),
            new System.Windows.Point(0, 0), new System.Windows.Point(0, 1));
        borderGrad.Freeze();
        res["CardBorderBrush"] = borderGrad;
        res["SubCardBgBrush"] = GetFrozenBrush(p.SubCardBg);
        res["SubCardBorderBrush"] = GetFrozenBrush(p.SubCardBorder);
        res["DividerBrush"] = GetFrozenBrush(p.Divider);
        res["TextPrimaryBrush"] = GetFrozenBrush(p.TextPrimary);
        res["TextSecondaryBrush"] = GetFrozenBrush(p.TextSecondary);
        res["BadgeBgBrush"] = GetFrozenBrush(p.BadgeBg);
        res["BtnBgBrush"] = GetFrozenBrush(p.BtnBg);
        res["BtnHoverBgBrush"] = GetFrozenBrush(p.BtnHoverBg);
        res["BtnBorderBrush"] = GetFrozenBrush(p.BtnBorder);
        res["IconMutedBrush"] = GetFrozenBrush(p.IconMuted);
        res["SparklineBrush"] = GetFrozenBrush(p.SparklineStroke);

        return p;
    }

    private static readonly ConcurrentDictionary<string, SolidColorBrush> _brushCache = new(StringComparer.OrdinalIgnoreCase);

    public static SolidColorBrush GetFrozenBrush(string hex)
    {
        return _brushCache.GetOrAdd(hex, static h =>
        {
            var b = new SolidColorBrush((MediaColor)MediaColorConverter.ConvertFromString(h));
            b.Freeze();
            return b;
        });
    }

    private static readonly ThemePalette LightPalette = new()
    {
        IsDark = false,
        CardBg = "#F2FFFFFF",
        FlyoutBg = "#F6F8FAFC",
        BorderTop = "#D8FFFFFF",
        BorderBottom = "#260F172A",
        SubCardBg = "#CCFFFFFF",
        SubCardBorder = "#1C0F172A",
        Divider = "#140F172A",
        TextPrimary = "#0F172A",
        TextSecondary = "#475569",
        BadgeBg = "#120F172A",
        BtnBg = "#0C0F172A",
        BtnHoverBg = "#1A0F172A",
        BtnBorder = "#1C0F172A",
        IconMuted = "#475569",
        LatencyGoodText = "#15803D",
        LatencyGoodBg = "#1E16A34A",
        LatencyGoodBorder = "#4416A34A",
        LatencyMidText = "#B45309",
        LatencyMidBg = "#1ED97706",
        LatencyMidBorder = "#44D97706",
        LatencyBadText = "#DC2626",
        LatencyBadBg = "#1EDC2626",
        LatencyBadBorder = "#44DC2626",
        SparklineStroke = "#0284C7"
    };

    private static readonly ThemePalette IceBluePalette = new()
    {
        IsDark = false,
        CardBg = "#F2EFF6FF",
        FlyoutBg = "#F6F0F7FF",
        BorderTop = "#E0FFFFFF",
        BorderBottom = "#400284C7",
        SubCardBg = "#D8FFFFFF",
        SubCardBorder = "#2A0284C7",
        Divider = "#1E0284C7",
        TextPrimary = "#0C2D48",
        TextSecondary = "#3B6080",
        BadgeBg = "#180284C7",
        BtnBg = "#120284C7",
        BtnHoverBg = "#220284C7",
        BtnBorder = "#2C0284C7",
        IconMuted = "#0369A1",
        LatencyGoodText = "#047857",
        LatencyGoodBg = "#1E059669",
        LatencyGoodBorder = "#44059669",
        LatencyMidText = "#B45309",
        LatencyMidBg = "#1ED97706",
        LatencyMidBorder = "#44D97706",
        LatencyBadText = "#DC2626",
        LatencyBadBg = "#1EDC2626",
        LatencyBadBorder = "#44DC2626",
        SparklineStroke = "#0284C7"
    };

    private static readonly ThemePalette MintPalette = new()
    {
        IsDark = false,
        CardBg = "#F2ECFDF5",
        FlyoutBg = "#F6F0FDF9",
        BorderTop = "#E0FFFFFF",
        BorderBottom = "#40059669",
        SubCardBg = "#D8FFFFFF",
        SubCardBorder = "#2A059669",
        Divider = "#1E059669",
        TextPrimary = "#064E3B",
        TextSecondary = "#3B6E5C",
        BadgeBg = "#18059669",
        BtnBg = "#12059669",
        BtnHoverBg = "#22059669",
        BtnBorder = "#2C059669",
        IconMuted = "#047857",
        LatencyGoodText = "#047857",
        LatencyGoodBg = "#2210B981",
        LatencyGoodBorder = "#4810B981",
        LatencyMidText = "#B45309",
        LatencyMidBg = "#1ED97706",
        LatencyMidBorder = "#44D97706",
        LatencyBadText = "#DC2626",
        LatencyBadBg = "#1EDC2626",
        LatencyBadBorder = "#44DC2626",
        SparklineStroke = "#059669"
    };

    private static readonly ThemePalette DarkPalette = new()
    {
        IsDark = true,
        CardBg = "#DC181C24",
        FlyoutBg = "#EE181C24",
        BorderTop = "#4CFFFFFF",
        BorderBottom = "#16FFFFFF",
        SubCardBg = "#12FFFFFF",
        SubCardBorder = "#1AFFFFFF",
        Divider = "#1AFFFFFF",
        TextPrimary = "#F8FAFC",
        TextSecondary = "#94A3B8",
        BadgeBg = "#1CFFFFFF",
        BtnBg = "#1BFFFFFF",
        BtnHoverBg = "#30FFFFFF",
        BtnBorder = "#26FFFFFF",
        IconMuted = "#CBD5E1",
        LatencyGoodText = "#4ADE80",
        LatencyGoodBg = "#2222C55E",
        LatencyGoodBorder = "#4422C55E",
        LatencyMidText = "#FBBF24",
        LatencyMidBg = "#22F59E0B",
        LatencyMidBorder = "#44F59E0B",
        LatencyBadText = "#F87171",
        LatencyBadBg = "#22EF4444",
        LatencyBadBorder = "#44EF4444",
        SparklineStroke = "#38BDF8"
    };
}
