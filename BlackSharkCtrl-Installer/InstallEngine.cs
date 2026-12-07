using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Versioning;

namespace BlackSharkCtrl.Installer
{
    public readonly struct InstallProgress
    {
        public double Percent { get; }
        public string Status { get; }
        public InstallProgress(double percent, string status) { Percent = percent; Status = status; }
    }

    [SupportedOSPlatform("windows")]
    public static class InstallEngine
    {
        const string AppName = "黑鲨 BRB02 散热控制台";
        const string ExeName = "BlackSharkCtrl.WinUI.exe";
        const string PayloadResource = "payload.zip";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\BlackSharkCtrl";

        /// <summary>默认安装目录：优先非系统盘；没有任何非系统盘时装到 %LOCALAPPDATA%（普通权限即可写，不需要管理员）。</summary>
        public static string PickDefaultDir()
        {
            try
            {
                DriveInfo d = new DriveInfo("D");
                if (d.DriveType == DriveType.Fixed && d.IsReady)
                    return Path.Combine(d.RootDirectory.FullName, "BlackSharkCtrl");
            }
            catch { }

            DriveInfo best = null;
            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                        if (drive.Name.StartsWith("C:", StringComparison.OrdinalIgnoreCase)) continue;
                        if (best == null || drive.AvailableFreeSpace > best.AvailableFreeSpace) best = drive;
                    }
                    catch { }
                }
            }
            catch { }

            if (best != null) return Path.Combine(best.RootDirectory.FullName, "BlackSharkCtrl");

            // 只有 C 盘：回退到用户目录（写 C:\ 根目录需要管理员，普通权限安装会失败）
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlackSharkCtrl");
        }

        public static async Task InstallAsync(string targetDir, IProgress<InstallProgress> progress)
        {
            progress.Report(new InstallProgress(0, "正在准备…"));

            // 运行中的程序会锁住 exe，直接覆盖必然失败；先提示退出
            Process[] running = Process.GetProcessesByName("BlackSharkCtrl.WinUI");
            if (running.Length > 0)
                throw new InvalidOperationException("程序正在运行：请先从系统托盘退出，再重新安装。");

            string rootFull = Path.GetFullPath(targetDir);
            string staging = Path.Combine(Path.GetTempPath(), "BlackSharkCtrl-install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);

            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream payload = asm.GetManifestResourceStream(PayloadResource))
                {
                    if (payload == null)
                        throw new InvalidOperationException("安装包不完整：缺少程序文件（payload.zip）。");

                    using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
                    {
                        int total = zip.Entries.Count;
                        int done = 0;

                        foreach (ZipArchiveEntry entry in zip.Entries)
                        {
                            string rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                            string dest = Path.GetFullPath(Path.Combine(staging, rel));
                            // zip slip 防护：条目不得逃出临时目录
                            if (!dest.StartsWith(Path.GetFullPath(staging), StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("安装包包含非法路径：" + entry.FullName);

                            if (string.IsNullOrEmpty(entry.Name))
                            {
                                Directory.CreateDirectory(dest);
                                done++;
                                continue;
                            }

                            Directory.CreateDirectory(Path.GetDirectoryName(dest));
                            using (Stream src = entry.Open())
                            using (FileStream dst = File.Create(dest))
                            {
                                await src.CopyToAsync(dst);
                            }

                            done++;
                            progress.Report(new InstallProgress(done * 80.0 / Math.Max(1, total), "正在解压程序文件…"));
                        }
                    }
                }

                // 全部解压成功后再写入目标目录：中途失败不会破坏已安装的旧版本
                foreach (string src in Directory.GetFiles(staging, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(staging, src);
                    string dest = Path.Combine(rootFull, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    File.Copy(src, dest, true);
                }
                progress.Report(new InstallProgress(88, "正在安装文件…"));
            }
            finally
            {
                try { Directory.Delete(staging, true); } catch { }
            }

            progress.Report(new InstallProgress(92, "正在创建快捷方式…"));
            CreateShortcuts(targetDir);

            progress.Report(new InstallProgress(97, "正在写入卸载信息…"));
            WriteUninstallInfo(targetDir);

            progress.Report(new InstallProgress(100, "安装完成"));
        }

        static void CreateShortcuts(string targetDir)
        {
            try
            {
                string exe = Path.Combine(targetDir, ExeName);
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string programs = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName);
                Directory.CreateDirectory(programs);

                CreateShortcut(Path.Combine(desktop, AppName + ".lnk"), exe, targetDir);
                CreateShortcut(Path.Combine(programs, AppName + ".lnk"), exe, targetDir);
            }
            catch { }
        }

        static void CreateShortcut(string lnkPath, string target, string workDir)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                dynamic shell = Activator.CreateInstance(shellType);
                dynamic link = shell.CreateShortcut(lnkPath);
                link.TargetPath = target;
                link.WorkingDirectory = workDir;
                link.IconLocation = target + ",0";
                link.Save();
            }
            catch { }
        }

        static void WriteUninstallInfo(string targetDir)
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(UninstallKey))
                {
                    if (key == null) return;
                    key.SetValue("DisplayName", AppName);
                    key.SetValue("DisplayIcon", Path.Combine(targetDir, ExeName));
                    key.SetValue("DisplayVersion", "1.0.0");
                    key.SetValue("InstallLocation", targetDir);
                    key.SetValue("Publisher", "Fo-Rimuru");
                    key.SetValue("NoModify", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, Microsoft.Win32.RegistryValueKind.DWord);
                    // 卸载入口：安装器自身以 --uninstall 模式运行
                    string setup = Path.Combine(AppContext.BaseDirectory, "BlackSharkCtrl.Setup.exe");
                    key.SetValue("UninstallString", "\"" + setup + "\" --uninstall \"" + targetDir + "\"");
                }
            }
            catch { }
        }

        /// <summary>卸载：结束进程、删除快捷方式/注册表项/开机自启任务/安装目录。</summary>
        public static void Uninstall(string targetDir)
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName("BlackSharkCtrl.WinUI"))
                {
                    try { p.Kill(); p.WaitForExit(3000); } catch { }
                }
            }
            catch { }

            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string programs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName);
                try { File.Delete(Path.Combine(desktop, AppName + ".lnk")); } catch { }
                try { Directory.Delete(programs, true); } catch { }
            }
            catch { }

            try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", "/delete /tn \"BlackSharkCtrl-WinUI\" /f");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(5000);
                }
            }
            catch { }

            try
            {
                // 卸载时安装器自身可能就在目标目录里：延时一会儿再删，或者删除其余内容
                if (!string.IsNullOrEmpty(targetDir) && Directory.Exists(targetDir))
                {
                    string self = Path.GetFullPath(AppContext.BaseDirectory);
                    string target = Path.GetFullPath(targetDir);
                    if (string.Equals(self.TrimEnd('\\'), target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    {
                        // 安装器在目标目录：删除除自身以外的内容，自身稍后由用户手动删除
                        foreach (string dir in Directory.GetDirectories(target))
                        {
                            try { Directory.Delete(dir, true); } catch { }
                        }
                        foreach (string file in Directory.GetFiles(target))
                        {
                            if (string.Equals(file, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) continue;
                            if (string.Equals(file, Path.Combine(target, "BlackSharkCtrl.Setup.exe"), StringComparison.OrdinalIgnoreCase)) continue;
                            try { File.Delete(file); } catch { }
                        }
                    }
                    else
                    {
                        Directory.Delete(target, true);
                    }
                }
            }
            catch { }
        }
    }
}
