using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AgentCue.App.Converters;
using AgentCue.App.Interop;
using AgentCue.App.Services;
using AgentCue.App.ViewModels;
using AgentCue.Core.Models;
using Microsoft.Win32;

namespace AgentCue.App;

public partial class MainWindow : Window
{
    private readonly IslandViewModel _viewModel;
    private readonly Action<double?, double?>? _persistPlacement;
    private readonly DispatcherTimer _hoverExpandTimer;
    private readonly DispatcherTimer _hoverCollapseTimer;
    private bool _allowExit;
    private bool _placed;
    private bool _suppressCollapse;
    private bool _pointerInside;
    private bool _userPlaced;
    private bool _armDrag;
    private bool _dragMoved;
    private Point _pressScreenDevice;
    private double _pressLeft;
    private double _pressTop;
    private double? _savedLeft;
    private double? _savedTop;
    private Storyboard? _idleBarStoryboard;
    private Storyboard? _pillStoryboard;
    private Storyboard? _shellBreathStoryboard;
    private string? _pillStoryboardKey;

    public MainWindow(IslandViewModel viewModel, Action<double?, double?>? persistPlacement = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        _viewModel = viewModel;
        _persistPlacement = persistPlacement;
        DataContext = viewModel;
        _hoverExpandTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(IslandPlacement.HoverExpandDelayMilliseconds) };
        _hoverCollapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(IslandPlacement.HoverCollapseDelayMilliseconds) };
        _hoverExpandTimer.Tick += OnHoverExpandTick;
        _hoverCollapseTimer.Tick += OnHoverCollapseTick;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        ApplyPillStatus();
        StartPillAnimation();
    }

    /// <summary>启动时恢复上次拖放的位置。越界坐标会在首次排版时回退到主屏顶部居中。</summary>
    public void RestorePlacement(double? left, double? top)
    {
        if (left is null || top is null)
        {
            return;
        }

        _savedLeft = left;
        _savedTop = top;
        _userPlaced = true;
    }

    /// <summary>清空自定义坐标并立刻回到主屏顶部居中。</summary>
    public void ResetIslandPosition()
    {
        _userPlaced = false;
        _savedLeft = null;
        _savedTop = null;
        _persistPlacement?.Invoke(null, null);
        CenterOnPrimaryScreen();
    }

    public void ToggleIslandVisibility()
    {
        if (IsVisible)
        {
            Hide();
            StopPillAnimation();
            StopShellBreath();
            return;
        }

        Show();
        ApplyChrome();
        PlaceOnScreen();
        StartIdleBarAnimation();
        StartPillAnimation();
        StartShellBreath();
    }

    public void PrepareForExit()
    {
        _allowExit = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyChrome();
        PlaceOnScreen();
        StartIdleBarAnimation();
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        ApplyChrome();
        PlaceOnScreen();
        StartShellBreath();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_dragMoved)
        {
            return;
        }

        if (_userPlaced)
        {
            KeepCustomPlacementOnScreen();
            return;
        }

        CenterOnPrimaryScreen();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.VisualState == IslandVisualState.Expanded)
        {
            _viewModel.CollapseFromHover();
            e.Handled = true;
        }

        base.OnPreviewKeyDown(e);
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        _pointerInside = true;
        _hoverCollapseTimer.Stop();
        if (_viewModel.IsDragging || _viewModel.VisualState == IslandVisualState.Expanded)
        {
            return;
        }

        _hoverExpandTimer.Stop();
        _hoverExpandTimer.Start();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _pointerInside = false;
        _hoverExpandTimer.Stop();
        if (_viewModel.IsDragging)
        {
            return;
        }

        _hoverCollapseTimer.Stop();
        _hoverCollapseTimer.Start();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (_suppressCollapse || _viewModel.IsDragging)
        {
            return;
        }

        _hoverExpandTimer.Stop();
        _viewModel.CollapseFromHover();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowExit)
        {
            e.Cancel = true;
            // 隐藏期间计时器仍会到期，必须和真正退出一样停掉，避免不可见时触发展开。
            _hoverExpandTimer.Stop();
            _hoverCollapseTimer.Stop();
            Hide();
            StopPillAnimation();
            StopShellBreath();
            return;
        }

        StopIdleBarAnimation();
        StopPillAnimation();
        StopShellBreath();
        _hoverExpandTimer.Stop();
        _hoverCollapseTimer.Stop();
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        base.OnClosing(e);
    }

    private void OnHoverExpandTick(object? sender, EventArgs e)
    {
        _hoverExpandTimer.Stop();
        if (!_pointerInside || _viewModel.IsDragging)
        {
            return;
        }

        _viewModel.ExpandFromHover();
    }

    private void OnHoverCollapseTick(object? sender, EventArgs e)
    {
        _hoverCollapseTimer.Stop();
        if (_pointerInside || _viewModel.IsDragging)
        {
            return;
        }

        _viewModel.CollapseFromHover();
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsDragBlocked(e.OriginalSource))
        {
            _armDrag = false;
            return;
        }

        _armDrag = true;
        _dragMoved = false;
        _pressLeft = Left;
        _pressTop = Top;
        _pressScreenDevice = PointToScreen(e.GetPosition(this));
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_armDrag || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var now = PointToScreen(e.GetPosition(this));
        var delta = DeviceDeltaToDip(now.X - _pressScreenDevice.X, now.Y - _pressScreenDevice.Y);
        if (!_dragMoved && !IslandPlacement.ExceedsDragThreshold(delta.X, delta.Y))
        {
            return;
        }

        if (!_dragMoved)
        {
            _dragMoved = true;
            _viewModel.IsDragging = true;
            _hoverExpandTimer.Stop();
            _hoverCollapseTimer.Stop();
            CaptureMouse();
        }

        var width = ActualWidth;
        var height = ActualHeight;
        if (double.IsNaN(width) || width <= 1)
        {
            width = 340;
        }

        if (double.IsNaN(height) || height <= 1)
        {
            height = 34;
        }

        var placed = IslandPlacement.Place(
            _pressLeft + delta.X,
            _pressTop + delta.Y,
            width,
            height,
            ReadVirtualScreen(),
            ReadMonitorTops());
        Left = placed.Left;
        Top = placed.Top;
        e.Handled = true;
    }

    private void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_armDrag)
        {
            return;
        }

        _armDrag = false;
        if (!_dragMoved)
        {
            return;
        }

        _dragMoved = false;
        _viewModel.IsDragging = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        _savedLeft = Left;
        _savedTop = Top;
        _userPlaced = true;
        _persistPlacement?.Invoke(Left, Top);
        e.Handled = true;
        if (!_pointerInside)
        {
            _hoverCollapseTimer.Stop();
            _hoverCollapseTimer.Start();
        }
    }

    private static bool IsDragBlocked(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is System.Windows.Controls.Primitives.ButtonBase
                or System.Windows.Controls.Primitives.ScrollBar
                or System.Windows.Controls.Primitives.TextBoxBase)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private Point DeviceDeltaToDip(double deltaX, double deltaY)
    {
        var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var converted = transform.Transform(new Point(deltaX, deltaY));
        var origin = transform.Transform(new Point(0, 0));
        return new Point(converted.X - origin.X, converted.Y - origin.Y);
    }

    private void OnPillClicked(object sender, MouseButtonEventArgs e)
    {
        _viewModel.ToggleExpand();
        e.Handled = true;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 胶囊状态/忙碌度变化：刷新发光色与动效启停。
        if (e.PropertyName is nameof(IslandViewModel.HasActionRequired)
            or nameof(IslandViewModel.HasRunning)
            or nameof(IslandViewModel.IsPillActive)
            or nameof(IslandViewModel.PillStatusKind)
            or nameof(IslandViewModel.CollapsedVisualState))
        {
            ApplyPillStatus();
            StartPillAnimation();
        }

        if (e.PropertyName == nameof(IslandViewModel.LanguageRevision))
        {
            RefreshCollapsedChrome();
        }

        if (e.PropertyName != nameof(IslandViewModel.VisualState))
        {
            return;
        }

        // 视觉状态切换：胶囊显示/隐藏时同步启停呼吸动效。
        ApplyPillStatus();
        StartPillAnimation();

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

    /// <summary>
    /// 窗口装饰：只设置工具窗口样式与点击穿透/激活策略，不涉及任何材质合成。
    /// </summary>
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
                // 空队列也要能接到悬浮。穿透会把鼠标事件直接送给下面的窗口，胶囊永远展不开。
                WindowStyleHelper.SetClickThrough(hwnd, false);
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
    /// 按当前语义状态设置胶囊状态点的发光色。
    /// <para>
    /// <c>DropShadowEffect</c> 是 Freezable、不在视觉树里，直接对它做数据绑定会静默失效
    /// （WPF 不会报错，但值永远不变）。因此改由代码在状态变化时显式赋值，最稳。
    /// </para>
    /// <para>
    /// 注意：这里刻意<em>不</em>把状态色写进外发光。整条胶囊的发光一旦带状态色，
    /// 340×34 的面积会形成明显彩色光晕（实测边缘泛青），与"克制"的视觉规范冲突。
    /// 外发光保持中性，状态色只出现在左侧 6px 小圆点上。
    /// </para>
    /// </summary>
    private void ApplyPillStatus()
    {
        if (PillChromeGlow is null)
        {
            return;
        }

        // 中性柔影：浅色方案下"发光"没有意义（白底提不亮），
        // 统一用中性黑，只靠 BlurRadius/Opacity 的动画维持呼吸节奏。
        PillChromeGlow.Color = Colors.Black;
    }

    /// <summary>
    /// 启动/停止胶囊三层呼吸。
    /// 只有"确实有任务"（<see cref="IslandViewModel.IsPillActive"/>）时才呼吸，
    /// 空闲态必须克制静默——否则常驻动效会持续消耗合成线程并干扰用户。
    /// </summary>
    private void StartPillAnimation()
    {
        // 三个条件缺一不可：有任务 / 处于胶囊态 / 窗口可见。
        // 展开态与隐藏态下胶囊不可见，继续跑动画只会白占合成线程。
        if (!_viewModel.IsPillActive
            || _viewModel.VisualState != IslandVisualState.Pill
            || !IsVisible)
        {
            StopPillAnimation();
            return;
        }

        var key = PillStoryboardKey(_viewModel.CollapsedVisualState);
        if (key is null)
        {
            StopPillAnimation();
            return;
        }

        if (_pillStoryboard is not null && _pillStoryboardKey == key)
        {
            return;
        }

        StopPillAnimation();
        if (TryFindResource(key) is not Storyboard storyboard)
        {
            return;
        }

        _pillStoryboard = storyboard;
        _pillStoryboardKey = key;
        storyboard.Begin(this, isControllable: true);
    }

    private static string? PillStoryboardKey(string collapsedState)
    {
        return collapsedState switch
        {
            AgentTaskKind.ActionRequired => IslandPillAnimationSpec.ActionRequiredStoryboardKey,
            AgentTaskKind.Running => IslandPillAnimationSpec.RunningStoryboardKey,
            AgentTaskKind.Completed => IslandPillAnimationSpec.CompletedStoryboardKey,
            _ => null
        };
    }

    private void StopPillAnimation()
    {
        _pillStoryboard?.Stop(this);
        _pillStoryboard = null;
        _pillStoryboardKey = null;
    }

    /// <summary>
    /// 启动面板"环境呼吸"：驱动两层带色调的云白底缓慢往复。
    /// <para>
    /// 不用 XAML 里的 <c>ShellBreathe</c> 资源 + <c>TargetName</c>：
    /// 那套写法要求目标与 Storyboard 在同一命名作用域内，而两个呼吸层分别位于
    /// <c>PillHost</c> 与 <c>ExpandedShell</c> 内部，跨作用域时 <c>TargetName</c>
    /// 解析不到目标，动画会静默失效（实测亮度摆幅只有 1.9，等于没动）。
    /// 因此这里用 <see cref="Storyboard.SetTarget"/> 直接绑定元素实例，最稳。
    /// </para>
    /// <para>
    /// 只动 Opacity（GPU 属性），不触碰布局；窗口不可见时立即停止。
    /// </para>
    /// </summary>
    private void StartShellBreath()
    {
        if (!IsVisible || _shellBreathStoryboard is not null)
        {
            return;
        }

        var storyboard = new Storyboard();

        foreach (var target in new FrameworkElement?[] { ShellBreathTint, PillBreathTint })
        {
            if (target is null)
            {
                continue;
            }

            var breath = new DoubleAnimation
            {
                From = 0.10,
                To = 0.55,
                Duration = TimeSpan.FromSeconds(1.8),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };

            Storyboard.SetTarget(breath, target);
            Storyboard.SetTargetProperty(breath, new PropertyPath(OpacityProperty));
            storyboard.Children.Add(breath);
        }

        if (storyboard.Children.Count == 0)
        {
            return;
        }

        _shellBreathStoryboard = storyboard;
        storyboard.Begin(this, isControllable: true);
    }

    private void StopShellBreath()
    {
        _shellBreathStoryboard?.Stop(this);
        _shellBreathStoryboard = null;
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

    private void RefreshCollapsedChrome()
    {
        BindingOperations.GetBindingExpression(PillCaptionText, TextBlock.TextProperty)?.UpdateTarget();
        BindingOperations.GetBindingExpression(PillChannelText, TextBlock.TextProperty)?.UpdateTarget();
        BindingOperations.GetBindingExpression(PillBadgeText, TextBlock.TextProperty)?.UpdateTarget();
        if (PillHost is not null)
        {
            PillHost.ToolTip = _viewModel.PillHint;
        }

        if (IdleBarHost is not null)
        {
            IdleBarHost.ToolTip = _viewModel.IdleHint;
        }

        ApplyPillStatus();
    }

    private void PlaceOnScreen()
    {
        if (_userPlaced)
        {
            KeepCustomPlacementOnScreen();
            return;
        }

        CenterOnPrimaryScreen();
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
        Reveal();
    }

    private void KeepCustomPlacementOnScreen()
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (double.IsNaN(width) || width <= 1)
        {
            return;
        }

        if (double.IsNaN(height) || height <= 1)
        {
            height = 34;
        }

        var monitors = ReadMonitorBounds();
        if (_savedLeft is not double left || _savedTop is not double top
            || !IslandPlacement.OriginOnAnyMonitor(left, top, monitors))
        {
            _userPlaced = false;
            _savedLeft = null;
            _savedTop = null;
            _persistPlacement?.Invoke(null, null);
            CenterOnPrimaryScreen();
            return;
        }

        var placed = IslandPlacement.Clamp(left, top, width, height, ReadVirtualScreen());
        Left = placed.Left;
        Top = placed.Top;
        if (_savedLeft != placed.Left || _savedTop != placed.Top)
        {
            _savedLeft = placed.Left;
            _savedTop = placed.Top;
            _persistPlacement?.Invoke(placed.Left, placed.Top);
        }

        Reveal();
    }

    private void Reveal()
    {
        if (_placed)
        {
            return;
        }

        _placed = true;
        Opacity = 1;
    }

    private IslandPlacement.Bounds ReadVirtualScreen()
    {
        return new IslandPlacement.Bounds(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
    }

    private double[] ReadMonitorTops()
    {
        return ReadMonitorBounds().Select(monitor => monitor.Top).ToArray();
    }

    private IslandPlacement.Bounds[] ReadMonitorBounds()
    {
        try
        {
            var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var list = new List<IslandPlacement.Bounds>();
            foreach (var screen in System.Windows.Forms.Screen.AllScreens)
            {
                var origin = transform.Transform(new System.Windows.Point(screen.Bounds.Left, screen.Bounds.Top));
                var far = transform.Transform(new System.Windows.Point(screen.Bounds.Right, screen.Bounds.Bottom));
                list.Add(new IslandPlacement.Bounds(
                    origin.X,
                    origin.Y,
                    Math.Max(1, far.X - origin.X),
                    Math.Max(1, far.Y - origin.Y)));
            }

            if (list.Count > 0)
            {
                return list.ToArray();
            }
        }
        catch (Exception)
        {
            // 读不到显示器时退回虚拟屏幕，避免启动即崩。
        }

        return [ReadVirtualScreen()];
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_userPlaced)
            {
                KeepCustomPlacementOnScreen();
                return;
            }

            CenterOnPrimaryScreen();
        });
    }
}
