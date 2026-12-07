using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BlackShark
{
    /// <summary>Windows HID / SetupAPI 的原生封装。</summary>
    public static class HidNative
    {
        const uint DIGCF_PRESENT = 0x02;
        const uint DIGCF_DEVICEINTERFACE = 0x10;
        const uint GENERIC_READ = 0x80000000;
        const uint GENERIC_WRITE = 0x40000000;
        const uint FILE_SHARE_READ = 0x01;
        const uint FILE_SHARE_WRITE = 0x02;
        const uint OPEN_EXISTING = 3;
        const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        const int ERROR_IO_PENDING = 997;

        [DllImport("hid.dll")]
        static extern void HidD_GetHidGuid(out Guid guid);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, ref OVERLAPPED lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, ref OVERLAPPED lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr CreateEvent(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, IntPtr lpName);

        [DllImport("kernel32.dll")]
        static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetOverlappedResult(SafeFileHandle hFile, ref OVERLAPPED lpOverlapped, out uint lpNumberOfBytesTransferred, bool bWait);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CancelIo(SafeFileHandle hFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("hid.dll", SetLastError = true)]
        static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

        [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool HidD_GetProductString(SafeFileHandle hidDeviceObject, StringBuilder buffer, uint bufferLength);

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDD_ATTRIBUTES
        {
            public uint Size;
            public ushort VendorID;
            public ushort ProductID;
            public ushort VersionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct OVERLAPPED
        {
            public IntPtr Internal;
            public IntPtr InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr hEvent;
        }

        public static List<string> EnumeratePaths()
        {
            List<string> result = new List<string>();
            Guid hidGuid;
            HidD_GetHidGuid(out hidGuid);
            IntPtr set = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == IntPtr.Zero) return result;

            SP_DEVICE_INTERFACE_DATA did = new SP_DEVICE_INTERFACE_DATA();
            did.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
            uint i = 0;
            while (true)
            {
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref did)) break;
                i++;
                uint required = 0;
                SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out required, IntPtr.Zero);
                if (required == 0) continue;

                IntPtr detail = Marshal.AllocHGlobal((int)required);
                try
                {
                    if (IntPtr.Size == 8) Marshal.WriteInt32(detail, 8);
                    else Marshal.WriteInt32(detail, 6);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref did, detail, required, out required, IntPtr.Zero))
                    {
                        // SP_DEVICE_INTERFACE_DETAIL_DATA_W：DevicePath 紧跟在 DWORD cbSize 后（偏移 4）
                        string path = Marshal.PtrToStringUni(new IntPtr(detail.ToInt64() + 4));
                        if (!string.IsNullOrEmpty(path)) result.Add(path);
                    }
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
            SetupDiDestroyDeviceInfoList(set);
            return result;
        }

        public static SafeFileHandle OpenReadWrite(string path)
        {
            return CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        }

        public static SafeFileHandle OpenOverlapped(string path)
        {
            return CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        }

        public static int WriteReport(SafeFileHandle h, byte[] report)
        {
            if (h == null || h.IsInvalid) return -1;
            uint written;
            if (!WriteFile(h, report, (uint)report.Length, out written, IntPtr.Zero))
                return -Marshal.GetLastWin32Error();
            return (int)written;
        }

        public static byte[] ReadOnce(SafeFileHandle h, int length, int timeoutMs, out int err)
        {
            err = 0;
            if (h == null || h.IsInvalid) { err = -1; return null; }
            IntPtr ev = CreateEvent(IntPtr.Zero, true, false, IntPtr.Zero);
            if (ev == IntPtr.Zero) { err = Marshal.GetLastWin32Error(); return null; }
            try
            {
                OVERLAPPED ov = new OVERLAPPED();
                ov.hEvent = ev;
                byte[] buf = new byte[length];
                uint got;
                if (ReadFile(h, buf, (uint)length, out got, ref ov))
                    return buf;
                err = Marshal.GetLastWin32Error();
                if (err != ERROR_IO_PENDING) return null;

                uint wait = WaitForSingleObject(ev, (uint)timeoutMs);
                if (wait == 0)
                {
                    uint transferred;
                    if (GetOverlappedResult(h, ref ov, out transferred, false) && transferred > 0)
                        return buf;
                    err = Marshal.GetLastWin32Error();
                    return null;
                }
                CancelIo(h);
                // 必须等内核确认取消完成再关事件句柄：否则内核仍可能写已释放的 OVERLAPPED/事件（偶发访问冲突）
                uint cancelled;
                GetOverlappedResult(h, ref ov, out cancelled, true);
                err = 1460;
                return null;
            }
            finally { CloseHandle(ev); }
        }

        public static HIDD_ATTRIBUTES GetAttributes(SafeFileHandle h)
        {
            HIDD_ATTRIBUTES a = new HIDD_ATTRIBUTES();
            a.Size = (uint)Marshal.SizeOf(typeof(HIDD_ATTRIBUTES));
            HidD_GetAttributes(h, ref a);
            return a;
        }

        public static string GetProductString(SafeFileHandle h)
        {
            StringBuilder sb = new StringBuilder(260);
            if (HidD_GetProductString(h, sb, (uint)(sb.Capacity * 2)))
                return sb.ToString();
            return "";
        }
    }
}
