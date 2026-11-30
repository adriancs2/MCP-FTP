using MCP_FTP_Debug_Tool.Harness;
using MCP_FTP_Debug_Tool.Suites;
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MCP_FTP_Debug_Tool.UI
{
    public class DebugMainForm : Form
    {
        private TextBox _txtProfilesDir;
        private ComboBox _cboProfiles;
        private Button _btnRunOffline;
        private Button _btnRunLive;
        private Button _btnOpenReport;
        private Label _lblSummary;
        private DataGridView _grid;
        private TextBox _txtLog;
        private string _lastReportPath;

        public DebugMainForm()
        {
            Text = "MCP-FTP Diagnostic & Bug Detection Tool";
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(980, 680);
            MinimumSize = new Size(820, 540);
            Font = new Font("Segoe UI", 9.25f);

            BuildUi();
            RefreshProfilesDropdown();
        }

        private void BuildUi()
        {
            var topPanel = new Panel { Dock = DockStyle.Top, Height = 96, Padding = new Padding(12) };

            var lblDir = new Label { Text = "Profiles Dir:", Location = new Point(12, 16), Size = new Size(78, 22) };
            _txtProfilesDir = new TextBox
            {
                Location = new Point(92, 13),
                Size = new Size(340, 24),
                Text = Directory.Exists(@"C:\tools\mcp-ftp\profiles")
                    ? @"C:\tools\mcp-ftp\profiles"
                    : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "profiles")
            };
            var btnBrowse = new Button { Text = "Browse...", Location = new Point(438, 12), Size = new Size(75, 26) };
            btnBrowse.Click += (s, e) =>
            {
                using (var dlg = new FolderBrowserDialog { SelectedPath = _txtProfilesDir.Text })
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        _txtProfilesDir.Text = dlg.SelectedPath;
                        RefreshProfilesDropdown();
                    }
                }
            };

            var btnReload = new Button { Text = "Reload", Location = new Point(518, 12), Size = new Size(65, 26) };
            btnReload.Click += (s, e) => RefreshProfilesDropdown();

            var lblProf = new Label { Text = "Live Profile:", Location = new Point(596, 16), Size = new Size(74, 22) };
            _cboProfiles = new ComboBox
            {
                Location = new Point(672, 13),
                Size = new Size(180, 24),
                DropDownStyle = ComboBoxStyle.DropDownList
            };

            _btnRunOffline = new Button
            {
                Text = "Run Offline Suite (Loopback FTP + Unit + MCP)",
                Location = new Point(12, 50),
                Size = new Size(305, 34),
                BackColor = Color.FromArgb(38, 99, 180),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };
            _btnRunOffline.Click += async (s, e) => await RunSuiteAsync(liveMode: false);

            _btnRunLive = new Button
            {
                Text = "Run Safe Live Server Sandbox Test",
                Location = new Point(326, 50),
                Size = new Size(240, 34),
                BackColor = Color.FromArgb(42, 122, 75),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat
            };
            _btnRunLive.Click += async (s, e) => await RunSuiteAsync(liveMode: true);

            _btnOpenReport = new Button
            {
                Text = "Open Markdown Report",
                Location = new Point(575, 50),
                Size = new Size(160, 34),
                Enabled = false
            };
            _btnOpenReport.Click += (s, e) =>
            {
                if (!string.IsNullOrEmpty(_lastReportPath) && File.Exists(_lastReportPath))
                    Process.Start(new ProcessStartInfo(_lastReportPath) { UseShellExecute = true });
            };

            _lblSummary = new Label
            {
                Text = "Ready. Offline suite needs NO external FTP server.",
                Location = new Point(745, 58),
                Size = new Size(215, 24),
                ForeColor = Color.DimGray
            };

            topPanel.Controls.AddRange(new Control[]
            {
                lblDir, _txtProfilesDir, btnBrowse, btnReload, lblProf, _cboProfiles,
                _btnRunOffline, _btnRunLive, _btnOpenReport, _lblSummary
            });

            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                SplitterDistance = 300,
                Padding = new Padding(12, 0, 12, 12)
            };

            _grid = new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                BackgroundColor = Color.White
            };
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Status", FillWeight = 10 });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Category", FillWeight = 16 });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Test Case", FillWeight = 36 });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Time", FillWeight = 10 });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Details / Error", FillWeight = 38 });

            _txtLog = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Consolas", 9f),
                BackColor = Color.FromArgb(24, 26, 31),
                ForeColor = Color.FromArgb(226, 232, 240)
            };

            split.Panel1.Controls.Add(_grid);
            split.Panel2.Controls.Add(_txtLog);

            Controls.Add(split);
            Controls.Add(topPanel);
        }

        private void RefreshProfilesDropdown()
        {
            _cboProfiles.Items.Clear();
            var list = LiveProfileTests.DiscoverExternalProfiles(_txtProfilesDir.Text.Trim());
            foreach (string p in list)
                _cboProfiles.Items.Add(p);

            if (_cboProfiles.Items.Count > 0)
                _cboProfiles.SelectedIndex = 0;

            _btnRunLive.Enabled = _cboProfiles.Items.Count > 0;
        }

        private void AppendLogSafe(string line)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(AppendLogSafe), line);
                return;
            }
            _txtLog.AppendText(line + Environment.NewLine);
        }

        private async Task RunSuiteAsync(bool liveMode)
        {
            string selectedProfile = _cboProfiles.SelectedItem?.ToString();
            string profilesDir = _txtProfilesDir.Text.Trim();

            if (liveMode && string.IsNullOrWhiteSpace(selectedProfile))
            {
                MessageBox.Show(this, "Select a live FTP profile first.", "No Profile", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _btnRunOffline.Enabled = false;
            _btnRunLive.Enabled = false;
            _grid.Rows.Clear();
            _txtLog.Clear();
            _lblSummary.ForeColor = Color.DarkBlue;
            _lblSummary.Text = "Running diagnostics...";

            var suiteReport = new TestSuiteReport
            {
                Mode = liveMode ? "live_sandbox" : "offline_loopback_and_unit",
                TargetProfile = liveMode ? selectedProfile : null
            };
            var runner = new DiagnosticRunner(AppendLogSafe);
            var sw = Stopwatch.StartNew();

            await Task.Run(() =>
            {
                if (liveMode)
                    LiveProfileTests.RunLiveSandbox(runner, suiteReport, profilesDir, selectedProfile);
                else
                    CoreAndSyncTests.RunAll(runner, suiteReport);
            });

            sw.Stop();
            suiteReport.FinishedUtc = DateTime.UtcNow;
            suiteReport.DurationMs = sw.ElapsedMilliseconds;
            _lastReportPath = DiagnosticRunner.WriteMarkdownReport(suiteReport);
            AppendLogSafe($"Report saved: {_lastReportPath}");

            foreach (var r in suiteReport.Results)
            {
                int idx = _grid.Rows.Add(
                    r.Passed ? "PASS" : "FAIL",
                    r.Category,
                    r.Name,
                    $"{r.DurationMs} ms",
                    r.Passed ? r.Details : r.Error
                );
                _grid.Rows[idx].DefaultCellStyle.ForeColor = r.Passed ? Color.FromArgb(24, 110, 56) : Color.FromArgb(180, 35, 35);
            }

            _lblSummary.ForeColor = suiteReport.Failed == 0 ? Color.FromArgb(24, 110, 56) : Color.FromArgb(180, 35, 35);
            _lblSummary.Text = $"{suiteReport.Passed}/{suiteReport.Total} passed ({suiteReport.DurationMs} ms)";
            _btnOpenReport.Enabled = true;
            _btnRunOffline.Enabled = true;
            _btnRunLive.Enabled = _cboProfiles.Items.Count > 0;
        }
    }
}
