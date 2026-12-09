using System;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Windows.Forms;
using ReceiptGuardian.Core;
using ReceiptGuardian.Native;
using ReceiptGuardian.Printing;

namespace ReceiptGuardian
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            try
            {
                switch (cmd)
                {
                    case "--service":
                        ServiceBase.Run(new GuardianService());
                        return 0;

                    case "--tray":
                        return UI.TrayApp.Run();

                    // Called by the MSI (see installer\ReceiptGuardian.wxs).
                    case "--msi-prepare":
                        Installer.MsiPrepare();
                        return 0;
                    case "--msi-configure":
                        // --msi-configure "<receipt printer>" "<queue name>" <fix form 0|1> <share 0|1>
                        return Installer.MsiConfigure(args.Length > 1 ? args[1] : "", args.Length > 2 && args[2].Length > 0 ? args[2] : "Receipt Guardian",
                                                      args.Length > 3 && args[3] == "1", args.Length > 4 && args[4] == "1");
                    case "--msi-sqltest":
                    case "--msi-database":
                        {
                            // --msi-sqltest|--msi-database "<server>" "<db>" <sql|windows> "<user>" "<cp printer>" "<queue>" "<receipt printer>" --pw <password>
                            // The password is taken verbatim from the raw command line after " --pw " so quotes and spaces survive.
                            var (t, newName, queue, dest) = DbArgs(args);
                            if (cmd == "--msi-sqltest")
                            {
                                string text; var icon = MessageBoxIcon.Information;
                                try { text = CounterPointDb.Test(t, newName, queue, dest); }
                                catch (Exception ex) { text = $"Could not use {t.Describe}:\n\n{ex.Message}"; icon = MessageBoxIcon.Warning; }
                                TopMostMessage(text, "Receipt Guardian - CounterPoint database", icon);
                                return 0;
                            }
                            try { SetupReport.Ok(CounterPointDb.Apply(t, newName, queue, dest)); }
                            catch (Exception ex)
                            {
                                SetupReport.Problem($"CounterPoint database NOT updated ({t.Describe}): {ex.Message}\n" +
                                                    "Re-run the installer, or run site\\ServerSetup.cmd on the server.");
                            }
                            return 0; // never fail the installation for this
                        }
                    case "--counterpoint-db":
                        {
                            // --counterpoint-db test|apply "<server>" "<db>" <sql|windows> "<user>" "<cp printer>" "<queue>" "<receipt printer>" [--pw <password>]
                            Console(false);
                            var (t, newName, queue, dest) = DbArgs(args);
                            System.Console.WriteLine(args[1].Equals("apply", StringComparison.OrdinalIgnoreCase)
                                ? CounterPointDb.Apply(t, newName, queue, dest) : CounterPointDb.Test(t, newName, queue, dest));
                            return 0;
                        }
                    case "--msi-summary":
                        {
                            var report = SetupReport.Read();
                            if (report.Length == 0) return 0;
                            TopMostMessage(report + $"\n\nDetails: {Settings.LogDir}", "Receipt Guardian - setup results",
                                           SetupReport.HasProblems ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                            return 0;
                        }

                    case "--msi-remove":
                        // --msi-remove "[UPGRADINGPRODUCTCODE]" : empty for a real uninstall
                        Installer.MsiRemove(upgrading: args.Length > 1 && args[1].Trim().Length > 0);
                        return 0;

                    case "--install":
                        Installer.Install();
                        return 0;

                    case "--uninstall":
                        Installer.Uninstall();
                        return 0;

                    case "--start-service":
                        Installer.StartService();
                        return 0;

                    case "--stop-service":
                        Installer.StopService();
                        return 0;

                    case "--create-queue":
                        {
                            // --create-queue "<destination printer>" ["<queue name>"]
                            var s = Settings.Load();
                            var dest = args.Length > 1 ? args[1] : s.DestinationPrinter;
                            var name = args.Length > 2 ? args[2] : (string.IsNullOrWhiteSpace(s.SourcePrinter) ? "Receipt Guardian" : s.SourcePrinter);
                            var msg = PrinterQueue.CreateOrRepairInterceptQueue(name, dest);
                            Log.Info(msg);
                            s.SourcePrinter = name;
                            s.DestinationPrinter = dest;
                            s.Save();
                            File.WriteAllText(Path.Combine(Settings.DataDir, "last-setup.txt"), msg);
                            return 0;
                        }

                    case "--console":
                        {
                            Console(true);
                            Log.EchoToConsole = true;
                            var m = new SpoolMonitor();
                            m.Start();
                            System.Console.WriteLine("Receipt Guardian running in console. Press Enter to stop.");
                            System.Console.ReadLine();
                            m.Stop();
                            return 0;
                        }

                    case "--selftest":
                        {
                            Console(false);
                            var dir = args.Length > 1 ? args[1] : Path.Combine(Settings.DataDir, "selftest");
                            return SelfTest.Run(dir);
                        }

                    case "--spooltest":
                        {
                            // --spooltest "<printer>" [dir] : verify interception on a queue without printing paper.
                            Console(false);
                            var printer = args.Length > 1 ? args[1] : Settings.Load().SourcePrinter;
                            var dir = args.Length > 2 ? args[2] : Path.Combine(Settings.DataDir, "spooltest");
                            return SelfTest.SpoolTest(printer, dir);
                        }

                    case "--process":
                        {
                            // --process <spool file> [<output dir>] : analyse a captured job offline, write previews and report.
                            Console(false);
                            var file = args[1];
                            var dir = args.Length > 2 ? args[2] : Path.GetDirectoryName(Path.GetFullPath(file));
                            return SelfTest.ProcessFile(file, dir);
                        }

                    case "--uishot":
                        {
                            // Renders the settings window offscreen to a PNG (documentation / verification).
                            Application.EnableVisualStyles();
                            using (var f = new UI.MainForm { StartPosition = FormStartPosition.Manual, Location = new System.Drawing.Point(-5000, -5000), ShowInTaskbar = false })
                            {
                                f.Show();
                                for (int i = 0; i < 20; i++) { Application.DoEvents(); System.Threading.Thread.Sleep(50); }
                                using (var bmp = new System.Drawing.Bitmap(f.Width, f.Height))
                                {
                                    f.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, f.Width, f.Height));
                                    bmp.Save(args.Length > 1 ? args[1] : "ui.png", System.Drawing.Imaging.ImageFormat.Png);
                                }
                                f.Close();
                            }
                            return 0;
                        }

                    case "--help":
                    case "/?":
                        Console(false);
                        System.Console.WriteLine("ReceiptGuardian.exe                      settings and preview window\n" +
                                                 "  --tray                                 notification-area icon (started at logon by --install)\n" +
                                                 "  --install | --uninstall                install/remove the service, tray icon and shortcuts (admin)\n" +
                                                 "  --create-queue \"<printer>\" [\"<name>\"] create the interception queue for <printer> (admin)\n" +
                                                 "  --start-service | --stop-service\n" +
                                                 "  --console                              run the engine in a console window\n" +
                                                 "  --selftest [dir]                       run the built-in correction tests\n" +
                                                 "  --spooltest \"<printer>\" [dir]          hold a test job in <printer>, read it back, analyse, delete (no paper)\n" +
                                                 "  --process <file> [dir]                 analyse a captured job (.spl/.emf/.bin)\n" +
                                                 "  --counterpoint-db test|apply \"<sql server>\" \"<database>\" sql|windows \"<login>\" \"<printer name for CounterPoint>\"\n" +
                                                 "                    \"<queue>\" \"<receipt printer>\" [--pw <password>]\n" +
                                                 "                                         point CounterPoint's receipt/pay-in/out forms at the queue\n" +
                                                 "                                         (printer name blank = \\\\<this PC's IP>\\<queue>)");
                        return 0;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new UI.MainForm());
                return 0;
            }
            catch (Exception ex)
            {
                Log.Error($"Command '{cmd}' failed", ex);
                if (cmd.StartsWith("--")) { System.Console.Error.WriteLine(ex.Message); return 1; }
                MessageBox.Show(ex.Message, "Receipt Guardian", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        /// <summary>Parses the database arguments shared by --msi-sqltest, --msi-database (args from 1) and --counterpoint-db (args from 2).</summary>
        private static (CounterPointDb.Target, string newName, string queue, string dest) DbArgs(string[] args)
        {
            int i = args[0].Equals("--counterpoint-db", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            string A(int n) => args.Length > i + n && args[i + n] != "--pw" ? args[i + n].Trim() : "";
            // Launchers (msiexec, Start-Process) may append a space to the command line, so trailing whitespace is dropped;
            // the MSI passes --pw "<password>" and only that outer pair of quotes is removed, so a password with its own
            // quotes or a trailing space still arrives exactly.
            var raw = Environment.CommandLine;
            int pw = raw.IndexOf(" --pw ", StringComparison.Ordinal);
            var password = pw >= 0 ? raw.Substring(pw + 6).TrimEnd() : "";
            if (password.Length >= 2 && password[0] == '"' && password[password.Length - 1] == '"') password = password.Substring(1, password.Length - 2);
            var t = new CounterPointDb.Target
            {
                Server = A(0), Database = A(1), WindowsAuth = A(2).Equals("windows", StringComparison.OrdinalIgnoreCase),
                User = A(3), Password = password
            };
            var queue = A(5).Length > 0 ? A(5) : "Receipt Guardian";
            var newName = A(4).Length > 0 ? A(4) : CounterPointDb.DefaultPrinterName(queue);
            return (t, newName, queue, A(6));
        }

        private static void TopMostMessage(string text, string title, MessageBoxIcon icon)
        {
            Application.EnableVisualStyles();
            using (var owner = new Form { TopMost = true, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterScreen, Opacity = 0, Size = new System.Drawing.Size(1, 1) })
            {
                owner.Show();
                owner.Activate();
                MessageBox.Show(owner, text, title, MessageBoxButtons.OK, icon);
            }
        }

        private static void Console(bool alloc)
        {
            if (!Kernel.AttachConsole(-1) && alloc) Kernel.AllocConsole();
            try
            {
                var stdout = new StreamWriter(System.Console.OpenStandardOutput()) { AutoFlush = true };
                System.Console.SetOut(stdout);
            }
            catch { }
        }
    }
}
