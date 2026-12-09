using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace ReceiptGuardian.Core
{
    /// <summary>
    /// Points CounterPoint's form groups at the Receipt Guardian queue: PS_FRM_GRP_FRM.PRTR_NAM in the company database.
    /// A row is changed when its printer is the receipt printer, by any of the names it has had: the destination queue
    /// (local or \\host\...), any "EPSON TM-T88… Receipt" queue, or this queue under another host name. That covers
    /// receipts, pay-ins/outs, voids, holds, layaways and so on, and leaves the drawer, other printers, default-printer,
    /// e-mail and preview rows alone. The original names are kept in dbo.RG_BAK_PS_FRM_GRP_FRM
    /// (RevertCounterPointPrinters.sql restores them).
    /// </summary>
    public static class CounterPointDb
    {
        public const string BackupTable = "RG_BAK_PS_FRM_GRP_FRM";

        public sealed class Target
        {
            public string Server = "", Database = "", User = "", Password = "";
            public bool WindowsAuth;

            public string ConnectionString => new SqlConnectionStringBuilder
            {
                DataSource = Server.Trim(),
                InitialCatalog = Database.Trim(),
                IntegratedSecurity = WindowsAuth,
                UserID = WindowsAuth ? "" : User.Trim(),
                Password = WindowsAuth ? "" : Password,
                ConnectTimeout = 15,
                ApplicationName = "Receipt Guardian setup"
            }.ConnectionString;

            public string Describe => $"{Database} on {Server} ({(WindowsAuth ? "Windows login " + Environment.UserDomainName + "\\" + Environment.UserName : "SQL login " + User)})";
        }

        public sealed class FormRow
        {
            public string Group, File, Method, Printer;
            public int Seq;
        }

        /// <summary>\\&lt;this PC's IPv4 address&gt;\&lt;queue&gt;: reachable from the server and, by self-resolution, from this PC.</summary>
        public static string DefaultPrinterName(string queue) => $@"\\{LocalIPv4() ?? Environment.MachineName}\{queue}";

        private static string LocalIPv4()
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                                && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .Select(n => n.GetIPProperties())
                    .OrderByDescending(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                    .SelectMany(p => p.UnicastAddresses)
                    .Select(a => a.Address)
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254."))
                    .Select(a => a.ToString())
                    .FirstOrDefault();
            }
            catch { return null; }
        }

        private static string Leaf(string name) => name.Substring(name.LastIndexOf('\\') + 1).Trim();

        /// <summary>True when this form row prints to the receipt printer under a name other than <paramref name="newName"/>.</summary>
        public static bool NeedsChange(FormRow r, string newName, string queue, string destination)
        {
            if (string.IsNullOrWhiteSpace(r.Printer) || string.Equals(r.Printer.Trim(), newName, StringComparison.OrdinalIgnoreCase)) return false;
            var leaf = Leaf(r.Printer);
            return leaf.Equals(destination?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)
                || leaf.Equals(queue?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)
                || leaf.StartsWith("EPSON TM-T88", StringComparison.OrdinalIgnoreCase) && leaf.IndexOf("Receipt", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static List<FormRow> ReadForms(SqlConnection c, SqlTransaction tx = null)
        {
            var rows = new List<FormRow>();
            using (var cmd = new SqlCommand("SELECT FRM_GRP_ID, SEQ_NO, CAST(FRM_FIL AS nvarchar(200)), CAST(PRTR_METH AS nvarchar(5)), CAST(PRTR_NAM AS nvarchar(200)) " +
                                            "FROM dbo.PS_FRM_GRP_FRM ORDER BY FRM_GRP_ID, SEQ_NO", c, tx))
            using (var rd = cmd.ExecuteReader())
                while (rd.Read())
                    rows.Add(new FormRow
                    {
                        Group = rd.GetString(0).Trim(), Seq = Convert.ToInt32(rd.GetValue(1)),
                        File = rd.IsDBNull(2) ? "" : rd.GetString(2), Method = rd.IsDBNull(3) ? "" : rd.GetString(3),
                        Printer = rd.IsDBNull(4) ? null : rd.GetString(4)
                    });
            return rows;
        }

        private static SqlConnection Open(Target t)
        {
            if (string.IsNullOrWhiteSpace(t.Server) || string.IsNullOrWhiteSpace(t.Database)) throw new ArgumentException("Enter the SQL Server and the database.");
            var c = new SqlConnection(t.ConnectionString);
            c.Open();
            using (var cmd = new SqlCommand("SELECT OBJECT_ID('dbo.PS_FRM_GRP_FRM')", c))
                if (cmd.ExecuteScalar() is DBNull)
                    throw new InvalidOperationException($"'{t.Database}' is not a CounterPoint company database (no PS_FRM_GRP_FRM table).");
            return c;
        }

        /// <summary>Read-only: connects and describes what <see cref="Apply"/> would change.</summary>
        public static string Test(Target t, string newName, string queue, string destination)
        {
            using (var c = Open(t))
            {
                var rows = ReadForms(c);
                var change = rows.Where(r => NeedsChange(r, newName, queue, destination)).ToList();
                int already = rows.Count(r => string.Equals(r.Printer?.Trim(), newName, StringComparison.OrdinalIgnoreCase));
                var sb = new StringBuilder();
                sb.AppendLine($"Connected to {t.Describe}.").AppendLine();
                if (change.Count == 0) sb.AppendLine($"Nothing to change: no form prints to the receipt printer under another name.");
                else
                {
                    sb.AppendLine($"{change.Count} form(s) will print to {newName}:");
                    AppendGroups(sb, change);
                }
                if (already > 0) sb.AppendLine().AppendLine($"{already} form(s) already print to {newName}.");
                if (!rows.Any(r => IsPayInOut(r.Group) && (NeedsChange(r, newName, queue, destination) || string.Equals(r.Printer?.Trim(), newName, StringComparison.OrdinalIgnoreCase))))
                    sb.AppendLine().AppendLine("Note: no pay-in/out form group prints to the receipt printer by name.");
                return sb.ToString().TrimEnd();
            }
        }

        /// <summary>Backs up the printer names (once; new rows are added later) and repoints the receipt-printer rows. Returns a report.</summary>
        public static string Apply(Target t, string newName, string queue, string destination)
        {
            if (newName.Length > 100) throw new ArgumentException("The printer name is longer than CounterPoint allows (100 characters).");
            using (var c = Open(t))
            using (var tx = c.BeginTransaction())
            {
                Exec(c, tx, $"IF OBJECT_ID('dbo.{BackupTable}') IS NULL " +
                            $"SELECT FRM_GRP_ID, SEQ_NO, PRTR_NAM, GETDATE() AS BACKED_UP INTO dbo.{BackupTable} FROM dbo.PS_FRM_GRP_FRM " +
                            $"ELSE INSERT INTO dbo.{BackupTable} (FRM_GRP_ID, SEQ_NO, PRTR_NAM, BACKED_UP) SELECT f.FRM_GRP_ID, f.SEQ_NO, f.PRTR_NAM, GETDATE() " +
                            $"FROM dbo.PS_FRM_GRP_FRM f WHERE NOT EXISTS (SELECT 1 FROM dbo.{BackupTable} b WHERE b.FRM_GRP_ID = f.FRM_GRP_ID AND b.SEQ_NO = f.SEQ_NO)");
                var change = ReadForms(c, tx).Where(r => NeedsChange(r, newName, queue, destination)).ToList();
                foreach (var r in change)
                    using (var cmd = new SqlCommand("UPDATE dbo.PS_FRM_GRP_FRM SET PRTR_NAM = @n WHERE FRM_GRP_ID = @g AND SEQ_NO = @s", c, tx))
                    {
                        cmd.Parameters.AddWithValue("@n", newName);
                        cmd.Parameters.AddWithValue("@g", r.Group);
                        cmd.Parameters.AddWithValue("@s", r.Seq);
                        cmd.ExecuteNonQuery();
                    }
                tx.Commit();

                var sb = new StringBuilder();
                sb.AppendLine($"CounterPoint ({t.Describe}): {change.Count} form(s) now print to {newName}.");
                AppendGroups(sb, change);
                if (change.Count > 0) sb.AppendLine($"  Old names saved in dbo.{BackupTable}; RevertCounterPointPrinters.sql restores them.");
                return sb.ToString().TrimEnd();
            }
        }

        private static bool IsPayInOut(string group) => group.IndexOf("PAYINOUT", StringComparison.OrdinalIgnoreCase) >= 0 || group.EndsWith("-PIO", StringComparison.OrdinalIgnoreCase);

        private static void AppendGroups(StringBuilder sb, List<FormRow> rows)
        {
            foreach (var g in rows.GroupBy(r => r.Group))
            {
                var from = string.Join(", ", g.Select(r => r.Printer.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));
                sb.AppendLine($"  {g.Key} {string.Join(",", g.Select(r => r.Seq))}   (was {from})");
            }
        }

        private static void Exec(SqlConnection c, SqlTransaction tx, string sql)
        {
            using (var cmd = new SqlCommand(sql, c, tx)) cmd.ExecuteNonQuery();
        }
    }
}
