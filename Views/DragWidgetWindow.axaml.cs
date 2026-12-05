using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using ClassIsland.Plugin.DragClassDetector.Host;
using ClassIsland.Plugin.DragClassDetector.Settings;
using ClassIsland.Shared;

namespace ClassIsland.Plugin.DragClassDetector.Views;

/// <summary>
/// 桌面小组件：无边框小窗口，显示课间拖课秒数，支持准确度反馈与排行榜入口。
/// </summary>
/// <remarks>
/// 层级：非置顶（Topmost=false）且显示时压到窗口栈底，不会盖在正常应用窗口上面。
/// 交互：左上角图标拖动窗口；内容区左右滑动翻页。
/// </remarks>
public partial class DragWidgetWindow : Window
{
    private enum Mode
    {
        NoData,
        Ask,
        Correct,
        Thanks,
    }

    private const double SwipeThreshold = 50;
    private static readonly TimeSpan CorrectTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ThanksDuration = TimeSpan.FromSeconds(5);

    private readonly DragMonitorService? _monitor;
    private readonly DispatcherTimer _tickTimer;

    private Mode _mode = Mode.NoData;
    private int _page;
    private double _dragSeconds;
    private DragWidgetState _latestState = DragWidgetState.Empty;

    private bool _dragging;
    private PixelPoint _pressScreen;
    private PixelPoint _windowOrigin;

    private bool _swiping;
    private PixelPoint _swipeStart;
    private bool _swipeHandled;

    private DateTime _lastInteraction = DateTime.Now;
    private DateTime _thanksSince = DateTime.Now;

    private ScaleTransform ThanksTransform => (ScaleTransform)ThanksCheck.RenderTransform!;
    private DateTime _thanksAnimationStart = DateTime.MinValue;
    private bool _thanksAnimating;

    public DragWidgetWindow()
    {
        InitializeComponent();

        _monitor = IAppHost.TryGetService<DragMonitorService>();
        if (_monitor != null)
        {
            _monitor.WidgetStateChanged += OnWidgetStateChanged;
        }

        MoveHandle.PointerPressed += OnMoveHandlePressed;
        MoveHandle.PointerMoved += OnMoveHandleMoved;
        MoveHandle.PointerReleased += OnMoveHandleReleased;

        RootBorder.PointerPressed += OnSwipePressed;
        RootBorder.PointerMoved += OnSwipeMoved;
        RootBorder.PointerReleased += OnSwipeReleased;

        AccurateButton.Click += OnAccurateClick;
        WrongButton.Click += OnWrongClick;
        ConfirmButton.Click += OnConfirmClick;
        RankingButton.Click += OnRankingClick;
        SecondsBox.TextChanged += (_, _) => _lastInteraction = DateTime.Now;

        TransparencyLevelHint = [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Transparent];

        _tickTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _tickTimer.Tick += OnTick;

        ApplyState(_monitor?.WidgetState ?? DragWidgetState.Empty);
        RestorePosition();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        PushToBottom();
        _tickTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _tickTimer.Stop();
        if (_monitor != null) _monitor.WidgetStateChanged -= OnWidgetStateChanged;
        base.OnClosed(e);
    }

    // ---------------------------------------------------------------- 层级

    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndBottom = new(1);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    /// <summary>把窗口压到窗口栈底，避免遮挡正常应用窗口。</summary>
    private void PushToBottom()
    {
        try
        {
            var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            if (handle != IntPtr.Zero)
                SetWindowPos(handle, HwndBottom, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
        catch
        {
            // 平台不支持时忽略，窗口仍是非置顶的普通窗口
        }
    }

    // ---------------------------------------------------------------- 位置

    private void RestorePosition()
    {
        var settings = SettingsStore.Current;
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        var work = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);

        // Width/Height 是 DIP，WorkingArea/Position 是物理像素，高 DPI 下必须换算，否则默认位置和边界会偏
        var scale = screen?.Scaling ?? 1.0;
        var width = (int)Math.Round(Width * scale);
        var height = (int)Math.Round(Height * scale);

        var x = settings.WidgetX >= 0 ? (int)settings.WidgetX : work.Right - width - (int)Math.Round(40 * scale);
        var y = settings.WidgetY >= 0 ? (int)settings.WidgetY : work.Y + (int)Math.Round(120 * scale);

        // 防止窗口跑到屏幕外
        x = Math.Clamp(x, work.X, Math.Max(work.X, work.Right - width));
        y = Math.Clamp(y, work.Y, Math.Max(work.Y, work.Bottom - height));
        Position = new PixelPoint(x, y);
    }

    private void SavePosition()
    {
        var settings = SettingsStore.Current;
        settings.WidgetX = Position.X;
        settings.WidgetY = Position.Y;
        SettingsStore.Save();
    }

    // ------------------------------------------------------------ 拖动窗口

    private void OnMoveHandlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _dragging = true;
        _windowOrigin = Position;
        _pressScreen = this.PointToScreen(e.GetPosition(this));
        e.Pointer.Capture(MoveHandle);
        e.Handled = true;
    }

