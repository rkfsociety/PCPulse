using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PCPulse.App.Services;

internal static class ThemeTokens
{
    public static readonly IBrush WindowBackground = Brush.Parse("#0D131D");
    public static readonly IBrush SidebarBackground = Brush.Parse("#111A26");
    public static readonly IBrush CardBackground = Brush.Parse("#182231");
    public static readonly IBrush CardAltBackground = Brush.Parse("#121B27");
    public static readonly IBrush BorderBrush = Brush.Parse("#28384A");
    public static readonly IBrush AccentBrush = Brush.Parse("#35B8EA");
    public static readonly IBrush AccentSoftBrush = Brush.Parse("#203B4C");
    public static readonly IBrush SuccessBrush = Brush.Parse("#39D4B3");
    public static readonly IBrush WarningBrush = Brush.Parse("#F3B75B");
    public static readonly IBrush DangerBrush = Brush.Parse("#F36E78");
    public static readonly IBrush TextPrimary = Brush.Parse("#F1F5F9");
    public static readonly IBrush TextMuted = Brush.Parse("#9BAABD");
    public static readonly IBrush TextSubtle = Brush.Parse("#718398");

    public static TextBlock PageTitle(string text) => new()
    {
        Text = text, FontSize = 28, FontWeight = FontWeight.SemiBold,
        Foreground = TextPrimary, TextWrapping = TextWrapping.Wrap
    };

    public static TextBlock SectionTitle(string text) => new()
    {
        Text = text, FontSize = 18, FontWeight = FontWeight.SemiBold,
        Foreground = TextPrimary, TextWrapping = TextWrapping.Wrap
    };

    public static TextBlock Description(string text) => new()
    {
        Text = text, FontSize = 14, Foreground = TextMuted, TextWrapping = TextWrapping.Wrap
    };

    public static Border CreateCard(Control child, Thickness? padding = null) =>
        new()
        {
            Background = CardBackground,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = padding ?? new Thickness(20),
            Child = child
        };

    public static Button CreatePrimaryButton(string text) =>
        new()
        {
            Content = text,
            Background = AccentBrush,
            Foreground = Brush.Parse("#08111B"),
            FontWeight = FontWeight.SemiBold,
            Padding = new Thickness(16, 10),
            MinHeight = 40,
            FontSize = 14,
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Left
        };

    public static Button CreateSecondaryButton(string text) =>
        new()
        {
            Content = text,
            Background = CardAltBackground,
            Foreground = TextPrimary,
            BorderBrush = BorderBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 10),
            MinHeight = 40,
            FontSize = 14,
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Left
        };

    public static Button CreateDangerButton(string text) =>
        new()
        {
            Content = text,
            Background = Brush.Parse("#3B1720"),
            Foreground = DangerBrush,
            BorderBrush = Brush.Parse("#7F1D1D"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 10),
            MinHeight = 40,
            FontSize = 14,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left
        };
}
