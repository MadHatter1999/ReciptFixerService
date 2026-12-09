using System;
using System.IO;
using System.Linq;

namespace ReceiptGuardian.Core
{
    /// <summary>What the last MSI install did, in plain lines; shown by the installer's finish page ("--msi-summary").</summary>
    public static class SetupReport
    {
        public static string FilePath => Path.Combine(Settings.DataDir, "setup-report.txt");

        public static void Reset()
        {
            try { Directory.CreateDirectory(Settings.DataDir); File.WriteAllText(FilePath, ""); } catch { }
        }

        public static void Ok(string line) { Log.Info(line); Append("OK    " + line); }
        public static void Problem(string line) { Log.Warn(line); Append("CHECK " + line); }

        private static void Append(string line)
        {
            try { File.AppendAllText(FilePath, line.Replace("\r", "").Replace("\n", Environment.NewLine + "      ") + Environment.NewLine); } catch { }
        }

        public static string Read()
        {
            try { return File.Exists(FilePath) ? File.ReadAllText(FilePath).Trim() : ""; } catch { return ""; }
        }

        public static bool HasProblems => Read().Split('\n').Any(l => l.StartsWith("CHECK"));
    }
}
