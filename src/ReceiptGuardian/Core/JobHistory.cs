using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ReceiptGuardian.Core
{
    /// <summary>Keeps the last N intercepted jobs (original spool data + report) for preview and troubleshooting.</summary>
    public static class JobHistory
    {
        public class Entry
        {
            public string DataPath, Document, Datatype, Summary;
            public DateTime When;
            public override string ToString() => $"{When:MM-dd HH:mm:ss}  {Document}  [{Summary}]";
        }

        public static void Save(uint jobId, byte[] data, string datatype, string document, string report, int keep)
        {
            try
            {
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
                var basePath = Path.Combine(Settings.JobsDir, $"{stamp}_{jobId}");
                File.WriteAllBytes(basePath + ".spl", data);
                File.WriteAllText(basePath + ".txt", $"Document: {document}\r\nDatatype: {datatype}\r\nJob: {jobId}\r\n\r\n{report}");
                Housekeeping.PruneHistory(keep);
            }
            catch (Exception ex) { Log.Warn("Could not save job history: " + ex.Message); }
        }

        public static List<Entry> List()
        {
            var result = new List<Entry>();
            try
            {
                foreach (var f in new DirectoryInfo(Settings.JobsDir).GetFiles("*.spl").OrderByDescending(f => f.Name))
                {
                    var e = new Entry { DataPath = f.FullName, When = f.LastWriteTime, Document = "", Datatype = "", Summary = "" };
                    var txt = Path.ChangeExtension(f.FullName, ".txt");
                    if (File.Exists(txt))
                    {
                        foreach (var line in File.ReadAllLines(txt))
                        {
                            if (line.StartsWith("Document: ")) e.Document = line.Substring(10);
                            else if (line.StartsWith("Datatype: ")) e.Datatype = line.Substring(10);
                            else if (line.StartsWith("Result: ")) e.Summary = line.Substring(8);
                        }
                    }
                    result.Add(e);
                }
            }
            catch { }
            return result;
        }
    }
}
