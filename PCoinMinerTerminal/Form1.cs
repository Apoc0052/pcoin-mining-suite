using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PCoinMinerTerminal;

public partial class Form1 : Form
{
    private readonly RichTextBox terminal = new();
    private readonly Label statusValue = new();
    private readonly Label hashValue = new();
    private readonly Label sharesValue = new();
    private readonly Label endpointValue = new();
    private readonly Label donationValue = new();
    private readonly System.Windows.Forms.Timer refreshTimer = new() { Interval = 5000 };
    private static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private bool refreshing;
    private bool hostMode;
    private string? hostedMode;
    private int hostedThreads;
    private Process? hostedMiner;
    private readonly System.Windows.Forms.Timer donationLogTimer = new() { Interval = 1000 };
    private string? hostedLogPath;
    private long hostedLogPosition;
    private string hostedLogPending = string.Empty;
    private DateTime? donationTimerStartedAt;
    private DateTime? donationWaitStartedAt;
    private bool donationCycleActive;
    private int donationCycle;
    private double donationWaitElapsedSeconds;
    private bool donationMinerRunning;
    private bool donationCycleInterrupted;
    private string? donationLastEvent;
    private DateTime? donationLastEventAtUtc;

    private sealed class DonationPersistentState
    {
        public DonationPersistentState() { }
        public int CycleNumber { get; set; }
        public bool CycleActive { get; set; }
        public bool CycleInterrupted { get; set; }
        public double WaitingElapsedSeconds { get; set; }
        public DateTime? WaitAnchorUtc { get; set; }
        public bool MinerRunning { get; set; }
        public DateTime LastUpdatedUtc { get; set; }
        public string? LastEvent { get; set; }
        public DateTime? LastEventAtUtc { get; set; }
    }

