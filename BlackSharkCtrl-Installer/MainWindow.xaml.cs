using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BlackSharkCtrl.Installer
{
    /// <summary>
    /// 转圈 → 打勾 是一段连续运动（与 Showcase 工程同一套逻辑）：
    /// 1) 完成信号到达后弧头继续匀速转（不减速、不停顿），等它自然转到圆环左上的
    ///    "拐出点"，拐出位置因此固定、形状稳定；
    /// 2) 从拐出点开始，弧头沿「圆周切线 → 直线插到勾起点 → 勾两笔」这条复合路径前进，
    ///    速度从 307px/s 平滑衰减；尾部沿同一条路径追上来（弧长 270°→0，停在勾起点）。
    /// 位置、速度、切线方向处处连续，所以看不到"转圈结束 / 打勾开始"的分界。
    /// </summary>
    public partial class MainWindow : Window
    {
        bool _installing;
        bool _installed;
        string _installedDir;
        double _percent;

        // ── 圆环动画 ──
        readonly System.Diagnostics.Stopwatch _ringClock = new System.Diagnostics.Stopwatch();
        const double RingSpinPeriod = 0.9;    // 一圈 0.9s（DSH/CSS spinner 节奏）
        const double RingSpinSweepDeg = 270;  // 固定 3/4 弧
        const double DegPerSec = 360.0 / RingSpinPeriod;

        // 96x96 画布几何
        const double Cx = 48, Cy = 48, R = 44;
        const double ArcSpan = 2 * Math.PI * R * RingSpinSweepDeg / 360.0; // 270° 弧长
        const double HeadSpeed = 2 * Math.PI * R / RingSpinPeriod;         // 弧头线速度 px/s
        static readonly System.Windows.Point HookA = new System.Windows.Point(30, 50);
        static readonly System.Windows.Point HookB = new System.Windows.Point(44, 64);
        static readonly System.Windows.Point HookC = new System.Windows.Point(68, 36);
        const double TailSpeed = 145.0;   // 画勾第二笔的起始速度（px/s）
        const double TailSlideTime = 0.05;// 尾巴滑过拐出段的时长

        // 弧头拐出点：206°（圆环左上），从这里用一条直线正好插到勾起点
        const double EntryDeg = 206.0;
        const double EntryTol = 6.0;      // 弧头刚好在附近时就地拐出，省掉等一圈
        const double OutLead = 4.0;       // 拐出时先沿切线走一小段，接缝处才不硬折

        enum RingPhase { Spinning, Morphing, Done }
        RingPhase _ringPhase = RingPhase.Spinning;

        bool _armed;          // 完成信号已到，等弧头转到拐出点
        double _entryDeg;     // 本次的拐出角
        readonly double _timeScale = EnvTimeScale();   // 调试用慢放（RING_SLOW=3）

        List<System.Windows.Point> _pathPts;
        List<double> _pathS;
        double _pathLen;
        double _headStart;
        double _posHookA;
        double _posHookB;
        double _morphStart;
        double _morphDur;
        double _morphDurCore;
        double _tailDurCore;
        double _tailS1;
        double _tailT1;
        double _tailV1;
        double _tailAcc;
        double _tailT2;
        double _seg1T;
        double _seg1D;
        double _seg1A;
        double _seg2D;
        double _seg2A;

        public MainWindow()
        {
            // 卸载模式：安装器以 "BlackSharkCtrl.Setup.exe --uninstall <安装目录>" 运行（应用与功能里的卸载入口）
            string[] args = Environment.GetCommandLineArgs();
            int ui = Array.FindIndex(args, a => string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase));
            if (ui >= 0)
            {
                string target = ui + 1 < args.Length ? args[ui + 1] : null;
                try { InstallEngine.Uninstall(target); } catch { }
                // 已完全卸载，直接结束，不显示安装界面
                System.Windows.Application.Current.Shutdown();
                return;            }

            InitializeComponent();
            PathBox.Text = InstallEngine.PickDefaultDir();
            StartRingAnimation();
            SizeChanged += delegate { ApplyPercent(_percent); };
            Closed += delegate { StopRingAnimation(); };
        }

        /// <summary>转圈用渲染帧回调而不是 DispatcherTimer：每帧更新，弧形变化连续不跳帧。</summary>
        void StartRingAnimation()
        {
            _ringClock.Restart();
            CompositionTarget.Rendering += OnRingRendering;
            UpdateRing();
        }

        void OnRingRendering(object sender, EventArgs e)
        {
            UpdateRing();
        }

        void StopRingAnimation()
        {
            CompositionTarget.Rendering -= OnRingRendering;
        }

        void UpdateRing()
        {
            if (_ringPhase == RingPhase.Done) return;

            double t = _ringClock.Elapsed.TotalSeconds;

            if (_ringPhase == RingPhase.Morphing)
            {
                double tau = t - _morphStart;
                if (tau < 0)
                {
                    // 弧头还没转到拐出点：继续照常转圈（最多一两帧）
                    RingArcA.Data = ArcGeometry(360.0 * t / RingSpinPeriod, RingSpinSweepDeg);
                }
                else if (tau >= _morphDur)
                {
                    PaintMorph(_posHookA, _pathLen);
                    _ringPhase = RingPhase.Done;
                }
                else
                {
                    PaintMorph(TailTravel(tau), _headStart + HeadTravel(tau));
                }
                return;
            }

            // 0.9s 匀速一圈、固定 3/4 弧（参考 DSH/CSS spinner）
            double rot = 360.0 * t / RingSpinPeriod;
            if (_armed)
            {
                double dtEntry = Mod360(_entryDeg - (rot + RingSpinSweepDeg)) / DegPerSec;
                if (dtEntry <= 0.035)
                {
                    // 从"弧头恰好到达拐出角"的那一刻开始，位置与速度都不跳
                    BeginMorph(t + dtEntry);
                    return;
                }
            }
            RingArcA.Data = ArcGeometry(rot, RingSpinSweepDeg);
        }

        // ───────────────────────── 完成过渡 ─────────────────────────

        void BeginMorph(double t0)
        {
            BuildPath(_entryDeg);

            // 头部速度剖面：拐出 + 勾第一笔快速减速到 TailSpeed，
            // 勾第二笔再从容地减速到 0（像手写收笔），接缝处速度连续。
            _seg1D = Math.Max(1.0, _posHookB - _headStart);
            _seg2D = Math.Max(1.0, _pathLen - _posHookB);
            double v0 = HeadSpeed, v1 = TailSpeed;
            _seg1A = Math.Max(1.0, (v0 * v0 - v1 * v1) / (2 * _seg1D));
            _seg1T = (v0 - v1) / _seg1A;
            _seg2A = v1 * v1 / (2 * _seg2D);
            _morphDurCore = _seg1T + v1 / _seg2A;

            // 尾部：先在圆周上加速把弧追上（270°→0），再用 TailSlideTime 快速滑过拐出段，
            // 这样"勾左臂被拉长"的中间态只存在一两帧，看不出接缝。
            _tailS1 = _headStart;
            _tailT2 = TailSlideTime;
            _tailV1 = 2.0 * Math.Max(0.5, _posHookA - _headStart) / _tailT2;
            _tailT1 = 2.0 * _headStart / (HeadSpeed + _tailV1);
            _tailAcc = (_tailV1 - HeadSpeed) / Math.Max(1e-4, _tailT1);
            _tailDurCore = _tailT1 + _tailT2;

            _morphDur = _morphDurCore * _timeScale;
            _morphStart = t0;
            _ringPhase = RingPhase.Morphing;

            // 底环淡出、线条青绿→绿：与运动同时开始，不另起一段
            RingBase.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, TimeSpan.FromMilliseconds(320))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                });

            var brush = RingArcA.Stroke as SolidColorBrush;
            if (brush == null || brush.IsFrozen)
            {
                brush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#24CBAF"));
                RingArcA.Stroke = brush;
            }
            brush.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#2ECC8F"),
                    TimeSpan.FromMilliseconds(620)));

            RingArcA.BeginAnimation(OpacityProperty, null);
            RingArcA.Opacity = 1;
        }

        /// <summary>头部在 morph 中的前进距离（两段匀减速，接缝速度连续、终点速度为 0）。</summary>
        double HeadTravel(double tau)
        {
            tau /= _timeScale;
            if (tau <= 0) return 0;
            if (tau <= _seg1T)
                return HeadSpeed * tau - 0.5 * _seg1A * tau * tau;

            double d = _seg1D;
            double t2 = tau - _seg1T;
            double v1 = TailSpeed;
            double s = v1 * t2 - 0.5 * _seg2A * t2 * t2;
            if (s < 0) s = 0;
            if (s > _seg2D) s = _seg2D;
            return d + s;
        }

        /// <summary>尾部位移：沿圆周追上来（起点速度 = 转圈速度），再快速滑到勾起点停住。</summary>
        double TailTravel(double tau)
        {
            if (tau <= 0) return 0;
            double u = tau / _timeScale;
            if (u >= _tailDurCore) return _posHookA;
            if (u <= _tailT1)
                return HeadSpeed * u + 0.5 * _tailAcc * u * u;
            double t2 = u - _tailT1;
            return _tailS1 + _tailV1 * t2 - 0.5 * (_tailV1 / _tailT2) * t2 * t2;
        }

        // ───────────────────────── 复合路径 ─────────────────────────

        /// <summary>
        /// 路径 = 圆周（弧尾 270° 起，顺时针走到拐出角）+ 拐出（沿切线一小段 → 直线插到勾起点）+ 勾两笔。
        /// 拐出用折线而不是贝塞尔：尾巴沿它滑下来时看起来就是"勾的左臂在延长"，不会出现波浪。
        /// </summary>
        void BuildPath(double headDeg)
        {
            double h = Mod360(headDeg);
            double entry;
            double delta;
            if (h >= EntryDeg - EntryTol && h <= EntryDeg + EntryTol)
            {
                entry = h;
                delta = 0;
            }
            else if (h < EntryDeg)
            {
                entry = EntryDeg;
                delta = EntryDeg - h;
            }
            else
            {
                entry = EntryDeg;
                delta = 360.0 - h + EntryDeg;
            }

            _pathPts = new List<System.Windows.Point>(600);
            _pathS = new List<double>(600);

            double acc = 0;
            System.Windows.Point last = default;
            bool hasLast = false;

            void Add(System.Windows.Point p)
            {
                if (hasLast)
                {
                    double dx = p.X - last.X, dy = p.Y - last.Y;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    if (d < 1e-9) return;
                    acc += d;
                }
                _pathPts.Add(p);
                _pathS.Add(acc);
                last = p;
                hasLast = true;
            }

            void AddLine(System.Windows.Point a, System.Windows.Point b)
            {
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                int n = Math.Max(2, (int)Math.Ceiling(len / 2.0));
                for (int i = 1; i <= n; i++)
                {
                    double u = i / (double)n;
                    Add(new System.Windows.Point(a.X + dx * u, a.Y + dy * u));
                }
            }

            // 1) 圆周段：从弧头后方 270° 一直走到拐出角
            double a0 = h - RingSpinSweepDeg;
            double a1 = a0 + RingSpinSweepDeg + delta;
            int steps = Math.Max(2, (int)Math.Ceiling((a1 - a0) / 1.5));
            for (int i = 0; i <= steps; i++)
            {
                double a = a0 + (a1 - a0) * i / steps;
                double rad = a * Math.PI / 180.0;
                Add(new System.Windows.Point(Cx + R * Math.Cos(rad), Cy + R * Math.Sin(rad)));
            }
            _headStart = acc;   // 弧头（角度 h 处）的位置

            // 2) 拐出：先沿圆周切线走 OutLead（接缝处切线连续），再一条直线插到勾起点。
            //    折角由 StrokeLineJoin=Round 圆角化，看起来就是"弧头拐出轨道"。
            double er = entry * Math.PI / 180.0;
            double ex = Cx + R * Math.Cos(er), ey = Cy + R * Math.Sin(er);
            double tx = -Math.Sin(er), ty = Math.Cos(er);          // 顺时针切线
            var lead = new System.Windows.Point(ex + tx * OutLead, ey + ty * OutLead);
            Add(lead);
            AddLine(lead, HookA);
            _posHookA = acc;

            // 3) 勾两笔
            AddLine(HookA, HookB);
            _posHookB = acc;
            AddLine(HookB, HookC);
            _pathLen = acc;
        }

        /// <summary>画出路径上 [tailS, headS] 这一段（头部到哪，线就画到哪）。</summary>
        void PaintMorph(double tailS, double headS)
        {
            if (headS > _pathLen) headS = _pathLen;
            if (tailS < 0) tailS = 0;
            if (tailS > headS) tailS = headS;

            var pts = new List<System.Windows.Point>(64);
            pts.Add(PathAt(tailS));
            for (int i = 0; i < _pathS.Count; i++)
            {
                double s = _pathS[i];
                if (s > tailS + 0.08 && s < headS - 0.08) pts.Add(_pathPts[i]);
            }
            pts.Add(PathAt(headS));

            var fig = new System.Windows.Media.PathFigure { StartPoint = pts[0], IsClosed = false };
            if (pts.Count > 1)
            {
                var seg = new System.Windows.Media.PolyLineSegment();
                for (int i = 1; i < pts.Count; i++) seg.Points.Add(pts[i]);
                fig.Segments.Add(seg);
            }
            var geo = new System.Windows.Media.PathGeometry();
            geo.Figures.Add(fig);
            RingArcA.Data = geo;
        }

        System.Windows.Point PathAt(double s)
        {
            if (_pathPts == null || _pathPts.Count == 0) return new System.Windows.Point(Cx, Cy);
            if (s <= 0) return _pathPts[0];
            if (s >= _pathLen) return _pathPts[_pathPts.Count - 1];

            int lo = 0, hi = _pathS.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (_pathS[mid] < s) lo = mid + 1;
                else hi = mid;
            }
            if (lo <= 0) return _pathPts[0];
            double s0 = _pathS[lo - 1], s1 = _pathS[lo];
            double u = (s1 - s0) < 1e-9 ? 0 : (s - s0) / (s1 - s0);
            System.Windows.Point a = _pathPts[lo - 1], b = _pathPts[lo];
            return new System.Windows.Point(a.X + (b.X - a.X) * u, a.Y + (b.Y - a.Y) * u);
        }

        // ───────────────────────── 辅助 ─────────────────────────

        static double Mod360(double a)
        {
            a %= 360.0;
            if (a < 0) a += 360.0;
            return a;
        }

        static double EnvTimeScale()
        {
            var s = Environment.GetEnvironmentVariable("RING_SLOW");
            double v;
            return (s != null && double.TryParse(s, out v) && v > 0.1) ? v : 1.0;
        }

        static System.Windows.Media.PathGeometry ArcGeometry(double startDeg, double sweepDeg)
        {
            const double cx = 48, cy = 48, r = 44;
            if (sweepDeg > 359.5) sweepDeg = 359.5;
            if (sweepDeg < 0.5) sweepDeg = 0.5;

            System.Windows.Point P(double deg)
            {
                double rad = deg * Math.PI / 180.0;
                return new System.Windows.Point(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));
            }

            var figure = new System.Windows.Media.PathFigure { StartPoint = P(startDeg), IsClosed = false };
            figure.Segments.Add(new System.Windows.Media.ArcSegment(
                P(startDeg + sweepDeg),
                new System.Windows.Size(r, r),
                0,
                sweepDeg > 180,
                System.Windows.Media.SweepDirection.Clockwise,
                true));

            var geo = new System.Windows.Media.PathGeometry();
            geo.Figures.Add(figure);
            return geo;
        }

        /// <summary>完成信号：先等弧头自然转到拐出点，再开始"拐出 → 打勾"的连续过渡。</summary>
        void ShowCompleteRing()
        {
            double rot = 360.0 * _ringClock.Elapsed.TotalSeconds / RingSpinPeriod;
            double head = Mod360(rot + RingSpinSweepDeg);
            _entryDeg = (head >= EntryDeg - EntryTol && head <= EntryDeg + EntryTol)
                ? head : EntryDeg;
            _armed = true;
        }

        void ApplyPercent(double pct)
        {
            _percent = Math.Max(0, Math.Min(100, pct));
            PercentText.Text = _percent.ToString("0") + "%";
            double track = TrackHost != null ? TrackHost.ActualWidth : 0;
            ProgressFill.Width = Math.Max(0, track * _percent / 100.0);
        }

        void OnWindowDrag(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        }

        void OnClose(object sender, RoutedEventArgs e)
        {
            if (_installing) return;   // 安装中不允许关闭
            Close();
        }

        void OnBrowse(object sender, RoutedEventArgs e)
        {
            if (_installing) return;
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog())
            {
                dlg.Description = "选择安装位置";
                dlg.UseDescriptionForTitle = true;
                try { dlg.SelectedPath = PathBox.Text; } catch { }
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    PathBox.Text = dlg.SelectedPath;
                }
            }
        }

        async void OnActionClick(object sender, RoutedEventArgs e)
        {
            if (_installing) return;

            if (_installed)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(Path.Combine(_installedDir, "BlackSharkCtrl.WinUI.exe"))
                    {
                        WorkingDirectory = _installedDir,
                        UseShellExecute = true   // 目标 exe 需要管理员：必须交给 Shell 才会弹 UAC，否则 740 被吞掉
                    });
                }
                catch { }
                Close();
                return;
            }

            string dir = (PathBox.Text ?? "").Trim();
            if (dir.Length == 2 && dir[1] == ':') dir += "\\";   // "D:" → "D:\"；不要 TrimEnd('\\')，否则 "D:\" 会变盘符相对路径
            if (string.IsNullOrEmpty(dir))
            {
                StatusText.Text = "请选择安装位置";
                return;
            }
            // 安装器以普通权限运行：Program Files / Windows / 系统盘根目录这些位置写不进去，提前拦截而不是装到一半失败
            try
            {
                string full = Path.GetFullPath(dir);
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                bool blocked =
                    full.StartsWith(pf, StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(pf86, StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(win, StringComparison.OrdinalIgnoreCase) ||
                    (full.Length <= 3 && full.EndsWith(":\\", StringComparison.Ordinal));   // C:\ 根
                if (blocked)
                {
                    StatusText.Text = "该位置需要管理员权限，请选择其他目录（例如 D:\\BlackSharkCtrl）";
                    return;
                }
            }
            catch { }

            _installing = true;
            ActionBtn.IsEnabled = false;
            PathBox.IsEnabled = false;
            BrowseBtn.IsEnabled = false;
            StatusText.Text = "正在准备…";
            ApplyPercent(0);

            var progress = new Progress<InstallProgress>(p =>
            {
                ApplyPercent(p.Percent);
                StatusText.Text = p.Status;
            });

            try
            {
                await Task.Run(() => InstallEngine.InstallAsync(dir, progress));
                _installing = false;
                _installed = true;
                _installedDir = dir;
                StatusText.Text = "安装完成";
                ApplyPercent(100);
                ShowCompleteRing();
                ActionBtn.IsEnabled = true;
                ActionBtn.Content = "启动应用";
            }
            catch (Exception ex)
            {
                _installing = false;
                ActionBtn.IsEnabled = true;
                PathBox.IsEnabled = true;
                BrowseBtn.IsEnabled = true;
                StatusText.Text = "安装失败：" + ex.Message;
            }
        }
    }
}
