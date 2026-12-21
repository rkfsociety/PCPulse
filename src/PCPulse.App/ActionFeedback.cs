using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PulseFeedback;

internal static class ActionFeedback
{
    // The caller owns the operation and its result message. The button owns its busy state.
    public static void Bind(Button button, string busyText, Func<Task> action, TextBlock? status = null)
    {
        ApplyInteraction(button);
        bool running = false;
        button.Click += async (_, _) =>
        {
            if (running || !button.IsEnabled) return;
            running = true;
            var content = button.Content;
            button.Content = busyText;
            button.IsEnabled = false;
            if (status is not null) status.Text = busyText;
            try
            {
                await action();
                if (status?.Text == busyText)
                    status.Text = busyText.StartsWith("Проверяю", StringComparison.Ordinal)
                        ? $"Проверка завершена в {DateTime.Now:dd.MM.yyyy HH:mm:ss}."
                        : $"Действие завершено в {DateTime.Now:HH:mm:ss}.";
            }
            catch (OperationCanceledException) { if (status is not null) status.Text = "Операция отменена."; }
            catch (Exception ex) { if (status is not null) status.Text = $"Ошибка: {ex.Message}"; }
            finally
            {
                button.Content = content;
                button.IsEnabled = true;
                running = false;
            }
        };
    }

    public static void ApplyInteraction(Button button)
    {
        var background = button.Background;
        var border = button.BorderBrush;
        var foreground = button.Foreground;
        var thickness = button.BorderThickness;
        var hover = Brush.Parse("#29445B");
        var pressed = Brush.Parse("#16324A");
        var accent = Brush.Parse("#38BDF8");
        void Update()
        {
            button.Background = button.IsPressed ? pressed : button.IsPointerOver ? hover : background;
            button.Foreground = button.IsPressed || button.IsPointerOver ? Brush.Parse("#F1F5F9") : foreground;
            button.BorderBrush = button.IsFocused ? accent : border;
            button.BorderThickness = button.IsFocused ? new Thickness(1) : thickness;
            button.Opacity = button.IsEnabled ? 1 : 0.55;
        }
        button.PropertyChanged += (_, e) =>
        {
            if (e.Property == Button.IsPressedProperty || e.Property == Avalonia.Input.InputElement.IsPointerOverProperty ||
                e.Property == Avalonia.Input.InputElement.IsFocusedProperty || e.Property == Avalonia.Input.InputElement.IsEnabledProperty)
                Update();
        };
    }
}
