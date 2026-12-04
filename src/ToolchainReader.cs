using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DotWidget
{
    internal static class ToolchainReader
    {
        internal static string Resolve(string command, bool modern)
        {
            if (!Regex.IsMatch(command ?? "", @"\A[a-zA-Z0-9_.-]{1,80}\z"))
                return "Enter a command name such as python, node, or git.";
            var executable = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            if (modern)
            {
                executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"PowerShell\7\pwsh.exe");
                if (!File.Exists(executable)) return "PowerShell 7 is not installed in its default location.";
            }
            var script = "$ProgressPreference = 'SilentlyContinue'; [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); " +
                "@(Get-Command -Name '" + command + "' -All -ErrorAction SilentlyContinue | " +
                "Select-Object -First 20 Name, CommandType, Path, Source) | ConvertTo-Json -Compress";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            try
            {
                using (var process = Process.Start(new ProcessStartInfo(executable, "-NoProfile -NonInteractive -EncodedCommand " + encoded)
                    { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 }))
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    if (!process.WaitForExit(4500)) { process.Kill(); return "Command resolution timed out."; }
                    if (!output.Wait(500)) return "Command resolution did not finish.";
                    return Format(command, output.Result);
                }
            }
            catch (System.ComponentModel.Win32Exception) { return "Windows could not start the selected shell."; }
            catch (InvalidOperationException) { return "Windows could not inspect the selected shell."; }
        }

        private static string Format(string command, string json)
        {
            var rows = Json.Get(Json.Parse("{\"rows\":" + json.Trim() + "}"), "rows");
            var entries = rows is object[] ? ((object[])rows).OfType<Dictionary<string, object>>() :
                new[] { rows as Dictionary<string, object> }.Where(row => row != null);
            var paths = entries.Select((row, index) =>
            {
                var path = Json.Text(row, "Path");
                return (index == 0 ? "Resolves to  " : "Also found  ") + (path == "" ? Json.Text(row, "Name") : path);
            }).ToArray();
            return paths.Length == 0 ? command + " was not found." : String.Join("\n", paths) +
                "\n\nChecked a fresh shell with the widget’s inherited environment.";
        }
    }
}
