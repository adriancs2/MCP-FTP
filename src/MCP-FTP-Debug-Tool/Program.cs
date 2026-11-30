using MCP_FTP_Debug_Tool.Harness;
using MCP_FTP_Debug_Tool.Suites;
using MCP_FTP_Debug_Tool.UI;
using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Windows.Forms;

namespace MCP_FTP_Debug_Tool
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            ServicePointManager.ServerCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true;

            if (args == null || args.Length == 0 || (args.Length == 1 && args[0].Equals("--ui", StringComparison.OrdinalIgnoreCase)))
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new DebugMainForm());
                return 0;
            }

            bool runOffline = false;
            string liveProfile = null;
            string profilesDir = Directory.Exists(@"C:\tools\mcp-ftp\profiles")
                ? @"C:\tools\mcp-ftp\profiles"
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "profiles");
            string reportPath = null;
            bool jsonOut = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--offline" || a == "--run-all")
                {
                    runOffline = true;
                }
                else if (a == "--live" && i + 1 < args.Length)
                {
                    liveProfile = args[++i];
                }
                else if (a == "--profiles-dir" && i + 1 < args.Length)
                {
                    profilesDir = args[++i];
                }
                else if (a == "--report" && i + 1 < args.Length)
                {
                    reportPath = args[++i];
                }
                else if (a == "--json")
                {
                    jsonOut = true;
                }
            }

            if (!runOffline && string.IsNullOrWhiteSpace(liveProfile))
                runOffline = true;

            var suite = new TestSuiteReport
            {
                Mode = !string.IsNullOrWhiteSpace(liveProfile) && runOffline
                    ? "offline_and_live"
                    : (!string.IsNullOrWhiteSpace(liveProfile) ? "live_sandbox" : "offline_loopback_and_unit"),
                TargetProfile = liveProfile
            };

            var runner = new DiagnosticRunner(line =>
            {
                if (!jsonOut) Console.WriteLine(line);
            });

            var sw = Stopwatch.StartNew();
            if (runOffline)
            {
                CoreAndSyncTests.RunAll(runner, suite);
            }

            if (!string.IsNullOrWhiteSpace(liveProfile))
            {
                LiveProfileTests.RunLiveSandbox(runner, suite, profilesDir, liveProfile);
            }

            sw.Stop();
            suite.FinishedUtc = DateTime.UtcNow;
            suite.DurationMs = sw.ElapsedMilliseconds;
            string savedReport = DiagnosticRunner.WriteMarkdownReport(suite, reportPath);

            if (jsonOut)
            {
                Console.WriteLine(JsonConvert.SerializeObject(suite, Formatting.Indented));
            }
            else
            {
                Console.WriteLine();
                Console.WriteLine($"Summary: {suite.Passed}/{suite.Total} passed, {suite.Failed} failed in {suite.DurationMs} ms");
                Console.WriteLine($"Report : {savedReport}");
            }

            return suite.Failed == 0 ? 0 : 1;
        }
    }
}
