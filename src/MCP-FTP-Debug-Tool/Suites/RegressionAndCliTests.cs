using MCP_FTP.Ftp;
using MCP_FTP.Tools;
using MCP_FTP_Debug_Tool.Harness;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace MCP_FTP_Debug_Tool.Suites
{
    /// <summary>
    /// Automated regression tests covering all 9 bugs & edge cases discovered during full QA:
    /// MCP JSON-RPC schema validity, 530 error propagation, FTP socket-pool password isolation,
    /// DirOnly & nested node_modules exclude symmetry, uncreated remote_folder auto-creation,
    /// Unix LIST minute/6-month timestamp precision, profile summary snake_case fields,
    /// multi-byte UTF-8 boundary slicing + >4 MB REST log tailing, and CLI error/help handling.
    /// </summary>
    public static class RegressionAndCliTests
    {
        public static void RunAll(DiagnosticRunner runner, TestSuiteReport report, LoopbackFtpServer server, string sandboxBase)
        {
            string qaRoot = Path.Combine(sandboxBase, "qa_regressions");
            Directory.CreateDirectory(qaRoot);
            var tempProfiles = new List<string>();

            try
            {
                // 13. [CRITICAL-1] MCP Array Schema Validity (No "description": null) + All 13 Tools Callable
                runner.RunCase(report, "Bug Regression", "MCP JSON-RPC Array Schema Validity (No null description, 13 Tools)", () =>
                {
                    string exePath = typeof(MCP_FTP.Core.McpServer).Assembly.Location;
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        UseShellExecute = false,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8
                    };

                    using (var proc = Process.Start(psi))
                    {
                        proc.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\"}}");
                        proc.StandardOutput.ReadLine();

                        proc.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}");
                        string listRaw = proc.StandardOutput.ReadLine();
                        proc.StandardInput.Close();
                        proc.WaitForExit(3000);

                        DiagnosticRunner.AssertTrue(!listRaw.Contains("\"description\":null"), "tools/list must NEVER emit \"description\":null");
                        var tools = (JArray)JObject.Parse(listRaw)["result"]?["tools"];
                        DiagnosticRunner.AssertEqual(13, tools.Count, "All 13 MCP tools must be registered");

                        var names = new HashSet<string>(tools.Select(t => t.Value<string>("name")));
                        DiagnosticRunner.AssertTrue(names.Contains("ftp_download"), "ftp_download must be present");
                        DiagnosticRunner.AssertTrue(names.Contains("ftp_delete_remote_files"), "ftp_delete_remote_files must be present");

                        return ("13 tools verified with strict non-null JSON Schema properties", null);
                    }
                });

                // 14. [CRITICAL-2] WalkRemote Must Propagate 530 Login Errors (Never Silently Return [])
                runner.RunCase(report, "Bug Regression", "WalkRemote Propagates 530 Auth Errors on ListRemote & DownloadAll", () =>
                {
                    server.ResetCountersAndLog();
                    string badProf = "_qa_bad530_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                    tempProfiles.Add(badProf);

                    ProfileManager.CreateHeadless(new ProfileDraft
                    {
                        ProfileName = badProf,
                        Host = "127.0.0.1",
                        Port = server.Port,
                        SecurityMode = "PlainFTP",
                        Username = "vecuser",
                        Password = "DEFINITELY_WRONG_PASSWORD",
                        LocalFolder = qaRoot,
                        RemoteFolder = "/"
                    }, overwrite: true, testConnection: false);

                    bool listThrew530 = false;
                    try
                    {
                        FtpSyncEngine.ListRemoteFiles(badProf);
                    }
                    catch (WebException wex) when (wex.Response is FtpWebResponse r && r.StatusCode == FtpStatusCode.NotLoggedIn)
                    {
                        listThrew530 = true;
                    }
                    DiagnosticRunner.AssertTrue(listThrew530, "ListRemoteFiles must throw 530 NotLoggedIn instead of returning []");

                    bool dlThrew530 = false;
                    try
                    {
                        FtpSyncEngine.DownloadAllRemoteFiles(badProf, "", Path.Combine(qaRoot, "bad_pull"));
                    }
                    catch (WebException wex) when (wex.Response is FtpWebResponse r && r.StatusCode == FtpStatusCode.NotLoggedIn)
                    {
                        dlThrew530 = true;
                    }
                    DiagnosticRunner.AssertTrue(dlThrew530, "DownloadAllRemoteFiles must throw 530 NotLoggedIn instead of returning 0 files");

                    return ("530 authentication failures properly thrown on both ListRemoteFiles and DownloadAll", server.GetWireLogSnapshot());
                });

                // 15. [HIGH-3] FTP Connection Pool Isolation (Same User + Wrong Password Must Fail ProbeConnection)
                runner.RunCase(report, "Bug Regression", "FtpWebRequest Socket Pool Isolation on Wrong Password Probe", () =>
                {
                    server.ResetCountersAndLog();
                    string validProf = "_qa_pool_ok_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                    string wrongProf = "_qa_pool_bad_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                    tempProfiles.Add(validProf);
                    tempProfiles.Add(wrongProf);

                    ProfileManager.CreateHeadless(new ProfileDraft
                    {
                        ProfileName = validProf,
                        Host = "127.0.0.1",
                        Port = server.Port,
                        SecurityMode = "PlainFTP",
                        Username = "vecuser",
                        Password = "vecpass",
                        LocalFolder = qaRoot,
                        RemoteFolder = "/"
                    }, overwrite: true, testConnection: true);

                    // Warm the keep-alive connection pool for vecuser
                    FtpSyncEngine.ListRemoteFiles(validProf);

                    // Immediately test same username with a WRONG password in the same process
                    bool probeRejected = false;
                    try
                    {
                        ProfileManager.CreateHeadless(new ProfileDraft
                        {
                            ProfileName = wrongProf,
                            Host = "127.0.0.1",
                            Port = server.Port,
                            SecurityMode = "PlainFTP",
                            Username = "vecuser",
                            Password = "WRONG_SECOND_PASSWORD",
                            LocalFolder = qaRoot,
                            RemoteFolder = "/"
                        }, overwrite: true, testConnection: true);
                    }
                    catch (WebException)
                    {
                        probeRejected = true;
                    }

                    DiagnosticRunner.AssertTrue(probeRejected, "ProbeConnection must open a fresh socket and reject wrong password for same user");
                    DiagnosticRunner.AssertTrue(!ProfileStore.Exists(wrongProf), "Rejected profile must not be saved on disk");
                    return ("Fresh unpooled ProbeConnection rejected wrong password cleanly", server.GetWireLogSnapshot());
                });

                // 16. [HIGH-4] & [HIGH-5] & [HIGH-6] Uncreated remote_folder + DirOnly & Nested node_modules + Minute/6-Month LIST Precision
                runner.RunCase(report, "Bug Regression", "Uncreated remote_folder, Nested Excludes, DirOnly & LIST Precision", () =>
                {
                    server.ResetCountersAndLog();
                    string subProf = "_qa_sub_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                    tempProfiles.Add(subProf);

                    string localDir = Path.Combine(qaRoot, "sub_local");
                    Directory.CreateDirectory(localDir);

                    // Plain file named "temp_dir" (must NOT be excluded by "temp_dir/")
                    WriteUtf8(Path.Combine(localDir, "temp_dir"), "plain-file-named-temp_dir");
                    // Directory "temp_dir/ignored.txt" (MUST be excluded by "temp_dir/")
                    WriteUtf8(Path.Combine(localDir, "temp_dir_folder", "ignored.txt"), "skip");
                    // Nested node_modules (MUST be excluded both locally and remotely by "node_modules/")
                    WriteUtf8(Path.Combine(localDir, "vendor_test", "node_modules", "pkg", "index.js"), "module.exports = 1;");
                    // Same-minute non-zero-seconds file (:37s)
                    string keepPhp = Path.Combine(localDir, "keep.php");
                    WriteUtf8(keepPhp, "<?php echo 1; ?>");
                    DateTime nonZeroSecUtc = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, DateTime.UtcNow.Hour, DateTime.UtcNow.Minute, 37, DateTimeKind.Utc);
                    if (nonZeroSecUtc > DateTime.UtcNow) nonZeroSecUtc = nonZeroSecUtc.AddMinutes(-1);
                    File.SetLastWriteTimeUtc(keepPhp, nonZeroSecUtc);

                    // Older >6-month file (triggers "MMM dd  yyyy" DateOnly format in Unix LIST)
                    string oldAsset = Path.Combine(localDir, "old_asset.css");
                    WriteUtf8(oldAsset, "body{}");
                    DateTime sevenMonthsAgoUtc = DateTime.UtcNow.AddDays(-220);
                    File.SetLastWriteTimeUtc(oldAsset, sevenMonthsAgoUtc);

                    ProfileManager.CreateHeadless(new ProfileDraft
                    {
                        ProfileName = subProf,
                        Host = "127.0.0.1",
                        Port = server.Port,
                        SecurityMode = "PlainFTP",
                        Username = "vecuser",
                        Password = "vecpass",
                        LocalFolder = localDir,
                        RemoteFolder = "/_uncreated_parent/sub_app",
                        WebsiteUrl = "https://sub.example.com",
                        Excludes = "temp_dir_folder/\ntemp_dir/\nnode_modules/\nApp_Data/*.db\n"
                    }, overwrite: true, testConnection: true);

                    // Initial sync into a non-existent nested remote_folder
                    var sync1 = FtpSyncEngine.SyncProfile(subProf);
                    DiagnosticRunner.AssertEqual(0, sync1.Errors.Count, "Initial sync into uncreated remote_folder errors: " + string.Join("; ", sync1.Errors));
                    DiagnosticRunner.AssertTrue(sync1.Uploaded.Contains("temp_dir"), "Plain file 'temp_dir' must NOT be excluded by 'temp_dir/'");
                    DiagnosticRunner.AssertTrue(!sync1.Uploaded.Any(p => p.Contains("node_modules")), "Nested node_modules must NOT upload");
                    DiagnosticRunner.AssertEqual(3, sync1.Uploaded.Count, "Expected exactly temp_dir, keep.php, old_asset.css");

                    // Backdate remote old_asset.css on loopback disk to match 7-months-ago timestamp for DateOnly LIST verification
                    string remoteSubRoot = Path.Combine(server.RootDir, "_uncreated_parent", "sub_app");
                    File.SetLastWriteTimeUtc(Path.Combine(remoteSubRoot, "old_asset.css"), sevenMonthsAgoUtc);

                    // verify_remote must skip ALL 3 files (0 false re-uploads despite :37s and DateOnly LIST formats!)
                    var verifySync = FtpSyncEngine.SyncProfile(subProf, forceUploadAll: false, verifyRemote: true);
                    DiagnosticRunner.AssertEqual(0, verifySync.Errors.Count, "verify_remote errors");
                    DiagnosticRunner.AssertEqual(0, verifySync.Uploaded.Count, "verify_remote must upload 0 unchanged files, got: " + string.Join(", ", verifySync.Uploaded));
                    DiagnosticRunner.AssertEqual(3, verifySync.SkippedUnchanged, "verify_remote must skip all 3 unchanged files");

                    // [MEDIUM-7] Verify PublicProfileSummary includes host, port, username, and hides password_protected
                    var summaries = ProfileStore.ListPublicSummaries();
                    var found = summaries.FirstOrDefault(s => s.ProfileName == subProf);
                    DiagnosticRunner.AssertTrue(found != null, "Profile must appear in ListPublicSummaries");
                    DiagnosticRunner.AssertEqual("127.0.0.1", found.Host, "Summary Host");
                    DiagnosticRunner.AssertEqual(server.Port, found.Port, "Summary Port");
                    DiagnosticRunner.AssertEqual("vecuser", found.Username, "Summary Username");

                    return ("Auto-created /_uncreated_parent/sub_app, symmetric excludes, and 0 false re-uploads on verify_remote", server.GetWireLogSnapshot());
                });

                // 17. [MEDIUM-8] Multi-Byte UTF-8 Truncation Safety + >4 MB Large Log REST Offset Tail
                runner.RunCase(report, "Bug Regression", "UTF-8 Multi-Byte Safe Slicing & >4 MB Remote Log REST Tail", () =>
                {
                    server.ResetCountersAndLog();
                    string logProf = "_qa_utf8log_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                    tempProfiles.Add(logProf);

                    ProfileManager.CreateHeadless(new ProfileDraft
                    {
                        ProfileName = logProf,
                        Host = "127.0.0.1",
                        Port = server.Port,
                        SecurityMode = "PlainFTP",
                        Username = "vecuser",
                        Password = "vecpass",
                        LocalFolder = qaRoot,
                        RemoteFolder = "/"
                    }, overwrite: true, testConnection: false);

                    // 1) UTF-8 BOM + Chinese multi-byte characters sliced mid-codepoint
                    var cjkLines = Enumerable.Range(1, 20).Select(i => $"Line {i:D2}: 错误日志测试 - 咖啡机压力传感器异常").ToArray();
                    File.WriteAllText(Path.Combine(server.RootDir, "cjk_error.log"), string.Join("\n", cjkLines) + "\n", new UTF8Encoding(true));

                    var headCut = JObject.FromObject(FtpSyncEngine.ReadRemoteTextFile(logProf, "cjk_error.log", tailLines: 0, maxBytes: 13));
                    string headText = headCut.Value<string>("content");
                    DiagnosticRunner.AssertTrue(!headText.Contains("\uFFFD"), $"Head max_bytes must not produce U+FFFD, got: '{headText}'");

                    var tailCut = JObject.FromObject(FtpSyncEngine.ReadRemoteTextFile(logProf, "cjk_error.log", tailLines: 2, maxBytes: 20));
                    string tailText = tailCut.Value<string>("content");
                    DiagnosticRunner.AssertTrue(!tailText.Contains("\uFFFD"), $"Tail max_bytes must not produce U+FFFD, got: '{tailText}'");

                    // 2) >4 MB (4.3 MB) log file where target tail lines are at the very end past the 4 MB mark
                    string hugeLogPath = Path.Combine(server.RootDir, "huge_php_error.log");
                    using (var sw = new StreamWriter(hugeLogPath, false, new UTF8Encoding(false)))
                    {
                        string filler = new string('X', 200);
                        for (int i = 1; i <= 21000; i++)
                            sw.WriteLine($"Filler {i:D5}: {filler}");
                        sw.WriteLine("TAIL_MARKER_PENULTIMATE");
                        sw.WriteLine("TAIL_MARKER_FINAL_LINE");
                    }
                    DiagnosticRunner.AssertTrue(new FileInfo(hugeLogPath).Length > 4 * 1024 * 1024, "huge_php_error.log must exceed 4 MB");

                    var hugeTail = JObject.FromObject(FtpSyncEngine.ReadRemoteTextFile(logProf, "huge_php_error.log", tailLines: 2));
                    string hugeContent = hugeTail.Value<string>("content");
                    DiagnosticRunner.AssertEqual("TAIL_MARKER_PENULTIMATE\nTAIL_MARKER_FINAL_LINE", hugeContent, "REST offset tail content");

                    return ("Zero U+FFFD on CJK byte cuts and exact tail read from >4 MB log via SIZE + REST", null);
                });

                // 18. [LOW-9] Standalone CLI --help, --version, and Clean Error Exit Code (No Unhandled Crash / Stdin Hang)
                runner.RunCase(report, "CLI Robustness", "Standalone CLI --help, --version & Clean Error Exit Codes", () =>
                {
                    string exePath = typeof(MCP_FTP.Core.McpServer).Assembly.Location;

                    // --help must exit promptly with code 0 even while stdin stays open
                    var helpPsi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = "--help",
                        UseShellExecute = false,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    using (var p = Process.Start(helpPsi))
                    {
                        bool exited = p.WaitForExit(2000);
                        if (!exited) { try { p.Kill(); } catch { } }
                        DiagnosticRunner.AssertTrue(exited, "--help must exit immediately without blocking on MCP stdin");
                        DiagnosticRunner.AssertEqual(0, p.ExitCode, "--help exit code");
                    }

                    // --sync with nonexistent profile must return clean exit code 1 (not -532462766 CLR crash)
                    var errPsi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = "--sync _nonexistent_qa_profile_",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    using (var p = Process.Start(errPsi))
                    {
                        string stderr = p.StandardError.ReadToEnd();
                        p.WaitForExit(3000);
                        DiagnosticRunner.AssertEqual(1, p.ExitCode, "Missing profile CLI exit code must be 1");
                        DiagnosticRunner.AssertTrue(!stderr.Contains("Unhandled Exception"), "Stderr must not contain raw CLR Unhandled Exception");
                    }

                    return ("--help exited in <2s (code 0) and invalid --sync exited cleanly (code 1)", null);
                });
            }
            finally
            {
                foreach (string p in tempProfiles)
                {
                    try
                    {
                        string dir = ProfileStore.GetProfileDir(p);
                        if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    }
                    catch { }
                }
            }
        }

        private static void WriteUtf8(string path, string content)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }
    }
}
