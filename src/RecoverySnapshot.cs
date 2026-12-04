using System;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;

namespace DotWidget
{
    internal sealed class RecoverySnapshot
    {
        internal DateTime CheckedAt;
        internal DateTime? RestorePoint;
        internal string Description, RestoreStatus;
        internal bool? UpdateRestart;
        internal string BackupStatus;
        internal DateTime? BackupRecordedAt;
        internal bool BackupIsSnapshot;
    }

    internal static class RecoveryReader
    {
        internal static RecoverySnapshot Read(string backupReceipt)
        {
            var snapshot = new RecoverySnapshot { CheckedAt = DateTime.UtcNow };
            snapshot.BackupStatus = ReadBackupReceipt(backupReceipt, out snapshot.BackupRecordedAt, out snapshot.BackupIsSnapshot);
            ReadRestorePoint(snapshot);
            snapshot.UpdateRestart = ReadRestart();
            return snapshot;
        }

        internal static string ReadBackupReceipt(string path)
        {
            DateTime? recorded;
            bool snapshot;
            return ReadBackupReceipt(path, out recorded, out snapshot);
        }

        private static string ReadBackupReceipt(string path, out DateTime? recorded, out bool snapshot)
        {
            recorded = null;
            snapshot = false;
            if (String.IsNullOrWhiteSpace(path)) return "Choose a backup status file written by your backup tool.";
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists || file.Length > 4190000) return "Backup status file is unavailable or too large.";
                var raw = File.ReadAllText(path).Trim();
                if (raw.StartsWith("[", StringComparison.Ordinal))
                {
                    snapshot = true;
                    return ReadResticSnapshots(raw, out recorded);
                }
                var record = Json.Parse(raw);
                var name = Json.Clean(Json.Text(record, "source"), 80);
                var lastSuccess = Json.Time(record, "lastSuccessfulBackupUtc", DateTime.MinValue);
                if (name == "" || lastSuccess == DateTime.MinValue || lastSuccess > DateTime.UtcNow)
                    return "No verifiable success time in the backup status file.";
                recorded = lastSuccess;
                return name + " · last successful " + lastSuccess.ToLocalTime().ToString("g");
            }
            catch (IOException) { return "Backup status file is unavailable."; }
            catch (UnauthorizedAccessException) { return "Windows does not allow reading the backup status file."; }
        }

        private static string ReadResticSnapshots(string json, out DateTime? recorded)
        {
            recorded = null;
            var rows = Json.Get(Json.Parse("{\"snapshots\":" + json + "}"), "snapshots") as object[];
            if (rows == null) return "Backup snapshot list is invalid.";
            var latest = rows.OfType<System.Collections.Generic.Dictionary<string, object>>()
                .Where(row => Json.Text(row, "id") != "" && Json.Get(row, "paths") is object[])
                .Select(row => Json.Time(row, "time", DateTime.MinValue))
                .Where(time => time != DateTime.MinValue && time <= DateTime.UtcNow)
                .DefaultIfEmpty(DateTime.MinValue).Max();
            if (latest == DateTime.MinValue) return "No restic snapshot timestamp was reported.";
            recorded = latest;
            return "restic · latest recorded snapshot " + latest.ToLocalTime().ToString("g");
        }

        private static void ReadRestorePoint(RecoverySnapshot snapshot)
        {
            try
            {
                var options = new EnumerationOptions { Timeout = TimeSpan.FromSeconds(4), ReturnImmediately = true };
                using (var query = new ManagementObjectSearcher(new ManagementScope(@"root\default"),
                    new ObjectQuery("SELECT CreationTime, Description FROM SystemRestore"), options))
                using (var rows = query.Get())
                {
                    foreach (ManagementObject row in rows)
                    using (row)
                    {
                        var raw = row["CreationTime"] as string;
                        if (String.IsNullOrEmpty(raw)) continue;
                        DateTime time;
                        try { time = ManagementDateTimeConverter.ToDateTime(raw).ToUniversalTime(); }
                        catch (ArgumentOutOfRangeException) { continue; }
                        if (!snapshot.RestorePoint.HasValue || snapshot.RestorePoint < time)
                        {
                            snapshot.RestorePoint = time;
                            snapshot.Description = row["Description"] as string;
                        }
                    }
                    snapshot.RestoreStatus = snapshot.RestorePoint.HasValue ? "" : "No classic restore points reported.";
                }
            }
            catch (UnauthorizedAccessException) { snapshot.RestoreStatus = "Windows requires access. Open System Protection."; }
            catch (ManagementException ex) { snapshot.RestoreStatus = ex.ErrorCode == ManagementStatus.AccessDenied ?
                "Windows requires access. Open System Protection." : "Classic restore points unavailable."; }
            catch (COMException) { snapshot.RestoreStatus = "Classic restore points unavailable."; }
        }

        private static bool? ReadRestart()
        {
            object system = null;
            try
            {
                var type = Type.GetTypeFromProgID("Microsoft.Update.SystemInfo");
                if (type == null) return null;
                system = Activator.CreateInstance(type);
                var value = type.InvokeMember("RebootRequired", System.Reflection.BindingFlags.GetProperty, null, system, null);
                return value is bool ? (bool?)value : null;
            }
            catch (COMException) { return null; }
            catch (System.Reflection.TargetInvocationException) { return null; }
            finally { if (system != null && Marshal.IsComObject(system)) Marshal.FinalReleaseComObject(system); }
        }
    }
}
