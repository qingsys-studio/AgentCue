using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using AgentCue.App.Services;
using AgentCue.App.ViewModels;
using AgentCue.Core.Models;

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
    private readonly LocalizationService _l10n;

    /// <summary>XAML 使用的默认构造：取进程内共享的本地化服务。</summary>
    public TaskStateLabelConverter()
        : this(null)
    {
    }

    /// <summary>测试注入用：显式指定本地化服务，避免触碰真实配置目录。</summary>
    public TaskStateLabelConverter(LocalizationService? localization)
    {
        _l10n = localization ?? LocalizationService.Current;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // 待确认优先：一张"等你点批准"的卡片不该显示成"完成"。
        if (value is AgentTaskEvent task)
        {
            return task.IsActionRequired
                ? _l10n.Get("State.ActionRequired")
                : LabelFor(task.State);
        }

        return value is AgentTaskState state ? LabelFor(state) : string.Empty;
    }

    private string LabelFor(AgentTaskState state)
    {
        return state switch
        {
            AgentTaskState.Running => _l10n.Get("State.Running"),
            AgentTaskState.Completed => _l10n.Get("State.Completed"),
            AgentTaskState.Failed => _l10n.Get("State.Failed"),
            _ => string.Empty
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>布尔 → 可见性：<c>true</c> 显示，<c>false</c> 折叠。</summary>
public sealed class BoolVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is true ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// 卡片副标题：为空时回落到本地化的默认副标题。
/// 默认文案按事件语义分流：完成类为"任务已完成"，等待确认为"等待你的确认"，
/// 避免一张"等你点批准"的卡片却写着"任务已完成"。
/// <para>
/// 既接受整条 <see cref="AgentCue.Core.Models.AgentTaskEvent"/>（可读取 <c>Kind</c>），
/// 也接受纯字符串（无法判断语义时按完成类处理）。
/// </para>
/// 语言切换后集合会重建，从而让本转换器重新取值。
/// </summary>
public sealed class CardSubtitleConverter : IValueConverter
{
    private readonly LocalizationService _l10n;

    /// <summary>XAML 使用的默认构造：取进程内共享的本地化服务。</summary>
    public CardSubtitleConverter()
        : this(null)
    {
    }

    /// <summary>测试注入用：显式指定本地化服务，避免触碰真实配置目录。</summary>
    public CardSubtitleConverter(LocalizationService? localization)
    {
        _l10n = localization ?? LocalizationService.Current;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is AgentTaskEvent task)
        {
            if (!string.IsNullOrWhiteSpace(task.Subtitle))
            {
                return task.Subtitle!;
            }

            return _l10n.Get(task.IsActionRequired
                ? "Island.CardActionRequiredSubtitle"
                : "Island.CardDefaultSubtitle");
        }

        return value is string text && !string.IsNullOrWhiteSpace(text)
            ? text
            : _l10n.Get("Island.CardDefaultSubtitle");
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// 卡片左侧强调色指示条：等待用户确认的卡片用琥珀色，其余沿用
/// <see cref="ChannelBrushConverter"/> 的来源配色，让"已完成"与"等你做选择"在余光里就能分辨。
/// </summary>
public sealed class CardAccentBrushConverter : IValueConverter
{
    /// <summary>待确认强调色（琥珀 / 橙）。</summary>
    public static readonly Color ActionRequiredColor = Color.FromRgb(0xFF, 0xB4, 0x54);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is AgentCue.Core.Models.AgentTaskEvent task)
        {
            return task.IsActionRequired
                ? ActionRequiredBrush()
                : ChannelBrushConverter.ChannelBrush(task.SourceId);
        }

        return ChannelBrushConverter.ChannelBrush(value as string);
    }

    /// <summary>共享一份已冻结的琥珀色画刷（跨卡片复用，避免每次绑定都新建）。</summary>
    public static SolidColorBrush ActionRequiredBrush()
    {
        return SharedActionRequiredBrush ??= CreateFrozen(ActionRequiredColor);
    }

    private static SolidColorBrush CreateFrozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush? SharedActionRequiredBrush;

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
