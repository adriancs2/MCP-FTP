using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace MCP_FTP.Ftp
{
    /// <summary>
    /// Uploads only the named files/folders (relative to the profile's local_folder),
    /// leaving every other pending local change untouched. delete-file.txt is not consumed.
    /// </summary>
    public static class FtpTargetedUpload
    {
        public static SyncReport UploadPaths(string profileName, IEnumerable<string> paths, bool includeExcluded = false)
        {
            var sw = Stopwatch.StartNew();
            var cfg = ProfileStore.Load(profileName);

            if (string.IsNullOrWhiteSpace(cfg.LocalFolder) || !Directory.Exists(cfg.LocalFolder))
                throw new DirectoryNotFoundException($"Local folder not found: {cfg.LocalFolder}");

            string rootFull = Path.GetFullPath(cfg.LocalFolder).TrimEnd('\\', '/');
            var matcher = includeExcluded ? null : new ExcludeMatcher(ProfileStore.ReadExcludeText(cfg.ProfileName), cfg.LocalFolder);
            var report = new SyncReport { Profile = cfg.ProfileName, SyncMode = "targeted_upload" };

            // Resolve targets to a de-duplicated list of local files.
            var files = new Dictionary<string, FtpSyncEngine.LocalWorkFile>(StringComparer.OrdinalIgnoreCase);
            int skipped = 0;
            foreach (string raw in paths ?? Enumerable.Empty<string>())
            {
                string p = (raw ?? "").Trim();
                if (p.Length == 0) continue;

                string full = Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(rootFull, p.Replace('/', '\\')));
                string trimmed = full.TrimEnd('\\', '/');
                if (!trimmed.Equals(rootFull, StringComparison.OrdinalIgnoreCase)
                    && !trimmed.StartsWith(rootFull + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    report.Errors.Add($"'{p}': outside local_folder {rootFull}, refused.");
                    continue;
                }
                string rel = trimmed.Length > rootFull.Length ? trimmed.Substring(rootFull.Length + 1).Replace('\\', '/') : "";

                if (File.Exists(full))
                {
                    if (matcher != null && matcher.IsExcluded(rel, isDirectory: false))
                    {
                        report.Errors.Add($"'{rel}': matched exclude_config.txt, skipped (pass include_excluded=true to force).");
                        continue;
                    }
                    files[rel] = new FtpSyncEngine.LocalWorkFile { FullPath = full, RelativePath = rel };
                }
                else if (Directory.Exists(full))
                {
                    if (rel.Length > 0 && matcher != null && matcher.IsExcluded(rel, isDirectory: true))
                    {
                        report.Errors.Add($"'{rel}/': matched exclude_config.txt, skipped (pass include_excluded=true to force).");
                        continue;
                    }
                    var found = new List<FtpSyncEngine.LocalWorkFile>();
                    FtpSyncEngine.WalkLocalDirectory(full, rel, matcher, found, ref skipped);
                    foreach (var f in found) files[f.RelativePath] = f;
                }
                else
                {
                    report.Errors.Add($"'{p}': not found locally.");
                }
            }
            report.SkippedExcluded = skipped;

            if (files.Count > 0)
            {
                var client = new FtpClientEx(cfg);
                report.SecurityUsed = client.EffectiveSecurityMode;
                var snapshot = ProfileStore.LoadSnapshot(cfg.ProfileName);
                if (snapshot != null) client.SeedKnownDirectories(snapshot.Keys);

                foreach (var f in files.Values.OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var fi = new FileInfo(f.FullPath);
                        client.UploadFile(f.FullPath, f.RelativePath);
                        report.Uploaded.Add(f.RelativePath);
                        // Only update an existing snapshot: creating a partial one would make
                        // the next ftp_sync skip its initial remote scan.
                        if (snapshot != null)
                            snapshot[f.RelativePath] = new LocalFileSnap(fi.Length, fi.LastWriteTimeUtc.Ticks);
                    }
                    catch (Exception ex)
                    {
                        report.Errors.Add($"Upload '{f.RelativePath}': {ex.Message}");
                    }
                }

                if (snapshot != null && report.Uploaded.Count > 0)
                    ProfileStore.SaveSnapshot(cfg.ProfileName, snapshot);
            }
            else
            {
                report.SecurityUsed = "None (Nothing To Upload)";
            }

            sw.Stop();
            report.DurationMs = sw.ElapsedMilliseconds;
            return report;
        }
    }
}
