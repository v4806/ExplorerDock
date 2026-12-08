using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ExplorerDock.Interop;
using ExplorerDock.Models;
using ExplorerDock.Services;

namespace ExplorerDock;

/// <summary>悬浮栏本体：一行按钮，每个按钮是一个打开着的文件夹窗口。</summary>
public partial class DockWindow : Window
{
    private readonly StackPanel _itemsHost;
    private readonly ScrollViewer _scroller;
    private readonly Border _grip;

    /// <summary>把手上的点阵图标（把手已去掉，这里只保留创建逻辑）。</summary>
    private TextBlock? _gripDots;
    private Border? _scrollLeft;
    private Border? _scrollRight;
    private Border? _scrollUp;
    private Border? _scrollDown;
    private readonly Dictionary<(IntPtr Handle, int TabIndex), ItemVisual> _items = new();

    /// <summary>
    /// 悬浮栏的行：每个程序独占一行（行内横向排该程序的窗口按钮）。
    /// 资源管理器固定第一行（它天然排在快照最前面），其余按程序首次出现顺序。
    /// </summary>
    private readonly Dictionary<string, StackPanel> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _rowOrder = new();
    private bool _menuOpen;
    private bool _autoCenter;
    private IntPtr _ourHandle;
    private IntPtr _activeWindow;
    private PlacementMode _tooltipPlacement = PlacementMode.Bottom;
    private ShadowWindow? _shadow;
    private ExplorerSnapshot? _lastSnapshot;
    private readonly DispatcherTimer _topmostTimer;
    private bool _dragging;
    private Point _pressPoint;

    /// <summary>按下鼠标时的光标屏幕坐标（拖动诊断用）。</summary>
    private (double X, double Y) _pressScreen;

    /// <summary>拖动过程中的窗口坐标轨迹（最多 8 条，拖动诊断用）。</summary>
    private readonly List<string> _dragTrace = new();

    /// <summary>本次按下之后收到过多少个移动事件（拖动诊断用）。</summary>
    private int _pressMoves;

    /// <summary>
    /// 这一次按下已经升级成"拖动悬浮栏"了。
    ///
    /// 拖动挂在窗口级（按住任意位置都能拖），按钮自己看不出来 —— 不记这一笔的话，
    /// 在按钮上按住拖完整条悬浮栏、松手时按钮还会收到一次点击，
    /// 于是窗口莫名其妙被切换或最小化。松手时按钮靠它跳过点击。
    /// </summary>
    private bool _draggedSincePress;

    /// <summary>按下次数的序号（拖动诊断用）。</summary>
    private static int _pressSeq;

    /// <summary>原生 WM_MOUSEMOVE 收到的条数（拖动诊断用）。</summary>
    private int _nativeMoves;

    // ---------- 贴边自动隐藏 ----------

    /// <summary>当前靠在哪条屏幕边上（None = 没贴边）。</summary>
    private DockEdge _edgeSide = DockEdge.None;

    /// <summary>当前是不是"已滑出屏幕外"的收纳状态。</summary>
    private bool _edgeHidden;

    /// <summary>滑出/滑回动画是否正在进行。</summary>
    private bool _edgeAnimating;

    private double _edgeFromLeft;
    private double _edgeFromTop;
    private double _edgeToLeft;
    private double _edgeToTop;
    private DateTime _edgeAnimStart;

    /// <summary>这次动画是"收藏"（往屏外去）还是"呼出"（往屏内回），缓动曲线不同。</summary>
    private bool _edgeAnimHiding;

    /// <summary>未收纳时悬浮栏所在的屏幕内位置（呼出动画要回到这里）。</summary>
    private double _edgeDockLeft;
    private double _edgeDockTop;

    /// <summary>
    /// 贴边逻辑自己改坐标期间不做判定。
    ///
    /// 必须要有：呼出动画落定的最后一下也是"位置变化"，若不屏蔽，
    /// 判定会看到"又在贴边位置"而立刻把它收回去，形成收-放死循环。
    /// </summary>
    private bool _edgeSelfMove;

    /// <summary>动画时长。逐帧插值，阴影层每一帧都跟着重算，不会留残影。</summary>
    private const double EdgeAnimMs = 150;

