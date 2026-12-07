using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AgentCue.App.Interop;
using AgentCue.App.Services;
using AgentCue.App.ViewModels;
using Microsoft.Win32;

namespace AgentCue.App;

public partial class MainWindow : Window
{
    private readonly IslandViewModel _viewModel;
    private bool _allowExit;
    private bool _placed;
    private bool _suppressCollapse;
    private Storyboard? _idleBarStoryboard;

    public MainWindow(IslandViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    public void ToggleIslandVisibility()
    {
        if (IsVisible)
        {
            Hide();
            return;
        }

        Show();
        ApplyChrome();
        CenterOnPrimaryScreen();
        StartIdleBarAnimation();
    }

    public void PrepareForExit()
    {
        _allowExit = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyChrome();
        CenterOnPrimaryScreen();
        StartIdleBarAnimation();
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        ApplyChrome();
        CenterOnPrimaryScreen();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        CenterOnPrimaryScreen();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.VisualState == IslandVisualState.Expanded)
        {
            _viewModel.CollapseToPill();
            e.Handled = true;
        }

        base.OnPreviewKeyDown(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        CollapseIfExpanded();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        CollapseIfExpanded();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowExit)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        StopIdleBarAnimation();
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        base.OnClosing(e);
    }

    private void OnPillClicked(object sender, MouseButtonEventArgs e)
    {
        _viewModel.ToggleExpand();
        e.Handled = true;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IslandViewModel.VisualState))
        {
            return;
        }

        ApplyChrome();
        if (_viewModel.VisualState != IslandVisualState.Expanded)
        {
            return;
        }

        _suppressCollapse = true;
        Activate();
        Focus();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => _suppressCollapse = false));
    }

    private void CollapseIfExpanded()
    {
        if (_suppressCollapse || _viewModel.VisualState != IslandVisualState.Expanded)
        {
            return;
        }

        _viewModel.CollapseToPill();
    }

    private void ApplyChrome()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        WindowStyleHelper.ApplyToolWindowStyle(hwnd);
        switch (_viewModel.VisualState)
        {
            case IslandVisualState.Idle:
                WindowStyleHelper.SetClickThrough(hwnd, true);
                WindowStyleHelper.SetNoActivate(hwnd, true);
                break;
            case IslandVisualState.Pill:
                WindowStyleHelper.SetClickThrough(hwnd, false);
                WindowStyleHelper.SetNoActivate(hwnd, true);
                break;
            default:
                WindowStyleHelper.SetClickThrough(hwnd, false);
                WindowStyleHelper.SetNoActivate(hwnd, false);
                break;
        }

        Topmost = true;
    }

    /// <summary>
    /// 启动静息态悬浮条的动画：
    /// <list type="number">
    ///   <item><b>流动</b>：光带从容器左外侧平移到右外侧，循环，让"窄亮带扫过"整条。</item>
    ///   <item><b>呼吸</b>：整条透明度在 0.55 ↔ 1.0 之间以 <see cref="SineEase"/> 往复。
    ///         正弦曲线才有"吸气-呼气"的自然感，线性插值会显得机械。</item>
    /// </list>
    /// 参数全部来自 <see cref="IdleBarAnimationSpec"/>，由单元测试守护，避免被悄悄改坏。
    /// </summary>
    private void StartIdleBarAnimation()
    {
        if (_idleBarStoryboard is not null)
        {
            return;
        }

        var sheen = new DoubleAnimation
        {
            From = IdleBarAnimationSpec.SheenStartX,
            To = IdleBarAnimationSpec.SheenEndX,
            Duration = TimeSpan.FromSeconds(IdleBarAnimationSpec.SheenDurationSeconds),
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = null
        };
        Storyboard.SetTarget(sheen, IdleBarSheenShift);
        Storyboard.SetTargetProperty(sheen, new PropertyPath(TranslateTransform.XProperty));

        var breathe = new DoubleAnimation
        {
            From = IdleBarAnimationSpec.BreathMinOpacity,
            To = IdleBarAnimationSpec.BreathMaxOpacity,
            Duration = TimeSpan.FromSeconds(IdleBarAnimationSpec.BreathDurationSeconds),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(breathe, IdleBarHost);
        Storyboard.SetTargetProperty(breathe, new PropertyPath(OpacityProperty));

        var storyboard = new Storyboard();
        storyboard.Children.Add(sheen);
        storyboard.Children.Add(breathe);

        _idleBarStoryboard = storyboard;
        storyboard.Begin(this, isControllable: true);
    }

    /// <summary>窗口隐藏 / 退出时暂停动画，避免不可见时仍占用合成线程。</summary>
    private void StopIdleBarAnimation()
    {
        _idleBarStoryboard?.Stop(this);
        _idleBarStoryboard = null;
    }

    private void CenterOnPrimaryScreen()
    {
        var width = ActualWidth;
        if (double.IsNaN(width) || width <= 1)
        {
            return;
        }

        Left = (SystemParameters.PrimaryScreenWidth - width) / 2d;
        Top = 6;
        if (_placed)
        {
            return;
        }

        _placed = true;
        Opacity = 1;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(CenterOnPrimaryScreen);
    }
}
