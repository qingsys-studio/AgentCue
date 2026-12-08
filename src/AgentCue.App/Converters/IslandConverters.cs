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
/// 卡片左侧强调色指示条。
/// <list type="bullet">
///   <item>completed：高亮度电光青 <c>#00F5D4</c>（发光色 <c>#00C2FF</c>）</item>
///   <item>action-required：高饱和警示琥珀橙 <c>#FF9F1C</c>（核心亮色 <c>#FFD166</c>）</item>
/// </list>
/// 两种状态在暗底上都有足够亮度与色差，余光即可分辨。
/// </summary>
public sealed class CardAccentBrushConverter : IValueConverter
{
    /// <summary>待确认强调色（高饱和警示琥珀橙）。</summary>
    public static readonly Color ActionRequiredColor = Color.FromRgb(0xFF, 0x9F, 0x1C);

    /// <summary>待确认核心亮色（角标文字等高对比前景）。</summary>
    public static readonly Color ActionRequiredCoreColor = Color.FromRgb(0xFF, 0xD1, 0x66);

    /// <summary>完成态主色（高亮度电光青）。</summary>
    public static readonly Color CompletedColor = Color.FromRgb(0x00, 0xF5, 0xD4);

    /// <summary>完成态发光色。</summary>
    public static readonly Color CompletedGlowColor = Color.FromRgb(0x00, 0xC2, 0xFF);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is AgentCue.Core.Models.AgentTaskEvent task)
        {
            return task.IsActionRequired ? ActionRequiredBrush() : CompletedBrush();
        }

        if (value is bool flag)
        {
            // 支持直接绑定 IsActionRequired 布尔值。
            return flag ? ActionRequiredBrush() : CompletedBrush();
        }

        return CompletedBrush();
    }

    /// <summary>共享一份已冻结的琥珀色画刷（跨卡片复用，避免每次绑定都新建）。</summary>
    public static SolidColorBrush ActionRequiredBrush()
    {
        return SharedActionRequiredBrush ??= CreateFrozen(ActionRequiredColor);
    }

    /// <summary>共享一份已冻结的电光青画刷。</summary>
    public static SolidColorBrush CompletedBrush()
    {
        return SharedCompletedBrush ??= CreateFrozen(CompletedColor);
    }

    private static SolidColorBrush CreateFrozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush? SharedActionRequiredBrush;

    private static SolidColorBrush? SharedCompletedBrush;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

/// <summary>
/// 收起态胶囊的状态配色解析：值可以是 <c>action-required</c> / <c>completed</c> 字符串，
/// 也可以是 <c>bool</c>（<c>true</c> = 待确认）。<c>ConverterParameter</c> 选择通道：
/// <list type="bullet">
///   <item><c>main</c>：主色画刷（边框、状态点）</item>
///   <item><c>glow</c>：发光画刷（外框光晕、扩散环）</item>
///   <item><c>core</c>：核心亮色画刷（高对比前景文字）</item>
///   <item><c>color</c>：主色 <see cref="Color"/>（供 DropShadowEffect.Color 使用）</item>
/// </list>
/// </summary>
public sealed class StatusBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var actionRequired = value switch
        {
            bool flag => flag,
            string text => string.Equals(
                text,
                AgentCue.Core.Models.AgentTaskKind.ActionRequired,
                StringComparison.OrdinalIgnoreCase),
            _ => false
        };

        var channel = parameter as string ?? "main";
        return channel.ToLowerInvariant() switch
        {
            "glow" => Frozen(actionRequired
                ? CardAccentBrushConverter.ActionRequiredCoreColor
                : CardAccentBrushConverter.CompletedGlowColor),
            "core" => Frozen(actionRequired
                ? CardAccentBrushConverter.ActionRequiredCoreColor
                : CardAccentBrushConverter.CompletedColor),
            "color" => actionRequired
                ? CardAccentBrushConverter.ActionRequiredColor
                : CardAccentBrushConverter.CompletedColor,
            _ => actionRequired
                ? CardAccentBrushConverter.ActionRequiredBrush()
                : CardAccentBrushConverter.CompletedBrush()
        };
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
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
