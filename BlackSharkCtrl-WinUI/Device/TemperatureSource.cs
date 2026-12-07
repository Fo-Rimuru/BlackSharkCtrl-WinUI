using System;
using LibreHardwareMonitor.Hardware;

namespace BlackShark
{
    /// <summary>CPU / GPU 温度采集（LibreHardwareMonitorLib）。</summary>
    public class TemperatureSource : IDisposable
    {
        Computer _computer;
        IHardware _cpu;
        IHardware _gpu;

        public float CpuPackage { get; private set; }
        public float CpuMax { get; private set; }
        public float GpuCore { get; private set; }
        public float GpuHotSpot { get; private set; }
        public float CpuLoad { get; private set; }
        // 展开行用的补充指标
        public float CpuPower { get; private set; }
        public float GpuPower { get; private set; }
        public float GpuLoad { get; private set; }
        public float MemPercent { get; private set; }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        static float GetMemoryLoadPercent()
        {
            try
            {
                MEMORYSTATUSEX m = new MEMORYSTATUSEX();
                m.dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (GlobalMemoryStatusEx(ref m)) return m.dwMemoryLoad;
            }
            catch { }
            return 0;
        }
        public bool IsOpen { get; private set; }
        public string LastError { get; private set; }

        public bool Open()
        {
            try
            {
                _computer = new Computer();
                _computer.IsCpuEnabled = true;
                _computer.IsGpuEnabled = true;
                _computer.IsMemoryEnabled = true;
                _computer.Open();
                foreach (IHardware h in _computer.Hardware)
                {
                    Diag("hardware: " + h.HardwareType + " / " + h.Name);
                    if (h.HardwareType == HardwareType.Cpu) _cpu = h;
                    else if (h.HardwareType == HardwareType.GpuNvidia) _gpu = h;
                    else if (h.HardwareType == HardwareType.GpuAmd && _gpu == null) _gpu = h;
                }
                Diag("cpu=" + (_cpu != null) + " gpu=" + (_gpu != null));

                // 打开后立刻尝试一次，把 CPU 传感器名与读数写进诊断日志
                if (_cpu != null)
                {
                    try
                    {
                        _cpu.Update();
                        foreach (ISensor s in _cpu.Sensors)
                        {
                            if (s.SensorType == SensorType.Temperature)
                                Diag("cpu sensor: " + s.Name + " = " + (s.Value.HasValue ? s.Value.Value.ToString("F1") : "null"));
                        }
                    }
                    catch (Exception ex) { Diag("cpu update failed: " + ex.Message); }
                }

                IsOpen = true;
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                Diag("open failed: " + ex.Message);
                // 失败也要释放已创建的 Computer，否则反复重试会累积句柄
                try { if (_computer != null) _computer.Close(); } catch { }
                try { if (_computer is IDisposable) ((IDisposable)_computer).Dispose(); } catch { }
                _computer = null;
                _cpu = null;
                _gpu = null;
                IsOpen = false;
                return false;
            }
        }

        static readonly object _diagLock = new object();

        static void Diag(string msg)
        {
            try
            {
                string path = System.IO.Path.Combine(System.AppContext.BaseDirectory, "lhm_diag.log");
                lock (_diagLock)
                {
                    // 每 30 秒一次完整 dump 会很快涨到几 MB，超过 2MB 直接重开
                    System.IO.FileInfo fi = new System.IO.FileInfo(path);
                    if (fi.Exists && fi.Length > 2 * 1024 * 1024) { try { System.IO.File.Delete(path); } catch { } }
                    System.IO.File.AppendAllText(path,
                        DateTime.Now.ToString("HH:mm:ss") + " " + msg + Environment.NewLine);
                }
            }
            catch { }
        }

        int _updateCount;

        public void Update()
        {
            if (!IsOpen) return;
            try
            {
                if (_cpu != null)
                {
                    _cpu.Update();
                    float package = 0, max = 0;
                    bool hasPackage = false;
                    foreach (ISensor s in _cpu.Sensors)
                    {
                        if (s.SensorType != SensorType.Temperature || !s.Value.HasValue) continue;
                        string n = s.Name;
                        if (n == "CPU Package") { package = s.Value.Value; hasPackage = true; }
                        else if (n == "Core Max") { if (s.Value.Value > max) max = s.Value.Value; }
                        else if ((n.StartsWith("CPU Core") || n.StartsWith("P-Core")) && n.IndexOf("Distance", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            if (s.Value.Value > max) max = s.Value.Value;
                        }
                    }
                    if (!hasPackage) package = max;
                    CpuPackage = package;
                    CpuMax = max;

                    // CPU 功率 / GPU 功率 / GPU 负载（展开行用）
                    foreach (ISensor s in _cpu.Sensors)
                    {
                        if (!s.Value.HasValue) continue;
                        if (s.SensorType == SensorType.Power && s.Name == "CPU Package") CpuPower = s.Value.Value;
                    }
                    // CPU 总负载：设备 LCD 的「CPU 负载」显示项与 0x07 推送都要用
                    foreach (ISensor s in _cpu.Sensors)
                    {
                        if (s.SensorType == SensorType.Load && s.Name == "CPU Total" && s.Value.HasValue)
                        {
                            CpuLoad = s.Value.Value;
                            break;
                        }
                    }
                }
                if (_gpu != null)
                {
                    _gpu.Update();
                    foreach (ISensor s in _gpu.Sensors)
                    {
                        if (!s.Value.HasValue) continue;
                        if (s.SensorType == SensorType.Temperature)
                        {
                            if (s.Name == "GPU Core") GpuCore = s.Value.Value;
                            else if (s.Name.IndexOf("Hot Spot") >= 0) GpuHotSpot = s.Value.Value;
                        }
                        else if (s.SensorType == SensorType.Power &&
                                 s.Name.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            GpuPower = s.Value.Value;
                        }
                        else if (s.SensorType == SensorType.Load && s.Name == "GPU Core")
                        {
                            GpuLoad = s.Value.Value;
                        }
                    }
                }
                MemPercent = GetMemoryLoadPercent();
                _updateCount++;
                if (_updateCount <= 3 || _updateCount % 120 == 0)
                {
                    Diag("update #" + _updateCount + ": cpu=" + CpuPackage.ToString("F1") +
                         " gpu=" + GpuCore.ToString("F1") + " load=" + CpuLoad.ToString("F1"));
                    if (_updateCount <= 3 && _cpu != null)
                    {
                        int temps = 0;
                        foreach (ISensor s in _cpu.Sensors)
                        {
                            if (s.SensorType != SensorType.Temperature) continue;
                            temps++;
                            if (s.Name.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0 || temps <= 2)
                                Diag("   sensor[" + s.Name + "] = " +
                                     (s.Value.HasValue ? s.Value.Value.ToString("F1") : "null"));
                        }
                        Diag("   温度传感器总数=" + temps);
                    }
                }
            }
            catch (Exception ex)
            {
                Diag("update failed: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        public void Dispose()
        {
            try { if (_computer != null) _computer.Close(); } catch { }
            if (_computer is IDisposable) { try { ((IDisposable)_computer).Dispose(); } catch { } }
            _computer = null;
            _cpu = null;   // 必须清掉硬件引用：Open 失败时 Update 仍访问旧对象会抛 ObjectDisposedException
            _gpu = null;
            IsOpen = false;
        }
    }
}


