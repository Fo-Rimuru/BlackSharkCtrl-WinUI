using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BlackSharkCtrl.Showcase
{
    /// <summary>
    /// 转圈 → 打勾 是一段连续运动：
    /// 1) 完成信号到达后弧头继续匀速转（不减速、不停顿），等它自然转到圆环左上的
    ///    "拐出点"，拐出位置因此固定、形状稳定；
    /// 2) 弧头从拐出点沿切线拐出轨道、用一条直线插到勾起点（勾的第一笔就是这条直线的延长）；
    /// 3) 弧头落到勾起点的那一刻，弧本体淡出退场，勾接着往下画完。
    /// 头部位置/速度处处连续，所以看不到"转圈结束 / 打勾开始"的分界；
    /// 弧一退场勾就接着长，也不会在勾后面拖一长节尾巴。
    /// </summary>
    public partial class MainWindow : Window
    {
        enum Phase { Spin, Morph, Hold }

        Phase _phase = Phase.Spin;
        static readonly Stopwatch Clock = Stopwatch.StartNew();   // 两个演示窗口共用，进度保持同步
        double _phaseStart;

        const double SpinTime = 7.2;      // 演示：多转几圈，方便看变速（正式 2.4）
        const double HoldTime = 1.7;      // 勾停留展示
        const double ProgressTime = 3.0;  // 进度演示：0→100% 用时
        const double SpinPeriod = 1.8;    // 一圈 1.8s（参考 WinUI 3 加载环节奏）
        const double SpinSweepDeg = 270;  // 固定 3/4 弧
        const double SpinWobble = 0.12;   // 转圈转速呼吸（轻微，视觉主要靠弧长伸缩）
        const double SpinSweepCenter = 260.0; // 弧长伸缩中心（260±40 = 220°~300°，缺口 60°~140° 更明显）
        const double SpinSweepAmp = 40.0;
        const double SpinSweepPeriod = 2.0; // 弧长伸缩周期（WinUI 3 为 2s）
        const double DegPerSec = 360.0 / SpinPeriod;

        // ── 96x96 画布几何 ──
        const double Cx = 48, Cy = 48, R = 44;
        const double ArcSpan = 2 * Math.PI * R * SpinSweepDeg / 360.0; // 270° 弧长
        const double HeadSpeed = 2 * Math.PI * R / SpinPeriod;         // 弧头线速度 px/s
        static readonly Point HookA = new Point(30, 50);               // 勾起点
        static readonly Point HookB = new Point(44, 64);               // 勾第一笔终点
        static readonly Point HookC = new Point(68, 36);               // 勾第二笔终点
        const double TailSpeed = 145.0;   // 画勾第二笔的起始速度（px/s）

        // 弧头拐出点：206°（圆环左上），从这里用一条直线正好插到勾起点
        const double EntryDeg = 206.0;
        const double FailEntryDeg = 225.0;   // 失败版：弧头沿 X 的一条对角线方向进入圆心
        const double EntryTol = 6.0;      // 弧头刚好在附近时就地拐出，省掉等一圈
        const double OutLead = 4.0;       // 拐出时先沿切线走一小段，接缝处才不硬折
        const double ArcFadeTime = 0.20;  // 弧退场（淡出）时长
        static readonly string FlagDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "BlackSharkCtrl-Showcase");
        static readonly bool LinkedMode = HasFlag("--linked") || System.IO.File.Exists(System.IO.Path.Combine(FlagDir, "LINKED"));
        static readonly bool FailPulseMode = System.IO.File.Exists(System.IO.Path.Combine(FlagDir, "FAILMODE_C"));
        

        // 失败符号：红叉。弧头先拐进圆心，叉从中心向四个角同时长出（无跳笔、无断线）
        static readonly Point FailCenter = new Point(48, 48);
        static readonly Point FailA = new Point(34, 34);
        static readonly Point FailB = new Point(62, 62);
        static readonly Point FailC = new Point(62, 34);
        static readonly Point FailD = new Point(34, 62);
        const double FailXDur = 0.75;      // 叉长满的时长（从 morph 开始，带轻微过冲）

        // ── morph 运行时 ──
        bool _armed;          // 完成信号已到，等弧头转到拐出点
        double _entryDeg;     // 本次的拐出角
        readonly double _timeScale = EnvTimeScale();   // 调试用慢放（RING_SLOW=3）
        List<Point> _pathPts;
        List<double> _pathS;
        double _pathLen;
        List<Point> _seg2Pts;      // 失败符号第二笔（独立路径）
        List<double> _seg2S;
        double _seg2Len;
        Ellipse[] _dots;           // 失败时环碎成的光点
        Point[] _dotStart;
        Point[] _dotVel;
        const int DotCount = 48;
        double _headStart;    // 弧头在路径上的起点（= 270° 弧长）
        double _posHookA;     // 勾起点在路径上的位置
        double _posHookB;     // 勾第一笔终点在路径上的位置
        double _morphStart;
        double _morphDur;
        double _morphDurCore;
        double _seg1T, _seg1D, _seg1A;   // 拐出 + 勾第一笔（匀减速到 TailSpeed）
        double _seg2D, _seg2A;           // 勾第二笔（从容减速到 0）
        double _v0;                      // morph 起始线速度（= R * 转圈末角速度）
        double _tArcFade;                // 弧头落到勾起点的时刻（弧从这时开始退场）
        double _spinAngle;               // 转圈角度（按帧累积，支持收尾减速）
        double _spinOmega;               // 当前角速度 rad/s（morph 起始线速度 = R * _spinOmega）
        double _lastT;                   // 上一帧时间
        double _targetAngle;             // 弧头到达拐出角时的累计角度
        double _spinSweep = 270.0;       // 转圈弧长（Windows 式伸缩）
        double _armTime;                 // 完成信号到达的时刻

        bool _failMode;      // 实例级：失败版
        bool _progressMode;  // 实例级：进度环版

        public MainWindow() : this(false, false, 120, 120) { }

        public MainWindow(bool failMode, bool progressMode, double left, double top)
        {
            InitializeComponent();
            _failMode = failMode;
            _progressMode = progressMode;
            Left = left;
            Top = top;
            TitleText.Text = (progressMode ? "进度" : "转圈") + " · " + (failMode ? "失败" : "成功");

            // 失败用的光点：36 个小圆点，默认隐藏，morph 时从环的位置散开
            _dots = new Ellipse[DotCount];
            _dotStart = new Point[DotCount];
            _dotVel = new Point[DotCount];
            for (int i = 0; i < DotCount; i++)
            {
                var e = new Ellipse { Width = 5, Height = 5, Fill = Brushes.White, Opacity = 0, IsHitTestVisible = false };
                _dots[i] = e;
                Particles.Children.Add(e);
            }
            CompositionTarget.Rendering += OnRendering;
            MouseLeftButtonDown += (s, ev) => { if (ev.ButtonState == MouseButtonState.Pressed) DragMove(); };
        }

        void OnRendering(object sender, EventArgs e)
        {
            double t = Clock.Elapsed.TotalSeconds;
            double elapsed = t - _phaseStart;

            switch (_phase)
            {
                case Phase.Spin:
                    {
                        double dt = Math.Min(0.05, t - _lastT);
                        _lastT = t;

                        // 进度环演示：从 0 开始走进度，到 100% 进入完成/失败过渡
                        if (_progressMode)
                        {
                            double prog = Clamp01(elapsed / ProgressTime);
                            _spinAngle = 360.0 * prog;
                            RingArcA.Data = ArcGeometry(-90, 360 * prog);
                            RingArcA.Opacity = 1;
                            StatusText.Text = $"正在安装… {prog * 100:F0}%";
                            if (prog >= 1)
                            {
                                _entryDeg = _failMode ? FailEntryDeg : EntryDeg;
                                _spinOmega = 174.0 / R;   // 进度环没有旋转速度，给一个衔接初速
                                BeginMorph(t);
                                return;
                            }
                            break;
                        }

                        // 转圈角度按帧累积：平时匀速 0.9s/圈；完成信号后，弧头接近拐出角的最后
                        // 90° 里逐渐减速（像 Windows 进度环收尾那一下），到点位再拐出，速度连续。
                        if (!_armed && elapsed >= SpinTime)
                        {
                            // 完成信号：挑一个固定的拐出角，并记下"弧头到达它"的累计角度
                            double refDeg = _failMode ? FailEntryDeg : EntryDeg;
                            double head = Mod360(_spinAngle + SpinSweepDeg);
                            _entryDeg = (head >= refDeg - EntryTol && head <= refDeg + EntryTol)
                                ? head : refDeg;
                            _targetAngle = _spinAngle + Mod360(_entryDeg - (_spinAngle + SpinSweepDeg));
                            _armed = true;
                            _armTime = t;
                        }

                        // Windows 式"呼吸"变速：每圈内先快后慢（平均速度不变，弧度 ±SpinWobble）
                        double beat = 1.0 + SpinWobble * Math.Sin(2 * Math.PI * (t % SpinPeriod) / SpinPeriod);
                        double wDegPerSec = DegPerSec * beat;
                        double slow = 1.0;
                        if (_armed)
                        {
                            double gapA = Math.Max(0.0, _targetAngle - _spinAngle);
                            if (gapA < 90)
                            {
                                // 目标速度随 gap 收窄降到 0.55×；从 armed 起 0.12s 平滑引入，避免速度突变
                                double target = 0.55 + 0.45 * (gapA / 90.0);
                                double ramp = Clamp01((t - _armTime) / 0.12);
                                slow = 1.0 - (1.0 - target) * ramp;
                            }
                        }
                        double step = wDegPerSec * slow * dt;

                        if (_armed && _spinAngle + step >= _targetAngle)
                        {
                            // 本帧会跨过拐出点：回推到"弧头恰好到达"的时刻，位置不超冲、不跳
                            double gapA = Math.Max(0.0, _targetAngle - _spinAngle);
                            double tE = (t - dt) + gapA / Math.Max(1.0, wDegPerSec * slow);
                            _spinAngle = _targetAngle;
                            _spinOmega = wDegPerSec * slow * Math.PI / 180.0;
                            BeginMorph(tE);
                            return;
                        }

                        _spinAngle += step;
                        _spinOmega = wDegPerSec * slow * Math.PI / 180.0;   // 供 morph 起始速度使用
                        double sweepNow = SpinSweepCenter + SpinSweepAmp * Math.Sin(2.0 * Math.PI * t / SpinSweepPeriod);
                        _spinSweep = sweepNow;
                        RingArcA.Data = ArcGeometry(_spinAngle, sweepNow);
                    }
                    break;

                case Phase.Morph:
                    {
                        double tau = t - _morphStart;
                        if (tau < 0)
                        {
                            // 弧头还没转到拐出点：继续照常转圈（最多一两帧）
                            _spinAngle += DegPerSec * (t - _lastT);
                            _lastT = t;
                            RingArcA.Data = ArcGeometry(_spinAngle, _spinSweep);
                            return;
                        }
                        if (tau >= _morphDur)
                        {
                            FinishMorph();
                            _phase = Phase.Hold;
                            _phaseStart = t;
                            return;
                        }
                        RenderMorph(tau);
                    }
                    break;

                case Phase.Hold:
                    {
                        if (elapsed >= HoldTime)
                        {
                            ResetCycle(t);
                            return;
                        }
                        // 演示循环：停留最后 0.3s 把符号淡出，下次转圈再从 0 淡入，循环播放才不闪
                        double fade = HoldTime - elapsed;
                        if (fade < 0.3)
                        {
                            HookPath.Opacity = Math.Max(0, fade / 0.3);
                            HookPath2.Opacity = HookPath.Opacity;
                        }
                    }
                    break;
            }
        }

        // ───────────────────────── 完成过渡 ─────────────────────────

        void BeginMorph(double t0)
        {
            // 进度模式：headDeg 传 entry+360，让整圈弧的起点/终点都落在入口点上（缺口与拐出同侧）
            double buildHead = _progressMode ? _entryDeg + 360.0 : _entryDeg;
            BuildPath(buildHead, _progressMode ? 360.0 : _spinSweep);

            // 头部速度剖面：拐出 + 勾第一笔从 307 减速到 TailSpeed，
            // 勾第二笔再从容减速到 0（像手写收笔），接缝处速度连续。
            _seg1D = Math.Max(1.0, _posHookB - _headStart);
            _seg2D = Math.Max(1.0, _failMode ? _seg2Len : _pathLen - _posHookB);
            // 起始线速度与转圈末速度连续（转圈收尾已减速，这里别再用恒定 307 硬接）
            double v0 = Math.Max(TailSpeed + 20.0, R * _spinOmega);
            double v1 = TailSpeed;
            _v0 = v0;
            _seg1A = Math.Max(1.0, (v0 * v0 - v1 * v1) / (2 * _seg1D));
            _seg2A = v1 * v1 / (2 * _seg2D);
            if (_failMode)
            {
                // 失败版：弧头拐进圆心（用 1-(1-u)² 减速，初速正好 = v0），叉从中心长出来
                _morphDurCore = FailXDur;
                _seg1T = _morphDurCore;
                _tArcFade = _morphDurCore;
            }
            else
            {
                _seg1T = (v0 - v1) / _seg1A;
                _morphDurCore = _seg1T + v1 / _seg2A;
            }
            _morphDur = _morphDurCore * _timeScale;

            // 弧头落到勾起点的时刻：从这里开始弧退场、勾接手
            double dA = _posHookA - _headStart;
            if (dA <= _seg1D)
            {
                double disc = _v0 * _v0 - 2 * _seg1A * dA;
                _tArcFade = (_v0 - Math.Sqrt(Math.Max(0, disc))) / _seg1A;
            }
            else
            {
                double d2 = Math.Min(_seg2D, dA - _seg1D);
                double disc = v1 * v1 - 2 * _seg2A * d2;
                _tArcFade = _seg1T + (v1 - Math.Sqrt(Math.Max(0, disc))) / _seg2A;
            }

            _morphStart = t0;
            _phaseStart = t0;
            _phase = Phase.Morph;

            if (_failMode)
            {
                // 环碎成光点：从当前弧覆盖的角度范围里取点
                BeginFailParticles(_progressMode ? -90.0 : _entryDeg - 270.0,
                                   _progressMode ? 360.0 : 270.0);
            }

            try
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(FlagDir, "diag.txt"),
                    $"linked={LinkedMode} scale={_timeScale} core={_morphDurCore:F3} dur={_morphDur:F3} " +
                    $"seg1T={_seg1T:F3} seg1A={_seg1A:F1} seg1D={_seg1D:F2} seg2A={_seg2A:F1} seg2D={_seg2D:F2} " +
                    $"headStart={_headStart:F2} posA={_posHookA:F2} posB={_posHookB:F2} len={_pathLen:F2} tArcFade={_tArcFade:F3}");
            }
            catch { }

            // 底环淡出、线条青绿→绿：与运动同时开始，不另起一段
            RingBase.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, TimeSpan.FromMilliseconds(320))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                });

            var brush = RingArcA.Stroke as SolidColorBrush;
            if (brush == null || brush.IsFrozen)
            {
                brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFFFFF"));
                RingArcA.Stroke = brush;
            }
            // 颜色渐变贯穿整个过程：白 → 成功绿 / 失败红（符号与弧色同色）
            var signColor = (Color)ColorConverter.ConvertFromString(_failMode ? "#E5484D" : "#4CD137");
            HookPath.Stroke = new SolidColorBrush(signColor);
            HookPath2.Stroke = new SolidColorBrush(signColor);
            double colorMs = Math.Max(150.0, _morphDurCore * _timeScale * 1000.0);
            brush.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(signColor, TimeSpan.FromMilliseconds(colorMs)));

            RingArcA.BeginAnimation(OpacityProperty, null);
            RingArcA.Opacity = 1;
            RingArcA.Visibility = Visibility.Visible;
            HookPath.BeginAnimation(OpacityProperty, null);
            HookPath.Opacity = 1;
            HookPath.Visibility = Visibility.Collapsed;
            HookPath2.BeginAnimation(OpacityProperty, null);
            HookPath2.Opacity = 1;
            HookPath2.Visibility = Visibility.Collapsed;
            StatusText.Text = _failMode ? "安装失败" : "安装完成";
        }

        void RenderMorph(double tau)
        {
            if (_failMode) { RenderMorphFail(tau); return; }

            double headS = _headStart + HeadTravel(tau);
            double tauCore = tau / _timeScale;

            if (LinkedMode)
            {
                // 连体模式：弧和勾是同一笔。弧头拐进中心画勾的同时，拖尾（弧）一路缩短，
                // 勾画完时拖尾正好缩到勾起点（弧消失）—— 不会留一长截拖尾在后面。
                double tailS = LinkedTail(tau);
                double arcHead = Math.Min(headS, _posHookA);
                if (arcHead - tailS > 0.8) RingArcA.Data = SliceGeometry(tailS, arcHead);
                else RingArcA.Data = null;

                RingArcA.Opacity = 1;

                if (headS > _posHookA) PaintSign(headS);
                return;
            }

            // 分离模式：弧（圆周 + 拐出直线）头部最多走到勾起点，弧长保持 270°；
            // 弧头往勾起点拐的这段时间里弧整体淡出，落到勾起点时刚好透明，勾从同一点起笔。
            double arcH = Math.Min(headS, _posHookA);
            double tail = Math.Max(0, arcH - ArcSpan);
            if (arcH - tail > 1.0) RingArcA.Data = SliceGeometry(tail, arcH);
            else RingArcA.Data = null;

            double fade = 1 - Clamp01(tauCore / Math.Max(0.06, _tArcFade));
            RingArcA.Opacity = fade;
            if (fade <= 0.001) RingArcA.Visibility = Visibility.Collapsed;

            if (headS > _posHookA) PaintSign(headS);
        }

        /// <summary>连体模式：弧尾从 0 匀速追到勾起点，与勾的生长同步（勾画完时拖尾正好缩没）。</summary>
        double LinkedTail(double tau)
        {
            tau /= _timeScale;
            if (tau <= 0) return 0;
            return _posHookA * Math.Min(1.0, tau / Math.Max(0.05, _morphDurCore));
        }

        /// <summary>失败版：方案 C（红环脉冲 + X 弹入）或粒子粉碎（默认）。</summary>
        void RenderMorphFail(double tau)
        {
            if (FailPulseMode) { RenderFailPulse(tau); return; }

            double tauCore = tau / _timeScale;

            // 环被光点替代：快速淡出
            RingArcA.Opacity = 1 - Clamp01(tauCore / 0.12);
            if (RingArcA.Opacity <= 0.001)
            {
                RingArcA.Opacity = 0;
                RingArcA.Visibility = Visibility.Collapsed;
            }

            UpdateFailParticles(tauCore);
            PaintFailX(EaseOutBack(Clamp01((tauCore - 0.10) / 0.45)));
        }

        /// <summary>方案 C：环变红 + 轻微脉冲（缺口补齐成整圈），X 从中心弹入，环保留。</summary>
        void RenderFailPulse(double tau)
        {
            double tauCore = tau / _timeScale;
            double sweep = _progressMode ? 360.0 : 270.0 + 90.0 * Clamp01(tauCore / 0.25);
            double startDeg = _progressMode ? -90.0 : _spinAngle;
            RingArcA.Data = ArcGeometry(startDeg, sweep);
            RingArcA.Opacity = 1;

            double pulse = 1 + 0.06 * Math.Sin(Math.PI * Clamp01(tauCore / 0.35));
            RingScale.ScaleX = pulse;
            RingScale.ScaleY = pulse;

            PaintFailX(EaseOutBack(Clamp01((tauCore - 0.10) / 0.45)));
        }

        /// <summary>初始化碎点：沿弧均匀取 36 个点，速度 = 径向向外 + 少量切向。</summary>
        void BeginFailParticles(double startDeg, double sweepDeg)
        {
            for (int i = 0; i < DotCount; i++)
            {
                double ang = startDeg + sweepDeg * i / (DotCount - 1);
                double rad = ang * Math.PI / 180.0;
                _dotStart[i] = new Point(Cx + R * Math.Cos(rad), Cy + R * Math.Sin(rad));
                double tx = -Math.Sin(rad), ty = Math.Cos(rad);
                double k = 34 + (i % 5) * 11;             // 径向速度 34~78 px/s
                double side = ((i % 3) - 1) * 15;         // 切向抖动，避免完全放射状
                _dotVel[i] = new Point(Math.Cos(rad) * k + tx * side, Math.Sin(rad) * k + ty * side);
                _dots[i].Opacity = 0;
            }
        }

        /// <summary>光点散开 + 淡出 + 缩小（解析式，不依赖帧间隔）。</summary>
        void UpdateFailParticles(double tauCore)
        {
            const double life = 0.70;
            double t = Math.Min(tauCore, life);
            double u = t / life;
            double op = 1 - Clamp01((t - 0.30) / 0.40);   // 前 0.3s 全亮，之后淡出
            for (int i = 0; i < DotCount; i++)
            {
                var p = _dotStart[i];
                var v = _dotVel[i];
                double x = p.X + v.X * t;
                double y = p.Y + v.Y * t;
                double rr = 6.0 * (1 - 0.40 * u);
                _dots[i].Opacity = op;
                _dots[i].Width = rr;
                _dots[i].Height = rr;
                Canvas.SetLeft(_dots[i], x - rr / 2);
                Canvas.SetTop(_dots[i], y - rr / 2);
            }
        }

        /// <summary>轻微过冲的缓出（叉长满时弹一下，收尾更利落）。</summary>
        static double EaseOutBack(double u)
        {
            const double c1 = 1.4;
            const double c3 = c1 + 1;
            double v = 1 + c3 * Math.Pow(u - 1, 3) + c1 * Math.Pow(u - 1, 2);
            return Math.Min(1.12, Math.Max(0, v));
        }

        /// <summary>画失败叉：四条线段从圆心按进度 p 同时向四个角生长。</summary>
        void PaintFailX(double p)
        {
            if (p <= 0.001)
            {
                HookPath.Data = null;
                HookPath.Visibility = Visibility.Collapsed;
                return;
            }
            HookPath.Visibility = Visibility.Visible;
            var geo = new PathGeometry();
            Point[] ends = { FailA, FailB, FailC, FailD };
            foreach (var e in ends)
            {
                double dx = e.X - FailCenter.X, dy = e.Y - FailCenter.Y;
                var tip = new Point(FailCenter.X + dx * p, FailCenter.Y + dy * p);
                var fig = new PathFigure { StartPoint = FailCenter, IsClosed = false };
                fig.Segments.Add(new LineSegment(tip, true));
                geo.Figures.Add(fig);
            }
            HookPath.Data = geo;
        }

        void FinishMorph()
        {
            HookPath.Visibility = Visibility.Visible;
            HookPath.Opacity = 1;
            if (_failMode && FailPulseMode)
            {
                // 方案 C：红环保持整圈 + X
                RingArcA.Opacity = 1;
                RingArcA.Visibility = Visibility.Visible;
                RingArcA.Data = ArcGeometry(_progressMode ? -90.0 : _spinAngle, 360.0);
                RingScale.ScaleX = 1;
                RingScale.ScaleY = 1;
                PaintFailX(1);
                return;
            }
            RingArcA.Data = null;
            RingArcA.Opacity = 0;
            RingArcA.Visibility = Visibility.Collapsed;
            if (_failMode) PaintFailX(1);
            else PaintSign(_pathLen);
        }

        /// <summary>头部在 morph 中的前进距离（两段匀减速，接缝速度连续、终点速度为 0）。</summary>
        double HeadTravel(double tau)
        {
            tau /= _timeScale;
            if (tau <= 0) return 0;
            if (tau <= _seg1T)
                return _v0 * tau - 0.5 * _seg1A * tau * tau;

            double t2 = tau - _seg1T;
            double s = TailSpeed * t2 - 0.5 * _seg2A * t2 * t2;
            if (s < 0) s = 0;
            if (s > _seg2D) s = _seg2D;
            return _seg1D + s;
        }

        /// <summary>弧尾在这个时刻之后就不再收缩（弧已经退场，尾巴追到哪都看不见了）。</summary>
        double TailTravel(double tau)
        {
            tau /= _timeScale;
            if (tau <= 0) return 0;
            double tEnd = _tArcFade + ArcFadeTime;
            if (tau >= tEnd) return _posHookA;
            // 弧退场这段时间里，尾巴线性追到勾起点，保证它比淡出更早到位
            double p = tau / tEnd;
            return _posHookA * p;
        }

        // ───────────────────────── 复合路径 ─────────────────────────

        /// <summary>
        /// 路径 = 圆周（弧尾 270° 起，顺时针走到拐出角）+ 沿切线一小段 + 直线插到勾起点 + 勾两笔。
        /// </summary>
        void BuildPath(double headDeg, double sweepDeg)
        {
            double h = Mod360(headDeg);
            double entry;
            double delta;
            double refDeg = _failMode ? FailEntryDeg : EntryDeg;
            if (h >= refDeg - EntryTol && h <= refDeg + EntryTol)
            {
                entry = h;
                delta = 0;
            }
            else if (h < refDeg)
            {
                entry = refDeg;
                delta = refDeg - h;
            }
            else
            {
                entry = refDeg;
                delta = 360.0 - h + refDeg;
            }

            _pathPts = new List<Point>(600);
            _pathS = new List<double>(600);

            double acc = 0;
            Point last = default;
            bool hasLast = false;

            void Add(Point p)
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

            void AddLine(Point a, Point b)
            {
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                int n = Math.Max(2, (int)Math.Ceiling(len / 2.0));
                for (int i = 1; i <= n; i++)
                {
                    double u = i / (double)n;
                    Add(new Point(a.X + dx * u, a.Y + dy * u));
                }
            }

            // 1) 圆周段：从弧头后方 270° 一直走到拐出角
            // 弧尾起点：正常用 headDeg - sweep（与转圈时弧的位置连续）；
            // 进度模式传 headDeg = entry + 360，弧尾就落在入口点同侧，缺口与拐出方向一致。
            double a0 = headDeg - sweepDeg;
            double a1 = a0 + sweepDeg + delta;
            int steps = Math.Max(2, (int)Math.Ceiling((a1 - a0) / 1.5));
            for (int i = 0; i <= steps; i++)
            {
                double a = a0 + (a1 - a0) * i / steps;
                double rad = a * Math.PI / 180.0;
                Add(new Point(Cx + R * Math.Cos(rad), Cy + R * Math.Sin(rad)));
            }
            _headStart = acc;   // 弧头（角度 h 处）的位置

            // 2) 拐出：先沿圆周切线走 OutLead（接缝处切线连续），再一条直线插到符号起点
            double er = entry * Math.PI / 180.0;
            double ex = Cx + R * Math.Cos(er), ey = Cy + R * Math.Sin(er);
            double tx = -Math.Sin(er), ty = Math.Cos(er);          // 顺时针切线
            double outLead = _failMode ? 2.0 : 0.0;   // 成功版不加前导，拐出直线与勾第一笔严格共线（勾不歪）
            var lead = new Point(ex + tx * outLead, ey + ty * outLead);
            Add(lead);
            AddLine(lead, _failMode ? FailCenter : HookA);
            _posHookA = acc;

            // 3) 符号：成功 = 勾两笔（连续路径）；失败 = 弧头到圆心为止（叉由 PaintFailX 从中心长出）
            if (!_failMode)
            {
                AddLine(HookA, HookB);
                _posHookB = acc;
                AddLine(HookB, HookC);
                _pathLen = acc;
            }
            else
            {
                _posHookB = acc;
                _pathLen = acc;
            }
            _seg2Pts = null;
            _seg2S = null;
            _seg2Len = 0;
        }

        /// <summary>画弧：路径上 [tailS, headS]（headS 不超过勾起点）。</summary>
        void PaintArc(double tailS, double headS)
        {
            if (headS > _posHookA) headS = _posHookA;
            if (tailS < 0) tailS = 0;
            if (tailS > headS) tailS = headS;
            RingArcA.Data = SliceGeometry(tailS, headS);
        }

        /// <summary>画符号（勾/叉）：成功 = [勾起点, headS]；失败 = 叉第一笔 + 抬笔后的第二笔。</summary>
        void PaintSign(double headS)
        {
            if (_pathPts == null || _pathPts.Count == 0) return;
            if (headS <= _posHookA) return;
            HookPath.Visibility = Visibility.Visible;
            double p1 = Math.Min(headS, _pathLen);
            HookPath.Data = SliceGeometry(_pathPts, _pathS, _posHookA, p1);

            if (_failMode && headS > _pathLen && _seg2Pts != null)
            {
                double d2 = Math.Min(headS - _pathLen, _seg2Len);
                if (d2 > 0.05)
                {
                    HookPath2.Visibility = Visibility.Visible;
                    HookPath2.Data = SliceGeometry(_seg2Pts, _seg2S, 0, d2);
                }
            }
        }

        PathGeometry SliceGeometry(double tailS, double headS)
        {
            return SliceGeometry(_pathPts, _pathS, tailS, headS);
        }

        PathGeometry SliceGeometry(List<Point> ptsSrc, List<double> cum, double tailS, double headS)
        {
            if (ptsSrc == null || ptsSrc.Count == 0) return new PathGeometry();
            var pts = new List<Point>(64);
            pts.Add(PathAt(ptsSrc, cum, tailS));
            for (int i = 0; i < cum.Count; i++)
            {
                double s = cum[i];
                if (s > tailS + 0.08 && s < headS - 0.08) pts.Add(ptsSrc[i]);
            }
            pts.Add(PathAt(ptsSrc, cum, headS));

            var fig = new PathFigure { StartPoint = pts[0], IsClosed = false };
            if (pts.Count > 1)
            {
                var seg = new PolyLineSegment();
                for (int i = 1; i < pts.Count; i++) seg.Points.Add(pts[i]);
                fig.Segments.Add(seg);
            }
            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            return geo;
        }

        Point PathAt(List<Point> ptsSrc, List<double> cum, double s)
        {
            if (ptsSrc == null || ptsSrc.Count == 0) return new Point(Cx, Cy);
            double total = cum[cum.Count - 1];
            if (s <= 0) return ptsSrc[0];
            if (s >= total) return ptsSrc[ptsSrc.Count - 1];

            int lo = 0, hi = cum.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (cum[mid] < s) lo = mid + 1;
                else hi = mid;
            }
            if (lo <= 0) return ptsSrc[0];
            double s0 = cum[lo - 1], s1 = cum[lo];
            double u = (s1 - s0) < 1e-9 ? 0 : (s - s0) / (s1 - s0);
            Point a = ptsSrc[lo - 1], b = ptsSrc[lo];
            return new Point(a.X + (b.X - a.X) * u, a.Y + (b.Y - a.Y) * u);
        }

        Point PathAt(double s)
        {
            return PathAt(_pathPts, _pathS, s);
        }

        // ───────────────────────── 辅助 ─────────────────────────

        void ResetCycle(double t)
        {
            RingArcA.BeginAnimation(OpacityProperty, null);
            RingArcA.Opacity = 0;
            RingArcA.Visibility = Visibility.Visible;
            RingArcA.Stroke = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFFFFF"));
            RingScale.ScaleX = 1;
            RingScale.ScaleY = 1;
            RingArcA.Data = ArcGeometry(0, SpinSweepDeg);
            RingArcA.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, TimeSpan.FromMilliseconds(260))
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                });

            HookPath.BeginAnimation(OpacityProperty, null);
            HookPath.Opacity = 1;
            HookPath.Visibility = Visibility.Collapsed;
            HookPath.Data = null;
            HookPath2.BeginAnimation(OpacityProperty, null);
            HookPath2.Opacity = 1;
            HookPath2.Visibility = Visibility.Collapsed;
            HookPath2.Data = null;
            if (_dots != null)
            {
                foreach (var d in _dots) d.Opacity = 0;
            }

            RingBase.BeginAnimation(OpacityProperty, null);
            RingBase.Opacity = 1;

            _armed = false;
            _entryDeg = 0;
            _spinAngle = 0;
            _lastT = t;
            _phase = Phase.Spin;
            _phaseStart = t;
            _morphStart = 0;
            StatusText.Text = "正在安装…";
        }

        static double Clamp01(double v)
        {
            return v < 0 ? 0 : (v > 1 ? 1 : v);
        }

        static double Mod360(double a)
        {
            a %= 360.0;
            if (a < 0) a += 360.0;
            return a;
        }

        static bool HasFlag(string flag)
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static double EnvTimeScale()
        {
            // 优先命令行参数 --slow 4；其次 _gif\SLOW.txt 文件（环境变量/参数在部分启动方式下不可靠）
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--slow" && double.TryParse(args[i + 1], out double v) && v > 0.1) return v;
            }
            try
            {
                var p = System.IO.Path.Combine(FlagDir, "SLOW.txt");
                if (System.IO.File.Exists(p)
                    && double.TryParse(System.IO.File.ReadAllText(p).Trim(), out double f) && f > 0.1)
                    return f;
            }
            catch { }
            return 1.0;
        }

        static PathGeometry ArcGeometry(double startDeg, double sweepDeg)
        {
            const double cx = 48, cy = 48, r = 44;
            if (sweepDeg > 359.5) sweepDeg = 359.5;
            if (sweepDeg < 0.5) sweepDeg = 0.5;

            Point P(double deg)
            {
                double rad = deg * Math.PI / 180.0;
                return new Point(cx + r * Math.Cos(rad), cy + r * Math.Sin(rad));
            }

            var figure = new PathFigure { StartPoint = P(startDeg), IsClosed = false };
            figure.Segments.Add(new ArcSegment(
                P(startDeg + sweepDeg), new Size(r, r), 0, sweepDeg > 180,
                SweepDirection.Clockwise, true));

            var geo = new PathGeometry();
            geo.Figures.Add(figure);
            return geo;
        }
    }
}





