    /// <summary>
    /// 鼠标探测：光标是不是挪到贴边那条屏幕边上了。
    ///
    /// 30ms 一轮（≈33Hz）：原来是 120ms，鼠标扫到边缘要等小半秒才反应，用户觉得"不跟手"。
    /// 一轮就是一次 GetCursorPos + 一次坐标换算，开销可以忽略。
    /// </summary>
    private readonly DispatcherTimer _edgeProbe = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(30),
    };

    /// <summary>光标离开悬浮栏的时刻，用来算"过一会儿自动收回"。</summary>
    private DateTime _edgeLeaveAt = DateTime.MinValue;

    /// <summary>
    /// 尺寸变化**之前**的窗口矩形（逻辑坐标），只在贴边自动隐藏里当"容忍区"用。
    ///
    /// 为什么需要：中键/右键关掉一个按钮后悬浮栏会变窄（贴右边/下边时 ReanchorEdgeDock 还会整体挪位），
    /// 于是光标"落到收缩后的窗口之外"了 —— 只按当前矩形判定的话，用户明明没动鼠标也会被当成
    /// "已经离开"而立刻收回。保留变化前的矩形：光标还在旧矩形里就不算离开，
    /// 真移出新旧矩形的并集才恢复正常的离去计时。
    /// </summary>
    private (double Left, double Top, double Width, double Height)? _edgeStaleRect;

    /// <summary>最近一次尺寸变化的时刻：刚变化完的那一小段时间里先别判定"鼠标离开"。</summary>
    private DateTime _edgeLayoutChangedAt = DateTime.MinValue;

    /// <summary>滑出之后光标离开多久自动收回（可在「贴边隐藏设置」里调）。</summary>
    private static double EdgeRetractMs => Math.Clamp(App.Settings.EdgeRetractDelayMs, 0, 10000);
    private IntPtr _lastActiveFolder;
    private double _scale = 1.0;
    private FontFamily _fontFamily = new("Microsoft YaHei UI");

    /// <summary>当前主题：字体、字号、圆角、色值都从这一份里取。</summary>
    private ThemePalette _palette = ThemePalette.Resolve();
    private bool _lastSystemLight;

    /// <summary>
    /// "跟随系统"要真的跟：定时比对系统浅色/深色偏好，变了就整体换色。
    /// （之前只在启动时读一次，所以系统切换后毫无反应。）
    /// </summary>
    private void FollowSystemTheme()
    {
        if (App.Settings.Theme != DockTheme.Auto) return;

        bool light = Settings.IsSystemLightTheme();
        if (light == _lastSystemLight) return;

        _lastSystemLight = light;
        Host.PreviewTheme();
    }

    private Brush _backgroundBrush = Brushes.Transparent;
    private Brush _borderBrush = Brushes.Transparent;
    private Brush _textBrush = Brushes.White;
    private Brush _hoverBrush = Brushes.Transparent;
    private Brush _activeBrush = Brushes.Transparent;
    private Brush _activeBorderBrush = Brushes.Transparent;
    private Brush _chipBrush = Brushes.Transparent;
    private Brush _mutedBrush = Brushes.Gray;
    private Brush _onActiveTextBrush = Brushes.White;
    private Brush _onHoverTextBrush = Brushes.White;

    private static App Host => (App)Application.Current;

    public DockWindow()
    {
        InitializeComponent();

        MaxWidth = Math.Max(360, SystemParameters.WorkArea.Width * Math.Clamp(App.Settings.MaxWidthRatio, 0.3, 1.0));
        Opacity = Math.Clamp(App.Settings.Opacity, 0.4, 1.0);

        ApplyTheme();

        _itemsHost = new StackPanel
        {
            // 每个程序一行：行是横向的按钮条，行与行纵向堆叠
            Orientation = Orientation.Vertical,
        };

        _scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            CanContentScroll = false,
            Focusable = false,
            Content = _itemsHost,
        };

        _grip = CreateGrip();

        // 窗口宽度有上限，窗口多了就会被裁在右边。滚动条是隐藏的（外观干净），
        // 这里补一对左右箭头当可见的滚动入口，内容没溢出时它们自己收起来。
        _scrollLeft = CreateScrollButton("\u2039", -1, vertical: false);
        _scrollRight = CreateScrollButton("\u203A", 1, vertical: false);

        // 接管的程序多了行数会超出高度上限，再补一对上下箭头
        _scrollUp = CreateScrollButton("\u2303", -1, vertical: true);
        _scrollDown = CreateScrollButton("\u2304", 1, vertical: true);

        // 怎么摆（箭头在哪条边）由 ApplyLayoutOrientation 决定
        ApplyLayoutOrientation();

        _scroller.ScrollChanged += (_, _) => UpdateScrollButtons();
        _itemsHost.SizeChanged += (_, _) => QueueScrollButtonUpdate();

        PreviewMouseWheel += (_, e) =>
        {
            // 行多到装不下时优先纵向滚动；否则保持原来的横向滚动。
            // 一格滚轮 = 3 个按钮/3 行的尺寸。直接拿 e.Delta 当像素量的话一次只挪几十像素，
            // 窗口一多就感觉"滚不动"。
            if (_scroller.ScrollableHeight > 1)
            {
                ScrollByVertical(-Math.Sign(e.Delta) * StepHeight() * 3);
            }
            else
            {
                ScrollBy(-Math.Sign(e.Delta) * StepWidth() * 3);
            }

            e.Handled = true;
        };

        Loaded += OnLoaded;

        // 拖动悬停的延迟呼出（见 _dragHoverTimer 的注释）
        _dragHoverTimer.Tick += (_, _) => OnDragHoverTimerTick();

        // 贴边隐藏后靠光标位置把它召回来
        _edgeProbe.Tick += (_, _) => OnEdgeProbeTick();

        // 接收系统拖放：拖着文件悬停在某个按钮上时，把对应的文件夹窗口呼到前台
        // （和 Windows 任务栏一个行为）。松手不会替用户搬文件 ——
        // 接着把文件拖到刚呼出来的那个窗口里就行。
        AllowDrop = true;
        DragOver += OnDockDragOver;
        DragLeave += (_, _) => ResetDragHover();
        Drop += (_, e) =>
        {
            e.Handled = true;

            // 落在按钮上 = 把拖来的内容粘到那个窗口（多标签窗口还会先切到对应标签页）；
            // 落在把手/空白/箭头上没有目标，什么都不做 —— 悬停呼出那个行为照旧
            if (NativeMethods.GetCursorPos(out var point) &&
                TryGetItemAt(point.X, point.Y, out var handle, out var tabIndex) &&
                Host.WriteDroppedDataToClipboard(e.Data))
            {
                WindowPaste.Deliver(Host, handle, tabIndex);
            }

            ResetDragHover();
        };

        LocationChanged += (_, _) =>
        {
            // 拖动过程中就把窗口限制在屏幕内，免得被拖出屏幕或贴死在边缘
            if (_dragging)
            {
                ClampToScreen();
                TraceDragPosition();
            }
            UpdateShadowBounds();

            // 贴边判定只在"用户正在拖"时才由位置变化驱动。
            //
            // 为什么不能无条件判：程序自己也会改位置 —— ReanchorEdgeDock 保持贴边、居中、
            // 收纳动画都会；而 LocationChanged 是**异步**到达的（走 WM_MOVE 消息），
            // 设置 Left 时那圈 _edgeSelfMove 保护早就失效了。于是
            // "中键关掉一个窗口 → 尺寸变了 → 自己左移一下保持贴边"会被当成
            // "用户把窗口拖到了屏幕边上"，直接收纳 —— 而光标明明还在栏上。
            // （拖动结束时的判定由 FinishDrag 显式调用，不受这里影响。）
            if (_dragging) UpdateEdgeState();
        };

        // 整条悬浮栏任意位置按住都能拖：先记下按下的位置，
        // 只有鼠标移动超过阈值时才升级成拖动 —— 直接调 DragMove() 会捕获鼠标，
        // 按钮的"松开"就收不到、点击会失效。
        PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (_interactionLocked) return;

            _pressPoint = e.GetPosition(this);
            _pressMoves = 0;
            _dragTrace.Clear();
            _draggedSincePress = false;

            if (NativeMethods.GetCursorPos(out var pressScreen))
            {
                _pressScreen = (pressScreen.X, pressScreen.Y);
            }

            // 这里**不再主动抢前台**。
            //
            // 旧代码在按下时 ForceForeground，是为了让系统拖动循环（DragMove）有个激活窗口可用；
            // 现在拖动改由 ManualDrag 自己跟鼠标，不需要前台，而"点击就激活"恰恰是压住鼠标消息、
            // 让第一次快速拖动变成残影的元凶（DockWndProc 里已用 MA_NOACTIVATE 挡掉系统那次激活）。
            var ours = EnsureOurHandle();

            // 自己捕获鼠标。
            //
            // 第一次点击时，系统要先把前台交给悬浮栏，这一段会**阻塞消息派发**：
            // 等我们处理到"按下"这条消息时，用户快速拖动已经让光标飞出悬浮栏几百像素，
            // 鼠标不在窗口上，系统就不再投递移动消息 —— 拖动永远触发不了（日志实测：
            // 按下点换算出的光标与 GetCursorPos 读到的最多差 744px）。
            // 自己捕获一次就不看激活脸色：鼠标跑到屏幕哪儿，移动事件都还送到这儿。
            // 用 SubTree 而不是 Element —— 按钮这类子元素照旧能收到点击。
            try
            {
                Mouse.Capture(this, CaptureMode.SubTree);
            }
            catch
            {
                // 捕获失败也能用，只是第一次快速拖动仍有可能丢事件
            }

            _nativeMoves = 0;

            DiagDrag($"#{Interlocked.Increment(ref _pressSeq)} press " +
                $"at=({_pressPoint.X:0},{_pressPoint.Y:0}) screen=({_pressScreen.X:0},{_pressScreen.Y:0}) " +
                $"fgIsOurs={NativeMethods.GetForegroundWindow() == ours} win=({Left:0},{Top:0}) " +
                $"captured={Mouse.Captured == this}");
        };

        // 松手放开捕获（真的拖动时由 ManualDrag 自己收尾）
        PreviewMouseLeftButtonUp += (_, _) =>
        {
            if (Mouse.Captured == this) Mouse.Capture(null);
        };

        PreviewMouseMove += (_, e) =>
        {
            if (_interactionLocked) return;
            if (e.LeftButton != MouseButtonState.Pressed) return;
            if (_dragging) return;

            _pressMoves++;

            var current = e.GetPosition(this);
            if (Math.Abs(current.X - _pressPoint.X) < 4 && Math.Abs(current.Y - _pressPoint.Y) < 4) return;

            bool allowHorizontal = CanDragHorizontal();
            bool allowVertical = CanDragVertical();

            // 锁定位置（且没有"居中替它管一条轴"的情况）：两条轴都不能动 —— 那就什么都别做。
            //
            // 这里绝对不能落到 FinishDrag：它带一次贴边判定，而窗口因为没被拖动、还贴着原来那条边，
            // 判定一成立就当场把悬浮栏收走 —— 用户只是按住在它身上动了一下鼠标，栏就"自己藏了"。
            if (!allowHorizontal && !allowVertical) return;

            _dragging = true;
            _draggedSincePress = true;

            int dragSeq = Interlocked.Increment(ref _dragSeq);
            var ours = EnsureOurHandle();
            double dragFromLeft = Left;
            double dragFromTop = Top;

            // 这里**不再抢前台**。
            //
            // 旧代码在拖动前 ForceForeground，是为了让系统拖动循环（DragMove）有个激活窗口可用；
            // 现在拖动由 ManualDrag 自己用 GetCursorPos 跟鼠标，不看激活状态，
            // 抢前台只会白把用户正在用的窗口顶下去。

            _dragTrace.Clear();

            DiagDrag($"#{dragSeq} start moves={_pressMoves} nativeMoves={_nativeMoves} press=({_pressPoint.X:0},{_pressPoint.Y:0}) cur=({current.X:0},{current.Y:0}) " +
                $"pressScreen=({_pressScreen.X:0},{_pressScreen.Y:0}) " +
                $"fgIsOurs={NativeMethods.GetForegroundWindow() == ours} " +
                $"mode={(allowHorizontal && allowVertical ? "both" : $"h={allowHorizontal} v={allowVertical}")} " +
                $"from=({dragFromLeft:0},{dragFromTop:0})");

            // 一律自己跟鼠标，不再用系统的拖动循环（DragMove）。
            //
            // DragMove 要求窗口已经激活，而"启动后第一次点击"恰恰卡在激活那一段上 ——
            // 那一次拖动会整个无效。ManualDrag 用 GetCursorPos 做增量跟随，不看激活状态，
            // 顺带还能两条轴分别开关。
            ManualDrag(allowHorizontal, allowVertical);

            var cursorNow = NativeMethods.GetCursorPos(out var cp) ? $"({cp.X},{cp.Y})" : "?";

            DiagDrag($"#{dragSeq} dispatched pos=({dragFromLeft:0},{dragFromTop:0}) " +
                $"cursor={cursorNow} trace=[{string.Join(" ", _dragTrace)}]");
        };

        // 拖动别的窗口时 Windows 会临时把被拖窗口提到最前，我们的置顶可能被挤掉；
        // 定时重新钉一遍，被遮住也能自己回来
        _topmostTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _topmostTimer.Tick += (_, _) =>
        {
            // Alt+Tab 面板、剪贴板面板也开着的时候别去抢 Z 序：它们同样是置顶窗口，
            // 悬浮栏硬挤上来会盖住面板的一角
            if (Host.AltTabActive || Host.ClipboardActive || _menuOpen) return;

            EnsureTopmost();
            FollowSystemTheme();
        };

        MouseRightButtonUp += (_, e) =>
        {
            ShowMenu();
            e.Handled = true;
        };
    }

    /// <summary>
    /// 悬浮栏不进 ALT+TAB：加 WS_EX_TOOLWINDOW。
    /// 任务栏按钮本来就已经被 ShowInTaskbar=false 摘掉了，这里再把切换列表里的那一项也去掉。
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;

        long style = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLongPtr(
            handle,
            NativeMethods.GWL_EXSTYLE,
            (style | NativeMethods.WS_EX_TOOLWINDOW) & ~NativeMethods.WS_EX_APPWINDOW);

        // 监听 WM_MOUSEACTIVATE：点悬浮栏时"我点之前你在用哪个窗口"，只有那一刻问得到
        HwndSource.FromHwnd(handle)?.AddHook(DockWndProc);
    }

    /// <summary>点击悬浮栏之前，用户正在用的那个窗口。</summary>
    private IntPtr _foregroundBeforeActivate = IntPtr.Zero;
    private long _foregroundBeforeActivateAt;

    /// <summary>
    /// 为什么非得在 WM_MOUSEACTIVATE 里记：悬浮栏虽然带 WS_EX_TOOLWINDOW，但**照样会被点击激活**，
    /// 等 MouseDown 跑到我们手里时 GetForegroundWindow() 已经是悬浮栏自己了 ——
    /// 于是"点已在前台的窗口应该最小化"永远判不出来（用户报的"左键再点只会再显示一次"）。
    /// WM_MOUSEACTIVATE 是系统把前台交出去之前的最后一刻，这时问到才是用户刚才在看的窗口。
    /// </summary>
    private IntPtr DockWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 诊断：原生层到底收到过多少个鼠标移动消息（用来区分"系统没发"与"WPF 没转成事件"）
        if (msg == 0x0200) _nativeMoves++;

        if (msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            var foreground = NativeMethods.GetForegroundWindow();

            if (foreground != IntPtr.Zero && foreground != hwnd)
            {
                _foregroundBeforeActivate = foreground;
                _foregroundBeforeActivateAt = Environment.TickCount64;
            }

            // 这次点击**不要激活悬浮栏**（MA_NOACTIVATE：不激活、但鼠标消息照常投给我）。
            //
            // 系统把前台交给悬浮栏时会把鼠标消息压住：第一次点击若紧接着快速拖动，
            // 按下事件能滞后几百像素（实测 655px），拖动看起来像残影、甚至完全不触发。
            // 悬浮栏是任务栏式的工具条，本来就不需要前台：
            //   · 左键的"切换/最小化"判定看的是 Z 序，不看自己是不是前台；
            //   · 要切别的窗口时我们本来就用 ForceForeground 显式做。
            // 所以不激活不影响任何功能，只是把那段阻塞省掉。
            handled = true;
            return new IntPtr(NativeMethods.MA_NOACTIVATE);
        }

        return IntPtr.Zero;
    }

    /// <summary>这个窗口是不是"用户点按钮之前正在用的那个"（一秒内的记录才算数）。</summary>
    private bool IsFreshForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _foregroundBeforeActivate != hwnd) return false;
        if (Environment.TickCount64 - _foregroundBeforeActivateAt > 1000) return false;

        // 已经最小化的窗口：用户要的是"切回来"，不是再最小化一次
        return !NativeMethods.IsIconic(hwnd);
    }

    // ---------- 外观 ----------

    private void ApplyTheme()
    {
        // 配色统一从 ThemePalette 取：剪贴板面板 / 菜单用的是同一份，
        // 改主题时不会出现"一边变了一边没变"
        var palette = ThemePalette.Resolve();

        _backgroundBrush = new SolidColorBrush(palette.Background);
        _borderBrush = new SolidColorBrush(palette.Border);
        _textBrush = new SolidColorBrush(palette.Text);
        _hoverBrush = new SolidColorBrush(palette.Hover);
        _activeBrush = new SolidColorBrush(palette.Active);
        _activeBorderBrush = palette.Custom ? Brushes.Transparent : new SolidColorBrush(palette.Border);
        _onActiveTextBrush = new SolidColorBrush(palette.ActiveText);
        _onHoverTextBrush = new SolidColorBrush(palette.HoverText);
        _chipBrush = new SolidColorBrush(palette.Chip);
        _mutedBrush = new SolidColorBrush(palette.Muted);

        RootBorder.BorderThickness = new Thickness(palette.Custom ? palette.CustomBorderThickness : palette.DockBorderThickness);

        // 字号 / 图标 / 间距等比缩放：直接给内容层套一个 LayoutTransform，
        // 边框画在外层 Border 上，所以线宽不会被这个缩放放大。
        _scale = Math.Clamp(App.Settings.Scale, 1.0, 3.0);
        if (RootPanel.LayoutTransform is not ScaleTransform transform ||
            Math.Abs(transform.ScaleX - _scale) > 0.001)
        {
            RootPanel.LayoutTransform = new ScaleTransform(_scale, _scale);
        }

        _palette = palette;
        _fontFamily = palette.Typeface;

        RootBorder.Background = _backgroundBrush;
        RootBorder.BorderBrush = _borderBrush;

        if (_grip is not null && _grip.Child is TextBlock dots) dots.Foreground = _mutedBrush;
        if (_scrollLeft?.Child is TextBlock leftArrow) leftArrow.Foreground = _mutedBrush;
        if (_scrollRight?.Child is TextBlock rightArrow) rightArrow.Foreground = _mutedBrush;
        if (_scrollUp?.Child is TextBlock upArrow) upArrow.Foreground = _mutedBrush;
        if (_scrollDown?.Child is TextBlock downArrow) downArrow.Foreground = _mutedBrush;

        UpdateScrollerMaxWidth();
    }

    /// <summary>把 #AARRGGBB 之类的字符串解析成刷子，解析失败就用兜底色。</summary>
    private static Brush ParseBrush(string? text, Color fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(text) && ColorConverter.ConvertFromString(text) is Color color)
            {
                return new SolidColorBrush(color);
            }
        }
        catch
        {
            // 用户输入了非法颜色，用兜底
        }

        return new SolidColorBrush(fallback);
    }

    /// <summary>主题切换后整体换色：按钮视觉持有刷子引用，所以直接重建一批。</summary>
    public void ApplyThemeAndRebuild()
    {
        ApplyTheme();

        // 按钮现在挂在"行"里，整行一起撤掉，再让 ApplySnapshot 按当前快照重建
        foreach (var key in _rowOrder)
        {
            if (_rows.TryGetValue(key, out var row)) _itemsHost.Children.Remove(row);
        }

        _rows.Clear();
        _rowOrder.Clear();
        _items.Clear();

        if (_shadow is not null)
        {
            var borderColor = (_borderBrush as SolidColorBrush)?.Color ?? Color.FromArgb(0xFF, 0x24, 0x24, 0x24);
            _shadow.SetTone(
                Color.FromArgb((_backgroundBrush as SolidColorBrush)?.Color.A ?? (byte)0xFF, borderColor.R, borderColor.G, borderColor.B),
                RootBorder.CornerRadius.TopLeft,
                App.Settings.ResolveLightTheme());
            _shadow.SetInset(0);
        }

        if (_lastSnapshot is not null) ApplySnapshot(_lastSnapshot);
    }

    protected override void OnClosed(EventArgs e)
    {
        try
        {
            _shadow?.Close();
        }
        catch
        {
            // 忽略
        }

        base.OnClosed(e);
    }

    private static bool IsLightTheme_deprecated() => false;

    /// <summary>
    /// 给滚动区一个明确的最大宽度 —— 这是"窗口一多就滚不动"的正解。
    /// 只靠 Window.MaxWidth 不行：SizeToContent 会把无限约束一路传下来，
    /// ScrollViewer 以为自己有无限空间，ScrollableWidth 恒为 0，
    /// 于是多出来的按钮被窗口直接裁掉、滚轮怎么滚都没反应。
    /// 这里把可用宽度换算成 RootPanel 内部坐标（要除以 LayoutTransform 的倍率），
    /// 再扣掉把手和两个箭头，剩下的才是滚动区该有的上限。
    /// </summary>
    private void UpdateScrollerMaxWidth()
    {
        if (_scroller is null) return;

        double chrome = RootBorder.BorderThickness.Left + RootBorder.BorderThickness.Right
                      + RootBorder.Padding.Left + RootBorder.Padding.Right;

        if (StackMode)
        {
            // 堆叠模式：内容就是一列按钮，滚动区按行宽算就行。
            // 按"窗口最大宽度"算的话右边会空出一大块（用户报的"不显示完整标题时右边很宽"）。
            _scroller.MaxWidth = Math.Max(120, StackMaxWidth);
        }
        else
        {
            double room = (MaxWidth - chrome) / Math.Max(1.0, _scale);
            room -= (_scrollLeft?.Width ?? 0) + (_scrollRight?.Width ?? 0);

            _scroller.MaxWidth = Math.Max(120, room);
        }

        // 高度上限：横幅模式约屏幕一半；堆叠模式给到四分之三（一列能摆下更多窗口才滚动）。
        // SizeToContent=WidthAndHeight 下不显式给 MaxHeight 就没有可滚空间，行一多会被窗口直接裁掉。
        double verticalChrome = RootBorder.BorderThickness.Top + RootBorder.BorderThickness.Bottom
                              + RootBorder.Padding.Top + RootBorder.Padding.Bottom;

        double ratio = StackMode ? 0.75 : 0.5;

        double tall = (SystemParameters.WorkArea.Height * ratio - verticalChrome) / Math.Max(1.0, _scale);

        _scroller.MaxHeight = Math.Max(80, tall);
    }

    /// <summary>溢出时才出现的滚动箭头，配色跟着主题走。vertical = 上下箭头。</summary>
    private Border CreateScrollButton(string glyph, int direction, bool vertical)
    {
        var text = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily(_palette.IconFontFamily),
            FontSize = _palette.IconFontSize,
            Foreground = _mutedBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var border = new Border
        {
            Width = 16,
            CornerRadius = new CornerRadius(7),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = text,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            ToolTip = vertical
                ? (direction < 0 ? "往上翻" : "往下翻")
                : (direction < 0 ? "往前翻" : "往后翻"),
        };

        border.MouseEnter += (_, _) => text.Foreground = _textBrush;
        border.MouseLeave += (_, _) => text.Foreground = _mutedBrush;
        border.MouseLeftButtonUp += (_, e) =>
        {
            if (vertical) ScrollByVertical(direction * StepHeight() * 3);
            else ScrollBy(direction * StepWidth() * 3);

            e.Handled = true;
        };

        return border;
    }

    private void UpdateScrollButtons()
    {
        if (_scrollLeft is null || _scrollRight is null) return;

        double max = _scroller.ScrollableWidth;
        double offset = _scroller.HorizontalOffset;

        // ScrollableWidth 偶尔比实际布局慢一拍，再用内容宽度兜一次底
        if (max <= 1 && _itemsHost.ActualWidth > _scroller.ActualWidth + 1)
        {
            max = _itemsHost.ActualWidth - _scroller.ActualWidth;
        }

        bool scrollable = max > 1;

        _scrollLeft.Visibility = scrollable && offset > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        _scrollRight.Visibility = scrollable && offset < max - 0.5 ? Visibility.Visible : Visibility.Collapsed;

        if (_scrollUp is null || _scrollDown is null) return;

        double maxVertical = _scroller.ScrollableHeight;
        double offsetVertical = _scroller.VerticalOffset;

        if (maxVertical <= 1 && _itemsHost.ActualHeight > _scroller.ActualHeight + 1)
        {
            maxVertical = _itemsHost.ActualHeight - _scroller.ActualHeight;
        }

        bool scrollableVertical = maxVertical > 1;

        _scrollUp.Visibility = scrollableVertical && offsetVertical > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        _scrollDown.Visibility = scrollableVertical && offsetVertical < maxVertical - 0.5 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ScrollBy(double delta)
    {
        double max = Math.Max(0, _scroller.ScrollableWidth);
        _scroller.ScrollToHorizontalOffset(Math.Clamp(_scroller.HorizontalOffset + delta, 0, max));
        UpdateScrollButtons();
    }

    private void ScrollByVertical(double delta)
    {
        double max = Math.Max(0, _scroller.ScrollableHeight);
        _scroller.ScrollToVerticalOffset(Math.Clamp(_scroller.VerticalOffset + delta, 0, max));
        UpdateScrollButtons();
    }

    /// <summary>一个按钮连左右间距占多宽 —— 横向滚动步长按它的整数倍走，不会停在半个按钮上。</summary>
    private double StepWidth()
    {
        if (_itemsHost.Children.Count > 0 &&
            _itemsHost.Children[0] is Panel row &&
            row.Children.Count > 0 &&
            row.Children[0] is FrameworkElement first &&
            first.ActualWidth > 1)
        {
            return first.ActualWidth + first.Margin.Left + first.Margin.Right;
        }

        return 120;
    }

    /// <summary>一行连上下间距占多高 —— 纵向滚动步长按它的整数倍走。</summary>
    private double StepHeight()
    {
        if (_itemsHost.Children.Count > 0 &&
            _itemsHost.Children[0] is FrameworkElement row &&
            row.ActualHeight > 1)
        {
            return row.ActualHeight + row.Margin.Top + row.Margin.Bottom;
        }

        return 40;
    }

    private Border CreateGrip()
    {
        var dots = new TextBlock
        {
            Text = "\u283F",
            FontFamily = new FontFamily(_palette.IconFontFamily),
            FontSize = _palette.IconFontSize,
            Foreground = _mutedBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,

            // 旋转中心放在自身中心，堆叠模式下转 90° 才不会歪出去
            RenderTransformOrigin = new Point(0.5, 0.5),
        };

        _gripDots = dots;

        var grip = new Border
        {
            Width = 22,
            CornerRadius = new CornerRadius(7),
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeAll,
            Child = dots,
            ToolTip = "拖动移动位置　·　右键打开菜单　·　双击隐藏",
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        grip.MouseLeftButtonDown += (_, e) =>
        {
            if (_interactionLocked) return;

            if (e.ClickCount == 2)
            {
                Host.SetShowDock(false);
                e.Handled = true;
                return;
            }

            _dragging = true;

            try
            {
                DragMove();
            }
            catch
            {
                // 拖动被打断，忽略
            }

            _dragging = false;

            FinishDrag();
        };

        grip.MouseEnter += (_, _) => grip.Background = _hoverBrush;
        grip.MouseLeave += (_, _) => grip.Background = Brushes.Transparent;
        grip.MouseRightButtonUp += (_, e) =>
        {
            ShowMenu();
            e.Handled = true;
        };

        return grip;
    }

    // ---------- 位置 ----------

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Diag($"loaded: saved=({App.Settings.DockLeft},{App.Settings.DockTop}) actual=({ActualWidth}x{ActualHeight})");

        if (App.Settings.DockLeft is double left && App.Settings.DockTop is double top && IsOnScreen(left, top))
        {
            Left = left;
            Top = top;
            _autoCenter = false;
        }
        else
        {
            _autoCenter = true;
            MoveToDefaultPosition();
        }

        EnsureShadow();
        _lastSystemLight = Settings.IsSystemLightTheme();
        _topmostTimer.Start();
        _edgeProbe.Start();

        // 布局完成之前 ScrollableWidth 还是 0，箭头显隐要等这一轮布局走完再算
        QueueScrollButtonUpdate();

        // 等布局算出真实尺寸后再判定位置：位置合格（含"程序自己摆的位置"）就收纳
        Dispatcher.BeginInvoke(new Action(() => RestoreEdgeStateWithRetry(0)), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 恢复收纳状态前先等尺寸出來。
    ///
    /// SizeToContent 的窗口在 Loaded 之后尺寸还可能短暂为 0，这时算"屏内留 N 像素"
    /// 会算出个错位置（甚至留在屏幕里），所以拿不到尺寸就下一轮再试。
    /// </summary>
    private void RestoreEdgeStateWithRetry(int attempt)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            if (attempt < 10)
            {
                Dispatcher.BeginInvoke(new Action(() => RestoreEdgeStateWithRetry(attempt + 1)), DispatcherPriority.Background);
            }

            return;
        }

        RestoreEdgeState();

        // 居中模式：启动时也要对齐一次 —— 只靠 OnRenderSizeChanged 的话，
        // 尺寸没变化（绝大多数启动）就永远不会居中。
        // 放在 RestoreEdgeState 之后：真在收纳状态时 ApplyCentering 会自己让位。
        ApplyCentering();

        UpdateEdgeState();
    }

    /// <summary>
    /// 箭头显隐取决于 ScrollableWidth，而这个值是在布局过程中才算出来的，
    /// 所以统一延后到后台优先级再读，免得拿到上一轮的旧值。
    /// </summary>
    private void QueueScrollButtonUpdate()
    {
        Dispatcher.BeginInvoke(new Action(UpdateScrollButtons), DispatcherPriority.Background);
    }

    /// <summary>阴影由独立窗口绘制：它鼠标穿透，所以阴影区不会吃掉点击。</summary>
    private void EnsureShadow()
    {
        if (_shadow is null)
        {
            _shadow = new ShadowWindow();
            var borderColor = (_borderBrush as SolidColorBrush)?.Color ?? Color.FromArgb(0xFF, 0x24, 0x24, 0x24);
            _shadow.SetTone(
                Color.FromArgb((_backgroundBrush as SolidColorBrush)?.Color.A ?? (byte)0xFF, borderColor.R, borderColor.G, borderColor.B),
                RootBorder.CornerRadius.TopLeft,
                App.Settings.ResolveLightTheme());
            _shadow.SetInset(0);
            _shadow.Show();
        }

        UpdateShadowBounds();
    }

    /// <summary>
    /// 重新排一次层级：阴影窗口必须压在悬浮栏下面。
    /// Show() 之后 z 序可能反转，不排一次就会看到整条变成一块纯色（那是垫底的阴影矩形）。
    /// </summary>
    public void ReorderLayers()
    {
        EnsureShadow();
        UpdateShadowBounds();
        UpdateShadowBounds();
    }

    private void UpdateShadowBounds()
    {
        if (_shadow is null) return;

        if (!IsVisible || ActualWidth <= 0 || ActualHeight <= 0)
        {
            if (_shadow.IsVisible) _shadow.Hide();
            return;
        }

        if (!_shadow.IsVisible) _shadow.Show();

        _shadow.Left = Left - ShadowWindow.ShadowMargin;
        _shadow.Top = Top - ShadowWindow.ShadowMargin;
        _shadow.Width = ActualWidth + (ShadowWindow.ShadowMargin * 2);
        _shadow.Height = ActualHeight + (ShadowWindow.ShadowMargin * 2);

        // 始终把阴影窗口压在悬浮栏下面，免得盖住它
        var dockHandle = EnsureOurHandle();
        var shadowHandle = new WindowInteropHelper(_shadow).Handle;

        if (dockHandle != IntPtr.Zero && shadowHandle != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(
                shadowHandle,
                dockHandle,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
    }

    /// <summary>
    /// 把悬浮栏重新钉回最上层，并保持阴影层压在它下面。
    /// 只在失去置顶或被上方窗口遮住时才动手：光看 WS_EX_TOPMOST 样式不够，
    /// 因为别的置顶窗口（照片、播放器等）会把它挤到 Topmost 组内的后面，
    /// 那时样式还在，但点上去的其实是别人。
    /// </summary>
    private void EnsureTopmost()
    {
        if (!IsVisible) return;

        var dockHandle = EnsureOurHandle();
        if (dockHandle == IntPtr.Zero) return;
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        var shadowHandle = ShadowHandle();

        if ((NativeMethods.GetWindowLongPtr(dockHandle, NativeMethods.GWL_EXSTYLE) &
             NativeMethods.WS_EX_TOPMOST) != 0)
        {
            if (!NativeMethods.GetWindowRect(dockHandle, out var dockBounds)) return;

            bool covered = false;
            for (var above = NativeMethods.GetWindow(dockHandle, NativeMethods.GW_HWNDPREV);
                 above != IntPtr.Zero;
                 above = NativeMethods.GetWindow(above, NativeMethods.GW_HWNDPREV))
            {
                if (above == shadowHandle || !NativeMethods.IsWindowVisible(above) ||
                    NativeMethods.IsIconic(above) || NativeMethods.IsCloaked(above) ||
                    !NativeMethods.GetWindowRect(above, out var bounds)) continue;

                if (bounds.Left < dockBounds.Right && bounds.Right > dockBounds.Left &&
                    bounds.Top < dockBounds.Bottom && bounds.Bottom > dockBounds.Top)
                {
                    covered = true;
                    break;
                }
            }

            if (!covered) return;
        }

        NativeMethods.SetWindowPos(dockHandle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        NativeMethods.SetWindowPos(shadowHandle, dockHandle, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private IntPtr ShadowHandle()
    {
        if (_shadow is null) return IntPtr.Zero;
        return new WindowInteropHelper(_shadow).Handle;
    }

    /// <summary>
    /// 把悬浮栏限制在屏幕范围内：四周都保加强制间距，
    /// 既不能被拖出屏幕被裁掉，也不能贴死在屏幕边缘上。
    /// </summary>
    private void ClampToScreen()
    {
        var (left, top) = ClampPoint(Left, Top);

        if (Math.Abs(left - Left) > 0.1) Left = left;
        if (Math.Abs(top - Top) > 0.1) Top = top;
    }

    /// <summary>
    /// 把任意一个位置夹到屏幕允许范围内（ClampToScreen 的纯函数版）。
    ///
    /// 逐帧拖动时要用它：先把算出来的位置夹好再赋值，窗口就不会出现"被设到屏外、
    /// 又被 ClampToScreen 拉回来"的每帧拉锯 —— 那正是贴着边缘继续拖时界面闪动的原因。
    /// </summary>
    private (double Left, double Top) ClampPoint(double left, double top)
    {
        const double margin = 10;

        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vRight = vLeft + SystemParameters.VirtualScreenWidth;
        double vBottom = vTop + SystemParameters.VirtualScreenHeight;

        double minLeft = vLeft + margin;
        double minTop = vTop + margin;
        double maxLeft = vRight - ActualWidth - margin;
        double maxTop = vBottom - ActualHeight - margin;

        if (maxLeft < minLeft) maxLeft = minLeft;
        if (maxTop < minTop) maxTop = minTop;

        return (Math.Clamp(left, minLeft, maxLeft), Math.Clamp(top, minTop, maxTop));
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        // 记下"变化前"的矩形当容忍区：此刻位置和尺寸都还是旧值（ReanchorEdgeDock 在 base 之后才动位置）。
        // 首次布局时 PreviousSize 是 0，跳过 —— 否则会留下一个无意义的容忍区。
        // 而且要**累积成并集**：关掉一个按钮常常引起连续几次尺寸变化，只留"上一次"的话，
        // 光标会落在更早那一版矩形里，照样被误判成"已经离开"而立刻收回。
        if (info.PreviousSize.Width > 1 && info.PreviousSize.Height > 1)
        {
            NoteStaleRect(Left, Top, info.PreviousSize.Width, info.PreviousSize.Height);
        }

        _edgeLayoutChangedAt = DateTime.UtcNow;

        base.OnRenderSizeChanged(info);

        // 贴边位置的锚定用 info 里的新旧尺寸就能算，不用等布局走完
        //
        // 窗口改尺寸时左上角是锚点 —— 贴左边/上边天然没事，贴右边/底边就不行：
        // 高度一变小，底边跟着往上退，和屏幕底边之间就露出空隙。
        // 用户看到的就是"关掉几个窗口后悬浮栏悬空了，可它还认为自己是贴边的、鼠标一走还会自动隐藏"。
        ReanchorEdgeDock(info);

        UpdateShadowBounds();

        // 其余位置收尾一律延后一轮再做。
        //
        // 关键：这里直接算会读到**上一次的 ActualWidth/ActualHeight**（WPF 要等布局走完才更新），
        // 于是"按新宽度居中"算出来还是旧宽度对应的位置 ——
        // 用户看到的就是"尺寸变了，可它没重新居中"（测下来能差 60 多像素）。
        Dispatcher.BeginInvoke(new Action(ApplySizeDependentPosition), DispatcherPriority.Background);
    }

    /// <summary>
    /// 尺寸变化后的位置收尾。必须在布局走完、ActualWidth/ActualHeight 已经是新值之后调用，
    /// 否则居中会按旧尺寸算（见 OnRenderSizeChanged 的注释）。
    /// </summary>
    private void ApplySizeDependentPosition()
    {
        // ① 用户没手动挪过位置：回到默认位置（水平居中 + 距顶 28）
        if (_autoCenter && !_edgeHidden) MoveToDefaultPosition();

        // ② 居中模式：把该居中的那条轴对齐屏幕中线（放在 ① 之后，否则会被 ① 覆盖）
        if (App.Settings.CenterOnScreen) ApplyCentering();

        // ③ 收纳中：按新尺寸重算屏外位置（屏内留多少像素要跟着变），
        //    这一步放在 ② 之后 —— ② 会把居中的那条轴记进展开位置，重算时正好用上。
        if (!_edgeHidden || _edgeSide == DockEdge.None)
        {
            // 展开状态：贴右边/下边时把窗口摆回"锚点边不动"的位置。
            //
            // 必须放在这里（布局与窗口位置同步都走完之后），而不是在 OnRenderSizeChanged 里
            // 同步改 Left —— 那样会被 WPF 随后的窗口位置同步覆盖掉：宽度一变（比如某个窗口从
            // 长标题变成「（未响应）」），右边缘就从屏幕边缩回来、与屏幕边之间留出一条缝。
            ApplyEdgeDockPosition();
            return;
        }

        ComputeEdgeHiddenPosition(_edgeSide, out var hiddenLeft, out var hiddenTop);

        _edgeSelfMove = true;
        Left = hiddenLeft;
        Top = hiddenTop;
        _edgeSelfMove = false;

        UpdateShadowBounds();
    }

    /// <summary>
    /// 把展开状态的窗口摆回"锚点边不动"的位置（贴右边/下边时，贴住的那条边固定不动）。
    ///
    /// 与 <see cref="ReanchorEdgeDock"/> 的分工：那边只按新旧尺寸修订记账位置（_edgeDock*），
    /// 并做一次尽力而为的同步移动；**真正的落位在这里** —— 布局与窗口位置同步走完之后再设，
    /// 才不会被 WPF 覆盖。位置已经正确时什么都不做。
    /// </summary>
    private void ApplyEdgeDockPosition()
    {
        if (_edgeSide is not (DockEdge.Bottom or DockEdge.Right)) return;
        if (_edgeAnimating || _dragging) return;

        if (Math.Abs(Left - _edgeDockLeft) < 0.5 && Math.Abs(Top - _edgeDockTop) < 0.5) return;

        double beforeLeft = Left;
        double beforeTop = Top;

        _edgeSelfMove = true;
        Left = _edgeDockLeft;
        Top = _edgeDockTop;
        _edgeSelfMove = false;

        UpdateShadowBounds();
        Diag($"dock-apply: ({beforeLeft:0},{beforeTop:0}) -> ({_edgeDockLeft:0},{_edgeDockTop:0})");
    }

    private static bool IsOnScreen(double left, double top)
    {
        return left >= SystemParameters.VirtualScreenLeft - 40
            && top >= SystemParameters.VirtualScreenTop - 40
            && left <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 40
            && top <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 20;
    }

    /// <summary>
    /// 悬浮栏**当前所在那块屏幕**的边界（DIP）—— 居中与默认位置都按它算。
    ///
    /// 为什么不能用 `SystemParameters.VirtualScreen*`：那是**整块虚拟桌面**（多屏时是并集），
    /// 拿它居中会把栏摆到两块屏的正中间 —— 单屏看不出来，双屏立刻露馅。
    /// 贴边判定仍然用虚拟桌面外沿，那是另一回事（两块屏的交界不算屏幕边，是有意为之）。
    /// </summary>
    private (double Left, double Top, double Width, double Height) CurrentScreenBounds()
    {
        try
        {
            if (NativeMethods.TryGetMonitorRect(EnsureOurHandle(), out var rect))
            {
                var dpi = VisualTreeHelper.GetDpi(this);

                double left = rect.Left / dpi.DpiScaleX;
                double top = rect.Top / dpi.DpiScaleY;
                double width = (rect.Right - rect.Left) / dpi.DpiScaleX;
                double height = (rect.Bottom - rect.Top) / dpi.DpiScaleY;

                if (width > 0 && height > 0) return (left, top, width, height);
            }
        }
        catch
        {
            // 拿不到就退回整块虚拟桌面（单屏时两者一样）
        }

        return (SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
    }

    private void MoveToDefaultPosition()
    {
        // 按"所在那块屏"的外沿算，不用 SystemParameters.WorkArea（那只代表任务栏让出来的区域，
        // 任务栏在顶部/左侧时会凭空多出一段"避让距离"），也不用整块虚拟桌面（双屏会摆到中间）。
        var screen = CurrentScreenBounds();

        Left = screen.Left + Math.Max(0, (screen.Width - ActualWidth) / 2);

        // 不贴屏幕最上沿：贴边自动隐藏的判定阈值是 12px，落到 6px 会一启动就被收纳起来。
        // 留 28px —— 还是在上边，但稳稳在阈值之外。
        Top = screen.Top + 28;

        UpdateTooltipPlacement();
    }

    /// <summary>
    /// 居中模式：把"该居中的那条轴"重新对齐屏幕中线。
    /// 横幅模式对齐水平中线（宽度中点），堆叠模式对齐垂直中线（高度中点）；
    /// 另一条轴一动不动 —— 用户把栏放哪儿就留在哪儿，不会突然弹到屏幕正中。
    ///
    /// 三种情况要分清：
    ///   ① 要居中的那条轴正好就是贴边的那条轴 → 让位给贴边（既贴底边又垂直居中做不到）；
    ///   ② 正在收纳（窗口已经滑出屏外）→ 只把"下次展开的位置"记成居中的，不去动屏外的窗口；
    ///   ③ 其余情况 → 直接挪。
    /// </summary>
    public void ApplyCentering()
    {
        if (!App.Settings.CenterOnScreen) return;

        // 同 MoveToDefaultPosition：按"所在那块屏"的外沿算（双屏时不能拿整块虚拟桌面居中）
        var screen = CurrentScreenBounds();

        bool horizontalEdge = _edgeSide is DockEdge.Left or DockEdge.Right;
        bool verticalEdge = _edgeSide is DockEdge.Top or DockEdge.Bottom;
        bool horizontal = !StackMode;   // 横幅管水平，堆叠管垂直

        if (horizontal)
        {
            if (horizontalEdge) return;

            double left = screen.Left + Math.Max(0, (screen.Width - ActualWidth) / 2);

            if (_edgeHidden)
            {
                _edgeDockLeft = left;
                ReapplyEdgeHiddenPosition();   // 收纳位置里非贴边的那条轴取的就是它，得重算一次
                return;
            }

            Left = left;
        }
        else
        {
            if (verticalEdge) return;

            double top = screen.Top + Math.Max(0, (screen.Height - ActualHeight) / 2);

            if (_edgeHidden)
            {
                _edgeDockTop = top;
                ReapplyEdgeHiddenPosition();
                return;
            }

            Top = top;
        }

        UpdateTooltipPlacement();
    }

    /// <summary>
    /// 收纳中：按当前的 _edgeDockLeft/_edgeDockTop 重算一次屏外位置并挪过去。
    ///
    /// 用在"展开位置刚被改掉"的时候（居中把它记成了新值）。收纳位置里那条**非贴边**的轴
    /// 正是取 _edgeDock*，不重算的话，用户看到的就是
    /// "这一次收起来之后没居中，鼠标碰一下让它出来才发现是居中的"。
    /// </summary>
    private void ReapplyEdgeHiddenPosition()
    {
        if (!_edgeHidden || _edgeSide == DockEdge.None) return;

        ComputeEdgeHiddenPosition(_edgeSide, out var left, out var top);

        if (_edgeAnimating)
        {
            // 正在往屏外滑：只改终点，别重新起一段（否则会看到它"顿"一下）
            _edgeToLeft = left;
            _edgeToTop = top;
            return;
        }

        AnimateEdgeTo(left, top, animated: true, hiding: true);
    }

    /// <summary>
    /// 贴边时尺寸变了：按新宽高把"贴边时的位置"重新贴回那条边。
    ///
    /// 只处理贴右/贴下 —— 窗口改尺寸时左上角是锚点，贴左/贴上天然跟着锚点走，
    /// 贴右/贴下则会和屏幕边之间露出空隙（高度变小 → 底边往上退）。
    /// </summary>
    private void ReanchorEdgeDock(SizeChangedInfo info)
    {
        if (_edgeSide is not (DockEdge.Bottom or DockEdge.Right)) return;
        if (info.PreviousSize.Width <= 1 || info.PreviousSize.Height <= 1) return;

        // "贴右边/下边时锚点边不动"就是靠这一支实现的。万一观感上仍是"往右长"，
        // 这一笔能直接说明是这里没生效，还是内容对齐/别处把位置改回去了。
        Diag($"reanchor: side={_edgeSide} size={info.PreviousSize.Width:0}x{info.PreviousSize.Height:0}" +
             $"->{info.NewSize.Width:0}x{info.NewSize.Height:0} dock=({_edgeDockLeft:0},{_edgeDockTop:0}) " +
             $"left={Left:0} hidden={_edgeHidden}");

        if (_edgeSide == DockEdge.Bottom)
        {
            double delta = info.NewSize.Height - info.PreviousSize.Height;
            if (Math.Abs(delta) < 0.01) return;

            _edgeDockTop -= delta;   // 保持底边不动
        }
        else
        {
            double delta = info.NewSize.Width - info.PreviousSize.Width;
            if (Math.Abs(delta) < 0.01) return;

            _edgeDockLeft -= delta;  // 保持右边不动
        }

        // 展开状态下窗口就摆在这个位置，得跟着走；收纳中则只更新"下次展开"的位置
        if (_edgeHidden) return;

        _edgeSelfMove = true;
        Left = _edgeDockLeft;
        Top = _edgeDockTop;
        _edgeSelfMove = false;
    }

    /// <summary>
    /// 这条轴现在还能不能被拖动。
    ///
    /// 居中模式下"被自动居中的那条轴"本来就不听拖动的（一松手/一改尺寸就被拉回中线），
    /// 所以锁定只管另一条轴：横幅锁上下、堆叠锁左右。
    /// 没开居中时，锁定就是整条都不动 —— 与老行为一致。
    /// </summary>
    private bool CanDragHorizontal()
    {
        if (!App.Settings.DockLocked) return true;
        if (!App.Settings.CenterOnScreen) return false;

        return StackMode;   // 堆叠模式锁的是左右
    }

    private bool CanDragVertical()
    {
        if (!App.Settings.DockLocked) return true;
        if (!App.Settings.CenterOnScreen) return false;

        return !StackMode;   // 横幅模式锁的是上下
    }

    // ---------- 贴边自动隐藏 ----------

    /// <summary>贴边判定与收纳所依据的最小间距：与 ClampToScreen 保持一致。</summary>
    private const double EdgeSnapThreshold = 12;

    private bool EdgeHideEnabled => App.Settings.EdgeAutoHide && App.Settings.ShowDock;

    /// <summary>拖动结束的收尾：两处拖动（把手、按钮）都用这一份，顺带做一次贴边判定。</summary>
    private void FinishDrag()
    {
        _dragging = false;
        _autoCenter = false;

        ClampToScreen();
        SavePosition();
        UpdateEdgeState();

        // 居中模式：松手后把该居中的那条轴弹回屏幕中线。
        // 拖动过程不拦（手感要自然），但"居中"是条一直成立的规则 ——
        // 不是只有改尺寸那一下才生效。
        if (App.Settings.CenterOnScreen) ApplyCentering();

        DiagDrag($"finish pos=({Left:0},{Top:0}) hidden={_edgeHidden} side={_edgeSide}");
    }

    /// <summary>
    /// 单轴拖动：只让允许的那条轴跟着鼠标走。
    ///
    /// DragMove() 是系统级的窗口拖动循环，两轴一起动、也拦不住其中一条，
    /// 所以"锁定了一条轴"或"另一条轴归居中管"时只能自己实现。
    /// 收尾（ClampToScreen / 保存位置 / 贴边判定）统一交给 FinishDrag。
    /// </summary>
    private void ManualDrag(bool allowHorizontal, bool allowVertical)
    {
        // 两条轴都锁着：调用方已经挡掉了，这里再兜一层 —— 直接返回，不做任何收尾动作
        // （FinishDrag 会跑贴边判定，窗口没动、还贴着边，就会被当场收走）
        if (!allowHorizontal && !allowVertical) return;

        if (!NativeMethods.GetCursorPos(out var start))
        {
            FinishDrag();
            return;
        }

        double startLeft = Left;
        double startTop = Top;
        var dpi = VisualTreeHelper.GetDpi(this);

        Mouse.Capture(RootBorder);

        void OnMove(object? sender, MouseEventArgs args)
        {
            if (!NativeMethods.GetCursorPos(out var now)) return;

            // 物理像素差 → DIP：Left/Top 用的是 DIP
            double dx = (now.X - start.X) / dpi.DpiScaleX;
            double dy = (now.Y - start.Y) / dpi.DpiScaleY;

            // 先夹进屏幕再赋值。直接赋超界值的话，窗口先被移到屏外、紧接着 LocationChanged
            // 里的 ClampToScreen 又把它拉回来 —— 每帧来回一次，就是"贴着边缘继续拖时界面闪动"。
            var (nextLeft, nextTop) = ClampPoint(
                allowHorizontal ? startLeft + dx : Left,
                allowVertical ? startTop + dy : Top);

            if (allowHorizontal && Math.Abs(nextLeft - Left) > 0.1) Left = nextLeft;
            if (allowVertical && Math.Abs(nextTop - Top) > 0.1) Top = nextTop;
        }

        void OnUp(object? sender, MouseButtonEventArgs args)
        {
            PreviewMouseMove -= OnMove;
            PreviewMouseLeftButtonUp -= OnUp;
            Mouse.Capture(null);

            FinishDrag();
        }

        PreviewMouseMove += OnMove;
        PreviewMouseLeftButtonUp += OnUp;
    }

    /// <summary>
    /// 贴边即判定：只要悬浮栏现在的位置贴住了某条屏幕外沿，就算贴边成功 ——
    /// 不限于"用户手拖过去"，程序自己摆到那儿（启动默认位置、回到顶部居中）同样算。
    ///
    /// 调用点：位置变化时（LocationChanged）与拖动结束。
    /// 拖动**过程中**会被跳过 —— DragMove() 自己也在写 Left/Top，这时插动画两边会打架。
    /// </summary>
    private void UpdateEdgeState()
    {
        if (_edgeSelfMove) return;

        if (!EdgeHideEnabled || !IsVisible)
        {
            if (!EdgeHideEnabled) ClearEdgeState();
            return;
        }

        if (_dragging || _edgeAnimating) return;

        var side = DetectEdge();

        if (side == DockEdge.None)
        {
            // 从贴边位置拖走了：解除收纳状态
            if (_edgeSide != DockEdge.None)
            {
                StopEdgeAnimation();

                // 状态被清空的这一刻要留痕：这一支以前只在"从贴边位置拖走了"时该走，
                // 真出了"卡在屏外叫不出来"的毛病，日志里没有这一笔就只能靠猜。
                Diag($"edge-clear: pos=({Left:0},{Top:0}) onScreen={IsOnScreen(Left, Top)} " +
                     $"hidden={_edgeHidden} side={_edgeSide}");

                // 收纳态下窗口本来就停在屏幕外（屏内只留 EdgePeekWidth 那一小段），
                // 这时 DetectEdge 按当前位置判定必然得到 None —— 看着"不像贴边"。
                // 若直接把状态清掉，窗口就被留在屏外：唤出探测（要求 _edgeSide != None）、
                // 展开位置的记账（_edgeDock*）都不再认它，悬浮栏再也回不来。
                // 所以清状态之前先确认窗口确实在屏幕内，不在就摆回来。
                if (!IsOnScreen(Left, Top))
                {
                    double backLeft = _edgeHidden ? _edgeDockLeft : Left;
                    double backTop = _edgeHidden ? _edgeDockTop : Top;
                    var (clampedLeft, clampedTop) = ClampPoint(backLeft, backTop);

                    _edgeSelfMove = true;
                    Left = clampedLeft;
                    Top = clampedTop;
                    _edgeSelfMove = false;

                    UpdateShadowBounds();
                }

                _edgeSide = DockEdge.None;
                _edgeHidden = false;
                _edgeLeaveAt = DateTime.MinValue;
                ApplyEdgeAlignment();

                if (App.Settings.EdgeHiddenSide != DockEdge.None)
                {
                    App.Settings.EdgeHiddenSide = DockEdge.None;
                    App.Settings.Save();
                }
            }

            return;
        }

        _edgeSide = side;
        _edgeLeaveAt = DateTime.MinValue;
        ApplyEdgeAlignment();

        if (_edgeHidden) return;

        HideToEdge(animated: true);
    }

    /// <summary>
    /// 悬浮栏贴住的是哪条屏幕边：距离那条边 ≤ 12 DIP 就算贴住了。
    /// 只认整块虚拟桌面的外沿 —— 两块屏幕之间的交界不算，
    /// 否则贴到交界处会"藏到另一块屏幕"上，照样看得见。
    /// </summary>
    private DockEdge DetectEdge()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return DockEdge.None;

        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vRight = vLeft + SystemParameters.VirtualScreenWidth;
        double vBottom = vTop + SystemParameters.VirtualScreenHeight;

        var best = DockEdge.None;
        double bestDistance = EdgeSnapThreshold + 1;

        void Consider(DockEdge side, double distance)
        {
            if (distance > EdgeSnapThreshold) return;
            if (distance >= bestDistance) return;

            best = side;
            bestDistance = distance;
        }

        Consider(DockEdge.Left, Left - vLeft);
        Consider(DockEdge.Right, vRight - (Left + ActualWidth));
        Consider(DockEdge.Top, Top - vTop);
        Consider(DockEdge.Bottom, vBottom - (Top + ActualHeight));

        return best;
    }

    /// <summary>
    /// 收纳位置：沿贴边那一侧移出屏幕外，屏内留 <see cref="Settings.EdgePeekWidth"/> 那一段。
    ///
    /// 判定成立时**不**把窗口吸到边缘上，仍然用现在的最小间距（ClampToScreen 的 10px），
    /// 所以这里是"从当前位置再往外挪"。
    /// </summary>
    private void ComputeEdgeHiddenPosition(DockEdge side, out double left, out double top)
    {
        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vRight = vLeft + SystemParameters.VirtualScreenWidth;
        double vBottom = vTop + SystemParameters.VirtualScreenHeight;

        double peek = Math.Clamp(App.Settings.EdgePeekWidth, 0, 64);
        double width = Math.Max(0, ActualWidth);
        double height = Math.Max(0, ActualHeight);

        left = _edgeDockLeft;
        top = _edgeDockTop;

        switch (side)
        {
            case DockEdge.Left:
                left = vLeft + peek - width;
                break;

            case DockEdge.Right:
                left = vRight - peek;
                break;

            case DockEdge.Top:
                top = vTop + peek - height;
                break;

            case DockEdge.Bottom:
                top = vBottom - peek;
                break;
        }
    }

    /// <summary>
    /// 把"展开时应该在的位置"严格钉在屏幕外沿上：贴哪条边，那条边就等于屏幕边。
    ///
    /// 一律用整块虚拟桌面的外沿，**不理会任务栏让出来的工作区**（SystemParameters.WorkArea）。
    /// 用它是为了纠正一个实测到的问题：启动恢复贴底收纳时，展开位置直接沿用上次保存的
    /// DockTop —— 那是个按当时窗口高度算出来的数，高度一变（关掉几个窗口再启动），
    /// 底边就落在任务栏上沿而不是屏幕底边。
    /// </summary>
    private void SnapDockToScreenEdge(DockEdge side, ref double left, ref double top)
    {
        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vRight = vLeft + SystemParameters.VirtualScreenWidth;
        double vBottom = vTop + SystemParameters.VirtualScreenHeight;

        switch (side)
        {
            case DockEdge.Left:
                left = vLeft;
                break;

            case DockEdge.Right:
                left = vRight - ActualWidth;
                break;

            case DockEdge.Top:
                top = vTop;
                break;

            case DockEdge.Bottom:
                top = vBottom - ActualHeight;
                break;
        }
    }

    /// <summary>贴边判定成立后挪出去。</summary>
    private void HideToEdge(bool animated)
    {
        if (_edgeSide == DockEdge.None) return;

        if (!_edgeHidden)
        {
            // 记住屏幕内的原位，呼出时要回到这儿。
            //
            // 这里要**再钉一次屏幕边**：拖动过程中 ClampToScreen 会强制留 10px 最低边距（防止拖出屏幕），
            // 所以"用户拖到贴边"时记住的坐标离屏幕边还差那 10px；直接拿它当呼出位置，就会出现
            // "拖动触发呼出差一点、重启恢复后完全贴边"两套位置。呼出位置统一按屏幕外沿算。
            _edgeDockLeft = Left;
            _edgeDockTop = Top;
            SnapDockToScreenEdge(_edgeSide, ref _edgeDockLeft, ref _edgeDockTop);

            _edgeHidden = true;

            App.Settings.EdgeHiddenSide = _edgeSide;
            App.Settings.Save();
        }

        _edgeLeaveAt = DateTime.MinValue;

        ComputeEdgeHiddenPosition(_edgeSide, out var left, out var top);
        Diag($"edge-hide: side={_edgeSide} dock=({_edgeDockLeft:0},{_edgeDockTop:0}) -> ({left:0},{top:0})");
        AnimateEdgeTo(left, top, animated, hiding: true);
    }

    /// <summary>鼠标碰到那条屏幕边，把悬浮栏放回屏幕内。</summary>
    private void ShowFromEdge(bool animated)
    {
        if (_edgeSide == DockEdge.None || !_edgeHidden) return;

        _edgeHidden = false;
        _edgeLeaveAt = DateTime.MinValue;

        AnimateEdgeTo(_edgeDockLeft, _edgeDockTop, animated, hiding: false);
    }

    /// <summary>解除贴边状态（关设置、回到顶部居中等），必要时先无动画地放回屏幕内。</summary>
    public void ClearEdgeState()
    {
        StopEdgeAnimation();

        if (_edgeHidden)
        {
            _edgeSelfMove = true;
            Left = _edgeDockLeft;
            Top = _edgeDockTop;
            _edgeSelfMove = false;

            UpdateShadowBounds();
        }

        _edgeHidden = false;
        _edgeSide = DockEdge.None;
        _edgeLeaveAt = DateTime.MinValue;
        _edgeStaleRect = null;
        ApplyEdgeAlignment();

        if (App.Settings.EdgeHiddenSide != DockEdge.None)
        {
            App.Settings.EdgeHiddenSide = DockEdge.None;
            App.Settings.Save();
        }
    }

    /// <summary>设置窗口改了残余宽度/触发带宽后立刻生效。</summary>
    public void ApplyEdgeHideSettings()
    {
        if (!App.Settings.EdgeAutoHide)
        {
            ClearEdgeState();
            return;
        }

        if (_edgeSide == DockEdge.None) return;

        // 正在收纳状态：按新的残余宽度重新算一次屏外位置
        if (_edgeHidden)
        {
            ComputeEdgeHiddenPosition(_edgeSide, out var left, out var top);

            _edgeSelfMove = true;
            Left = left;
            Top = top;
            _edgeSelfMove = false;

            UpdateShadowBounds();
        }
    }

    /// <summary>启动时恢复上次的贴边收纳状态（布局完成后再调用，否则拿不到真实尺寸）。</summary>
    private void RestoreEdgeState()
    {
        if (!EdgeHideEnabled)
        {
            ClearEdgeState();
            return;
        }

        var side = App.Settings.EdgeHiddenSide;
        if (side == DockEdge.None) return;
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        // 屏幕内的原位：保存在设置里的坐标只当参考，贴边那条轴按屏幕外沿重新钉一遍
        _edgeDockLeft = App.Settings.DockLeft ?? Left;
        _edgeDockTop = App.Settings.DockTop ?? Top;

        _edgeSide = side;
        _edgeHidden = true;
        ApplyEdgeAlignment();

        SnapDockToScreenEdge(side, ref _edgeDockLeft, ref _edgeDockTop);

        ComputeEdgeHiddenPosition(side, out var left, out var top);

        _edgeSelfMove = true;
        Left = left;
        Top = top;
        _edgeSelfMove = false;

        UpdateShadowBounds();

        Diag($"edge-restore: side={side} size=({ActualWidth:0}x{ActualHeight:0}) dock=({_edgeDockLeft:0},{_edgeDockTop:0}) -> ({left:0},{top:0})");
    }

    /// <summary>鼠标探测：收纳状态看要不要呼出，显示状态看要不要自动收回。</summary>
    private void OnEdgeProbeTick()
    {
        if (!EdgeHideEnabled || !IsVisible) return;

        // 兜底：不在任何贴边状态，窗口却停在屏幕外 —— 状态和位置脱节了。
        // 正常路径不该出现（位置变化时 UpdateEdgeState 会先摆回屏内再清状态），
        // 这里再兜一层：宁可把悬浮栏摆回屏内，也不能让它卡在屏外叫不出来。
        if (_edgeSide == DockEdge.None && !IsOnScreen(Left, Top))
        {
            var (backLeft, backTop) = ClampPoint(Left, Top);

            _edgeSelfMove = true;
            Left = backLeft;
            Top = backTop;
            _edgeSelfMove = false;

            UpdateShadowBounds();
            Diag($"probe-recover: offscreen -> ({backLeft:0},{backTop:0})");
        }

        // 兜底：展开状态下窗口位置与记账位置脱节就摆回去。尺寸变化那一下的位置应用可能被
        // WPF 覆盖（见 ApplyEdgeDockPosition），这里保证最迟一两百毫秒内自愈 ——
        // 否则右边缘会一直离开屏幕边、与屏幕边之间留着一条缝。
        if (_edgeSide != DockEdge.None && !_edgeHidden && !_edgeAnimating && !_dragging &&
            !_menuOpen && !App.Settings.CenterOnScreen)
        {
            double driftX = Math.Abs(Left - _edgeDockLeft);
            double driftY = Math.Abs(Top - _edgeDockTop);

            if (driftX > 1.5 || driftY > 1.5)
            {
                double beforeLeft = Left;
                double beforeTop = Top;

                _edgeSelfMove = true;
                Left = _edgeDockLeft;
                Top = _edgeDockTop;
                _edgeSelfMove = false;

                UpdateShadowBounds();
                Diag($"probe-realign: ({beforeLeft:0},{beforeTop:0}) -> ({_edgeDockLeft:0},{_edgeDockTop:0})");
            }
        }

        if (_edgeSide == DockEdge.None) return;
        if (_edgeAnimating || _dragging || _menuOpen) return;

        if (CursorInDip() is not { } cursor) return;

        if (_edgeHidden)
        {
            if (CursorInEdgeBand(cursor)) ShowFromEdge(animated: true);
            return;
        }

        // 光标还在悬浮栏上：算"还在用"，顺手把容忍区撤掉。
        if (CursorInsideDock(cursor, 4))
        {
            _edgeStaleRect = null;
            _edgeLeaveAt = DateTime.MinValue;
            return;
        }

        // 光标落在"尺寸变化前的旧矩形"里（但不在新矩形里）：是悬浮栏自己变窄或挪位了，不是用户离开 ——
        // 典型场景就是中键关掉一个窗口按钮。继续算"还在用"，不收回。
        if (_edgeStaleRect is { } stale && CursorInsideRect(cursor, stale, 4))
        {
            _edgeLeaveAt = DateTime.MinValue;
            return;
        }

        // 到这儿说明新旧矩形都不在光标底下：容忍区作废
        _edgeStaleRect = null;

        // 刚发生过尺寸变化：这一小段时间里布局与坐标还在动，别急着判"用户离开"
        if ((DateTime.UtcNow - _edgeLayoutChangedAt).TotalMilliseconds < EdgeLayoutGraceMs)
        {
            _edgeLeaveAt = DateTime.MinValue;
            return;
        }

        // 鼠标还贴在触发带里（就放在屏幕边上没动）：也算"还在用"，
        // 否则贴着边缘不动会一直滑出又收回
        if (CursorInEdgeBand(cursor))
        {
            _edgeLeaveAt = DateTime.MinValue;
            return;
        }

        // 鼠标走开了：等一小会儿再收回，免得从按钮间划过就哗啦收走
        if (_edgeLeaveAt == DateTime.MinValue)
        {
            _edgeLeaveAt = DateTime.UtcNow;
            return;
        }

        if ((DateTime.UtcNow - _edgeLeaveAt).TotalMilliseconds >= EdgeRetractMs)
        {
            // 收回瞬间把三样东西记下来（光标、窗口矩形、容忍区）：万一"鼠标没动却收走"还会出现，
            // 这一行就能说明是判定漏了哪块区域，不用再靠猜。
            Diag($"edge-retract: cursor=({cursor.X:0},{cursor.Y:0}) " +
                 $"dock=({Left:0},{Top:0},{ActualWidth:0}x{ActualHeight:0}) " +
                 $"stale={(_edgeStaleRect is { } staleRect ? $"({staleRect.Left:0},{staleRect.Top:0},{staleRect.Width:0}x{staleRect.Height:0})" : "无")} " +
                 $"sinceSize={((DateTime.UtcNow - _edgeLayoutChangedAt).TotalMilliseconds):0}ms");

            HideToEdge(animated: true);
        }
    }

    /// <summary>
    /// 光标在屏幕上的逻辑坐标。
    ///
    /// 用窗口自己换算（PointFromScreen + Left/Top）而不是去查系统 DPI：
    /// 项目里其它按屏幕坐标做的命中判定也是这个路子，缩放到 125%/150% 一样准。
    /// </summary>
    private Point? CursorInDip()
    {
        try
        {
            if (!NativeMethods.GetCursorPos(out var point)) return null;

            var local = PointFromScreen(new Point(point.X, point.Y));
            return new Point(Left + local.X, Top + local.Y);
        }
        catch
        {
            // 窗口句柄还没建好之类，这一轮跳过
            return null;
        }
    }

    /// <summary>光标是否落在贴边那条边的触发带里（触发带宽可设置）。</summary>
    private bool CursorInEdgeBand(Point cursor)
    {
        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vRight = vLeft + SystemParameters.VirtualScreenWidth;
        double vBottom = vTop + SystemParameters.VirtualScreenHeight;

        double band = Math.Clamp(App.Settings.EdgeTriggerWidth, 0, 64);
        const double slack = 8;

        bool inVerticalSpan = cursor.Y >= Top - slack && cursor.Y <= Top + ActualHeight + slack;
        bool inHorizontalSpan = cursor.X >= Left - slack && cursor.X <= Left + ActualWidth + slack;

        return _edgeSide switch
        {
            DockEdge.Left => cursor.X <= vLeft + band && inVerticalSpan,
            DockEdge.Right => cursor.X >= vRight - band && inVerticalSpan,
            DockEdge.Top => cursor.Y <= vTop + band && inHorizontalSpan,
            DockEdge.Bottom => cursor.Y >= vBottom - band && inHorizontalSpan,
            _ => false,
        };
    }

    /// <summary>尺寸变化后的宽限期：这段时间里不判定"鼠标离开"（变化是悬浮栏自己引起的）。</summary>
    private const double EdgeLayoutGraceMs = 400;

    /// <summary>
    /// 把"变化前的矩形"并入容忍区（取并集）。
    ///
    /// 为什么要并集：关掉一个按钮会让窗口连续变化几次（按钮先消失、再重排、再收缩），
    /// 每次 OnRenderSizeChanged 只保留"上一次"的矩形时，光标很容易落在更早那一版里 ——
    /// 容忍区就形同虚设，中键关掉窗口后悬浮栏照样立刻收回。
    /// </summary>
    private void NoteStaleRect(double left, double top, double width, double height)
    {
        if (width <= 1 || height <= 1) return;

        if (_edgeStaleRect is not { } old)
        {
            _edgeStaleRect = (left, top, width, height);
            return;
        }

        double unionLeft = Math.Min(old.Left, left);
        double unionTop = Math.Min(old.Top, top);
        double unionRight = Math.Max(old.Left + old.Width, left + width);
        double unionBottom = Math.Max(old.Top + old.Height, top + height);

        _edgeStaleRect = (unionLeft, unionTop, unionRight - unionLeft, unionBottom - unionTop);
    }

    private bool CursorInsideDock(Point cursor, double tolerance)
        => CursorInsideRect(cursor, (Left, Top, ActualWidth, ActualHeight), tolerance);

    /// <summary>光标是否落在某个矩形里（带容差）。容忍区判定与当前矩形判定共用这一份。</summary>
    private static bool CursorInsideRect(Point cursor, (double Left, double Top, double Width, double Height) rect, double tolerance)
    {
        return cursor.X >= rect.Left - tolerance
            && cursor.X <= rect.Left + rect.Width + tolerance
            && cursor.Y >= rect.Top - tolerance
            && cursor.Y <= rect.Top + rect.Height + tolerance;
    }

    private void AnimateEdgeTo(double left, double top, bool animated, bool hiding)
    {
        StopEdgeAnimation();

        if (!animated)
        {
            _edgeSelfMove = true;
            Left = left;
            Top = top;
            _edgeSelfMove = false;

            UpdateShadowBounds();
            return;
        }

        _edgeFromLeft = Left;
        _edgeFromTop = Top;
        _edgeToLeft = left;
        _edgeToTop = top;
        _edgeAnimStart = DateTime.UtcNow;
        _edgeAnimHiding = hiding;
        _edgeAnimating = true;

        // 动画期间自己改坐标，别让判定又跑一轮（否则刚滑出来就被收回去）
        _edgeSelfMove = true;
        CompositionTarget.Rendering += EdgeAnimRendering;
    }

    /// <summary>
    /// 逐帧插值移动窗口。
    ///
    /// 为什么不用 DoubleAnimation：阴影是**另一个窗口**（ShadowWindow），
    /// 动画驱动 Left/Top 时它不会自己跟，还得在每帧回调里补一次 UpdateShadowBounds；
    /// 那还不如自己插值，顺带随时可中断、不用管 WPF 动画的 FillBehavior。
    /// </summary>
    private void EdgeAnimRendering(object? sender, EventArgs e)
    {
        double progress = (DateTime.UtcNow - _edgeAnimStart).TotalMilliseconds / EdgeAnimMs;
        if (progress > 1) progress = 1;

        double eased = _edgeAnimHiding ? EaseOutCubic(progress) : EaseInOutCubic(progress);

        Left = _edgeFromLeft + ((_edgeToLeft - _edgeFromLeft) * eased);
        Top = _edgeFromTop + ((_edgeToTop - _edgeFromTop) * eased);
        UpdateShadowBounds();

        if (progress < 1) return;

        CompositionTarget.Rendering -= EdgeAnimRendering;
        _edgeAnimating = false;

        // 落定终值，避免逐帧插值的累积误差
        Left = _edgeToLeft;
        Top = _edgeToTop;
        UpdateShadowBounds();

        // 位置落定之后才放开判定
        _edgeSelfMove = false;
    }

    private static double EaseOutCubic(double t)
    {
        var inv = 1 - t;
        return 1 - (inv * inv * inv);
    }

    private static double EaseInOutCubic(double t)
    {
        return t < 0.5
            ? 4 * t * t * t
            : 1 - (Math.Pow((-2 * t) + 2, 3) / 2);
    }

    private void StopEdgeAnimation()
    {
        if (_edgeAnimating)
        {
            CompositionTarget.Rendering -= EdgeAnimRendering;
            _edgeAnimating = false;
        }

        _edgeSelfMove = false;
    }

    /// <summary>贴在屏幕上半边时，气泡往下弹，免得顶出屏幕。</summary>
    private void UpdateTooltipPlacement()
    {
        var middle = SystemParameters.VirtualScreenTop + (SystemParameters.VirtualScreenHeight / 2);
        _tooltipPlacement = Top < middle ? PlacementMode.Bottom : PlacementMode.Top;

        foreach (var visual in _items.Values)
        {
            ToolTipService.SetPlacement(visual.Container, _tooltipPlacement);
        }
    }

    private static int _dragSeq;

    /// <summary>拖动过程中的窗口坐标轨迹（最多留 8 条），给 <see cref="DiagDrag"/> 用。</summary>
    private void TraceDragPosition()
    {
        if (_dragTrace.Count >= 8) return;

        _dragTrace.Add($"{Left:0},{Top:0}");
    }

    /// <summary>
    /// 拖动诊断（%TEMP%\ExplorerDock.drag.log）—— 专为定位"启动后第一次拖动不跟手"：
    /// 记下按下点、触发拖动时的鼠标点、前台抢没抢到、拖动前后窗口坐标。
    /// </summary>
    private static void DiagDrag(string message)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "ExplorerDock.drag.log");

            // 只用于排查拖动问题：超过 64KB 就从头来过，免得被大量鼠标记录撑成大文件
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 64 * 1024) File.Delete(path);

            File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败无所谓
        }
    }

    private static void Diag(string message)
    {
        // 排查"悬浮栏跑到屏幕外"这类问题用。原先是"只记 40 条"，可状态机的关键一笔
        // （比如贴边状态被清空）常常还没轮到就停写了；改成按体积封顶，够用又不失控。
        // 封顶的做法是"满了重开一份"而不是"停写"—— 停写会让事后排查恰好看不到关键那段。
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "ExplorerDock.dock.log");

            var info = new FileInfo(path);
            if (info.Exists && info.Length > 512 * 1024) File.Delete(path);

            File.AppendAllText(
                path,
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败无所谓
        }
    }

    private void SavePosition()
    {
        if (double.IsNaN(Left) || double.IsNaN(Top)) return;
        App.Settings.DockLeft = Left;
        App.Settings.DockTop = Top;
        App.Settings.Save();
        UpdateTooltipPlacement();
    }

    /// <summary>丢掉记住的位置，回到屏幕顶部居中。</summary>
    public void ResetPosition()
    {
        // 收纳状态也要一并解除，否则摆回顶部后又被贴边逻辑收走
        ClearEdgeState();

        App.Settings.DockLeft = null;
        App.Settings.DockTop = null;
        App.Settings.Save();
        _autoCenter = true;
        MoveToDefaultPosition();
    }

    // ---------- 数据刷新 ----------

    /// <summary>按钮归哪一行：按程序名（同名程序的窗口同一行）。</summary>
    private static string RowKey(ExplorerWindowInfo info)
        => info.ProcessName.Length > 0 ? info.ProcessName : "explorer";

    /// <summary>取某个程序的行；没有就新建 —— 行的顺序 = 程序第一次出现的顺序。</summary>
    /// <summary>堆叠模式：所有窗口按钮竖着一列排，不同程序之间夹分隔线。</summary>
    private bool StackMode => App.Settings.Layout == DockLayout.Stack;

    /// <summary>
    /// 堆叠模式的**最高宽度**。
    ///
    /// 列宽本身是动态的（按标题文字自己撑开，标题短就窄），但再长也不超过这个宽度 ——
    /// 不然一条长路径/浏览器标签就把整列拉满屏幕。
    /// </summary>
    private const double StackMaxWidth = 260;

    /// <summary>标题的最大宽度 = 最高宽度扣掉图标(18)、间距(9)、左右内边距(18) 和边框余量。</summary>
    private const double StackTitleWidth = 260 - 18 - 9 - 18 - 6;

    /// <summary>分隔线的标记：重排时靠它把旧的分隔线挑出来清掉。</summary>
    private const string RowSeparatorTag = "row-separator";

    private StackPanel EnsureRow(string rowKey)
    {
        if (_rows.TryGetValue(rowKey, out var existing)) return existing;

        var row = new StackPanel
        {
            // 横幅：这个程序的窗口横着排一行；堆叠：竖着往下摞
            Orientation = StackMode ? Orientation.Vertical : Orientation.Horizontal,
        };

        // 堆叠模式不给行设固定宽度：列宽由标题文字自己撑开（长的宽、短的窄），
        // 上限由 _scroller.MaxWidth 兜着。

        _rows[rowKey] = row;
        _rowOrder.Add(rowKey);
        _itemsHost.Children.Add(row);

        UpdateRowSeparators();

        return row;
    }

    /// <summary>
    /// 堆叠模式下在**不同程序之间**夹一条分隔线。
    /// 同一个程序的多个窗口是同一个行容器里的兄弟，挨着排，不画线。
    /// </summary>
    private void UpdateRowSeparators()
    {
        for (int i = _itemsHost.Children.Count - 1; i >= 0; i--)
        {
            if (_itemsHost.Children[i] is Border { Tag: RowSeparatorTag })
            {
                _itemsHost.Children.RemoveAt(i);
            }
        }

        // 两种模式都要：不同程序之间画一条线（同一程序的多个窗口挨着，不画）
        bool first = true;

        foreach (var key in _rowOrder.ToList())
        {
            if (!_rows.TryGetValue(key, out var row)) continue;
            if (row.Children.Count == 0) continue;

            if (!first)
            {
                var index = _itemsHost.Children.IndexOf(row);
                if (index >= 0) _itemsHost.Children.Insert(index, CreateRowSeparator());
            }

            first = false;
        }
    }

    private Border CreateRowSeparator() => new()
    {
        Height = 1,
        Margin = new Thickness(10, 3, 10, 3),
        Background = new SolidColorBrush(_palette.Separator),
        Tag = RowSeparatorTag,
    };

    /// <summary>切换布局模式后重建一遍：行容器的方向变了，旧的行不能接着用。</summary>
    public void RebuildLayout()
    {
        _itemsHost.Children.Clear();
        _rows.Clear();
        _rowOrder.Clear();
        _items.Clear();

        ApplyLayoutOrientation();
        QueueScrollButtonUpdate();

        if (_lastSnapshot is not null) ApplySnapshot(_lastSnapshot);
        else RefreshVisibility();
    }

    /// <summary>
    /// 按布局模式摆内容（**把手整个去掉了**：整条任意位置都能按住拖、都能右键出菜单，用不着它）：
    /// 横幅 = 左右箭头分列两侧 + 滚动区；堆叠 = 上下箭头分列顶部/底部 + 滚动区。
    ///
    /// 箭头只在"那边还能滚"的时候才显示（显隐由 UpdateScrollButtons 管），
    /// 所以顶部那个一定是向上、底部那个一定是向下。
    /// </summary>
    private void ApplyLayoutOrientation()
    {
        RootPanel.Children.Clear();

        if (StackMode)
        {
            RootPanel.Orientation = Orientation.Vertical;

            LayoutArrow(_scrollUp, horizontal: true);
            LayoutArrow(_scrollDown, horizontal: true);

            RootPanel.Children.Add(_scrollUp);
            RootPanel.Children.Add(_scroller);
            RootPanel.Children.Add(_scrollDown);
        }
        else
        {
            RootPanel.Orientation = Orientation.Horizontal;

            LayoutArrow(_scrollLeft, horizontal: false);
            LayoutArrow(_scrollRight, horizontal: false);

            RootPanel.Children.Add(_scrollLeft);
            RootPanel.Children.Add(_scroller);
            RootPanel.Children.Add(_scrollRight);
        }

        UpdateScrollerMaxWidth();
        ApplyEdgeAlignment();
    }

    /// <summary>
    /// 内容对齐跟着贴边侧走：**贴右边时内容右对齐**。
    ///
    /// 为什么需要：窗口宽度是 SizeToContent（跟着内容变），贴右边时 ReanchorEdgeDock 让左边缘
    /// 往左移、右边缘钉在屏幕上；可内容默认是左对齐（贴窗口左边）的，于是"窗口左移"直接变成
    /// "已有按钮整体左跳"—— 用户看到的就是"宽度一变、位置就波动"。
    /// 改成右对齐后，内容贴住右边缘不动，宽度增长时新按钮从**左侧**长出来。
    /// 贴左/上/下与原来完全一致（仍是默认的左对齐）。
    /// </summary>
    private void ApplyEdgeAlignment()
    {
        // 贴右边时每一行各自贴右，其它情况恢复默认的拉伸（= 原行为）
        bool right = _edgeSide == DockEdge.Right;
        var alignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;

        // ① 每一行各自贴右 —— 这是关键的一步。
        //
        // 横幅模式下行宽本来是被拉伸到 _itemsHost 的宽度的（= 最宽那一行的宽度），
        // 窗口因为某一行变宽而把左边缘往左挪（保持贴住屏幕右边）时，
        // 那些**本来就窄的行**会被跟着一起平移，用户看到的就是"位置波动"。
        // 让每行贴右之后，窄行的右边缘钉在窗口右边缘上 —— 屏幕位置就不动了。
        foreach (var child in _itemsHost.Children)
        {
            if (child is StackPanel row && row.HorizontalAlignment != alignment)
            {
                row.HorizontalAlignment = alignment;
            }
        }

        // ② 内容块整体在滚动区里的位置：堆叠模式下 _itemsHost 比视口窄时这一步才看得出来
        if (_scroller.HorizontalContentAlignment != alignment)
        {
            _scroller.HorizontalContentAlignment = alignment;

            // 对齐会改变"内容有没有溢出视口"的判定，顺手把滚动箭头的显隐刷一遍
            QueueScrollButtonUpdate();
        }

        // ③ 按钮内部也镜像：贴右边时排成 [文字][图标]（图标靠右，文字紧贴它的左侧）。
        //
        // 用 FlowDirection 而不是手动调换 Children：一个属性同时搞定子项次序与 Margin 的
        // 左右镜像（文字与图标之间那 9px 间距会自动换到另一侧）。
        // label 自己必须重置回 LeftToRight —— 否则标题里的中英数与下划线会按 RTL 规则重排。
        var direction = right ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

        foreach (var visual in _items.Values)
        {
            if (visual.Container.Child is not StackPanel inner) continue;

            if (inner.FlowDirection != direction) inner.FlowDirection = direction;

            if (visual.Label.FlowDirection != FlowDirection.LeftToRight)
            {
                visual.Label.FlowDirection = FlowDirection.LeftToRight;
            }
        }
    }

    /// <summary>滚动箭头的外形：左右箭头是窄竖条，上下箭头是扁横条。</summary>
    private static void LayoutArrow(Border? arrow, bool horizontal)
    {
        if (arrow is null) return;

        if (horizontal)
        {
            arrow.Width = double.NaN;
            arrow.Height = 16;
            arrow.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        else
        {
            arrow.Width = 16;
            arrow.Height = double.NaN;
            arrow.HorizontalAlignment = HorizontalAlignment.Center;
        }
    }

    /// <summary>
    /// 按快照顺序重排行的物理位置。
    ///
    /// 行只在"第一次出现"时被插进面板，之后不重排的话，先出现的程序就会一直压在别人上面 ——
    /// 表现就是"行顺序飘来飘去、跟规则对不上"。快照里资源管理器在最前、其余按进程名升序，
    /// 这里把面板里的顺序也拉成同一个顺序。
    /// </summary>
    private void ApplyRowOrder(List<string> sequence)
    {
        var desired = new List<string>();

        foreach (var key in sequence)
        {
            if (_rows.ContainsKey(key)) desired.Add(key);
        }

        // 快照里没有、字典里却还留着的行（正常已被 RemoveEmptyRows 清掉）：排在最后
        foreach (var key in _rowOrder)
        {
            if (!desired.Contains(key, StringComparer.OrdinalIgnoreCase)) desired.Add(key);
        }

        // 只比"行"：堆叠模式下 _itemsHost 里还夹着分隔线
        var rowsInPanel = _itemsHost.Children.OfType<StackPanel>().ToList();
        bool same = desired.Count == rowsInPanel.Count;

        if (same)
        {
            for (int i = 0; i < desired.Count; i++)
            {
                if (!_rows.TryGetValue(desired[i], out var row)) continue;
                if (ReferenceEquals(rowsInPanel[i], row)) continue;

                same = false;
                break;
            }
        }

        if (same)
        {
            UpdateRowSeparators();
            return;
        }

        // 重新挂一遍：行里的按钮不受影响，只是换个先后
        _itemsHost.Children.Clear();

        foreach (var key in desired)
        {
            if (_rows.TryGetValue(key, out var row)) _itemsHost.Children.Add(row);
        }

        _rowOrder.Clear();
        _rowOrder.AddRange(desired);

        UpdateRowSeparators();
    }

    /// <summary>窗口全关掉的程序，把它的整行撤掉。</summary>
    private void RemoveEmptyRows()
    {
        foreach (var key in _rowOrder.ToList())
        {
            if (!_rows.TryGetValue(key, out var row)) continue;
            if (row.Children.Count > 0) continue;

            _itemsHost.Children.Remove(row);
            _rows.Remove(key);
            _rowOrder.Remove(key);
        }

        UpdateRowSeparators();
    }

    public void ApplySnapshot(ExplorerSnapshot snapshot)
    {
        _lastSnapshot = snapshot;

        // 悬浮栏自己成为前台时不算"活动窗口"，沿用上一次已知的前台窗口，
        // 免得点一下按钮高亮就闪没了
        if (snapshot.Foreground != EnsureOurHandle())
        {
            _activeWindow = snapshot.Foreground;
        }

        // 记下"最后在用的文件夹窗口"：从 ALT+TAB 切回悬浮栏时要跳回它
        if (snapshot.Foreground != IntPtr.Zero &&
            snapshot.Windows.Any(w => w.Handle == snapshot.Foreground))
        {
            _lastActiveFolder = snapshot.Foreground;
        }

        var seen = new HashSet<(IntPtr Handle, int TabIndex)>();
        var rowSequence = new List<string>();
        bool added = false;
        // 贴右边时内容是从右往左长的（见 ApplyEdgeAlignment）：只要新窗口进来就跟到右端，
        // 否则视口停在左边、新按钮看不见 —— 观感就是"越往右边长、越看不见"。
        bool wasAtRight = _edgeSide == DockEdge.Right
            || _scroller.ScrollableWidth - _scroller.HorizontalOffset < 24;

        foreach (var info in snapshot.Windows)
        {
            var key = (info.Handle, info.TabIndex);
            seen.Add(key);

            // 每个程序一行：先确保它的行在
            var rowKey = RowKey(info);
            var row = EnsureRow(rowKey);

            if (!rowSequence.Contains(rowKey, StringComparer.OrdinalIgnoreCase)) rowSequence.Add(rowKey);

            if (!_items.TryGetValue(key, out var visual))
            {
                visual = CreateItemVisual(info);
                _items[key] = visual;
                row.Children.Add(visual.Container);
                added = true;
            }
            else if (!ReferenceEquals(visual.Container.Parent, row))
            {
                // 程序归属变了（极少见）：把按钮挪到新的行里
                if (visual.Container.Parent is Panel previous) previous.Children.Remove(visual.Container);
                row.Children.Add(visual.Container);
            }

            // 只有"前台窗口 + 它当前显示的那个标签页"才是活动按钮
            visual.Update(info, _activeWindow == info.Handle && info.TabSelected);
            visual.Label.MaxWidth = StackMode ? StackTitleWidth : App.Settings.ShowFullTitle ? 340 : 145;
        }

        foreach (var key in _items.Keys.ToList())
        {
            if (seen.Contains(key)) continue;

            var visual = _items[key];
            if (visual.Container.Parent is Panel parent) parent.Children.Remove(visual.Container);
            _items.Remove(key);
        }

        RemoveEmptyRows();
        ApplyRowOrder(rowSequence);

        // 新加进来的行也要跟着贴边侧对齐（贴右边时每行各自贴右，见 ApplyEdgeAlignment）
        ApplyEdgeAlignment();

        // 新窗口排在右边：贴右边时（或用户本来就停在最右端时）继续跟着最右端走
        if (added && wasAtRight)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _scroller.ScrollToHorizontalOffset(_scroller.ScrollableWidth);
                UpdateScrollButtons();
            }), DispatcherPriority.Background);
        }
        else
        {
            QueueScrollButtonUpdate();
        }

        RefreshVisibility();
    }

    /// <summary>按当前设置与窗口数量决定悬浮栏是否可见。</summary>
    public void RefreshVisibility()
    {
        bool empty = _items.Count == 0;
        bool shouldShow = App.Settings.ShowDock && !(empty && App.Settings.HideWhenEmpty);

        if (shouldShow)
        {
            if (!IsVisible) Show();
            EnsureShadow();
        }
        else if (IsVisible)
        {
            Hide();
            _shadow?.Hide();

            // 收纳/呼出的动画要停掉：窗口都藏起来了，再往屏外移没意义
            StopEdgeAnimation();
        }
    }

    private ItemVisual CreateItemVisual(ExplorerWindowInfo info)
    {
        var image = new Image
        {
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);

        var label = new TextBlock
        {
            FontFamily = _fontFamily,
            FontSize = _palette.FontSizeBody,
            Foreground = _textBrush,
            Margin = new Thickness(9, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            // 横幅模式要限制按钮宽度，得给标题设上限；
            // 堆叠模式按列宽算（扣掉图标 18、间距 9、左右内边距 18 和一点余量），
            // 让文字在列内截断 —— 既不会右空一大块，也不会把列撑宽、招来左右箭头。
            MaxWidth = StackMode ? StackTitleWidth
                     : App.Settings.ShowFullTitle ? 340 : 145,
        };

        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(image);
        content.Children.Add(label);

        var container = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(9, 5, 9, 5),
            Margin = new Thickness(2, 0, 2, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(2),
            BorderBrush = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = content,
        };

        var visual = new ItemVisual(container, image, label, _hoverBrush, _activeBrush, _activeBorderBrush, _textBrush, _onActiveTextBrush, _onHoverTextBrush, BuildTooltipContent);
        visual.Update(info, false);

        ToolTipService.SetPlacement(container, _tooltipPlacement);
        ToolTipService.SetInitialShowDelay(container, 320);
        ToolTipService.SetShowDuration(container, 15000);
        ToolTipService.SetBetweenShowDelay(container, 0);

        container.MouseEnter += (_, _) => visual.SetHover(true);
        container.MouseLeave += (_, _) => visual.SetHover(false);

        container.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left) return;

            // 按下的一瞬间悬浮栏会激活自己，正在用的文件夹窗口就闪一下失活。
            // 这里立刻把前台还给它，松开时的切换/最小化判断只看 Z 序，不受影响。
            RestoreForegroundOnPress();
        };

        container.MouseLeftButtonUp += (_, e) =>
        {
            // 这一次按下其实是在拖悬浮栏（拖动挂在窗口级，按钮自己看不出来）：
            // 松手只结束拖动，不算点了这个按钮 —— 否则拖完一次，窗口就被切走或最小化了。
            if (_draggedSincePress)
            {
                _draggedSincePress = false;
                e.Handled = true;
                return;
            }

            _ = ToggleTabAsync(visual.Handle, visual.TabIndex);
            e.Handled = true;
        };

        container.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                CloseWindow(visual.Handle);
                e.Handled = true;
            }
        };

        container.MouseRightButtonUp += (_, e) =>
        {
            ShowItemMenu(visual);
            e.Handled = true;
        };

        return visual;
    }

    /// <summary>提示气泡：文件夹名 / 完整路径 / 操作说明，分层显示。</summary>
    private object BuildTooltipContent(ExplorerWindowInfo info)
    {
        var panel = new StackPanel { MaxWidth = 460 };

        panel.Children.Add(new TextBlock
        {
            Text = info.Title,
            FontFamily = _fontFamily,
            FontSize = _palette.FontSizeBody,
            FontWeight = FontWeights.SemiBold,
            Foreground = _textBrush,
            TextWrapping = TextWrapping.Wrap,
        });

        if (!string.IsNullOrWhiteSpace(info.LocationPath))
        {
            panel.Children.Add(new TextBlock
            {
                Text = info.LocationPath,
                FontFamily = _fontFamily,
                FontSize = _palette.FontSizeSmall,
                Margin = new Thickness(0, 3, 0, 0),
                Foreground = _mutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        panel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(0, 8, 0, 7),
            Background = _borderBrush,
        });

        var hints = new WrapPanel { Orientation = Orientation.Horizontal, MaxWidth = 440 };
        hints.Children.Add(BuildHint("左键", "切换 / 最小化"));
        hints.Children.Add(BuildHint("中键", "关闭"));
        hints.Children.Add(BuildHint("右键", "更多"));
        panel.Children.Add(hints);

        return panel;
    }

    /// <summary>一个「按键 + 说明」的小胶囊，让左/中/右键一眼分得开。</summary>
    private StackPanel BuildHint(string key, string description)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 16, 3),
            VerticalAlignment = VerticalAlignment.Center,
        };

        panel.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = _chipBrush,
            Padding = new Thickness(6, 1, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = key,
                FontFamily = _fontFamily,
                FontSize = _palette.FontSizeTiny,
                Foreground = _textBrush,
            },
        });

        panel.Children.Add(new TextBlock
        {
            Text = description,
            FontFamily = _fontFamily,
            FontSize = _palette.FontSizeSmall,
            Margin = new Thickness(6, 0, 0, 0),
            Foreground = _mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });

        return panel;
    }

    // ---------- 操作 ----------

    /// <summary>
    /// 鼠标按在悬浮栏按钮上时，把前台还给"点之前正在用的那个文件夹窗口"。
    ///
    /// 悬浮栏被点击会激活自己，前台那个资源管理器窗口于是先失活一下、
    /// 松开鼠标才因为切换标签而重新激活 —— 看起来就是闪一下。
    /// 这里在按下的当口就还回去（Z 序没变，松开时的判断照样准）。
    /// </summary>
    private void RestoreForegroundOnPress()
    {
        try
        {
            var target = _activeWindow;
            if (target == IntPtr.Zero || !NativeMethods.IsWindow(target)) return;
            if (NativeMethods.GetForegroundWindow() == target) return;

            // 之前的前台得确实是悬浮栏上的某个窗口，才值得还
            if (!_items.Keys.Any(key => key.Handle == target)) return;
            if (!IsFrontApplicationWindow(target) && !IsFreshForeground(target)) return;

            NativeMethods.SetForegroundWindow(target);
            Diag($"press: restore foreground 0x{target.ToInt64():X}");
        }
        catch
        {
            // 还不了就算了，不影响松开后的切换
        }
    }

    /// <summary>
    /// 左键行为与任务栏一致，但要认到标签页这一层：
    /// 窗口已经在我面前、而且点的就是这个标签页 → 最小化整个窗口；
    /// 否则把窗口切到前面来，并切到点的那一个标签页。
    /// </summary>
    private async Task ToggleTabAsync(IntPtr hwnd, int tabIndex)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;

        // 两条路都算"已经在我面前"：
        //   ① 按 Z 序看它是不是最上面的应用窗口；
        //   ② 它就是用户点击悬浮栏之前正在用的那个窗口（WM_MOUSEACTIVATE 记下来的）。
        // 只靠 ① 会漏 —— 任何置顶工具窗（录屏条、输入法状态窗、音量条…）挡在中间都会让 ① 判 false，
        // 用户看到的现象就是"再点一次只是又显示一遍、最小化不了"。
        bool front = IsFrontApplicationWindow(hwnd) || IsFreshForeground(hwnd);
        bool currentTab = tabIndex < 0 || await Host.WindowHost.SelectedTabAsync(hwnd) == tabIndex;

        // 点击行为留一条日志：别的机器上"点了不最小化"时，靠它看清是哪一步判错的
        var zFirst = FindFrontApplicationWindow(IntPtr.Zero, out var zClass);
        DiagClick(
            $"toggle hwnd=0x{hwnd.ToInt64():X} tab={tabIndex} class={NativeMethods.GetClassNameSafe(hwnd)} " +
            $"iconic={NativeMethods.IsIconic(hwnd)} front={front} currentTab={currentTab} " +
            $"fgBefore=0x{_foregroundBeforeActivate.ToInt64():X} fresh={IsFreshForeground(hwnd)} " +
            $"zFirst=0x{zFirst.ToInt64():X}/{zClass} fg=0x{NativeMethods.GetForegroundWindow().ToInt64():X}");

        if (!NativeMethods.IsIconic(hwnd) && front && currentTab)
        {
            bool ok = await Host.WindowHost.MinimizeAsync(hwnd);
            if (ok)
            {
                Diag($"minimize: 0x{hwnd.ToInt64():X}");
                SetActiveWindow(IntPtr.Zero);
            }

            return;
        }

        await ActivateAsync(hwnd, currentTab ? -1 : tabIndex);
    }

    /// <summary>
    /// 点悬浮栏按钮的诊断日志（单独一个文件，不占 Diag 的 40 条额度）。
    /// 超过 512KB 就重开一份，免得长时间使用把文件撑大（但不会停写）。
    /// </summary>
    private static void DiagClick(string message)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "ExplorerDock.click.log");

            var info = new FileInfo(path);
            if (info.Exists && info.Length > 512 * 1024) File.Delete(path);

            File.AppendAllText(path, $"{DateTime.Now:MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 日志失败无所谓
        }
    }

    /// <summary>拖动悬停时已经激活过的按钮，避免反复抢前台。</summary>
    private (IntPtr Handle, int TabIndex) _dragHoverActivated;

    /// <summary>当前悬停着的按钮（等悬停计时器到点再激活）。</summary>
    private (IntPtr Handle, int TabIndex) _dragHoverPending;

    /// <summary>
    /// 悬停多久才把窗口呼到前台。
    ///
    /// 为什么要延迟：拖动时鼠标会在按钮之间快速划过，每个按钮都立刻抢前台的话，
    /// 桌面上的窗口就会跟着闪来闪去（用户报的"拖放悬停时窗口莫名其妙闪动"）。
    /// 停住一小会儿再呼出，跟任务栏按钮的预览延迟是同一个道理。
    /// </summary>
    private readonly DispatcherTimer _dragHoverTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(220),
    };

    /// <summary>剪贴板面板正在拖条目时锁住悬浮栏自己的鼠标交互。</summary>
    private bool _interactionLocked;

    /// <summary>
    /// 剪贴板拖动期间锁住/解锁悬浮栏的鼠标交互。
    ///
    /// 为什么需要：拖动中悬停会在任务栏那边把目标窗口提到前台，面板因此失活、
    /// 系统把鼠标捕获收走；这之后鼠标（还按着左键）飘到悬浮栏上时，
    /// 悬浮栏原本"按住在任意位置都能拖动自己"的逻辑会立刻接管 ——
    /// 结果就是拖放悬停时悬浮栏自己跑起来，拖放也乱了。
    /// 锁住期间它的几何命中测试仍然有效（悬停呼出文件夹窗口照旧能用）。
    /// </summary>
    public void SetInteractionEnabled(bool enabled)
    {
        _interactionLocked = !enabled;

        try
        {
            RootBorder.IsHitTestVisible = enabled;
        }
        catch
        {
            // 退出流程里可能已经没有这个元素了
        }
    }

    /// <summary>
    /// 拖动悬停用：屏幕坐标落在某个按钮上时，**稍等一下**再把对应窗口提到前台
    /// （和任务栏按钮悬停是同一个意思，只是这个入口在悬浮栏自己身上）。
    /// 命中返回 true。
    /// </summary>
    public bool TryActivateItemAtScreenPoint(int screenX, int screenY)
    {
        if (FindItemAtScreenPoint(screenX, screenY) is not { } visual) return false;

        var key = (visual.Handle, visual.TabIndex);
        if (_dragHoverActivated == key) return true;

        // 同一颗按钮上继续悬停：让计时器接着跑，别重启（重启就永远等不到了）
        if (_dragHoverPending == key) return true;

        _dragHoverPending = key;
        _dragHoverTimer.Stop();
        _dragHoverTimer.Start();

        return true;
    }

    /// <summary>悬停计时器到点：把悬停住的这个窗口呼到前台（已经在前面就不动它）。</summary>
    private async void OnDragHoverTimerTick()
    {
        _dragHoverTimer.Stop();

        var pending = _dragHoverPending;
        if (pending.Handle == IntPtr.Zero) return;
        if (_dragHoverActivated == pending) return;

        // 已经在前台就别再折腾一遍：SetForegroundWindow/SetFocus 会让窗口闪一下
        if (pending.TabIndex < 0)
        {
            try
            {
                if (await Host.WindowHost.IsForegroundWindowAsync(pending.Handle)) return;
            }
            catch
            {
                return;
            }
        }

        _dragHoverActivated = pending;
        Diag($"drag hover -> activate 0x{pending.Handle.ToInt64():X} tab={pending.TabIndex}");
        Activate(pending.Handle, pending.TabIndex);
    }

    /// <summary>屏幕坐标落在哪个按钮上（悬停呼出与拖放落点共用一套命中）。</summary>
    private ItemVisual? FindItemAtScreenPoint(int screenX, int screenY)
    {
        if (!IsVisible || _items.Count == 0) return null;

        foreach (var visual in _items.Values)
        {
            if (visual.Container is not FrameworkElement element) continue;
            if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0) continue;

            try
            {
                var topLeft = element.PointToScreen(new Point(0, 0));
                var bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));

                if (screenX < topLeft.X || screenX > bottomRight.X) continue;
                if (screenY < topLeft.Y || screenY > bottomRight.Y) continue;

                return visual;
            }
            catch
            {
                // 布局还没算完之类，跳过这一项
            }
        }

        return null;
    }

    /// <summary>
    /// 屏幕坐标落在哪个按钮上：拖放粘贴的落点判定。
    /// 落不到按钮上就没有目标，调用方按"什么都不做"处理。
    /// </summary>
    public bool TryGetItemAt(int screenX, int screenY, out IntPtr handle, out int tabIndex)
    {
        handle = IntPtr.Zero;
        tabIndex = -1;

        if (FindItemAtScreenPoint(screenX, screenY) is not { } visual) return false;

        handle = visual.Handle;
        tabIndex = visual.TabIndex;
        return true;
    }

    /// <summary>拖动结束/离开时清掉"悬停激活"与"待激活"的记录。</summary>
    public void ResetDragHover()
    {
        _dragHoverTimer.Stop();
        _dragHoverPending = (IntPtr.Zero, -1);
        _dragHoverActivated = (IntPtr.Zero, -1);
    }

    /// <summary>
    /// 拖着东西悬停在悬浮栏上：光标底下的那个按钮对应的窗口被呼到前台（跟 Windows 任务栏一样），
    /// 这样用户看得见自己要把内容粘到哪儿；真正的粘贴在 <see cref="Drop"/> 里做。
    ///
    /// 必须回一个"可放下"的效果：回 None 的话系统的拖放光标会变成带叉的禁止样子，
    /// 等于告诉用户"这儿不能放"。
    /// </summary>
    private void OnDockDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = WindowPaste.CanPaste(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;

        if (e.Effects == DragDropEffects.None) return;

        if (!NativeMethods.GetCursorPos(out var point)) return;

        // 没落在按钮上（把手、空白、箭头）：把待激活的取消掉，免得计时器到点后
        // 去呼出上一颗按钮的窗口
        if (!TryActivateItemAtScreenPoint(point.X, point.Y))
        {
            _dragHoverTimer.Stop();
            _dragHoverPending = (IntPtr.Zero, -1);
        }
    }

    private void Activate(IntPtr hwnd, int tabIndex = -1)
    {
        if (!NativeMethods.IsWindow(hwnd)) return;

        _ = ActivateAsync(hwnd, tabIndex);
    }

    private async Task ActivateAsync(IntPtr hwnd, int tabIndex)
    {
        bool ok;

        try
        {
            ok = await Host.WindowHost.ActivateAsync(hwnd, tabIndex);
        }
        catch
        {
            return;
        }

        Diag($"activate: target=0x{hwnd.ToInt64():X} tab={tabIndex} ok={ok} fg=0x{NativeMethods.GetForegroundWindow().ToInt64():X}");

        if (ok) SetActiveWindow(hwnd, tabIndex);
    }

    /// <summary>立刻刷新高亮，不必等下一轮轮询。</summary>
    private void SetActiveWindow(IntPtr hwnd, int tabIndex = -1)
    {
        _activeWindow = hwnd;

        foreach (var pair in _items)
        {
            bool active = pair.Key.Handle == hwnd
                && (tabIndex >= 0 ? pair.Key.TabIndex == tabIndex : pair.Value.Info.TabSelected);

            pair.Value.SetActive(active);
        }
    }

    private IntPtr EnsureOurHandle()
    {
        if (_ourHandle == IntPtr.Zero)
        {
            _ourHandle = new WindowInteropHelper(this).Handle;
        }

        return _ourHandle;
    }

    /// <summary>
    /// 悬浮栏一直置顶，所以从它沿 Z 序往下遇到的第一个"真正的应用窗口"，
    /// 就是用户点击之前正在看的那个窗口。用它来判断该切换还是该最小化。
    /// </summary>
    private bool IsFrontApplicationWindow(IntPtr target)
    {
        // 前台窗口直接就是它（或它的根窗口）：最可靠的情况。
        // Win10 上点悬浮栏不一定会把前台抢走，这时前台还是那个文件夹窗口。
        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground != IntPtr.Zero && NativeMethods.GetAncestor(foreground, NativeMethods.GA_ROOT) == target) return true;

        return FindFrontApplicationWindow(target, out _) == target;
    }

    /// <summary>
    /// 沿 Z 序从悬浮栏往下找"第一个真正的应用窗口"（也就是用户点击之前正在看的那个）。
    ///
    /// 三层跳过，缺一层都会误判：
    ///   ① 不可见窗口；
    ///   ② **本程序自己的窗口** —— 悬浮栏、阴影层、剪贴板面板、托盘菜单宿主都在这一列，
    ///      它们以前只是靠"有 owner"侥幸被跳过，不该依赖这一点；
    ///   ③ 带 WS_EX_TOOLWINDOW / WS_EX_TRANSPARENT 的窗口（各种浮条、覆盖层）。
    ///
    /// 别的窗口最后才按 owner 与 shell 类名过滤，而且"先认 target 本身"的顺序不能动：
    /// Win10 的文件资源管理器窗口带 owner，放到过滤之后就永远认不出它，
    /// 表现就是点悬浮栏只能切前台、最小化不了。
    /// target 传 IntPtr.Zero 时只做诊断用 —— 返回谁挡在最前面。
    /// </summary>
    private IntPtr FindFrontApplicationWindow(IntPtr target, out string className)
    {
        className = string.Empty;

        var handle = EnsureOurHandle();
        if (handle == IntPtr.Zero) return IntPtr.Zero;

        var current = handle;
        int guard = 0;

        while (guard++ < 300 && (current = NativeMethods.GetWindow(current, NativeMethods.GW_HWNDNEXT)) != IntPtr.Zero)
        {
            if (!NativeMethods.IsWindowVisible(current)) continue;

            NativeMethods.GetWindowThreadProcessId(current, out uint pid);
            if ((int)pid == Environment.ProcessId) continue;

            if (current == target)
            {
                className = NativeMethods.GetClassNameSafe(current);
                return current;
            }

            long extended = NativeMethods.GetWindowLongPtr(current, NativeMethods.GWL_EXSTYLE);
            if ((extended & NativeMethods.WS_EX_TOOLWINDOW) != 0) continue;
            if ((extended & NativeMethods.WS_EX_TRANSPARENT) != 0) continue;

            if (NativeMethods.GetWindow(current, NativeMethods.GW_OWNER) != IntPtr.Zero) continue;
            if (IsShellWindow(NativeMethods.GetClassNameSafe(current))) continue;

            className = NativeMethods.GetClassNameSafe(current);
            return current;
        }

        return IntPtr.Zero;
    }

    private static bool IsShellWindow(string className) => className switch
    {
        "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "Button"
            or "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow" or "ForegroundStaging"
            or "MultitaskingViewFrame" or "TaskListThumbnailWnd" or "TopLevelWindowForOverflowXamlIsland"
            or "Xaml_WindowedPopupClass" or "Shell_InputSwitchTopLevelWindow" or "EdgeUiInputTopWndClass"
            or "NarratorHelperWindow" or "ApplicationManager_DesktopShellWindow" or "SysShadow"
            or "Windows.Internal.Shell.TabProxyWindow" => true,
        _ => false,
    };

    /// <summary>
    /// 关掉一个窗口。
    ///
    /// 交给宿主执行：普通权限进程往管理员程序窗口发 WM_CLOSE 会被 UIPI 挡掉，
    /// 那就是"右键/中键关不掉其他程序"的原因。
    /// </summary>
    private static void CloseWindow(IntPtr hwnd)
    {
        Host.WindowHost.CloseWindow(hwnd);
    }

    /// <summary>关掉这个按钮所属程序的所有窗口。</summary>
    private static void CloseProcessWindows(IntPtr hwnd)
    {
        Host.WindowHost.CloseProcessWindows(hwnd);
    }

    /// <summary>
    /// 结束按钮所属程序的进程（同一个 exe 启动出来的其他独立进程一起结束）。
    ///
    /// 这是破坏性操作（未保存的内容会丢），所以先让用户确认一次。
    /// </summary>
    private static void EndProcess(ItemVisual visual)
    {
        var name = visual.Info.ProcessName;
        var label = name.Length > 0 ? name : "该程序";

        if (!Views.ConfirmDialog.Confirm(
                "结束进程",
                $"将结束所有 {label} 进程（未保存的内容会丢失）。确定吗？",
                "结束进程",
                "取消"))
        {
            return;
        }

        Host.WindowHost.KillProcesses(visual.Handle);
    }

    // ---------- 菜单 ----------

    /// <summary>
    /// 弹出菜单（所有菜单都走这里）：
    /// 1) 先收起剪贴板面板 —— 它抢了前台，会让菜单的'点别处关闭'失灵；
    /// 2) 装上兜底监听 —— 按下鼠标时指针若不在本进程窗口上，直接收菜单。
    /// </summary>
    private void OpenMenu(ContextMenu menu)
    {
        Host.HideClipboardPanel();

        var watcher = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(120),
        };

        watcher.Tick += (_, _) =>
        {
            if (!menu.IsOpen)
            {
                watcher.Stop();
                return;
            }

            // 只在按键按下的那一刻判，鼠标划过不算
            if (!NativeMethods.IsKeyDown(0x01) && !NativeMethods.IsKeyDown(0x02)) return;
            if (!NativeMethods.GetCursorPos(out var point)) return;

            var under = NativeMethods.WindowFromPoint(point);
            if (under == IntPtr.Zero) return;

            NativeMethods.GetWindowThreadProcessId(under, out uint pid);

            if ((int)pid != Environment.ProcessId)
            {
                menu.IsOpen = false;
                watcher.Stop();
            }
        };

        _menuOpen = true;
        menu.Opened += (_, _) => watcher.Start();
        menu.Closed += (_, _) =>
        {
            watcher.Stop();
            _menuOpen = false;
        };

        menu.IsOpen = true;
    }


    private void ShowItemMenu(ItemVisual visual)
    {
        var menu = new ContextMenu();

        // 文件夹窗口与其他程序窗口的文案分开：这里不再只有资源管理器
        bool explorer = visual.Info.IsExplorer;

        menu.Items.Add(MenuAction(explorer ? "切换到该文件夹" : "切换到该窗口", () => Activate(visual.Handle)));
        menu.Items.Add(MenuAction("最小化窗口", () =>
        {
            if (NativeMethods.IsWindow(visual.Handle) && !NativeMethods.IsIconic(visual.Handle))
            {
                _ = Host.WindowHost.MinimizeAsync(visual.Handle);
            }
        }));
        menu.Items.Add(MenuSeparator());

        var copy = MenuAction("复制文件夹路径", () =>
        {
            var path = visual.Info.LocationPath;
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                Clipboard.SetText(path);
            }
            catch
            {
                // 剪贴板被占用，忽略
            }
        });
        copy.IsEnabled = explorer && !string.IsNullOrWhiteSpace(visual.Info.LocationPath);
        menu.Items.Add(copy);

        menu.Items.Add(MenuSeparator());
        menu.Items.Add(MenuAction("关闭这个窗口", () => CloseWindow(visual.Handle)));

        // 文件夹窗口：把那一个程序的所有窗口关掉（效果就是"关闭所有文件夹窗口"）；
        // 其他程序：直接结束进程 —— 同一个 exe 启动出来的多个独立进程会一起结束
        if (explorer)
        {
            menu.Items.Add(MenuAction("关闭该程序所有窗口", () => CloseProcessWindows(visual.Handle)));
        }
        else
        {
            menu.Items.Add(MenuAction("结束进程", () => EndProcess(visual)));
        }

        menu.PlacementTarget = visual.Container;
        OpenMenu(menu);
    }

    private void ShowMenu()
    {
        var menu = BuildAppMenu();

        // 跟着鼠标弹：贴边或靠近屏幕边缘时，按窗口定位会被挤出屏幕、还会被裁掉
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;

        OpenMenu(menu);
    }

    /// <summary>托盘右键用：弹出与悬浮栏完全相同的深色菜单。</summary>
    public void ShowAppMenuAtMouse()
    {
        if (!IsVisible) Show();
        ShowMenu();
    }

    private Window? _trayMenuHost;

    /// <summary>
    /// 托盘右键的菜单：用一个贴在鼠标位置、可被激活的宿主窗口来承载，
    /// 而不是让菜单孤零零地挂在悬浮栏上 ——
    /// 之前那样在托盘右键时悬浮栏不是前台窗口，菜单拿不到焦点，
    /// 就判断不出"点击落在菜单外"，于是关不掉。
    /// </summary>
    public void ShowTrayMenu()
    {
        if (!NativeMethods.GetCursorPos(out var cursor)) return;

        if (_trayMenuHost is null)
        {
            _trayMenuHost = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = true,
                Topmost = true,
                Width = 1,
                Height = 1,
                // 先建在屏幕内：建在 (-32000,-32000) 这种屏幕外位置时，WPF 给窗口的
                // 初始 DPI 会退成 96，之后弹出的菜单按错误 DPI 渲染、被 DWM 放大 ——
                // 表现就是"一级菜单比二级菜单大一号还发虚"（二级菜单在正确的 DPI 上下文里）。
                // 反正紧接着就会 SetWindowPos 到光标位置，这里只是给窗口一个正常的出生点。
                Left = 0,
                Top = 0,
                Title = "ExplorerDock",
            };

            _trayMenuHost.Closed += (_, _) => _trayMenuHost = null;
            _trayMenuHost.Show();
        }

        // 用物理坐标直接摆位，绕开 DPI 逻辑单位换算
        var handle = new WindowInteropHelper(_trayMenuHost).Handle;
        NativeMethods.SetWindowPos(
            handle,
            NativeMethods.HWND_TOPMOST,
            cursor.X,
            cursor.Y,
            1,
            1,
            NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOACTIVATE);

        _trayMenuHost.Activate();

        var menu = BuildAppMenu();
        menu.PlacementTarget = _trayMenuHost;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private ContextMenu BuildAppMenu()
    {
        var menu = new ContextMenu();

        // 设置项多到一屏放不下，所以按用途分成几个一级项，组内设置项进各自的二级菜单
        menu.Items.Add(MenuGroup(
            "接管窗口",
            CheckItem("接管任务栏按钮", App.Settings.TakeoverEnabled, Host.SetTakeover),
            CheckItem("接管文件资源管理器", App.Settings.TakeoverExplorer, Host.SetExplorerTakeover),
            CheckItem("自动接管多窗口程序", App.Settings.AutoTakeoverMultiWindow, Host.SetAutoTakeoverMultiWindow),
            MenuAction("接管指定程序…", Host.OpenProcessPicker)));

        // 合并范围三项互斥：点完统一刷新一遍勾选状态
        MenuItem? groupNone = null;
        MenuItem? groupTakeover = null;
        MenuItem? groupAll = null;

        groupNone = CheckItem(
            "合并范围：不合并",
            App.Settings.AltTabGroupScope == AltTabGroupMode.None,
            _ => SelectGroupScope(AltTabGroupMode.None));

        groupTakeover = CheckItem(
            "合并范围：只合并悬浮栏接管的程序",
            App.Settings.AltTabGroupScope == AltTabGroupMode.TakeoverOnly,
            _ => SelectGroupScope(AltTabGroupMode.TakeoverOnly));

        groupAll = CheckItem(
            "合并范围：合并全部同名进程窗口",
            App.Settings.AltTabGroupScope == AltTabGroupMode.AllProcesses,
            _ => SelectGroupScope(AltTabGroupMode.AllProcesses));

        menu.Items.Add(MenuGroup(
            "Alt+Tab 切换",
            CheckItem("接管 Alt+Tab 切换", App.Settings.AltTabTakeover, Host.SetAltTabTakeover),
            CheckItem("全屏应用时让系统处理 Alt+Tab", App.Settings.AltTabFullscreenPassthrough, Host.SetAltTabFullscreenPassthrough),
            CheckItem("鼠标悬停切换选中", App.Settings.AltTabMouseHoverSelect, Host.SetAltTabMouseHoverSelect),
            MenuSeparator(),
            groupNone,
            groupTakeover,
            groupAll));

        void SelectGroupScope(AltTabGroupMode mode)
        {
            Host.SetAltTabGroupScope(mode);

            if (groupNone is not null) groupNone.IsChecked = App.Settings.AltTabGroupScope == AltTabGroupMode.None;
            if (groupTakeover is not null) groupTakeover.IsChecked = App.Settings.AltTabGroupScope == AltTabGroupMode.TakeoverOnly;
            if (groupAll is not null) groupAll.IsChecked = App.Settings.AltTabGroupScope == AltTabGroupMode.AllProcesses;
        }

        menu.Items.Add(MenuGroup(
            "剪贴板（Win+V）",
            CheckItem("启用剪贴板历史", App.Settings.ClipboardEnabled, Host.SetClipboardEnabled),
            CheckItem("接管 Win+V 剪贴板", App.Settings.ClipboardTakeover, Host.SetClipboardTakeover),
            MenuAction("打开剪贴板历史", Host.ToggleClipboardPanel),
            MenuAction("剪贴板设置…", Host.OpenClipboardSettings),
            MenuAction("清空剪贴板历史", Host.ClearClipboardHistory)));

        // 布局两项互斥：WPF 的 IsCheckable 会自己翻转，点完统一刷新
        MenuItem? layoutBanner = null;
        MenuItem? layoutStack = null;

        layoutBanner = CheckItem(
            "布局：横幅（每个程序一行）",
            App.Settings.Layout == DockLayout.Banner,
            _ => SelectLayout(DockLayout.Banner));

        layoutStack = CheckItem(
            "布局：堆叠（竖着一列）",
            App.Settings.Layout == DockLayout.Stack,
            _ => SelectLayout(DockLayout.Stack));

        menu.Items.Add(MenuGroup(
            "悬浮栏",
            // 这一项随状态换文案，隐藏之后还能从同一个位置再点回来
            MenuAction(
                App.Settings.ShowDock ? "隐藏悬浮栏" : "显示悬浮栏",
                () => Host.SetShowDock(!App.Settings.ShowDock)),
            CheckItem("没有窗口时自动隐藏", App.Settings.HideWhenEmpty, Host.SetHideWhenEmpty),
            CheckItem("显示完整标题", App.Settings.ShowFullTitle, v =>
            {
                App.Settings.ShowFullTitle = v;
                App.Settings.Save();
                Host.RebuildDockItems();
            }),
            MenuSeparator(),
            // 居中与锁定放在这里，而不是贴边设置窗里：它们管的是"栏怎么摆"，
            // 跟贴边那三个数值不是一回事
            CheckItem("居中模式", App.Settings.CenterOnScreen, v =>
            {
                App.Settings.CenterOnScreen = v;
                App.Settings.Save();
                ApplyCentering();
            }),
            CheckItem("锁定位置", App.Settings.DockLocked, v =>
            {
                App.Settings.DockLocked = v;
                App.Settings.Save();
            }),
            MenuSeparator(),
            layoutBanner,
            layoutStack,
            MenuSeparator(),
            CheckItem("贴边自动隐藏", App.Settings.EdgeAutoHide, Host.SetEdgeAutoHide),
            MenuAction("贴边隐藏设置…", Host.OpenEdgeHideSettings),
            MenuAction("回到屏幕顶部居中", ResetPosition)));

        void SelectLayout(DockLayout layout)
        {
            Host.SetDockLayout(layout);

            if (layoutBanner is not null) layoutBanner.IsChecked = App.Settings.Layout == DockLayout.Banner;
            if (layoutStack is not null) layoutStack.IsChecked = App.Settings.Layout == DockLayout.Stack;
        }

        // 主题四项必须互斥：WPF 的 IsCheckable 会自己翻转勾选，所以点完要统一刷新一遍
        MenuItem? themeAuto = null;
        MenuItem? themeDark = null;
        MenuItem? themeLight = null;
        MenuItem? themeCustom = null;

        themeAuto = CheckItem("主题：跟随系统", App.Settings.Theme == DockTheme.Auto, _ => SelectTheme(DockTheme.Auto));
        themeDark = CheckItem("主题：深色", App.Settings.Theme == DockTheme.Dark, _ => SelectTheme(DockTheme.Dark));
        themeLight = CheckItem("主题：浅色", App.Settings.Theme == DockTheme.Light, _ => SelectTheme(DockTheme.Light));
        themeCustom = CheckItem("主题：自定义", App.Settings.Theme == DockTheme.Custom, _ => SelectTheme(DockTheme.Custom));

        menu.Items.Add(MenuGroup(
            "外观",
            themeAuto,
            themeDark,
            themeLight,
            themeCustom,
            MenuSeparator(),
            MenuAction("自定义主题设置…", Host.OpenThemeEditor)));

        void SelectTheme(DockTheme theme)
        {
            Host.SetTheme(theme);

            if (themeAuto is not null) themeAuto.IsChecked = App.Settings.Theme == DockTheme.Auto;
            if (themeDark is not null) themeDark.IsChecked = App.Settings.Theme == DockTheme.Dark;
            if (themeLight is not null) themeLight.IsChecked = App.Settings.Theme == DockTheme.Light;
            if (themeCustom is not null) themeCustom.IsChecked = App.Settings.Theme == DockTheme.Custom;
        }

        menu.Items.Add(MenuGroup(
            "启动与权限",
            CheckItem("开机自动启动", App.Settings.RunAtStartup, Host.SetRunAtStartup),
            CheckItem("以管理员身份运行", App.Settings.RunElevated, enabled =>
            {
                // 取消勾选是"降权"，会丢掉对管理员程序（不少游戏）的接管能力，先说清楚再动手
                if (!enabled && App.IsElevated && !App.ConfirmElevatedOff()) return;

                Host.SetRunElevated(enabled);
            })));

        menu.Items.Add(MenuGroup(
            "维护",
            MenuAction("设置向导…", Host.OpenSetupWizard),
            MenuAction("检查更新", Host.OpenUpdateWindow),
            MenuAction("查看日志", Host.OpenLogs),
            MenuAction("重启资源管理器", App.RestartExplorer)));

        menu.Items.Add(MenuAction("使用说明", Host.OpenHelp));

        menu.Items.Add(MenuSeparator());
        menu.Items.Add(MenuAction("退出 ExplorerDock", Host.ExitApp));

        return menu;
    }

    /// <summary>菜单分隔线：系统默认那条又偏右又贴边，这里换成左右对称的细线。</summary>
    private static Separator MenuSeparator()
    {
        var separator = new Separator
        {
            Margin = new Thickness(10, 4, 10, 4),
            Height = 1,
            Background = Host.Resources["DockMenuSeparator"] as Brush ?? Brushes.Gray,
        };

        var template = new ControlTemplate(typeof(Separator));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(HeightProperty, 1.0);
        border.SetValue(BackgroundProperty, new TemplateBindingExtension(Separator.BackgroundProperty));
        template.VisualTree = border;
        separator.Template = template;

        return separator;
    }

    /// <summary>
    /// 一级分组菜单：设置项多到一屏放不下，所以每个分组做成一个一级项，组内的设置进它的二级菜单。
    /// </summary>
    private static MenuItem MenuGroup(string header, params object[] children)
    {
        var group = new MenuItem { Header = header };

        foreach (var child in children) group.Items.Add(child);

        return group;
    }

    private static MenuItem CheckItem(string header, bool isChecked, Action<bool> onChange)
    {
        var item = new MenuItem
        {
            Header = header,
            IsCheckable = true,
            IsChecked = isChecked,
            StaysOpenOnClick = true,
        };

        item.Click += (_, _) => onChange(item.IsChecked);
        return item;
    }

    private static MenuItem MenuAction(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    // ---------- 单项控件 ----------

    private sealed class ItemVisual
    {
        private readonly Brush _hover;
        private readonly Brush _active;
        private readonly Brush _activeBorder;
        private readonly Brush _text;
        private readonly Brush _onActiveText;
        private readonly Brush _onHoverText;
        private readonly Func<ExplorerWindowInfo, object> _tooltipFactory;
        private bool _hovering;
        private bool _isActive;
        private string _tooltipKey = string.Empty;

        public ItemVisual(
            Border container,
            Image icon,
            TextBlock label,
            Brush hover,
            Brush active,
            Brush activeBorder,
            Brush text,
            Brush onActiveText,
            Brush onHoverText,
            Func<ExplorerWindowInfo, object> tooltipFactory)
        {
            Container = container;
            Icon = icon;
            Label = label;
            _hover = hover;
            _active = active;
            _activeBorder = activeBorder;
            _text = text;
            _onActiveText = onActiveText;
            _onHoverText = onHoverText;
            _tooltipFactory = tooltipFactory;
        }

        public Border Container { get; }
        public Image Icon { get; }
        public TextBlock Label { get; }
        public IntPtr Handle { get; private set; }

        /// <summary>这个按钮代表窗口里的第几个标签页；-1 表示整个窗口。</summary>
        public int TabIndex { get; private set; } = -1;

        public ExplorerWindowInfo Info { get; private set; } = new();

        public void Update(ExplorerWindowInfo info, bool isActive)
        {
            Info = info;
            Handle = info.Handle;
            TabIndex = info.TabIndex;
            _isActive = isActive;

            if (Label.Text != info.Title) Label.Text = info.Title;
            if (!ReferenceEquals(Icon.Source, info.Icon)) Icon.Source = info.Icon;

            // 标题或路径变了才重建气泡，别每轮轮询都重造控件
            var key = info.Title + "\u0001" + info.LocationPath;
            if (key != _tooltipKey)
            {
                _tooltipKey = key;
                Container.ToolTip = _tooltipFactory(info);
            }

            Refresh();
        }

        public void SetHover(bool value)
        {
            _hovering = value;
            Refresh();
        }

        public void SetActive(bool value)
        {
            _isActive = value;
            Refresh();
        }

        private void Refresh()
        {
            // 高亮块只改背景：背景与描边同色时圆角会画两遍，边缘会显得残缺
            if (_isActive)
            {
                Container.Background = _active;
                Container.BorderBrush = Brushes.Transparent;
                Label.Foreground = _onActiveText;
                return;
            }

            if (_hovering)
            {
                Container.Background = _hover;
                Container.BorderBrush = Brushes.Transparent;
                Label.Foreground = _onHoverText;
                return;
            }

            Container.Background = Brushes.Transparent;
            Container.BorderBrush = Brushes.Transparent;
            Label.Foreground = _text;
        }
    }
}





