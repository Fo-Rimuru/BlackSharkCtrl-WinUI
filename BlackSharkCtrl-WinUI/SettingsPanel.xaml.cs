using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace BlackShark
{
    /// <summary>设置页：设备固件开关（智能启停/通电自启）、调速参数、开机自启。</summary>
    public sealed partial class SettingsPanel : UserControl
    {
        public BlackSharkDevice Device { get; set; }
        public Config Cfg { get; set; }
        public Action<string> Log { get; set; }
        public Action OnTuningChanged { get; set; }
        public Action OnGlowRadiusChanged { get; set; }

        bool _suppress;

        // 高级调速参数是否已解锁（每次启动默认锁定，避免误改）
        bool _advancedUnlocked;

        public SettingsPanel()
        {
            InitializeComponent();
            // 长中文文案放代码里赋值：XamlCompiler 3.0 在 XAML 里遇到超长中文字符串会崩溃（0xC0000005）
            if (AdvancedHint != null)
                AdvancedHint.Text = "高级参数默认锁定。死区、写入间隔、平滑样本会直接影响风扇行为：" +
                                    "设置不当可能导致转速不跟随温度、风扇频繁变速或响应迟钝。" +
                                    "开启前请确认了解每项含义。";
            ApplyAdvancedState(false);
        }

        /// <summary>高级参数开关：打开前必须经过一次确认对话框。</summary>
        async void OnAdvancedSwitchToggled(object sender, RoutedEventArgs e)
        {
            if (_suppress) return;
            if (!AdvancedSwitch.IsOn)
            {
                ApplyAdvancedState(false);
                return;
            }

            try
            {
                ContentDialog dlg = new ContentDialog
                {
                    Title = "启用高级调速参数？",
                    Content = "这些参数直接控制风扇 PWM 的写入节奏与平滑程度：\n\n" +
                              "· 死区过大：温度变化时转速不跟随，可能过热\n" +
                              "· 写入间隔过小：风扇频繁变速，噪音与磨损增加\n" +
                              "· 平滑样本过小：转速抖动；过大：响应迟钝\n\n" +
                              "建议保持默认值，除非你清楚每项的含义。",
                    PrimaryButtonText = "我了解风险，启用",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = this.XamlRoot
                };
                ContentDialogResult r = await dlg.ShowAsync();
                bool ok = r == ContentDialogResult.Primary;
                _suppress = true;
                try { AdvancedSwitch.IsOn = ok; }
                finally { _suppress = false; }
                ApplyAdvancedState(ok);
            }
            catch
            {
                _suppress = true;
                try { AdvancedSwitch.IsOn = false; }
                finally { _suppress = false; }
                ApplyAdvancedState(false);
            }
        }

        void ApplyAdvancedState(bool unlocked)
        {
            _advancedUnlocked = unlocked;
            if (DeadbandBox != null) DeadbandBox.IsEnabled = unlocked;
            if (IntervalBox != null) IntervalBox.IsEnabled = unlocked;
            if (SmoothBox != null) SmoothBox.IsEnabled = unlocked;
            if (KeepAliveBox != null) KeepAliveBox.IsEnabled = unlocked;
            if (SaveTuningBtn != null) SaveTuningBtn.IsEnabled = unlocked;
            if (AdvancedHint != null)
                AdvancedHint.Visibility = unlocked ? Visibility.Collapsed : Visibility.Visible;
        }

        void Emit(string msg)
        {
            Action<string> h = Log;
            if (h != null) h(msg);
        }

        /// <summary>把当前配置与设备状态回填到界面（在设备连上之后调用）。</summary>
        public void RefreshFromState()
        {
            // 纯控件回填留在 UI 线程；设备查询/schtasks 放后台，避免每次连接卡住 UI 数秒
            Microsoft.UI.Dispatching.DispatcherQueue dq = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

            _suppress = true;
            try
            {
                Config c = Cfg;
                if (c != null)
                {
                    DeadbandBox.Value = c.DeadbandRpm;
                    IntervalBox.Value = c.WriteIntervalMs;
                    SmoothBox.Value = c.SmoothSamples;
                    KeepAliveBox.Value = c.KeepAliveMs;
                    GlowRadiusSlider.Value = Math.Max(60, Math.Min(400, c.GlowRadiusPx));
                }
            }
            finally { _suppress = false; }

            if (dq == null) return;
            Task.Run(delegate
            {
                bool taskExists = false;
                try { taskExists = IsTaskRegistered(); } catch { }
                bool gotOnOff = false, smart = false, powerOn = false;
                string fw = null;
                try
                {
                    BlackSharkDevice d = Device;
                    if (d != null && d.IsOpen)
                    {
                        gotOnOff = d.GetOnOff(out smart, out powerOn);
                        fw = d.GetFirmware();
                    }
                }
                catch { }

                dq.TryEnqueue(delegate
                {
                    _suppress = true;
                    try
                    {
                        AutoStartSwitch.IsOn = taskExists;
                        if (gotOnOff)
                        {
                            SmartSwitch.IsOn = smart;
                            PowerOnSwitch.IsOn = powerOn;
                        }
                        if (FirmwareCurrentText != null)
                            FirmwareCurrentText.Text = "当前固件：" + (string.IsNullOrEmpty(fw) ? "--" : fw);
                    }
                    finally { _suppress = false; }
                });
            });
        }

        const string TaskName = "BlackSharkCtrl-WinUI";

        async void OnCheckFirmware(object sender, RoutedEventArgs e)
        {
            CheckFirmwareBtn.IsEnabled = false;
            FirmwareUpdateText.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x8B, 0x8B, 0x94));
            FirmwareUpdateText.Text = "正在检查官方固件…";
            try
            {
                BlackSharkDevice d = Device;
                string current = null;
                if (d != null && d.IsOpen)
                {
                    try { current = await Task.Run(() => d.GetFirmware()); } catch { }
                }
                if (FirmwareCurrentText != null)
                    FirmwareCurrentText.Text = "当前固件：" + (string.IsNullOrEmpty(current) ? "--" : current);

                FirmwareUpdater.FirmwareInfo info = await FirmwareUpdater.FetchManifestAsync();
                if (info == null || info.IsEmpty)
                {
                    FirmwareUpdateText.Text = "无法解析官方固件清单（网络不通或清单格式已变化）";
                    FirmwareUpdateText.Foreground =
                        new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xF5, 0x9E, 0x0B));
                    return;
                }

                int cmp = FirmwareUpdater.CompareVersion(info.LastVersion, current ?? "0");
                if (cmp > 0)
                {
                    FirmwareUpdateText.Text = "发现新固件 " + info.LastVersion + "（当前 " + (current ?? "--") +
                        "）。请用黑鲨装备箱升级；第三方刷写有变砖风险，本工具不提供刷写。";
                    FirmwareUpdateText.Foreground =
                        new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xF5, 0x9E, 0x0B));

                    // 检测到新版本时直接调起官方装备箱（不自动刷写，由官方工具完成）
                    string tool = FirmwareUpdater.FindOfficialTool();
                    if (tool != null)
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo(tool) { UseShellExecute = true });
                            FirmwareUpdateText.Text = "发现新固件 " + info.LastVersion + "（当前 " + (current ?? "--") +
                                "），已启动黑鲨装备箱，请在其中完成固件升级。";
                        }
                        catch (Exception ex)
                        {
                            FirmwareUpdateText.Text += "（启动装备箱失败：" + ex.Message + "）";
                        }
                    }
                    else
                    {
                        FirmwareUpdateText.Text += "（未检测到已安装的黑鲨装备箱）";
                        Emit("未找到黑鲨装备箱，请先安装官方工具再升级固件");
                    }
                }
                else
                {
                    FirmwareUpdateText.Text = "已是最新固件（" + (current ?? info.LastVersion) + "）";
                    FirmwareUpdateText.Foreground =
                        new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x2E, 0xCC, 0x8F));
                }
                OpenToolBtn.Visibility = FirmwareUpdater.FindOfficialTool() != null
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                FirmwareUpdateText.Text = "检查失败：" + ex.Message;
                FirmwareUpdateText.Foreground =
                    new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xF0, 0x52, 0x52));
            }
            finally
            {
                CheckFirmwareBtn.IsEnabled = true;
            }
        }

        void OnOpenOfficialTool(object sender, RoutedEventArgs e)
        {
            string path = FirmwareUpdater.FindOfficialTool();
            if (path == null)
            {
                Emit("未找到黑鲨装备箱，请先安装官方工具");
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Emit("打开黑鲨装备箱失败：" + ex.Message);
            }
        }

        void OnGlowRadiusSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (GlowRadiusText != null)
                GlowRadiusText.Text = ((int)Math.Round(GlowRadiusSlider.Value)) + " px";
            if (_suppress) return;
            Config c = Cfg;
            if (c == null) return;
            c.GlowRadiusPx = (int)Math.Round(GlowRadiusSlider.Value);
            try { c.Save(Config.DefaultPath); } catch { }
            Action h = OnGlowRadiusChanged;
            if (h != null) h();
        }

        /// <summary>开机自启命令行参数：带此参数启动才收进托盘，手动启动正常显示窗口。</summary>
        internal const string AutoStartArg = "--minimized";

        /// <summary>创建/覆盖开机自启计划任务（带 --minimized，登录 30 秒后启动，2 分钟与 10 分钟各兜底一次）。</summary>
        static void CreateTask()
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            string args = "/create /tn \"" + TaskName + "\" /tr \"\\\"" + exe + "\\\" " + AutoStartArg +
                          "\" /sc onlogon /delay 0000:30 /rl highest /f";
            ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using (Process p = Process.Start(psi))
            {
                if (p != null) p.WaitForExit(5000);
            }
            EnsureBatteryFriendly();
            EnsureFallbackTrigger();
        }

        /// <summary>查询当前任务 XML（失败返回 null）。</summary>
        static string QueryTaskXml()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/query /tn \"" + TaskName + "\" /xml");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                string xml;
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return null;
                    xml = p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(3000);
                }
                return xml;
            }
            catch { return null; }
        }

        /// <summary>
        /// 追加兜底触发器（PT2M / PT10M）：开机早期 WinUI 初始化可能 fail-fast，
        /// 30 秒那次失败后 2 分钟、10 分钟各再拉一次；程序已在运行时 IgnoreNew 会忽略。
        /// 只在缺失时补加，不重建已有触发器（Set-ScheduledTask 重注册可能扰动触发）。
        /// </summary>
        static void EnsureFallbackTrigger()
        {
            try
            {
                string cmd = "$t=Get-ScheduledTask -TaskName '" + TaskName + "';" +
                             "$missing=@();" +
                             "foreach($d in @('PT2M','PT10M')){ if(@($t.Triggers | Where-Object { $_.Delay -eq $d }).Count -eq 0){ $missing += $d } };" +
                             "if($missing.Count -gt 0){" +
                             "$u=[System.Security.Principal.WindowsIdentity]::GetCurrent().Name;" +
                             "$all=@($t.Triggers);" +
                             "foreach($d in $missing){ $x=New-ScheduledTaskTrigger -AtLogOn -User $u; $x.Delay=$d; $all += $x };" +
                             "Set-ScheduledTask -TaskName '" + TaskName + "' -Trigger $all | Out-Null" +
                             "}";
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NonInteractive -Command \"" + cmd + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(15000);
                }
            }
            catch { }
        }

        /// <summary>
        /// 让计划任务更可靠：电池供电也启动（schtasks 默认 DisallowStartIfOnBatteries=true 会让笔记本
        /// 用电池开机时任务被拒），并开启失败重试（开机早期 WinUI 框架初始化可能 fail-fast）。
        /// 幂等：当前设置已符合时不调用 Set-ScheduledTask（避免每次启动都重注册任务、扰动触发器）。
        /// </summary>
        static void EnsureBatteryFriendly()
        {
            try
            {
                string xml = QueryTaskXml();
                if (xml != null
                    && xml.IndexOf("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", StringComparison.OrdinalIgnoreCase) >= 0
                    && xml.IndexOf("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", StringComparison.OrdinalIgnoreCase) >= 0
                    && xml.IndexOf("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return;   // 已是目标状态，什么都不做
                }

                string cmd = "$t=Get-ScheduledTask -TaskName '" + TaskName + "';" +
                             "$t.Settings.DisallowStartIfOnBatteries=$false;" +
                             "$t.Settings.StopIfGoingOnBatteries=$false;" +
                             "try{$t.Settings.ExecutionTimeLimit='PT0S'}catch{};" +
                             "$t.Settings.RestartCount=3;" +
                             "$t.Settings.RestartInterval='PT2M';" +
                             "Set-ScheduledTask -TaskName '" + TaskName + "' -Settings $t.Settings | Out-Null";
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NonInteractive -Command \"" + cmd + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(15000);
                }
            }
            catch { }
        }

        /// <summary>旧版本创建的计划任务没有 --minimized（或 exe 路径变了），启动时自愈重建一次。</summary>
        internal static void EnsureTaskArguments()
        {
            try
            {
                if (!IsTaskRegistered()) return;

                string xml = QueryTaskXml();
                if (xml == null) return;

                string exe = Process.GetCurrentProcess().MainModule.FileName;
                bool hasArg = xml.IndexOf(AutoStartArg, StringComparison.OrdinalIgnoreCase) >= 0;
                bool sameExe = !string.IsNullOrEmpty(exe) &&
                               xml.IndexOf(exe, StringComparison.OrdinalIgnoreCase) >= 0;
                if (hasArg && sameExe)
                {
                    EnsureBatteryFriendly();   // 幂等：已符合则不重写
                    EnsureFallbackTrigger();   // 仅在缺失 PT2M/PT10M 时补加
                    return;
                }

                CreateTask();   // 参数缺失或 exe 路径已变化
            }
            catch { }
        }

        static bool IsTaskRegistered()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/query /tn \"" + TaskName + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return false;
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(3000);
                    return p.ExitCode == 0;
                }
            }
            catch { return false; }
        }

        /// <summary>外部（API）设置两个固件开关，并抑制 Toggled 回写。</summary>
        public void SetDeviceSwitches(bool smart, bool powerOn)
        {
            _suppress = true;
            try
            {
                SmartSwitch.IsOn = smart;
                PowerOnSwitch.IsOn = powerOn;
            }
            finally { _suppress = false; }
        }

        void OnDeviceSwitchToggled(object sender, RoutedEventArgs e)
        {
            if (_suppress) return;
            BlackSharkDevice d = Device;
            if (d == null || !d.IsOpen) { Emit("设备未连接，开关未写入"); return; }

            bool smart = SmartSwitch.IsOn;
            bool powerOn = PowerOnSwitch.IsOn;
            bool ok = d.SetOnOff(smart, powerOn);
            Emit(ok
                ? ("设备开关已更新：智能启停=" + (smart ? "开" : "关") + "，通电自启=" + (powerOn ? "开" : "关"))
                : "设备开关写入失败");
        }

        void OnSaveTuning(object sender, RoutedEventArgs e)
        {
            if (!_advancedUnlocked)
            {
                Emit("调速参数处于锁定状态，请先在右上角开启「高级模式」");
                return;
            }
            Config c = Cfg;
            if (c == null) return;
            c.DeadbandRpm = (int)Math.Round(DeadbandBox.Value);
            c.WriteIntervalMs = (int)Math.Round(IntervalBox.Value);
            c.SmoothSamples = (int)Math.Round(SmoothBox.Value);
            c.KeepAliveMs = (int)Math.Round(KeepAliveBox.Value);
            c.ClampTuning();
            try { c.Save(Config.DefaultPath); } catch { }
            Emit("已保存调速参数：死区 " + c.DeadbandRpm + " RPM，间隔 " + c.WriteIntervalMs +
                 " ms，平滑 " + c.SmoothSamples + " 样本，保活 " + c.KeepAliveMs + " ms");
            Action h = OnTuningChanged;
            if (h != null) h();
        }

        void OnAutoStartToggled(object sender, RoutedEventArgs e)
        {
            if (_suppress) return;
            bool enable = AutoStartSwitch.IsOn;
            Microsoft.UI.Dispatching.DispatcherQueue dq = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();   // 在 UI 线程捕获，后台线程拿不到
            // schtasks/PowerShell 可能阻塞数秒（甚至 30+ 秒），全部放到后台线程，UI 不冻结
            Task.Run(delegate
            {
                try
                {
                    if (enable)
                    {
                        CreateTask();
                    }
                    else
                    {
                        string args = "/delete /tn \"" + TaskName + "\" /f";
                        ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", args);
                        psi.UseShellExecute = false;
                        psi.CreateNoWindow = true;
                        using (Process p = Process.Start(psi))
                        {
                            if (p != null) p.WaitForExit(5000);
                        }
                    }
                }
                catch { }

                // 以实际执行结果为准回填开关，避免"操作失败但界面显示已改"
                bool actual = false;
                try { actual = IsTaskRegistered(); } catch { }
                if (dq != null)
                {
                    dq.TryEnqueue(delegate
                    {
                        _suppress = true;
                        try { AutoStartSwitch.IsOn = actual; }
                        finally { _suppress = false; }
                        if (actual == enable) Emit(enable ? "已创建开机自启计划任务" : "已删除开机自启计划任务");
                        else Emit(enable ? "开机自启创建失败（计划任务未建立）" : "开机自启删除失败（计划任务仍存在）");
                    });
                }
            });
        }
    }
}
