using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace MCP_FTP_Debug_Tool.Harness
{
    public class TestCaseResult
    {
        [JsonProperty("category")]
        public string Category { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("passed")]
        public bool Passed { get; set; }

        [JsonProperty("duration_ms")]
        public long DurationMs { get; set; }

        [JsonProperty("details")]
        public string Details { get; set; }

        [JsonProperty("error")]
        public string Error { get; set; }

        [JsonProperty("wire_trace")]
        public List<string> WireTrace { get; set; } = new List<string>();
    }

    public class TestSuiteReport
    {
        [JsonProperty("started_utc")]
        public DateTime StartedUtc { get; set; } = DateTime.UtcNow;

        [JsonProperty("finished_utc")]
        public DateTime FinishedUtc { get; set; }

        [JsonProperty("duration_ms")]
        public long DurationMs { get; set; }

        [JsonProperty("mode")]
        public string Mode { get; set; }

        [JsonProperty("target_profile")]
        public string TargetProfile { get; set; }

        [JsonProperty("total")]
        public int Total => Results.Count;

        [JsonProperty("passed")]
        public int Passed => Results.Count(r => r.Passed);

        [JsonProperty("failed")]
        public int Failed => Results.Count(r => !r.Passed);

        [JsonProperty("report_path")]
        public string ReportPath { get; set; }

        [JsonProperty("results")]
        public List<TestCaseResult> Results { get; set; } = new List<TestCaseResult>();
    }

    public class DiagnosticRunner
    {
        private readonly Action<string> _onLog;

        public DiagnosticRunner(Action<string> onLog = null)
        {
            _onLog = onLog;
        }

        public void Log(string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
            _onLog?.Invoke(line);
        }

        public void RunCase(TestSuiteReport suite, string category, string name, Func<(string Details, List<string> Trace)> action)
        {
            Log($"RUN  [{category}] {name} ...");
            var sw = Stopwatch.StartNew();
            var res = new TestCaseResult
            {
                Category = category,
                Name = name
            };

            try
            {
                var outcome = action();
                sw.Stop();
                res.Passed = true;
                res.DurationMs = sw.ElapsedMilliseconds;
                res.Details = outcome.Details ?? "OK";
                if (outcome.Trace != null)
                    res.WireTrace.AddRange(outcome.Trace);

                Log($"PASS [{category}] {name} ({res.DurationMs} ms) - {res.Details}");
            }
            catch (Exception ex)
            {
                sw.Stop();
                res.Passed = false;
                res.DurationMs = sw.ElapsedMilliseconds;
                res.Error = ex.ToString();
                Log($"FAIL [{category}] {name} ({res.DurationMs} ms) - {ex.Message}");
            }

            suite.Results.Add(res);
        }

        public static void AssertTrue(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("Assertion failed: " + message);
        }

        public static void AssertEqual<T>(T expected, T actual, string label)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new InvalidOperationException($"{label}: expected '{expected}', got '{actual}'.");
        }

        public static string WriteMarkdownReport(TestSuiteReport report, string customPath = null)
        {
            string outPath = customPath;
            if (string.IsNullOrWhiteSpace(outPath))
            {
                string reportsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reports");
                if (!Directory.Exists(reportsDir))
                    Directory.CreateDirectory(reportsDir);
                outPath = Path.Combine(reportsDir, $"mcp_ftp_debug_{DateTime.Now:yyyyMMdd_HHmmss}.md");
            }
            else
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
            }

            var sb = new StringBuilder();
            sb.AppendLine("# MCP-FTP Diagnostic & Bug Detection Report");
            sb.AppendLine();
            sb.AppendLine($"- **Generated (Local)**: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"- **Mode**: `{report.Mode}`");
            if (!string.IsNullOrEmpty(report.TargetProfile))
                sb.AppendLine($"- **Target Profile**: `{report.TargetProfile}`");
            sb.AppendLine($"- **Summary**: **{report.Passed} / {report.Total} Passed**, **{report.Failed} Failed** ({report.DurationMs} ms)");
            sb.AppendLine();
            sb.AppendLine("## Test Matrix");
            sb.AppendLine();
            sb.AppendLine("| Status | Category | Test Case | Duration | Details |");
            sb.AppendLine("| :--- | :--- | :--- | ---: | :--- |");
            foreach (var r in report.Results)
            {
                string status = r.Passed ? "PASS" : "FAIL";
                string detail = r.Passed
                    ? (r.Details ?? "").Replace("|", "\\|")
                    : ("ERROR: " + (r.Error ?? "").Split('\n')[0].Trim()).Replace("|", "\\|");
                sb.AppendLine($"| **{status}** | {r.Category} | {r.Name} | {r.DurationMs} ms | {detail} |");
            }

            var failures = report.Results.Where(r => !r.Passed).ToList();
            if (failures.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Failure Diagnostics");
                foreach (var f in failures)
                {
                    sb.AppendLine();
                    sb.AppendLine($"### [FAIL] {f.Category} - {f.Name}");
                    sb.AppendLine("```text");
                    sb.AppendLine(f.Error);
                    sb.AppendLine("```");
                    if (f.WireTrace.Count > 0)
                    {
                        sb.AppendLine("#### FTP Wire Trace");
                        sb.AppendLine("```text");
                        foreach (string line in f.WireTrace)
                            sb.AppendLine(line);
                        sb.AppendLine("```");
                    }
                }
            }

            var tracedPasses = report.Results.Where(r => r.Passed && r.WireTrace.Count > 0).ToList();
            if (tracedPasses.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## FTP Wire Protocol Traces");
                foreach (var t in tracedPasses)
                {
                    sb.AppendLine();
                    sb.AppendLine($"### {t.Category} - {t.Name}");
                    sb.AppendLine("```text");
                    foreach (string line in t.WireTrace)
                        sb.AppendLine(line);
                    sb.AppendLine("```");
                }
            }

            File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
            report.ReportPath = outPath;
            return outPath;
        }
    }
}
