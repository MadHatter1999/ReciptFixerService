using System;
using System.IO;
using System.Linq;
using System.Runtime;
using ReceiptGuardian.Printing;

namespace ReceiptGuardian.Core
{
    /// <summary>
    /// Removes what Receipt Guardian itself leaves behind: old job history, old logs, test output, stale test print
    /// jobs, temporary files and upgrade leftovers. Runs at service start and every few hours; never touches
    /// receipts that have not been printed.
    /// </summary>
    public static class Housekeeping
    {
        /// <summary>Document name of every test job Receipt Guardian spools, so leftovers can be recognised safely.</summary>
        public const string TestJobName = "Receipt Guardian spool test";

        public const int LogDays = 14, HistoryDays = 30, TestOutputDays = 7;

        public static void Run(Settings s)
        {
            int removed = 0;
            removed += Safe(() => PruneHistory(s.KeepJobHistory));
            removed += Safe(() => DeleteOld(Settings.LogDir, "guardian-*.log", LogDays));
            removed += Safe(() => DeleteOldDirs(Settings.DataDir, new[] { "selftest", "spooltest" }, TestOutputDays));
            removed += Safe(() => DeleteOld(Installer.InstallDir, "*.old", 0) + DeleteOld(Installer.InstallDir, "*.tmp", 0));
            removed += Safe(() => DeleteOld(Path.GetTempPath(), "ReceiptGuardian*", 1));
            removed += Safe(() => DeleteStaleTestJobs(s.SourcePrinter) + DeleteStaleTestJobs(s.DestinationPrinter));
            if (removed > 0) Log.Info($"Housekeeping: removed {removed} leftover item(s).");
            CompactMemory();
        }

        /// <summary>Returns the large spool buffers of the last job to Windows so a long-running service stays small.</summary>
        public static void CompactMemory()
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        /// <summary>Keeps the newest <paramref name="keep"/> jobs, drops anything older than 30 days and orphaned report files.</summary>
        public static int PruneHistory(int keep)
        {
            var dir = new DirectoryInfo(Settings.JobsDir);
            int n = 0;
            var spl = dir.GetFiles("*.spl").OrderByDescending(f => f.Name).ToList();
            foreach (var f in spl.Skip(Math.Max(1, keep)).Concat(spl.Take(Math.Max(1, keep)).Where(f => f.LastWriteTime < DateTime.Now.AddDays(-HistoryDays))))
            {
                n += Delete(f);
                var txt = new FileInfo(Path.ChangeExtension(f.FullName, ".txt"));
                if (txt.Exists) n += Delete(txt);
            }
            foreach (var txt in dir.GetFiles("*.txt"))
                if (!File.Exists(Path.ChangeExtension(txt.FullName, ".spl"))) n += Delete(txt);
            return n;
        }

        private static int DeleteOld(string dir, string pattern, int days)
        {
            if (!Directory.Exists(dir)) return 0;
            int n = 0;
            foreach (var f in new DirectoryInfo(dir).GetFiles(pattern).Where(f => f.LastWriteTime < DateTime.Now.AddDays(-days)))
                n += Delete(f);
            return n;
        }

        private static int DeleteOldDirs(string parent, string[] names, int days)
        {
            int n = 0;
            foreach (var name in names)
            {
                var d = new DirectoryInfo(Path.Combine(parent, name));
                if (!d.Exists || d.LastWriteTime >= DateTime.Now.AddDays(-days)) continue;
                try { d.Delete(true); n++; } catch { }
            }
            return n;
        }

        /// <summary>Test jobs are held paused and deleted by the test itself; if a test was interrupted they would sit in the queue.</summary>
        private static int DeleteStaleTestJobs(string printer)
        {
            if (string.IsNullOrWhiteSpace(printer) || !PrinterQueue.Exists(printer)) return 0;
            int n = 0;
            foreach (var j in PrinterQueue.Jobs(printer))
            {
                if (!string.Equals(j.Document, TestJobName, StringComparison.Ordinal)) continue;
                if ((DateTime.Now - j.Submitted).TotalMinutes < 10) continue; // a test may be running right now
                try { PrinterQueue.DeleteJob(printer, j.Id); n++; } catch { }
            }
            return n;
        }

        private static int Delete(FileInfo f)
        {
            try { f.Delete(); return 1; } catch { return 0; }
        }

        private static int Safe(Func<int> step)
        {
            try { return step(); }
            catch (Exception ex) { Log.Warn("Housekeeping step skipped: " + ex.Message); return 0; }
        }
    }
}
