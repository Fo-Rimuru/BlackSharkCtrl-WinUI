using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace BlackShark
{
    public partial class App : Application
    {
        public static MainWindow MainWindowInstance { get; private set; }

        // 单实例锁：双触发器/手动双击/提权重启都可能让进程同时出现两次
        static Mutex _singleInstance;
        const string MutexName = "Local\\BlackSharkCtrl-WinUI";

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        static void CrashLog(string tag, string detail)
        {
            try
            {
                string path = System.IO.Path.Combine(AppContext.BaseDirectory, "crash_winui.log");
                System.IO.File.AppendAllText(path,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + tag + "] " + detail + Environment.NewLine);
            }
            catch { }
        }

        public App()
        {
            InitializeComponent();
            // 深色主题：WinUI3 会让原生标题栏一并跟随
            RequestedTheme = ApplicationTheme.Dark;

            // 开机自启场景看不到 UI 日志，崩溃信息一律落文件
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, System.UnhandledExceptionEventArgs e)
            {
                CrashLog("AppDomain", (e.ExceptionObject == null ? "null" : e.ExceptionObject.ToString()) +
                                     "  IsTerminating=" + e.IsTerminating);
            };
            TaskScheduler.UnobservedTaskException += delegate(object s, UnobservedTaskExceptionEventArgs e)
            {
                CrashLog("Task", e.Exception == null ? "null" : e.Exception.ToString());
                e.SetObserved();
            };

            UnhandledException += (s, e) =>
            {
                e.Handled = true;
                CrashLog("UI", (e.Message ?? "") + " / " + (e.Exception == null ? "null" : e.Exception.ToString()));
                try { MainWindowInstance?.AppendLog("未处理异常: " + e.Message); } catch { }
            };

            CrashLog("Startup", "App 构造完成");
            EnsureLocalDumps();
        }

        /// <summary>开启 WER LocalDumps：0xC0000005 这类快速失败（系统 WER 被禁时无报告）也能留下 .dmp。</summary>
        static void EnsureLocalDumps()
        {
            try
            {
                string exe = System.IO.Path.GetFileName(Environment.ProcessPath ?? "BlackSharkCtrl.WinUI.exe");
                string dumpDir = System.IO.Path.Combine(AppContext.BaseDirectory, "crashdumps");
                if (!System.IO.Directory.Exists(dumpDir)) System.IO.Directory.CreateDirectory(dumpDir);
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(
                    @"SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\" + exe))
                {
                    if (key != null)
                    {
                        key.SetValue("DumpFolder", dumpDir, Microsoft.Win32.RegistryValueKind.ExpandString);
                        key.SetValue("DumpType", 2, Microsoft.Win32.RegistryValueKind.DWord);      // 2=完整内存转储
                        key.SetValue("DumpCount", 5, Microsoft.Win32.RegistryValueKind.DWord);
                    }
                }
            }
            catch { }   // 非管理员时写 HKLM 会失败，忽略即可
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            try
            {
                if (!AcquireSingleInstance())
                {
                    CrashLog("SingleInstance", "已有实例在运行，激活它并退出本次启动");
                    ActivateExistingInstance();
                    Exit();
                    return;
                }

                MainWindowInstance = new MainWindow();
                CrashLog("Launched", "主窗口构造完成");
                MainWindowInstance.Activate();
                CrashLog("Launched", "Activate 完成");
                ResizeAndCenter(MainWindowInstance, 1180, 812);
                CrashLog("Launched", "Resize 完成");
                // 开机自启（带 --minimized）时立即收进托盘；手动启动正常显示窗口
                if (MainWindowInstance.ShouldStartHidden) MainWindowInstance.HideToTray();
                CrashLog("Launched", "主窗口已创建 hidden=" + MainWindowInstance.ShouldStartHidden);
            }
            catch (Exception ex)
            {
                CrashLog("OnLaunched", ex.ToString());
                try { Exit(); } catch { }
            }
        }

        /// <summary>获取单实例锁；已有实例时最多等待 3 秒（覆盖提权重启时旧进程退出的时间）。</summary>
        static bool AcquireSingleInstance()
        {
            try
            {
                bool created;
                _singleInstance = new Mutex(true, MutexName, out created);
                if (created) return true;

                for (int i = 0; i < 12; i++)
                {
                    Thread.Sleep(250);
                    _singleInstance.Dispose();
                    _singleInstance = new Mutex(true, MutexName, out created);
                    if (created) return true;
                }
                return false;
            }
            catch
            {
                return true;   // 锁不可用时宁可让程序启动，也不要卡死
            }
        }

        static void ActivateExistingInstance()
        {
            try
            {
                IntPtr h = FindWindow(null, "黑鲨 BRB02 散热控制台");
                if (h != IntPtr.Zero)
                {
                    ShowWindow(h, 9 /* SW_RESTORE */);
                    SetForegroundWindow(h);
                }
                else
                {
                    // 跨完整性级别（提权实例）时 FindWindow 可能失败，提示用户从托盘打开
                    CrashLog("SingleInstance", "已存在实例但无法定位其窗口（可能运行在更高权限）；请从系统托盘打开");
                }
            }
            catch { }
        }

        static void ResizeAndCenter(Window window, int width, int height)
        {
            try
            {
                AppWindow aw = window.AppWindow;
                if (aw == null) return;
                DisplayArea area = DisplayArea.GetFromWindowId(aw.Id, DisplayAreaFallback.Primary);
                int w = Math.Min(width, area.WorkArea.Width);
                int h = Math.Min(height, area.WorkArea.Height);
                aw.MoveAndResize(new RectInt32(
                    area.WorkArea.X + (area.WorkArea.Width - w) / 2,
                    area.WorkArea.Y + (area.WorkArea.Height - h) / 2,
                    w, h));
            }
            catch { }
        }
    }
}
