using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Web.Script.Serialization;

namespace DotWidget
{
    internal static class UtilityChecks
    {
        internal static void Run(string root, Action<bool, string> check)
        {
            var now = new DateTime(2026, 11, 27, 14, 0, 0, DateTimeKind.Utc);
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            long later = (long)(now.AddHours(2) - epoch).TotalSeconds;
            long earliest = later - 1200;
            var limits = Json.Parse(@"{""rateLimitsByLimitId"":{""codex"":{""limitId"":""codex"",""primary"":{""usedPercent"":72,""windowDurationMins"":300,""resetsAt"":" +
                earliest + @"},""secondary"":{""usedPercent"":11,""windowDurationMins"":10080}}},""rateLimitResetCredits"":{""availableCount"":3,""credits"":[" +
                @"{""status"":""available"",""expiresAt"":" + later + @"},{""status"":""available"",""expiresAt"":" + earliest +
                @"},{""status"":""used"",""expiresAt"":1}]}}");
            var serializer = new JavaScriptSerializer();
            var history = Json.Parse(serializer.Serialize(new { dailyUsageBuckets = Enumerable.Range(0, 7).Select(i =>
                new { startDate = now.ToLocalTime().Date.AddDays(-i).ToString("yyyy-MM-dd"), tokens = 10L }).ToArray() }));
            var usage = UsageReader.Parse(limits, history, now);
            check(usage.Windows.Select(row => row.Window).SequenceEqual(new[] { "5-hour", "Weekly" }) &&
                usage.Windows[0].Used == 72 && usage.Windows[0].Reset == epoch.AddSeconds(earliest),
                "Usage reflects the reported allowance windows and absolute reset time");
            check(usage.SavedResets == 3 && usage.ExpiryDetailsIncomplete && usage.EarliestExpiry == epoch.AddSeconds(earliest),
                "Usage preserves the authoritative reset count and earliest reported expiry");
            check(usage.DailyTokens == 10 && usage.WeeklyTokens == 70 &&
                UsageReader.Parse(limits, null, now).WeeklyTokens == null, "Daily and weekly tokens preserve missing history");
            check(LocalMonitoring.ValidEndpoint("http://127.0.0.1:1234/health") &&
                LocalMonitoring.ValidEndpoint("tcp://[::1]:1234") && !LocalMonitoring.ValidEndpoint("https://example.com/") &&
                !LocalMonitoring.ValidEndpoint("http://user:password@localhost:1234/"),
                "Service monitoring accepts explicit credential-free loopback endpoints");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var endpoint = (IPEndPoint)listener.LocalEndpoint;
                var port = endpoint.Port;
                using (var process = System.Diagnostics.Process.GetCurrentProcess())
                    check(WindowsDiagnostics.Ports().Any(row => row.Number == port && row.ProcessId == process.Id && row.Protocol == "TCP"),
                        "Listening ports recover the current test process and port from Windows");
                check(LocalMonitoring.Probe("tcp://127.0.0.1:" + port), "A selected loopback TCP service reports reachable");
            }
            finally { listener.Stop(); }

            var sandbox = Directory.CreateDirectory(Path.Combine(root, "utility-folders")).FullName;
            var big = Directory.CreateDirectory(Path.Combine(sandbox, "large")).FullName;
            var small = Directory.CreateDirectory(Path.Combine(sandbox, "small")).FullName;
            File.WriteAllBytes(Path.Combine(big, "a.bin"), new byte[2048]);
            File.WriteAllBytes(Path.Combine(small, "b.bin"), new byte[25]);
            var locked = Path.Combine(big, "a.bin");
            using (var open = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var checkingProcess = System.Diagnostics.Process.GetCurrentProcess())
                check(ProcessDiagnostics.FileUsers(locked).Owners.Any(owner => owner.Id == checkingProcess.Id),
                    "Restart Manager identifies the process holding a test file open");
            check(WindowsDiagnostics.FolderSizes(sandbox, CancellationToken.None).Rows.Select(row => row.Value).SequenceEqual(new long[] { 2048, 25 }),
                "Folder sizing returns logical totals in descending order");
            check(WindowsDiagnostics.FolderSizes(sandbox, new CancellationToken(true)).Incomplete,
                "A cancelled folder scan is identified as partial");
            var receipt = Path.Combine(root, "backup-status.json");
            File.WriteAllText(receipt, serializer.Serialize(new { source = "Fixture backup", lastSuccessfulBackupUtc = DateTime.UtcNow.AddDays(-1).ToString("o") }));
            check(RecoveryReader.ReadBackupReceipt(receipt).StartsWith("Fixture backup · last successful"),
                "A configured backup source can report a verified completion timestamp");
            File.WriteAllText(receipt, "{\"source\":\"Fixture backup\"}");
            check(RecoveryReader.ReadBackupReceipt(receipt).Contains("No verifiable"), "Missing backup evidence is reported explicitly");
            File.WriteAllText(receipt, serializer.Serialize(new[] { new { id = "fixture", paths = new[] { root },
                time = DateTime.UtcNow.AddDays(-2).ToString("o") } }));
            check(RecoveryReader.ReadBackupReceipt(receipt).StartsWith("restic · latest recorded snapshot"),
                "Real backup catalog shape is displayed as a snapshot rather than a completion time");
            var sampler = new SystemSampler();
            var initial = sampler.Read(true);
            Thread.Sleep(80);
            var current = sampler.Read(true);
            check(current.Memory > 0 && current.Free.HasValue && current.Capacity >= current.Free &&
                current.Processes.Length > 0 && (current.Cpu.HasValue || initial.Cpu.HasValue),
                "Native system sampling returns an aggregate CPU, available disk space, memory, and processes");
        }
    }
}
