using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using AgentCue.App.Interop;
using AgentCue.App.ViewModels;
using Microsoft.Win32;

namespace AgentCue.App;

public partial class MainWindow : Window
{
    private readonly IslandViewModel _viewModel;
    private bool _allowExit;
    private bool _placed;
    private bool _suppressCollapse;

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
