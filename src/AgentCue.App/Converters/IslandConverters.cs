using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using AgentCue.App.ViewModels;

namespace AgentCue.App.Converters;

public sealed class ChannelBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return ChannelBrush(value as string);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }

    public static SolidColorBrush ChannelBrush(string? sourceId)
    {
        var color = (sourceId ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "cursor" => Color.FromRgb(0x3D, 0xDC, 0xFF),
            "cli" => Color.FromRgb(0x7C, 0xFF, 0xB2),
            "web" => Color.FromRgb(0xC9, 0xA6, 0xFF),
            _ => Color.FromRgb(0xD5, 0xDC, 0xE8)
        };
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

public sealed class TimestampConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is DateTimeOffset timestamp
            ? timestamp.ToLocalTime().ToString("MM-dd HH:mm:ss", culture)
            : string.Empty;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class StringVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class TaskStateLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is AgentCue.Core.Models.AgentTaskState state
            ? state switch
            {
                AgentCue.Core.Models.AgentTaskState.Running =>
                    AgentCue.App.Services.LocalizationService.Current.Get("State.Running"),
                AgentCue.Core.Models.AgentTaskState.Completed =>
                    AgentCue.App.Services.LocalizationService.Current.Get("State.Completed"),
                AgentCue.Core.Models.AgentTaskState.Failed =>
                    AgentCue.App.Services.LocalizationService.Current.Get("State.Failed"),
                _ => string.Empty
            }
            : string.Empty;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// 卡片副标题：为空时回落到本地化的默认副标题（"任务已完成" / "Task completed"）。
/// 语言切换后集合会重建，从而让本转换器重新取值。
/// </summary>
public sealed class CardSubtitleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is string text && !string.IsNullOrWhiteSpace(text)
            ? text
            : AgentCue.App.Services.LocalizationService.Current.Get("Island.CardDefaultSubtitle");
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed class StateVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not IslandVisualState state || parameter is not string expected)
        {
            return Visibility.Collapsed;
        }

        return state.ToString().Equals(expected, StringComparison.Ordinal)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
