using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PCPulse.App.Services;

/// <summary>Единая геометрия модулей хоста: идентификатор, а не произвольное имя.</summary>
internal enum ModuleIconKind
{
    Network,
    Memory,
    Drive,
    Generic
}

internal static class ModuleIcons
{
    internal const double NavigationSize = 22;
    internal const double TileSize = 32;
    internal const double TileGlyphSize = 24;
    private static readonly Lazy<IBrush> NavigationColor = new(() => Brush.Parse("#83C3D7"));
    internal static IBrush NavigationBrush => NavigationColor.Value;

    internal static ModuleIconKind KindFor(string? moduleId)
    {
        if (string.Equals(moduleId, "netpulse", StringComparison.OrdinalIgnoreCase))
            return ModuleIconKind.Network;
        if (string.Equals(moduleId, "mempulse", StringComparison.OrdinalIgnoreCase))
            return ModuleIconKind.Memory;
        if (string.Equals(moduleId, "diskpulse", StringComparison.OrdinalIgnoreCase))
            return ModuleIconKind.Drive;
        return ModuleIconKind.Generic;
    }

    // Original 24-unit silhouettes. Filled outlines and cutouts preserve a
    // consistent ~2-unit line weight without depending on fonts or emoji.
    internal static string GeometryPath(ModuleIconKind kind) => kind switch
    {
        // Network topology: one upstream node and two linked endpoints.
        ModuleIconKind.Network =>
            "M10 1.5 H14 Q15 1.5 15 2.5 V6 Q15 7 14 7 H10 Q9 7 9 6 V2.5 Q9 1.5 10 1.5 Z " +
            "M11 3.5 V5 H13 V3.5 Z " +
            "M11 7 H13 V10 H20 V16 H18 V12 H6 V16 H4 V10 H11 Z " +
            "M3 16 H7 Q8 16 8 17 V21 Q8 22 7 22 H3 Q2 22 2 21 V17 Q2 16 3 16 Z " +
            "M4 18 V20 H6 V18 Z " +
            "M17 16 H21 Q22 16 22 17 V21 Q22 22 21 22 H17 Q16 22 16 21 V17 Q16 16 17 16 Z " +
            "M18 18 V20 H20 V18 Z",

        // RAM DIMM: board, memory chips and the row of contact pins.
        ModuleIconKind.Memory =>
            "M3 5.5 H21 Q22 5.5 22 6.5 V16 Q22 17 21 17 H3 Q2 17 2 16 V6.5 Q2 5.5 3 5.5 Z " +
            "M4 7.5 V15 H20 V7.5 Z " +
            "M5.5 9.5 H8.5 V13 H5.5 Z M10.5 9.5 H13.5 V13 H10.5 Z M15.5 9.5 H18.5 V13 H15.5 Z " +
            "M4 17 H6 V20.5 H4 Z M7.5 17 H9.5 V20.5 H7.5 Z M11 17 H13 V20.5 H11 Z " +
            "M14.5 17 H16.5 V20.5 H14.5 Z M18 17 H20 V20.5 H18 Z",

        // Physical drive: sloped housing, front panel, slot and activity light.
        ModuleIconKind.Drive =>
            "M6 3.5 H18 Q19 3.5 19.5 4.5 L22 12 V19.5 Q22 21 20.5 21 H3.5 Q2 21 2 19.5 V12 L4.5 4.5 Q5 3.5 6 3.5 Z " +
            "M6.3 5.5 L4.3 11.5 H19.7 L17.7 5.5 Z " +
            "M4 13.5 V19 H20 V13.5 Z " +
            "M6 15.5 H14.5 V17 H6 Z M17 15.3 A1 1 0 1 1 17 17.3 A1 1 0 1 1 17 15.3 Z",

        // Unknown/third-party module: neutral package, never inferred branding.
        _ =>
            "M12 2 L22 8 V16 L12 22 L2 16 V8 Z " +
            "M12 4.3 L4.4 8.7 L12 13 L19.6 8.7 Z " +
            "M4 10.7 V14.9 L11 19.1 V14.8 Z " +
            "M13 14.8 V19.1 L20 14.9 V10.7 Z"
    };

    internal static PathIcon Create(string? moduleId, double size, IBrush foreground)
    {
        var kind = KindFor(moduleId);
        return new PathIcon
        {
            Data = Geometry.Parse(GeometryPath(kind)),
            Foreground = foreground,
            Width = size,
            Height = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = false,
            IsHitTestVisible = false,
            Tag = kind
        };
    }

    internal static PathIcon CreateNavigation(string? moduleId) =>
        Create(moduleId, NavigationSize, NavigationBrush);

    internal static Border CreateTile(string? moduleId) => new()
    {
        Width = TileSize,
        Height = TileSize,
        CornerRadius = new CornerRadius(8),
        Background = ThemeTokens.AccentSoftBrush,
        VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false,
        Child = Create(moduleId, TileGlyphSize, ThemeTokens.AccentBrush)
    };

    // The host's own simple pulse mark; application and tray assets are unchanged.
    internal static PathIcon CreateBrandMark() => new()
    {
        Data = Geometry.Parse("M1.5 11 H5 L8 4 L11.4 17 L14.5 8 L17 11 H22.5 V13 H16 L15.1 11.6 L10.9 22 L7.5 10 L6.3 13 H1.5 Z"),
        Foreground = ThemeTokens.AccentBrush,
        Width = 27,
        Height = 27,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Focusable = false,
        IsHitTestVisible = false
    };
}
