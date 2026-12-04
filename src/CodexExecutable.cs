using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DotWidget
{
    internal static class CodexExecutable
    {
        private const string StoreName = "OpenAI.Codex";
        private const string StorePublisher = "2p2nqsd0c76g0";
        private const string StoreExecutable = @"app\resources\codex.exe";
        private const int InsufficientBuffer = 122;

        internal static string Resolve(string selected)
        {
            // Older settings can contain a versioned Store path that still exists after an update.
            var selectedExists = File.Exists(selected);
            if (selectedExists && !IsStoreExecutable(selected)) return selected;
            return FindStoreExecutable() ?? (selectedExists ? selected : FindOnPath());
        }

        private static bool IsStoreExecutable(string path)
        {
            var normalized = path.Replace('/', '\\');
            if (!normalized.EndsWith("\\" + StoreExecutable, StringComparison.OrdinalIgnoreCase)) return false;
            var segments = normalized.Split('\\');
            return segments.Length >= 5 &&
                segments[segments.Length - 5].Equals("WindowsApps", StringComparison.OrdinalIgnoreCase) &&
                StorePackageVersion(segments[segments.Length - 4]) != null;
        }

        private static Version StorePackageVersion(string fullName)
        {
            var parts = fullName.Split('_');
            Version version;
            return parts.Length == 5 &&
                parts[0].Equals(StoreName, StringComparison.OrdinalIgnoreCase) &&
                parts[3].Length == 0 &&
                parts[4].Equals(StorePublisher, StringComparison.OrdinalIgnoreCase) &&
                Version.TryParse(parts[1], out version) ? version : null;
        }

        private static string FindStoreExecutable()
        {
            // Query registrations for this Windows user on each refresh, including launches from Explorer.
            var family = StoreName + "_" + StorePublisher;
            uint count = 0, length = 0;
            if (GetPackagesByPackageFamily(family, ref count, null, ref length, IntPtr.Zero) != InsufficientBuffer ||
                count == 0 || length == 0) return null;

            var names = new IntPtr[count];
            var buffer = Marshal.AllocHGlobal(checked((int)length * sizeof(char)));
            try
            {
                if (GetPackagesByPackageFamily(family, ref count, names, ref length, buffer) != 0) return null;
                Version latest = null;
                string executable = null;
                for (var i = 0; i < count; i++)
                {
                    var name = Marshal.PtrToStringUni(names[i]);
                    var version = StorePackageVersion(name);
                    if (version == null || latest != null && version <= latest) continue;

                    uint pathLength = 0;
                    if (GetPackagePathByFullName(name, ref pathLength, null) != InsufficientBuffer) continue;
                    var location = new StringBuilder(checked((int)pathLength));
                    if (GetPackagePathByFullName(name, ref pathLength, location) != 0) continue;
                    var candidate = Path.Combine(location.ToString(), StoreExecutable);
                    if (!File.Exists(candidate)) continue;
                    latest = version;
                    executable = candidate;
                }
                return executable;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        private static string FindOnPath()
        {
            foreach (var part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                var directory = part.Trim().Trim('"');
                if (!Path.IsPathRooted(directory)) continue;
                try
                {
                    var candidate = Path.Combine(directory, "codex.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
            }
            return null;
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int GetPackagesByPackageFamily(string family, ref uint count,
            [Out] IntPtr[] fullNames, ref uint bufferLength, IntPtr buffer);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int GetPackagePathByFullName(string fullName, ref uint pathLength, StringBuilder path);
    }
}
