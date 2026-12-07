using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace BlackShark
{
    /// <summary>多段曲线：温度（℃）→ 目标转速（RPM）。点数 2..8，可动态增删。</summary>
    public class FanCurve
    {
        public const int MinPoints = 2;
        public const int MaxPoints = 8;

        public List<int> Temps = new List<int>();
        public List<int> Rpms = new List<int>();

        public FanCurve()
        {
            Temps.Add(25); Rpms.Add(1410);
            Temps.Add(45); Rpms.Add(1800);
            Temps.Add(65); Rpms.Add(2700);
            Temps.Add(85); Rpms.Add(3800);
        }

        public int Count { get { return Temps.Count; } }

        public FanCurve Clone()
        {
            FanCurve c = new FanCurve();
            c.Temps = new List<int>(Temps);
            c.Rpms = new List<int>(Rpms);
            return c;
        }

        /// <summary>按温度取目标转速：区间内线性插值，两端钳制。</summary>
        public int Evaluate(float temp)
        {
            int n = Count;
            if (n == 0) return Calibration.MinRpm;
            int t = (int)Math.Round(temp);
            if (t <= Temps[0]) return Rpms[0];
            if (t >= Temps[n - 1]) return Rpms[n - 1];
            for (int i = 1; i < n; i++)
            {
                if (t <= Temps[i])
                {
                    int t0 = Temps[i - 1], t1 = Temps[i];
                    int r0 = Rpms[i - 1], r1 = Rpms[i];
                    if (t1 == t0) return Calibration.Snap(r1);
                    double k = (double)(t - t0) / (t1 - t0);
                    return Calibration.Snap((int)Math.Round(r0 + k * (r1 - r0)));
                }
            }
            return Rpms[n - 1];
        }

        /// <summary>在 (temp, rpm) 处插一个点，保持温度递增。返回插入下标，失败返回 -1。</summary>
        public int AddPoint(int temp, int rpm)
        {
            if (Count >= MaxPoints) return -1;
            int n = Count;
            int idx = n;
            for (int i = 0; i < n; i++)
            {
                if (temp < Temps[i]) { idx = i; break; }
            }
            // 温度必须严格递增：与相邻点冲突就不插
            if (idx > 0 && temp <= Temps[idx - 1]) return -1;
            if (idx < n && temp >= Temps[idx]) return -1;
            Temps.Insert(idx, temp);
            Rpms.Insert(idx, Calibration.Snap(rpm));
            Normalize();
            return idx;
        }

        /// <summary>删除指定下标的点（至少保留 MinPoints 个）。</summary>
        public bool RemoveAt(int idx)
        {
            if (Count <= MinPoints) return false;
            if (idx < 0 || idx >= Count) return false;
            Temps.RemoveAt(idx);
            Rpms.RemoveAt(idx);
            return true;
        }

        public void Normalize()
        {
            if (Temps.Count != Rpms.Count)
            {
                int n = Math.Min(Temps.Count, Rpms.Count);
                Temps.RemoveRange(n, Temps.Count - n);
                Rpms.RemoveRange(n, Rpms.Count - n);
            }
            while (Count > MaxPoints)
            {
                Temps.RemoveAt(Count - 1);
                Rpms.RemoveAt(Count - 1);
            }
            if (Count < MinPoints)
            {
                while (Count < MinPoints)
                {
                    Temps.Add(Temps.Count > 0 ? Math.Min(100, Temps[Temps.Count - 1] + 10) : 50);
                    Rpms.Add(Rpms.Count > 0 ? Rpms[Rpms.Count - 1] : Calibration.MinRpm);
                }
            }

            // 温度严格递增
            for (int i = 1; i < Count; i++)
                if (Temps[i] <= Temps[i - 1]) Temps[i] = Temps[i - 1] + 1;
            if (Temps[Count - 1] > 120) Temps[Count - 1] = 120;
            for (int i = Count - 2; i >= 0; i--)
                if (Temps[i] >= Temps[i + 1]) Temps[i] = Temps[i + 1] - 1;
            if (Temps[0] < 0) Temps[0] = 0;

            // 转速落在量程内并量化
            for (int i = 0; i < Count; i++)
            {
                if (Rpms[i] < Calibration.MinRpm) Rpms[i] = Calibration.MinRpm;
                if (Rpms[i] > Calibration.MaxRpm) Rpms[i] = Calibration.MaxRpm;
                Rpms[i] = Calibration.Snap(Rpms[i]);
            }
            // 单调不减
            for (int i = 1; i < Count; i++)
                if (Rpms[i] < Rpms[i - 1]) Rpms[i] = Rpms[i - 1];
            for (int i = Count - 2; i >= 0; i--)
                if (Rpms[i] > Rpms[i + 1]) Rpms[i] = Rpms[i + 1];
        }
    }

    /// <summary>程序配置：简单 INI，避免额外依赖。</summary>
    public class Config
    {
        public bool AutoMode = true;
        public int SourceMode = 0;        // 0=CPU, 1=GPU, 2=两者取高
        public int ManualRpm = 3000;
        public FanCurve Curve = new FanCurve();
        public bool RgbOn = true;
        public bool LcdOn = true;
        public bool StartWithWindows = true;
        public bool StartMinimized = true;
        public bool MinimizeToTray = true;

        // 调速调参（高级设置）
        // 2026-11-29 改为「积极下发」策略：有变化就写、没变化也保活重发，
        // 避免设备长时间收不到调速指令而进入待机/壁纸状态。
        public int DeadbandRpm = 30;        // 旧值 80：温度小幅波动时十几秒都不下发
        public int WriteIntervalMs = 700;   // 旧值 1800：主 tick 1 秒，这里只作总线防刷下限
        public int SmoothSamples = 2;       // 旧值 5：平滑越多反应越迟钝
        public int KeepAliveMs = 800;       // 新增：无变化时重发同一档位的保活间隔，0=关闭
        public int TuningVersion = 2;       // 参数代际：<2 的老配置自动迁移到积极策略

        // 灯效记忆（重启后自动重放到设备）
        public int RgbSlot = 4;
        public int RgbSpeed = 0;
        public int RgbBright = 80;
        public int RgbR = 255, RgbG = 255, RgbB = 210;

        // 界面效果：顶部卡片液态玻璃光斑半径（像素，正圆）
        public int GlowRadiusPx = 120;

        // 屏幕三格显示内容记忆
        public int LcdCell1 = 0, LcdCell2 = 4, LcdCell3 = 1;   // 默认：左 CPU温度 / 中 风扇转速 / 右 GPU温度

        public void ClampTuning()
        {
            if (DeadbandRpm < 0) DeadbandRpm = 0;
            if (DeadbandRpm > 600) DeadbandRpm = 600;
            // 下限从 500 放宽到 200：允许用户配到比 1 秒 tick 更短的防刷间隔
            if (WriteIntervalMs < 200) WriteIntervalMs = 200;
            if (WriteIntervalMs > 10000) WriteIntervalMs = 10000;
            if (SmoothSamples < 1) SmoothSamples = 1;
            if (SmoothSamples > 30) SmoothSamples = 30;
            if (KeepAliveMs < 0) KeepAliveMs = 0;
            if (KeepAliveMs > 10000) KeepAliveMs = 10000;
            if (TuningVersion < 1) TuningVersion = 1;
        }

        public static string DefaultPath
        {
            get
            {
                // WinUI 版使用独立目录，避免与仍在运行的 WinForms 版互相覆盖配置
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "BlackSharkCtrl-WinUI");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "config.ini");
            }
        }

        public void Save(string path)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("[mode]");
            sb.AppendLine("auto=" + (AutoMode ? 1 : 0));
            sb.AppendLine("source=" + SourceMode);
            sb.AppendLine("manualRpm=" + ManualRpm);
            sb.AppendLine("[curve]");
            sb.AppendLine("count=" + Curve.Count);
            for (int i = 0; i < Curve.Count; i++) sb.AppendLine("t" + i + "=" + Curve.Temps[i]);
            for (int i = 0; i < Curve.Count; i++) sb.AppendLine("r" + i + "=" + Curve.Rpms[i]);
            sb.AppendLine("[misc]");
            sb.AppendLine("rgbOn=" + (RgbOn ? 1 : 0));
            sb.AppendLine("lcdOn=" + (LcdOn ? 1 : 0));
            sb.AppendLine("startWithWindows=" + (StartWithWindows ? 1 : 0));
            sb.AppendLine("startMinimized=" + (StartMinimized ? 1 : 0));
            sb.AppendLine("minimizeToTray=" + (MinimizeToTray ? 1 : 0));
            sb.AppendLine("[tune]");
            sb.AppendLine("deadbandRpm=" + DeadbandRpm);
            sb.AppendLine("writeIntervalMs=" + WriteIntervalMs);
            sb.AppendLine("smoothSamples=" + SmoothSamples);
            sb.AppendLine("keepAliveMs=" + KeepAliveMs);
            sb.AppendLine("tuneVersion=" + TuningVersion);
            sb.AppendLine("[rgb]");
            sb.AppendLine("slot=" + RgbSlot);
            sb.AppendLine("speed=" + RgbSpeed);
            sb.AppendLine("bright=" + RgbBright);
            sb.AppendLine("r=" + RgbR);
            sb.AppendLine("g=" + RgbG);
            sb.AppendLine("b=" + RgbB);
            sb.AppendLine("[lcd]");
            sb.AppendLine("cell1=" + LcdCell1);
            sb.AppendLine("cell2=" + LcdCell2);
            sb.AppendLine("cell3=" + LcdCell3);
            sb.AppendLine("[ui]");
            sb.AppendLine("glowRadius=" + GlowRadiusPx);
            // 原子写：先写 .tmp，成功后用 Replace/Move 覆盖，避免崩溃时把 config.ini 截断成半截文件
            try
            {
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
                if (File.Exists(path))
                {
                    string bak = path + ".bak";
                    try { if (File.Exists(bak)) File.Delete(bak); } catch { }
                    try { File.Replace(tmp, path, bak, true); return; } catch { }
                }
                try { File.Copy(tmp, path, true); File.Delete(tmp); } catch { }
            }
            catch { }
        }

        public static Config Load(string path)
        {
            Config c = new Config();
            Dictionary<string, string> kv = new Dictionary<string, string>();
            try
            {
                if (File.Exists(path))
                {
                    foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        kv[line.Substring(0, eq).Trim().ToLowerInvariant()] = line.Substring(eq + 1).Trim();
                    }
                }
            }
            catch { }

            c.AutoMode = GetInt(kv, "auto", 1) != 0;
            c.SourceMode = GetInt(kv, "source", 0);
            c.ManualRpm = GetInt(kv, "manualrpm", 3000);

            // 曲线：优先读 count，旧配置回落到 4 点
            int count = GetInt(kv, "count", 4);
            if (count < FanCurve.MinPoints) count = FanCurve.MinPoints;
            if (count > FanCurve.MaxPoints) count = FanCurve.MaxPoints;
            c.Curve = new FanCurve();
            c.Curve.Temps.Clear();
            c.Curve.Rpms.Clear();
            int[] defT = { 25, 45, 65, 85, 100, 105, 110, 115 };
            int[] defR = { 1410, 1800, 2700, 3800, 4200, 4200, 4200, 4200 };
            for (int i = 0; i < count; i++)
            {
                c.Curve.Temps.Add(GetInt(kv, "t" + i, defT[Math.Min(i, defT.Length - 1)]));
                c.Curve.Rpms.Add(GetInt(kv, "r" + i, defR[Math.Min(i, defR.Length - 1)]));
            }
            c.Curve.Normalize();

            c.RgbOn = GetInt(kv, "rgbon", 1) != 0;
            c.LcdOn = GetInt(kv, "lcdon", 1) != 0;
            c.StartWithWindows = GetInt(kv, "startwithwindows", 1) != 0;
            c.StartMinimized = GetInt(kv, "startminimized", 1) != 0;
            c.MinimizeToTray = GetInt(kv, "minimizetotray", 1) != 0;
            c.DeadbandRpm = GetInt(kv, "deadbandrpm", 30);
            c.WriteIntervalMs = GetInt(kv, "writeintervalms", 700);
            c.SmoothSamples = GetInt(kv, "smoothsamples", 2);
            c.KeepAliveMs = GetInt(kv, "keepalivems", 800);
            c.TuningVersion = GetInt(kv, "tuneversion", 1);
            // 老配置（tuneVersion 缺失或 <2）沿用 80/1800/5 的保守参数，
            // 升级后自动切到积极策略，否则用户带着旧 config.ini 跑还是"半天不写一次"。
            if (c.TuningVersion < 2)
            {
                c.DeadbandRpm = 30;
                c.WriteIntervalMs = 700;
                c.SmoothSamples = 2;
                c.KeepAliveMs = 800;
                c.TuningVersion = 2;
            }
            c.RgbSlot = GetInt(kv, "slot", 4);
            c.RgbSpeed = GetInt(kv, "speed", 0);
            c.RgbBright = GetInt(kv, "bright", 80);
            c.RgbR = GetInt(kv, "r", 255);
            c.RgbG = GetInt(kv, "g", 255);
            c.RgbB = GetInt(kv, "b", 210);
            c.LcdCell1 = GetInt(kv, "cell1", 0);
            c.LcdCell2 = GetInt(kv, "cell2", 4);
            c.LcdCell3 = GetInt(kv, "cell3", 1);
            c.GlowRadiusPx = GetInt(kv, "glowradius", 120);
            if (c.GlowRadiusPx < 60) c.GlowRadiusPx = 60;
            if (c.GlowRadiusPx > 400) c.GlowRadiusPx = 400;
            c.ClampTuning();
            return c;
        }

        static int GetInt(Dictionary<string, string> kv, string key, int def)
        {
            string v;
            int n;
            if (kv.TryGetValue(key, out v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                return n;
            return def;
        }
    }
}

