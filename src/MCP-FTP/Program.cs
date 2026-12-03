using MCP_FTP.Core;
using MCP_FTP.Ftp;
using MCP_FTP.Tools;
using MCP_FTP.UI;
using Newtonsoft.Json;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

namespace MCP_FTP
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            ServicePointManager.ServerCertificateValidationCallback = (sender, cert, chain, sslPolicyErrors) => true;

            if (args != null && args.Length > 0)
            {
                string cmd = args[0].ToLowerInvariant();
                if (cmd == "--help" || cmd == "-h" || cmd == "/?")
                {
                    PrintCliUsage();
                    return 0;
                }

                if (cmd == "--version" || cmd == "-v")
                {
                    var v = Assembly.GetExecutingAssembly().GetName().Version;
                    Console.WriteLine($"mcp-ftp {v.Major}.{v.Minor}.{v.Build}");
                    return 0;
                }

                if (cmd == "--ui" || cmd == "--create-profile" || cmd == "--edit-profile")
                {
                    return HandleProfileCli(cmd, args);
                }

                try
                {
                    if (cmd == "--sync")
                    {
                        if (args.Length < 2)
                            throw new ArgumentException("Usage: mcp-ftp.exe --sync <profile> [--force] [--verify]");

                        string profileName = args[1];
                        bool forceAll = args.Skip(2).Any(a => a.Equals("--force", StringComparison.OrdinalIgnoreCase));
                        bool verifyRemote = args.Skip(2).Any(a => a.Equals("--verify", StringComparison.OrdinalIgnoreCase));
                        bool prune = args.Skip(2).Any(a => a.Equals("--prune", StringComparison.OrdinalIgnoreCase));
                        var report = FtpSyncEngine.SyncProfile(profileName, forceAll, verifyRemote, prune);
                        Console.WriteLine(JsonConvert.SerializeObject(report, Formatting.Indented));
                        return report.Errors.Count == 0 ? 0 : 1;
                    }

                    if (cmd == "--upload")
                    {
                        if (args.Length < 3)
                            throw new ArgumentException("Usage: mcp-ftp.exe --upload <profile> <path1> [path2 ...] [--all]");

                        bool includeExcluded = args.Skip(2).Any(a => a.Equals("--all", StringComparison.OrdinalIgnoreCase));
                        var targets = args.Skip(2).Where(a => !a.Equals("--all", StringComparison.OrdinalIgnoreCase));
                        var report = FtpTargetedUpload.UploadPaths(args[1], targets, includeExcluded);
                        Console.WriteLine(JsonConvert.SerializeObject(report, Formatting.Indented));
                        return report.Errors.Count == 0 ? 0 : 1;
                    }

                    if (cmd == "--delete-dirs")
                    {
                        if (args.Length < 3)
                            throw new ArgumentException("Usage: mcp-ftp.exe --delete-dirs <profile> <dir1> [dir2 ...]");

                        var report = FtpSyncEngine.DeleteRemoteDirs(args[1], args.Skip(2));
                        Console.WriteLine(JsonConvert.SerializeObject(report, Formatting.Indented));
                        return report.Errors.Count == 0 ? 0 : 1;
                    }

                    if (cmd == "--list-remote")
                    {
                        if (args.Length < 2)
                            throw new ArgumentException("Usage: mcp-ftp.exe --list-remote <profile> [--all]");

                        string profileName = args[1];
                        bool includeExcluded = args.Skip(2).Any(a => a.Equals("--all", StringComparison.OrdinalIgnoreCase));
                        var files = FtpSyncEngine.ListRemoteFiles(profileName, "", includeExcluded);
                        Console.WriteLine(JsonConvert.SerializeObject(files, Formatting.Indented));
                        return 0;
                    }

                    if (cmd == "--read-remote")
                    {
                        if (args.Length < 3)
                            throw new ArgumentException("Usage: mcp-ftp.exe --read-remote <profile> <remote_path> [tail_lines]");

                        string profileName = args[1];
                        string remotePath = args[2];
                        int tailLines = (args.Length > 3 && int.TryParse(args[3], out int tl)) ? tl : 0;
                        var result = FtpSyncEngine.ReadRemoteTextFile(profileName, remotePath, tailLines);
                        Console.WriteLine(JsonConvert.SerializeObject(result, Formatting.Indented));
                        return 0;
                    }

                    if (cmd == "--download")
                    {
                        if (args.Length < 3)
                            throw new ArgumentException("Usage: mcp-ftp.exe --download <profile> <remote_file1> [remote_file2 ...]");

                        string profileName = args[1];
                        var files = new string[args.Length - 2];
                        Array.Copy(args, 2, files, 0, files.Length);
                        var report = FtpSyncEngine.DownloadRemoteFiles(profileName, files);
                        Console.WriteLine(JsonConvert.SerializeObject(report, Formatting.Indented));
                        return 0;
                    }

                    if (cmd == "--download-all")
                    {
                        if (args.Length < 2)
                            throw new ArgumentException("Usage: mcp-ftp.exe --download-all <profile> [custom_local_dir]");

                        string profileName = args[1];
                        string customLocalDir = args.Length > 2 ? args[2] : null;
                        var report = FtpSyncEngine.DownloadAllRemoteFiles(profileName, "", customLocalDir);
                        Console.WriteLine(JsonConvert.SerializeObject(report, Formatting.Indented));
                        return 0;
                    }

                    Console.Error.WriteLine($"Unknown CLI option '{args[0]}'. Run 'mcp-ftp.exe --help' for usage, or run with no arguments for MCP stdio mode.");
                    return 1;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("Error: " + ex.Message);
                    return 1;
                }
            }

            // Default: MCP JSON-RPC stdio server
            var utf8 = new UTF8Encoding(false);
            try
            {
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
                Console.SetIn(new StreamReader(Console.OpenStandardInput(), utf8));
            }
            catch { }

            var server = new McpServer();
            server.Run();
            return 0;
        }

        private static void PrintCliUsage()
        {
            Console.WriteLine("mcp-ftp - MCP FTP/FTPS Auto-Sync Server & CLI");
            Console.WriteLine("Usage:");
            Console.WriteLine("  (no arguments)                                   Start MCP JSON-RPC stdio server");
            Console.WriteLine("  mcp-ftp.exe --ui [profile]                       Open WinForms profile creator/editor");
            Console.WriteLine("  mcp-ftp.exe --create-profile [options]           Create profile (UI or --show-ui false)");
            Console.WriteLine("  mcp-ftp.exe --edit-profile <profile> [options]   Edit profile (UI or --show-ui false)");
            Console.WriteLine("  mcp-ftp.exe --sync <profile> [--force] [--verify] [--prune]  Sync local folder to FTP");
            Console.WriteLine("  mcp-ftp.exe --upload <profile> <p1> [p2 ...] [--all]  Upload only these files/folders");
            Console.WriteLine("  mcp-ftp.exe --delete-dirs <profile> <d1> [d2 ...] Remove empty remote folders");
            Console.WriteLine("  mcp-ftp.exe --list-remote <profile> [--all]      List remote files recursively");
            Console.WriteLine("  mcp-ftp.exe --read-remote <profile> <path> [n]   Read remote UTF-8 file (optional tail lines)");
            Console.WriteLine("  mcp-ftp.exe --download <profile> <f1> [f2 ...]   Download specific remote files");
            Console.WriteLine("  mcp-ftp.exe --download-all <profile> [local_dir] Download full remote workspace");
            Console.WriteLine("  mcp-ftp.exe --version | --help                   Show version or this help");
        }

        private static int HandleProfileCli(string cmd, string[] args)
        {
            var draft = new ProfileDraft();
            bool? showUiFlag = cmd == "--ui" ? (bool?)true : null;
            bool testConnection = true;
            bool explicitTest = false;
            bool overwrite = false;
            string positionalProfile = null;

            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                string lower = a.ToLowerInvariant();

                if (!a.StartsWith("-") && positionalProfile == null && i == 1)
                {
                    positionalProfile = a;
                    continue;
                }

                if (lower == "--show-ui" || lower == "--ui")
                {
                    if (i + 1 < args.Length && bool.TryParse(args[i + 1], out bool bUi))
                    {
                        showUiFlag = bUi;
                        i++;
                    }
                    else
                    {
                        showUiFlag = true;
                    }
                }
                else if (lower == "--headless" || lower == "--no-ui")
                {
                    showUiFlag = false;
                }
                else if (lower == "--no-test")
                {
                    testConnection = false;
                    explicitTest = true;
                }
                else if (lower == "--overwrite" || lower == "--force")
                {
                    overwrite = true;
                }
                else if (i + 1 < args.Length)
                {
                    string val = args[++i];
                    switch (lower)
                    {
                        case "--profile": draft.ProfileName = val; break;
                        case "--host": draft.Host = val; break;
                        case "--port": if (int.TryParse(val, out int p)) draft.Port = p; break;
                        case "--security": draft.SecurityMode = val; break;
                        case "--user":
                        case "--username": draft.Username = val; break;
                        case "--pass":
                        case "--password": draft.Password = val; break;
                        case "--local": draft.LocalFolder = val; break;
                        case "--remote": draft.RemoteFolder = val; break;
                        case "--url": draft.WebsiteUrl = val; break;
                        case "--excludes": draft.Excludes = val; break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(draft.ProfileName) && !string.IsNullOrWhiteSpace(positionalProfile))
                draft.ProfileName = positionalProfile;

            bool isEdit = cmd == "--edit-profile" || (cmd == "--ui" && !string.IsNullOrWhiteSpace(positionalProfile) && ProfileStore.Exists(positionalProfile));
            bool hasFullHeadless = !string.IsNullOrWhiteSpace(draft.ProfileName)
                && !string.IsNullOrWhiteSpace(draft.Host)
                && !string.IsNullOrWhiteSpace(draft.Username)
                && !string.IsNullOrEmpty(draft.Password);

            bool showUi = showUiFlag ?? (isEdit ? !draft.HasAnyEditField : !hasFullHeadless);

            if (showUi)
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var form = new ProfileEditorForm(isEdit ? draft.ProfileName : null, draft))
                {
                    // Spend a hidden-launch SW_HIDE on a harmless first ShowWindow (see UiRunner).
                    NativeWin.ShowWindow(form.Handle, NativeWin.SW_HIDE);
                    form.Shown += (s, e) =>
                    {
                        if (!NativeWin.IsWindowVisible(form.Handle))
                            NativeWin.ShowWindow(form.Handle, NativeWin.SW_SHOWNORMAL);
                        form.Activate();
                    };
                    var res = form.ShowDialog();
                    return res == DialogResult.OK ? 0 : 1;
                }
            }

            try
            {
                object summary = isEdit
                    ? ProfileManager.EditHeadless(draft.ProfileName, draft, testConnection, explicitTest)
                    : ProfileManager.CreateHeadless(draft, overwrite, testConnection);
                Console.WriteLine(JsonConvert.SerializeObject(summary, Formatting.Indented));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }
    }
}
