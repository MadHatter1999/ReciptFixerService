using System.ServiceProcess;

namespace ReceiptGuardian.Core
{
    public class GuardianService : ServiceBase
    {
        public const string Name = "ReceiptGuardian";
        private SpoolMonitor _monitor;

        public GuardianService()
        {
            ServiceName = Name;
            CanStop = true;
            CanShutdown = true;
            AutoLog = true;
        }

        protected override void OnStart(string[] args)
        {
            _monitor = new SpoolMonitor();
            _monitor.Start();
        }

        protected override void OnStop() => _monitor?.Stop();
        protected override void OnShutdown() => _monitor?.Stop();
    }
}
