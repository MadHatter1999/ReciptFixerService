using System;
using System.IO;
using System.Linq;

namespace ReceiptGuardian.Core
{
    /// <summary>Minimal daily-rolling text log in %ProgramData%\ReceiptGuardian\logs. Keeps 14 days.</summary>
    public static class Log
    {
        private static readonly object Gate = new object();
        public static bool EchoToConsole;

        public static void Info(string msg) => Write("INFO ", msg);
        public static void Warn(string msg) => Write("WARN ", msg);
        public static void Error(string msg, Exception ex = null) => Write("ERROR", ex == null ? msg : msg + " :: " + ex);

        private static void Write(string level, string msg)
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {msg}";
            if (EchoToConsole) Console.WriteLine(line);
            try
            {
                lock (Gate)
                {
                    var file = Path.Combine(Settings.LogDir, $"guardian-{DateTime.Now:yyyyMMdd}.log");
                    File.AppendAllText(file, line + Environment.NewLine); // old logs are removed by Housekeeping
                }
            }
            catch { /* logging must never break printing */ }
        }
    }
}
