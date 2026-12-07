using System;
using System.IO;
using System.Windows;

namespace BlackSharkCtrl.Showcase
{
    public partial class App : System.Windows.Application
    {
        static readonly string FlagDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "BlackSharkCtrl-Showcase");

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            bool all = File.Exists(Path.Combine(FlagDir, "ALL"));
            bool progressMode = File.Exists(Path.Combine(FlagDir, "PROGRESS"));
            bool failMode = File.Exists(Path.Combine(FlagDir, "FAILED"));

            if (all)
            {
                // 四种演示一起摆出来：左转圈/右进度，上成功/下失败
                new MainWindow(false, false, 120, 120).Show();   // 转圈 · 成功
                new MainWindow(true, false, 440, 120).Show();    // 转圈 · 失败
                new MainWindow(false, true, 120, 460).Show();    // 进度 · 成功
                new MainWindow(true, true, 440, 460).Show();     // 进度 · 失败
                return;
            }

            if (progressMode)
            {
                new MainWindow(false, true, 120, 120).Show();
                new MainWindow(true, true, 440, 120).Show();
                return;
            }

            new MainWindow(failMode, false, 120, 120).Show();
        }
    }
}
