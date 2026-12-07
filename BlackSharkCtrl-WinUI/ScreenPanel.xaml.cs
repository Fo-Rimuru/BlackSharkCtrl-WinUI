using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace BlackShark
{
    /// <summary>屏幕页：显示开关、三格显示项、屏保图上传（428×142 RGB565）、恢复纯黑。</summary>
    public sealed partial class ScreenPanel : UserControl
    {
        public BlackSharkDevice Device { get; set; }
        public Config Cfg { get; set; }
        public Action<string> Log { get; set; }
        /// <summary>上传状态回调：true=开始，false=结束（主机据此暂停 0x07 推送与控温写入）。</summary>
        public Action<bool> UploadStateChanged { get; set; }
        public IntPtr OwnerHwnd { get; set; }

        /// <summary>把上次保存的三格显示项回填（重启后调用）。</summary>
        public void LoadFromConfig()
        {
            Config c = Cfg;
            if (c == null) return;
            try
            {
                // 屏幕开关以设备实际状态为准
                BlackSharkDevice dev = Device;
                if (dev != null && dev.IsOpen)
                {
                    bool on = false;
                    if (dev.GetLcdSwitch(out on)) LcdSwitch.IsOn = on;
                }
                Cell1.SelectedIndex = Math.Max(0, Math.Min(7, c.LcdCell1));
                Cell2.SelectedIndex = Math.Max(0, Math.Min(7, c.LcdCell2));
                Cell3.SelectedIndex = Math.Max(0, Math.Min(7, c.LcdCell3));
            }
            catch { }
        }

        /// <summary>把当前三格显示项写进设备（连接后自动重放）。</summary>
        public void ApplyFromConfig()
        {
            try { OnApplyCells(null, null); } catch { }
        }

        void SaveToConfig()
        {
            Config c = Cfg;
            if (c == null) return;
            c.LcdCell1 = Cell1.SelectedIndex;
            c.LcdCell2 = Cell2.SelectedIndex;
            c.LcdCell3 = Cell3.SelectedIndex;
            try { c.Save(Config.DefaultPath); } catch { }
        }

        readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
        volatile bool _uploading;

        // 显示项 id ↔ 名称（0xC2 的可选 id）
        static readonly byte[] Ids = { 0, 1, 2, 3, 4, 5, 6, 7 };
        static readonly string[] Names = { "CPU 温度", "GPU 温度", "CPU 负载", "GPU 负载", "风扇转速", "磁盘", "内存", "时间" };

        public ScreenPanel()
        {
            InitializeComponent();
            foreach (string n in Names)
            {
                Cell1.Options.Add(n);
                Cell2.Options.Add(n);
                Cell3.Options.Add(n);
            }
            Cell1.SelectedIndex = 0;
            Cell2.SelectedIndex = 1;
            Cell3.SelectedIndex = 7;
        }

        void Emit(string msg)
        {
            Action<string> h = Log;
            if (h != null) h(msg);
        }

        void OnLcdSwitchToggled(object sender, RoutedEventArgs e)
        {
            BlackSharkDevice d = Device;
            if (d == null || !d.IsOpen) { Emit("设备未连接，屏幕开关未写入"); return; }
            bool on = LcdSwitch.IsOn;
            bool ok = d.SetLcdSwitch(on);
            Emit(ok ? ("屏幕开关：" + (on ? "开" : "关")) : "屏幕开关写入失败");
        }

        void OnApplyCells(object sender, RoutedEventArgs e)
        {
            BlackSharkDevice d = Device;
            if (d == null || !d.IsOpen) { Emit("设备未连接，显示参数未写入"); return; }

            byte[] ids = new byte[3];
            OptionDropdown[] boxes = { Cell1, Cell2, Cell3 };
            for (int i = 0; i < 3; i++)
            {
                int idx = boxes[i].SelectedIndex;
                if (idx < 0 || idx >= Ids.Length) idx = 0;
                ids[i] = Ids[idx];
            }
            bool ok = d.SetLcdShowPos(ids);
            SaveToConfig();   // 记住三格显示项
            Emit(ok ? "已写入屏幕显示参数" : "屏幕显示参数写入失败");
        }

        void OnBlackClick(object sender, RoutedEventArgs e)
        {
            StartUpload(new byte[BlackSharkDevice.ScreenBytes], "纯黑");
        }

        static void UploadDebug(string msg)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(AppContext.BaseDirectory, "upload_debug.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + msg + Environment.NewLine);
            }
            catch { }
        }

        async void OnUploadClick(object sender, RoutedEventArgs e)
        {
            BlackSharkDevice d = Device;
            if (d == null || !d.IsOpen) { Emit("设备未连接，无法上传"); return; }

            try
            {
                UploadDebug("--- begin, ownerHwnd=" + OwnerHwnd + " ---");
                string path = await PickImagePathAsync();
                UploadDebug("picked path=" + (path ?? "(null)"));
                if (string.IsNullOrEmpty(path)) return;

                Emit("正在解码图片…");
                byte[] rgb565 = await Task.Run(delegate { return LoadImage(path); });
                UploadDebug("decoded bytes=" + (rgb565 == null ? "null" : rgb565.Length.ToString()));
                if (rgb565 == null) { Emit("图片解码失败"); return; }
                StartUpload(rgb565, System.IO.Path.GetFileName(path));
            }
            catch (Exception ex)
            {
                UploadDebug("EXCEPTION " + ex);
                Emit("选择图片失败：" + ex.GetType().Name + " " + ex.Message);
            }
        }

        /// <summary>优先用 WinRT 选择器（现代外观）；unpackaged 下它常抛 COM 异常，回退到 Win32 对话框。</summary>
        async Task<string> PickImagePathAsync()
        {
            try
            {
                FileOpenPicker picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".png");
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".bmp");
                if (OwnerHwnd != IntPtr.Zero)
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, OwnerHwnd);
                StorageFile file = await picker.PickSingleFileAsync();
                return file == null ? null : file.Path;
            }
            catch (Exception ex)
            {
                // unpackaged 进程里 FileOpenPicker 可能因缺少包标识失败，改用系统对话框
                UploadDebug("FileOpenPicker failed: " + ex.GetType().Name + " " + ex.Message);
                return PickWithWin32Dialog();
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct OpenFileName
        {
            public int lStructSize;
            public IntPtr hwndOwner;
            public IntPtr hInstance;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpstrFilter;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpstrCustomFilter;
            public int nMaxCustFilter;
            public int nFilterIndex;
            [MarshalAs(UnmanagedType.LPWStr)] public StringBuilder lpstrFile;
            public int nMaxFile;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpstrFileTitle;
            public int nMaxFileTitle;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpstrInitialDir;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpstrTitle;
            public int Flags;
            public short nFileOffset;
            public short nFileExtension;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpstrDefExt;
            public IntPtr lCustData;
            public IntPtr lpfnHook;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpTemplateName;
            public IntPtr pvReserved;
            public int dwReserved;
            public int flagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetOpenFileNameW(ref OpenFileName ofn);

        string PickWithWin32Dialog()
        {
            try
            {
                OpenFileName ofn = new OpenFileName();
                ofn.lStructSize = Marshal.SizeOf(typeof(OpenFileName));
                ofn.hwndOwner = OwnerHwnd;
                ofn.lpstrFilter = "图片文件\0*.png;*.jpg;*.jpeg;*.bmp\0所有文件\0*.*\0\0";
                ofn.lpstrFile = new StringBuilder(1024);
                ofn.nMaxFile = 1024;
                ofn.lpstrTitle = "选择要上传的图片（428×142 会被拉伸铺满屏幕）";
                // OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_EXPLORER
                ofn.Flags = 0x00001000 | 0x00000800 | 0x00080000;
                if (!GetOpenFileNameW(ref ofn)) return null;
                string path = ofn.lpstrFile.ToString();
                return string.IsNullOrEmpty(path) ? null : path;
            }
            catch (Exception ex)
            {
                UploadDebug("Win32 dialog failed: " + ex);
                Emit("打开文件对话框失败：" + ex.Message);
                return null;
            }
        }

        /// <summary>把任意图片解码并缩放成 428×142，再转成大端 RGB565。</summary>
        static byte[] LoadImage(string path)
        {
            try
            {
                Task<byte[]> t = LoadImageAsync(path);
                t.Wait(15000);
                return t.Result;
            }
            catch { return null; }
        }

        static async Task<byte[]> LoadImageAsync(string path)
        {
            StorageFile file = await StorageFile.GetFileFromPathAsync(path);
            using (IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read))
            {
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
                BitmapTransform transform = new BitmapTransform();
                transform.ScaledWidth = (uint)BlackSharkDevice.ScreenWidth;
                transform.ScaledHeight = (uint)BlackSharkDevice.ScreenHeight;
                transform.InterpolationMode = BitmapInterpolationMode.Fant;
                PixelDataProvider provider = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage);
                byte[] bgra = provider.DetachPixelData();

                int w = BlackSharkDevice.ScreenWidth;
                int h = BlackSharkDevice.ScreenHeight;
                byte[] rgb565 = new byte[w * h * 2];
                int o = 0;
                for (int i = 0; i + 3 < bgra.Length; i += 4)
                {
                    byte b = bgra[i];
                    byte g = bgra[i + 1];
                    byte r = bgra[i + 2];
                    ushort v = (ushort)(((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3));
                    rgb565[o++] = (byte)(v >> 8);      // 大端：高字节在前
                    rgb565[o++] = (byte)(v & 0xFF);
                }
                return rgb565;
            }
        }

        void StartUpload(byte[] rgb565, string label)
        {
            BlackSharkDevice d = Device;
            if (d == null || !d.IsOpen) { Emit("设备未连接，无法上传"); return; }
            if (_uploading) { Emit("上一次上传还在进行中"); return; }

            _uploading = true;
            Action<bool> onUp = UploadStateChanged;
            if (onUp != null) { try { onUp(true); } catch { } }
            UploadProgress.Visibility = Visibility.Visible;
            UploadProgress.Value = 0;
            Emit("开始上传「" + label + "」，约需 34 秒，期间控温写入会自动让路…");

            Task.Run(delegate
            {
                bool ok = false;
                try
                {
                    ok = d.UploadScreensaver(rgb565, delegate(int done, int total)
                    {
                        int pct = total > 0 ? (int)(done * 100L / total) : 0;
                        _ui.TryEnqueue(delegate
                        {
                            UploadProgress.Value = Math.Max(0, Math.Min(100, pct));
                        });
                    });
                }
                catch (Exception ex)
                {
                    _ui.TryEnqueue(delegate { Emit("上传异常：" + ex.Message); });
                }
                finally { _uploading = false; Action<bool> onUp2 = UploadStateChanged; if (onUp2 != null) { try { onUp2(false); } catch { } } }

                _ui.TryEnqueue(delegate
                {
                    UploadProgress.Visibility = Visibility.Collapsed;
                    Emit(ok ? ("「" + label + "」上传完成") : ("「" + label + "」上传失败"));
                });
            });
        }
    }
}



