using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace MCP_FTP.Ftp
{
    public static class FtpSyncEngine
    {
        public static List<RemoteFileInfo> ListRemoteFiles(string profileName, string subPath = "", bool includeExcluded = false)
        {
            var cfg = ProfileStore.Load(profileName);
            var client = new FtpClientEx(cfg);
            ExcludeMatcher matcher = includeExcluded
                ? null
                : new ExcludeMatcher(ProfileStore.ReadExcludeText(cfg.ProfileName), cfg.LocalFolder);
            var map = client.ListAllFilesRecursive(subPath ?? "", matcher, allowMissingStartDir: false);
            return map.Values.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static object ReadRemoteTextFile(string profileName, string relativeRemotePath, int tailLines = 0, int maxBytes = 262144)
        {
            var sw = Stopwatch.StartNew();
            var cfg = ProfileStore.Load(profileName);
            var client = new FtpClientEx(cfg);
            string norm = (relativeRemotePath ?? "").Trim().Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(norm))
                throw new ArgumentException("Remote file path is required.");

            // If tailLines > 0, stream up to 4 MB (or larger maxBytes) from the END of large files via FTP SIZE + REST offset
            int fetchCap = maxBytes > 0 ? maxBytes : 262144;
            if (tailLines > 0 && fetchCap < 4 * 1024 * 1024)
                fetchCap = 4 * 1024 * 1024;

            long startOffset = 0;
            bool offsetSeekUsed = false;
            if (tailLines > 0 && client.TryGetFileSize(norm, out long remoteSize) && remoteSize > fetchCap)
            {
                startOffset = remoteSize - fetchCap;
                offsetSeekUsed = true;
            }

            byte[] raw = client.DownloadBytes(norm, fetchCap, out bool byteTruncated, startOffset);
            string text = DecodeUtf8Text(raw, startedMidStream: offsetSeekUsed);
            bool lineTruncated = offsetSeekUsed;

            if (offsetSeekUsed && !string.IsNullOrEmpty(text))
            {
                // Drop partial first line when seeking into the middle of a large log file
                int firstNl = text.IndexOf('\n');
                if (firstNl >= 0 && firstNl + 1 < text.Length)
                    text = text.Substring(firstNl + 1);
            }

            if (tailLines > 0 && !string.IsNullOrEmpty(text))
            {
                string[] lines = text.Replace("\r\n", "\n").Split('\n');
                int effectiveCount = lines.Length;
                bool endsWithNewline = effectiveCount > 0 && lines[effectiveCount - 1].Length == 0;
                int logicalLines = endsWithNewline ? effectiveCount - 1 : effectiveCount;

                if (logicalLines > tailLines)
                {
                    int start = logicalLines - tailLines;
                    text = string.Join("\n", lines.Skip(start).Take(tailLines));
                    lineTruncated = true;
                }
            }

            if (maxBytes > 0 && Encoding.UTF8.GetByteCount(text) > maxBytes)
            {
                text = tailLines > 0
                    ? TruncateUtf8FromEnd(text, maxBytes)
                    : TruncateUtf8FromStart(text, maxBytes);
                byteTruncated = true;
            }

            sw.Stop();
            return new
            {
                profile = cfg.ProfileName,
                remote_path = norm,
                bytes_fetched = raw.Length,
                truncated = byteTruncated || lineTruncated,
                tail_lines = tailLines > 0 ? (int?)tailLines : null,
                duration_ms = sw.ElapsedMilliseconds,
                content = text
            };
        }

        public static string TruncateUtf8FromStart(string text, int maxBytes)
        {
            if (string.IsNullOrEmpty(text) || maxBytes <= 0)
                return "";

            byte[] b = Encoding.UTF8.GetBytes(text);
            if (b.Length <= maxBytes)
                return text;

            int len = maxBytes;
            // If b[len] is a UTF-8 continuation byte (10xxxxxx), walk back to the leading byte so we never split a multi-byte char
            while (len > 0 && (b[len] & 0xC0) == 0x80)
                len--;

            return len > 0 ? Encoding.UTF8.GetString(b, 0, len) : "";
        }

        public static string TruncateUtf8FromEnd(string text, int maxBytes)
        {
            if (string.IsNullOrEmpty(text) || maxBytes <= 0)
                return "";

            byte[] b = Encoding.UTF8.GetBytes(text);
            if (b.Length <= maxBytes)
                return text;

            int start = b.Length - maxBytes;
            // Advance past any orphaned UTF-8 continuation bytes (10xxxxxx) at the cut point
            while (start < b.Length && (b[start] & 0xC0) == 0x80)
                start++;

            return start < b.Length ? Encoding.UTF8.GetString(b, start, b.Length - start) : "";
        }

        public static object DownloadRemoteFiles(string profileName, IEnumerable<string> relativeRemotePaths, string customLocalDir = null, bool overwrite = true)
        {
            var sw = Stopwatch.StartNew();
            var cfg = ProfileStore.Load(profileName);
            string baseLocal = string.IsNullOrWhiteSpace(customLocalDir) ? cfg.LocalFolder : customLocalDir.Trim();
            if (string.IsNullOrWhiteSpace(baseLocal))
                throw new ArgumentException("No local destination folder specified and profile has no local_folder.");

            string rootFull = Path.GetFullPath(baseLocal).TrimEnd('\\', '/');
            bool isProfileRoot = !string.IsNullOrWhiteSpace(cfg.LocalFolder)
                && rootFull.Equals(Path.GetFullPath(cfg.LocalFolder).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

            var snapshot = isProfileRoot ? ProfileStore.LoadSnapshot(cfg.ProfileName) : null;
            bool snapshotDirty = false;
            var client = new FtpClientEx(cfg);

            var downloaded = new List<object>();
            var skipped = new List<string>();
            var errors = new List<string>();

            foreach (string raw in relativeRemotePaths ?? Enumerable.Empty<string>())
            {
                string rel = (raw ?? "").Trim().Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrEmpty(rel) || rel.StartsWith("#")) continue;

                // Prevent path traversal outside rootFull
                string candidate = Path.GetFullPath(Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!candidate.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && !candidate.Equals(rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"Download '{rel}': Invalid relative path outside destination root.");
                    continue;
                }

                if (!overwrite && File.Exists(candidate))
                {
                    skipped.Add(rel);
                    continue;
                }

                try
                {
                    long bytes = client.DownloadFile(rel, candidate);
                    downloaded.Add(new { remote_path = rel, local_path = candidate, bytes });
                    if (snapshot != null)
                    {
                        var fi = new FileInfo(candidate);
                        snapshot[rel] = new LocalFileSnap(fi.Length, fi.LastWriteTimeUtc.Ticks);
                        snapshotDirty = true;
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"Download '{rel}': {ex.Message}");
                }
            }

            if (snapshot != null && snapshotDirty)
            {
                ProfileStore.SaveSnapshot(cfg.ProfileName, snapshot);
            }

            sw.Stop();
            return new
            {
                profile = cfg.ProfileName,
                security_used = client.EffectiveSecurityMode,
                destination_root = rootFull,
                downloaded,
                skipped_existing = skipped,
                errors,
                duration_ms = sw.ElapsedMilliseconds
            };
        }

        public static object DownloadAllRemoteFiles(string profileName, string subPath = "", string customLocalDir = null, bool overwrite = true, bool includeExcluded = false)
        {
            var sw = Stopwatch.StartNew();
            var cfg = ProfileStore.Load(profileName);
            string baseLocal = string.IsNullOrWhiteSpace(customLocalDir) ? cfg.LocalFolder : customLocalDir.Trim();
            if (string.IsNullOrWhiteSpace(baseLocal))
                throw new ArgumentException("No local destination folder specified and profile has no local_folder.");

            string rootFull = Path.GetFullPath(baseLocal).TrimEnd('\\', '/');
            if (!Directory.Exists(rootFull))
                Directory.CreateDirectory(rootFull);

            bool isProfileRoot = !string.IsNullOrWhiteSpace(cfg.LocalFolder)
                && rootFull.Equals(Path.GetFullPath(cfg.LocalFolder).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

            string normSub = (subPath ?? "").Replace('\\', '/').Trim('/');
            var matcher = includeExcluded
                ? null
                : new ExcludeMatcher(ProfileStore.ReadExcludeText(cfg.ProfileName), cfg.LocalFolder);

            var client = new FtpClientEx(cfg);
            int skippedRemoteDirs = 0;
            var remoteMap = client.ListAllFilesRecursive(normSub, matcher, out skippedRemoteDirs, allowMissingStartDir: false);

            // If pulling the entire workspace into the profile's own local_folder, rebuild snapshot cleanly without ghost entries
            Dictionary<string, LocalFileSnap> snapshot = null;
            if (isProfileRoot)
            {
                snapshot = string.IsNullOrEmpty(normSub)
                    ? new Dictionary<string, LocalFileSnap>(StringComparer.OrdinalIgnoreCase)
                    : (ProfileStore.LoadSnapshot(cfg.ProfileName) ?? new Dictionary<string, LocalFileSnap>(StringComparer.OrdinalIgnoreCase));
            }

            var downloaded = new List<string>();
            var skippedExisting = new List<string>();
            var errors = new List<string>();
            long totalBytes = 0;

            foreach (var entry in remoteMap.Values.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
            {
                string rel = entry.Path;
                string candidate = Path.GetFullPath(Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!candidate.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && !candidate.Equals(rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"Download '{rel}': Invalid relative path outside destination root.");
                    continue;
                }

                if (!overwrite && File.Exists(candidate))
                {
                    skippedExisting.Add(rel);
                    if (snapshot != null)
                    {
                        var existingFi = new FileInfo(candidate);
                        snapshot[rel] = new LocalFileSnap(existingFi.Length, existingFi.LastWriteTimeUtc.Ticks);
                    }
                    continue;
                }

                try
                {
                    long bytes = client.DownloadFile(rel, candidate);
                    downloaded.Add(rel);
                    totalBytes += bytes;
                    if (snapshot != null)
                    {
                        var fi = new FileInfo(candidate);
                        snapshot[rel] = new LocalFileSnap(fi.Length, fi.LastWriteTimeUtc.Ticks);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"Download '{rel}': {ex.Message}");
                }
            }

            if (snapshot != null && errors.Count == 0)
            {
                ProfileStore.SaveSnapshot(cfg.ProfileName, snapshot);
            }

            sw.Stop();
            return new
            {
                profile = cfg.ProfileName,
                security_used = client.EffectiveSecurityMode,
                destination_root = rootFull,
                downloaded_count = downloaded.Count,
                total_bytes = totalBytes,
                skipped_existing_count = skippedExisting.Count,
                skipped_remote_excluded_dirs = skippedRemoteDirs,
                snapshot_updated = snapshot != null && errors.Count == 0,
                downloaded,
                errors,
                duration_ms = sw.ElapsedMilliseconds
            };
        }

        private static string DecodeUtf8Text(byte[] bytes, bool startedMidStream = false)
        {
            if (bytes == null || bytes.Length == 0)
                return "";

            int offset = 0;
            if (!startedMidStream)
            {
                // Strip UTF-8 BOM if present at byte 0
                if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                    offset = 3;
            }
            else
            {
                // Skip leading UTF-8 continuation bytes if REST seek landed mid-codepoint
                while (offset < bytes.Length && (bytes[offset] & 0xC0) == 0x80)
                    offset++;
            }

            int count = bytes.Length - offset;
            // Trim any trailing incomplete multi-byte sequence if DownloadBytes hit maxBytes mid-codepoint
            if (count > 0)
            {
                int tail = bytes.Length - 1;
                int cont = 0;
                while (tail >= offset && (bytes[tail] & 0xC0) == 0x80)
                {
                    cont++;
                    tail--;
                }
                if (tail >= offset && (bytes[tail] & 0x80) != 0)
                {
                    byte lead = bytes[tail];
                    int expectedSeqLen = (lead & 0xE0) == 0xC0 ? 2
                        : (lead & 0xF0) == 0xE0 ? 3
                        : (lead & 0xF8) == 0xF0 ? 4 : 1;
                    if (1 + cont < expectedSeqLen)
                        count = tail - offset;
                }
            }

            return count > 0 ? Encoding.UTF8.GetString(bytes, offset, count) : "";
        }

        public static SyncReport DeleteRemoteFiles(string profileName, IEnumerable<string> relativePaths)
        {
            var sw = Stopwatch.StartNew();
            var cfg = ProfileStore.Load(profileName);
            var client = new FtpClientEx(cfg);
            var report = new SyncReport
            {
                Profile = cfg.ProfileName,
                SyncMode = "delete_only",
                SecurityUsed = client.EffectiveSecurityMode
            };

            var snapshot = ProfileStore.LoadSnapshot(cfg.ProfileName);
            bool snapshotChanged = false;

            foreach (string raw in relativePaths ?? Enumerable.Empty<string>())
            {
                string rel = (raw ?? "").Trim().Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrEmpty(rel) || rel.StartsWith("#")) continue;

                try
                {
                    client.DeleteFile(rel);
                    report.Deleted.Add(rel);
                    if (snapshot != null && snapshot.Remove(rel))
                        snapshotChanged = true;
                }
                catch (Exception ex)
                {
                    report.Errors.Add($"Delete '{rel}': {ex.Message}");
                }
            }

            if (snapshot != null && snapshotChanged)
            {
                ProfileStore.SaveSnapshot(cfg.ProfileName, snapshot);
            }

            sw.Stop();
            report.DurationMs = sw.ElapsedMilliseconds;
            return report;
        }

        /// <summary>
        /// Removes empty remote directories with RMD. Non-empty directories are refused by the
        /// server and reported in kept_non_empty_dirs, so no file can ever be deleted by this call.
        /// Children are removed before parents, so a list of nested empty folders is fully removed.
        /// </summary>
        public static SyncReport DeleteRemoteDirs(string profileName, IEnumerable<string> relativeDirs)
        {
            var sw = Stopwatch.StartNew();
            var cfg = ProfileStore.Load(profileName);
            var client = new FtpClientEx(cfg);
            var report = new SyncReport
            {
                Profile = cfg.ProfileName,
                SyncMode = "delete_dirs",
                SecurityUsed = client.EffectiveSecurityMode,
                KeptNonEmptyDirs = new List<string>()
            };

            var dirs = new List<string>();
            foreach (string raw in relativeDirs ?? Enumerable.Empty<string>())
            {
                string norm;
                try { norm = FtpClientEx.NormalizeRelativePath(raw); }
                catch (ArgumentException ex) { report.Errors.Add(ex.Message); continue; }
                if (string.IsNullOrEmpty(norm))
                {
                    report.Errors.Add("Refusing to remove the remote_folder root.");
                    continue;
                }
                if (!dirs.Contains(norm, StringComparer.OrdinalIgnoreCase))
                    dirs.Add(norm);
            }

            foreach (string dir in dirs.OrderByDescending(d => d.Count(c => c == '/')).ThenBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (client.TryRemoveEmptyDirectory(dir, out string why))
                        report.DeletedDirs.Add(dir);
                    else
                        report.KeptNonEmptyDirs.Add($"{dir} ({why})");
                }
                catch (Exception ex)
                {
                    report.Errors.Add($"Remove dir '{dir}': {ex.Message}");
                }
            }

            sw.Stop();
            report.DurationMs = sw.ElapsedMilliseconds;
            return report;
        }

        /// <summary>
        /// After a sync, removes remote folders that held files which are gone from the snapshot
        /// (deleted locally or via delete-file.txt), when the folder no longer exists locally and is not excluded.
        /// Uses RMD only, so folders still holding files on the server are left untouched.
        /// </summary>
        private static void PruneEmptyRemoteDirs(FtpClientEx client, string rootFull, ExcludeMatcher matcher,
            IEnumerable<string> goneFilePaths, SyncReport report)
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in goneFilePaths)
            {
                string norm = (raw ?? "").Replace('\\', '/').Trim('/');
                int slash = norm.LastIndexOf('/');
                while (slash > 0)
                {
                    norm = norm.Substring(0, slash);
                    candidates.Add(norm);
                    slash = norm.LastIndexOf('/');
                }
            }

            foreach (string dir in candidates.OrderByDescending(d => d.Count(c => c == '/')).ThenBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                if (matcher != null && matcher.IsExcluded(dir, isDirectory: true))
                    continue;
                if (Directory.Exists(Path.Combine(rootFull, dir.Replace('/', Path.DirectorySeparatorChar))))
                    continue;

                try
                {
                    if (client.TryRemoveEmptyDirectory(dir, out _))
                        report.DeletedDirs.Add(dir);
                }
                catch (Exception ex)
                {
                    report.Errors.Add($"Prune dir '{dir}': {ex.Message}");
                }
            }
        }

        internal struct LocalWorkFile
        {
            public string FullPath;
            public string RelativePath;
        }

        private struct PendingUploadItem
        {
            public string LocalFullPath;
            public string RelativePath;
            public LocalFileSnap Snap;
        }

        private static List<LocalWorkFile> EnumerateAllowedLocalFiles(string rootFull, ExcludeMatcher matcher, out int skippedExcluded)
        {
            int skipped = 0;
            var results = new List<LocalWorkFile>();
            WalkLocalDirectory(rootFull, "", matcher, results, ref skipped);
            skippedExcluded = skipped;
            return results;
        }

        internal static void WalkLocalDirectory(string currentFullDir, string currentRelDir, ExcludeMatcher matcher, List<LocalWorkFile> results, ref int skippedExcluded)
        {
            foreach (string subDir in Directory.GetDirectories(currentFullDir))
            {
                string name = Path.GetFileName(subDir);
                string relDir = string.IsNullOrEmpty(currentRelDir) ? name : currentRelDir + "/" + name;
                if (matcher != null && matcher.IsExcluded(relDir, isDirectory: true))
                {
                    skippedExcluded++;
                    continue;
                }
                WalkLocalDirectory(subDir, relDir, matcher, results, ref skippedExcluded);
            }

            foreach (string file in Directory.GetFiles(currentFullDir))
            {
                string name = Path.GetFileName(file);
                string relFile = string.IsNullOrEmpty(currentRelDir) ? name : currentRelDir + "/" + name;
                if (matcher != null && matcher.IsExcluded(relFile, isDirectory: false))
                {
                    skippedExcluded++;
                    continue;
                }
                results.Add(new LocalWorkFile { FullPath = file, RelativePath = relFile });
            }
        }

        private static bool IsRemoteUpToDate(RemoteFileInfo remote, FileInfo localFi)
        {
            if (remote == null || remote.Size != localFi.Length || remote.ModifiedUtc == DateTime.MinValue)
                return false;

            if (remote.Precision == TimestampPrecision.MinuteOnly)
            {
                // Unix LIST ("MMM dd HH:mm") truncates seconds to :00, so floor local UTC to the minute
                DateTime u = localFi.LastWriteTimeUtc;
                var localMinuteFloor = new DateTime(u.Year, u.Month, u.Day, u.Hour, u.Minute, 0, DateTimeKind.Utc);
                return remote.ModifiedUtc >= localMinuteFloor.AddSeconds(-2);
            }

            if (remote.Precision == TimestampPrecision.DateOnly)
            {
                // Unix LIST ("MMM dd yyyy" for files > 6 months old) truncates time to 00:00 local
                DateTime localDayStartUtc = localFi.LastWriteTime.Date.ToUniversalTime();
                return remote.ModifiedUtc >= localDayStartUtc.AddSeconds(-2);
            }

            return remote.ModifiedUtc >= localFi.LastWriteTimeUtc.AddSeconds(-2);
        }

        public static SyncReport SyncProfile(string profileName, bool forceUploadAll = false, bool verifyRemote = false, bool pruneEmptyDirs = false)
        {
            var sw = Stopwatch.StartNew();
            var cfg = ProfileStore.Load(profileName);

            if (string.IsNullOrWhiteSpace(cfg.LocalFolder) || !Directory.Exists(cfg.LocalFolder))
                throw new DirectoryNotFoundException($"Local folder not found: {cfg.LocalFolder}");

            string excludeText = ProfileStore.ReadExcludeText(cfg.ProfileName);
            var matcher = new ExcludeMatcher(excludeText, cfg.LocalFolder);
            string rootFull = Path.GetFullPath(cfg.LocalFolder).TrimEnd('\\', '/');
            string deleteFilePath = ProfileStore.GetDeleteFilePath(cfg.ProfileName);
            bool hasDeleteFile = File.Exists(deleteFilePath);

            var existingSnapshot = ProfileStore.LoadSnapshot(cfg.ProfileName);
            bool useLocalSnapshot = !forceUploadAll && !verifyRemote && existingSnapshot != null;

            var report = new SyncReport
            {
                Profile = cfg.ProfileName,
                SyncMode = forceUploadAll
                    ? "force_all"
                    : (useLocalSnapshot ? "local_snapshot" : (existingSnapshot == null ? "initial_remote_scan" : "verify_remote"))
            };

            var nextSnapshot = new Dictionary<string, LocalFileSnap>(StringComparer.OrdinalIgnoreCase);
            int skippedExcluded;
            var allowedFiles = EnumerateAllowedLocalFiles(rootFull, matcher, out skippedExcluded);
            report.SkippedExcluded = skippedExcluded;

            // FAST PATH: Local Snapshot Delta Detection (zero remote queries!)
            if (useLocalSnapshot)
            {
                var pendingUploads = new List<PendingUploadItem>();

                foreach (var wf in allowedFiles)
                {
                    var fi = new FileInfo(wf.FullPath);
                    var currentSnap = new LocalFileSnap(fi.Length, fi.LastWriteTimeUtc.Ticks);

                    if (existingSnapshot.TryGetValue(wf.RelativePath, out LocalFileSnap recordedSnap)
                        && recordedSnap.Size == currentSnap.Size
                        && recordedSnap.LastWriteUtcTicks == currentSnap.LastWriteUtcTicks)
                    {
                        report.SkippedUnchanged++;
                        nextSnapshot[wf.RelativePath] = recordedSnap;
                    }
                    else
                    {
                        pendingUploads.Add(new PendingUploadItem
                        {
                            LocalFullPath = wf.FullPath,
                            RelativePath = wf.RelativePath,
                            Snap = currentSnap
                        });
                    }
                }

                // Instant exit without opening any FTP connection if nothing changed and no delete-file.txt
                bool hasGoneFiles = existingSnapshot.Keys.Any(k => !nextSnapshot.ContainsKey(k));
                if (pendingUploads.Count == 0 && !hasDeleteFile && !(pruneEmptyDirs && hasGoneFiles))
                {
                    if (nextSnapshot.Count != existingSnapshot.Count)
                        ProfileStore.SaveSnapshot(cfg.ProfileName, nextSnapshot);

                    report.SecurityUsed = "None (No Changes)";
                    sw.Stop();
                    report.DurationMs = sw.ElapsedMilliseconds;
                    return report;
                }

                var fastClient = new FtpClientEx(cfg);
                report.SecurityUsed = fastClient.EffectiveSecurityMode;
                fastClient.SeedKnownDirectories(existingSnapshot.Keys);

                foreach (var item in pendingUploads)
                {
                    try
                    {
                        fastClient.UploadFile(item.LocalFullPath, item.RelativePath);
                        report.Uploaded.Add(item.RelativePath);
                        nextSnapshot[item.RelativePath] = item.Snap;
                    }
                    catch (Exception ex)
                    {
                        report.Errors.Add($"Upload '{item.RelativePath}': {ex.Message}");
                        // Omit failed upload from nextSnapshot so next sync always retries it
                    }
                }

                if (hasDeleteFile)
                {
                    ConsumeDeleteFile(fastClient, deleteFilePath, nextSnapshot, report);
                }

                if (pruneEmptyDirs)
                {
                    var gone = existingSnapshot.Keys.Where(k => !nextSnapshot.ContainsKey(k)).Concat(report.Deleted);
                    PruneEmptyRemoteDirs(fastClient, rootFull, matcher, gone, report);
                }

                ProfileStore.SaveSnapshot(cfg.ProfileName, nextSnapshot);
                sw.Stop();
                report.DurationMs = sw.ElapsedMilliseconds;
                return report;
            }

            // FULL RECONCILE PATH: initial_remote_scan, verify_remote, or force_all
            var client = new FtpClientEx(cfg);
            report.SecurityUsed = client.EffectiveSecurityMode;

            int skippedRemoteDirs = 0;
            Dictionary<string, RemoteFileInfo> remoteFiles = forceUploadAll
                ? new Dictionary<string, RemoteFileInfo>(StringComparer.OrdinalIgnoreCase)
                : client.ListAllFilesRecursive("", matcher, out skippedRemoteDirs, allowMissingStartDir: client.HasCustomRemoteBase);
            report.SkippedRemoteExcludedDirs = skippedRemoteDirs;

            foreach (var wf in allowedFiles)
            {
                var fi = new FileInfo(wf.FullPath);
                var currentSnap = new LocalFileSnap(fi.Length, fi.LastWriteTimeUtc.Ticks);

                if (!forceUploadAll && remoteFiles.TryGetValue(wf.RelativePath, out RemoteFileInfo remote) && IsRemoteUpToDate(remote, fi))
                {
                    report.SkippedUnchanged++;
                    nextSnapshot[wf.RelativePath] = currentSnap;
                    continue;
                }

                try
                {
                    client.UploadFile(wf.FullPath, wf.RelativePath);
                    report.Uploaded.Add(wf.RelativePath);
                    nextSnapshot[wf.RelativePath] = currentSnap;
                }
                catch (Exception ex)
                {
                    report.Errors.Add($"Upload '{wf.RelativePath}': {ex.Message}");
                }
            }

            if (hasDeleteFile)
            {
                ConsumeDeleteFile(client, deleteFilePath, nextSnapshot, report);
            }

            if (pruneEmptyDirs)
            {
                var gone = (existingSnapshot?.Keys ?? Enumerable.Empty<string>())
                    .Where(k => !nextSnapshot.ContainsKey(k)).Concat(report.Deleted);
                PruneEmptyRemoteDirs(client, rootFull, matcher, gone, report);
            }

            ProfileStore.SaveSnapshot(cfg.ProfileName, nextSnapshot);
            sw.Stop();
            report.DurationMs = sw.ElapsedMilliseconds;
            return report;
        }

        private static void ConsumeDeleteFile(FtpClientEx client, string deleteFilePath, Dictionary<string, LocalFileSnap> snapshot, SyncReport report)
        {
            string[] lines = File.ReadAllLines(deleteFilePath);
            var transientFailedLines = new List<string>();

            foreach (string raw in lines)
            {
                string rel = (raw ?? "").Trim().Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrEmpty(rel) || rel.StartsWith("#")) continue;

                try
                {
                    client.DeleteFile(rel);
                    report.Deleted.Add(rel);
                    snapshot?.Remove(rel);
                }
                catch (WebException wex) when (wex.Response is FtpWebResponse ftpResp && ftpResp.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable)
                {
                    // 550 = file already absent on server; record notice and evict from snapshot, do not retry forever
                    report.Errors.Add($"Delete '{rel}': {wex.Message}");
                    snapshot?.Remove(rel);
                }
                catch (ArgumentException aex)
                {
                    // Invalid path (e.g. contains '..'): permanent error, drop the line instead of retrying forever
                    report.Errors.Add($"Delete '{rel}': {aex.Message}");
                }
                catch (Exception ex)
                {
                    // Transient network/auth error: preserve line in delete-file.txt so next sync retries deletion
                    report.Errors.Add($"Delete '{rel}': {ex.Message}");
                    transientFailedLines.Add(rel);
                }
            }

            try
            {
                if (transientFailedLines.Count == 0)
                {
                    File.Delete(deleteFilePath);
                    report.DeleteFileConsumed = true;
                }
                else
                {
                    File.WriteAllLines(deleteFilePath, transientFailedLines, new UTF8Encoding(false));
                }
            }
            catch (Exception ex)
            {
                report.Errors.Add($"Update delete-file.txt: {ex.Message}");
            }
        }
    }
}
