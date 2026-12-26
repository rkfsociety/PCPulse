namespace PCPulse.App.Services;

/// <summary>Базовые размеры оболочки; не меняют layout встроенного модуля.</summary>
internal static class HostLayout
{
    internal const double CompactNavigationWidth = 72;
    internal const double ExpandedNavigationWidth = 232;
    internal const double CompactBreakpoint = 850;
    internal const double CardGap = 12;
    internal const double OverviewMetricMinWidth = 156;
    internal const double OverviewModuleMinWidth = 264;

    internal static bool IsCompactNavigation(double windowWidth, bool preferCompact) =>
        preferCompact || windowWidth < CompactBreakpoint;

    // Ширина уже измеренного рабочего пространства, а не всего окна.
    internal static int OverviewColumns(double width, int cardCount, double minWidth)
    {
        if (!double.IsFinite(width) || width <= 0 || cardCount <= 1 || minWidth <= 0)
            return 1;
        return Math.Clamp((int)Math.Floor(width / (minWidth + CardGap)), 1, Math.Min(4, cardCount));
    }

    internal static double OverviewCardWidth(double width, int cardCount, double minWidth)
    {
        if (!double.IsFinite(width) || width <= 0)
            return 1;
        var columns = OverviewColumns(width, cardCount, minWidth);
        // Round down so per-control layout rounding cannot push the last card
        // to the next row at a fractional division (e.g. 880 / 3).
        return Math.Max(1, Math.Floor((width - columns * CardGap) / columns));
    }
}
