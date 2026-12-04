// Simple text log for diagnostics: %APPDATA%\agentsii\LiveAlerts\log.txt
// Never contains cookies (ttwid) or secrets; only connection states, close codes and errors.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AgentsiiLiveAlerts
{
    static class AppLog
    {
        static readonly object sync = new object();
        const long MaxBytes = 1024 * 1024;
        static readonly List<string> recent = new List<string>();

        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "agentsii", "LiveAlerts"); }
        }
        public static string FilePath { get { return Path.Combine(Dir, "log.txt"); } }

        public static void Write(string message)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + (message ?? "");
            lock (sync)
            {
                recent.Add(line);
                if (recent.Count > 400) recent.RemoveRange(0, recent.Count - 400);
                try
                {
                    Directory.CreateDirectory(Dir);
                    var fi = new FileInfo(FilePath);
                    if (fi.Exists && fi.Length > MaxBytes)
                    {
                        string old = FilePath + ".old";
                        try { if (File.Exists(old)) File.Delete(old); File.Move(FilePath, old); } catch { }
                    }
                    File.AppendAllText(FilePath, line + Environment.NewLine, new UTF8Encoding(false));
                }
                catch { }
            }
        }

        public static string RecentText()
        {
            lock (sync) return string.Join(Environment.NewLine, recent.ToArray());
        }
    }
}
