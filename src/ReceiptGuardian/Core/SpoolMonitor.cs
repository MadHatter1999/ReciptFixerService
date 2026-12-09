using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using ReceiptGuardian.Printing;
using ReceiptGuardian.Render;

namespace ReceiptGuardian.Core
{
    /// <summary>
    /// The background engine: keeps the source queue paused, drains completed jobs in order, corrects them and prints
    /// them on the destination. A job is only removed from the source queue after it was printed (or forwarded unchanged).
    /// </summary>
    public sealed class SpoolMonitor
    {
        private Thread _thread;
        private volatile bool _stop;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private Settings _s = Settings.Load();
        private DateTime _settingsStamp;
        private DestProfile _dest;
        private DateTime _destStamp;
        private string _destLogged;
        private DateTime _lastPauseCheck = DateTime.MinValue;
        private readonly Dictionary<uint, int> _failures = new Dictionary<uint, int>();
        private readonly HashSet<uint> _abandoned = new HashSet<uint>();

        public void Start()
        {
            _stop = false;
            _thread = new Thread(Loop) { IsBackground = true, Name = "ReceiptGuardian.SpoolMonitor" };
            _thread.Start();
        }

        public void Stop()
        {
            _stop = true;
            _wake.Set();
            _thread?.Join(15000);
            if (_s.ResumeSourceOnStop && PrinterQueue.Exists(_s.SourcePrinter))
            {
                try
                {
                    PrinterQueue.Resume(_s.SourcePrinter);
                    Log.Info($"Source queue '{_s.SourcePrinter}' resumed - receipts will print uncorrected while Receipt Guardian is stopped.");
                }
                catch (Exception ex) { Log.Warn("Could not resume source queue: " + ex.Message); }
            }
        }

        private void Loop()
        {
            Log.Info($"Receipt Guardian {typeof(SpoolMonitor).Assembly.GetName().Version} started.");
            ReloadSettings(force: true);
            var lastHousekeeping = DateTime.MinValue;
            while (!_stop)
            {
                try
                {
                    ReloadSettings(force: false);
                    if ((DateTime.Now - lastHousekeeping).TotalHours >= 6)
                    {
                        lastHousekeeping = DateTime.Now;
                        Housekeeping.Run(_s);
                        ForgetFinishedJobs();
                    }
                    if (Ready()) Drain();
                }
                catch (Exception ex) { Log.Error("Monitor loop error", ex); _wake.WaitOne(3000); }
                _wake.WaitOne(250);
            }
            Log.Info("Receipt Guardian stopped.");
        }

        private void ReloadSettings(bool force)
        {
            var stamp = File.Exists(Settings.SettingsPath) ? File.GetLastWriteTimeUtc(Settings.SettingsPath) : DateTime.MinValue;
            if (!force && stamp == _settingsStamp) return;
            var old = _s;
            _s = Settings.Load();
            _settingsStamp = stamp;
            _dest = null;
            _lastPauseCheck = DateTime.MinValue;
            Log.Info($"Settings loaded: source='{_s.SourcePrinter}', destination='{_s.DestinationPrinter}', mode={_s.OutputMode}, " +
                     $"margins L{_s.MarginLeftMm}/R{_s.MarginRightMm}/T{_s.MarginTopMm}/B{_s.MarginBottomMm} mm, max gap {_s.MaxGapMm} mm, enabled={_s.Enabled}.");
            if (!force && old != null && !string.Equals(old.SourcePrinter, _s.SourcePrinter, StringComparison.OrdinalIgnoreCase)
                && old.ResumeSourceOnStop && PrinterQueue.Exists(old.SourcePrinter))
            {
                try { PrinterQueue.Resume(old.SourcePrinter); } catch { }
            }
        }

        private bool Ready()
        {
            if (string.IsNullOrWhiteSpace(_s.SourcePrinter) || string.IsNullOrWhiteSpace(_s.DestinationPrinter)) return false;
            if (string.Equals(_s.SourcePrinter, _s.DestinationPrinter, StringComparison.OrdinalIgnoreCase))
            {
                if ((DateTime.Now - _lastPauseCheck).TotalMinutes > 10)
                {
                    Log.Error("Source and destination printer are the same - nothing is intercepted.");
                    _lastPauseCheck = DateTime.Now;
                }
                return false;
            }
            if ((DateTime.Now - _lastPauseCheck).TotalSeconds > 30)
            {
                _lastPauseCheck = DateTime.Now;
                if (!PrinterQueue.Exists(_s.SourcePrinter)) { Log.Warn($"Source printer '{_s.SourcePrinter}' does not exist."); return false; }
                if (!PrinterQueue.Exists(_s.DestinationPrinter)) { Log.Warn($"Destination printer '{_s.DestinationPrinter}' does not exist."); return false; }
                var info = PrinterQueue.GetInfo(_s.SourcePrinter);
                if (!info.Paused)
                {
                    PrinterQueue.Pause(_s.SourcePrinter);
                    Log.Info($"Source queue '{_s.SourcePrinter}' paused for interception (datatype {info.Datatype}{(info.RawOnly ? ", RAW only" : "")}).");
                }
            }
            if (_dest == null || (DateTime.Now - _destStamp).TotalMinutes > 10)
            {
                _dest = JobProcessor.ResolveDest(_s, out var note);
                _destStamp = DateTime.Now;
                if (note != null) Log.Warn(note);
                string line = $"Destination '{_s.DestinationPrinter}': {_dest}.";
                if (line != _destLogged) Log.Info(line); // only log when the detected profile changes
                _destLogged = line;
            }
            return true;
        }

