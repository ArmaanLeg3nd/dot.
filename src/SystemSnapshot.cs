using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace DotWidget
{
    internal sealed class SystemSnapshot
    {
        internal double? Cpu, Memory;
        internal string Drive;
        internal long? Free, Capacity;
        internal ProcessSample[] Processes = new ProcessSample[0];
        internal DateTime CheckedAt;
        internal static string Percent(double? value) { return value.HasValue ? value.Value.ToString("0") + "%" : "Unavailable"; }
        internal static string Size(long bytes)
        {
            return bytes >= 1073741824 ? (bytes / 1073741824d).ToString("0.0") + " GB" :
                (bytes / 1048576d).ToString("0") + " MB";
        }
    }

    internal sealed class ProcessSample
    {
        internal int Id;
        internal string Name;
        internal DateTime Started;
        internal TimeSpan CpuTime;
        internal double? Cpu;
        internal long Memory;
    }

    internal sealed class SystemSampler
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            internal uint Length, Load;
            internal ulong Total, Available, TotalPage, FreePage, TotalVirtual, FreeVirtual, FreeExtended;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
        [DllImport("kernel32.dll")]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")]
        private static extern uint GetActiveProcessorCount(ushort group);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern int PdhOpenQuery(string source, IntPtr data, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr data, out IntPtr counter);
        [DllImport("pdh.dll")]
        private static extern int PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll")]
        private static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);
        [DllImport("pdh.dll")]
        private static extern int PdhCloseQuery(IntPtr query);

        [StructLayout(LayoutKind.Explicit)]
        private struct CounterValue
        {
            [FieldOffset(0)] internal uint Status;
            [FieldOffset(8)] internal double Number;
        }

        private long priorIdle, priorTotal;
        private IntPtr query, counter;
        private bool counterAttempted;
        private DateTime priorProcessAt;
        private Dictionary<int, ProcessSample> priorProcesses = new Dictionary<int, ProcessSample>();

        internal SystemSnapshot Read(bool includeProcesses)
        {
            var snapshot = new SystemSnapshot { CheckedAt = DateTime.UtcNow, Cpu = ReadCpu() };
            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
            if (GlobalMemoryStatusEx(ref memory) && memory.Total > 0)
                snapshot.Memory = 100d * (memory.Total - memory.Available) / memory.Total;
            var root = Path.GetPathRoot(Environment.SystemDirectory);
            snapshot.Drive = root.TrimEnd('\\');
            try
            {
                var drive = new DriveInfo(root);
                snapshot.Free = drive.AvailableFreeSpace;
                snapshot.Capacity = drive.TotalSize;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (includeProcesses) snapshot.Processes = ReadProcesses(snapshot.CheckedAt);
            else priorProcesses.Clear();
            return snapshot;
        }

        private double? ReadCpu()
        {
            if (GetActiveProcessorCount(0xffff) > 64)
            {
                if (!counterAttempted)
                {
                    counterAttempted = true;
                    if (PdhOpenQuery(null, IntPtr.Zero, out query) == 0 &&
                        PdhAddEnglishCounter(query, @"\Processor Information(_Total)\% Processor Time", IntPtr.Zero, out counter) != 0)
                        counter = IntPtr.Zero;
                }
                CounterValue value;
                return counter != IntPtr.Zero && PdhCollectQueryData(query) == 0 &&
                    PdhGetFormattedCounterValue(counter, 0x200, IntPtr.Zero, out value) == 0 && value.Status <= 1
                    ? (double?)Math.Max(0, Math.Min(100, value.Number)) : null;
            }
            long idle, kernel, user;
            if (!GetSystemTimes(out idle, out kernel, out user)) return null;
            var total = kernel + user;
            var elapsed = total - priorTotal;
            double? cpu = priorTotal > 0 && elapsed > 0 ? (double?)Math.Max(0, Math.Min(100, 100d * (elapsed - (idle - priorIdle)) / elapsed)) : null;
            priorIdle = idle;
            priorTotal = total;
            return cpu;
        }

        private ProcessSample[] ReadProcesses(DateTime now)
        {
            var samples = new Dictionary<int, ProcessSample>();
            double elapsed = (now - priorProcessAt).TotalSeconds;
            uint processors = Math.Max(1u, GetActiveProcessorCount(0xffff));
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        var sample = new ProcessSample { Id = process.Id, Name = process.ProcessName,
                            Started = process.StartTime.ToUniversalTime(), CpuTime = process.TotalProcessorTime,
                            Memory = process.WorkingSet64 };
                        ProcessSample prior;
                        if (elapsed > 0 && priorProcesses.TryGetValue(sample.Id, out prior) && prior.Started == sample.Started)
                            sample.Cpu = Math.Max(0, Math.Min(100, (sample.CpuTime - prior.CpuTime).TotalSeconds * 100d / (elapsed * processors)));
                        samples[sample.Id] = sample;
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (NotSupportedException) { }
                }
            }
            priorProcesses = samples;
            priorProcessAt = now;
            return samples.Values.ToArray();
        }

        ~SystemSampler()
        {
            if (query != IntPtr.Zero) PdhCloseQuery(query);
        }
    }
}
