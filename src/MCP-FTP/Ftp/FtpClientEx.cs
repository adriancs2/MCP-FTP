using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace MCP_FTP.Ftp
{
    public class FtpClientEx
    {
        private readonly string _host;
        private readonly int _port;
        private readonly NetworkCredential _cred;
        private readonly string _credGroupHash;
        private readonly string _baseRemotePath;
        private readonly HashSet<string> _knownDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _baseDirEnsured;

        public bool UseSsl { get; private set; }
        public string EffectiveSecurityMode => UseSsl ? "ExplicitFTPS" : "PlainFTP";
        public bool HasCustomRemoteBase => !string.IsNullOrEmpty(_baseRemotePath);

        public FtpClientEx(FtpProfileConfig cfg)
        {
            _host = (cfg.Host ?? "").Trim();
            _port = cfg.Port > 0 ? cfg.Port : 21;
            string user = cfg.Username ?? "";
            string pass = cfg.GetPlainPassword();
            _cred = new NetworkCredential(user, pass);
            _credGroupHash = ComputeCredentialGroupHash(_host, _port, user, pass);
            _baseRemotePath = NormalizeRemoteBase(cfg.RemoteFolder);
            _baseDirEnsured = string.IsNullOrEmpty(_baseRemotePath);

            string mode = (cfg.SecurityMode ?? "Auto").Trim();
            if (mode.Equals("PlainFTP", StringComparison.OrdinalIgnoreCase))
            {
                UseSsl = false;
            }
            else if (mode.Equals("ExplicitFTPS", StringComparison.OrdinalIgnoreCase))
            {
                UseSsl = true;
            }
            else
            {
                // Auto: try Explicit FTPS first, fall back to Plain FTP
                UseSsl = true;
                try
                {
                    ProbeConnection();
                }
                catch
                {
                    UseSsl = false;
                    ProbeConnection();
                }
            }
        }

        private static string ComputeCredentialGroupHash(string host, int port, string user, string pass)
        {
            using (var sha = SHA256.Create())
            {
                byte[] bytes = Encoding.UTF8.GetBytes($"{host?.ToLowerInvariant()}|{port}|{user}|{pass}");
                byte[] hash = sha.ComputeHash(bytes);
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                    sb.Append(hash[i].ToString("x2"));
                return "mcpftp_" + sb.ToString();
            }
        }

        private static string NormalizeRemoteBase(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Trim() == "/")
                return "";
            return "/" + path.Replace('\\', '/').Trim('/');
        }

        /// <summary>
        /// Normalizes a path relative to remote_folder and rejects "." / ".." segments,
        /// which the ftp:// URI would otherwise resolve outside remote_folder.
        /// </summary>
        public static string NormalizeRelativePath(string relativePath)
        {
            string rel = (relativePath ?? "").Replace('\\', '/').Trim('/');
            if (rel.Length == 0) return rel;
            foreach (string seg in rel.Split('/'))
            {
                string s = seg.Trim();
                if (s == "." || s == "..")
                    throw new ArgumentException($"Invalid remote path '{relativePath}': '.' and '..' segments are not allowed.");
            }
            return rel;
        }

        private string BuildUri(string relativePath, bool isDir = false, string rawAbsolutePath = null)
        {
            string fullPath;
            if (rawAbsolutePath != null)
            {
                fullPath = "/" + rawAbsolutePath.Replace('\\', '/').Trim('/');
            }
            else
            {
                string rel = NormalizeRelativePath(relativePath);
                fullPath = _baseRemotePath;
                if (!string.IsNullOrEmpty(rel))
                    fullPath += "/" + rel;
                if (string.IsNullOrEmpty(fullPath))
                    fullPath = "/";
            }

            if (isDir && !fullPath.EndsWith("/"))
                fullPath += "/";

            return $"ftp://{_host}:{_port}{fullPath}";
        }

        private FtpWebRequest CreateRequest(string relativePath, string method, bool isDir = false, bool freshConnection = false, string rawAbsolutePath = null)
        {
            var req = (FtpWebRequest)WebRequest.Create(BuildUri(relativePath, isDir, rawAbsolutePath));
            req.Method = method;
            req.Credentials = _cred;
            req.UseBinary = true;
            req.UsePassive = true;
            req.EnableSsl = UseSsl;
            req.Timeout = 20000;
            req.ReadWriteTimeout = 30000;

            if (freshConnection)
            {
                req.KeepAlive = false;
                req.ConnectionGroupName = "probe_" + Guid.NewGuid().ToString("N");
            }
            else
            {
                req.KeepAlive = true;
                req.ConnectionGroupName = $"{_credGroupHash}:{(UseSsl ? "tls" : "plain")}";
            }

            return req;
        }

        public void ProbeConnection()
        {
            // Always force a fresh unpooled TCP/TLS login so edited/wrong passwords never reuse an older open socket
            var req = CreateRequest("", WebRequestMethods.Ftp.PrintWorkingDirectory, isDir: true, freshConnection: true);
            using (var resp = (FtpWebResponse)req.GetResponse())
            {
                _ = resp.StatusCode;
            }
        }

        public void EnsureBaseRemoteFolderExists()
        {
            if (_baseDirEnsured || string.IsNullOrEmpty(_baseRemotePath))
            {
                _baseDirEnsured = true;
                return;
            }

            string[] parts = _baseRemotePath.Trim('/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            string current = "";
            foreach (string part in parts)
            {
                current += "/" + part;
                try
                {
                    var req = CreateRequest("", WebRequestMethods.Ftp.MakeDirectory, isDir: false, freshConnection: false, rawAbsolutePath: current);
                    using (var resp = (FtpWebResponse)req.GetResponse()) { }
                }
                catch (WebException ex)
                {
                    if (ex.Response is FtpWebResponse ftpResp && ftpResp.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable)
                    {
                        // 550 = directory already exists
                    }
                    else
                    {
                        throw;
                    }
                }
            }

            _baseDirEnsured = true;
        }

        public List<RemoteFileInfo> ListDirectory(string relativeDir)
        {
            var results = new List<RemoteFileInfo>();
            string normDir = (relativeDir ?? "").Replace('\\', '/').Trim('/');

            // Note: .NET Framework FtpWebRequest does not allow "MLSD" in req.Method (throws ArgumentException),
            // so use standard LIST (ListDirectoryDetails) directly without first-chance exceptions.
            var req = CreateRequest(normDir, WebRequestMethods.Ftp.ListDirectoryDetails, true);
            using (var resp = (FtpWebResponse)req.GetResponse())
            using (var reader = new StreamReader(resp.GetResponseStream()))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    var item = ParseUnixListLine(line, normDir);
                    if (item != null) results.Add(item);
                }
            }
            return results;
        }

        public Dictionary<string, RemoteFileInfo> ListAllFilesRecursive(string startDir = "", ExcludeMatcher matcher = null, bool allowMissingStartDir = false)
        {
            int ignored = 0;
            return ListAllFilesRecursive(startDir, matcher, out ignored, allowMissingStartDir);
        }

        public Dictionary<string, RemoteFileInfo> ListAllFilesRecursive(string startDir, ExcludeMatcher matcher, out int skippedExcludedDirs, bool allowMissingStartDir = false)
        {
            skippedExcludedDirs = 0;
            var map = new Dictionary<string, RemoteFileInfo>(StringComparer.OrdinalIgnoreCase);
            string normStart = (startDir ?? "").Replace('\\', '/').Trim('/');
            if (!string.IsNullOrEmpty(normStart) && matcher != null && matcher.IsExcluded(normStart, isDirectory: true))
            {
                skippedExcludedDirs++;
                return map;
            }
            WalkRemote(normStart, map, matcher, ref skippedExcludedDirs, isStartDir: true, allowMissingStartDir: allowMissingStartDir);
            return map;
        }

        private void WalkRemote(string dir, Dictionary<string, RemoteFileInfo> map, ExcludeMatcher matcher, ref int skippedExcludedDirs, bool isStartDir, bool allowMissingStartDir)
        {
            List<RemoteFileInfo> entries;
            try
            {
                entries = ListDirectory(dir);
            }
            catch (WebException ex)
            {
                // Never swallow 530 login errors, 421 service unavailable, TLS failures, or socket timeouts.
                // Only ignore 550 (directory missing / permission denied) on child folders or when initial sync probes an uncreated remote_folder.
                if (ex.Response is FtpWebResponse ftpResp && ftpResp.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable)
                {
                    if (!isStartDir || allowMissingStartDir)
                        return;
                }
                throw;
            }

            foreach (var entry in entries)
            {
                if (entry.IsDir)
                {
                    _knownDirs.Add(entry.Path);
                    if (matcher != null && matcher.IsExcluded(entry.Path, isDirectory: true))
                    {
                        skippedExcludedDirs++;
                        continue;
                    }
                    WalkRemote(entry.Path, map, matcher, ref skippedExcludedDirs, isStartDir: false, allowMissingStartDir: false);
                }
                else
                {
                    if (matcher != null && matcher.IsExcluded(entry.Path, isDirectory: false))
                        continue;
                    map[entry.Path] = entry;
                }
            }
        }

        public void SeedKnownDirectories(IEnumerable<string> relativeFilePaths)
        {
            if (relativeFilePaths == null) return;
            foreach (string raw in relativeFilePaths)
            {
                string norm = (raw ?? "").Replace('\\', '/').Trim('/');
                int slash = norm.LastIndexOf('/');
                while (slash > 0)
                {
                    string parent = norm.Substring(0, slash);
                    if (!_knownDirs.Add(parent))
                        break;
                    slash = parent.LastIndexOf('/');
                }
            }
        }

        private void ForgetDirectoryChain(string relativeDir)
        {
            string norm = (relativeDir ?? "").Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(norm)) return;
            string[] parts = norm.Split('/');
            string current = "";
            foreach (string part in parts)
            {
                current = string.IsNullOrEmpty(current) ? part : current + "/" + part;
                _knownDirs.Remove(current);
            }
        }

        public void EnsureDirectoryExists(string relativeDir)
        {
            EnsureBaseRemoteFolderExists();

            string norm = (relativeDir ?? "").Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(norm) || _knownDirs.Contains(norm))
                return;

            string[] parts = norm.Split('/');
            string current = "";
            foreach (string part in parts)
            {
                current = string.IsNullOrEmpty(current) ? part : current + "/" + part;
                if (_knownDirs.Contains(current)) continue;

                try
                {
                    var req = CreateRequest(current, WebRequestMethods.Ftp.MakeDirectory, false);
                    using (var resp = (FtpWebResponse)req.GetResponse()) { }
                }
                catch (WebException ex)
                {
                    // 550 = directory already exists on most FTP servers (Pure-FTPd, ProFTPD, vsftpd, IIS)
                    if (ex.Response is FtpWebResponse ftpResp && ftpResp.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable)
                    {
                        // Ignore already exists
                    }
                    else
                    {
                        throw;
                    }
                }
                _knownDirs.Add(current);
            }
        }

        private static bool IsMissingRemoteDirectoryError(WebException ex)
        {
            if (ex?.Response is FtpWebResponse ftpResp)
            {
                // 550 (ActionNotTakenFileUnavailable) on IIS/FileZilla/vsftpd,
                // 553 (ActionNotTakenFilenameNotAllowed) on Pure-FTPd/cPanel when parent dir does not exist
                return ftpResp.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable
                    || ftpResp.StatusCode == FtpStatusCode.ActionNotTakenFilenameNotAllowed;
            }
            return false;
        }

        public void UploadFile(string localPath, string relativeRemotePath)
        {
            EnsureBaseRemoteFolderExists();

            string norm = relativeRemotePath.Replace('\\', '/').Trim('/');
            int lastSlash = norm.LastIndexOf('/');
            string parentDir = lastSlash > 0 ? norm.Substring(0, lastSlash) : null;
            if (parentDir != null)
            {
                EnsureDirectoryExists(parentDir);
            }

            try
            {
                UploadFileCore(localPath, norm);
            }
            catch (WebException ex) when ((parentDir != null || HasCustomRemoteBase) && IsMissingRemoteDirectoryError(ex))
            {
                // Cached parent or remote_folder was missing on server; recreate directory chain and retry once
                _baseDirEnsured = string.IsNullOrEmpty(_baseRemotePath);
                if (parentDir != null)
                    ForgetDirectoryChain(parentDir);

                EnsureBaseRemoteFolderExists();
                if (parentDir != null)
                    EnsureDirectoryExists(parentDir);

                UploadFileCore(localPath, norm);
            }
        }

        private void UploadFileCore(string localPath, string normRemotePath)
        {
            var req = CreateRequest(normRemotePath, WebRequestMethods.Ftp.UploadFile, false);
            using (var fileStream = File.OpenRead(localPath))
            using (var reqStream = req.GetRequestStream())
            {
                fileStream.CopyTo(reqStream);
            }

            using (var resp = (FtpWebResponse)req.GetResponse())
            {
                _ = resp.StatusCode;
            }
        }

        public void DeleteFile(string relativeRemotePath)
        {
            string norm = relativeRemotePath.Replace('\\', '/').Trim('/');
            var req = CreateRequest(norm, WebRequestMethods.Ftp.DeleteFile, false);
            using (var resp = (FtpWebResponse)req.GetResponse())
            {
                _ = resp.StatusCode;
            }
        }

        /// <summary>
        /// Removes a remote directory with RMD. The server refuses non-empty directories,
        /// so this can never delete files. Returns false if the directory is not empty or missing (550).
        /// </summary>
        public bool TryRemoveEmptyDirectory(string relativeRemoteDir, out string failureMessage)
        {
            failureMessage = null;
            string norm = NormalizeRelativePath(relativeRemoteDir);
            if (string.IsNullOrEmpty(norm))
                throw new ArgumentException("Refusing to remove the remote_folder root.");

            try
            {
                var req = CreateRequest(norm, WebRequestMethods.Ftp.RemoveDirectory, false);
                using (var resp = (FtpWebResponse)req.GetResponse()) { _ = resp.StatusCode; }
                ForgetDirectoryChainFrom(norm);
                return true;
            }
            catch (WebException ex) when (ex.Response is FtpWebResponse ftpResp && ftpResp.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable)
            {
                failureMessage = ex.Message;
                return false;
            }
        }

        private void ForgetDirectoryChainFrom(string relativeDir)
        {
            // Forget this directory and any cached descendants (parents still exist)
            _knownDirs.RemoveWhere(d => d.Equals(relativeDir, StringComparison.OrdinalIgnoreCase)
                || d.StartsWith(relativeDir + "/", StringComparison.OrdinalIgnoreCase));
        }

        public bool TryGetFileSize(string relativeRemotePath, out long size)
        {
            size = -1;
            string norm = (relativeRemotePath ?? "").Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(norm))
                return false;

            try
            {
                var req = CreateRequest(norm, WebRequestMethods.Ftp.GetFileSize, false);
                using (var resp = (FtpWebResponse)req.GetResponse())
                {
                    if (resp.ContentLength >= 0)
                    {
                        size = resp.ContentLength;
                        return true;
                    }
                }
            }
            catch
            {
                // Server may not support SIZE or file does not exist (handled on RETR)
            }
            return false;
        }

        public long DownloadFile(string relativeRemotePath, string localDestinationPath)
        {
            string norm = (relativeRemotePath ?? "").Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(norm))
                throw new ArgumentException("Remote file path is required.");

            string dir = Path.GetDirectoryName(localDestinationPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            long bytesWritten = 0;
            var req = CreateRequest(norm, WebRequestMethods.Ftp.DownloadFile, false);
            using (var resp = (FtpWebResponse)req.GetResponse())
            using (var respStream = resp.GetResponseStream())
            using (var fileStream = new FileStream(localDestinationPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[65536];
                int read;
                while (respStream != null && (read = respStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    fileStream.Write(buffer, 0, read);
                    bytesWritten += read;
                }
            }
            return bytesWritten;
        }

        public byte[] DownloadBytes(string relativeRemotePath, int maxBytes, out bool truncated, long startOffset = 0)
        {
            truncated = false;
            string norm = (relativeRemotePath ?? "").Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(norm))
                throw new ArgumentException("Remote file path is required.");

            var req = CreateRequest(norm, WebRequestMethods.Ftp.DownloadFile, false);
            if (startOffset > 0)
                req.ContentOffset = startOffset;

            using (var ms = new MemoryStream())
            {
                try
                {
                    using (var resp = (FtpWebResponse)req.GetResponse())
                    using (var respStream = resp.GetResponseStream())
                    {
                        byte[] buffer = new byte[16384];
                        int read;
                        while (respStream != null && (read = respStream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (maxBytes > 0 && ms.Length + read > maxBytes)
                            {
                                int toKeep = maxBytes - (int)ms.Length;
                                if (toKeep > 0)
                                    ms.Write(buffer, 0, toKeep);
                                truncated = true;
                                req.Abort();
                                break;
                            }
                            ms.Write(buffer, 0, read);
                        }
                    }
                }
                catch (WebException) when (truncated)
                {
                    // Expected when aborting stream early after reaching maxBytes
                }

                return ms.ToArray();
            }
        }

        private static RemoteFileInfo ParseMlsdLine(string line, string parentDir)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            int spaceIdx = line.IndexOf(' ');
            if (spaceIdx <= 0) return null;

            string factsPart = line.Substring(0, spaceIdx);
            string name = line.Substring(spaceIdx + 1).Trim();
            if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name == ".ftpquota")
                return null;

            bool isDir = false;
            long size = 0;
            DateTime modifiedUtc = DateTime.MinValue;

            foreach (string fact in factsPart.Split(';'))
            {
                int eq = fact.IndexOf('=');
                if (eq <= 0) continue;
                string k = fact.Substring(0, eq).Trim().ToLowerInvariant();
                string v = fact.Substring(eq + 1).Trim();

                if (k == "type")
                {
                    if (v.Equals("cdir", StringComparison.OrdinalIgnoreCase) || v.Equals("pdir", StringComparison.OrdinalIgnoreCase))
                        return null;
                    isDir = v.Equals("dir", StringComparison.OrdinalIgnoreCase);
                }
                else if (k == "size")
                {
                    long.TryParse(v, out size);
                }
                else if (k == "modify")
                {
                    if (v.Length >= 14 && DateTime.TryParseExact(v.Substring(0, 14), "yyyyMMddHHmmss",
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime dt))
                    {
                        modifiedUtc = dt;
                    }
                }
            }

            string fullRel = string.IsNullOrEmpty(parentDir) ? name : parentDir + "/" + name;
            return new RemoteFileInfo
            {
                Path = fullRel,
                Size = size,
                ModifiedUtc = modifiedUtc,
                IsDir = isDir,
                Precision = modifiedUtc != DateTime.MinValue ? TimestampPrecision.ExactSeconds : TimestampPrecision.Unknown
            };
        }

        public static RemoteFileInfo ParseUnixListLine(string line, string parentDir)
        {
            if (string.IsNullOrWhiteSpace(line) || line.Length < 10) return null;
            char entryType = line[0];
            if (entryType != 'd' && entryType != '-') return null; // skip symlinks ('l') and "total N" lines
            bool isDir = entryType == 'd';
            string[] parts = line.Split(new[] { ' ' }, 9, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 9) return null;

            string name = parts[8].Trim();
            if (name == "." || name == ".." || name == ".ftpquota") return null;

            long.TryParse(parts[4], out long size);
            DateTime modifiedUtc = ParseUnixListDate(parts[5], parts[6], parts[7], out TimestampPrecision precision);
            string fullRel = string.IsNullOrEmpty(parentDir) ? name : parentDir + "/" + name;
            return new RemoteFileInfo
            {
                Path = fullRel,
                Size = size,
                ModifiedUtc = modifiedUtc,
                IsDir = isDir,
                Precision = precision
            };
        }

        private static DateTime ParseUnixListDate(string month, string day, string yearOrTime, out TimestampPrecision precision)
        {
            precision = TimestampPrecision.Unknown;
            string combined = $"{month} {day} {yearOrTime}";
            if (yearOrTime.Contains(":"))
            {
                string withYear = $"{DateTime.UtcNow.Year} {month} {day} {yearOrTime}";
                if (DateTime.TryParseExact(withYear, new[] { "yyyy MMM d HH:mm", "yyyy MMM dd HH:mm" },
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime dt))
                {
                    if (dt > DateTime.Now.AddDays(2)) dt = dt.AddYears(-1);
                    precision = TimestampPrecision.MinuteOnly;
                    return dt.ToUniversalTime();
                }
            }
            else
            {
                if (DateTime.TryParseExact(combined, new[] { "MMM d yyyy", "MMM dd yyyy" },
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime dt))
                {
                    precision = TimestampPrecision.DateOnly;
                    return dt.ToUniversalTime();
                }
            }
            return DateTime.MinValue;
        }
    }
}
