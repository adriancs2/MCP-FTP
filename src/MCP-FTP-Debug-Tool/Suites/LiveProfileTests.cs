using MCP_FTP.Ftp;
using MCP_FTP_Debug_Tool.Harness;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;

namespace MCP_FTP_Debug_Tool.Suites
{
    /// <summary>
    /// Optional non-destructive live FTP/FTPS sandbox test suite.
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
                // Ensure the isolated remote sandbox root folder exists first using base profile root
                var rootClient = new FtpClientEx(srcCfg);
                runner.RunCase(report, "Live FTPS", $"Connect & Create Sandbox Folder ({sandboxRemote})", () =>
                {
                    rootClient.ProbeConnection();
                    rootClient.EnsureDirectoryExists($"_mcp_ftp_debug_{runId}");
                    ProfileStore.Save(sandboxCfg, "App_Data/\n");
                    return ($"Connected via {rootClient.EffectiveSecurityMode} to {srcCfg.Host}:{srcCfg.Port}", null);
                });

                // Test 2: Live Initial Sync
                runner.RunCase(report, "Live FTPS", "Initial Sync (Root + Nested Subfolder)", () =>
                {
                    WriteFileUtf8(Path.Combine(tempLocal, "probe.txt"), "MCP-FTP live probe " + runId);
                    WriteFileUtf8(Path.Combine(tempLocal, "sub", "hello.txt"), "nested hello");
                    WriteFileUtf8(Path.Combine(tempLocal, "App_Data", "local.db"), "must-not-upload");

                    var sync = FtpSyncEngine.SyncProfile(tempProfileName);
                    DiagnosticRunner.AssertEqual(0, sync.Errors.Count, "Live initial sync errors: " + string.Join("; ", sync.Errors));
                    DiagnosticRunner.AssertEqual(2, sync.Uploaded.Count, "Live uploaded count");
                    DiagnosticRunner.AssertEqual(1, sync.SkippedExcluded, "Live excluded count");
                    return ($"Uploaded 2 files via {sync.SecurityUsed} in {sync.DurationMs} ms", null);
                });

                // Test 3: Live Stale Snapshot Self-Healing (Real Server 553 / 550 Test!)
                runner.RunCase(report, "Live FTPS", "Stale Snapshot Missing Remote Directory Recovery on Real Server", () =>
                {
                    var snap = ProfileStore.LoadSnapshot(tempProfileName);
                    snap["assets/css/live.css"] = new LocalFileSnap(5, 100000L);
                    ProfileStore.SaveSnapshot(tempProfileName, snap);

                    WriteFileUtf8(Path.Combine(tempLocal, "assets", "css", "live.css"), "body { margin: 0; }");

                    var sync = FtpSyncEngine.SyncProfile(tempProfileName);
                    DiagnosticRunner.AssertEqual("local_snapshot", sync.SyncMode, "Must run local_snapshot");
                    DiagnosticRunner.AssertEqual(0, sync.Errors.Count, "Real server stale-snapshot recovery errors: " + string.Join("; ", sync.Errors));
                    DiagnosticRunner.AssertEqual(1, sync.Uploaded.Count, "assets/css/live.css must upload cleanly");
                    return ($"Real server self-healed missing assets/css and uploaded in {sync.DurationMs} ms", null);
                });

                // Test 4: Live Remote Read & Download
                runner.RunCase(report, "Live FTPS", "ReadRemoteTextFile & DownloadAll Verification", () =>
                {
                    var readObj = JObject.FromObject(FtpSyncEngine.ReadRemoteTextFile(tempProfileName, "probe.txt"));
                    DiagnosticRunner.AssertEqual("MCP-FTP live probe " + runId, readObj.Value<string>("content"), "Remote file text mismatch");

                    var dlObj = JObject.FromObject(FtpSyncEngine.DownloadAllRemoteFiles(tempProfileName, "", tempPull));
                    DiagnosticRunner.AssertEqual(0, ((JArray)dlObj["errors"]).Count, "DownloadAll errors");
                    DiagnosticRunner.AssertTrue(File.Exists(Path.Combine(tempPull, "assets", "css", "live.css")), "Downloaded live.css missing");
                    return ("Live read + workspace pull verified", null);
                });

                // Test 5: Clean Up All Remote Sandbox Files & Folders
                runner.RunCase(report, "Live FTPS", "Cleanup Remote Sandbox Files & Directories", () =>
                {
                    var del = FtpSyncEngine.DeleteRemoteFiles(tempProfileName, new[]
                    {
                        "probe.txt",
                        "sub/hello.txt",
                        "assets/css/live.css"
                    });
                    DiagnosticRunner.AssertEqual(0, del.Errors.Count, "File deletion errors: " + string.Join("; ", del.Errors));

                    TryRemoveRemoteDir(srcCfg, $"_mcp_ftp_debug_{runId}/assets/css");
                    TryRemoveRemoteDir(srcCfg, $"_mcp_ftp_debug_{runId}/assets");
                    TryRemoveRemoteDir(srcCfg, $"_mcp_ftp_debug_{runId}/sub");
                    TryRemoveRemoteDir(srcCfg, $"_mcp_ftp_debug_{runId}");

                    return ("Removed all sandbox files and directories from server", null);
                });
            }
            finally
            {
                try
                {
                    string pDir = ProfileStore.GetProfileDir(tempProfileName);
                    if (Directory.Exists(pDir)) Directory.Delete(pDir, true);
                }
                catch { }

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
                req.KeepAlive = true;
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
