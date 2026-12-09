using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;
using ReceiptGuardian.Printing;

namespace ReceiptGuardian.Core
{
    public static class Installer
    {
        public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ReceiptGuardian");
        public static string InstalledExe => Path.Combine(InstallDir, "ReceiptGuardian.exe");

        public static bool IsAdmin() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

        /// <summary>Runs this exe elevated with the given arguments and waits. Returns the exit code (or -1 if the user declined).</summary>
        public static int RunElevated(string args)
        {
            try
            {
                var p = Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, args)
                {
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                p.WaitForExit();
                return p.ExitCode;
            }
            catch (System.ComponentModel.Win32Exception) { return -1; }
        }

        public static ServiceControllerStatus? ServiceStatus()
        {
            try
            {
                using (var sc = ServiceController.GetServices().FirstOrDefault(s => s.ServiceName == GuardianService.Name))
                    return sc?.Status;
            }
            catch { return null; }
        }

        /// <summary>Copies the exe to Program Files, registers the auto-start service with restart-on-failure, and starts it.</summary>
        public static void Install()
        {
            Directory.CreateDirectory(InstallDir);
            var self = Process.GetCurrentProcess().MainModule.FileName;
            if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
            {
                if (ServiceStatus() == ServiceControllerStatus.Running) Sc($"stop {GuardianService.Name}", ignoreErrors: true, waitStopped: true);
                CloseOtherInstances(); // tray icons / settings windows lock the exe
                File.Copy(self, InstalledExe, overwrite: true);
            }

            // Let the (unelevated) settings window write settings; the service reads them.
            var data = Settings.DataDir;
            Run("icacls.exe", $"\"{data}\" /grant *S-1-5-32-545:(OI)(CI)M /T /Q", ignoreErrors: true);
            if (!File.Exists(Settings.SettingsPath)) new Settings().Save();

            if (ServiceStatus() == null)
                Sc($"create {GuardianService.Name} binPath= \"\\\"{InstalledExe}\\\" --service\" start= auto DisplayName= \"Receipt Guardian\"");
            else
                Sc($"config {GuardianService.Name} binPath= \"\\\"{InstalledExe}\\\" --service\" start= auto");
            Sc($"description {GuardianService.Name} \"Corrects receipt print jobs (width, margins, paper feed) between the POS and the receipt printer.\"", ignoreErrors: true);
            Sc($"failure {GuardianService.Name} reset= 86400 actions= restart/5000/restart/5000/restart/30000", ignoreErrors: true);
            CreateShortcut(StartMenuShortcut, "", "Receipt Guardian settings and preview");
            CreateShortcut(TrayShortcut, "--tray", "Receipt Guardian tray icon");
            // Tray icon for every user at logon (the service itself starts at boot, before anyone logs on).
            using (var run = Registry.LocalMachine.CreateSubKey(RunKey))
                run.SetValue(RunValue, $"\"{InstalledExe}\" --tray");
            Sc($"start {GuardianService.Name}", ignoreErrors: true);
            StartTrayForCurrentUser();
            Log.Info("Service installed and started; tray icon registered to start at logon.");
        }

