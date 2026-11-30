using MCP_FTP.Ftp;
using MCP_FTP.Tools;
using MCP_FTP_Debug_Tool.Harness;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace MCP_FTP_Debug_Tool.Suites
{
    /// <summary>
    /// Non-destructive live FTP/FTPS sandbox test suite.
    /// Clones a real profile's credentials into a temporary profile targeting an isolated
    /// remote subfolder (/_mcp_ftp_debug_&lt;id&gt;) and removes all remote sandbox files on exit.
    /// </summary>
    public static class LiveProfileTests
    {
        public static List<string> DiscoverExternalProfiles(string profilesRoot)
        {
            var names = new List<string>();
            if (string.IsNullOrWhiteSpace(profilesRoot) || !Directory.Exists(profilesRoot))
                return names;

            foreach (string dir in Directory.GetDirectories(profilesRoot))
            {
                if (File.Exists(Path.Combine(dir, "ftp_config.json")))
                    names.Add(Path.GetFileName(dir));
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        public static FtpProfileConfig LoadExternalProfile(string profilesRoot, string profileName)
        {
            string cfgPath = Path.Combine(profilesRoot, ProfileStore.SanitizeProfileName(profileName), "ftp_config.json");
            if (!File.Exists(cfgPath))
                throw new FileNotFoundException($"Profile config not found at: {cfgPath}");

            return JsonConvert.DeserializeObject<FtpProfileConfig>(File.ReadAllText(cfgPath, Encoding.UTF8));
        }

        public static void RunLiveSandbox(DiagnosticRunner runner, TestSuiteReport report, string profilesRoot, string sourceProfileName)
        {
            var srcCfg = LoadExternalProfile(profilesRoot, sourceProfileName);
            string runId = DateTime.UtcNow.ToString("HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 4);
            string baseRemote = (srcCfg.RemoteFolder ?? "/").Replace('\\', '/').Trim('/');
            string sandboxRemote = string.IsNullOrEmpty(baseRemote)
                ? $"/_mcp_ftp_debug_{runId}"
                : $"/{baseRemote}/_mcp_ftp_debug_{runId}";

            string tempLocal = Path.Combine(Path.GetTempPath(), "mcp_ftp_live_local_" + runId);
            string tempPull = Path.Combine(Path.GetTempPath(), "mcp_ftp_live_pull_" + runId);
            string tempProfileName = "_live_sandbox_" + runId;
            string wrongPassProfile = "_live_wrongpass_" + runId;

            Directory.CreateDirectory(tempLocal);
            Directory.CreateDirectory(tempPull);

            var sandboxCfg = new FtpProfileConfig
            {
                ProfileName = tempProfileName,
                Host = srcCfg.Host,
                Port = srcCfg.Port,
                Username = srcCfg.Username,
                PasswordProtected = srcCfg.PasswordProtected,
                SecurityMode = srcCfg.SecurityMode,
                LocalFolder = tempLocal,
                RemoteFolder = sandboxRemote,
                WebsiteUrl = srcCfg.WebsiteUrl
            };

            try
            {
                // Test 1: Save Sandbox Profile (WITHOUT manually pre-creating sandboxRemote on server!)
                runner.RunCase(report, "Live FTPS", $"Probe & Auto-Create Uncreated Sandbox ({sandboxRemote})", () =>
                {
                    var probeClient = new FtpClientEx(srcCfg);
                    probeClient.ProbeConnection();
                    ProfileStore.Save(sandboxCfg, "App_Data/*.db\nuploads/\nnode_modules/\ntemp_dir/\n");
                    return ($"Verified {probeClient.EffectiveSecurityMode} on {srcCfg.Host}:{srcCfg.Port}", null);
                });

                // Test 2: Live Initial Sync (Auto-creates sandboxRemote + Enforces Symmetric Excludes & DirOnly)
                runner.RunCase(report, "Live FTPS", "Initial Sync (Uncreated Remote Root + Symmetric Excludes + Double-Space File)", () =>
                {
                    WriteFileUtf8(Path.Combine(tempLocal, "probe.txt"), "MCP-FTP live probe " + runId);
                    WriteFileUtf8(Path.Combine(tempLocal, "temp_dir"), "plain file named temp_dir");
                    WriteFileUtf8(Path.Combine(tempLocal, "sub", "spaced  file.txt"), "nested double space");
                    WriteFileUtf8(Path.Combine(tempLocal, "App_Data", ".htaccess"), "Require all denied");
                    WriteFileUtf8(Path.Combine(tempLocal, "App_Data", "local.db"), "must-not-upload");
                    WriteFileUtf8(Path.Combine(tempLocal, "vendor_test", "node_modules", "pkg", "index.js"), "must-not-upload");

                    var sync = FtpSyncEngine.SyncProfile(tempProfileName);
                    DiagnosticRunner.AssertEqual(0, sync.Errors.Count, "Live initial sync errors: " + string.Join("; ", sync.Errors));
                    DiagnosticRunner.AssertEqual(4, sync.Uploaded.Count, "Expected 4 uploaded files (probe.txt, temp_dir, sub/spaced  file.txt, App_Data/.htaccess)");
                    DiagnosticRunner.AssertTrue(!sync.Uploaded.Any(p => p.Contains("node_modules")), "Nested node_modules must be excluded");
                    return ($"Auto-created {sandboxRemote} and uploaded {sync.Uploaded.Count} files in {sync.DurationMs} ms", null);
                });

                // Test 3: Live Same-Minute verify_remote Timestamp Accuracy & Wrong-Password Socket Isolation
                runner.RunCase(report, "Live FTPS", "Same-Minute verify_remote (0 Re-Uploads) & Wrong-Password Pool Isolation", () =>
                {
                    var verify = FtpSyncEngine.SyncProfile(tempProfileName, forceUploadAll: false, verifyRemote: true);
                    DiagnosticRunner.AssertEqual(0, verify.Errors.Count, "verify_remote errors");
                    DiagnosticRunner.AssertEqual(0, verify.Uploaded.Count, "Same-minute verify_remote must not re-upload unchanged files: " + string.Join(", ", verify.Uploaded));

                    // Verify wrong password for same username is rejected even right after active FTPS traffic
                    bool rejected = false;
                    try
                    {
                        ProfileManager.CreateHeadless(new ProfileDraft
                        {
                            ProfileName = wrongPassProfile,
                            Host = srcCfg.Host,
                            Port = srcCfg.Port,
                            SecurityMode = srcCfg.SecurityMode,
                            Username = srcCfg.Username,
                            Password = "WRONG_LIVE_PROBE_PASSWORD_" + runId,
                            LocalFolder = tempLocal,
                            RemoteFolder = "/"
                        }, overwrite: true, testConnection: true);
                    }
                    catch
                    {
                        rejected = true;
                    }
                    DiagnosticRunner.AssertTrue(rejected, "Live server ProbeConnection must reject wrong password despite warm connection pool");
                    return ("verify_remote uploaded 0 files and warm-pool wrong-password probe was rejected", null);
                });

                // Test 4: Live Stale Snapshot Self-Healing (Real Server 553 / 550 Test)
                runner.RunCase(report, "Live FTPS", "Stale Snapshot Missing Remote Directory Recovery on Real Server", () =>
                {
                    var snap = ProfileStore.LoadSnapshot(tempProfileName);
                    snap["assets/css/live.css"] = new LocalFileSnap(5, 100000L);
                    ProfileStore.SaveSnapshot(tempProfileName, snap);

                    WriteFileUtf8(Path.Combine(tempLocal, "assets", "css", "live.css"), "body { margin: 0; }");
                    File.WriteAllText(Path.Combine(tempLocal, "cjk_bom.log"), "Line 1: 错误日志测试\nLine 2: 传感器正常\n", new UTF8Encoding(true));

                    var sync = FtpSyncEngine.SyncProfile(tempProfileName);
                    DiagnosticRunner.AssertEqual("local_snapshot", sync.SyncMode, "Must run local_snapshot");
                    DiagnosticRunner.AssertEqual(0, sync.Errors.Count, "Real server stale-snapshot recovery errors: " + string.Join("; ", sync.Errors));
                    DiagnosticRunner.AssertEqual(2, sync.Uploaded.Count, "live.css and cjk_bom.log must upload cleanly");
                    return ($"Real server self-healed missing assets/css and uploaded in {sync.DurationMs} ms", null);
                });

                // Test 5: Live UTF-8 Multi-Byte Read & DownloadAll Verification
                runner.RunCase(report, "Live FTPS", "ReadRemoteTextFile (UTF-8 CJK Slicing) & DownloadAll Verification", () =>
                {
                    var cutObj = JObject.FromObject(FtpSyncEngine.ReadRemoteTextFile(tempProfileName, "cjk_bom.log", tailLines: 0, maxBytes: 10));
                    string cutText = cutObj.Value<string>("content");
                    DiagnosticRunner.AssertTrue(!cutText.Contains("\uFFFD"), "Live max_bytes cut must not produce U+FFFD");

                    var dlObj = JObject.FromObject(FtpSyncEngine.DownloadAllRemoteFiles(tempProfileName, "", tempPull));
                    DiagnosticRunner.AssertEqual(0, ((JArray)dlObj["errors"]).Count, "DownloadAll errors");
                    DiagnosticRunner.AssertTrue(File.Exists(Path.Combine(tempPull, "assets", "css", "live.css")), "Downloaded live.css missing");
                    DiagnosticRunner.AssertTrue(File.Exists(Path.Combine(tempPull, "sub", "spaced  file.txt")), "Downloaded spaced  file.txt missing");
                    return ("Live UTF-8 multi-byte slicing + workspace pull verified", null);
                });

                // Test 6: Clean Up All Remote Sandbox Files & Folders
                runner.RunCase(report, "Live FTPS", "Cleanup Remote Sandbox Files & Directories", () =>
                {
                    var del = FtpSyncEngine.DeleteRemoteFiles(tempProfileName, new[]
                    {
                        "probe.txt",
                        "temp_dir",
                        "cjk_bom.log",
                        "sub/spaced  file.txt",
                        "App_Data/.htaccess",
                        "assets/css/live.css"
                    });
                    DiagnosticRunner.AssertEqual(0, del.Errors.Count, "File deletion errors: " + string.Join("; ", del.Errors));

                    TryRemoveRemoteDir(srcCfg, $"_mcp_ftp_debug_{runId}/assets/css");
                    TryRemoveRemoteDir(srcCfg, $"_mcp_ftp_debug_{runId}/assets");
                    TryRemoveRemoteDir(srcCfg, $"_mcp_ftp_debug_{runId}/App_Data");
                    TryRemoveRemoteDir(srcCfg, $"_mcp_ftp_debug_{runId}/sub");
                    TryRemoveRemoteDir(srcCfg, $"_mcp_ftp_debug_{runId}");

                    return ("Removed all sandbox files and directories from server", null);
                });
            }
            finally
            {
                foreach (string p in new[] { tempProfileName, wrongPassProfile })
                {
                    try
                    {
                        string pDir = ProfileStore.GetProfileDir(p);
                        if (Directory.Exists(pDir)) Directory.Delete(pDir, true);
                    }
                    catch { }
                }

                try { if (Directory.Exists(tempLocal)) Directory.Delete(tempLocal, true); } catch { }
                try { if (Directory.Exists(tempPull)) Directory.Delete(tempPull, true); } catch { }
            }
        }

        private static void TryRemoveRemoteDir(FtpProfileConfig cfg, string relSubDir)
        {
            try
            {
                string basePath = string.IsNullOrWhiteSpace(cfg.RemoteFolder) || cfg.RemoteFolder.Trim() == "/"
                    ? ""
                    : "/" + cfg.RemoteFolder.Replace('\\', '/').Trim('/');
                string uri = $"ftp://{cfg.Host.Trim()}:{(cfg.Port > 0 ? cfg.Port : 21)}{basePath}/{relSubDir.Trim('/')}";
                var req = (FtpWebRequest)WebRequest.Create(uri);
                req.Method = WebRequestMethods.Ftp.RemoveDirectory;
                req.Credentials = new NetworkCredential(cfg.Username ?? "", cfg.GetPlainPassword());
                req.EnableSsl = !string.Equals(cfg.SecurityMode, "PlainFTP", StringComparison.OrdinalIgnoreCase);
                req.UsePassive = true;
                req.KeepAlive = false;
                req.ConnectionGroupName = "cleanup_" + Guid.NewGuid().ToString("N");
                using (var resp = (FtpWebResponse)req.GetResponse()) { }
            }
            catch { }
        }

        private static void WriteFileUtf8(string path, string content)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }
    }
}