        private void Drain()
        {
            bool handled = false;
            foreach (var job in PrinterQueue.Jobs(_s.SourcePrinter))
            {
                if (_stop) return;
                // Individually paused jobs were held on purpose (by a user or --spooltest) - leave them alone.
                if (!job.Complete || (job.Status & Native.Winspool.JOB_STATUS_PAUSED) != 0 || _abandoned.Contains(job.Id)) continue;
                Handle(job);
                handled = true;
            }
            if (handled) Housekeeping.CompactMemory(); // release the spool buffers once the queue is empty
        }

        /// <summary>Drops failure bookkeeping for jobs that are no longer in the queue.</summary>
        private void ForgetFinishedJobs()
        {
            if (_failures.Count == 0 && _abandoned.Count == 0) return;
            if (!PrinterQueue.Exists(_s.SourcePrinter)) return;
            var live = new HashSet<uint>(PrinterQueue.Jobs(_s.SourcePrinter).Select(j => j.Id));
            foreach (var id in _failures.Keys.Where(id => !live.Contains(id)).ToList()) _failures.Remove(id);
            _abandoned.RemoveWhere(id => !live.Contains(id));
        }

        private void Handle(SpoolJob job)
        {
            var sw = Stopwatch.StartNew();
            byte[] data;
            try { data = PrinterQueue.ReadJob(_s.SourcePrinter, job.Id); }
            catch (Exception ex) { Fail(job, "read", ex); return; }

            string report;
            try
            {
                var r = JobProcessor.Analyze(data, job.Datatype, job.Document, _s, _dest);
                var how = JobProcessor.Output(r, _s, _s.DestinationPrinter);
                report = r.Report();
                Log.Info($"Job {job.Id} '{job.Document}' ({r.FormatName}, {data.Length:N0} bytes): {(r.Changed ? "corrected" : "unchanged")}, {how}, {sw.ElapsedMilliseconds} ms." +
                         (r.Changes.Count > 0 ? " Changes: " + string.Join("; ", r.Changes) + "." : ""));
                foreach (var u in r.Upstream) Log.Warn($"Job {job.Id}: UPSTREAM: {u}");
                foreach (var f in r.Findings) if (f.StartsWith("WARNING")) Log.Warn($"Job {job.Id}: {f}");
            }
            catch (Exception ex)
            {
                Log.Error($"Job {job.Id} '{job.Document}': correction failed, printing the original instead", ex);
                try
                {
                    var how = JobProcessor.Fallback(data, job.Datatype, job.Document, _s, _s.DestinationPrinter);
                    report = "Correction failed: " + ex.Message + "\r\n" + how;
                    Log.Info($"Job {job.Id}: {how}.");
                }
                catch (Exception ex2) { Fail(job, "print", ex2); return; }
            }

            JobHistory.Save(job.Id, data, job.Datatype, job.Document, report, _s.KeepJobHistory);
            try { PrinterQueue.DeleteJob(_s.SourcePrinter, job.Id); }
            catch (Exception ex)
            {
                Log.Error($"Job {job.Id} was printed but could not be removed from '{_s.SourcePrinter}'", ex);
                _abandoned.Add(job.Id); // never print it twice
            }
        }

        private void Fail(SpoolJob job, string stage, Exception ex)
        {
            _failures.TryGetValue(job.Id, out int n);
            _failures[job.Id] = ++n;
            Log.Error($"Job {job.Id} '{job.Document}': {stage} failed (attempt {n})", ex);
            if (n >= 3)
            {
                _abandoned.Add(job.Id);
                Log.Error($"Job {job.Id} left in '{_s.SourcePrinter}' after 3 attempts. Resume that queue in Windows to print it uncorrected.");
            }
            else _wake.WaitOne(2000);
        }
    }
}
