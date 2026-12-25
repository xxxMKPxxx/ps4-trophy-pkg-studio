using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PkgStudio
{
    /// <summary>
    /// 简单本地配置（%LOCALAPPDATA%\PkgStudio\settings.ini）：
    /// 记住上次输入的 PS4 IP、FTP 端口（默认 2121）和生成 PKG 的模式。
    /// 用纯 INI 文本，避免额外依赖 System.Configuration。
    /// </summary>
    internal static class AppSettings
    {
        private static string FilePath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PkgStudio", "settings.ini");
            }
        }

        public static string LastIp = "";
        public static string FtpPort = "2121";
        public static bool FastMode = false;
        public static bool BackupBeforeWrite = false;

        public static void Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return;
                foreach (string raw in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    string line = (raw ?? "").Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    if (key == "LastIp") LastIp = val;
                    else if (key == "FtpPort") FtpPort = val;
                    else if (key == "FastMode") FastMode = val == "1";
                    else if (key == "BackupBeforeWrite") BackupBeforeWrite = val == "1";
                }
            }
            catch { }
            if (string.IsNullOrWhiteSpace(FtpPort)) FtpPort = "2121";
        }

        public static void Save()
        {
            try
            {
                string path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                List<string> lines = new List<string>();
                lines.Add("LastIp=" + LastIp);
                lines.Add("FtpPort=" + FtpPort);
                lines.Add("FastMode=" + (FastMode ? "1" : "0"));
                lines.Add("BackupBeforeWrite=" + (BackupBeforeWrite ? "1" : "0"));
                File.WriteAllLines(path, lines.ToArray(), new UTF8Encoding(false));
            }
            catch { }
        }

        public static int ParsePort(string raw, int fallback)
        {
            int p;
            if (int.TryParse((raw ?? "").Trim(), out p) && p >= 1 && p <= 65535)
                return p;
            return fallback;
        }
    }
}