    private void OnMoveHandleMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragging) return;
        // 先取绝对屏幕坐标，再按按下时的窗口原点偏移，避免跟随误差累积
        var screen = this.PointToScreen(e.GetPosition(this));
        Position = new PixelPoint(
            _windowOrigin.X + (screen.X - _pressScreen.X),
            _windowOrigin.Y + (screen.Y - _pressScreen.Y));
        e.Handled = true;
    }

    private void OnMoveHandleReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
        SavePosition();
        e.Handled = true;
    }

    // ------------------------------------------------------------ 滑动翻页

    private void OnSwipePressed(object? sender, PointerPressedEventArgs e)
    {
        if (_dragging) return;
        _swiping = true;
        _swipeHandled = false;
        _swipeStart = this.PointToScreen(e.GetPosition(this));
    }

    private void OnSwipeMoved(object? sender, PointerEventArgs e)
    {
        if (!_swiping || _swipeHandled) return;
        var dx = this.PointToScreen(e.GetPosition(this)).X - _swipeStart.X;
        if (Math.Abs(dx) < SwipeThreshold) return;

        _swipeHandled = true;
        ShowPage(dx < 0 ? 1 : 0);
    }

    private void OnSwipeReleased(object? sender, PointerReleasedEventArgs e)
    {
        _swiping = false;
        _swipeHandled = false;
    }

    private void ShowPage(int index)
    {
        _page = Math.Clamp(index, 0, 1);
        PageOne.IsVisible = _page == 0;
        RankingButton.IsVisible = _page == 1;
        Dot0.Fill = new SolidColorBrush(_page == 0 ? Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        Dot1.Fill = new SolidColorBrush(_page == 1 ? Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
    }

    // ------------------------------------------------------------ 状态渲染

    private void OnWidgetStateChanged(object? sender, EventArgs e)
    {
        // 检测线程触发：先记下快照，再切回 UI 线程渲染
        _latestState = _monitor?.WidgetState ?? DragWidgetState.Empty;
        Dispatcher.UIThread.Post(() => ApplyState(_latestState));
    }

    private void ApplyState(DragWidgetState state)
    {
        _latestState = state;

        // 感谢界面自行计时；输入界面不被打断（超时回退时走 ApplyStateCore 取最新快照）
        if (_mode is Mode.Thanks or Mode.Correct) return;

        ApplyStateCore(state);
    }

    /// <summary>按快照刷新第一页，不受当前交互模式限制。</summary>
    private void ApplyStateCore(DragWidgetState state)
    {
        _latestState = state;

        if (!state.HasData)
        {
            SetMode(Mode.NoData);
            return;
        }

        _dragSeconds = state.DragSeconds;
        DragText.Text = $"您已拖课 {(int)Math.Round(state.DragSeconds)} 秒";
        SetMode(Mode.Ask);
    }

    private void SetMode(Mode mode)
    {
        _mode = mode;

        NoDataPanel.IsVisible = mode == Mode.NoData;
        AskPanel.IsVisible = mode == Mode.Ask;
        CorrectPanel.IsVisible = mode == Mode.Correct;
        ThanksPanel.IsVisible = mode == Mode.Thanks;

        if (mode == Mode.Correct)
        {
            SecondsBox.Text = ((int)Math.Round(_dragSeconds)).ToString();
            _lastInteraction = DateTime.Now;
            Dispatcher.UIThread.Post(() =>
            {
                SecondsBox.Focus();
                SecondsBox.SelectAll();
            });
        }

        if (mode == Mode.Thanks)
        {
            _thanksSince = DateTime.Now;
            StartThanksAnimation();
        }
    }

    private void StartThanksAnimation()
    {
        ThanksTransform.ScaleX = 0;
        ThanksTransform.ScaleY = 0;
        _thanksAnimationStart = DateTime.Now;
        _thanksAnimating = true;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_thanksAnimating)
        {
            var t = (DateTime.Now - _thanksAnimationStart).TotalMilliseconds / 380.0;
            if (t >= 1)
            {
                ThanksTransform.ScaleX = 1;
                ThanksTransform.ScaleY = 1;
                _thanksAnimating = false;
            }
            else
            {
                // 轻微回弹的缓出曲线
                var eased = 1 - Math.Pow(1 - t, 3);
                var overshoot = 1 + 0.12 * Math.Sin(Math.PI * t);
                var scale = eased * overshoot;
                ThanksTransform.ScaleX = scale;
                ThanksTransform.ScaleY = scale;
            }
        }

        if (_mode == Mode.Thanks && DateTime.Now - _thanksSince > ThanksDuration)
        {
            SetMode(Mode.NoData);
        }

        if (_mode == Mode.Correct && DateTime.Now - _lastInteraction > CorrectTimeout)
        {
            // 45 秒无操作自动返回：回到最新快照，避免停留在过期的秒数上
            ApplyStateCore(_latestState);
        }
    }

    // ---------------------------------------------------------------- 交互

    private void OnAccurateClick(object? sender, RoutedEventArgs e)
    {
        _monitor?.SubmitFeedback(true, null);
        SetMode(Mode.Thanks);
    }

    private void OnWrongClick(object? sender, RoutedEventArgs e)
    {
        SetMode(Mode.Correct);
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        if (!double.TryParse(SecondsBox.Text?.Trim(), out var seconds) || seconds < 0)
        {
            // 输入非法时保持编辑状态，并把焦点放回输入框
            SecondsBox.Focus();
            SecondsBox.SelectAll();
            return;
        }

        _monitor?.SubmitFeedback(false, seconds);
        SetMode(Mode.Thanks);
    }

    private void OnRankingClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var navigation = IAppHost.TryGetService<ClassIsland.Core.Abstractions.Services.IUriNavigationService>();
            navigation?.Navigate(new Uri("classisland://app/settings/classisland.dragclass.ranking"));
        }
        catch
        {
            // 导航失败不影响小组件
        }
    }
}



