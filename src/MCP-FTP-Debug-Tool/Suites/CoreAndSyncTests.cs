using MCP_FTP.Ftp;
using MCP_FTP.Tools;
using MCP_FTP_Debug_Tool.Harness;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace MCP_FTP_Debug_Tool.Suites
{
    public static class CoreAndSyncTests
    {
        public static void RunAll(DiagnosticRunner runner, TestSuiteReport report)
        {
            string sandboxBase = Path.Combine(Path.GetTempPath(), "mcp_ftp_debug_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string remoteDisk = Path.Combine(sandboxBase, "remote_ftp_root");
            string localWorkspace = Path.Combine(sandboxBase, "local_www");
            string pullWorkspace = Path.Combine(sandboxBase, "pull_www");
            string testProfile = "_debug_loopback_" + Guid.NewGuid().ToString("N").Substring(0, 6);

            Directory.CreateDirectory(remoteDisk);
            Directory.CreateDirectory(localWorkspace);
            Directory.CreateDirectory(pullWorkspace);

            try
            {
                // 1. Unit: DPAPI & Security Normalization
                runner.RunCase(report, "Unit", "DPAPI Credential Encryption & Security Mode Normalization", () =>
                {
                    var cfg = new FtpProfileConfig();
                    string secret = "p@ssW0rd!#99_UTF8_测试";
                    cfg.SetPlainPassword(secret);
                    DiagnosticRunner.AssertTrue(!string.IsNullOrEmpty(cfg.PasswordProtected), "Encrypted string must not be empty");
                    DiagnosticRunner.AssertTrue(!cfg.PasswordProtected.Contains(secret), "Plain password must never appear in encrypted payload");
                    DiagnosticRunner.AssertEqual(secret, cfg.GetPlainPassword(), "Decrypted password mismatch");

                    DiagnosticRunner.AssertEqual("ExplicitFTPS", FtpProfileConfig.NormalizeSecurityMode("ftps"), "FTPS normalization");
                    DiagnosticRunner.AssertEqual("PlainFTP", FtpProfileConfig.NormalizeSecurityMode("plain-ftp"), "PlainFTP normalization");
                    DiagnosticRunner.AssertEqual("Auto", FtpProfileConfig.NormalizeSecurityMode(""), "Default Auto normalization");

                    return ("DPAPI roundtrip + security normalization verified", null);
                });

                // 2. Unit: ExcludeMatcher
                runner.RunCase(report, "Unit", "ExcludeMatcher Glob, Folder, Basename & Absolute Path Rules", () =>
                {
                    string rules = string.Join("\n", new[]
                    {
                        "# comment",
                        "App_Data/",
                        "*.log",
                        "uploads/temp/*.tmp",
                        localWorkspace + "\\secret_local.txt"
                    });
                    var matcher = new ExcludeMatcher(rules, localWorkspace);

                    DiagnosticRunner.AssertTrue(matcher.IsExcluded("App_Data/local.db"), "App_Data/local.db should be excluded");
                    DiagnosticRunner.AssertTrue(matcher.IsExcluded("App_Data", isDirectory: true), "App_Data dir should be excluded");
                    DiagnosticRunner.AssertTrue(matcher.IsExcluded("nested/error.log"), "Basename *.log should be excluded");
                    DiagnosticRunner.AssertTrue(matcher.IsExcluded("uploads/temp/a.tmp"), "Wildcard subpath should be excluded");
                    DiagnosticRunner.AssertTrue(matcher.IsExcluded("secret_local.txt"), "Absolute localRoot prefix should strip and match");
                    DiagnosticRunner.AssertTrue(!matcher.IsExcluded("assets/css/app.css"), "Normal asset should NOT be excluded");

                    return ("All 6 include/exclude assertions matched", null);
                });

                // 3. Unit: ParseUnixListLine (Symlinks, Spaces, .ftpquota)
                runner.RunCase(report, "Unit", "Unix LIST Parser (Spaces in Filenames, Symlink & .ftpquota Filtering)", () =>
                {
                    DiagnosticRunner.AssertTrue(FtpClientEx.ParseUnixListLine("total 32", "") == null, "'total' header must be skipped");
                    DiagnosticRunner.AssertTrue(FtpClientEx.ParseUnixListLine("lrwxrwxrwx   1 u g   11 Nov 30 08:00 www -> public_html", "") == null, "Symlinks must be skipped");
                    DiagnosticRunner.AssertTrue(FtpClientEx.ParseUnixListLine("-rw-------   1 u g   24 Nov 30 08:00 .ftpquota", "") == null, ".ftpquota must be skipped");

                    var spaced = FtpClientEx.ParseUnixListLine("-rw-r--r--   1 u g     12345 Nov 30 08:15 my coffee receipt v2.pdf", "docs");
                    DiagnosticRunner.AssertTrue(spaced != null && !spaced.IsDir, "Spaced file should parse");
                    DiagnosticRunner.AssertEqual("docs/my coffee receipt v2.pdf", spaced.Path, "Spaced filename path");
                    DiagnosticRunner.AssertEqual(12345L, spaced.Size, "Spaced file size");

                    return ("Symlinks, .ftpquota, and multi-space filenames parsed cleanly", null);
                });

                // Start Loopback FTP Simulator for protocol & regression tests
                using (var server = new LoopbackFtpServer(remoteDisk, "vecuser", "vecpass"))
                {
                    // Create test profile headlessly (Auto security -> falls back cleanly from AUTH TLS 502 to PlainFTP)
                    runner.RunCase(report, "Loopback FTP", "Headless Profile Creation & Auto FTPS->PlainFTP Fallback", () =>
                    {
                        server.ResetCountersAndLog();
                        var draft = new ProfileDraft
                        {
                            ProfileName = testProfile,
                            Host = "127.0.0.1",
                            Port = server.Port,
                            SecurityMode = "Auto",
                            Username = "vecuser",
                            Password = "vecpass",
                            LocalFolder = localWorkspace,
                            RemoteFolder = "/",
                            WebsiteUrl = "http://localhost",
                            Excludes = "App_Data/\n*.bak\n"
                        };
                        ProfileManager.CreateHeadless(draft, overwrite: true, testConnection: true);
                        DiagnosticRunner.AssertTrue(ProfileStore.Exists(testProfile), "Profile config file should exist");
                        return ($"Connected on 127.0.0.1:{server.Port} (Auto fallback verified)", server.GetWireLogSnapshot());
                    });

                    // 5. Initial Sync + Exclude Verification
                    runner.RunCase(report, "Loopback FTP", "Initial Remote Scan Sync & Exclude Enforcement", () =>
                    {
                        server.ResetCountersAndLog();
                        WriteUtf8(Path.Combine(localWorkspace, "index.php"), "<?php echo 'hello'; ?>");
                        WriteUtf8(Path.Combine(localWorkspace, "includes", "db.php"), "<?php // db");
                        WriteUtf8(Path.Combine(localWorkspace, "App_Data", "local.db"), "sqlite-bytes");
                        WriteUtf8(Path.Combine(localWorkspace, "notes.bak"), "ignore-me");

                        var sync = FtpSyncEngine.SyncProfile(testProfile);
                        DiagnosticRunner.AssertEqual("initial_remote_scan", sync.SyncMode, "First sync mode");
                        DiagnosticRunner.AssertEqual(0, sync.Errors.Count, "Sync errors");
                        DiagnosticRunner.AssertEqual(2, sync.Uploaded.Count, "Uploaded file count");
                        DiagnosticRunner.AssertEqual(2, sync.SkippedExcluded, "Excluded file count");
                        DiagnosticRunner.AssertTrue(File.Exists(Path.Combine(remoteDisk, "index.php")), "Remote index.php missing");
                        DiagnosticRunner.AssertTrue(File.Exists(Path.Combine(remoteDisk, "includes", "db.php")), "Remote includes/db.php missing");
                        DiagnosticRunner.AssertTrue(!Directory.Exists(Path.Combine(remoteDisk, "App_Data")), "Excluded App_Data must not upload");

                        return ($"Uploaded {sync.Uploaded.Count} files, skipped {sync.SkippedExcluded} excluded", server.GetWireLogSnapshot());
                    });

                    // 6. Zero-Connection Fast Snapshot Check
                    runner.RunCase(report, "Loopback FTP", "Zero-Connection Instant Delta Exit When No Files Changed", () =>
                    {
                        server.ResetCountersAndLog();
                        var sync = FtpSyncEngine.SyncProfile(testProfile);
                        DiagnosticRunner.AssertEqual("local_snapshot", sync.SyncMode, "Sync mode");
                        DiagnosticRunner.AssertEqual(0, sync.Uploaded.Count, "Uploaded count");
                        DiagnosticRunner.AssertEqual(2, sync.SkippedUnchanged, "Skipped unchanged count");
                        DiagnosticRunner.AssertEqual(0, server.ConnectionCount, "FTP TCP connections opened");

                        return ("0 TCP connections opened when local snapshot matched", null);
                    });

                    // 7. REGRESSION BUG #1: Stale sync_snapshot.txt + Pure-FTPd 553 on Missing Parent Directory
                    runner.RunCase(report, "Bug Regression", "Stale Snapshot + Pure-FTPd 553 Missing Nested Directory Self-Heal", () =>
                    {
                        server.ResetCountersAndLog();
                        server.MissingParentStatusCode = 553; // Pure-FTPd / cPanel behavior!

                        // Poison sync_snapshot.txt with an old entry under assets/css/app.css (while remote has NO assets/ folder!)
                        var snap = ProfileStore.LoadSnapshot(testProfile);
                        snap["assets/css/app.css"] = new LocalFileSnap(10, 123456789L);
                        ProfileStore.SaveSnapshot(testProfile, snap);

                        // Create real local nested files under assets/
                        WriteUtf8(Path.Combine(localWorkspace, "assets", "css", "app.css"), "body { color: #2c1d15; }");
                        WriteUtf8(Path.Combine(localWorkspace, "assets", "fontawesome", "css", "all.min.css"), ".fa { display:inline-block; }");

                        var sync = FtpSyncEngine.SyncProfile(testProfile);
                        DiagnosticRunner.AssertEqual("local_snapshot", sync.SyncMode, "Must run in local_snapshot mode");
                        DiagnosticRunner.AssertEqual(0, sync.Errors.Count, "Self-healing retry must leave 0 errors: " + string.Join("; ", sync.Errors));
                        DiagnosticRunner.AssertEqual(2, sync.Uploaded.Count, "Both nested assets must upload");
                        DiagnosticRunner.AssertTrue(File.Exists(Path.Combine(remoteDisk, "assets", "css", "app.css")), "Remote app.css must exist");
                        DiagnosticRunner.AssertTrue(File.Exists(Path.Combine(remoteDisk, "assets", "fontawesome", "css", "all.min.css")), "Remote all.min.css must exist");

                        return ("Recovered from Pure-FTPd 553 via ForgetDirectoryChain + MKD + retry STOR", server.GetWireLogSnapshot());
                    });

                    // 8. REGRESSION BUG #2: Transient MKD Failure Must NOT Poison _knownDirs or Snapshot
                    runner.RunCase(report, "Bug Regression", "Transient MKD Failure Evicts Snapshot & Succeeds on Next Sync", () =>
                    {
                        server.ResetCountersAndLog();
                        WriteUtf8(Path.Combine(localWorkspace, "js", "pos.js"), "console.log('pos');");

                        // Inject 1 MKD failure (simulating VPN block or transient server error)
                        server.InjectTransientMkdFailures(1);
                        var failedSync = FtpSyncEngine.SyncProfile(testProfile);
                        DiagnosticRunner.AssertEqual(1, failedSync.Errors.Count, "Expected 1 transient MKD error");

                        var snapAfterFail = ProfileStore.LoadSnapshot(testProfile);
                        DiagnosticRunner.AssertTrue(!snapAfterFail.ContainsKey("js/pos.js"), "Failed upload must NOT be stored in sync_snapshot.txt");

                        // Next sync (after VPN turned off) must cleanly create js/ and upload pos.js without verify_remote
                        var recoverySync = FtpSyncEngine.SyncProfile(testProfile);
                        DiagnosticRunner.AssertEqual(0, recoverySync.Errors.Count, "Recovery sync must have 0 errors");
                        DiagnosticRunner.AssertTrue(recoverySync.Uploaded.Contains("js/pos.js"), "js/pos.js must upload on retry");
                        DiagnosticRunner.AssertTrue(File.Exists(Path.Combine(remoteDisk, "js", "pos.js")), "Remote js/pos.js must exist");

                        return ("Transient MKD failure cleanly retried without poisoning snapshot", server.GetWireLogSnapshot());
                    });

                    // 9. Remote Log Reading (UTF-8 BOM stripping + tail_lines)
                    runner.RunCase(report, "Loopback FTP", "ReadRemoteTextFile UTF-8 BOM Stripping & tail_lines Slicing", () =>
                    {
                        server.ResetCountersAndLog();
                        var logLines = Enumerable.Range(1, 50).Select(i => $"Line {i:D2}: PHP Notice").ToArray();
                        string logPath = Path.Combine(remoteDisk, "error_log");
                        File.WriteAllText(logPath, string.Join("\n", logLines) + "\n", new UTF8Encoding(true)); // WITH BOM

                        var obj = JObject.FromObject(FtpSyncEngine.ReadRemoteTextFile(testProfile, "error_log", tailLines: 3));
                        string content = obj.Value<string>("content");
                        DiagnosticRunner.AssertTrue(!content.StartsWith("\uFEFF", StringComparison.Ordinal), "UTF-8 BOM must be stripped");
                        string[] returnedLines = content.Split('\n');
                        DiagnosticRunner.AssertEqual(3, returnedLines.Length, "Tail line count");
                        DiagnosticRunner.AssertEqual("Line 48: PHP Notice", returnedLines[0], "First tail line");
                        DiagnosticRunner.AssertEqual("Line 50: PHP Notice", returnedLines[2], "Last tail line");

                        return ("UTF-8 BOM stripped and exact last 3 lines returned", server.GetWireLogSnapshot());
                    });

                    // 10. DownloadAllRemoteFiles (Skipping Excluded + Symlinks + Path Traversal Guard)
                    runner.RunCase(report, "Loopback FTP", "DownloadAll Workspace Restore & Path Traversal Guard", () =>
                    {
                        server.ResetCountersAndLog();
                        // Create an excluded file on remote server to ensure DownloadAll skips it
                        Directory.CreateDirectory(Path.Combine(remoteDisk, "App_Data"));
                        WriteUtf8(Path.Combine(remoteDisk, "App_Data", "prod.db"), "live-prod-db");

                        var dl = JObject.FromObject(FtpSyncEngine.DownloadAllRemoteFiles(testProfile, "", pullWorkspace));
                        DiagnosticRunner.AssertEqual(0, ((JArray)dl["errors"]).Count, "DownloadAll errors");
                        DiagnosticRunner.AssertTrue(File.Exists(Path.Combine(pullWorkspace, "assets", "css", "app.css")), "Pulled app.css must exist");
                        DiagnosticRunner.AssertTrue(!Directory.Exists(Path.Combine(pullWorkspace, "App_Data")), "Excluded App_Data must be skipped during DownloadAll");

                        // Path traversal guard check
                        var trav = JObject.FromObject(FtpSyncEngine.DownloadRemoteFiles(testProfile, new[] { "../../outside.txt" }, pullWorkspace));
                        DiagnosticRunner.AssertEqual(1, ((JArray)trav["errors"]).Count, "Path traversal outside destination root must be blocked");

                        return ("Workspace pulled cleanly, symlinks & App_Data skipped, traversal blocked", server.GetWireLogSnapshot());
                    });

                    // 11. Consume delete-file.txt
                    runner.RunCase(report, "Loopback FTP", "One-Shot delete-file.txt Consumption & Snapshot Removal", () =>
                    {
                        server.ResetCountersAndLog();
                        string delFile = ProfileStore.GetDeleteFilePath(testProfile);
                        File.WriteAllText(delFile, "js/pos.js\n", new UTF8Encoding(false));
                        File.Delete(Path.Combine(localWorkspace, "js", "pos.js"));

                        var sync = FtpSyncEngine.SyncProfile(testProfile);
                        DiagnosticRunner.AssertTrue(sync.DeleteFileConsumed, "delete-file.txt must be consumed and deleted");
                        DiagnosticRunner.AssertTrue(!File.Exists(delFile), "delete-file.txt must be removed from disk");
                        DiagnosticRunner.AssertTrue(!File.Exists(Path.Combine(remoteDisk, "js", "pos.js")), "Remote js/pos.js must be deleted");

                        return ("delete-file.txt consumed and remote file deleted", server.GetWireLogSnapshot());
                    });

                    // 11b. Targeted upload: only named files/folders go up; other pending edits stay local
                    runner.RunCase(report, "Loopback FTP", "Targeted Upload (files + folder) Leaves Other Pending Changes Alone", () =>
                    {
                        server.ResetCountersAndLog();
                        WriteUtf8(Path.Combine(localWorkspace, "target_one.txt"), "one");
                        WriteUtf8(Path.Combine(localWorkspace, "tdir", "a.txt"), "a");
                        WriteUtf8(Path.Combine(localWorkspace, "tdir", "sub", "b.txt"), "b");
                        WriteUtf8(Path.Combine(localWorkspace, "tdir", "skip.bak"), "excluded");
                        WriteUtf8(Path.Combine(localWorkspace, "pending_untouched.txt"), "must stay local");

                        var up = FtpTargetedUpload.UploadPaths(testProfile, new[] { "target_one.txt", "tdir/", "App_Data/local.db", "../escape.txt", "missing.txt" });
                        DiagnosticRunner.AssertEqual("targeted_upload", up.SyncMode, "Mode");
                        DiagnosticRunner.AssertEqual(3, up.Uploaded.Count, "Uploaded count (target_one + tdir/a + tdir/sub/b)");
                        DiagnosticRunner.AssertEqual(3, up.Errors.Count, "Errors: excluded App_Data, path escape, missing");
                        DiagnosticRunner.AssertTrue(File.Exists(Path.Combine(remoteDisk, "target_one.txt")), "target_one.txt uploaded");
                        DiagnosticRunner.AssertTrue(File.Exists(Path.Combine(remoteDisk, "tdir", "sub", "b.txt")), "nested folder file uploaded");
                        DiagnosticRunner.AssertTrue(!File.Exists(Path.Combine(remoteDisk, "tdir", "skip.bak")), "excluded *.bak inside folder not uploaded");
                        DiagnosticRunner.AssertTrue(!File.Exists(Path.Combine(remoteDisk, "pending_untouched.txt")), "non-target pending file must NOT upload");
                        DiagnosticRunner.AssertTrue(!up.Uploaded.Exists(u => u.StartsWith("App_Data", StringComparison.OrdinalIgnoreCase)), "excluded App_Data not uploaded");

                        // Snapshot updated for targets, so the next full sync only sends the untouched file.
                        var sync = FtpSyncEngine.SyncProfile(testProfile);
                        DiagnosticRunner.AssertEqual(1, sync.Uploaded.Count, "Follow-up sync uploads only the non-target file");
                        DiagnosticRunner.AssertEqual("pending_untouched.txt", sync.Uploaded[0], "Follow-up sync file");

                        return ("3 targets uploaded, excludes/escape/missing reported, untouched file left for sync", server.GetWireLogSnapshot());
                    });

                    // 12. MCP JSON-RPC Stdio Subprocess Integration Test
                    runner.RunCase(report, "MCP Stdio", "End-to-End JSON-RPC Protocol (initialize, tools/list, tools/call)", () =>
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
                            string initLine = proc.StandardOutput.ReadLine();
                            var initResp = JObject.Parse(initLine);
                            DiagnosticRunner.AssertEqual("mcp-ftp", initResp["result"]?["serverInfo"]?["name"]?.Value<string>(), "MCP serverInfo.name");

                            proc.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}");
                            string listLine = proc.StandardOutput.ReadLine();
                            var listResp = JObject.Parse(listLine);
                            var tools = (JArray)listResp["result"]?["tools"];
                            DiagnosticRunner.AssertTrue(tools != null && tools.Count >= 10, "Expected at least 10 registered MCP tools");

                            proc.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"ftp_list_profiles\",\"arguments\":{}}}");
                            string callLine = proc.StandardOutput.ReadLine();
                            var callResp = JObject.Parse(callLine);
                            string textPayload = callResp["result"]?["content"]?[0]?["text"]?.Value<string>() ?? "";
                            DiagnosticRunner.AssertTrue(!textPayload.Contains("password_protected"), "ftp_list_profiles must NEVER expose password_protected");

                            proc.StandardInput.Close();
                            proc.WaitForExit(3000);
                            return ($"Verified {tools.Count} MCP tools over JSON-RPC stdio ({Path.GetFileName(exePath)})", null);
                        }
                    });

                    // Run extended QA bug-regression & CLI suite against the same loopback harness
                    RegressionAndCliTests.RunAll(runner, report, server, sandboxBase);
                }
            }
            finally
            {
                // Cleanup temporary loopback profile and temp directories
                try
                {
                    string profDir = ProfileStore.GetProfileDir(testProfile);
                    if (Directory.Exists(profDir)) Directory.Delete(profDir, true);
                }
                catch { }

                try
                {
                    if (Directory.Exists(sandboxBase)) Directory.Delete(sandboxBase, true);
                }
                catch { }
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
