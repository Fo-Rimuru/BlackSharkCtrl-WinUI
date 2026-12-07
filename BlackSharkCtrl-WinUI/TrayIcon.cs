using System;
using System.Runtime.InteropServices;

namespace BlackShark
{
    /// <summary>WinUI3 没有 NotifyIcon，这里用 Win32 Shell_NotifyIcon 自建托盘图标。
    /// 通过子类化主窗口的消息过程接收托盘回调：双击显示窗口、右键弹菜单。</summary>
    public class TrayIcon : IDisposable
    {
        // ── Win32 ──
        const int WM_TRAYICON = 0x8000 + 0x1234;   // WM_APP + 0x1234
        const int WM_LBUTTONDBLCLK = 0x0203;
        const int WM_RBUTTONUP = 0x0205;
        const int WM_CONTEXTMENU = 0x007B;

        const uint NIM_ADD = 0;
        const uint NIM_MODIFY = 1;
        const uint NIM_DELETE = 2;

        const uint NIF_MESSAGE = 0x01;
        const uint NIF_ICON = 0x02;
        const uint NIF_TIP = 0x04;

        const int GWLP_WNDPROC = -4;
        const uint MF_STRING = 0x0000;
        const uint MF_SEPARATOR = 0x0800;
        const uint TPM_RIGHTBUTTON = 0x0002;
        const uint TPM_RETURNCMD = 0x0100;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct NOTIFYICONDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr LoadImage(IntPtr hinst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
        static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool AppendMenu(IntPtr hMenu, uint uFlags, uint uIDNewItem, string lpNewItem);

        [DllImport("user32.dll")]
        static extern int TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

        [DllImport("user32.dll")]
        static extern bool DestroyMenu(IntPtr hMenu);

        [DllImport("user32.dll")]
        static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint msg, uint action, IntPtr pChangeFilterStruct);

        const uint MSGFLT_ALLOW = 1;

        static readonly uint TaskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X; public int Y; }

        const uint IMAGE_ICON = 1;
        const uint LR_LOADFROMFILE = 0x0010;
        const int SW_SHOW = 5;
        const int SW_RESTORE = 9;

        // ── 状态 ──
        IntPtr _hwnd;
        IntPtr _hIcon;
        IntPtr _oldWndProc;
        WndProcDelegate _wndProc;      // 必须用字段持有，否则委托被 GC 回收会崩
        NOTIFYICONDATA _data;
        bool _installed;

        public bool IsInstalled { get { return _installed; } }
        public Action ShowWindowAction { get; set; }
        public Action ExitAction { get; set; }

        public bool Install(IntPtr hwnd, string iconPath, string tip)
        {
            if (hwnd == IntPtr.Zero) return false;

            // 已经接管过窗口过程（可能是上次 Shell_NotifyIcon 注册失败但子类化已生效）：
            // 只重试图标注册，绝不能再 SetWindowLongPtr——否则旧过程指针会指向自己，消息无限递归（栈溢出 0xC00000FD）。
            if (_oldWndProc != IntPtr.Zero)
            {
                try
                {
                    _data.hWnd = hwnd;
                    _installed = Shell_NotifyIcon(NIM_ADD, ref _data);
                }
                catch { _installed = false; }
                return _installed;
            }

            _hwnd = hwnd;

            try
            {
                _hIcon = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
            }
            catch { _hIcon = IntPtr.Zero; }

            _wndProc = new WndProcDelegate(TrayWndProc);
            _oldWndProc = SetWindowLongPtr(_hwnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_wndProc));

            _data = new NOTIFYICONDATA();
            _data.cbSize = Marshal.SizeOf(typeof(NOTIFYICONDATA));
            _data.hWnd = _hwnd;
            _data.uID = 1;
            _data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
            _data.uCallbackMessage = WM_TRAYICON;
            _data.hIcon = _hIcon;
            _data.szTip = (tip ?? "黑鲨 BRB02 控制台");
            _data.szInfo = "";
            _data.szInfoTitle = "";

