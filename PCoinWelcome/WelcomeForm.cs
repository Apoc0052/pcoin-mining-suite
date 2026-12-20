using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using System.Xml.Linq;

namespace PCoinWelcome
{
    public sealed class WelcomeForm : Form
    {
        private readonly string terminalPath;
        private readonly Label status;
        private readonly CheckBox welcomeStartup;
        private readonly CheckBox miningResumeStartup;
        private bool updatingStartupOptions;
        private const string WelcomeTask = @"\PCoinCommunityWelcome";
        private const string RecoveryTask = @"\PCoinCommunityMiningRecovery";

        public WelcomeForm()
        {
            string root = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))?.Parent?.FullName ?? AppContext.BaseDirectory;
            terminalPath = Path.Combine(root, "Tools", "PCoinMinerTerminal", "PCoinMinerTerminal.exe");
            Text = "PCoin Community Mining Suite";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(650, 430);
            BackColor = Color.FromArgb(24, 29, 38);
            ForeColor = Color.White;
            var heading = new Label { Text = "PCoin Community Mining Suite", Font = new Font("Segoe UI", 21, FontStyle.Bold), AutoSize = true, Location = new Point(35, 30) };
            var start = new Button { Text = "START MINER TERMINAL", Location = new Point(40, 120), Size = new Size(260, 60) };
            start.Click += (_, _) => StartTerminal();
            var stop = new Button { Text = "STOP MINING", Location = new Point(330, 120), Size = new Size(260, 60) };
            stop.Click += (_, _) => MessageBox.Show("Safe Stop is not enabled yet. No processes have been stopped.", "PCoin Mining");
            welcomeStartup = new CheckBox { Text = "Start Welcome page with Windows", AutoSize = true, Location = new Point(42, 210), ForeColor = Color.White };
            miningResumeStartup = new CheckBox { Text = "Resume last mining session with Windows", AutoSize = true, Location = new Point(42, 245), ForeColor = Color.White };
            status = new Label { Text = "Ready", Location = new Point(42, 290), Size = new Size(550, 40), ForeColor = Color.LightGreen };
            var footer = new Label { Text = "Independent community release — not an official PCoin product.", Location = new Point(40, 385), Size = new Size(570, 25), ForeColor = Color.Gray };
            Controls.AddRange(new Control[] { heading, start, stop, welcomeStartup, miningResumeStartup, status, footer });
            try
            {
                bool w = IsTaskEnabled(WelcomeTask), r = IsTaskEnabled(RecoveryTask);
                if (w && r) { SetTaskEnabled(RecoveryTask, false); r = false; }
                updatingStartupOptions = true;
                welcomeStartup.Checked = w;
                miningResumeStartup.Checked = r;
                updatingStartupOptions = false;
                welcomeStartup.CheckedChanged += WelcomeStartupChanged;
                miningResumeStartup.CheckedChanged += MiningResumeStartupChanged;
            }
            catch (Exception ex)
            {
                updatingStartupOptions = false;
                status.Text = "Could not read startup settings.";
                MessageBox.Show("Could not read the Windows startup tasks:\n" + ex.Message, "PCoin Startup Settings", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static string RunSchtasks(params string[] args)
        {
            var si = new ProcessStartInfo { FileName = "schtasks.exe", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string a in args) si.ArgumentList.Add(a);
            using var p = Process.Start(si) ?? throw new InvalidOperationException("Could not start schtasks.exe.");
            string output = p.StandardOutput.ReadToEnd(), error = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? output : error);
            return output;
        }


        private static bool TryGetTaskState(string task, out bool enabled)
        {
            var si = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            si.ArgumentList.Add("/Query");
            si.ArgumentList.Add("/TN");
            si.ArgumentList.Add(task);
            si.ArgumentList.Add("/V");
            si.ArgumentList.Add("/FO");
            si.ArgumentList.Add("LIST");

            using var p = Process.Start(si) ??
                throw new InvalidOperationException("Could not start schtasks.exe.");

            string output = p.StandardOutput.ReadToEnd();
            string error = p.StandardError.ReadToEnd();
            p.WaitForExit();

            if (p.ExitCode != 0)
            {
                string message = error + " " + output;

                if (message.Contains("cannot find", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
                    message.Contains("not found", StringComparison.OrdinalIgnoreCase))
                {
                    enabled = false;
                    return false;
                }

                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(error) ? output : error);
            }

            string? line = output.Split(new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(x => x.TrimStart().StartsWith(
                    "Scheduled Task State:", StringComparison.OrdinalIgnoreCase));

            if (line == null)
                throw new InvalidOperationException(
                    "Could not determine whether task " + task + " is enabled.");

            enabled = line.Split(':', 2)[1].Trim()
                .Equals("Enabled", StringComparison.OrdinalIgnoreCase);

            return true;
        }

        private static bool IsTaskEnabled(string task)
        {
            return TryGetTaskState(task, out bool enabled) && enabled;
        }

        private static void SetTaskEnabled(string task, bool enabled)
        {
            bool exists = TryGetTaskState(task, out _);

            if (!exists)
            {
                if (!enabled) return;

                string root = Directory.GetParent(
                    AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))
                    ?.Parent?.FullName ?? AppContext.BaseDirectory;

                string action;

                if (task == WelcomeTask)
                {
                    string welcomeExe = Path.Combine(
                        AppContext.BaseDirectory, "PCoinWelcome.exe");

                    if (!File.Exists(welcomeExe))
                        throw new FileNotFoundException(
                            "Welcome executable not found.", welcomeExe);

                    action = "\"" + welcomeExe + "\"";
                }
                else if (task == RecoveryTask)
                {
                    string script = Path.Combine(
                        root, "Miner", "PCoin-Startup-Recovery.ps1");

                    if (!File.Exists(script))
                        throw new FileNotFoundException(
                            "Mining recovery script not found.", script);

                    string powershell = Path.Combine(
                        Environment.SystemDirectory,
                        "WindowsPowerShell", "v1.0", "powershell.exe");

                    action = "\"" + powershell +
                        "\" -NoProfile -ExecutionPolicy Bypass -File \"" +
                        script + "\"";
                }
                else
                {
                    throw new InvalidOperationException(
                        "Unknown PCoin startup task: " + task);
                }

                                RunSchtasks(
                    "/Create", "/F",
                    "/TN", task,
                    "/SC", "ONLOGON",
                    "/TR", action);
            }
            else
            {
                RunSchtasks("/Change", "/TN", task,
                    enabled ? "/ENABLE" : "/DISABLE");
            }
        }

                       private void ApplyStartupSelection(bool welcomeChanged)
        {
            if (updatingStartupOptions) return;

            bool w = welcomeStartup.Checked;
            bool r = miningResumeStartup.Checked;

            try
            {
                _ = IsTaskEnabled(WelcomeTask);
                _ = IsTaskEnabled(RecoveryTask);

                if (welcomeChanged && w) r = false;
                else if (!welcomeChanged && r) w = false;

                if (!w) SetTaskEnabled(WelcomeTask, false);
                if (!r) SetTaskEnabled(RecoveryTask, false);
                if (w) SetTaskEnabled(WelcomeTask, true);
                if (r) SetTaskEnabled(RecoveryTask, true);

                updatingStartupOptions = true;
                welcomeStartup.Checked = w;
                miningResumeStartup.Checked = r;
                updatingStartupOptions = false;

                status.Text = w
                    ? "Welcome page will open at Windows sign-in."
                    : r
                        ? "Mining session will resume at Windows sign-in."
                        : "Automatic startup is disabled.";
            }
            catch (Exception ex)
            {
                updatingStartupOptions = true;
                try
                {
                    welcomeStartup.Checked = IsTaskEnabled(WelcomeTask);
                    miningResumeStartup.Checked = IsTaskEnabled(RecoveryTask);
                }
                catch
                {
                    welcomeStartup.Checked = false;
                    miningResumeStartup.Checked = false;
                }

                updatingStartupOptions = false;
                status.Text = "Could not update startup settings.";
                MessageBox.Show(
                    "Could not update the Windows startup tasks:\n" + ex.Message,
                    "PCoin Startup Settings",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private void WelcomeStartupChanged(object? sender, EventArgs e) => ApplyStartupSelection(true);
        private void MiningResumeStartupChanged(object? sender, EventArgs e) => ApplyStartupSelection(false);

        private void StartTerminal()
        {
            if (!File.Exists(terminalPath)) { status.Text = "Terminal executable not found."; MessageBox.Show(terminalPath); return; }
            foreach (Process existing in Process.GetProcessesByName("PCoinMinerTerminal"))
            {
                try
                {
                    string runningPath = existing.MainModule?.FileName ?? "";
                    if (!string.IsNullOrWhiteSpace(runningPath) && string.Equals(Path.GetFullPath(runningPath), Path.GetFullPath(terminalPath), StringComparison.OrdinalIgnoreCase))
                    { status.Text = "Terminal is already running."; MessageBox.Show("The PCoin Miner Terminal is already running."); return; }
                }
                catch { }
                finally { existing.Dispose(); }
            }
            try
            {
                Process.Start(new ProcessStartInfo { FileName = terminalPath, WorkingDirectory = Path.GetDirectoryName(terminalPath)!, UseShellExecute = true });
                status.Text = "Terminal launch requested.";
            }
            catch (Exception ex) { status.Text = "Launch failed."; MessageBox.Show(ex.Message); }
        }
    }
}
