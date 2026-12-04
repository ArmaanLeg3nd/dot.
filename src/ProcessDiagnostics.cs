using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DotWidget
{
    internal sealed class FileUsage
    {
        internal string Message;
        internal ProcessSample[] Owners = new ProcessSample[0];
    }

    internal static class ProcessDiagnostics
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct UniqueProcess
        {
            internal uint Id;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Started;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ResourceUser
        {
            internal UniqueProcess Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string App;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string Service;
            internal uint Type, Status, Session;
            [MarshalAs(UnmanagedType.Bool)] internal bool Restartable;
        }
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern uint RmStartSession(out uint handle, int flags, StringBuilder key);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern uint RmRegisterResources(uint handle, uint fileCount, string[] files,
            uint processCount, UniqueProcess[] processes, uint serviceCount, string[] services);
        [DllImport("rstrtmgr.dll")]
        private static extern uint RmGetList(uint handle, out uint needed, ref uint count, [In, Out] ResourceUser[] users, ref uint reasons);
        [DllImport("rstrtmgr.dll")] private static extern uint RmEndSession(uint handle);

        internal static FileUsage FileUsers(string path)
        {
            uint handle;
            if (RmStartSession(out handle, 0, new StringBuilder(33)) != 0) return new FileUsage { Message = "File usage is unavailable." };
            try
            {
                if (RmRegisterResources(handle, 1, new[] { path }, 0, null, 0, null) != 0)
                    return new FileUsage { Message = "Windows could not inspect this file." };
                uint count = 0, needed = 0, reasons = 0;
                ResourceUser[] users = null;
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    var result = RmGetList(handle, out needed, ref count, users, ref reasons);
                    if (result == 0)
                    {
                        if (count == 0) return new FileUsage { Message = "Windows reported no processes using this file." };
                        return new FileUsage { Message = "Processes using " + System.IO.Path.GetFileName(path),
                            Owners = users.Take((int)count).Select(row =>
                            {
                                var ticks = ((long)row.Process.Started.dwHighDateTime << 32) | (uint)row.Process.Started.dwLowDateTime;
                                return new ProcessSample { Id = (int)row.Process.Id,
                                    Name = String.IsNullOrEmpty(row.App) ? row.Service : row.App,
                                    Started = DateTime.FromFileTimeUtc(ticks) };
                            }).ToArray() };
                    }
                    if (result != 234 || needed > 4096) break;
                    count = needed;
                    users = new ResourceUser[count];
                }
                return new FileUsage { Message = "Windows could not enumerate which processes are using this file." };
            }
            finally { RmEndSession(handle); }
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern IntPtr OpenThreadWaitChainSession(uint flags, IntPtr callback);
        [DllImport("advapi32.dll")] private static extern void CloseThreadWaitChainSession(IntPtr session);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetThreadWaitChain(IntPtr session, IntPtr context, uint flags, uint thread,
            ref uint count, IntPtr nodes, out bool cycle);

        internal static string WaitChain(ProcessSample selected)
        {
            var session = OpenThreadWaitChainSession(0, IntPtr.Zero);
            if (session == IntPtr.Zero) return "Wait-chain diagnostics are unavailable.";
            const int nodeSize = 280; // Two enums and the 8-byte-aligned Windows lock-object union.
            var buffer = Marshal.AllocHGlobal(16 * nodeSize);
            try
            {
                using (var process = Process.GetProcessById(selected.Id))
                {
                    if (process.StartTime.ToUniversalTime() != selected.Started) return "The original process has exited.";
                    var inspected = 0;
                    var incomplete = false;
                    var details = new List<string>();
                    foreach (ProcessThread thread in process.Threads.Cast<ProcessThread>().Take(16))
                    using (thread)
                    {
                        uint count = 16;
                        bool cycle;
                        if (!GetThreadWaitChain(session, IntPtr.Zero, 1, (uint)thread.Id, ref count, buffer, out cycle))
                        {
                            incomplete = true;
                            continue;
                        }
                        inspected++;
                        if (count <= 1) continue;
                        var owners = new List<string>();
                        for (int index = 1; index < Math.Min(count, 16u); index++)
                        {
                            var node = IntPtr.Add(buffer, index * nodeSize);
                            if (Marshal.ReadInt32(node) == 8)
                                owners.Add("PID " + Marshal.ReadInt32(node, 8) + ", thread " + Marshal.ReadInt32(node, 12));
                        }
                        details.Add("Thread " + thread.Id + (cycle ? " · deadlock detected" : "") +
                            (owners.Count == 0 ? " · waiting on a synchronization object" : " → " + String.Join(" → ", owners)));
                    }
                    var scope = inspected + " threads inspected" + (incomplete || process.Threads.Count > 16 ? " · partial result" : "");
                    return scope + "\n" + (details.Count == 0 ? "Windows reported no extended wait chain." : String.Join("\n", details));
                }
            }
            catch (ArgumentException) { return "The process has exited."; }
            catch (InvalidOperationException) { return "The process has exited."; }
            catch (Win32Exception) { return "Windows does not allow inspecting this process."; }
            finally { Marshal.FreeHGlobal(buffer); CloseThreadWaitChainSession(session); }
        }
    }
}
