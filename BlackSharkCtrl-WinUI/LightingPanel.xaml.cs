using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BlackShark
{
    /// <summary>灯效页：8 个槽位、速度/亮度/颜色、从设备读取、写入设备。</summary>
    public sealed partial class LightingPanel : UserControl
    {
        public BlackSharkDevice Device { get; set; }
        public Config Cfg { get; set; }
        public Action<string> Log { get; set; }

        /// <summary>把上次保存的灯效参数回填到界面（重启后调用）。</summary>
        public void LoadFromConfig()
        {
            Config c = Cfg;
            if (c == null) return;
            _suppress++;
            try
            {
                int slot = Math.Max(1, Math.Min(8, c.RgbSlot));
                ModeCombo.SelectedIndex = slot - 1;
                ApplyModeRange(slot - 1);
                SpeedBox.Value = Math.Max(SpeedBox.Minimum, Math.Min(SpeedBox.Maximum, c.RgbSpeed));
                int lv = c.RgbBright;
                if (lv > 16) lv = FromDeviceBright(lv);   // 兼容旧配置（存的是设备亮度值）
                BrightSlider.Value = Math.Max(0, Math.Min(16, lv));
                // 灯效总开关以设备实际状态为准
                BlackSharkDevice dev = Device;
                if (dev != null && dev.IsOpen)
                {
                    bool on = false;
                    if (dev.GetRgbSwitch(out on)) RgbSwitch.IsOn = on;
                }
                SetColor((byte)Math.Max(0, Math.Min(255, c.RgbR)),
                         (byte)Math.Max(0, Math.Min(255, c.RgbG)),
                         (byte)Math.Max(0, Math.Min(255, c.RgbB)));
            }
            finally { _suppress--; }
        }

        /// <summary>把当前配置写进设备（连接后自动重放上次的灯效）。</summary>
        public void ApplyFromConfig()
        {
            try { ApplyEffect(true); } catch { }
        }

        void SaveToConfig()
        {
            Config c = Cfg;
            if (c == null) return;
            c.RgbSlot = ModeCombo.SelectedIndex + 1;
            c.RgbSpeed = (int)Math.Round(SpeedBox.Value);
            c.RgbBright = (int)Math.Round(BrightSlider.Value);
            c.RgbR = _r;
            c.RgbG = _g;
            c.RgbB = _b;
            try { c.Save(Config.DefaultPath); } catch { }
        }

        // 模式 → 出厂参数（与 WinForms 版一致，来自官方重置流量）
        static readonly int[] Speeds = { 2750, 10000, 3000, 0, 750, 650, 0, 500 };
        static readonly int[] SpeedMin = { 1500, 5000, 1000, 0, 450, 300, 0, 250 };
        static readonly int[] SpeedMax = { 4000, 15000, 5000, 99, 1050, 1000, 99, 750 };
        static readonly bool[] IsColorMode = { true, true, false, false, false, false, false, true };
        static readonly bool[] SpeedDisabled = { false, false, false, true, false, false, true, false };

        byte _r = 0, _g = 255, _b = 73;
        int _suppress;   // 计数而非 bool：嵌套调用里内层 finally 不会提前解除外层抑制

        public LightingPanel()
        {
            InitializeComponent();

            string[] names = { "彩色流动", "彩色循环", "呼吸", "常亮", "闪烁", "响应", "音频同步", "刷新" };
            foreach (string n in names) ModeCombo.Items.Add(n);
            _suppress++;
            ModeCombo.SelectedIndex = 0;
            _suppress--;
            ApplyModeRange(0);
            UpdateBrightLabel();
        }

        void Emit(string msg)
        {
            Action<string> h = Log;
            if (h != null) h(msg);
        }

        void ApplyModeRange(int idx)
        {
            if (idx < 0 || idx > 7) return;
            _suppress++;
            try
            {
                SpeedBox.IsEnabled = !SpeedDisabled[idx];
                SpeedBox.Minimum = SpeedMin[idx];
                SpeedBox.Maximum = Math.Max(SpeedMin[idx] + 1, SpeedMax[idx]);
                double v = Speeds[idx];
                if (v < SpeedBox.Minimum) v = SpeedBox.Minimum;
                if (v > SpeedBox.Maximum) v = SpeedBox.Maximum;
                SpeedBox.Value = v;
            }
            finally { _suppress--; }
        }

        void OnModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress > 0) return;
            ApplyModeRange(ModeCombo.SelectedIndex);
            ScheduleApply();
        }

        void OnSpeedChanged(object sender, NumberBoxValueChangedEventArgs e)
        {
            ScheduleApply();
        }

        void OnRgbSwitchToggled(object sender, RoutedEventArgs e)
        {
            if (_suppress > 0) return;
            BlackSharkDevice d = Device;
            if (d == null || !d.IsOpen)
            {
                Emit("设备未连接，灯效开关未写入");
                return;
            }
            bool on = RgbSwitch.IsOn;
            bool ok = d.SetRgbSwitch(on);
            Emit(ok ? ("灯效总开关：" + (on ? "开" : "关")) : "灯效开关写入失败");
        }

        void OnBrightChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (BrightSlider.Value < 0) BrightSlider.Value = 0;
            UpdateBrightLabel();
            ScheduleApply();
        }

        static readonly SolidColorBrush BrightNormal = new SolidColorBrush(Color.FromArgb(255, 0xE9, 0xE9, 0xEE));
        static readonly SolidColorBrush BrightMax = new SolidColorBrush(Color.FromArgb(255, 0xFF, 0xB3, 0x40));

        /// <summary>
        /// 档位(0..16) ↔ 设备亮度值(0..100)。
        /// 设备亮度按 6% 一档量化：0-11 同档（最暗），12 起每 +6 一档（12,18,…,96），
        /// 96~99 同档，100 是固件满档。滑块直接操作档位，每格都是可见变化。
        /// </summary>
        static byte ToDeviceBright(int level)
        {
            if (level <= 0) return 10;
            if (level <= 15) return (byte)(6 * (level + 1));   // 1→12, 2→18, …, 15→96
            return 100;                                        // 16 = 满档
        }

        static int FromDeviceBright(int device)
        {
            if (device >= 100) return 16;
            if (device < 12) return 0;
            int lv = (device - 6) / 6;                         // 12..17→1, …, 96..99→15
            if (lv < 1) lv = 1;
            if (lv > 15) lv = 15;
            return lv;
        }

        /// <summary>实时显示当前档位；16 档为固件满档，单独标注。</summary>
        void UpdateBrightLabel()
        {
            if (BrightValueText == null || BrightSlider == null) return;
            int v = (int)Math.Round(BrightSlider.Value);
            if (v >= 16)
            {
                BrightValueText.Text = "16 档 · 最大亮度";
                BrightValueText.Foreground = BrightMax;
            }
            else
            {
                BrightValueText.Text = v + " 档";
                BrightValueText.Foreground = BrightNormal;
            }
        }

        /// <summary>改动即写入：250ms 防抖，避免拖动滑块时刷爆总线。</summary>
        DispatcherTimer _applyTimer;

        void ScheduleApply()
        {
            if (_suppress > 0) return;
            if (_applyTimer == null)
            {
                _applyTimer = new DispatcherTimer();
                _applyTimer.Interval = TimeSpan.FromMilliseconds(250);
                _applyTimer.Tick += delegate
                {
                    _applyTimer.Stop();
                    ApplyEffect(true);
                };
            }
            _applyTimer.Stop();
            _applyTimer.Start();
        }

        void SetColor(byte r, byte g, byte b)
        {
            _r = r; _g = g; _b = b;
            ColorChip.Background = new SolidColorBrush(Color.FromArgb(255, r, g, b));
            ScheduleApply();
        }

        void OnPresetRed(object sender, RoutedEventArgs e) { SetColor(255, 0, 0); }
        void OnPresetOrange(object sender, RoutedEventArgs e) { SetColor(255, 140, 0); }
        void OnPresetGreen(object sender, RoutedEventArgs e) { SetColor(0, 255, 73); }
        void OnPresetCyan(object sender, RoutedEventArgs e) { SetColor(0, 220, 255); }
        void OnPresetBlue(object sender, RoutedEventArgs e) { SetColor(0, 60, 255); }
        void OnPresetPurple(object sender, RoutedEventArgs e) { SetColor(180, 0, 255); }
        void OnPresetWhite(object sender, RoutedEventArgs e) { SetColor(255, 255, 210); }   // 设备固件不支持纯白（(255,255,255) 会熄灭），用暖白替代

        void OnApplyClick(object sender, RoutedEventArgs e)
        {
            ApplyEffect(true);
        }        /// <summary>下发灯效；fromButton=false 表示拖动亮度的实时预览（静默、不写配置）。</summary>
        void ApplyEffect(bool fromButton)
        {
            BlackSharkDevice d = Device;
            if (d == null || !d.IsOpen)
            {
                if (fromButton) Emit("设备未连接，无法写入灯效");
                return;
            }
            int idx = ModeCombo.SelectedIndex;
            if (idx < 0 || idx > 7) return;

            int speed = (int)Math.Round(SpeedBox.Value);
            byte bright = ToDeviceBright((int)Math.Round(BrightSlider.Value));
            byte colorMode = (byte)(IsColorMode[idx] ? 0x0A : 0x01);

            byte[] p = new byte[8];
            p[0] = (byte)(idx + 1);
            p[1] = (byte)(speed & 0xFF);
            p[2] = (byte)((speed >> 8) & 0xFF);
            p[3] = bright;
            p[4] = colorMode;
            p[5] = _r;
            p[6] = _g;
            p[7] = _b;

            bool ok = d.SetRgbEffect(p);
            if (fromButton)
            {
                SaveToConfig();   // 记住本次灯效，重启后自动重放
                Emit(ok ? ("已写入灯效：" + ModeCombo.Items[idx]) : "灯效写入失败");
            }
        }

        void OnReadClick(object sender, RoutedEventArgs e)
        {
            BlackSharkDevice d = Device;
            if (d == null || !d.IsOpen)
            {
                Emit("设备未连接，无法读取灯效");
                return;
            }
            int slot = ModeCombo.SelectedIndex + 1;
            byte[] data;
            if (!d.GetRgbEffect((byte)slot, out data) || data == null || data.Length < 8)
            {
                Emit("读取槽位 " + slot + " 灯效失败");
                return;
            }

            _suppress++;
            try
            {
                int mode = data[0] & 0x0F;
                int speed = data[1] | (data[2] << 8);
                int bright = data[3];
                _r = data[5]; _g = data[6]; _b = data[7];

                if (mode >= 1 && mode <= 8) ModeCombo.SelectedIndex = mode - 1;
                ApplyModeRange(ModeCombo.SelectedIndex);
                SpeedBox.Value = Math.Max(SpeedBox.Minimum, Math.Min(SpeedBox.Maximum, speed));
                BrightSlider.Value = FromDeviceBright(bright);
                ColorChip.Background = new SolidColorBrush(Color.FromArgb(255, _r, _g, _b));
            }
            finally { _suppress--; }

            Emit("已读取槽位 " + slot + " 灯效");
        }
    }
}





