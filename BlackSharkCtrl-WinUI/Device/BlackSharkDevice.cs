using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace BlackShark
{
    /// <summary>BRB02 的 USB 协议层（HID 报告通道）。
    /// 帧格式： [0xA5][LEN=4+payload][CMD][PAYLOAD...][CK]
    /// HID 报告 = [ReportID=0x00] + 帧，补零到 65 字节。
    /// </summary>
    public class BlackSharkDevice : IDisposable
    {
        public const byte MagicControl = 0xA5;
        public const int ReportLength = 65;

        SafeFileHandle _writeHandle;
        SafeFileHandle _readHandle;
        Thread _readThread;
        volatile bool _running;
        readonly object _sendLock = new object();
        readonly object _ioLock = new object();   // Query 全设备串行，避免并发清应答队列
        readonly List<Frame> _rxQueue = new List<Frame>();
        readonly object _rxLock = new object();

        public string Path { get; private set; }
        public bool IsOpen { get { return _running && _writeHandle != null && !_writeHandle.IsInvalid; } }
        public string FirmwareVersion { get; set; }
        public int LastRpm { get; set; }
        public int LastPowerMode { get; set; }
        /// <summary>最近一次收到任何设备帧的时刻，用于判断链路是否还活着。</summary>
        public DateTime LastFrameAt { get; private set; }

        public event Action<int> RpmChanged;
        public event Action<Frame> FrameReceived;
        public event Action<string> Log;

        public struct Frame
        {
            public byte Cmd;
            public byte[] Payload;
            public byte RawLength;
        }

        void Emit(string msg)
        {
            Action<string> h = Log;
            if (h != null) h(msg);
        }

        public static List<string> EnumerateDevices()
        {
            List<string> all = HidNative.EnumeratePaths();
            List<string> hit = new List<string>();
            foreach (string p in all)
            {
                if (p.ToLowerInvariant().IndexOf("vid_e2b7") >= 0 && p.ToLowerInvariant().IndexOf("pid_7001") >= 0)
                    hit.Add(p);
            }
            return hit;
        }

        public bool Open(string path)
        {
            Path = path;
            _writeHandle = HidNative.OpenReadWrite(path);
            _readHandle = HidNative.OpenOverlapped(path);
            if (_writeHandle == null || _writeHandle.IsInvalid || _readHandle == null || _readHandle.IsInvalid)
            {
                Emit("打开设备失败");
                Close();
                return false;
            }
            _running = true;
            _readThread = new Thread(ReadLoop);
            _readThread.IsBackground = true;
            _readThread.Priority = ThreadPriority.AboveNormal;
            _readThread.Start();

            // 握手：CreateFile 成功不代表设备在线（曾出现"已打开"后所有写入 rc=1167）。
            // 能读到固件号才算真正连上，否则立刻关闭，交给上层重连。
            Thread.Sleep(150);
            string fw = null;
            try { fw = GetFirmware(); } catch { }
            if (string.IsNullOrEmpty(fw))
            {
                Emit("设备无应答（打开成功但握手失败）: " + path);
                Close();
                return false;
            }
            Emit("设备已打开: " + path + "，固件 " + fw);
            return true;
        }

        public void Close()
        {
            _running = false;
            Thread t = _readThread;
            _readThread = null;
            if (t != null)
            {
                // 读线程可能正卡在 ReadOnce 的 200ms 等待里，给足时间再关句柄，
                // 否则 CancelIo 会作用在已释放的 SafeFileHandle 上抛 ObjectDisposedException
                try { t.Join(1500); } catch { }
            }
            lock (_sendLock)
            {
                if (_readHandle != null) { try { _readHandle.Dispose(); } catch { } _readHandle = null; }
                if (_writeHandle != null) { try { _writeHandle.Dispose(); } catch { } _writeHandle = null; }
            }
        }

        public void Dispose() { Close(); }

        static byte Checksum(byte[] frame, int len)
        {
            int s = 0;
            for (int i = 0; i < len; i++) s += frame[i];
            return (byte)(s & 0xFF);
        }

        byte[] BuildFrame(byte cmd, byte[] payload)
        {
            if (payload == null) payload = new byte[0];
            int len = 4 + payload.Length;
            byte[] f = new byte[len];
            f[0] = MagicControl;
            f[1] = (byte)len;
            f[2] = cmd;
            Array.Copy(payload, 0, f, 3, payload.Length);
            f[len - 1] = Checksum(f, len - 1);
            return f;
        }

        /// <summary>发一帧，不等待应答。</summary>
        public bool Send(byte cmd, params byte[] payload)
        {
            if (!IsOpen) return false;
            byte[] frame = BuildFrame(cmd, payload);
            byte[] report = new byte[ReportLength];
            report[0] = 0x00;
            Array.Copy(frame, 0, report, 1, frame.Length);
            lock (_sendLock)
            {
                int rc = HidNative.WriteReport(_writeHandle, report);
                if (rc != ReportLength)
                {
                    Emit("发送 cmd=0x" + cmd.ToString("X2") + " 失败 rc=" + rc);
                    return false;
                }
            }
            return true;
        }

        /// <summary>发一帧并等它自己的应答（按 cmd 匹配）。全设备串行，避免并发 Query 互清应答队列。</summary>
        public bool Query(byte cmd, byte[] payload, int timeoutMs, out Frame response)
        {
            lock (_ioLock)
            {
                response = new Frame();
                if (!IsOpen) return false;
                lock (_rxLock) _rxQueue.Clear();
                if (!Send(cmd, payload)) return false;
                DateTime deadline = DateTime.Now.AddMilliseconds(timeoutMs);
                while (DateTime.Now < deadline)
                {
                    Frame f;
                    lock (_rxLock)
                    {
                        for (int i = 0; i < _rxQueue.Count; i++)
                        {
                            if (_rxQueue[i].Cmd == cmd)
                            {
                                f = _rxQueue[i];
                                _rxQueue.RemoveAt(i);
                                response = f;
                                return true;
                            }
                        }
                    }
                    Thread.Sleep(10);
                }
                return false;
            }
        }

        void ReadLoop()
        {
            int idle = 0;
            while (_running)
            {
                byte[] report;
                try
                {
                    int err;
                    report = HidNative.ReadOnce(_readHandle, ReportLength, 200, out err);
                }
                catch (ObjectDisposedException)
                {
                    break;   // 句柄已被关闭（重连路径），读线程安静退出
                }
                catch (Exception)
                {
                    if (!_running) break;
                    Thread.Sleep(50);
                    continue;
                }
                if (report == null)
                {
                    // 设备断开时 ReadFile 会立即失败返回，空转会把单核跑满：加小睡与熔断
                    idle++;
                    if (idle == 50) Emit("设备读超时（可能已断开）");
                    Thread.Sleep(20);
                    if (idle > 500) { _running = false; break; }   // 约 10 秒无数据，退出让上层重连
                    continue;
                }
                idle = 0;
                if (report[1] != MagicControl) continue;
                int len = report[2];
                if (len < 4) continue;
                byte cmd = report[3];
                int payloadLen = len - 4;
                if (payloadLen < 0 || 4 + payloadLen > ReportLength) continue;
                byte[] payload = new byte[payloadLen];
                Array.Copy(report, 4, payload, 0, payloadLen);
                Frame f = new Frame();
                f.Cmd = cmd;
                f.Payload = payload;
                f.RawLength = (byte)len;
                HandleFrame(f);
            }
        }

        void HandleFrame(Frame f)
        {
            LastFrameAt = DateTime.Now;

            // 0x06 是设备主动上报的状态帧（约 2Hz）：[rpm u16le][供电模式位]
            if (f.Cmd == 0x06 && f.Payload != null && f.Payload.Length >= 3)
            {
                int rpm = f.Payload[0] | (f.Payload[1] << 8);
                LastRpm = rpm;
                LastPowerMode = f.Payload[2];
                Action<int> h = RpmChanged;
                if (h != null) h(rpm);
            }
            else
            {
                lock (_rxLock)
                {
                    // 只暂存可能是应答的帧（排除设备主动上报的 0x06/0x15/0x07 噪声，但保留 0x07 心跳以便诊断）
                    _rxQueue.Add(f);
                    if (_rxQueue.Count > 32) _rxQueue.RemoveAt(0);
                }
            }
            Action<Frame> fh = FrameReceived;
            if (fh != null) fh(f);
        }

        // ── 高层命令封装 ──

        public string GetFirmware()
        {
            Frame r;
            if (Query(0x01, null, 800, out r) && r.Payload.Length > 0)
            {
                string s = "";
                foreach (byte b in r.Payload) if (b >= 0x20 && b < 0x7F) s += (char)b;
                FirmwareVersion = s;
                return s;
            }
            return null;
        }

        public bool GetOnOff(out bool smartStartStop, out bool powerOnLaunch)
        {
            smartStartStop = false;
            powerOnLaunch = false;
            Frame r;
            if (Query(0x03, null, 800, out r) && r.Payload.Length >= 2)
            {
                smartStartStop = r.Payload[0] != 0;
                powerOnLaunch = r.Payload[1] != 0;
                return true;
            }
            return false;
        }

        public bool SetOnOff(bool smartStartStop, bool powerOnLaunch)
        {
            return Send(0x02, (byte)(smartStartStop ? 1 : 0), (byte)(powerOnLaunch ? 1 : 0));
        }

        public bool GetCoolingSource(out byte source)
        {
            source = 0;
            Frame r;
            if (Query(0x23, null, 800, out r) && r.Payload.Length >= 1)
            {
                source = r.Payload[0];
                return true;
            }
            return false;
        }

        public bool SetCoolingSource(byte source)
        {
            return Send(0x22, source);
        }

        /// <summary>读当前冷却配置：form=0 固定 5 字节，form=1 曲线 15 字节。</summary>
        public bool GetCurrentCoolingConfig(out CoolingConfig cfg)
        {
            cfg = new CoolingConfig();
            Frame r;
            if (!Query(0x25, null, 1200, out r)) return false;
            return CoolingConfig.TryParse(r.Payload, out cfg);
        }

        /// <summary>读指定档位的配置：form=0 固定 / form=1 曲线，gear=1..4。</summary>
        public bool GetGearCoolingConfig(byte form, byte gear, out CoolingConfig cfg)
        {
            cfg = new CoolingConfig();
            Frame r;
            if (!Query(0x26, new byte[] { form, gear }, 1200, out r)) return false;
            return CoolingConfig.TryParse(r.Payload, out cfg);
        }

        /// <summary>写固定转速：form=0，sp 使用设备设定值（非 RPM）。</summary>
        public bool SetFixedSpeed(byte source, byte gear, ushort setpoint)
        {
            return Send(0x24, source, 0x00, gear,
                        (byte)(setpoint & 0xFF), (byte)(setpoint >> 8));
        }

        /// <summary>写四段曲线：form=1，温度点为 ℃，值字段近似 RPM。</summary>
        public bool SetCurve(byte source, byte gear, ushort[] temps, ushort[] values)
        {
            if (temps == null || values == null || temps.Length != 4 || values.Length != 4) return false;
            byte[] p = new byte[15];
            p[0] = source;
            p[1] = 0x01;
            p[2] = gear;
            int idx = 3;
            for (int i = 0; i < 4; i++)
            {
                p[idx++] = (byte)(temps[i] & 0xFF);
                p[idx++] = (byte)(values[i] & 0xFF);
                p[idx++] = (byte)(values[i] >> 8);
            }
            return Send(0x24, p);
        }

        public bool GetRgbSwitch(out bool on)
        {
            on = false;
            Frame r;
            if (Query(0x11, null, 800, out r) && r.Payload.Length >= 1) { on = r.Payload[0] != 0; return true; }
            return false;
        }

        public bool SetRgbSwitch(bool on) { return Send(0x10, (byte)(on ? 1 : 0)); }

        public bool GetRgbEffect(byte slot, out byte[] data)
        {
            data = null;
            Frame r;
            if (Query(0x14, new byte[] { slot }, 1000, out r) && r.Payload.Length > 0)
            {
                data = r.Payload;
                return true;
            }
            return false;
        }

        public bool SetRgbEffect(byte[] effect8)
        {
            if (effect8 == null || effect8.Length != 8) return false;
            return Send(0x12, effect8);
        }

        public bool GetLcdSwitch(out bool on)
        {
            on = false;
            Frame r;
            if (Query(0xC1, null, 800, out r) && r.Payload.Length >= 1) { on = r.Payload[0] != 0; return true; }
            return false;
        }

        public bool SetLcdSwitch(bool on) { return Send(0xC0, (byte)(on ? 1 : 0)); }

        /// <summary>写 LCD 三格显示项（自定义横坐标）。x 超出屏幕宽度即可让该格数字画到屏幕外，
        /// 视觉上等于"这一格是空的"——用于模拟无数据时的空白显示。</summary>
        public bool SetLcdShowPosEx(byte[] ids, ushort[] xs)
        {
            if (ids == null || ids.Length == 0) return false;
            int n = Math.Min(ids.Length, 3);
            byte[] p = new byte[3 + n * 4];
            p[0] = 0x00;
            p[1] = 0x00;
            p[2] = (byte)n;
            int idx = 3;
            for (int i = 0; i < n; i++)
            {
                p[idx++] = ids[i];
                ushort x = (xs != null && i < xs.Length) ? xs[i] : (ushort)(10 + i * 133);
                p[idx++] = (byte)(x & 0xFF);
                p[idx++] = (byte)(x >> 8);
                p[idx++] = 100;
            }
            return Send(0xC2, p);
        }

        /// <summary>写 LCD 三格显示项。ids 为各项 id（0 CPU温度 / 1 GPU温度 / 2 CPU负载 / 5 磁盘 / 6 运存 / 7 时间）。</summary>
        public bool SetLcdShowPos(byte[] ids)
        {
            if (ids == null || ids.Length == 0) return false;
            int n = Math.Min(ids.Length, 3);
            byte[] p = new byte[3 + n * 4];
            p[0] = 0x00;   // pos 只接受 0
            p[1] = 0x00;
            p[2] = (byte)n;
            ushort[] xs = { 10, 143, 276 };
            int idx = 3;
            for (int i = 0; i < n; i++)
            {
                p[idx++] = ids[i];
                ushort x = xs[i];
                p[idx++] = (byte)(x & 0xFF);
                p[idx++] = (byte)(x >> 8);
                p[idx++] = 100;   // y = 0x64
            }
            return Send(0xC2, p);
        }

        /// <summary>推送系统信息（0x07），供设备按自己的曲线算转速。
        /// id: 0 CPU温度 1 GPU温度 2 CPU负载 3 GPU负载 5 磁盘 6 运存 7 时间(时×60+分)。</summary>
        public bool PushSystemInfo(int cpuTemp, int gpuTemp, int cpuLoad, int disk, int memPercent, int minutesOfDay)
        {
            byte[] p = new byte[22];
            p[0] = 7;
            int idx = 1;
            idx = PutInfo(p, idx, 0, cpuTemp);
            idx = PutInfo(p, idx, 1, gpuTemp);
            idx = PutInfo(p, idx, 2, cpuLoad);
            idx = PutInfo(p, idx, 3, 0);
            idx = PutInfo(p, idx, 5, disk);
            idx = PutInfo(p, idx, 6, memPercent);
            idx = PutInfo(p, idx, 7, minutesOfDay);
            return Send(0x07, p);
        }

        /// <summary>测试用：把三个温度项都推同一个原始值（不经过 N/A 转换），用于摸索设备的空值编码。</summary>
        public bool PushSystemInfoRaw(int v)
        {
            if (v < 0) v = 0;
            if (v > 65535) v = 65535;
            byte[] p = new byte[22];
            p[0] = 7;
            int idx = 1;
            idx = PutRaw(p, idx, 0, v);
            idx = PutRaw(p, idx, 1, v);
            idx = PutRaw(p, idx, 2, 0);
            idx = PutRaw(p, idx, 3, 0);
            idx = PutRaw(p, idx, 5, 0);
            idx = PutRaw(p, idx, 6, 0);
            idx = PutRaw(p, idx, 7, DateTime.Now.Hour * 60 + DateTime.Now.Minute);
            return Send(0x07, p);
        }

        /// <summary>测试用：只推前 n 项（n < 7），用于观察设备对"缺失项"的显示。</summary>
        public bool PushSystemInfoPartial(int n)
        {
            if (n < 1) n = 1;
            if (n > 7) n = 7;
            byte[] p = new byte[22];
            p[0] = (byte)n;
            int idx = 1;
            int[] vals = { 55, 55, 20, 20, 0, 30, DateTime.Now.Hour * 60 + DateTime.Now.Minute };
            byte[] ids = { 0, 1, 2, 3, 5, 6, 7 };
            for (int i = 0; i < n; i++) idx = PutRaw(p, idx, ids[i], vals[i]);
            return Send(0x07, p);
        }

        static int PutRaw(byte[] buf, int idx, byte id, int value)
        {
            buf[idx++] = id;
            buf[idx++] = (byte)(value & 0xFF);
            buf[idx++] = (byte)((value >> 8) & 0xFF);
            return idx;
        }

        static int PutInfo(byte[] buf, int idx, byte id, int value)
        {
            // 设备固件不支持 N/A：实测 0xFFFF/0x7FFF/0x8000 等"特殊值"都会被当数字排版并截断成乱码，
            // 而"缺项"会保持上一次的值。因此无效读数统一推 0（屏幕显示 0，明确表示无数据）。
            int v;
            if (value <= 0) v = 0;
            else if (value > 65535) v = 65535;
            else v = value;
            buf[idx++] = id;
            buf[idx++] = (byte)(v & 0xFF);
            buf[idx++] = (byte)(v >> 8);
            return idx;
        }

        // ── 屏保图上传（0xC4 信息帧 + 0xA4 数据族 + 0xC6 流控 + 0xC5 提交）──

        public const int ScreenWidth = 428;
        public const int ScreenHeight = 142;
        public const int ScreenBytes = ScreenWidth * ScreenHeight * 2;   // 121552

        volatile int _lastFlow = -1;
        readonly object _flowLock = new object();

        public static ushort Crc16Xmodem(byte[] data, int length)
        {
            ushort crc = 0;
            for (int i = 0; i < length; i++)
            {
                crc ^= (ushort)(data[i] << 8);
                for (int b = 0; b < 8; b++)
                    crc = (ushort)(((crc & 0x8000) != 0) ? ((crc << 1) ^ 0x1021) : (crc << 1));
            }
            return crc;
        }

        bool SendRawFrame(byte[] frame)
        {
            if (!IsOpen) return false;
            byte[] report = new byte[ReportLength];
            if (frame.Length > ReportLength - 1) return false;
            report[0] = 0x00;
            Array.Copy(frame, 0, report, 1, frame.Length);
            lock (_sendLock)
            {
                int rc = HidNative.WriteReport(_writeHandle, report);
                if (rc != ReportLength) { Emit("原始帧发送失败 rc=" + rc); return false; }
            }
            return true;
        }

        void NoteFlow(Frame f)
        {
            if (f.Cmd != 0xC6 || f.Payload == null || f.Payload.Length < 1) return;
            lock (_flowLock) _lastFlow = f.Payload[0];
        }

        bool WaitFlow(int timeoutMs)
        {
            DateTime deadline = DateTime.Now.AddMilliseconds(timeoutMs);
            while (DateTime.Now < deadline)
            {
                int v;
                lock (_flowLock) { v = _lastFlow; _lastFlow = -1; }
                if (v >= 0) return v == 0x00;
                Thread.Sleep(4);
            }
            return false;
        }

        /// <summary>上传屏保图。rgb565 为任意长度的 RGB565 字节（常规 121552 = 428×142）。
        /// progress 回调 (已发块数, 总块数)。返回是否成功。</summary>
        public bool UploadScreensaver(byte[] rgb565, Action<int, int> progress)
        {
            if (rgb565 == null || rgb565.Length == 0) return false;
            if (!IsOpen) return false;

            int totalBytes = rgb565.Length;
            const int ChunkData = 58;                      // 满块承载的数据字节
            int fullBlocks = totalBytes / ChunkData;       // 整块数量
            int tailLen = totalBytes % ChunkData;          // 收尾块字节数（0 表示正好整块）
            int blockCount = fullBlocks + (tailLen > 0 ? 1 : 0);
            int totalFrames = 2 + blockCount;              // 信息帧 + 数据块 + 提交

            Action<Frame> handler = delegate(Frame f) { NoteFlow(f); };
            FrameReceived += handler;
            try
            {
                lock (_flowLock) _lastFlow = -1;

                // 1) 信息帧 0xC4（11 字节）
                uint now = (uint)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                ushort crc = Crc16Xmodem(rgb565, totalBytes);
                Send(0xC4,
                    (byte)(now & 0xFF), (byte)((now >> 8) & 0xFF), (byte)((now >> 16) & 0xFF), (byte)((now >> 24) & 0xFF),
                    (byte)(totalBytes & 0xFF), (byte)((totalBytes >> 8) & 0xFF),
                    (byte)((totalBytes >> 16) & 0xFF), (byte)((totalBytes >> 24) & 0xFF),
                    (byte)(crc & 0xFF), (byte)(crc >> 8),
                    0x00);

                int sent = 0;
                if (progress != null) progress(0, totalFrames);

                // 2) 满块：块号从 blockCount 递减到 2
                for (int b = 0; b < fullBlocks; b++)
                {
                    ushort blockNum = (ushort)(blockCount - b);
                    bool first = (b == 0);
                    if (first) blockNum |= 0x8000;
                    byte[] f = new byte[5 + ChunkData + 1];
                    f[0] = 0xA4;
                    f[1] = 0x40;
                    f[2] = (byte)(blockNum & 0xFF);
                    f[3] = (byte)(blockNum >> 8);
                    f[4] = 0xC6;
                    Array.Copy(rgb565, b * ChunkData, f, 5, ChunkData);
                    f[f.Length - 1] = Checksum(f, f.Length - 1);
                    if (!SendRawFrame(f)) return false;
                    if (!WaitFlow(2000)) return false;
                    sent++;
                    if (progress != null && (sent % 64) == 0) progress(sent, totalFrames);
                }

                // 3) 收尾块：块号 1
                if (tailLen > 0)
                {
                    byte[] tail = new byte[5 + tailLen + 1];
                    tail[0] = 0xA4;
                    tail[1] = (byte)tail.Length;
                    tail[2] = 0x01;
                    tail[3] = 0x00;
                    tail[4] = 0xC6;
                    Array.Copy(rgb565, fullBlocks * ChunkData, tail, 5, tailLen);
                    tail[tail.Length - 1] = Checksum(tail, tail.Length - 1);
                    if (!SendRawFrame(tail)) return false;
                    if (!WaitFlow(2000)) return false;
                    sent++;
                }

                // 4) 提交 0xC5（按 notes：该命令载荷为 0，之前误带 2 字节可能被设备忽略）
                Send(0xC5);
                Thread.Sleep(300);   // 给设备一点时间落盘
                if (progress != null) progress(totalFrames, totalFrames);
                return true;
            }
            finally
            {
                FrameReceived -= handler;
            }
        }
    }

    /// <summary>冷却配置：固定形态 5 字节 / 曲线形态 15 字节。</summary>
    public struct CoolingConfig
    {
        public byte Source;      // 0=CPU, 1=GPU
        public byte Form;        // 0=固定, 1=曲线
        public byte Gear;        // 1..4
        public ushort Setpoint;  // 固定形态的 sp
        public byte[] Temps;     // 曲线形态：4 个温度点
        public ushort[] Values;  // 曲线形态：4 个值（近似 RPM）

        public static bool TryParse(byte[] payload, out CoolingConfig cfg)
        {
            cfg = new CoolingConfig();
            if (payload == null || payload.Length < 5) return false;
            cfg.Source = payload[0];
            cfg.Form = payload[1];
            cfg.Gear = payload[2];
            if (cfg.Form == 0)
            {
                cfg.Setpoint = (ushort)(payload[3] | (payload[4] << 8));
                cfg.Temps = new byte[0];
                cfg.Values = new ushort[0];
                return true;
            }
            if (payload.Length < 15) return false;
            cfg.Temps = new byte[4];
            cfg.Values = new ushort[4];
            int idx = 3;
            for (int i = 0; i < 4; i++)
            {
                cfg.Temps[i] = payload[idx++];
                cfg.Values[i] = (ushort)(payload[idx] | (payload[idx + 1] << 8));
                idx += 2;
            }
            return true;
        }
    }

    /// <summary>sp ↔ RPM 标定（来自实测标定表，见 README 附录 A）。</summary>
    public static class Calibration
    {
        // 转速上限：标定表顶是 4740（sp 4800），但 sp≥3700 后设备会阶跃跳到 5000+ RPM，
        // 4500~5000 之间没有平滑可控档位；故上限收到 4500（2026-11-17 实测：sp 3500→4410、sp 3600→4290~4440）。
        public const int MinRpm = 1410;
        public const int MaxRpm = 4500;
        public const int RpmSnap = 30;

        // 固定形态 sp -> RPM 的旧标定表已删除（与线性映射矛盾且无调用点）；
        // 现统一用下面的 SpPerRpm 线性映射。

        // 实测标定（2026-11-14，与 FanControl 旧表差异很大）：
        //   sp 800  → 1410 RPM（地板）
        //   sp 4075 → 5100 RPM（实测，旧表声称 4000→4020，严重偏低）
        // 用这两点做线性映射，比旧标定表可靠。
        const double SpPerRpm = 3275.0 / 3690.0;   // ≈ 0.8875 sp / RPM

        public static int RpmFromSetpoint(ushort sp)
        {
            if (sp <= 800) return 1410;
            double rpm = 1410 + (sp - 800) / SpPerRpm;
            return (int)Math.Round(rpm);
        }

        /// <summary>把目标 RPM 换成设备设定值 sp（固定形态用）。</summary>
        public static ushort SetpointFromRpm(int rpm)
        {
            if (rpm <= MinRpm) return 800;
            double sp = 800 + (rpm - MinRpm) * SpPerRpm;
            int v = (int)Math.Round(sp);
            if (v < 800) v = 800;
            // 上限 3500：约对应 4450 RPM，给 sp 阶跃区（3600 起 4290~4440 波动）留一点裕度
            if (v > 3500) v = 3500;
            return (ushort)v;
        }

        public static int Snap(int rpm)
        {
            int q = (int)Math.Round((double)rpm / RpmSnap) * RpmSnap;
            if (q < MinRpm) q = MinRpm;
            if (q > MaxRpm) q = MaxRpm;
            return q;
        }
    }
}




