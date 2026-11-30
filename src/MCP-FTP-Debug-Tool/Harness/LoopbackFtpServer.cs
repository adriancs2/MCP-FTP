using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace MCP_FTP_Debug_Tool.Harness
{
    /// <summary>
    /// Lightweight RFC-959 loopback FTP server (127.0.0.1) with configurable server quirks
    /// (Pure-FTPd 553 vs IIS 550 on missing parent directory, transient MKD fault injection,
    /// symlink LIST entries, and full wire-command logging) so MCP-FTP can be tested 100% offline.
    /// </summary>
    public sealed class LoopbackFtpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly string _rootDir;
        private readonly string _expectedUser;
        private readonly string _expectedPass;
        private readonly ConcurrentQueue<string> _wireLog = new ConcurrentQueue<string>();
        private volatile bool _running;
        private int _connectionCount;
        private int _failNextMkdCount;

        public int Port { get; }
        public string RootDir => _rootDir;
        public int ConnectionCount => _connectionCount;

        /// <summary>553 simulates Pure-FTPd/cPanel; 550 simulates IIS/vsftpd.</summary>
        public int MissingParentStatusCode { get; set; } = 553;

        /// <summary>Injects a cPanel-style symlink and .ftpquota into root LIST output.</summary>
        public bool InjectFakeSymlinkInRootList { get; set; } = true;

        public LoopbackFtpServer(string rootDir, string username = "testuser", string password = "testpass")
        {
            _rootDir = Path.GetFullPath(rootDir).TrimEnd('\\', '/');
            if (!Directory.Exists(_rootDir))
                Directory.CreateDirectory(_rootDir);

            _expectedUser = username;
            _expectedPass = password;

            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _running = true;

            var acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "LoopbackFtpAccept" };
            acceptThread.Start();
        }

        public void InjectTransientMkdFailures(int count)
        {
            Interlocked.Exchange(ref _failNextMkdCount, count);
        }

        public void ResetCountersAndLog()
        {
            Interlocked.Exchange(ref _connectionCount, 0);
            while (_wireLog.TryDequeue(out _)) { }
        }

        public List<string> GetWireLogSnapshot()
        {
            return new List<string>(_wireLog.ToArray());
        }

        private void LogWire(string line)
        {
            _wireLog.Enqueue(line);
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch
                {
                    break;
                }

                Interlocked.Increment(ref _connectionCount);
                var t = new Thread(() => HandleClient(client)) { IsBackground = true };
                t.Start();
            }
        }

        private void HandleClient(TcpClient client)
        {
            TcpListener pasvListener = null;
            try
            {
                using (client)
                using (var net = client.GetStream())
                using (var reader = new StreamReader(net, new UTF8Encoding(false)))
                using (var writer = new StreamWriter(net, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" })
                {
                    string cwd = "/";
                    string pendingUser = null;
                    bool authed = false;
                    long restOffset = 0;

                    SendReply(writer, 220, "LoopbackFtpServer Ready");

                    string rawLine;
                    while (_running && (rawLine = reader.ReadLine()) != null)
                    {
                        LogWire("C -> S: " + (rawLine.StartsWith("PASS ", StringComparison.OrdinalIgnoreCase) ? "PASS ******" : rawLine));

                        int sp = rawLine.IndexOf(' ');
                        string cmd = (sp > 0 ? rawLine.Substring(0, sp) : rawLine).Trim().ToUpperInvariant();
                        string arg = sp > 0 ? rawLine.Substring(sp + 1).Trim() : "";

                        if (cmd == "AUTH")
                        {
                            // Loopback runs PlainFTP; reject AUTH TLS cleanly so Auto mode falls back to PlainFTP
                            SendReply(writer, 502, "TLS not enabled on loopback simulator");
                            continue;
                        }
                        if (cmd == "USER")
                        {
                            pendingUser = arg;
                            SendReply(writer, 331, "Username OK, need password");
                            continue;
                        }
                        if (cmd == "PASS")
                        {
                            if (pendingUser == _expectedUser && arg == _expectedPass)
                            {
                                authed = true;
                                SendReply(writer, 230, "User logged in");
                            }
                            else
                            {
                                SendReply(writer, 530, "Login incorrect");
                            }
                            continue;
                        }
                        if (cmd == "OPTS" || cmd == "TYPE" || cmd == "NOOP" || cmd == "PBSZ" || cmd == "PROT")
                        {
                            SendReply(writer, 200, "OK");
                            continue;
                        }
                        if (cmd == "QUIT")
                        {
                            SendReply(writer, 221, "Bye");
                            break;
                        }

                        if (!authed)
                        {
                            SendReply(writer, 530, "Not logged in");
                            continue;
                        }

                        switch (cmd)
                        {
                            case "PWD":
                            case "XPWD":
                                SendReply(writer, 257, $"\"{cwd}\" is current directory");
                                break;

                            case "CWD":
                            {
                                string targetVPath = ResolveVirtualPath(cwd, arg);
                                string phys = MapToPhysical(targetVPath);
                                if (Directory.Exists(phys))
                                {
                                    cwd = targetVPath;
                                    SendReply(writer, 250, $"CWD successful to {cwd}");
                                }
                                else
                                {
                                    SendReply(writer, 550, "No such directory");
                                }
                                break;
                            }

                            case "CDUP":
                            {
                                cwd = ResolveVirtualPath(cwd, "..");
                                SendReply(writer, 250, $"CDUP to {cwd}");
                                break;
                            }

                            case "MKD":
                            case "XMKD":
                            {
                                if (Interlocked.Decrement(ref _failNextMkdCount) >= 0)
                                {
                                    SendReply(writer, 553, "Simulated transient MKD failure (File name not allowed)");
                                    break;
                                }
                                Interlocked.CompareExchange(ref _failNextMkdCount, 0, -1);

                                string targetVPath = ResolveVirtualPath(cwd, arg);
                                string phys = MapToPhysical(targetVPath);
                                string parentPhys = Path.GetDirectoryName(phys);
                                if (!string.IsNullOrEmpty(parentPhys) && !Directory.Exists(parentPhys))
                                {
                                    SendReply(writer, MissingParentStatusCode, "Parent directory does not exist");
                                }
                                else if (Directory.Exists(phys) || File.Exists(phys))
                                {
                                    SendReply(writer, 550, "Directory already exists");
                                }
                                else
                                {
                                    Directory.CreateDirectory(phys);
                                    SendReply(writer, 257, $"\"{targetVPath}\" created");
                                }
                                break;
                            }

                            case "RMD":
                            case "XRMD":
                            {
                                string phys = MapToPhysical(ResolveVirtualPath(cwd, arg));
                                if (Directory.Exists(phys))
                                {
                                    Directory.Delete(phys, true);
                                    SendReply(writer, 250, "Directory removed");
                                }
                                else
                                {
                                    SendReply(writer, 550, "Directory not found");
                                }
                                break;
                            }

                            case "DELE":
                            {
                                string phys = MapToPhysical(ResolveVirtualPath(cwd, arg));
                                if (File.Exists(phys))
                                {
                                    File.Delete(phys);
                                    SendReply(writer, 250, "File deleted");
                                }
                                else
                                {
                                    SendReply(writer, 550, "File not found");
                                }
                                break;
                            }

                            case "SIZE":
                            {
                                string phys = MapToPhysical(ResolveVirtualPath(cwd, arg));
                                if (File.Exists(phys))
                                    SendReply(writer, 213, new FileInfo(phys).Length.ToString(CultureInfo.InvariantCulture));
                                else
                                    SendReply(writer, 550, "File not found");
                                break;
                            }

                            case "REST":
                            {
                                if (long.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out long pos) && pos >= 0)
                                {
                                    restOffset = pos;
                                    SendReply(writer, 350, $"Restarting at {restOffset}");
                                }
                                else
                                {
                                    restOffset = 0;
                                    SendReply(writer, 501, "Invalid REST offset");
                                }
                                break;
                            }

                            case "PASV":
                            {
                                pasvListener?.Stop();
                                pasvListener = new TcpListener(IPAddress.Loopback, 0);
                                pasvListener.Start();
                                int dataPort = ((IPEndPoint)pasvListener.LocalEndpoint).Port;
                                int p1 = dataPort / 256;
                                int p2 = dataPort % 256;
                                SendReply(writer, 227, $"Entering Passive Mode (127,0,0,1,{p1},{p2})");
                                break;
                            }

                            case "LIST":
                            {
                                if (pasvListener == null)
                                {
                                    SendReply(writer, 425, "Use PASV first");
                                    break;
                                }
                                string listArg = string.IsNullOrEmpty(arg) || arg.StartsWith("-") ? "" : arg;
                                string targetVPath = string.IsNullOrEmpty(listArg) ? cwd : ResolveVirtualPath(cwd, listArg);
                                string phys = MapToPhysical(targetVPath);
                                if (!Directory.Exists(phys))
                                {
                                    pasvListener.Stop();
                                    pasvListener = null;
                                    SendReply(writer, 550, "Directory not found");
                                    break;
                                }

                                SendReply(writer, 150, "Opening ASCII mode data connection for file list");
                                using (var dataClient = pasvListener.AcceptTcpClient())
                                using (var dataWriter = new StreamWriter(dataClient.GetStream(), new UTF8Encoding(false)) { NewLine = "\r\n" })
                                {
                                    dataWriter.WriteLine("total 8");
                                    if (InjectFakeSymlinkInRootList && targetVPath == "/")
                                    {
                                        dataWriter.WriteLine("lrwxrwxrwx   1 user group         11 Nov 30 08:00 www -> public_html");
                                        dataWriter.WriteLine("-rw-------   1 user group         24 Nov 30 08:00 .ftpquota");
                                    }

                                    foreach (string d in Directory.GetDirectories(phys))
                                    {
                                        var di = new DirectoryInfo(d);
                                        string dt = di.LastWriteTime.ToString("MMM dd HH:mm", CultureInfo.InvariantCulture);
                                        dataWriter.WriteLine($"drwxr-xr-x   2 user group       4096 {dt} {di.Name}");
                                    }
                                    foreach (string f in Directory.GetFiles(phys))
                                    {
                                        var fi = new FileInfo(f);
                                        bool olderThanSixMonths = fi.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-180);
                                        string dt = olderThanSixMonths
                                            ? fi.LastWriteTime.ToString("MMM dd  yyyy", CultureInfo.InvariantCulture)
                                            : fi.LastWriteTime.ToString("MMM dd HH:mm", CultureInfo.InvariantCulture);
                                        dataWriter.WriteLine($"-rw-r--r--   1 user group {fi.Length,10} {dt} {fi.Name}");
                                    }
                                    dataWriter.Flush();
                                }
                                pasvListener.Stop();
                                pasvListener = null;
                                SendReply(writer, 226, "Transfer complete");
                                break;
                            }

                            case "STOR":
                            {
                                if (pasvListener == null)
                                {
                                    SendReply(writer, 425, "Use PASV first");
                                    break;
                                }
                                string targetVPath = ResolveVirtualPath(cwd, arg);
                                string phys = MapToPhysical(targetVPath);
                                string parentPhys = Path.GetDirectoryName(phys);
                                if (string.IsNullOrEmpty(parentPhys) || !Directory.Exists(parentPhys))
                                {
                                    pasvListener.Stop();
                                    pasvListener = null;
                                    SendReply(writer, MissingParentStatusCode,
                                        MissingParentStatusCode == 553
                                            ? "Can't open that file: No such file or directory"
                                            : "The system cannot find the path specified");
                                    break;
                                }

                                SendReply(writer, 150, "Accepted data connection");
                                using (var dataClient = pasvListener.AcceptTcpClient())
                                using (var dataStream = dataClient.GetStream())
                                using (var fs = new FileStream(phys, FileMode.Create, FileAccess.Write, FileShare.None))
                                {
                                    dataStream.CopyTo(fs);
                                }
                                pasvListener.Stop();
                                pasvListener = null;
                                SendReply(writer, 226, "File successfully transferred");
                                break;
                            }

                            case "RETR":
                            {
                                if (pasvListener == null)
                                {
                                    SendReply(writer, 425, "Use PASV first");
                                    break;
                                }
                                string phys = MapToPhysical(ResolveVirtualPath(cwd, arg));
                                if (!File.Exists(phys))
                                {
                                    pasvListener.Stop();
                                    pasvListener = null;
                                    SendReply(writer, 550, "Can't open file");
                                    break;
                                }

                                SendReply(writer, 150, "Accepted data connection");
                                using (var dataClient = pasvListener.AcceptTcpClient())
                                using (var dataStream = dataClient.GetStream())
                                using (var fs = File.OpenRead(phys))
                                {
                                    if (restOffset > 0 && restOffset < fs.Length)
                                        fs.Seek(restOffset, SeekOrigin.Begin);
                                    else if (restOffset >= fs.Length)
                                        fs.Seek(0, SeekOrigin.End);
                                    restOffset = 0;
                                    fs.CopyTo(dataStream);
                                }
                                pasvListener.Stop();
                                pasvListener = null;
                                SendReply(writer, 226, "File successfully transferred");
                                break;
                            }

                            default:
                                SendReply(writer, 502, $"Command {cmd} not implemented");
                                break;
                        }
                    }
                }
            }
            catch
            {
                // Client disconnected
            }
            finally
            {
                try { pasvListener?.Stop(); } catch { }
            }
        }

        private void SendReply(StreamWriter writer, int code, string message)
        {
            string line = $"{code} {message}";
            LogWire("S -> C: " + line);
            writer.WriteLine(line);
        }

        private static string ResolveVirtualPath(string cwd, string arg)
        {
            string raw = string.IsNullOrWhiteSpace(arg)
                ? cwd
                : (arg.StartsWith("/") ? arg : cwd.TrimEnd('/') + "/" + arg);

            var stack = new List<string>();
            foreach (string seg in raw.Replace('\\', '/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg == ".") continue;
                if (seg == "..")
                {
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                }
                else
                {
                    stack.Add(seg);
                }
            }
            return "/" + string.Join("/", stack);
        }

        private string MapToPhysical(string virtualPath)
        {
            string rel = virtualPath.Trim('/').Replace('/', Path.DirectorySeparatorChar);
            string full = string.IsNullOrEmpty(rel) ? _rootDir : Path.GetFullPath(Path.Combine(_rootDir, rel));
            if (!full.StartsWith(_rootDir, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Virtual path escaped root.");
            return full;
        }

        public void Dispose()
        {
            _running = false;
            try { _listener.Stop(); } catch { }
        }
    }
}
