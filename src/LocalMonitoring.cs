using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.Win32;

namespace DotWidget
{
    internal sealed class WatchedService
    {
        public string Name { get; set; }
        public string Endpoint { get; set; }
        public string Log { get; set; }
        internal DateTime CheckedAt;
        internal DateTime RecoveredAt;
        internal DateTime LastReachable;
        internal DateTime DownSince;
        internal bool? Up;
        internal int Failures;
    }

    internal sealed class CrashRecord
    {
        internal long Id;
        internal string Name;
        internal DateTime When;
    }

    internal sealed class StartupEntry
    {
        public string Source { get; set; }
        public string Name { get; set; }
        public string Key { get { return Source + "\n" + Name; } }
    }

    internal sealed class StartupReading
    {
        internal StartupEntry[] Entries;
        internal string[] Unavailable;
    }

    internal static class LocalMonitoring
    {
        internal static string ExportCrash(CrashRecord record, string folder)
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "application-crash-" + record.Id + ".evtx");
            if (!File.Exists(path))
                EventLogSession.GlobalSession.ExportLog("Application", PathType.LogName,
                    "*[System[Provider[@Name='Application Error'] and EventID=1000 and EventRecordID=" +
                    record.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]]", path);
            return path;
        }

        internal static bool ValidEndpoint(string text)
        {
            Uri uri;
            return Uri.TryCreate(text, UriKind.Absolute, out uri) && uri.IsLoopback &&
                (uri.Scheme == "tcp" || uri.Scheme == "http" || uri.Scheme == "https") && uri.Port > 0 &&
                String.IsNullOrEmpty(uri.UserInfo) && String.IsNullOrEmpty(uri.Fragment) && String.IsNullOrEmpty(uri.Query) &&
                (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                    uri.HostNameType == UriHostNameType.IPv4 || uri.HostNameType == UriHostNameType.IPv6);
        }

        internal static bool Probe(string endpoint)
        {
            if (!ValidEndpoint(endpoint)) return false;
            var uri = new Uri(endpoint);
            var address = uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                ? IPAddress.Loopback : IPAddress.Parse(uri.DnsSafeHost.Trim('[', ']'));
            try
            {
                if (uri.Scheme == "tcp")
                {
                    using (var client = new TcpClient(address.AddressFamily))
                    {
                        var connect = client.ConnectAsync(address, uri.Port);
                        return connect.Wait(1600) && client.Connected;
                    }
                }
                var target = uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                    ? new UriBuilder(uri) { Host = address.ToString() }.Uri : uri;
                var request = (HttpWebRequest)WebRequest.Create(target);
                if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) request.Host = uri.Authority;
                request.Proxy = null;
                request.AllowAutoRedirect = false;
                request.Timeout = 2000;
                request.ReadWriteTimeout = 2000;
                request.KeepAlive = false;
                using (var response = (HttpWebResponse)request.GetResponse())
                    return (int)response.StatusCode >= 200 && (int)response.StatusCode < 300;
            }
            catch (WebException) { return false; }
            catch (AggregateException) { return false; }
            catch (SocketException) { return false; }
        }

        internal static CrashRecord LatestCrash(HashSet<string> names)
        {
            if (names.Count == 0) return null;
            var query = new EventLogQuery("Application", PathType.LogName,
                "*[System[Provider[@Name='Application Error'] and EventID=1000 and TimeCreated[timediff(@SystemTime) <= 604800000]]]")
                { ReverseDirection = true };
            using (var reader = new EventLogReader(query))
                    for (var i = 0; i < 100; i++)
                    using (var record = reader.ReadEvent(TimeSpan.FromSeconds(1)))
                    {
                        if (record == null) break;
                        var name = record.Properties.Count == 0 ? "" : record.Properties[0].Value as string;
                        if (!String.IsNullOrEmpty(name) && names.Contains(name) && record.TimeCreated.HasValue && record.RecordId.HasValue)
                            return new CrashRecord { Name = name, Id = record.RecordId.Value, When = record.TimeCreated.Value.ToUniversalTime() };
                    }
            return null;
        }

        internal static StartupReading Startup()
        {
            var result = new List<StartupEntry>();
            var unavailable = new List<string>();
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                    foreach (var name in new[] { "Run", "RunOnce" })
                    {
                        var key = @"Software\Microsoft\Windows\CurrentVersion\" + name;
                        ReadStartupSource(unavailable, hive + " " + name + " (" + view + ")", delegate
                        {
                            using (var root = RegistryKey.OpenBaseKey(hive, view))
                            using (var values = root.OpenSubKey(key))
                                if (values != null)
                                    foreach (var entry in values.GetValueNames())
                                        result.Add(new StartupEntry { Source = root.Name + "\\" + key, Name = entry });
                        });
                    }
            foreach (var special in new[] { Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup })
            {
                var folder = Environment.GetFolderPath(special);
                if (folder == "") continue;
                ReadStartupSource(unavailable, special.ToString(), delegate
                {
                    if (!Directory.Exists(folder)) return;
                    foreach (var file in Directory.EnumerateFiles(folder).Where(file => !Path.GetFileName(file).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
                        result.Add(new StartupEntry { Source = folder, Name = Path.GetFileName(file) });
                });
            }
            ReadStartupSource(unavailable, "Task Scheduler", () => ReadScheduledStartup(result));
            return new StartupReading {
                Entries = result.GroupBy(row => row.Key, StringComparer.OrdinalIgnoreCase).Select(group => group.First())
                    .OrderBy(row => row.Source).ThenBy(row => row.Name).ToArray(),
                Unavailable = unavailable.ToArray()
            };
        }

        private static void ReadStartupSource(List<string> unavailable, string source, Action read)
        {
            try { read(); }
            catch (UnauthorizedAccessException) { unavailable.Add(source); }
            catch (System.Security.SecurityException) { unavailable.Add(source); }
            catch (IOException) { unavailable.Add(source); }
            catch (System.Management.ManagementException) { unavailable.Add(source); }
            catch (System.Runtime.InteropServices.COMException) { unavailable.Add(source); }
        }

        private static void ReadScheduledStartup(List<StartupEntry> result)
        {
            var options = new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(4), ReturnImmediately = true };
            using (var searcher = new System.Management.ManagementObjectSearcher(new System.Management.ManagementScope(@"root\Microsoft\Windows\TaskScheduler"),
                new System.Management.ObjectQuery("SELECT TaskName, TaskPath, Triggers FROM MSFT_ScheduledTask"), options))
            using (var tasks = searcher.Get())
                foreach (System.Management.ManagementObject task in tasks)
                using (task)
                {
                    var triggers = task["Triggers"] as System.Management.ManagementBaseObject[];
                    if (triggers == null) continue;
                    bool logon = false;
                    foreach (var trigger in triggers)
                    using (trigger)
                        if (trigger.ClassPath.ClassName == "MSFT_TaskLogonTrigger") logon = true;
                    if (logon) result.Add(new StartupEntry { Source = "Task Scheduler " + task["TaskPath"], Name = task["TaskName"] as string });
                }
        }
    }
}
