using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace BlackShark
{
    /// <summary>
    /// 官方固件清单检查（只读）。黑鲨把 BRB02 的固件版本清单放在公开 OSS 上，
    /// 内容是带 BOM 的 INI（扩展名是 .zip 但并非压缩包）。
    /// 本工具只做「检查更新 + 引导用官方装备箱升级」，不做固件刷写（.ufw 加密、私有 bootloader，第三方刷写有变砖风险）。
    /// </summary>
    public static class FirmwareUpdater
    {
        public const string ManifestUrl =
            "https://blackshark-cn.oss-cn-shanghai.aliyuncs.com/Support/PC_APP/BRB02/Firmware.BRB02.Cooler_LastVersionNo.zip";

        public sealed class FirmwareInfo
        {
            public string LastVersion { get; set; }
            public string LastVersionUrl { get; set; }
            public string LastVersionMd5 { get; set; }
            public string UserMinVersion { get; set; }
            public bool IsEmpty => string.IsNullOrEmpty(LastVersion);
        }

        static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        public static async Task<FirmwareInfo> FetchManifestAsync()
        {
            byte[] data = await Http.GetByteArrayAsync(ManifestUrl);
            string text = Encoding.UTF8.GetString(data);

            FirmwareInfo info = new FirmwareInfo();
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim().TrimStart('\uFEFF');
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();
                switch (key)
                {
                    case "LastVersion": info.LastVersion = val; break;
                    case "LastVersionURL": info.LastVersionUrl = val; break;
                    case "LastVersionMD5": info.LastVersionMd5 = val; break;
                    case "UserMinVersion": info.UserMinVersion = val; break;
                }
            }
            return info;
        }

        /// <summary>版本比较（3.0.10 &gt; 3.0.3）：a 比 b 新返回正数。</summary>
        public static int CompareVersion(string a, string b)
        {
            int[] pa = ParseVersion(a);
            int[] pb = ParseVersion(b);
            int n = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < n; i++)
            {
                int x = i < pa.Length ? pa[i] : 0;
                int y = i < pb.Length ? pb[i] : 0;
                if (x != y) return x - y;
            }
            return 0;
        }

        static int[] ParseVersion(string s)
        {
            if (string.IsNullOrEmpty(s)) return new int[0];
            string[] parts = s.Split('.');
            int[] list = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                int v;
                list[i] = int.TryParse(parts[i].Trim(), out v) ? v : 0;
            }
            return list;
        }

        /// <summary>查找官方「黑鲨装备箱」安装路径（用于跳转升级）。找不到返回 null。</summary>
        public static string FindOfficialTool()
        {
            string[] candidates =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    @"BlackShark\BlackSharkEquipmentBox\BlackSharkEquipmentBox.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    @"BlackShark\BlackSharkEquipmentBox\BlackSharkEquipmentBox.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    @"Black Shark\BlackSharkEquipmentBox\BlackSharkEquipmentBox.exe"),
            };
            foreach (string p in candidates)
            {
                try { if (File.Exists(p)) return p; } catch { }
            }
            return null;
        }
    }
}
