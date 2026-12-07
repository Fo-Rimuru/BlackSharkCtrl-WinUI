using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace BlackShark
{
    /// <summary>
    /// 黑鲨 BRB02 散热页（WinUI 3 版）。
    /// 复用 WinForms 版的设备协议层（BlackSharkDevice / HidNative）与温度采集（TemperatureSource），
    /// 界面用 WinUI 3 重画：状态卡片、模式控制条、温度-转速曲线、底部日志。
    /// </summary>
    public sealed partial class MainWindow : Window
    {
        // ── 设备 / 传感器（协议层原样复用） ──
        readonly BlackSharkDevice _device = new BlackSharkDevice();
        readonly TemperatureSource _temps = new TemperatureSource();

        readonly DispatcherQueue _ui;
        readonly Config _config;
        ApiServer _api;
        TrayIcon _tray;
        bool _reallyExit;

        // ── 界面状态 ──
        DispatcherTimer _timer;
        bool _ready;
        bool _suppressUiEvents;
        int _sourceMode;                 // 0=CPU 1=GPU 2=两者取高
        byte _gear = 4;

        // ── 采集数据（后台线程写，UI 线程读；float/int 读写在 32/64 位上原子） ──
        volatile bool _tempBusy;
        volatile bool _lhmRetrying;
        volatile float _cpuTemp;
        volatile float _gpuTemp;
        volatile float _gpuHot;
        volatile float _cpuLoad;
        // 顶部「更多参数」第二行用的指标
        volatile float _cpuPower;
        volatile float _gpuPower;
        volatile float _gpuLoad;
        volatile float _memPercent;

        // ── 控制状态 ──
        readonly object _ctlLock = new object();
        readonly List<float> _tempHistory = new List<float>();
        volatile bool _connecting;
        volatile bool _writing;
        DateTime _lastReconnect = DateTime.MinValue;
        int _reconnectDelay = 8;
        DateTime _connectedAt = DateTime.MinValue;
        int _lastSentRpm = -1;
        DateTime _lastWrite = DateTime.MinValue;
        // 保活写入的日志限流：保活按 ~1 秒一次下发，但日志只记首次和每 30 秒一次，
        // 否则 app.log 会被每秒一条刷满（1MB 滚动下历史只剩几小时）。
        DateTime _lastKeepAliveLog = DateTime.MinValue;
        int _keepAliveCount;
        int _rpmNow;
        int _targetRpm = -1;
        float _smoothTemp;

        // 动画总开关：为 false 时所有动效直接到位（对应系统「动画效果」关闭）
        bool _animationsEnabled = true;

        // 是否为「开机自启」拉起：只有带 --minimized 参数启动时才收进托盘，
        // 手动双击 / 其他程序拉起时正常显示窗口
        bool _launchedAtLogon;

        // 顶部卡片液态玻璃光斑半径（像素，正圆）
        double _glowRadiusPx = 120;

        static readonly Color CRed = Color.FromArgb(255, 0xFF, 0x6B, 0x6B);
        static readonly Color CGreen = Color.FromArgb(255, 0x30, 0xD1, 0x58);   // 与 GPU 负载低档同色
        static readonly Color CAmber = Color.FromArgb(255, 0xE8, 0xB3, 0x39);

        public MainWindow()
        {
            _ui = DispatcherQueue.GetForCurrentThread();
            _launchedAtLogon = Array.Exists(Environment.GetCommandLineArgs(),
                a => string.Equals(a, SettingsPanel.AutoStartArg, StringComparison.OrdinalIgnoreCase));

            Config cfg = null;
            try { cfg = Config.Load(SafeConfigPath()); } catch { }
            _config = cfg ?? new Config();

            InitializeComponent();
            CrashStep("after InitializeComponent");

            // 动画开关：跟随 系统设置 > 辅助功能 > 视觉效果 > 动画效果
            RefreshAnimationPreference();
            Activated += delegate { RefreshAnimationPreference(); };

            // 设置窗口 / 任务栏图标（默认是系统通用图标）
            string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            try
            {
                if (System.IO.File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
            }
            catch { }

            // 标题栏深色（RequestedTheme=Dark 在部分启动时序下不生效，这里显式设置）
            try
            {
                Microsoft.UI.Windowing.AppWindowTitleBar tb = AppWindow.TitleBar;
                Windows.UI.Color bg = Windows.UI.Color.FromArgb(255, 0x14, 0x14, 0x16);
                Windows.UI.Color fg = Windows.UI.Color.FromArgb(255, 0xE9, 0xE9, 0xEE);
                tb.BackgroundColor = bg;
                tb.InactiveBackgroundColor = bg;
                tb.ButtonBackgroundColor = bg;
                tb.ButtonInactiveBackgroundColor = bg;
                tb.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(255, 0x2C, 0x2C, 0x31);
                tb.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(255, 0x3C, 0x3C, 0x44);
                tb.ButtonForegroundColor = fg;
                tb.ButtonHoverForegroundColor = fg;
                tb.ButtonPressedForegroundColor = fg;
                tb.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(255, 0x8B, 0x8B, 0x94);
            }
            catch { }

            // 托盘图标（Win32 Shell_NotifyIcon）
            try
            {
                IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                _tray = new TrayIcon();
                _tray.ShowWindowAction = delegate
                {
                    try { _tray.ShowWindow(); Activate(); } catch { }
                };
                _tray.ExitAction = delegate
                {
                    _reallyExit = true;
                    try { Close(); } catch { }
                };
                if (System.IO.File.Exists(iconPath))
                    _tray.Install(hwnd, iconPath, "黑鲨 BRB02 散热控制台");

                // 点关闭按钮时收进托盘而不是退出
                AppWindow.Closing += delegate(Microsoft.UI.Windowing.AppWindow sender,
                                              Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
                {
                    if (_reallyExit) return;
                    // 托盘图标没装上时不能"隐身"：直接允许关闭，否则窗口消失又没有托盘可恢复
                    if (_tray == null || !_tray.IsInstalled) return;
                    args.Cancel = true;
                    try { _tray.HideWindow(); } catch { }
                };
            }
            catch { }

            CrashStep("after tray block, installed=" + (_tray != null && _tray.IsInstalled));

            LoadConfigToUi();
            CrashStep("after LoadConfigToUi");

            Curve.Curve = _config.Curve;
            Curve.CurveChanged += delegate
            {
                _config.Curve.Normalize();
                try { _config.Save(SafeConfigPath()); } catch { }
                _lastSentRpm = -1;
                AppendLog("曲线已更新并保存（" + _config.Curve.Count + " 个控制点）");
                // 智能变频下曲线改动立即生效（不再需要点"应用"）
                if (AutoRadio.IsChecked == true && _device.IsOpen)
                {
                    _lastWrite = DateTime.MinValue;
                    RunAutoControl();
                }
            };

            // 子页面注入设备与日志回调
            HostLighting.Device = _device;
            HostLighting.Cfg = _config;
            HostLighting.Log = AppendLog;

            // 设备协议层的日志（连接/枚举/写入失败原因）也进日志面板与文件，便于排障
            _device.Log += delegate(string msg) { try { AppendLog(msg); } catch { } };
            StartDeviceWatcher();   // 热插拔感知：设备插入/移除后立即重连，而不是只靠 8 秒轮询

            HostScreen.Device = _device;
            HostScreen.Cfg = _config;
            HostScreen.Log = AppendLog;
            try { HostScreen.OwnerHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this); } catch { }
            HostScreen.UploadStateChanged = delegate(bool up) { _uploadInProgress = up; };

            HostSettings.Device = _device;
            HostSettings.Cfg = _config;
            HostSettings.Log = AppendLog;
            HostSettings.OnTuningChanged = delegate { AppendLog("调速参数已更新并保存"); };
            HostSettings.OnGlowRadiusChanged = delegate
            {
                _glowRadiusPx = _config.GlowRadiusPx;
                ApplyGlowRadius();
            };
            _glowRadiusPx = _config.GlowRadiusPx;

            ShowPage("cooling");

            // 卡片悬停微动效（系统关闭动画时不注册）
            AttachCardHover();
            // 顶部整块区域的指针径向高光（跨卡片联动）
            AttachCardGlow();

            // 导航指示条要等布局完成才能量到按钮的真实位置
            if (NavHost != null)
            {
                NavHost.Loaded += delegate
                {
                    Color c1, c2;
                    NavAccent(_activeTag, out c1, out c2);
                    MoveNavIndicator(_activeNavBtn, c1, c2);
                };
            }

            AppendLog(_animationsEnabled
                ? "动效：已启用（跟随系统「动画效果」设置）"
                : "动效：已关闭（系统「动画效果」为关，所有动画直接到位）");

            // 本地 API（端口与 WinForms 版错开，避免两个版本同时运行时抢端口）
            StartApiWithRetry();
            CrashStep("api started=" + (_api != null && _api.IsRunning));

            Closed += OnWindowClosed;

            // 后台探一次权限状态（不影响启动）
            InitPermissionBadge();

            // 消息循环起来之后再连接，避免在构造函数里阻塞
            _ready = true;
            CrashStep("ready=true");
            _ui.TryEnqueue(() =>
            {
                AppendLog("界面已就绪，正在搜索 BRB02 设备…");
                ConnectAsync();
                StartTimer();
            });

            // 开机自启时程序可能在 Explorer/托盘/端口就绪前就启动，这里延迟自愈一次
            _ui.TryEnqueue(async delegate
            {
                await Task.Delay(4000);
                CrashStep("selfheal timer fired");
                try { if (System.IO.File.Exists(iconPath)) AppWindow.SetIcon(iconPath); } catch { }
                try { if (_tray == null || !_tray.IsInstalled) { IntPtr h = WinRT.Interop.WindowNative.GetWindowHandle(this); if (_tray == null) _tray = new TrayIcon(); _tray.ShowWindowAction = delegate { try { _tray.ShowWindow(); Activate(); } catch { } }; _tray.ExitAction = delegate { _reallyExit = true; try { Close(); } catch { } }; if (System.IO.File.Exists(iconPath)) _tray.Install(h, iconPath, "黑鲨 BRB02 散热控制台"); } } catch { }
                // 托盘仍失败时每 30 秒重试（Explorer/托盘窗口可能在登录后很久才就绪）
                try { if (_tray != null && !_tray.IsInstalled) RetryTrayInstall(); } catch { }
                // 托盘就绪后，开机自启场景补一次"收进托盘"（首次托盘失败时窗口是可见的）
                try
                {
                    if (_launchedAtLogon && _config.StartMinimized && _tray != null && _tray.IsInstalled)
                        HideToTray();
                }
                catch { }
                // 旧版本计划任务没有 --minimized 参数，自愈重建一次（放到后台，避免 UI 线程被 schtasks 阻塞）
                try { Task.Run(() => SettingsPanel.EnsureTaskArguments()); } catch { }
            });

            // 开机自启场景由 App.OnLaunched 在窗口显示后立即调用 HideToTray()
            if (_launchedAtLogon && _config.StartMinimized)
                AppendLog("以开机自启方式启动，收进托盘");
        }

        // ── 开机自启相关 ──
        public bool LaunchedAtLogon { get { return _launchedAtLogon; } }

        Windows.Devices.Enumeration.DeviceWatcher _usbWatcher;

        /// <summary>
        /// 监听 HID 设备集合变化（插入/移除）：设备插拔后立即尝试连接，
        /// 而不是只依赖 8 秒盲轮询（盲轮询在设备被移除后永远不会成功，只会刷日志）。
        /// </summary>
        void StartDeviceWatcher()
        {
            if (_usbWatcher != null) return;
            try
            {
                string aqs = "System.Devices.InterfaceClassGuid:=\"4d1e55b2-f16f-11cf-88cb-001111000030\"";
                _usbWatcher = Windows.Devices.Enumeration.DeviceInformation.CreateWatcher(aqs);
                _usbWatcher.Added += delegate { _ui.TryEnqueue(delegate { try { if (!_device.IsOpen) ConnectAsync(); } catch { } }); };
                _usbWatcher.Removed += delegate { _ui.TryEnqueue(delegate { try { if (_device.IsOpen) { _device.Close(); _lastReconnect = DateTime.MinValue; } } catch { } }); };
                _usbWatcher.Start();
            }
            catch { }
        }

        /// <summary>是否应以「收进托盘」方式启动（仅开机自启 + 配置允许 + 托盘真的装上了）。
        /// 托盘没装上还隐藏窗口会导致"窗口和托盘一起消失"，所以必须以 IsInstalled 为准。</summary>
        public bool ShouldStartHidden
        {
            get { return _launchedAtLogon && _config.StartMinimized && _tray != null && _tray.IsInstalled; }
        }

        /// <summary>收进托盘；延迟再隐藏一次，兜底 Explorer/托盘未就绪的开机场景。</summary>
        public void HideToTray()
        {
            try { if (_tray != null) _tray.HideWindow(); } catch { }
            _ui.TryEnqueue(async delegate
            {
                await Task.Delay(1500);
                try { if (_tray != null) _tray.HideWindow(); } catch { }
            });
        }

        int _trayRetry;

        /// <summary>托盘安装失败后每 30 秒重试一次（最多 5 次），Explorer 就绪后即可成功；
        /// 成功后若处于开机自启场景，补一次"收进托盘"。</summary>
        void RetryTrayInstall()
        {
            if (_tray == null || _tray.IsInstalled || _trayRetry >= 5) return;
            _trayRetry++;
            string iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            DispatcherTimer timer = new DispatcherTimer();
            timer.Interval = TimeSpan.FromSeconds(30);
            timer.Tick += delegate
            {
                timer.Stop();
                try
                {
                    if (_tray.IsInstalled) return;
                    IntPtr h = WinRT.Interop.WindowNative.GetWindowHandle(this);
                    if (System.IO.File.Exists(iconPath))
                        _tray.Install(h, iconPath, "黑鲨 BRB02 散热控制台");
                    if (_tray.IsInstalled)
                    {
                        CrashStep("tray retried ok after " + _trayRetry + " tries");
                        if (_launchedAtLogon && _config.StartMinimized) HideToTray();
                    }
                    else RetryTrayInstall();
                }
                catch { }
            };
            timer.Start();
        }

        // ══════════════════════════════════════════════════════
        //  页面导航
        // ══════════════════════════════════════════════════════

        // ── 「更多参数」第二行：展开 / 收起（高度 + 淡入淡出 + 箭头旋转） ──
        bool _extraOpen;
        const int ExtraAnimMs = 220;

        void OnToggleExtra(object sender, RoutedEventArgs e)
        {
            SetExtraOpen(!_extraOpen);
        }

        void SetExtraOpen(bool open)
        {
            try
            {
                if (ExtraClip == null || ExtraRow == null) return;
                _extraOpen = open;

                if (ExpandBtn != null)
                    ToolTipService.SetToolTip(ExpandBtn, open ? "收起更多参数" : "展开更多参数");

                // 无动画模式：直接到位
                if (!_animationsEnabled)
                {
                    ExtraClip.Height = double.NaN;
                    ExtraRow.Opacity = 1;
                    ExtraClip.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                    if (ExpandChevron != null) ExpandChevron.Angle = open ? 180 : 0;
                    return;
                }

                if (open)
                {
                    ExtraClip.Visibility = Visibility.Visible;
                    // 先按「自然高度」排一次版拿到真实高度，再收敛到 0 开始做高度动画。
                    // 两次布局在同一个 UI 线程轮次里完成，中间不会渲染，所以看不到闪烁。
                    ExtraClip.Height = double.NaN;
                    ExtraClip.UpdateLayout();
                    double natural = ExtraClip.ActualHeight > 0 ? ExtraClip.ActualHeight : ExtraRow.ActualHeight;
                    if (natural <= 0) natural = 72;
                    ExtraClip.Height = 0;
                    ExtraClip.UpdateLayout();
                    AnimateExtraRow(0, natural, true);
                }
                else
                {
                    double from = ExtraClip.ActualHeight;
                    if (from <= 0) { ExtraClip.Visibility = Visibility.Collapsed; return; }
                    AnimateExtraRow(from, 0, false);
                }

                AnimateChevron(open ? 180 : 0);
            }
            catch { }
        }

        void AnimateExtraRow(double from, double to, bool open)
        {
            Storyboard sb = new Storyboard();

            DoubleAnimation h = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(ExtraAnimMs)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                // Height 属于布局属性，必须显式允许依赖动画，否则动画不会执行
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(h, ExtraClip);
            Storyboard.SetTargetProperty(h, "Height");
            sb.Children.Add(h);

            DoubleAnimation o = new DoubleAnimation
            {
                From = open ? 0 : 1,
                To = open ? 1 : 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(open ? ExtraAnimMs : ExtraAnimMs * 0.7)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(o, ExtraRow);
            Storyboard.SetTargetProperty(o, "Opacity");
            sb.Children.Add(o);

            sb.Completed += delegate
            {
                try
                {
                    // 动画结束回到自动高度：窗口缩放 / 字体放大时不会把卡片截断
                    ExtraClip.Height = double.NaN;
                    ExtraRow.Opacity = 1;
                    if (!open) ExtraClip.Visibility = Visibility.Collapsed;
                }
                catch { }
            };
            sb.Begin();
        }

        void AnimateChevron(double angle)
        {
            if (ExpandChevron == null) return;
            try
            {
                if (!_animationsEnabled)
                {
                    ExpandChevron.Angle = angle;
                    return;
                }

                Storyboard sb = new Storyboard();
                DoubleAnimation a = new DoubleAnimation
                {
                    To = angle,
                    Duration = new Duration(TimeSpan.FromMilliseconds(ExtraAnimMs)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(a, ExpandChevron);
                Storyboard.SetTargetProperty(a, "Angle");
                sb.Children.Add(a);
                sb.Begin();
            }
            catch { }
        }

        // ══════════════════════════════════════════════════════
        //  数字热力配色：低于最高阈值时 绿→黄→橙 连续渐变，到达最高阈值变红
        // ══════════════════════════════════════════════════════
        const int PalCpuTemp = 0, PalGpuTemp = 1, PalRpm = 2, PalCpuPower = 3,
                  PalGpuPower = 4, PalCpuLoad = 5, PalGpuLoad = 6, PalMem = 7;

        static Color Hx(uint rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

        // 每组 4 个转折点（At=刻度值，C=该刻度颜色）；刻度阈值按 13 代酷睿 i9 + RTX 40 系笔记本 + BRB02 设定
        static readonly (double At, Color C)[][] Palettes =
        {
            new[] { (45.0, Hx(0x30D158)), (60.0, Hx(0xFFD60A)), (75.0, Hx(0xFF9F0A)), (85.0, Hx(0xFF453A)) }, // CPU 温度
            new[] { (40.0, Hx(0x30D158)), (55.0, Hx(0xFFD60A)), (70.0, Hx(0xFF9F0A)), (82.0, Hx(0xFF453A)) }, // GPU 温度
            new[] { (1500.0, Hx(0x30D158)), (2200.0, Hx(0xFFD60A)), (3000.0, Hx(0xFF9F0A)), (3800.0, Hx(0xFF453A)) }, // 转速
            new[] { (35.0, Hx(0x30D158)), (60.0, Hx(0xFFD60A)), (95.0, Hx(0xFF9F0A)), (140.0, Hx(0xFF453A)) }, // CPU 功率
            new[] { (50.0, Hx(0x30D158)), (90.0, Hx(0xFFD60A)), (130.0, Hx(0xFF9F0A)), (165.0, Hx(0xFF453A)) }, // GPU 功率
            new[] { (30.0, Hx(0x30D158)), (55.0, Hx(0xFFD60A)), (80.0, Hx(0xFF9F0A)), (95.0, Hx(0xFF453A)) }, // CPU 负载
            new[] { (20.0, Hx(0x30D158)), (50.0, Hx(0xFFD60A)), (80.0, Hx(0xFF9F0A)), (95.0, Hx(0xFF453A)) }, // GPU 负载
            new[] { (50.0, Hx(0x30D158)), (70.0, Hx(0xFFD60A)), (85.0, Hx(0xFF9F0A)), (92.0, Hx(0xFF453A)) }, // 内存
        };

        // 按「色带序号 + 量化后的整数值」缓存 Brush，避免每帧新建
        static readonly Dictionary<int, SolidColorBrush> _heatCache = new Dictionary<int, SolidColorBrush>();
        static readonly SolidColorBrush _heatOff = new SolidColorBrush(Color.FromArgb(255, 0x8B, 0x8B, 0x94));

        /// <summary>按色带取渐变颜色；v&lt;=0（无数据）返回灰色。</summary>
        static SolidColorBrush Heat(double v, int palette)
        {
            if (v <= 0) return _heatOff;
            int q = (int)Math.Round(v);
            int key = palette * 100000 + q;
            if (_heatCache.TryGetValue(key, out SolidColorBrush hit)) return hit;

            (double At, Color C)[] stops = Palettes[palette];
            Color c = stops[stops.Length - 1].C;
            if (q <= stops[0].At)
            {
                c = stops[0].C;
            }
            else if (q < stops[stops.Length - 1].At)
            {
                for (int i = 1; i < stops.Length; i++)
                {
                    if (q > stops[i].At) continue;
                    (double At, Color C) lo = stops[i - 1], hi = stops[i];
                    double t = (q - lo.At) / (hi.At - lo.At);
                    c = Color.FromArgb(255,
                        (byte)Math.Round(lo.C.R + (hi.C.R - lo.C.R) * t),
                        (byte)Math.Round(lo.C.G + (hi.C.G - lo.C.G) * t),
                        (byte)Math.Round(lo.C.B + (hi.C.B - lo.C.B) * t));
                    break;
                }
            }

            SolidColorBrush brush = new SolidColorBrush(c);
            _heatCache[key] = brush;
            return brush;
        }

        /// <summary>刷新「更多参数」第二行目标值；文本与配色统一由 50ms 补间动画刷新，保证与第一行同样平滑。</summary>
        void UpdateExtraReadouts()
        {
            bool lhm = _temps.IsOpen;
            _tgtCpuPower = _cpuPower > 0.5f ? _cpuPower : -1;
            _tgtGpuPower = _gpuPower > 0.5f ? _gpuPower : -1;
            _tgtCpuLoad = lhm ? _cpuLoad : -1;
            _tgtGpuLoad = lhm ? _gpuLoad : -1;
            _tgtMem = _memPercent > 0 ? _memPercent : -1;
        }

        void OnNavClick(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            if (btn == null) return;
            ShowPage(btn.Tag as string);
        }

        void ShowPage(string tag)
        {
            if (string.IsNullOrEmpty(tag)) tag = "cooling";
            bool cooling = tag == "cooling";
            bool lighting = tag == "lighting";
            bool screen = tag == "screen";
            bool settings = tag == "settings";

            HostCooling.Visibility = cooling ? Visibility.Visible : Visibility.Collapsed;
            HostLighting.Visibility = lighting ? Visibility.Visible : Visibility.Collapsed;
            HostScreen.Visibility = screen ? Visibility.Visible : Visibility.Collapsed;
            HostSettings.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;

            Color accent1, accent2;
            NavAccent(tag, out accent1, out accent2);
            Button activeBtn = cooling ? NavCooling : lighting ? NavLighting : screen ? NavScreen : NavSettings;
            _activeTag = tag;
            _activeNavBtn = activeBtn;

            HighlightNav(NavCooling, cooling, accent1);
            HighlightNav(NavLighting, lighting, accent1);
            HighlightNav(NavScreen, screen, accent1);
            HighlightNav(NavSettings, settings, accent1);

            // 底部指示条：滑动 + 每页一套渐变配色
            MoveNavIndicator(activeBtn, accent1, accent2);

            // 页面切换淡入
            FadeIn(cooling ? HostCooling : lighting ? HostLighting : screen ? HostScreen : HostSettings);
        }

        // ══════════════════════════════════════════════════════
        //  导航指示条：Windows 设置风格的滑动下划线
        // ══════════════════════════════════════════════════════

        double _navIndicatorBaseX = double.NaN;
        int _navRetry;
        string _activeTag = "cooling";
        Button _activeNavBtn;

        /// <summary>每个页面一套强调色（起点/终点），用于导航按钮与指示条的渐变。</summary>
        static void NavAccent(string tag, out Color c1, out Color c2)
        {
            switch (tag)
            {
                case "lighting": c1 = Hx(0xA855F7); c2 = Hx(0xF472B6); break;   // 紫 → 粉
                case "screen":   c1 = Hx(0x3B82F6); c2 = Hx(0x22D3EE); break;   // 蓝 → 青
                case "settings": c1 = Hx(0xF59E0B); c2 = Hx(0xFBBF24); break;   // 琥珀 → 金
                default:         c1 = Hx(0x24CBAF); c2 = Hx(0x7BE0C8); break;   // 青绿（默认）
            }
        }

        static LinearGradientBrush MakeNavBrush(Color c1, Color c2)
        {
            LinearGradientBrush g = new LinearGradientBrush();
            g.StartPoint = new Windows.Foundation.Point(0, 0.5);
            g.EndPoint = new Windows.Foundation.Point(1, 0.5);
            g.GradientStops.Add(new GradientStop { Color = c1, Offset = 0 });
            g.GradientStops.Add(new GradientStop { Color = c2, Offset = 1 });
            return g;
        }

        /// <summary>把指示条滑动到选中按钮正下方（220ms EaseOut）。</summary>
        void MoveNavIndicator(Button btn, Color c1, Color c2)
        {
            if (btn == null || NavIndicator == null || NavIndicatorShift == null || NavHost == null) return;
            try
            {
                NavIndicator.Background = MakeNavBrush(c1, c2);
                NavIndicator.Opacity = 1;

                if (NavHost.ActualWidth <= 0 || btn.ActualWidth <= 0)
                {
                    if (_navRetry < 5)
                    {
                        _navRetry++;
                        _ui.TryEnqueue(delegate { MoveNavIndicator(btn, c1, c2); });
                    }
                    return;
                }
                _navRetry = 0;

                if (double.IsNaN(_navIndicatorBaseX))
                {
                    // 记录未偏移时的自然位置（HorizontalAlignment=Left 的起点）
                    Windows.Foundation.Point here = NavIndicator.TransformToVisual(NavHost)
                        .TransformPoint(new Windows.Foundation.Point(0, 0));
                    _navIndicatorBaseX = here.X;
                    NavIndicatorShift.X = 0;
                }

                Windows.Foundation.Point p = btn.TransformToVisual(NavHost)
                    .TransformPoint(new Windows.Foundation.Point(0, 0));
                double target = p.X + (btn.ActualWidth - 40) / 2;   // 指示条宽 40，居中
                double shift = target - _navIndicatorBaseX;

                if (!_animationsEnabled)
                {
                    NavIndicatorShift.X = shift;
                    return;
                }

                Storyboard sb = new Storyboard();
                DoubleAnimation a = new DoubleAnimation
                {
                    To = shift,
                    Duration = new Duration(TimeSpan.FromMilliseconds(220)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(a, NavIndicatorShift);
                Storyboard.SetTargetProperty(a, "X");
                sb.Children.Add(a);
                sb.Begin();
            }
            catch { }
        }

        /// <summary>页面淡入（180ms）；系统关闭动画时直接显示。</summary>
        void FadeIn(FrameworkElement el)
        {
            if (el == null) return;
            try
            {
                if (!_animationsEnabled)
                {
                    el.Opacity = 1;
                    return;
                }
                if (el.Visibility != Visibility.Visible) return;
                el.Opacity = 0;
                Storyboard sb = new Storyboard();
                DoubleAnimation a = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(a, el);
                Storyboard.SetTargetProperty(a, "Opacity");
                sb.Children.Add(a);
                sb.Begin();
            }
            catch { }
        }

        // ══════════════════════════════════════════════════════
        //  动画开关 / 卡片悬停微动效
        // ══════════════════════════════════════════════════════

        /// <summary>读取系统「动画效果」开关（设置 &gt; 辅助功能 &gt; 视觉效果）。</summary>
        void RefreshAnimationPreference()
        {
            try
            {
                _animationsEnabled = new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
            }
            catch
            {
                _animationsEnabled = true;
            }

            // 环境变量覆盖（调试 / 无障碍）：BSX_NO_ANIM=1 强制关闭所有动效
            try
            {
                if (Environment.GetEnvironmentVariable("BSX_NO_ANIM") == "1") _animationsEnabled = false;
            }
            catch { }
        }

        /// <summary>给顶部两排状态卡片挂「液态玻璃」式指针径向高光 + 轻微缩放。</summary>
        void AttachCardHover()
        {
            if (CardRow == null || ExtraRow == null) return;
            foreach (UIElement child in CardRow.Children)
                if (child is Border border) HookCard(border);
            foreach (UIElement child in ExtraRow.Children)
                if (child is Border border) HookCard(border);
        }

        void HookCard(Border card)
        {
            try
            {
                // 只做轻微缩放；光源由整个顶部区域共享的 CardGlow 提供（跨卡片联动）
                ScaleTransform st = new ScaleTransform();
                card.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
                card.RenderTransform = st;
                card.PointerEntered += delegate
                {
                    if (!_animationsEnabled) return;
                    _cardHoverCount++;
                    AnimateCardScale(st, 1.008, 140);
                    ShowCardGlow(true);
                };
                card.PointerExited += delegate
                {
                    if (!_animationsEnabled) return;
                    if (_cardHoverCount > 0) _cardHoverCount--;
                    AnimateCardScale(st, 1.0, 220);
                    // 不启动淡出：指针在窗口内继续移动时由 Clip 裁剪自然消失，离开窗口时由 RootGrid.PointerExited 快速淡出
                };
            }
            catch { }
        }

        DispatcherTimer _glowTimer;
        bool _glowOn;
        int _cardHoverCount;

        void ShowCardGlow(bool keepAlive)
        {
            if (!_animationsEnabled || CardGlow == null) return;
            if (!_glowOn)
            {
                _glowOn = true;
                FadeCardSpot(CardGlow, 1, 160);
            }
            if (_glowTimer == null)
            {
                _glowTimer = new DispatcherTimer();
                _glowTimer.Interval = TimeSpan.FromMilliseconds(360);
                _glowTimer.Tick += delegate
                {
                    _glowTimer.Stop();
                    _glowOn = false;
                    FadeCardSpot(CardGlow, 0, 400);
                };
            }
            _glowTimer.Stop();
            if (!keepAlive) _glowTimer.Start();   // 指针停在卡片间隙时自动淡出
        }

        void ScheduleCardGlowHide()
        {
            if (!_animationsEnabled) return;
            if (_glowTimer == null) return;
            _glowTimer.Stop();
            _glowTimer.Start();
        }

        /// <summary>指针滑出窗口时立即淡出（无 360ms 停顿，避免边缘"卡一下"）。</summary>
        void HideCardGlowFast()
        {
            if (!_animationsEnabled || CardGlow == null) return;
            if (_glowTimer != null) _glowTimer.Stop();
            if (!_glowOn) return;
            _glowOn = false;
            FadeCardSpot(CardGlow, 0, 180);
        }

        void AttachCardGlow()
        {
            if (RootGrid == null || CardGlow == null) return;
            RadialGradientBrush glow = CardGlow.Fill as RadialGradientBrush;
            if (glow == null) return;

            // 光斑层铺满整窗、指针在窗口任何位置都跟踪；显示范围由 Clip 限制在顶部卡片区
            RootGrid.PointerMoved += delegate(object s, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
            {
                if (!_animationsEnabled) return;
                try
                {
                    Windows.Foundation.Point pt = e.GetCurrentPoint(RootGrid).Position;
                    double w = RootGrid.ActualWidth, h = RootGrid.ActualHeight;
                    if (w <= 0 || h <= 0) return;

                    // 只在指针位于顶部卡片区时点亮光斑；移到导航/内容区立即淡出，避免光斑悬在卡片上显得突兀
                    Windows.Foundation.Point host = CardGlowHost.TransformToVisual(RootGrid)
                        .TransformPoint(new Windows.Foundation.Point(0, 0));
                    bool insideCards = pt.Y >= host.Y - 2 && pt.Y <= host.Y + CardGlowHost.ActualHeight + 2;

                    if (insideCards)
                    {
                        Windows.Foundation.Point rel = new Windows.Foundation.Point(pt.X / w, pt.Y / h);
                        glow.Center = rel;
                        glow.GradientOrigin = rel;
                        ShowCardGlow(true);
                    }
                    else if (_glowOn)
                    {
                        HideCardGlowFast();
                    }
                }
                catch { }
            };

            RootGrid.SizeChanged += delegate { ApplyGlowRadius(); };
            // 鼠标从窗口边缘（左右/上方）滑出时收不到 PointerMoved，光斑会停在最后位置；立即淡出，避免"卡一下"
            RootGrid.PointerExited += delegate { HideCardGlowFast(); };
            // 第二行展开/收起时顶部区域高度变化，裁剪区要跟着更新
            CardGlowHost.SizeChanged += delegate { UpdateGlowClip(); };
            ApplyGlowRadius();
        }

        /// <summary>按像素半径设置光斑，并换算成与整窗宽高比无关的「正圆」比例。</summary>
        void ApplyGlowRadius()
        {
            if (RootGrid == null || CardGlow == null) return;
            RadialGradientBrush glow = CardGlow.Fill as RadialGradientBrush;
            if (glow == null) return;
            double w = RootGrid.ActualWidth, h = RootGrid.ActualHeight;
            if (w <= 0 || h <= 0) return;
            double r = Math.Max(40, Math.Min(400, _glowRadiusPx));
            glow.RadiusX = r / w;
            glow.RadiusY = r / h;   // 同一像素半径 → 视觉上是正圆
            UpdateGlowClip();
        }

        /// <summary>把全窗光斑层裁剪到顶部卡片区（滑出边缘时被遮住，过渡自然）。</summary>
        void UpdateGlowClip()
        {
            if (RootGrid == null || CardGlowHost == null || CardGlow == null) return;
            try
            {
                if (RootGrid.ActualWidth <= 0 || CardGlowHost.ActualWidth <= 0) return;
                Windows.Foundation.Point p = CardGlowHost.TransformToVisual(RootGrid)
                    .TransformPoint(new Windows.Foundation.Point(0, 0));
                RectangleGeometry geo = new RectangleGeometry();
                geo.Rect = new Windows.Foundation.Rect(p.X, p.Y, CardGlowHost.ActualWidth, CardGlowHost.ActualHeight);
                CardGlow.Clip = geo;
            }
            catch { }
        }

        void FadeCardSpot(UIElement el, double to, int ms)
        {
            try
            {
                Storyboard sb = new Storyboard();
                DoubleAnimation a = new DoubleAnimation
                {
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(a, el);
                Storyboard.SetTargetProperty(a, "Opacity");
                sb.Children.Add(a);
                sb.Begin();
            }
            catch { }
        }

        void AnimateCardScale(ScaleTransform st, double to, int ms)
        {
            try
            {
                Storyboard sb = new Storyboard();
                foreach (string prop in new[] { "ScaleX", "ScaleY" })
                {
                    DoubleAnimation a = new DoubleAnimation
                    {
                        To = to,
                        Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    };
                    Storyboard.SetTarget(a, st);
                    Storyboard.SetTargetProperty(a, prop);
                    sb.Children.Add(a);
                }
                sb.Begin();
            }
            catch { }
        }

        static void HighlightNav(Button btn, bool active, Color accent)
        {
            if (btn == null) return;
            if (active)
            {
                // Windows 设置风格：选中项只给文字上色，底部由指示条表达
                btn.ClearValue(Control.BackgroundProperty);
                btn.Foreground = new SolidColorBrush(accent);
                btn.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            }
            else
            {
                btn.ClearValue(Control.BackgroundProperty);
                btn.ClearValue(Control.ForegroundProperty);
                btn.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
            }
        }

        // ══════════════════════════════════════════════════════
        //  配置 / 初始化
        // ══════════════════════════════════════════════════════

        // ══════════════════════════════════════════════════════
        //  本地 HTTP API（供 AI / 脚本读写）
        // ══════════════════════════════════════════════════════

        static Dictionary<string, string> ParseQuery(string query)
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            if (string.IsNullOrEmpty(query)) return d;
            if (query.StartsWith("?")) query = query.Substring(1);
            foreach (string part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                d[Uri.UnescapeDataString(part.Substring(0, eq))] = Uri.UnescapeDataString(part.Substring(eq + 1));
            }
            return d;
        }

        static int QInt(Dictionary<string, string> q, string key, int def)
        {
            string v; int n;
            if (q.TryGetValue(key, out v) && int.TryParse(v, out n)) return n;
            return def;
        }

        static string QStr(Dictionary<string, string> q, string key)
        {
            string v;
            return q.TryGetValue(key, out v) ? v : null;
        }

        public string ApiGetState()
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("{");
            sb.Append("\"connected\":").Append(_device.IsOpen ? "true" : "false");
            sb.Append(",\"firmware\":\"").Append(_device.FirmwareVersion ?? "").Append("\"");
            sb.Append(",\"rpm\":").Append(_device.LastRpm);
            sb.Append(",\"cpuTemp\":").Append((int)Math.Round(_cpuTemp));
            sb.Append(",\"gpuTemp\":").Append((int)Math.Round(_gpuTemp));
            sb.Append(",\"cpuLoad\":").Append((int)Math.Round(_cpuLoad));
            sb.Append(",\"auto\":").Append(_config.AutoMode ? "true" : "false");
            sb.Append(",\"manualRpm\":").Append(_config.ManualRpm);
            sb.Append(",\"source\":").Append(_config.SourceMode);
            sb.Append(",\"gear\":").Append(_gear);
            sb.Append(",\"deadband\":").Append(_config.DeadbandRpm);
            sb.Append(",\"interval\":").Append(_config.WriteIntervalMs);
            sb.Append(",\"smooth\":").Append(_config.SmoothSamples);
            sb.Append(",\"curveTemps\":[");
            for (int i = 0; i < _config.Curve.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append(_config.Curve.Temps[i]);
            }
            sb.Append("],\"curveRpms\":[");
            for (int i = 0; i < _config.Curve.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append(_config.Curve.Rpms[i]);
            }
            sb.Append("],\"lastSentRpm\":").Append(_lastSentRpm);
            sb.Append("}");
            return sb.ToString();
        }

        public string ApiHandle(string path, string query)
        {
            Dictionary<string, string> q = ParseQuery(query);
            switch (path)
            {
                case "/rpm":
                {
                    int rpm = Math.Max(Calibration.MinRpm, Math.Min(Calibration.MaxRpm, QInt(q, "value", 3000)));
                    _ui.TryEnqueue(delegate
                    {
                        _suppressUiEvents = true;
                        try
                        {
                            AutoRadio.IsChecked = false;
                            ManualRadio.IsChecked = true;
                            RpmBox.Value = Math.Max(RpmBox.Minimum, Math.Min(RpmBox.Maximum, rpm));
                        }
                        finally { _suppressUiEvents = false; }
                        _config.AutoMode = false;
                        _config.ManualRpm = rpm;
                        SaveConfig();
                        // API 调用要真正落到设备上，而不只是改界面
                        if (_device.IsOpen)
                        {
                            int target = Calibration.Snap(rpm);
                            WriteDevice(Calibration.SetpointFromRpm(target), SourceByte(), _gear, target, "API 固定转速");
                        }
                    });
                    return "{\"ok\":true,\"action\":\"rpm\",\"value\":" + rpm + "}";
                }
                case "/auto":
                {
                    bool on = QInt(q, "on", 1) != 0;
                    _ui.TryEnqueue(delegate
                    {
                        if (on) AutoRadio.IsChecked = true;
                        else ManualRadio.IsChecked = true;
                    });
                    return "{\"ok\":true,\"auto\":" + (on ? "true" : "false") + "}";
                }
                case "/source":
                {
                    int v = Math.Max(0, Math.Min(2, QInt(q, "value", 0)));
                    _ui.TryEnqueue(delegate { SourceCombo.SelectedIndex = v; });
                    return "{\"ok\":true,\"source\":" + v + "}";
                }
                case "/curve":
                {
                    string ts = QStr(q, "temps"), rs = QStr(q, "rpms");
                    if (string.IsNullOrEmpty(ts) || string.IsNullOrEmpty(rs))
                        return "{\"ok\":false,\"error\":\"need temps=..&rpms=..\"}";
                    string[] ta = ts.Split(','), ra = rs.Split(',');
                    if (ta.Length != ra.Length) return "{\"ok\":false,\"error\":\"length mismatch\"}";
                    if (ta.Length < FanCurve.MinPoints || ta.Length > FanCurve.MaxPoints)
                        return "{\"ok\":false,\"error\":\"point count must be 2..8\"}";
                    int[] tv = new int[ta.Length];
                    int[] rv = new int[ra.Length];
                    for (int i = 0; i < ta.Length; i++)
                    {
                        if (!int.TryParse(ta[i].Trim(), out tv[i]) || !int.TryParse(ra[i].Trim(), out rv[i]))
                            return "{\"ok\":false,\"error\":\"invalid number at " + i + "\"}";
                    }
                    _ui.TryEnqueue(delegate
                    {
                        _config.Curve.Temps.Clear();
                        _config.Curve.Rpms.Clear();
                        for (int i = 0; i < tv.Length; i++)
                        {
                            _config.Curve.Temps.Add(tv[i]);
                            _config.Curve.Rpms.Add(rv[i]);
                        }
                        _config.Curve.Normalize();
                        try { _config.Save(SafeConfigPath()); } catch { }
                        Curve.Curve = _config.Curve;
                        // 重绘由 Curve 属性 setter 触发
                        _lastSentRpm = -1;
                    });
                    return "{\"ok\":true,\"action\":\"curve\",\"points\":" + ta.Length + "}";
                }
                case "/switch":
                {
                    bool smart = QInt(q, "smart", 0) != 0;
                    bool powerOn = QInt(q, "poweron", 0) != 0;
                    _ui.TryEnqueue(delegate
                    {
                        HostSettings.SetDeviceSwitches(smart, powerOn);
                        if (_device.IsOpen) _device.SetOnOff(smart, powerOn);
                    });
                    return "{\"ok\":true,\"smart\":" + (smart ? "true" : "false") + ",\"powerOn\":" + (powerOn ? "true" : "false") + "}";
                }
                case "/tuning":
                {
                    int dead = QInt(q, "deadband", _config.DeadbandRpm);
                    int interval = QInt(q, "interval", _config.WriteIntervalMs);
                    int smooth = QInt(q, "smooth", _config.SmoothSamples);
                    _config.DeadbandRpm = dead;
                    _config.WriteIntervalMs = interval;
                    _config.SmoothSamples = smooth;
                    _config.ClampTuning();
                    try { _config.Save(SafeConfigPath()); } catch { }
                    _ui.TryEnqueue(delegate { HostSettings.RefreshFromState(); });
                    return "{\"ok\":true,\"deadband\":" + _config.DeadbandRpm + ",\"interval\":" + _config.WriteIntervalMs + ",\"smooth\":" + _config.SmoothSamples + "}";
                }
                case "/screen/black":
                {
                    byte[] black = new byte[BlackSharkDevice.ScreenBytes];
                    _uploadInProgress = true;   // 与 UI 上传共用标志：期间挂起 0x07 推送与调速写入
                    Task.Run(delegate
                    {
                        try { if (_device.IsOpen) _device.UploadScreensaver(black, null); }
                        catch { }
                        finally { _uploadInProgress = false; }
                        LogAsync("API：屏幕已恢复纯黑");
                    });
                    return "{\"ok\":true,\"action\":\"screen-black\",\"note\":\"uploading 34s\"}";
                }
                case "/pushpartial":
                {
                    _testNA = true;
                    int n = QInt(q, "n", 1);
                    bool ok2 = _device.IsOpen && _device.PushSystemInfoPartial(n);
                    return "{\"ok\":" + (ok2 ? "true" : "false") + ",\"n\":" + n + "}";
                }
                case "/lcdcells":
                {
                    int c1 = Math.Max(0, Math.Min(255, QInt(q, "c1", 0)));
                    int c2 = Math.Max(0, Math.Min(255, QInt(q, "c2", 1)));
                    int c3 = Math.Max(0, Math.Min(255, QInt(q, "c3", 7)));
                    bool okc = _device.IsOpen && _device.SetLcdShowPos(new byte[] { (byte)c1, (byte)c2, (byte)c3 });
                    return "{\"ok\":" + (okc ? "true" : "false") + ",\"c1\":" + c1 + ",\"c2\":" + c2 + ",\"c3\":" + c3 + "}";
                }
                case "/lcdpos":
                {
                    int d1 = Math.Max(0, Math.Min(255, QInt(q, "c1", 0)));
                    int d2 = Math.Max(0, Math.Min(255, QInt(q, "c2", 1)));
                    int d3 = Math.Max(0, Math.Min(255, QInt(q, "c3", 7)));
                    int x1 = Math.Max(0, Math.Min(65535, QInt(q, "x1", 10)));
                    int x2 = Math.Max(0, Math.Min(65535, QInt(q, "x2", 143)));
                    int x3 = Math.Max(0, Math.Min(65535, QInt(q, "x3", 276)));
                    byte[] ids = { (byte)d1, (byte)d2, (byte)d3 };
                    ushort[] xs = { (ushort)x1, (ushort)x2, (ushort)x3 };
                    bool okp = _device.IsOpen && _device.SetLcdShowPosEx(ids, xs);
                    return "{\"ok\":" + (okp ? "true" : "false") + ",\"x\":[" + x1 + "," + x2 + "," + x3 + "]}";
                }
                case "/pushna":
                {
                    bool off = QInt(q, "off", 0) != 0;
                    if (off) { _testNA = false; return "{\"ok\":true,\"na\":false}"; }
                    _testNA = true;
                    int raw = QInt(q, "value", 65535); bool ok = _device.IsOpen && _device.PushSystemInfoRaw(raw);
                    return "{\"ok\":" + (ok ? "true" : "false") + ",\"na\":true}";
                }
                case "/rgbstate":
                {
                    bool on = false;
                    bool ok = _device.IsOpen && _device.GetRgbSwitch(out on);
                    return "{\"ok\":" + (ok ? "true" : "false") + ",\"rgbOn\":" + (on ? "true" : "false") + "}";
                }
                case "/rgbswitch":
                {
                    bool on = QInt(q, "on", 1) != 0;
                    bool ok = _device.IsOpen && _device.SetRgbSwitch(on);
                    return "{\"ok\":" + (ok ? "true" : "false") + ",\"rgbOn\":" + (on ? "true" : "false") + "}";
                }
                case "/rgb":
                {
                    int slot = Math.Max(1, Math.Min(8, QInt(q, "slot", 1)));
                    int speed = Math.Max(0, QInt(q, "speed", 2750));
                    int bright = Math.Max(0, Math.Min(100, QInt(q, "bright", 80)));
                    int r = Math.Max(0, Math.Min(255, QInt(q, "r", 0)));
                    int g = Math.Max(0, Math.Min(255, QInt(q, "g", 255)));
                    int b = Math.Max(0, Math.Min(255, QInt(q, "b", 73)));
                    byte[] p = new byte[8];
                    p[0] = (byte)slot;
                    p[1] = (byte)(speed & 0xFF);
                    p[2] = (byte)((speed >> 8) & 0xFF);
                    p[3] = (byte)bright;
                    p[4] = (byte)((slot == 1 || slot == 2 || slot == 8) ? 0x0A : 0x01);
                    p[5] = (byte)r;
                    p[6] = (byte)g;
                    p[7] = (byte)b;
                    bool ok = _device.IsOpen && _device.SetRgbEffect(p);
                    return "{\"ok\":" + (ok ? "true" : "false") + ",\"slot\":" + slot + "}";
                }
                case "/show":
                    _ui.TryEnqueue(delegate
                    {
                        // 窗口可能被收进托盘（SW_HIDE），单纯 Activate 不能恢复，先 ShowWindow
                        try { if (_tray != null) _tray.ShowWindow(); } catch { }
                        try { Activate(); } catch { }
                    });
                    return "{\"ok\":true}";
                case "/help":
                    return "{\"service\":\"BlackShark BRB02 WinUI API\",\"endpoints\":[\"GET /state\",\"POST /rpm?value=N\",\"POST /auto?on=1\",\"POST /curve?temps=..&rpms=..\",\"POST /source?value=0|1|2\",\"POST /switch?smart=1&poweron=0\",\"POST /tuning?deadband=..&interval=..&smooth=..\",\"POST /rgb?slot=..&speed=..&bright=..&r=..&g=..&b=..\",\"POST /screen/black\",\"POST /show\"]}";
                default:
                    return "{\"ok\":false,\"error\":\"unknown endpoint: " + path + "\"}";
            }
        }

        static string SafeConfigPath()
        {
            try { return Config.DefaultPath; }
            catch { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlackSharkCtrl-WinUI", "config.ini"); }
        }

        void LoadConfigToUi()
        {
            _suppressUiEvents = true;
            try
            {
                AutoRadio.IsChecked = _config.AutoMode;
                ManualRadio.IsChecked = !_config.AutoMode;
                RpmBox.Value = Math.Max(RpmBox.Minimum, Math.Min(RpmBox.Maximum, _config.ManualRpm));
                SourceCombo.SelectedIndex = Math.Max(0, Math.Min(2, _config.SourceMode));
            }
            finally { _suppressUiEvents = false; }

            _sourceMode = SourceCombo.SelectedIndex;
            RpmBox.IsEnabled = !_config.AutoMode;
            UpdateStrategyBadge();
        }

        void SaveConfig()
        {
            try
            {
                _config.AutoMode = AutoRadio.IsChecked == true;
                _config.ManualRpm = (int)Math.Round(RpmBox.Value);
                _config.SourceMode = _sourceMode;
                _config.Save(SafeConfigPath());
            }
            catch { }
        }

        void StartTimer()
        {
            if (_timer != null) return;
            _timer = new DispatcherTimer();
            _timer.Interval = TimeSpan.FromSeconds(1);
            _timer.Tick += OnTick;
            _timer.Start();
        }

        void OnWindowClosed(object sender, WindowEventArgs args)
        {
            try { if (_timer != null) _timer.Stop(); } catch { }
            try { _api.Stop(); } catch { }        // 先释放 18775，否则提权重启时新实例绑定失败
            try { _tray.Dispose(); } catch { }    // 移除托盘图标，避免幽灵图标
            try { _device.Dispose(); } catch { }
            try { _temps.Dispose(); } catch { }
            SaveConfig();
        }

        // ══════════════════════════════════════════════════════
        //  设备连接
        // ══════════════════════════════════════════════════════

        void ConnectAsync()
        {
            if (_connecting) return;
            _connecting = true;
            SetState("连接中", CAmber);
            Task.Run(() =>
            {
                string err = null;
                string fw = null;
                try
                {
                    if (!_temps.IsOpen && !_temps.Open())
                        err = "温度传感器初始化失败：" + (_temps.LastError ?? "未知原因");

                    if (_device.IsOpen) { try { _device.Close(); } catch { } }

                    List<string> paths = BlackSharkDevice.EnumerateDevices();
                    if (paths.Count == 0)
                    {
                        PostState("未找到设备", CRed, false, null);
                        LogAsync("未找到 BRB02：USB 设备未枚举（检查线缆/供电/USB 口）");
                        return;
                    }
                    if (!_device.Open(paths[0]))
                    {
                        PostState("打开失败", CRed, false, null);
                        LogAsync("BRB02 打开失败（设备已被占用或句柄失效）");
                        return;
                    }

                    fw = _device.GetFirmware();

                    CoolingConfig ccfg;
                    byte gear = 4;
                    if (_device.GetCurrentCoolingConfig(out ccfg) && ccfg.Gear >= 1 && ccfg.Gear <= 4)
                        gear = ccfg.Gear;
                    else
                        LogAsync("读取设备档位失败，暂用档位 4（后续写入会覆盖）");
                    _gear = gear;

                    PostState("已连接", CGreen, true, fw);
                    if (err != null) LogAsync(err);
                }
                catch (Exception ex)
                {
                    PostState("异常", CRed, false, null);
                    LogAsync("连接异常：" + ex.Message);
                }
                finally
                {
                    _connecting = false;
                }
            });
        }

        void PostState(string text, Color color, bool connected, string firmware)
        {
            _ui.TryEnqueue(() =>
            {
                SetState(text, color);
                if (!shippedFirmware && firmware != null)
                {
                    FirmwareText.Text = firmware.Length > 0 ? firmware : "--";
                    shippedFirmware = true;
                }
                if (connected)
                {
                    _connectedAt = DateTime.Now;
                    _reconnectDelay = 8;
                    AppendLog("设备已连接，固件 " + (string.IsNullOrEmpty(firmware) ? "--" : firmware) + "，档位 " + _gear);
                    try { HostSettings.RefreshFromState(); } catch { }
                    try { HostLighting.LoadFromConfig(); HostLighting.ApplyFromConfig(); } catch { }
                    try { HostScreen.LoadFromConfig(); HostScreen.ApplyFromConfig(); } catch { }
                    // 固定转速模式：连接后把设定值写进去，避免设备停在旧配置
                    if (!_config.AutoMode && _device.IsOpen)
                    {
                        int target = Calibration.Snap(_config.ManualRpm);
                        WriteDevice(Calibration.SetpointFromRpm(target), SourceByte(), _gear, target, "固定转速（连接后）");
                    }
                }
            });
        }

        bool shippedFirmware;

        Color _stateCur;
        Color _stateTgt;
        bool _stateAnimDone = true;
        SolidColorBrush _stateBrush;

        void SetState(string text, Color color)
        {
            if (StateText == null) return;
            StateText.Text = text;
            _stateTgt = color;
            if (!_animationsEnabled || _stateBrush == null)
            {
                _stateCur = color;
                _stateAnimDone = true;
                ApplyStateColor();
                return;
            }
            if (!_stateAnimDone || ColorGap(_stateCur, color) > 0)
            {
                _stateAnimDone = false;
                StartAnim();
            }
        }

        void ApplyStateColor()
        {
            if (StateText == null) return;
            if (_stateBrush == null) _stateBrush = new SolidColorBrush(_stateCur);
            _stateBrush.Color = _stateCur;
            StateText.Foreground = _stateBrush;
            if (StateDot != null) StateDot.Fill = _stateBrush;
        }

        static int ColorGap(Color a, Color b)
        {
            return Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
        }

        // ══════════════════════════════════════════════════════
        //  每秒刷新
        // ══════════════════════════════════════════════════════

        DateTime _lastLhmRetry = DateTime.MinValue;
        DateTime _lastCpuWarn = DateTime.MinValue;
        volatile bool _testNA;
        volatile bool _uploadInProgress;   // 屏幕上传期间挂起常规推送，避免帧交叉

        void OnTick(object sender, object e)
        {
            // 1) 温度采样交给后台线程（LHM 读传感器可能耗时几十毫秒，别卡 UI）
            if (!_tempBusy && _temps.IsOpen)
            {
                _tempBusy = true;
                Task.Run(() =>
                {
                    try
                    {
                        _temps.Update();
                        if (_temps.CpuPackage > 0) _cpuTemp = _temps.CpuPackage;
                        if (_temps.GpuCore > 0) _gpuTemp = _temps.GpuCore;
                        if (_temps.GpuHotSpot > 0) _gpuHot = _temps.GpuHotSpot;
                        _cpuLoad = _temps.CpuLoad;
                        _cpuPower = _temps.CpuPower;
                        _gpuPower = _temps.GpuPower;
                        _gpuLoad = _temps.GpuLoad;
                        _memPercent = _temps.MemPercent;
                    }
                    catch { }
                    finally { _tempBusy = false; }
                });
            }

            // 1b) 温度源不可用（首次 Open 失败）或 CPU 温度读不到时定期重开 LHM。
            //     用独立标志而不是 _tempBusy（1a 在同一 tick 已置 true，用 _tempBusy 会永远不成立）。
            bool lhmDead = !_temps.IsOpen;
            bool cpuDead = _temps.IsOpen && _cpuTemp <= 0;
            if ((lhmDead || cpuDead) && !_lhmRetrying
                && (DateTime.Now - _lastLhmRetry).TotalSeconds > 30)
            {
                _lastLhmRetry = DateTime.Now;
                _lhmRetrying = true;
                Task.Run(() =>
                {
                    try
                    {
                        _temps.Dispose();
                        if (_temps.Open()) LogAsync("CPU 温度读不到，已重开温度传感器");
                        else LogAsync("温度传感器仍不可用：" + (_temps.LastError ?? "未知原因"));
                    }
                    catch { }
                    finally { _lhmRetrying = false; }
                });
            }

            // 1b2) CPU 温度长期不可用（普通权限/HVCI 拦截）时每 5 分钟提示一次，
            //      避免静默退化为只按 GPU 调速、用户完全不知情。
            if (_temps.IsOpen && _cpuTemp <= 0 && (DateTime.Now - _lastCpuWarn).TotalMinutes > 5)
            {
                _lastCpuWarn = DateTime.Now;
                LogAsync("CPU 温度不可用（需管理员权限并允许内核驱动），当前仅按 GPU/备用温度调速");
            }

            // 1c) 向设备推送系统信息（0x07）：设备屏幕的温度/负载/时间靠这条命令刷新，
            //     不推的话屏幕上的数字永远是 0 或停在上次的值。屏幕上传期间挂起，避免打断上传流控。
            if (!_testNA && !_uploadInProgress && _device.IsOpen)
            {
                int mins = DateTime.Now.Hour * 60 + DateTime.Now.Minute;
                int cpuT = (int)Math.Round(_cpuTemp);
                int gpuT = (int)Math.Round(_gpuTemp > 0 ? _gpuTemp : _gpuHot);
                int load = (int)Math.Round(_cpuLoad);
                try { _device.PushSystemInfo(cpuT, gpuT, load, 0, 0, mins); } catch { }
            }

            // 2) 设备链路健康检查 / 自动重连（指数退避：8→16→32→60 秒，连接成功重置；热插拔事件会提前触发）
            bool open = _device.IsOpen;
            bool linkDead = open && (DateTime.Now - _device.LastFrameAt).TotalSeconds > 6
                                && (DateTime.Now - _connectedAt).TotalSeconds > 8;
            if ((!open || linkDead) && !_connecting
                && (DateTime.Now - _lastReconnect).TotalSeconds > _reconnectDelay)
            {
                _lastReconnect = DateTime.Now;
                _reconnectDelay = Math.Min(60, Math.Max(8, _reconnectDelay * 2));
                LogAsync(linkDead ? "设备链路超时，正在重连…" : "设备未连接，正在重连…");
                ConnectAsync();
            }

            // 3) 刷新数值
            UpdateReadouts();

            // 4) 控温逻辑（智能变频）
            if (AutoRadio.IsChecked == true) RunAutoControl();
            else
            {
                // 固定转速自愈：设备可能因保护/链路重置回到别的配置，偏差大时补写一次
                if (_device.IsOpen && _config.ManualRpm > 0)
                {
                    int tgt = Calibration.Snap(_config.ManualRpm);
                    int now = _device.LastRpm;
                    if (now > 0 && Math.Abs(now - tgt) > 420 &&
                        (DateTime.Now - _lastWrite).TotalSeconds >= 8)
                    {
                        WriteDevice(Calibration.SetpointFromRpm(tgt), SourceByte(), _gear, tgt, "固定转速自愈");
                    }
                }
            }
        }

        void UpdateReadouts()
        {
            float cpu = _cpuTemp, gpu = _gpuTemp;
            _rpmNow = _device.IsOpen ? _device.LastRpm : 0;

            // 只更新目标值，实际显示由 50ms 补间动画平滑推进
            _tgtCpu = cpu;
            _tgtGpu = gpu > 0 ? gpu : (_gpuHot > 0 ? _gpuHot : -1);
            _tgtRpm = _rpmNow;
            StartAnim();

            float ctl = ControlTemp();
            ControlTempText.Text = ctl > 0 ? "参照温度 " + ctl.ToString("F0") + " °C" : "参照温度 --";
            TargetText.Text = _targetRpm > 0 ? "目标转速 " + _targetRpm + " RPM" : "目标转速 --";

            UpdateExtraReadouts();

            if (Curve != null) Curve.SetLive(ctl, _targetRpm);
        }

        // ── 数值平滑动画（50ms 指数逼近，避免数字硬跳）；覆盖顶部两排 8 个指标 ──
        double _animCpu, _animGpu, _animRpm;
        double _tgtCpu = -1, _tgtGpu = -1, _tgtRpm = -1;
        double _animCpuPower, _animGpuPower, _animCpuLoad, _animGpuLoad, _animMem;
        double _tgtCpuPower = -1, _tgtGpuPower = -1, _tgtCpuLoad = -1, _tgtGpuLoad = -1, _tgtMem = -1;
        bool _animStarted;

        void StartAnim()
        {
            if (_animStarted) return;
            _animStarted = true;

            DispatcherTimer t = new DispatcherTimer();
            t.Interval = TimeSpan.FromMilliseconds(50);
            t.Tick += delegate
            {
                // 连接状态颜色渐变（绿=已连接 / 红=未连接 / 橙=连接中）
                if (!_stateAnimDone)
                {
                    const double k = 0.28;
                    _stateCur = Color.FromArgb(
                        (byte)(_stateCur.A + (_stateTgt.A - _stateCur.A) * k),
                        (byte)(_stateCur.R + (_stateTgt.R - _stateCur.R) * k),
                        (byte)(_stateCur.G + (_stateTgt.G - _stateCur.G) * k),
                        (byte)(_stateCur.B + (_stateTgt.B - _stateCur.B) * k));
                    if (ColorGap(_stateCur, _stateTgt) < 6) { _stateCur = _stateTgt; _stateAnimDone = true; }
                    ApplyStateColor();
                }

                bool changed = false;
                changed |= StepAnim(ref _animCpu, _tgtCpu);
                changed |= StepAnim(ref _animGpu, _tgtGpu);
                changed |= StepAnim(ref _animRpm, _tgtRpm);

                // 第二排只在展开时推进，收起时冻结；再展开时从冻结值过渡到新目标
                bool extraVisible = ExtraClip != null && ExtraClip.Visibility == Visibility.Visible;
                if (extraVisible)
                {
                    changed |= StepAnim(ref _animCpuPower, _tgtCpuPower);
                    changed |= StepAnim(ref _animGpuPower, _tgtGpuPower);
                    changed |= StepAnim(ref _animCpuLoad, _tgtCpuLoad);
                    changed |= StepAnim(ref _animGpuLoad, _tgtGpuLoad);
                    changed |= StepAnim(ref _animMem, _tgtMem);
                }
                if (!changed) return;

                // 第一排：温度 / 转速（文本 + 热力配色）
                CpuTempText.Text = _animCpu > 0 ? Math.Round(_animCpu).ToString("F0") : "--";
                CpuTempText.Foreground = Heat(_animCpu, PalCpuTemp);
                GpuTempText.Text = _animGpu > 0 ? Math.Round(_animGpu).ToString("F0") : "--";
                GpuTempText.Foreground = Heat(_animGpu, PalGpuTemp);
                RpmText.Text = _animRpm > 0 ? ((int)Math.Round(_animRpm)).ToString() : "--";
                RpmText.Foreground = Heat(_animRpm, PalRpm);

                // 第二排：功率 / 负载 / 内存（同为平滑推进 + 热力配色）
                if (extraVisible)
                {
                    CpuPowerText.Text = _animCpuPower > 0 ? Math.Round(_animCpuPower).ToString("F0") : "--";
                    CpuPowerText.Foreground = Heat(_animCpuPower, PalCpuPower);
                    GpuPowerText.Text = _animGpuPower > 0 ? Math.Round(_animGpuPower).ToString("F0") : "--";
                    GpuPowerText.Foreground = Heat(_animGpuPower, PalGpuPower);
                    CpuLoadText.Text = _animCpuLoad > 0 ? ((int)Math.Round(_animCpuLoad)).ToString() : "--";
                    CpuLoadText.Foreground = Heat(_animCpuLoad, PalCpuLoad);
                    GpuLoadText.Text = _animGpuLoad > 0 ? ((int)Math.Round(_animGpuLoad)).ToString() : "--";
                    GpuLoadText.Foreground = Heat(_animGpuLoad, PalGpuLoad);
                    MemText.Text = _animMem > 0 ? ((int)Math.Round(_animMem)).ToString() : "--";
                    MemText.Foreground = Heat(_animMem, PalMem);
                }
            };
            t.Start();
        }

        /// <summary>指数逼近一步；无数据（tgt&lt;=0）归零并刷成 “--”；系统关闭动画时直接到位。</summary>
        bool StepAnim(ref double cur, double tgt)
        {
            if (!_animationsEnabled)
            {
                double target = tgt > 0 ? tgt : 0;
                if (Math.Abs(cur - target) < 0.0001) return false;
                cur = target;
                return true;
            }
            if (tgt <= 0)
            {
                if (cur == 0) return false;
                cur = 0;
                return true;
            }
            double d = tgt - cur;
            if (Math.Abs(d) > 0.4) { cur += d * 0.22; return true; }
            if (Math.Abs(d) > 0.01) { cur = tgt; return true; }
            return false;
        }

        /// <summary>按当前「温控参照」取控制温度。</summary>
        float ControlTemp()
        {
            float cpu = _cpuTemp > 0 ? _cpuTemp : 0;
            float gpu = _gpuTemp > 0 ? _gpuTemp : (_gpuHot > 0 ? _gpuHot : 0);
            switch (_sourceMode)
            {
                case 1: return gpu;
                case 2: return Math.Max(cpu, gpu);
                default: return cpu;
            }
        }

        byte SourceByte()
        {
            if (_sourceMode == 2) return _gpuTemp > _cpuTemp ? (byte)1 : (byte)0;
            return (byte)_sourceMode;
        }

        int _apiRetry;

        /// <summary>
        /// 启动本地 API；登录早期 HttpListener 可能绑定失败（网络栈/HTTP 服务未就绪），
        /// 失败后按 30s/60s/120s 自动重试，避免需要手动重启。
        /// </summary>
        void StartApiWithRetry()
        {
            if (_api != null && _api.IsRunning) return;
            try
            {
                if (_api == null) _api = new ApiServer(this, 18775);
                if (_api.Start())
                {
                    AppendLog("本地 API 已监听 127.0.0.1:18775");
                    _apiRetry = 0;
                    return;
                }
                AppendLog("本地 API 启动失败：" + _api.LastError + "，稍后自动重试");
            }
            catch (Exception ex)
            {
                AppendLog("本地 API 异常：" + ex.Message);
            }

            // 永不彻底放弃：前 10 次按 30/60/120/240/300 秒退避，之后每 300 秒再试一次，
            // 直到成功（http.sys 有时要等到系统完全就绪）
            int delay = _apiRetry >= 10 ? 300 : Math.Min(300, 30 * (1 << Math.Min(_apiRetry, 4)));
            if (_apiRetry < 10) _apiRetry++;            DispatcherTimer timer = new DispatcherTimer();
            timer.Interval = TimeSpan.FromSeconds(delay);
            timer.Tick += delegate
            {
                timer.Stop();
                StartApiWithRetry();
            };
            timer.Start();
        }

        // ══════════════════════════════════════════════════════
        //  控温
        // ══════════════════════════════════════════════════════

        void RunAutoControl()
        {
            if (!_device.IsOpen || _writing) return;

            // 屏幕上传期间总线上有长任务，控温写入必须让路（旧 WinForms 版同样处理）。
            // 现在有每秒保活写入，这个让路更重要，否则会和分块流控抢时序。
            if (_uploadInProgress) return;

            int rpmNow = _device.LastRpm;

            // 超速保护：实测转速顶到 4600 以上说明设定值过头，立刻回退 500 RPM，
            // 否则会被设备强制停转（转速掉 0）。
            if (rpmNow > 4600)
            {
                int backoff = Math.Max(Calibration.MinRpm, rpmNow - 500);
                ushort spb = Calibration.SetpointFromRpm(backoff);
                byte srcb = SourceByte();
                byte gearb = _gear;
                _targetRpm = backoff;
                WriteDevice(spb, srcb, gearb, backoff, "超速回退");
                return;
            }

            float raw = ControlTemp();
            if (raw <= 0) return;

            // 温度滑动平均：只留很小的去抖（默认 2 个样本），不再用 5 样本把变化拖住
            int smooth = Math.Max(1, Math.Min(30, _config.SmoothSamples));
            _tempHistory.Add(raw);
            while (_tempHistory.Count > smooth) _tempHistory.RemoveAt(0);
            float sum = 0;
            for (int i = 0; i < _tempHistory.Count; i++) sum += _tempHistory[i];
            _smoothTemp = sum / _tempHistory.Count;

            int target = Calibration.Snap(_config.Curve.Evaluate(_smoothTemp));
            _targetRpm = target;

            // 积极下发策略（2026-11-29）：
            //   有变化 → 立即写：死区默认 30 RPM（约 1 个 Snap 档位），间隔只作总线防刷下限；
            //   没变化 → 保活写：按 KeepAliveMs 重发同一档位（默认 800ms，1 秒 tick 下即每秒一次），
            //            让设备持续收到调速指令，避免长时间静默后进入待机/壁纸状态。
            // 旧策略是「死区 80 + 间隔 1800ms + 平滑 5」，温度小幅波动时 13~78 秒才写一次。
            int deadband = Math.Max(0, Math.Min(600, _config.DeadbandRpm));
            int interval = Math.Max(200, Math.Min(10000, _config.WriteIntervalMs));
            int keepAlive = Math.Max(0, Math.Min(10000, _config.KeepAliveMs));

            bool keepAliveWrite = false;
            lock (_ctlLock)
            {
                double sinceWrite = (DateTime.Now - _lastWrite).TotalMilliseconds;
                bool hasPrev = _lastSentRpm > 0;
                bool changed = !hasPrev || Math.Abs(target - _lastSentRpm) >= deadband;

                if (changed)
                {
                    // 防刷总线：两次下发至少间隔 interval（默认 700ms，1 秒 tick 下不影响「变化即写」）
                    if (sinceWrite < interval) return;
                    // 限速：单次最多调整 240 RPM，让转速平滑过渡
                    if (hasPrev)
                    {
                        const int MaxStepPerTick = 240;
                        if (target > _lastSentRpm + MaxStepPerTick) target = _lastSentRpm + MaxStepPerTick;
                        if (target < _lastSentRpm - MaxStepPerTick) target = _lastSentRpm - MaxStepPerTick;
                    }
                    target = Calibration.Snap(target);
                }
                else
                {
                    // 保活：目标没变也重发当前档位（同值，不会让转速跳变）
                    if (keepAlive <= 0 || !hasPrev) return;
                    if (sinceWrite < keepAlive) return;
                    target = _lastSentRpm;
                    keepAliveWrite = true;
                }
            }

            ushort sp = Calibration.SetpointFromRpm(target);
            WriteDevice(sp, SourceByte(), _gear, target,
                        keepAliveWrite ? "保活" : "曲线调速", keepAliveWrite);
        }

        void WriteDevice(ushort sp, byte src, byte gear, int reportedRpm, string reason)
        {
            WriteDevice(sp, src, gear, reportedRpm, reason, false);
        }

        /// <param name="quiet">保活写入：日志限流，避免每秒一条刷满 app.log</param>
        void WriteDevice(ushort sp, byte src, byte gear, int reportedRpm, string reason, bool quiet)
        {
            if (_writing) return;
            _writing = true;
            Task.Run(() =>
            {
                bool ok = false;
                try { ok = _device.SetFixedSpeed(src, gear, sp); } catch { }
                finally { _writing = false; }
                if (!ok) { LogAsync("写入失败 sp=" + sp + " src=" + src); return; }
                bool logThis = true;
                lock (_ctlLock)
                {
                    _lastSentRpm = reportedRpm;
                    _lastWrite = DateTime.Now;
                    if (quiet)
                    {
                        _keepAliveCount++;
                        // 保活日志限流：首次 + 每 30 秒一条（带连续次数，便于确认保活节奏）
                        if ((DateTime.Now - _lastKeepAliveLog).TotalSeconds < 30) logThis = false;
                        else _lastKeepAliveLog = DateTime.Now;
                    }
                    else _keepAliveCount = 0;
                }
                if (!logThis) return;
                string tail = quiet ? "，已连续保活 " + _keepAliveCount + " 次" : "";
                LogAsync("写入 " + reason + "：目标 " + reportedRpm + " RPM（sp=" + sp + "，src=" + src +
                         "，档位 " + gear + tail + "）");
            });
        }

        // ══════════════════════════════════════════════════════
        //  事件处理
        // ══════════════════════════════════════════════════════

        void OnModeChanged(object sender, RoutedEventArgs e)
        {
            if (!_ready || _suppressUiEvents) return;
            bool auto = AutoRadio.IsChecked == true;
            RpmBox.IsEnabled = !auto;
            UpdateStrategyBadge();
            _lastSentRpm = -1;
            _lastWrite = DateTime.MinValue;
            _tempHistory.Clear();
            SaveConfig();
            AppendLog(auto ? "已切换到「智能变频」" : "已切换到「固定转速」");
            // 切到固定转速时立刻把当前设定值写进设备，避免设备继续按旧配置跑
            if (!auto && _device.IsOpen)
            {
                int target = Calibration.Snap(_config.ManualRpm);
                WriteDevice(Calibration.SetpointFromRpm(target), SourceByte(), _gear, target, "固定转速");
            }
            else if (auto && _device.IsOpen)
            {
                // 切回智能变频时也立即按当前温度写一次
                _lastWrite = DateTime.MinValue;
                RunAutoControl();
            }
        }

        void UpdateStrategyBadge()
        {
            bool auto = AutoRadio.IsChecked == true;
            StrategyText.Text = auto ? "智能变频" : "固定转速";
            StrategyText.Foreground = auto
                ? (Brush)Application.Current.Resources["AccentCyanBrush"]
                : (Brush)Application.Current.Resources["AccentOrangeBrush"];
        }

        void OnRpmBoxChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (!_ready || _suppressUiEvents) return;
            if (double.IsNaN(args.NewValue)) { sender.Value = args.OldValue; return; }
            SaveConfig();
            // 固定转速模式下，数值一改就立即下发（不必再点应用按钮）
            if (AutoRadio.IsChecked != true && _device.IsOpen)
            {
                int target = Calibration.Snap((int)Math.Round(args.NewValue));
                WriteDevice(Calibration.SetpointFromRpm(target), SourceByte(), _gear, target, "固定转速");
            }
        }

        void OnSourceChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_ready || _suppressUiEvents) return;
            _sourceMode = Math.Max(0, SourceCombo.SelectedIndex);
            _lastSentRpm = -1;
            _tempHistory.Clear();
            SaveConfig();
            // 温控参照切换后智能变频立即按新参照重算写入
            if (AutoRadio.IsChecked == true && _device.IsOpen)
            {
                _lastWrite = DateTime.MinValue;
                RunAutoControl();
            }
        }

        void OnReconnectClick(object sender, RoutedEventArgs e)
        {
            AppendLog("手动触发重连…");
            _lastReconnect = DateTime.Now;
            ConnectAsync();
        }

        // ══════════════════════════════════════════════════════
        //  权限
        // ══════════════════════════════════════════════════════

        void InitPermissionBadge()
        {
            if (IsElevated())
            {
                AdminButton.Visibility = Visibility.Collapsed;
                AppendLog("已以管理员身份运行，温度传感器可用");
            }
            else
            {
                AdminButton.Visibility = Visibility.Visible;
                AppendLog("当前为普通权限：读 CPU/GPU 温度需要管理员，点右下角按钮可提权重启");
            }
        }

        static bool IsElevated()
        {
            try
            {
                using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    return new System.Security.Principal.WindowsPrincipal(id)
                        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        void OnRestartAdmin(object sender, RoutedEventArgs e)
        {
            try
            {
                string exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) { AppendLog("无法取得自身路径，提权失败"); return; }
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    UseShellExecute = true,
                    Verb = "runas"
                });
                Application.Current.Exit();
            }
            catch (Exception ex)
            {
                AppendLog("提权重启失败：" + ex.Message);
            }
        }

        // ══════════════════════════════════════════════════════
        //  日志
        // ══════════════════════════════════════════════════════

        readonly Queue<string> _logLines = new Queue<string>();

        public void AppendLog(string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + msg;
            Debug.WriteLine("[BlackShark] " + line);
            if (!_ui.HasThreadAccess)
            {
                _ui.TryEnqueue(() => AppendLog(msg));
                return;
            }
            AppendLogFile(msg);   // 开机自启看不到窗口，日志必须落文件
            _logLines.Enqueue(line);
            while (_logLines.Count > 50) _logLines.Dequeue();
            LogText.Text = line;
        }

        static readonly string AppLogPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BlackSharkCtrl-WinUI", "app.log");

        static void AppendLogFile(string msg)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine;
            // 开机早期 %LOCALAPPDATA% 可能不可用，exe 目录的日志优先保证能写下来
            try { AppendWithRotate(System.IO.Path.Combine(AppContext.BaseDirectory, "app.log"), line); } catch { }
            try
            {
                string dir = System.IO.Path.GetDirectoryName(AppLogPath);
                if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
                AppendWithRotate(AppLogPath, line);
            }
            catch { }
        }

        /// <summary>按大小滚动：超过 1MB 改名为 .1（保留一份历史），再继续追加。</summary>
        static void AppendWithRotate(string path, string line)
        {
            try
            {
                System.IO.FileInfo fi = new System.IO.FileInfo(path);
                if (fi.Exists && fi.Length > 1024 * 1024)
                {
                    string bak = path + ".1";
                    try { if (System.IO.File.Exists(bak)) System.IO.File.Delete(bak); } catch { }
                    try { System.IO.File.Move(path, bak); } catch { }
                }
                System.IO.File.AppendAllText(path, line);
            }
            catch { }
        }

        /// <summary>构造阶段的诊断打点（与 App 的 CrashLog 同文件，开机场景可事后排查）。</summary>
        static void CrashStep(string step)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppContext.BaseDirectory, "crash_winui.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [Ctor] " + step + Environment.NewLine);
            }
            catch { }
        }

        void LogAsync(string msg)
        {
            _ui.TryEnqueue(() => AppendLog(msg));
        }
    }
}















