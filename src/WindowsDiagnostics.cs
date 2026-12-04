using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;

namespace DotWidget
{
    internal sealed class LocalPort
    {
        internal string Protocol, Address;
        internal int Number, ProcessId;
    }

    internal sealed class FolderScan
    {
        internal KeyValuePair<string, long>[] Rows;
        internal int Skipped, Links;
        internal bool Incomplete;
    }

    internal static class WindowsDiagnostics
    {
        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int kind, uint reserved);
        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool sort, int family, int kind, uint reserved);
        private delegate uint ReadTable(IntPtr table, ref int size, bool sort, int family, int kind, uint reserved);

        internal static LocalPort[] Ports()
        {
            return ReadPorts(GetExtendedTcpTable, true, false).Concat(ReadPorts(GetExtendedTcpTable, true, true))
                .Concat(ReadPorts(GetExtendedUdpTable, false, false)).Concat(ReadPorts(GetExtendedUdpTable, false, true))
                .OrderBy(row => row.Number).ThenBy(row => row.Protocol).ThenBy(row => row.Address).ToArray();
        }

        private static List<LocalPort> ReadPorts(ReadTable read, bool tcp, bool ipv6)
        {
            var rows = new List<LocalPort>();
            int size = 0, family = ipv6 ? 23 : 2, kind = tcp ? 3 : 1;
            uint result = read(IntPtr.Zero, ref size, false, family, kind, 0);
            for (int attempt = 0; result == 122 && size >= 4 && size <= 8 * 1024 * 1024 && attempt < 3; attempt++)
            {
                var buffer = Marshal.AllocHGlobal(size);
                int allocated = size;
                try
                {
                    result = read(buffer, ref size, false, family, kind, 0);
                    if (result != 0) continue;
                    int width = ipv6 ? (tcp ? 56 : 28) : (tcp ? 24 : 12);
                    int count = Math.Min(Marshal.ReadInt32(buffer), (allocated - 4) / width);
                    int addressOffset = !ipv6 && tcp ? 4 : 0;
                    int portOffset = ipv6 ? 20 : addressOffset + 4;
                    int pidOffset = width - 4;
                    for (int i = 0; i < count; i++)
                    {
                        var row = IntPtr.Add(buffer, 4 + i * width);
                        var address = new byte[ipv6 ? 16 : 4];
                        Marshal.Copy(IntPtr.Add(row, addressOffset), address, 0, address.Length);
                        var ip = ipv6 ? new IPAddress(address, unchecked((uint)Marshal.ReadInt32(row, 16))) : new IPAddress(address);
                        rows.Add(new LocalPort { Protocol = tcp ? "TCP" : "UDP", Address = ip.ToString(),
                            Number = unchecked((ushort)IPAddress.NetworkToHostOrder(Marshal.ReadInt16(row, portOffset))),
                            ProcessId = Marshal.ReadInt32(row, pidOffset) });
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            return rows;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            internal uint Size, Usage, Id;
            internal IntPtr Heap;
            internal uint Module, Threads, Parent;
            internal int Priority;
            internal uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Name;
        }
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint process);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

        internal static string[] Parents(ProcessSample selected)
        {
            var map = new Dictionary<uint, ProcessEntry>();
            var handle = CreateToolhelp32Snapshot(2, 0);
            if (handle == new IntPtr(-1)) return new[] { "Process ancestry unavailable." };
            try
            {
                var row = new ProcessEntry { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
                for (bool found = Process32First(handle, ref row); found; found = Process32Next(handle, ref row))
                    map[row.Id] = row;
            }
            finally { CloseHandle(handle); }
            var result = new List<string>();
            var id = (uint)selected.Id;
            var childStart = selected.Started;
            var visited = new HashSet<uint>();
            ProcessEntry item;
            while (visited.Add(id) && map.TryGetValue(id, out item) && item.Parent != 0)
            {
                try
                {
                    using (var child = Process.GetProcessById((int)id))
                    using (var parent = Process.GetProcessById((int)item.Parent))
                    {
                        if (child.StartTime.ToUniversalTime() != childStart || parent.StartTime.ToUniversalTime() > childStart) break;
                        childStart = parent.StartTime.ToUniversalTime();
                        result.Add(parent.ProcessName + " · PID " + parent.Id);
                        id = item.Parent;
                    }
                }
                catch (ArgumentException) { break; }
                catch (InvalidOperationException) { break; }
                catch (System.ComponentModel.Win32Exception) { break; }
            }
            return result.ToArray();
        }

        internal static FolderScan FolderSizes(string root, CancellationToken cancellation)
        {
            var totals = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var result = new FolderScan();
            var queue = new Stack<Tuple<string, string>>();
            queue.Push(Tuple.Create(root, root));
            while (queue.Count != 0)
            {
                if (cancellation.IsCancellationRequested) { result.Incomplete = true; break; }
                var item = queue.Pop();
                try
                {
                    var source = new DirectoryInfo(item.Item1);
                    if ((source.Attributes & FileAttributes.ReparsePoint) != 0) { result.Links++; continue; }
                    foreach (var target in source.EnumerateFileSystemInfos())
                    {
                        if (cancellation.IsCancellationRequested) { result.Incomplete = true; break; }
                        if ((target.Attributes & FileAttributes.ReparsePoint) != 0) { result.Links++; continue; }
                        var group = item.Item1 == root ? target.FullName : item.Item2;
                        var directory = target as DirectoryInfo;
                        if (directory != null) queue.Push(Tuple.Create(directory.FullName, group));
                        else
                        {
                            long current;
                            totals.TryGetValue(group, out current);
                            totals[group] = current + ((FileInfo)target).Length;
                        }
                    }
                }
                catch (IOException) { result.Skipped++; }
                catch (UnauthorizedAccessException) { result.Skipped++; }
            }
            result.Rows = totals.OrderByDescending(row => row.Value).Take(20).ToArray();
            return result;
        }
    }
}
