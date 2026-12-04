using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace DotWidget
{
    internal sealed class Allowance
    {
        internal string Name;
        internal int Minutes;
        internal double Used;
        internal DateTime? Reset;
        internal string Window { get { return Minutes == 10080 ? "Weekly" : Minutes == 1440 ? "Daily" :
            Minutes == 43200 ? "Monthly" : Minutes % 60 == 0 ? (Minutes / 60) + "-hour" : Minutes + "-minute"; } }
    }

    internal sealed class UsageSnapshot
    {
        internal DateTime CheckedAt;
        internal string Problem;
        internal Allowance[] Windows = new Allowance[0];
        internal int? SavedResets;
        internal DateTime? EarliestExpiry;
        internal DateTime?[] CreditExpiries = new DateTime?[0];
        internal long? DailyTokens, WeeklyTokens;
        internal DateTime? LatestUsageDay;
        internal int UsageDays;
        internal bool ExpiryDetailsIncomplete;
    }

    internal static class UsageReader
    {
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        internal static UsageSnapshot Read(string executable)
        {
            var checkedAt = DateTime.UtcNow;
            executable = String.IsNullOrEmpty(executable) ? FindExecutable() : executable;
            if (executable == null)
                return new UsageSnapshot { CheckedAt = checkedAt, Problem = "Select your installed Codex executable." };
            Process process = null;
            try
            {
                process = Process.Start(new ProcessStartInfo(executable, "app-server --listen stdio://") {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8
                });
                // Drain diagnostics without storing command output or account credentials.
                process.ErrorDataReceived += delegate { };
                process.BeginErrorReadLine();
                var deadline = Stopwatch.StartNew();
                var serializer = new JavaScriptSerializer();
                Send(process, serializer, new { id = 1, method = "initialize", @params = new {
                    clientInfo = new { name = "dot_widget", title = Product.Name, version = "1.0" },
                    capabilities = new { experimentalApi = true } } });
                if (Response(process, 1, deadline) == null)
                    return new UsageSnapshot { CheckedAt = checkedAt, Problem = "This Codex install did not initialize." };
                Send(process, serializer, new { method = "initialized" });
                Send(process, serializer, new { id = 2, method = "account/rateLimits/read" });
                var limits = Response(process, 2, deadline);
                if (limits == null)
                    return new UsageSnapshot { CheckedAt = checkedAt, Problem = "Usage unavailable. Check your sign-in in Codex." };
                Send(process, serializer, new { id = 3, method = "account/usage/read" });
                Dictionary<string, object> history = null;
                try { history = Response(process, 3, deadline); }
                catch (TimeoutException) { }
                return Parse(limits, history, DateTime.UtcNow);
            }
            catch (TimeoutException) { return new UsageSnapshot { CheckedAt = checkedAt, Problem = "Codex did not respond in time." }; }
            catch (IOException) { return new UsageSnapshot { CheckedAt = checkedAt, Problem = "Could not read usage from Codex." }; }
            catch (System.ComponentModel.Win32Exception) { return new UsageSnapshot { CheckedAt = checkedAt, Problem = "Could not start the selected Codex executable." }; }
            finally
            {
                if (process != null)
                {
                    try
                    {
                        process.StandardInput.Close();
                        if (!process.WaitForExit(250)) process.Kill();
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (IOException) { }
                    process.Dispose();
                }
            }
        }

        private static void Send(Process process, JavaScriptSerializer serializer, object request)
        {
            process.StandardInput.WriteLine(serializer.Serialize(request));
            process.StandardInput.Flush();
        }

        private static Dictionary<string, object> Response(Process process, int id, Stopwatch elapsed)
        {
            while (elapsed.ElapsedMilliseconds < 12000)
            {
                Task<string> read = process.StandardOutput.ReadLineAsync();
                if (!read.Wait(Math.Max(1, 12000 - (int)elapsed.ElapsedMilliseconds))) throw new TimeoutException();
                if (read.Result == null) return null;
                var message = Json.Parse(read.Result);
                if (Object.Equals(Json.Get(message, "id"), id)) return Json.Map(message, "result");
            }
            throw new TimeoutException();
        }

        private static string FindExecutable()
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

        internal static UsageSnapshot Parse(Dictionary<string, object> limits, Dictionary<string, object> history, DateTime now)
        {
            var output = new UsageSnapshot { CheckedAt = now };
            var buckets = Json.Map(limits, "rateLimitsByLimitId");
            var single = Json.Map(limits, "rateLimits");
            IEnumerable<Dictionary<string, object>> values = buckets != null && buckets.Count > 0
                ? buckets.Values.OfType<Dictionary<string, object>>() : single == null
                    ? Enumerable.Empty<Dictionary<string, object>>() : new[] { single };
            var windows = new List<Allowance>();
            foreach (var bucket in values)
            {
                var label = Json.Text(bucket, "limitName");
                if (label == "") label = Json.Text(bucket, "limitId");
                foreach (var key in new[] { "primary", "secondary" })
                {
                    var window = Json.Map(bucket, key);
                    var minutes = Integer(window, "windowDurationMins");
                    double used;
                    if (!minutes.HasValue || minutes <= 0 || minutes > Int32.MaxValue ||
                        !Double.TryParse(Convert.ToString(Json.Get(window, "usedPercent"), CultureInfo.InvariantCulture),
                            NumberStyles.Float, CultureInfo.InvariantCulture, out used) || Double.IsNaN(used) || Double.IsInfinity(used)) continue;
                    windows.Add(new Allowance { Name = label, Minutes = (int)minutes.Value, Used = Math.Max(0, Math.Min(100, used)),
                        Reset = Timestamp(Integer(window, "resetsAt")) });
                }
            }
            output.Windows = windows.OrderBy(item => item.Minutes).ThenBy(item => item.Name).ToArray();
            var resets = Json.Map(limits, "rateLimitResetCredits");
            var count = Integer(resets, "availableCount");
            if (count.HasValue && count >= 0 && count <= Int32.MaxValue) output.SavedResets = (int)count.Value;
            var credits = (Json.Get(resets, "credits") as object[] ?? new object[0])
                .OfType<Dictionary<string, object>>().Where(row => Json.Text(row, "status") == "available").ToArray();
            output.CreditExpiries = credits.Select(row => Timestamp(Integer(row, "expiresAt")))
                .Where(date => !date.HasValue || date.Value > now).OrderBy(date => date ?? DateTime.MaxValue).ToArray();
            var future = output.CreditExpiries.Where(date => date.HasValue).ToArray();
            output.EarliestExpiry = future.Length == 0 ? null : future.Min();
            output.ExpiryDetailsIncomplete = output.SavedResets.HasValue && output.SavedResets > future.Length;
            var today = now.ToLocalTime().Date;
            var daily = new Dictionary<DateTime, long>();
            foreach (var row in (Json.Get(history, "dailyUsageBuckets") as object[] ?? new object[0]).OfType<Dictionary<string, object>>())
            {
                DateTime date;
                var tokens = Integer(row, "tokens");
                if (tokens.HasValue && tokens >= 0 && DateTime.TryParseExact(Json.Text(row, "startDate"), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) daily[date] = tokens.Value;
            }
            var eligible = daily.Keys.Where(day => day <= today && day >= today.AddDays(-7)).ToArray();
            if (eligible.Length > 0)
            {
                var end = eligible.Max();
                output.LatestUsageDay = end;
                output.DailyTokens = daily[end];
                var week = daily.Where(entry => entry.Key <= end && entry.Key > end.AddDays(-7)).Select(entry => entry.Value).ToArray();
                var total = week.Sum(value => (decimal)value);
                output.UsageDays = week.Length;
                if (total <= Int64.MaxValue) output.WeeklyTokens = (long)total;
            }
            return output;
        }

        private static long? Integer(Dictionary<string, object> row, string key)
        {
            long value;
            return Int64.TryParse(Convert.ToString(Json.Get(row, key), CultureInfo.InvariantCulture), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value) ? (long?)value : null;
        }

        private static DateTime? Timestamp(long? value)
        {
            if (!value.HasValue || value <= 0 || value > 253402300799L) return null;
            return Epoch.AddSeconds(value.Value);
        }
    }
}