        public static void Uninstall()
        {
            var s = Settings.Load();
            Sc($"stop {GuardianService.Name}", ignoreErrors: true, waitStopped: true);
            Sc($"delete {GuardianService.Name}", ignoreErrors: true);
            if (PrinterQueue.Exists(s.SourcePrinter)) { try { PrinterQueue.Resume(s.SourcePrinter); } catch { } }
            try { using (var run = Registry.LocalMachine.OpenSubKey(RunKey, writable: true)) run?.DeleteValue(RunValue, throwOnMissingValue: false); } catch { }
            CloseOtherInstances();
            foreach (var lnk in new[] { StartMenuShortcut, TrayShortcut }) { try { if (File.Exists(lnk)) File.Delete(lnk); } catch { } }
            // Remove what Receipt Guardian generated; settings.xml and the logs stay for a reinstall / support.
            foreach (var d in new[] { Settings.JobsDir, Path.Combine(Settings.DataDir, "selftest"), Path.Combine(Settings.DataDir, "spooltest") })
                try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
            // The program folder may contain the exe that is running this command - remove it once this process has exited.
            if (Directory.Exists(InstallDir))
                Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 4 127.0.0.1 >nul & rmdir /s /q \"{InstallDir}\"")
                { UseShellExecute = false, CreateNoWindow = true });
            Log.Info("Service, tray icon and program files removed (settings and logs kept in " + Settings.DataDir + ").");
        }

        private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", RunValue = "ReceiptGuardianTray";
        private static string StartMenuShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Receipt Guardian.lnk");
        private static string TrayShortcut => Path.Combine(InstallDir, "Receipt Guardian Tray.lnk");

        /// <summary>Closes tray icons and settings windows (all sessions) so the exe can be replaced or removed.</summary>
        private static void CloseOtherInstances()
        {
            int me = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcessesByName("ReceiptGuardian"))
            {
                try
                {
                    if (p.Id == me) continue;
                    if (!string.Equals(p.MainModule.FileName, InstalledExe, StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill();
                    p.WaitForExit(5000);
                }
                catch { }
                finally { p.Dispose(); }
            }
        }

        /// <summary>
        /// Starts the tray icon now for the logged-on user. Launched through Explorer so it runs with the user's normal
        /// (non-elevated) rights rather than the installer's admin token. Without a desktop (e.g. remote install) it simply
        /// appears at the next logon.
        /// </summary>
        private static void StartTrayForCurrentUser()
        {
            try
            {
                if (!Environment.UserInteractive || Process.GetProcessesByName("explorer").Length == 0) return;
                Process.Start("explorer.exe", "\"" + TrayShortcut + "\"");
            }
            catch (Exception ex) { Log.Warn("Tray icon not started now (it will start at next logon): " + ex.Message); }
        }

        // ------------------------------------------------------------------ MSI custom actions
        // The MSI installs the files, the service, the font, the shortcut and the logon entry natively; these steps do the
        // parts Windows Installer cannot (printer queue, data-folder rights, receipt form), and clean up on removal.

        /// <summary>Before files are copied: removes a service installed by the older zip/Install.cmd method and closes tray icons.</summary>
        public static void MsiPrepare()
        {
            SetupReport.Reset();
            if (ServiceStatus() != null)
            {
                Log.Info("Removing the service registered by a previous non-MSI install.");
                Sc($"stop {GuardianService.Name}", ignoreErrors: true, waitStopped: true);
                Sc($"delete {GuardianService.Name}", ignoreErrors: true);
            }
            try { using (var run = Registry.LocalMachine.OpenSubKey(RunKey, writable: true)) run?.DeleteValue(RunValue, false); } catch { }
            CloseOtherInstances();
            foreach (var lnk in new[] { StartMenuShortcut, TrayShortcut }) { try { if (File.Exists(lnk)) File.Delete(lnk); } catch { } }
        }

        /// <summary>After the service started: data-folder rights, interception queue, optional share, receipt-form fix.</summary>
        public static int MsiConfigure(string destination, string queue, bool fixForm, bool share)
        {
            Run("icacls.exe", $"\"{Settings.DataDir}\" /grant *S-1-5-32-545:(OI)(CI)M /T /Q", ignoreErrors: true);
            var s = Settings.Load();
            if (!File.Exists(Settings.SettingsPath)) s.Save();

            if (string.IsNullOrWhiteSpace(destination) || !PrinterQueue.Exists(destination))
            {
                SetupReport.Problem($"Receipt printer '{destination}' not found on this PC - printer '{queue}' not created.\n" +
                                    "Open Receipt Guardian from the tray, choose the printer and click 'Create / repair interception printer'.");
            }
            else
            {
                var msg = PrinterQueue.CreateOrRepairInterceptQueue(queue, destination);
                s.SourcePrinter = queue;
                s.DestinationPrinter = destination;
                s.Save();
                File.WriteAllText(Path.Combine(Settings.DataDir, "last-setup.txt"), msg);
                SetupReport.Ok($"Printer '{queue}' ready: receipts are corrected and printed on '{destination}'.");
                Log.Info(msg);
                if (share)
                {
                    try
                    {
                        // RenderingMode SSR = "Render print jobs on client computers" unticked: other PCs send EMF, not finished ESC/POS.
                        RunPowerShell(false, $"Set-Printer -Name '{queue.Replace("'", "''")}' -Shared $true -ShareName '{queue.Replace("'", "''")}' -RenderingMode SSR");
                        SetupReport.Ok($"Shared on the network as {CounterPointDb.DefaultPrinterName(queue)} (rendered on this PC).");
                    }
                    catch (Exception ex) { SetupReport.Problem("Sharing the printer failed: " + ex.Message); }
                }
            }

            if (fixForm)
            {
                var ps1 = Path.Combine(InstallDir, "FixReceiptForm.ps1");
                if (!File.Exists(ps1)) SetupReport.Problem("FixReceiptForm.ps1 missing - receipt form not checked.");
                else if (!CrystalRegistered())
                    SetupReport.Ok("CounterPoint is not installed on this PC - receipt form not checked here.");
                else
                {
                    try
                    {
                        var output = RunPowerShell(true, $"& '{ps1.Replace("'", "''")}'");
                        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
                        foreach (var line in lines) Log.Info("Receipt form: " + line);
                        int saved = lines.Count(l => l.StartsWith("saved")), forms = lines.Count(l => l.StartsWith("---"));
                        SetupReport.Ok(saved > 0 ? $"Receipt form Receipt1TM-T88.rpt fixed in {saved} of {forms} copies (originals kept as .before-receipt-guardian)."
                                                 : $"Receipt form Receipt1TM-T88.rpt: nothing to fix ({forms} copies checked).");
                    }
                    catch (Exception ex) { SetupReport.Problem("Receipt form not fixed (was CounterPoint open?): " + ex.Message + "\nRun FixReceiptForm.cmd later."); }
                }
            }
            return 0; // never fail the installation for these; problems are in the report, the log and the tray
        }

        /// <summary>On uninstall/upgrade, before files are removed: close tray icons and release the queue. A real uninstall also removes job history.</summary>
        public static void MsiRemove(bool upgrading)
        {
            CloseOtherInstances();
            var s = Settings.Load();
            if (PrinterQueue.Exists(s.SourcePrinter)) { try { PrinterQueue.Resume(s.SourcePrinter); } catch { } }
            if (upgrading) return;
            foreach (var d in new[] { Settings.JobsDir, Path.Combine(Settings.DataDir, "selftest"), Path.Combine(Settings.DataDir, "spooltest") })
                try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
            Log.Info($"Uninstalled. '{s.SourcePrinter}' resumed (prints uncorrected); settings and logs kept in {Settings.DataDir}.");
        }

        /// <summary>CounterPoint's Crystal Reports runtime is 32-bit COM - look in the 32-bit registry view.</summary>
        private static bool CrystalRegistered()
        {
            using (var hkcr = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry32))
            using (var k = hkcr.OpenSubKey("CrystalRuntime.Application"))
                return k != null;
        }

        /// <summary>Runs a PowerShell command (32-bit when asked, for the 32-bit Crystal runtime) and returns its output; throws on failure.</summary>
        private static string RunPowerShell(bool x86, string command)
        {
            var exe = x86 ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"SysWOW64\WindowsPowerShell\v1.0\powershell.exe")
                          : "powershell.exe";
            var psi = new ProcessStartInfo(exe, $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{command.Replace("\"", "\\\"")}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd(), err = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(180000)) { try { p.Kill(); } catch { } throw new System.TimeoutException("PowerShell did not finish."); }
                if (p.ExitCode != 0 || err.Trim().Length > 0) throw new InvalidOperationException((err + " " + output).Trim());
                return output;
            }
        }

        public static void StartService() => Sc($"start {GuardianService.Name}");
        public static void StopService() => Sc($"stop {GuardianService.Name}", waitStopped: true);

        private static void CreateShortcut(string lnk, string args, string description)
        {
            try
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                dynamic shell = Activator.CreateInstance(shellType);
                dynamic sc = shell.CreateShortcut(lnk);
                sc.TargetPath = InstalledExe;
                sc.Arguments = args;
                sc.WorkingDirectory = InstallDir;
                sc.IconLocation = InstalledExe + ",0";
                sc.Description = description;
                sc.Save();
            }
            catch (Exception ex) { Log.Warn($"Shortcut '{lnk}' not created: {ex.Message}"); }
        }

        private static void Sc(string args, bool ignoreErrors = false, bool waitStopped = false)
        {
            Run("sc.exe", args, ignoreErrors);
            if (waitStopped)
            {
                for (int i = 0; i < 40 && ServiceStatus() is ServiceControllerStatus st && st != ServiceControllerStatus.Stopped; i++)
                    System.Threading.Thread.Sleep(250);
            }
        }

        private static void Run(string exe, string args, bool ignoreErrors = false)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0 && !ignoreErrors) throw new InvalidOperationException($"{exe} {args} failed ({p.ExitCode}): {output.Trim()}");
            }
        }
    }
}