            _installed = Shell_NotifyIcon(NIM_ADD, ref _data);
            if (_installed)
            {
                // 提权进程（High IL）与 Explorer（Medium IL）之间 UIPI 会拦 WM_TRAYICON，
                // 表现为"托盘图标在但双击/右键没反应"：显式放行托盘消息与 TaskbarCreated。
                try
                {
                    ChangeWindowMessageFilterEx(_hwnd, (uint)WM_TRAYICON, MSGFLT_ALLOW, IntPtr.Zero);
                    ChangeWindowMessageFilterEx(_hwnd, TaskbarCreatedMsg, MSGFLT_ALLOW, IntPtr.Zero);
                }
                catch { }
            }
            if (!_installed)
            {
                try
                {
                    System.IO.File.AppendAllText(
                        System.IO.Path.Combine(AppContext.BaseDirectory, "crash_winui.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [Tray] Shell_NotifyIcon failed err=" +
                        Marshal.GetLastWin32Error() + " hIcon=" + _hIcon + " hwnd=" + hwnd + Environment.NewLine);
                }
                catch { }
            }
            return _installed;
        }

        public void UpdateTip(string tip)
        {
            if (!_installed) return;
            _data.szTip = tip ?? "";
            uint old = _data.uFlags;
            _data.uFlags = NIF_TIP;
            try { Shell_NotifyIcon(NIM_MODIFY, ref _data); } finally { _data.uFlags = old; }   // 还原标志，避免下次 NIM_ADD 变成无图标项
        }

        IntPtr TrayWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            // Explorer 重启后托盘会清空：无条件重挂（先删旧图标句柄，再按当前 _data 重新添加），
            // 不再要求 _installed==true——之前一次注册失败过的实例也能借此恢复。
            if (msg == TaskbarCreatedMsg)
            {
                if (_data.hWnd != IntPtr.Zero)
                {
                    try { Shell_NotifyIcon(NIM_DELETE, ref _data); } catch { }
                    try { _installed = Shell_NotifyIcon(NIM_ADD, ref _data); } catch { }
                }
                return IntPtr.Zero;
            }
            if (msg == WM_TRAYICON)
            {
                int evt = lParam.ToInt32() & 0xFFFF;
                if (evt == WM_LBUTTONDBLCLK)
                {
                    Action a = ShowWindowAction;
                    if (a != null) a();
                    return IntPtr.Zero;
                }
                if (evt == WM_RBUTTONUP || evt == WM_CONTEXTMENU)
                {
                    ShowMenu();
                    return IntPtr.Zero;
                }
            }
            return CallWindowProc(_oldWndProc, hWnd, msg, wParam, lParam);
        }

        void ShowMenu()
        {
            POINT pt;
            GetCursorPos(out pt);
            IntPtr menu = CreatePopupMenu();
            AppendMenu(menu, MF_STRING, 1, "显示窗口");
            AppendMenu(menu, MF_SEPARATOR, 0, null);
            AppendMenu(menu, MF_STRING, 2, "退出");
            SetForegroundWindow(_hwnd);
            int cmd = TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
            PostMessage(_hwnd, 0x0000, IntPtr.Zero, IntPtr.Zero);   // WM_NULL，防菜单残留
            DestroyMenu(menu);

            if (cmd == 1)
            {
                Action a = ShowWindowAction;
                if (a != null) a();
            }
            else if (cmd == 2)
            {
                Action a = ExitAction;
                if (a != null) a();
            }
        }

        /// <summary>把窗口从任务栏/前台隐藏（托盘图标保留）。</summary>
        public void HideWindow()
        {
            if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, 0 /* SW_HIDE */);
        }

        /// <summary>重新显示并还原窗口。</summary>
        public void ShowWindow()
        {
            if (_hwnd == IntPtr.Zero) return;
            ShowWindow(_hwnd, SW_SHOW);
            ShowWindow(_hwnd, SW_RESTORE);
            SetForegroundWindow(_hwnd);
        }

        public void Dispose()
        {
            if (_installed)
            {
                try { Shell_NotifyIcon(NIM_DELETE, ref _data); } catch { }
                _installed = false;
            }
            if (_hwnd != IntPtr.Zero && _oldWndProc != IntPtr.Zero)
            {
                try { SetWindowLongPtr(_hwnd, GWLP_WNDPROC, _oldWndProc); } catch { }
                _oldWndProc = IntPtr.Zero;
            }
            if (_hIcon != IntPtr.Zero)
            {
                try { DestroyIcon(_hIcon); } catch { }
                _hIcon = IntPtr.Zero;
            }
        }
    }
}

