using System;
using System.Collections.Generic;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace BlackShark
{
    /// <summary>
    /// 温度→转速曲线绘制（静态绘制 + 实时温度指示）。
    /// 坐标范围与 WinForms 版 CurvePanel 保持一致：温度 20–100℃、转速 1400–4900 RPM。
    /// </summary>
    public sealed partial class CurveView : UserControl
    {
        public const int TMin = 20;
        public const int TMax = 100;
        public const double RpmLo = 1400;
        public const double RpmHi = 4900;

        const double PadL = 64, PadR = 22, PadT = 20, PadB = 38;

        static readonly Color CGrid = Color.FromArgb(255, 0x33, 0x33, 0x3B);
        static readonly Color CGridStrong = Color.FromArgb(255, 0x3E, 0x3E, 0x48);
        static readonly Color CTextDim = Color.FromArgb(255, 0x7C, 0x7C, 0x86);
        static readonly Color CLine = Color.FromArgb(255, 0x32, 0xD7, 0xBE);
        static readonly Color CFill = Color.FromArgb(38, 0x32, 0xD7, 0xBE);
        static readonly Color CTemp = Color.FromArgb(255, 0xFF, 0x9F, 0x0A);
        static readonly Color CTarget = Color.FromArgb(255, 0x64, 0x9B, 0xFF);

        // 颜色→画刷缓存：重绘不再新建 SolidColorBrush（减少 WinRT 对象创建频率，也避开 .NET7 FromAbi 崩溃路径）
        static readonly Dictionary<uint, SolidColorBrush> _brushCache = new Dictionary<uint, SolidColorBrush>();

        static SolidColorBrush BrushFor(Color c)
        {
            uint key = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
            if (_brushCache.TryGetValue(key, out SolidColorBrush hit)) return hit;
            SolidColorBrush b = new SolidColorBrush(c);
            _brushCache[key] = b;
            return b;
        }
        readonly FontFamily _font = new FontFamily("Consolas, Microsoft YaHei UI");

        public CurveView()
        {
            InitializeComponent();
            SizeChanged += (s, e) => Redraw();
            Loaded += (s, e) => Redraw();

            // 拖拽编辑控制点
            Plot.PointerPressed += OnPlotPointerPressed;
            Plot.PointerMoved += OnPlotPointerMoved;
            Plot.PointerReleased += OnPlotPointerReleased;
            Plot.PointerCaptureLost += OnPlotPointerReleased;
        }

        /// <summary>用户拖完一个控制点后触发，宿主据此保存配置。</summary>
        public event EventHandler CurveChanged;

        int _drag = -1;

        int FindNearest(Point p)
        {
            if (_curve == null) return -1;
            int best = -1;
            double bestD = 26;
            for (int i = 0; i < _curve.Count; i++)
            {
                double dx = XForTemp(_curve.Temps[i]) - p.X;
                double dy = YForRpm(_curve.Rpms[i]) - p.Y;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d < bestD) { bestD = d; best = i; }
            }
            return best;
        }

        void OnPlotPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (_curve == null) return;
            Point p = e.GetCurrentPoint(Plot).Position;
            _drag = FindNearest(p);
            if (_drag >= 0) Plot.CapturePointer(e.Pointer);
        }

        void OnPlotPointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (_drag < 0 || _curve == null) return;
            Microsoft.UI.Input.PointerPoint pt = e.GetCurrentPoint(Plot);
            if (!pt.Properties.IsLeftButtonPressed) { _drag = -1; return; }

            Point p = pt.Position;
            int t = (int)Math.Round(TMin + (p.X - PadL) / PlotW * (TMax - TMin));
            int rpm = (int)Math.Round(RpmLo + (PadT + PlotH - p.Y) / PlotH * (RpmHi - RpmLo));

            int n = _curve.Count;
            if (_drag >= n) { _drag = -1; return; }
            int lo = (_drag == 0) ? TMin : _curve.Temps[_drag - 1] + 1;
            int hi = (_drag == n - 1) ? TMax : _curve.Temps[_drag + 1] - 1;
            if (t < lo) t = lo;
            if (t > hi) t = hi;

            _curve.Temps[_drag] = t;
            _curve.Rpms[_drag] = Calibration.Snap(Math.Max(Calibration.MinRpm, Math.Min(Calibration.MaxRpm, rpm)));
            _curve.Normalize();
            Redraw();
        }

        void OnPlotPointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (_drag < 0) return;
            _drag = -1;
            try { Plot.ReleasePointerCapture(e.Pointer); } catch { }
            EventHandler h = CurveChanged;
            if (h != null) h(this, EventArgs.Empty);
        }

        // ── 数据 ──
        FanCurve _curve;
        float _currentTemp = -1f;
        int _targetRpm = -1;

        public FanCurve Curve
        {
            get { return _curve; }
            set { _curve = value; Redraw(); }
        }

        // 动画用的当前位置（比 _currentTemp/_targetRpm 滞后，靠定时器追赶，避免瞬间跳动）
        double _animTemp = -1, _animRpm = -1;
        DispatcherTimer _animTimer;

        public void SetLive(float currentTemp, int targetRpm)
        {
            _currentTemp = currentTemp;
            _targetRpm = targetRpm;

            // 首次出现时直接落位，避免从 0 滑过来
            if (_animTemp < 0 && currentTemp > 0) _animTemp = currentTemp;
            if (_animRpm < 0 && targetRpm > 0) _animRpm = targetRpm;

            if (_animTimer == null)
            {
                _animTimer = new DispatcherTimer();
                _animTimer.Interval = TimeSpan.FromMilliseconds(16);   // ~60fps
                _animTimer.Tick += delegate { AnimTick(); };
            }
            if (!_animTimer.IsEnabled) _animTimer.Start();
        }

        void AnimTick()
        {
            bool changed = false;

            if (_animTemp > 0)
            {
                double d = _currentTemp - _animTemp;
                if (Math.Abs(d) > 0.15) { _animTemp += d * 0.18; changed = true; }
                else if (Math.Abs(d) > 0.01) { _animTemp = _currentTemp; changed = true; }
            }
            if (_animRpm > 0)
            {
                double d = _targetRpm - _animRpm;
                if (Math.Abs(d) > 1.0) { _animRpm += d * 0.18; changed = true; }
                else if (Math.Abs(d) > 0.1) { _animRpm = _targetRpm; changed = true; }
            }

            if (changed) Redraw();
            else _animTimer.Stop();
        }

        // ── 坐标映射 ──
        double PlotW { get { return Math.Max(10, Plot.ActualWidth - PadL - PadR); } }
        double PlotH { get { return Math.Max(10, Plot.ActualHeight - PadT - PadB); } }

        double XForTemp(double t)
        {
            return PadL + (t - TMin) / (TMax - TMin) * PlotW;
        }

        double YForRpm(double rpm)
        {
            return PadT + PlotH - (rpm - RpmLo) / (RpmHi - RpmLo) * PlotH;
        }

        // ── 绘制 ──
        void Redraw()
        {
            if (Plot == null) return;
            Plot.Children.Clear();

            double w = Plot.ActualWidth, h = Plot.ActualHeight;
            if (w < 120 || h < 80) return;

            double right = PadL + PlotW;
            double bottom = PadT + PlotH;

            // 背景网格：温度竖线
            for (int t = TMin; t <= TMax; t += 10)
            {
                double x = XForTemp(t);
                AddLine(x, PadT, x, bottom, CGrid, 1);
                AddText(t + "°", x, bottom + 8, CTextDim, 11, HorizontalAlign.Center);
            }

            // 背景网格：转速横线
            for (int rpm = 1500; rpm <= 4500; rpm += 500)
            {
                double y = YForRpm(rpm);
                AddLine(PadL, y, right, y, CGrid, 1);
                AddText(rpm.ToString(), PadL - 10, y, CTextDim, 11, HorizontalAlign.Right, VerticalAlign.Center);
            }

            // 单位标注
            AddText("℃", right - 12, PadT - 4, CTextDim, 10, HorizontalAlign.Left);
            AddText("RPM", 6, PadT - 6, CTextDim, 10, HorizontalAlign.Left);

            if (_curve == null || _curve.Count < 2) return;

            int n = _curve.Count;
            var xs = new double[n];
            var ys = new double[n];
            for (int i = 0; i < n; i++)
            {
                xs[i] = XForTemp(_curve.Temps[i]);
                ys[i] = YForRpm(_curve.Rpms[i]);
            }

            // 曲线下方半透明填充
            var poly = new Polygon
            {
                Fill = BrushFor(CFill),
                Points = new PointCollection()
            };
            poly.Points.Add(new Point(xs[0], bottom));
            for (int i = 0; i < n; i++) poly.Points.Add(new Point(xs[i], ys[i]));
            poly.Points.Add(new Point(xs[n - 1], bottom));
            Plot.Children.Add(poly);

            // 曲线本体
            var line = new Polyline
            {
                Stroke = BrushFor(CLine),
                StrokeThickness = 2.4,
                StrokeLineJoin = PenLineJoin.Round,
                Points = new PointCollection()
            };
            for (int i = 0; i < n; i++) line.Points.Add(new Point(xs[i], ys[i]));
            Plot.Children.Add(line);

            // 控制点 + 数值标签
            for (int i = 0; i < n; i++)
            {
                var dot = new Ellipse
                {
                    Width = 9,
                    Height = 9,
                    Fill = BrushFor(Colors.White),
                    Stroke = BrushFor(CLine),
                    StrokeThickness = 2
                };
                Canvas.SetLeft(dot, xs[i] - 4.5);
                Canvas.SetTop(dot, ys[i] - 4.5);
                Plot.Children.Add(dot);

                string label = _curve.Temps[i] + "° / " + _curve.Rpms[i];
                double lx = xs[i] + 9;
                double ly = ys[i] - 20;
                if (lx + 74 > right) lx = xs[i] - 82;
                if (ly < PadT) ly = ys[i] + 8;
                AddText(label, lx, ly, Color.FromArgb(255, 0xC8, 0xC8, 0xD2), 11, HorizontalAlign.Left);
            }

            // 实时温度竖线
            if (_animTemp > 0)
            {
                double tx = XForTemp(Math.Min(TMax, Math.Max(TMin, _animTemp)));
                var vline = new Line
                {
                    X1 = tx, Y1 = PadT, X2 = tx, Y2 = bottom,
                    Stroke = BrushFor(CTemp),
                    StrokeThickness = 1.4,
                    StrokeDashArray = new DoubleCollection { 4, 3 }
                };
                Plot.Children.Add(vline);

                var marker = new Ellipse
                {
                    Width = 8,
                    Height = 8,
                    Fill = BrushFor(CTemp)
                };
                Canvas.SetLeft(marker, tx - 4);
                Canvas.SetTop(marker, PadT - 4);
                Plot.Children.Add(marker);

                string txt = "现在 " + _animTemp.ToString("F0") + "°C";
                double lx = tx + 8;
                if (lx + 64 > right) lx = tx - 70;
                AddText(txt, lx, PadT + 2, CTemp, 11.5, HorizontalAlign.Left);
            }

            // 目标转速水平参考线
            if (_animRpm > 0)
            {
                double ty = YForRpm(Math.Min(RpmHi, Math.Max(RpmLo, _animRpm)));
                var hline = new Line
                {
                    X1 = PadL, Y1 = ty, X2 = right, Y2 = ty,
                    Stroke = BrushFor(Color.FromArgb(150, 0x64, 0x9B, 0xFF)),
                    StrokeThickness = 1.2,
                    StrokeDashArray = new DoubleCollection { 2, 4 }
                };
                Plot.Children.Add(hline);
                AddText("目标 " + ((int)Math.Round(_animRpm)), right - 4, ty - 16,
                        Color.FromArgb(220, 0x8A, 0xB4, 0xFF), 10.5, HorizontalAlign.Right);
            }
        }

        // ── 元素辅助 ──
        enum HorizontalAlign { Left, Center, Right }
        enum VerticalAlign { Top, Center, Bottom }

        void AddLine(double x1, double y1, double x2, double y2, Color c, double thickness)
        {
            Plot.Children.Add(new Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Stroke = BrushFor(c),
                StrokeThickness = thickness
            });
        }

        void AddText(string text, double x, double y, Color c, double size,
                     HorizontalAlign ha, VerticalAlign va = VerticalAlign.Top)
        {
            var tb = new TextBlock
            {
                Text = text,
                FontSize = size,
                FontFamily = _font,
                Foreground = BrushFor(c),
                IsHitTestVisible = false
            };
            Plot.Children.Add(tb);

            // 先挂上去才能拿到测量尺寸
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double tw = tb.DesiredSize.Width;
            double th = tb.DesiredSize.Height;

            double left = ha == HorizontalAlign.Left ? x
                        : ha == HorizontalAlign.Center ? x - tw / 2
                        : x - tw;
            double top = va == VerticalAlign.Top ? y
                       : va == VerticalAlign.Center ? y - th / 2
                       : y - th;

            Canvas.SetLeft(tb, left);
            Canvas.SetTop(tb, top);
        }
    }
}