    private static string GetDonationStatePath()
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCoinCommunityMiningSuite");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, "dev-donate-state.json");
    }

    private DonationPersistentState? ReadDonationState()
    {
        try
        {
            string path = GetDonationStatePath();
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<DonationPersistentState>(File.ReadAllText(path));
        }
        catch { return null; }
    }

    private void PersistDonationState(bool minerRunning, bool advanceWaitClock)
    {
        DateTime now = DateTime.UtcNow;
        if (advanceWaitClock && !donationCycleActive && donationWaitStartedAt.HasValue)
        {
            double delta = (now - donationWaitStartedAt.Value).TotalSeconds;
            if (double.IsFinite(delta) && delta > 0) donationWaitElapsedSeconds += delta;
        }
        donationWaitElapsedSeconds = Math.Max(0, donationWaitElapsedSeconds);
        donationMinerRunning = minerRunning;
        donationWaitStartedAt = minerRunning && !donationCycleActive ? now : null;
        var state = new DonationPersistentState
        {
            CycleNumber = donationCycle,
            CycleActive = donationCycleActive,
            CycleInterrupted = donationCycleInterrupted,
            WaitingElapsedSeconds = donationWaitElapsedSeconds,
            WaitAnchorUtc = donationWaitStartedAt,
            MinerRunning = minerRunning,
            LastUpdatedUtc = now,
            LastEvent = donationLastEvent,
            LastEventAtUtc = donationLastEventAtUtc
        };
        try
        {
            string path = GetDonationStatePath();
            string temporary = path + "." + Process.GetCurrentProcess().Id + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, true);
        }
        catch (Exception ex)
        {
            try { if (!IsDisposed && !Disposing) AppendMinerOutput("WARNING: Could not save donation timer state: " + ex.Message, false); } catch { }
        }
    }

    private void RestoreDonationStateForHostedStart()
    {
        DonationPersistentState? previous = ReadDonationState();
        if (previous is null)
        {
            donationCycle = 0;
            donationCycleActive = false;
            donationCycleInterrupted = false;
            donationWaitElapsedSeconds = 0;
            donationLastEvent = null;
            donationLastEventAtUtc = null;
        }
        else
        {
            donationCycle = Math.Max(0, previous.CycleNumber);
            donationCycleActive = false;
            donationCycleInterrupted = previous.CycleInterrupted || previous.CycleActive;
            donationWaitElapsedSeconds = previous.CycleActive ? 0 : Math.Max(0, previous.WaitingElapsedSeconds);
            donationLastEvent = previous.CycleActive ? "cycle interrupted by restart" : previous.LastEvent;
            donationLastEventAtUtc = previous.CycleActive ? DateTime.UtcNow : previous.LastEventAtUtc;
        }
        donationTimerStartedAt = DateTime.UtcNow;
        donationWaitStartedAt = DateTime.UtcNow;
        donationMinerRunning = true;
        PersistDonationState(true, false);
    }

    private void RefreshDonationStateFromDisk()
    {
        bool processActive = false;
        Process[] processes = Array.Empty<Process>();
        try { processes = Process.GetProcessesByName("xmrigDaemon"); processActive = processes.Length > 0; }
        catch { }
        finally { foreach (var process in processes) process.Dispose(); }
        DonationPersistentState? state = ReadDonationState();
        if (state is null)
        {
            donationMinerRunning = processActive;
            donationCycleActive = false;
            if (processActive)
            {
                if (!donationTimerStartedAt.HasValue)
                {
                    donationTimerStartedAt = DateTime.UtcNow;
                    donationWaitElapsedSeconds = 0;
                    donationWaitStartedAt = DateTime.UtcNow;
                }
            }
            else { donationTimerStartedAt = null; donationWaitStartedAt = null; }
            return;
        }
        donationCycle = Math.Max(0, state.CycleNumber);
        donationCycleActive = processActive && state.MinerRunning && state.CycleActive;
        donationCycleInterrupted = state.CycleInterrupted || (!processActive && state.CycleActive);
        donationWaitElapsedSeconds = Math.Max(0, state.WaitingElapsedSeconds);
        donationMinerRunning = processActive && state.MinerRunning;
        donationTimerStartedAt = state.LastUpdatedUtc;
        donationWaitStartedAt = donationMinerRunning && !donationCycleActive ? state.WaitAnchorUtc ?? state.LastUpdatedUtc : null;
        donationLastEvent = state.LastEvent;
        donationLastEventAtUtc = state.LastEventAtUtc;
    }
    public Form1(string[] args)
    {
        InitializeComponent();
        KeyPreview = true;
        donationLogTimer.Tick += (_, _) => { PollHostedDonationLog(); if (hostMode) { bool running = false; try { running = hostedMiner is not null && !hostedMiner.HasExited; } catch { } if (!running && donationCycleActive) { donationCycleActive = false; donationCycleInterrupted = true; donationWaitElapsedSeconds = 0; donationWaitStartedAt = null; donationLastEvent = "cycle interrupted by miner stop"; donationLastEventAtUtc = DateTime.UtcNow; } PersistDonationState(running, true); } else RefreshDonationStateFromDisk(); UpdateDonationTimerStatus(); };
        KeyDown += (_, e) => { if (hostMode && e.Control && e.KeyCode == Keys.C) { e.Handled = true; e.SuppressKeyPress = true; StopHostedMiner("Ctrl+C"); } };
        hostMode = args.Length > 0 && string.Equals(args[0], "--miner-host", StringComparison.OrdinalIgnoreCase);
        hostedMode = args.Length > 1 ? args[1] : null;
        if (args.Length > 2) int.TryParse(args[2], out hostedThreads);
        Icon = new Icon(Path.Combine(AppContext.BaseDirectory, "PCoin-Community-Mining-Suite.ico"));
        Text = hostMode ? $"PCoin {hostedMode} Miner Output" : "PCoin Miner Terminal";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(760, 500);
        ClientSize = new Size(1000, 680);
        BackColor = Color.FromArgb(18, 22, 29);
        ForeColor = Color.Gainsboro;
        Font = new Font("Segoe UI", 10F);

        var header = new Label
        {
            Text = hostMode ? $"PCOIN  |  {hostedMode?.ToUpperInvariant()} MINER OUTPUT" : "PCOIN  |  MINER TERMINAL",
            Dock = DockStyle.Top,
            Height = 58,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(18, 0, 0, 0),
            Font = new Font("Segoe UI Semibold", 15F),
            ForeColor = Color.FromArgb(105, 220, 170),
            BackColor = Color.FromArgb(27, 33, 42)
        };

        var modes = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 62,
            Padding = new Padding(12, 8, 12, 8),
            BackColor = Color.FromArgb(23, 28, 36),
            WrapContents = false
        };
        modes.Controls.Add(CreateModeButton("SOLO MINING", "Solo", Color.FromArgb(42, 100, 76)));
        modes.Controls.Add(CreateModeButton("POOL MINING", "Pool", Color.FromArgb(40, 76, 112)));
        modes.Controls.Add(CreateModeButton("DUAL MINING", "Dual", Color.FromArgb(105, 75, 42)));

        modes.Visible = !hostMode;
        var statusPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 104,
            ColumnCount = 5,
            RowCount = 2,
            Padding = new Padding(14, 10, 14, 8),
            BackColor = Color.FromArgb(23, 28, 36)
        };
        statusPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        statusPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        statusPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        statusPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        statusPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        statusPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        AddStatusCell(statusPanel, "MINER STATUS", statusValue, 0);
        AddStatusCell(statusPanel, "HASHRATE (10s)", hashValue, 1);
        AddStatusCell(statusPanel, "SHARES (GOOD / TOTAL)", sharesValue, 2);
        AddStatusCell(statusPanel, "LOCAL API", endpointValue, 3);
        AddStatusCell(statusPanel, "DEV DONATION", donationValue, 4);
        statusValue.Text = "Checking...";
        hashValue.Text = "—";
        sharesValue.Text = "—";
        endpointValue.Text = "127.0.0.1:16000";
        donationValue.Text = "Waiting for XMRig";

        terminal.Dock = DockStyle.Fill;
        terminal.ReadOnly = true;
        terminal.BackColor = Color.FromArgb(12, 15, 20);
        terminal.ForeColor = Color.FromArgb(190, 225, 205);
        terminal.BorderStyle = BorderStyle.None;
        terminal.Font = new Font("Consolas", 10.5F);
        terminal.WordWrap = false;
        terminal.Text = "PCoin Miner Terminal\r\nInterface initialized.\r\nSelect SOLO, POOL or DUAL to open the existing thread-control window.\r\nLive status checks the local miner API only; mining is never started automatically.\r\n";

        var input = new TextBox
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(30, 36, 45),
            ForeColor = Color.WhiteSmoke,
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Consolas", 11F),
            PlaceholderText = "Terminal command (not connected yet)"
        };
        var clear = new Button
        {
            Text = "Clear",
            Dock = DockStyle.Right,
            Width = 100,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(38, 48, 57),
            ForeColor = Color.WhiteSmoke
        };
        clear.Click += (_, _) => terminal.Clear();
        var panel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 54,
            Padding = new Padding(12, 9, 12, 9),
            BackColor = Color.FromArgb(27, 33, 42)
        };
        panel.Controls.Add(input);
        panel.Controls.Add(clear);

        Controls.Add(terminal);
        Controls.Add(panel);
        Controls.Add(statusPanel);
        Controls.Add(modes);
        Controls.Add(header);

        refreshTimer.Tick += async (_, _) => await RefreshStatusAsync();
        Shown += async (_, _) =>
        {
            await RefreshStatusAsync();
            if (hostMode) StartHostedMiner(); else { donationLogTimer.Start(); }
            refreshTimer.Start();
        };
        FormClosed += (_, _) => { refreshTimer.Stop(); donationLogTimer.Stop(); if (hostMode) PersistDonationState(false, true); StopHostedMiner("Terminal closed", false); };
    }

    private void StopHostedMiner(string reason, bool log = true)
    {
        var process = hostedMiner;
        hostedMiner = null;
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                if (log) AppendMinerOutput(reason + ": stopping miner process tree...");
                process.Kill(entireProcessTree: true);
                if (!process.WaitForExit(5000) && log) AppendMinerOutput("WARNING: Miner process tree has not exited after 5 seconds.");
                else if (log) AppendMinerOutput("Miner process tree stopped.");
            }
        }
        catch (Exception ex) { if (log) AppendMinerOutput("ERROR stopping miner: " + ex.Message); }
        finally { process.Dispose(); }
    }

    private void StartHostedMiner()
    {
        if (!hostMode) return;
        try
        {
            if (hostedMode is null || !(hostedMode.Equals("Solo", StringComparison.OrdinalIgnoreCase) || hostedMode.Equals("Pool", StringComparison.OrdinalIgnoreCase) || hostedMode.Equals("Dual", StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("Host arguments must include Solo, Pool or Dual.");
            if (hostedThreads < 1) throw new InvalidOperationException("A positive miner thread count is required.");
            string? minerDirectory = null;
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "Miner");
                if (File.Exists(Path.Combine(candidate, "xmrigDaemon.exe"))) { minerDirectory = candidate; break; }
                if (File.Exists(Path.Combine(dir.FullName, "xmrigDaemon.exe"))) { minerDirectory = dir.FullName; break; }
                dir = dir.Parent;
            }
            if (minerDirectory is null) throw new FileNotFoundException("Could not locate xmrigDaemon.exe in the suite folders.");
            string config = Path.Combine(minerDirectory, "configs", hostedMode.ToLowerInvariant() + ".json");
            if (!File.Exists(config)) throw new FileNotFoundException("Miner config not found.", config);
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(minerDirectory, "xmrigDaemon.exe"),
                Arguments = "",
                WorkingDirectory = minerDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--config");
            string hostedConfigDirectory = Path.Combine(Path.GetTempPath(), "PCoinMinerHost");
            Directory.CreateDirectory(hostedConfigDirectory);
            string hostedConfig = Path.Combine(hostedConfigDirectory, hostedMode.ToLowerInvariant() + ".json");
            string hostedLog = Path.Combine(hostedConfigDirectory, hostedMode.ToLowerInvariant() + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".log");
            hostedLogPath = hostedLog;
            hostedLogPosition = 0;
            hostedLogPending = string.Empty;
            var hostedConfigJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(config))?.AsObject() ?? throw new InvalidDataException("Hosted miner configuration is not a JSON object.");
            hostedConfigJson["log-file"] = hostedLog;
            File.WriteAllText(hostedConfig, hostedConfigJson.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            psi.ArgumentList.Add(hostedConfig);
            psi.ArgumentList.Add("--threads");
            psi.ArgumentList.Add(hostedThreads.ToString());
            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (sender, e) => AppendMinerOutput(e.Data, false);
            process.ErrorDataReceived += (sender, e) => AppendMinerOutput(e.Data is null ? null : "[stderr] " + e.Data, false);
            process.Exited += (_, _) => { try { AppendMinerOutput("Miner exited with code " + process.ExitCode + "."); } catch { AppendMinerOutput("Miner process exited."); } };
            hostedMiner = process;
            if (!process.Start()) throw new InvalidOperationException("Windows could not start xmrigDaemon.exe.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            RestoreDonationStateForHostedStart();
            donationLogTimer.Start();
            UpdateDonationTimerStatus();
            AppendMinerOutput("Watching the DEV DONATE log.");
            AppendMinerOutput("Started " + hostedMode + " miner with " + hostedThreads + " threads.");
        }
        catch (Exception ex) { AppendMinerOutput("ERROR: " + ex.Message); }
    }

    private bool TryResolveActiveHostedLog(out string logPath, out DateTime startedAt)
    {
        logPath = string.Empty;
        startedAt = DateTime.Now;
        Process[] processes;
        try { processes = Process.GetProcessesByName("xmrigDaemon"); } catch { return false; }
        bool active = processes.Length > 0;
        foreach (var process in processes) process.Dispose();
        if (!active) return false;
        string folder = Path.Combine(Path.GetTempPath(), "PCoinMinerHost");
        if (!Directory.Exists(folder)) return false;
        DateTime newest = DateTime.MinValue;
        try
        {
            foreach (string configPath in Directory.GetFiles(folder, "*.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
                    if (!doc.RootElement.TryGetProperty("log-file", out var entry) || entry.ValueKind != JsonValueKind.String) continue;
                    string? candidate = entry.GetString();
                    if (string.IsNullOrWhiteSpace(candidate)) continue;
                    DateTime updated = File.GetLastWriteTime(configPath);
                    if (updated >= newest) { newest = updated; logPath = candidate; }
                }
                catch { }
            }
        }
        catch { return false; }
        if (string.IsNullOrWhiteSpace(logPath)) return false;
        string name = Path.GetFileNameWithoutExtension(logPath);
        int separator = name.IndexOf('-');
        if (separator >= 0 && DateTime.TryParseExact(name.Substring(separator + 1), "yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var parsed)) startedAt = parsed;
        else if (newest != DateTime.MinValue) startedAt = newest;
        return true;
    }

    private void UpdateDonationTimerStatus()
    {
        if (IsDisposed || Disposing) return;
        if (!donationTimerStartedAt.HasValue && !donationMinerRunning)
        {
            donationValue.Text = "Waiting for XMRig";
            return;
        }
        double totalSeconds = Math.Max(0, donationWaitElapsedSeconds);
        if (donationMinerRunning && !donationCycleActive && donationWaitStartedAt.HasValue)
        {
            double extra = (DateTime.UtcNow - donationWaitStartedAt.Value.ToUniversalTime()).TotalSeconds;
            if (double.IsFinite(extra) && extra > 0) totalSeconds += extra;
        }
        totalSeconds = Math.Min(totalSeconds, 3153600000d);
        TimeSpan elapsed = TimeSpan.FromSeconds(totalSeconds);
        string clock = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        if (donationCycleActive) { donationValue.Text = $"Cycle {donationCycle} ACTIVE"; return; }
        if (!donationMinerRunning)
        {
            if (donationCycleInterrupted) donationValue.Text = $"Cycle {donationCycle} INTERRUPTED | timer paused at {clock}";
            else if (donationCycle > 0) donationValue.Text = $"Cycle {donationCycle} FINISHED | timer paused at {clock}";
            else donationValue.Text = $"TIMER PAUSED {clock} | miner stopped";
            return;
        }
        if (donationCycleInterrupted) donationValue.Text = $"Cycle {donationCycle} INTERRUPTED | TIMER RUNNING {clock} | new cycle on resume";
        else if (donationCycle == 0) donationValue.Text = $"TIMER RUNNING {clock} | waiting for donation";
        else donationValue.Text = $"Cycle {donationCycle} FINISHED | next wait {clock}";
    }
    private void PollHostedDonationLog()
    {
        if (!hostMode)
        {
            if (TryResolveActiveHostedLog(out var discoveredPath, out _))
            {
                if (!string.Equals(hostedLogPath, discoveredPath, StringComparison.OrdinalIgnoreCase))
                {
                    hostedLogPath = discoveredPath;
                    hostedLogPosition = 0;
                    hostedLogPending = string.Empty;
                }
            }
            else
            {
                hostedLogPath = null;
                hostedLogPosition = 0;
                hostedLogPending = string.Empty;
                return;
            }
        }
        string? path = hostedLogPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < hostedLogPosition) { hostedLogPosition = 0; hostedLogPending = string.Empty; }
            long available = stream.Length - hostedLogPosition;
            if (available <= 0 || available > int.MaxValue) return;
            stream.Seek(hostedLogPosition, SeekOrigin.Begin);
            byte[] bytes = new byte[(int)available];
            int total = 0;
            while (total < bytes.Length)
            {
                int read = stream.Read(bytes, total, bytes.Length - total);
                if (read <= 0) break;
                total += read;
            }
            hostedLogPosition += total;
            hostedLogPending += System.Text.Encoding.UTF8.GetString(bytes, 0, total);
            string[] lines = hostedLogPending.Split((char)10);
            hostedLogPending = lines[lines.Length - 1];
            for (int i = 0; i < lines.Length - 1; i++)
            {
                string line = lines[i].TrimEnd((char)13);
                string lower = line.ToLowerInvariant();
                if (lower.Contains("dev donate started") || lower.Contains("dev donate finished")) AppendMinerOutput(line, hostMode);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void AppendMinerOutput(string? line, bool processDonationEvent = true)
    {
        if (line is null || IsDisposed || Disposing) return;
        if (InvokeRequired) { try { BeginInvoke(new Action(() => AppendMinerOutput(line, processDonationEvent))); } catch { } return; }
        string lower = line.ToLowerInvariant();
        if (!processDonationEvent && (lower.Contains("dev donate started") || lower.Contains("dev donate finished"))) return;
        if (processDonationEvent && lower.Contains("dev donate started"))
        {
            donationCycle++;
            donationCycleActive = true;
            donationCycleInterrupted = false;
            donationWaitElapsedSeconds = 0;
            donationWaitStartedAt = null;
            donationTimerStartedAt = DateTime.UtcNow;
            donationLastEvent = "dev donate started";
            donationLastEventAtUtc = DateTime.UtcNow;
            donationValue.Text = $"Cycle {donationCycle} ACTIVE";
            AppendStatusLog($"DEV DONATE timer started — cycle {donationCycle}.");
            PersistDonationState(true, false);
        }
        else if (processDonationEvent && lower.Contains("dev donate finished"))
        {

            donationCycleActive = false;
            donationCycleInterrupted = false;
            donationWaitElapsedSeconds = 0;
            donationWaitStartedAt = DateTime.UtcNow;
            donationTimerStartedAt = donationWaitStartedAt;
            donationLastEvent = "dev donate finished";
            donationLastEventAtUtc = DateTime.UtcNow;
            donationValue.Text = $"Cycle {donationCycle} FINISHED";
            AppendStatusLog($"DEV DONATE cycle {donationCycle} finished.");
            PersistDonationState(true, false);
        }
 Color color = (lower.Contains("rejected") || lower.Contains("error") || lower.Contains("failed") || lower.Contains("[stderr]")) ? Color.Salmon : (lower.Contains("new job") || lower.Contains("warning") || lower.Contains("donat")) ? Color.Khaki : (lower.Contains("speed") || lower.Contains("hashrate") || lower.Contains(" h/s")) ? Color.DeepSkyBlue : (lower.Contains("accepted") || lower.Contains("success") || lower.Contains("connected")) ? Color.LightGreen : Color.Gainsboro; terminal.SelectionStart = terminal.TextLength; terminal.SelectionLength = 0; terminal.SelectionColor = color; terminal.AppendText(line + Environment.NewLine); terminal.SelectionColor = terminal.ForeColor;
        terminal.SelectionStart = terminal.TextLength;
        terminal.ScrollToCaret();
    }
    private static void AddStatusCell(TableLayoutPanel panel, string caption, Label value, int column)
    {
        var title = new Label
        {
            Text = caption,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.BottomLeft,
            ForeColor = Color.FromArgb(150, 165, 180),
            Font = new Font("Segoe UI Semibold", 8.5F),
            AutoEllipsis = true
        };
        value.Dock = DockStyle.Fill;
        value.TextAlign = ContentAlignment.MiddleLeft;
        value.ForeColor = Color.FromArgb(105, 220, 170);
        value.Font = new Font("Segoe UI Semibold", 11F);
        value.AutoEllipsis = true;
        panel.Controls.Add(title, column, 0);
        panel.Controls.Add(value, column, 1);
    }

    private async Task RefreshStatusAsync()
    {
        if (refreshing || IsDisposed) return;
        refreshing = true;
        try
        {
            using var response = await http.GetAsync("http://127.0.0.1:16000/2/summary");
            response.EnsureSuccessStatusCode();
            using var stream = await response.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);
            var root = doc.RootElement;

            double rate = 0;
            if (root.TryGetProperty("hashrate", out var hashrate) &&
                hashrate.TryGetProperty("total", out var total) &&
                total.ValueKind == JsonValueKind.Array && total.GetArrayLength() > 0)
                rate = total[0].GetDouble();

            long good = 0, sharesTotal = 0;
            if (root.TryGetProperty("results", out var results))
            {
                if (results.TryGetProperty("shares_good", out var g) && g.TryGetInt64(out var gv)) good = gv;
                if (results.TryGetProperty("shares_total", out var t) && t.TryGetInt64(out var tv)) sharesTotal = tv;
            }

            statusValue.Text = "RUNNING";
            statusValue.ForeColor = Color.FromArgb(105, 220, 170);
            hashValue.Text = FormatHashrate(rate);
            sharesValue.Text = $"{good} / {sharesTotal}";
            endpointValue.Text = "Connected";
            endpointValue.ForeColor = Color.FromArgb(105, 220, 170);
            AppendStatusLog($"API connected; hashrate {hashValue.Text}; shares {sharesValue.Text}.");
        }
        catch
        {
            bool minerFound = false;
            try
            {
                foreach (var process in Process.GetProcesses())
                {
                    using (process)
                    {
                        var name = process.ProcessName;
                        if (name.Contains("xmrig", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("xmrigMiner", StringComparison.OrdinalIgnoreCase))
                        {
                            minerFound = true;
                            break;
                        }
                    }
                }
            }
            catch { }

            statusValue.Text = minerFound ? "API UNAVAILABLE" : "IDLE — NO MINER";
            statusValue.ForeColor = minerFound ? Color.FromArgb(240, 180, 90) : Color.FromArgb(150, 165, 180);
            hashValue.Text = "—";
            sharesValue.Text = "—";
            endpointValue.Text = "No response";
            endpointValue.ForeColor = Color.FromArgb(240, 180, 90);
        }
        finally
        {
            refreshing = false;
        }
    }

    private static string FormatHashrate(double rate)
    {
        if (rate >= 1_000_000) return $"{rate / 1_000_000:0.00} MH/s";
        if (rate >= 1_000) return $"{rate / 1_000:0.00} kH/s";
        return $"{rate:0.0} H/s";
    }

    private void AppendStatusLog(string message)
    {
        terminal.AppendText($"\r\n[{DateTime.Now:HH:mm:ss}] {message}\r\n");
        terminal.SelectionStart = terminal.TextLength;
        terminal.ScrollToCaret();
    }

    private Button CreateModeButton(string caption, string mode, Color color)
    {
        var b = new Button
        {
            Text = caption,
            Width = 160,
            Height = 36,
            FlatStyle = FlatStyle.Flat,
            BackColor = color,
            ForeColor = Color.WhiteSmoke,
            Font = new Font("Segoe UI Semibold", 9.5F),
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 10, 0)
        };
        b.FlatAppearance.BorderSize = 0;
        b.Click += (_, _) => LaunchMode(mode);
        return b;
    }

    private void LaunchMode(string mode)
    {
        try
        {
            string? script = null;
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var direct = Path.Combine(dir.FullName, "PCoin-Thread-Control.ps1");
                var nested = Path.Combine(dir.FullName, "Miner", "PCoin-Thread-Control.ps1");
                if (File.Exists(direct)) { script = direct; break; }
                if (File.Exists(nested)) { script = nested; break; }
                dir = dir.Parent;
            }
            if (script is null) throw new FileNotFoundException("Could not locate PCoin-Thread-Control.ps1 in the suite folders.");
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\" -Mode " + mode,
                WorkingDirectory = Path.GetDirectoryName(script)!,
                UseShellExecute = true
            };
            Process.Start(psi);
            terminal.AppendText($"\r\n[{DateTime.Now:HH:mm:ss}] Opened {mode} thread-control window.\r\n");
        }
        catch (Exception ex)
        {
            terminal.AppendText($"\r\n[{DateTime.Now:HH:mm:ss}] ERROR: {ex.Message}\r\n");
            MessageBox.Show(ex.Message, "PCoin Miner Terminal", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}









