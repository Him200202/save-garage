// Wockstar desktop shell — a REAL Windows application, not a browser tab.
//
// What this is: a small native WinForms window (WebView2, the Edge/Chromium
// control built into Windows 10/11) that starts the Wockstar engine
// (WockstarEngine.exe, the PyInstaller build of engine/main.py) as a child
// process and shows its UI inside the window. There is no address bar, no
// browser chrome, and no localhost URL anywhere on screen.
//
// What it is NOT: a rewrite of the editor. The engine is still a local web
// server — that is the upstream Wockstar architecture, and the whole
// editor (PS5/Xbox flows, saves, encryption) talks to it over HTTP. The
// difference is that the server now runs on a RANDOM port with a one-time
// session token, only this window knows the address, and the user never sees
// it. The server binds 127.0.0.1 only, so nothing leaves this computer.
//
// How it maps onto the engine's own desktop hooks (engine/app.py):
//   * WOCKSTAR_NO_BROWSER=1 / --no-browser : the engine does not open a browser.
//   * WOCKSTAR_PORT=<random free port>      : never the fixed 7283.
//   * WOCKSTAR_TOKEN=<random 48 chars>      : every request must carry it, as
//     the X-Wockstar-Token header or the ?sg_token= cookie the first page
//     load sets. Anything else on this computer gets 403.
//   * WOCKSTAR_LIFELINE=stdin              : the engine exits when this shell
//     goes away (crash or force-quit included) — the pipe's read end is the
//     engine's stdin, and this shell keeps the write end.
//   * WOCKSTAR_SHELL=windows/1.58.0        : this shell's real version, reported in the UI state
//     and checked against a release's shellMin (engine/updater.py).
//   * WOCKSTAR_DESKTOP=1                   : per-user data folder, Quit button.
//   * /api/quit (the UI's Quit button) makes the engine exit; this shell
//     watches for that and closes the window.
//
// External links (target=_blank in the UI — Discord, savegarage.dev, release
// notes) are handed to the system browser, exactly as upstream's desktop
// apps do (see ui/app.js: "both desktop apps hand those to the system
// browser"). The app itself never leaves its window.
//
// Layout on disk (produced by scripts/package_windows_app.bat):
//   Wockstar.exe          <- this shell (what the user double-clicks). FIXED: an in-app
//                            update never replaces it (UpdateManager.Items), so the
//                            updater and the Version menu below survive every update.
//   WockstarEngine.exe    <- the PyInstaller engine (renamed from Wockstar.exe)
//   _internal/            <- the engine's bundled Python + libraries
//   build.json            <- flavour, version, shellMin (engine/updater.py)
//   pinned/               <- the exact 1.55.0 engine zip (pinned/README.md), unpacked
//                            once into %LOCALAPPDATA%\Wockstar\versions\pinned-1.55.0
//                            and offered forever in the window's Version menu
//
// If WebView2 is missing (Windows without Edge / the WebView2 runtime), the
// shell shows a message box pointing at the free WebView2 runtime instead of
// silently falling back to a browser.

using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal static class Program
{
    internal const string Version = "1.58.0";   // the shell's own version (WOCKSTAR_SHELL, shellMin checks)
    // Local (per-session) namespace: Global\ would need admin privilege.
    private const string MutexName = "WockstarApp";

    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();

        // One window only. A second double-click just tells the user. The
        // retry is for update/rollback restarts: the old shell relaunches
        // this one and then closes, so the mutex frees a moment later.
        Mutex? mutex = null;
        for (int i = 0; i < 50 && mutex is null; i++)
        {
            var candidate = new Mutex(initiallyOwned: true, name: MutexName, out bool createdNew);
            if (createdNew) mutex = candidate;
            else { candidate.Dispose(); Thread.Sleep(200); }
        }
        if (mutex is null)
        {
            MessageBox.Show("Wockstar is already running.", "Wockstar",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var heldMutex = mutex;

        string dir = AppContext.BaseDirectory;

        // Self-update / offline rollback / pinned 1.55.0, before the engine
        // starts: recover a crashed swap, then either start the pinned
        // engine where it sits or swap in a staged update or the previous
        // build kept on this computer. Purely local files under
        // %LOCALAPPDATA%\Wockstar — no network.
        var plan = UpdateManager.Prepare(dir);
        string enginePath = plan.Pinned ? UpdateManager.PinnedEngine : Path.Combine(dir, "WockstarEngine.exe");
        string engineDir = plan.Pinned ? UpdateManager.PinnedDir : dir;
        if (!plan.Pinned && !File.Exists(enginePath))
        {
            // Tolerate the pre-shell layout (engine still named Wockstar.exe)
            // as long as it is not this shell itself.
            string legacy = Path.Combine(dir, "Wockstar.exe");
            if (File.Exists(legacy) &&
                !string.Equals(legacy, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                enginePath = legacy;
            else
            {
                MessageBox.Show(
                    "WockstarEngine.exe is missing from this folder.\n\n" +
                    "Keep Wockstar.exe together with WockstarEngine.exe and the _internal folder.",
                    "Wockstar", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
        }

        int port = FreePort();
        string token = NewToken(48);
        string url = $"http://127.0.0.1:{port}/?sg_token={token}";

        var engine = StartEngine(enginePath, engineDir, port, token);
        if (engine is null)
            return; // StartEngine already showed the error.

        if (plan.Pinned && !UpdateManager.WaitHealthy(engine, port, token, UpdateManager.PinnedVersion, 90))
        {
            // The pinned 1.55.0 did not come up: never strand the user on it.
            // The current build was never touched, so just start that.
            StopEngine(engine);
            UpdateManager.PinnedFailed();
            MessageBox.Show("Pinned Wockstar 1.55.0 did not start, so Wockstar is back on the current version.",
                "Wockstar", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            plan = new LaunchPlan();
            enginePath = Path.Combine(dir, "WockstarEngine.exe");
            engineDir = dir;
            port = FreePort();
            token = NewToken(48);
            url = $"http://127.0.0.1:{port}/?sg_token={token}";
            engine = StartEngine(enginePath, engineDir, port, token);
            if (engine is null)
                return;
        }
        else if (plan.Trial is not null && !UpdateManager.WaitHealthy(engine, port, token, plan.Trial.ToVersion, 90))
        {
            // The new (or rolled-back) build did not come up: put the old
            // build back from the local copy and start that instead.
            StopEngine(engine);
            UpdateManager.RollBackTrial(dir, plan.Trial);
            port = FreePort();
            token = NewToken(48);
            url = $"http://127.0.0.1:{port}/?sg_token={token}";
            engine = StartEngine(enginePath, engineDir, port, token);
            if (engine is null)
                return;
        }
        else if (plan.Trial is not null)
        {
            UpdateManager.CommitTrial(dir, plan.Trial);
        }

        var form = new ShellForm(engine, url, port, token, dir, plan.Pinned);
        Application.Run(form);
    }

    private static void StopEngine(Process engine)
    {
        try { if (!engine.HasExited) engine.Kill(entireProcessTree: true); } catch { }
        try { engine.WaitForExit(10000); } catch { }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string NewToken(int length)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var bytes = RandomNumberGenerator.GetBytes(length);
        var chars = new char[length];
        for (int i = 0; i < length; i++) chars[i] = alphabet[bytes[i] % alphabet.Length];
        return new string(chars);
    }

    private static Process? StartEngine(string enginePath, string dir, int port, string token)
    {
        var start = new ProcessStartInfo
        {
            FileName = enginePath,
            Arguments = "--no-browser",
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            // RedirectStandardInput hands the engine its lifeline pipe:
            // the engine exits when this shell goes away.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["WOCKSTAR_PORT"] = port.ToString();
        start.Environment["WOCKSTAR_HOST"] = "127.0.0.1";
        start.Environment["WOCKSTAR_TOKEN"] = token;
        start.Environment["WOCKSTAR_SHELL"] = $"windows/{Version}";
        start.Environment["WOCKSTAR_LIFELINE"] = "stdin";
        start.Environment["WOCKSTAR_DESKTOP"] = "1";
        start.Environment["WOCKSTAR_NO_BROWSER"] = "1";

        try
        {
            var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            // Engine output goes to a small log, best effort, for debugging.
            string logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Wockstar", "wockstar-shell.log");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                if (new FileInfo(logPath).Length > 1_000_000) File.WriteAllText(logPath, "");
                var log = new StreamWriter(logPath, append: true, Encoding.UTF8) { AutoFlush = true };
                void SafeLog(string? line)
                {
                    try { if (line is not null) log.WriteLine(line); } catch { /* log closing */ }
                }
                process.OutputDataReceived += (_, e) => SafeLog(e.Data);
                process.ErrorDataReceived += (_, e) => SafeLog(e.Data);
                process.Exited += (_, _) => { try { log.Dispose(); } catch { /* already gone */ } };
            }
            catch { /* logging must never stop the app from starting */ }

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Wockstar could not start its engine.\n\n{ex.Message}",
                "Wockstar", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }
    }
}

/// <summary>The one window. Black while the engine warms up, then the editor.</summary>
internal sealed class ShellForm : Form
{
    private readonly Process _engine;
    private readonly string _url;
    private readonly int _port;
    private readonly string _token;
    private readonly bool _pinned;
    private readonly WebView2 _web;
    private readonly Label _loading;
    private readonly System.Windows.Forms.Timer _watchdog;
    private bool _closing;

    public ShellForm(Process engine, string url, int port, string token, string dir, bool pinned)
    {
        _engine = engine;
        _url = url;
        _port = port;
        _token = token;
        _pinned = pinned;

        Text = "Wockstar";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application;
        BackColor = Color.Black;
        Size = new Size(1280, 860);
        MinimumSize = new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;

        _loading = new Label
        {
            Text = "Starting Wockstar…",
            ForeColor = Color.White,
            BackColor = Color.Black,
            Font = new Font("Segoe UI", 16),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
        };
        Controls.Add(_loading);

        _web = new WebView2 { Dock = DockStyle.Fill, Visible = false };
        Controls.Add(_web);

        // If the engine quits (its own Quit button calls /api/quit), the
        // window goes with it. Exit code 42 is the update/rollback restart:
        // relaunch the shell, which swaps builds before starting the engine.
        _watchdog = new System.Windows.Forms.Timer { Interval = 2000 };
        _watchdog.Tick += (_, _) =>
        {
            if (_closing) return;
            try
            {
                if (_engine.HasExited)
                {
                    // Exit 42: the engine asked for an update/rollback
                    // restart. Relaunch the shell; it swaps the staged or
                    // previous build in before starting the engine again.
                    if (_engine.ExitCode == 42)
                    {
                        try { Process.Start(new ProcessStartInfo { FileName = Environment.ProcessPath!, UseShellExecute = true }); }
                        catch { /* the user can open Wockstar again by hand */ }
                    }
                    Close();
                }
            }
            catch { /* process object already gone: closing is fine */ }
        };

        // The Version menu: native, in the shell, so it is ALWAYS there --
        // including on the pinned 1.55.0, whose own page has no way back.
        // Added last: WinForms docks controls in reverse order, so the menu
        // takes its strip at the top and the editor fills what is left.
        string currentVersion = UpdateManager.InstalledVersion(dir);
        var currentItem = new ToolStripMenuItem(
            currentVersion == "" ? "Current" : $"Current ({currentVersion})") { Checked = !pinned };
        var pinnedItem = new ToolStripMenuItem($"Pinned {UpdateManager.PinnedVersion}")
        {
            Checked = pinned,
            Enabled = pinned || UpdateManager.PinnedReady,
        };
        currentItem.Click += async (_, _) => await SwitchAsync(false);
        pinnedItem.Click += async (_, _) => await SwitchAsync(true);
        var versionMenu = new ToolStripMenuItem("Version");
        versionMenu.DropDownItems.Add(currentItem);
        versionMenu.DropDownItems.Add(pinnedItem);
        var menu = new MenuStrip();
        menu.Items.Add(versionMenu);
        MainMenuStrip = menu;
        Controls.Add(menu);

        Load += async (_, _) => await StartAsync();
        FormClosing += (_, _) =>
        {
            _closing = true;
            _watchdog.Stop();
            try
            {
                if (!_engine.HasExited) _engine.Kill(entireProcessTree: true);
            }
            catch { /* already gone */ }
            try { _engine.StandardInput.Close(); } catch { /* already gone */ }
        };
    }

    private async Task StartAsync()
    {
        // A WebView2 folder per engine: the pinned 1.55.0 page never reads a
        // newer page's storage, or the other way round.
        string userData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Wockstar", _pinned ? "webview2-1.55.0" : "webview2");
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "Wockstar needs the WebView2 runtime (the browser engine built into Windows with Edge).\n\n" +
                "Install it free from Microsoft — search 'WebView2 runtime' — then open Wockstar again.\n\n" +
                $"Details: {ex.Message}",
                "Wockstar", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }

        var settings = _web.CoreWebView2.Settings;
        settings.AreDevToolsEnabled = false;            // no F12 devtools: this is an app, not a browser
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.AreDefaultContextMenusEnabled = false; // no right-click browser menu
        _web.CoreWebView2.Profile.DefaultDownloadFolderPath = DownloadsFolder();

        // Anything that is not this computer's editor goes to the system
        // browser: external links, release notes, Discord, support.
        _web.CoreWebView2.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            OpenExternally(e.Uri);
        };
        _web.CoreWebView2.NavigationStarting += (_, e) =>
        {
            if (!IsLocal(e.Uri))
            {
                e.Cancel = true;
                OpenExternally(e.Uri);
            }
        };
        _web.NavigationCompleted += (_, _) =>
        {
            _loading.Visible = false;
            _web.Visible = true;
        };

        // Wait for the engine to answer before showing anything.
        bool ready = await WaitForEngineAsync(TimeSpan.FromSeconds(60));
        if (_closing) return;
        if (!ready || _engine.HasExited)
        {
            MessageBox.Show(
                "Wockstar's engine did not start in time.\n\n" +
                "Try opening Wockstar again. If it keeps happening, the log at " +
                @"%LOCALAPPDATA%\Wockstar\wockstar-shell.log may say why.",
                "Wockstar", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }

        _watchdog.Start();
        _web.Source = new Uri(_url);
    }

    /// <summary>Version menu: switch between the current engine and the pinned
    /// 1.55.0. Refused while a task runs; otherwise the marker is written and
    /// the shell relaunches itself, which starts the chosen engine.</summary>
    private async Task SwitchAsync(bool toPinned)
    {
        if (toPinned == _pinned || _closing) return;
        bool? running = await JobRunningAsync();
        if (running is null)
        {
            MessageBox.Show("Wockstar could not check whether a task is running, so it did not switch versions. Try again in a moment.",
                "Wockstar", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (running.Value)
        {
            MessageBox.Show("A task is running, so Wockstar cannot switch versions yet. Wait for it to finish, then try again.",
                "Wockstar", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string what = toPinned ? $"pinned Wockstar {UpdateManager.PinnedVersion}" : "the current version";
        if (MessageBox.Show($"Switch to {what}? Wockstar restarts on that version. Your saves and settings stay where they are, and this Version menu is always here to switch back.",
                "Wockstar", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        try { UpdateManager.SetActive(toPinned); }
        catch (Exception ex)
        {
            MessageBox.Show($"Wockstar could not switch versions.\n\n{ex.Message}",
                "Wockstar", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        _closing = true;
        _watchdog.Stop();
        try { if (!_engine.HasExited) _engine.Kill(entireProcessTree: true); } catch { }
        try { _engine.WaitForExit(10000); } catch { }
        // The new shell waits for this one's mutex (Program.Main retries).
        try { Process.Start(new ProcessStartInfo { FileName = Environment.ProcessPath!, UseShellExecute = true }); }
        catch { /* the user can open Wockstar again by hand; the marker is written */ }
        Close();
    }

    /// <summary>Whether the engine has a task running (/api/state job.status,
    /// the same in 1.55.0 and current), or null when it cannot be asked.</summary>
    private async Task<bool?> JobRunningAsync()
    {
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_port}/api/state");
            request.Headers.Add("X-Wockstar-Token", _token);
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return null;
            var state = JsonNode.Parse(await response.Content.ReadAsStringAsync()) as JsonObject;
            if (state?["job"] is not JsonObject job) return null;
            return job["status"]?.GetValue<string>() == "running";
        }
        catch { return null; }
    }

    private async Task<bool> WaitForEngineAsync(TimeSpan timeout)
    {
        using var handler = new HttpClientHandler { UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (_engine.HasExited) return false;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_port}/api/state");
                request.Headers.Add("X-Wockstar-Token", _token);
                using var response = await http.SendAsync(request);
                if (response.IsSuccessStatusCode) return true;
            }
            catch { /* not up yet */ }
            await Task.Delay(250);
        }
        return false;
    }

    private static bool IsLocal(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return false;
        return parsed.Host is "127.0.0.1" or "localhost" or "::1";
    }

    private static void OpenExternally(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri,
                UseShellExecute = true, // hands it to the default browser
            });
        }
        catch { /* nothing to do if no browser handles it */ }
    }

    private static string DownloadsFolder()
    {
        // SHGetKnownFolderPath via the user's profile: Downloads next to Desktop.
        string downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(downloads)
            ? downloads
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }
}

/// <summary>
/// Self-update and offline rollback, done by the shell before the engine
/// starts (the running engine cannot replace itself).
///
/// Everything is local files under %LOCALAPPDATA%\Wockstar\update\:
///   staged\Wockstar\   a downloaded, signature-checked update (engine/updater.py staged it)
///   staged\staged.json its version/flavour
///   apply.json         the user chose Update and restart (install even if auto-update is off)
///   rollback.json      the user chose Go back to previous version
///   previous\          the whole previous build, kept on this computer
///   current\           a whole copy of the current build, kept on this computer
///   journal.json       written before any swap; a journal found at start
///                      means a crash/power cut mid-swap, so the old build
///                      is put back before anything starts.
///   active.json        {"active": "current" | "pinned-1.55.0"}: which engine
///                      to start (the Version menu, or Go back to 1.55.0).
///
/// The shell itself is FIXED: Items below never holds Wockstar.exe, so no
/// update, rollback or recovery replaces the running updater. A release zip
/// still carries a shell for fresh installs; SwapIn simply ignores it (and
/// the zip's pinned/ seed: the installed pin never depends on an update). A
/// release that truly needs a newer shell says so in build.json's shellMin
/// and is downloaded by hand instead (engine/updater.py refuses to stage it;
/// Prepare checks again).
///
/// The pinned 1.55.0 lives outside update\ altogether, in
/// %LOCALAPPDATA%\Wockstar\versions\pinned-1.55.0 (EnsurePinned), and is
/// started where it sits. It is never in previous/current/redo/staged, and
/// no path here writes to versions\ or the install's pinned\ except
/// EnsurePinned re-seeding a missing or damaged pin.
///
/// Rollback makes ZERO network calls: no GitHub, no Save Garage, no
/// GarlicSaves. It works even if every external service is gone, as long
/// as previous\ is on the disk. The swap itself never touches the network
/// either; only the engine's update *check/download* does.
/// </summary>
internal sealed class Trial
{
    public string Kind = "";        // "update" or "rollback"
    public string FromVersion = "";
    public string ToVersion = "";
}

/// <summary>What Prepare decided: the pinned 1.55.0 engine, or the installed
/// one (with a trial to health-check when a swap just happened).</summary>
internal sealed class LaunchPlan
{
    public Trial? Trial;
    public bool Pinned;
}

internal static class UpdateManager
{
    // What a swap or snapshot moves. NEVER Wockstar.exe (the fixed shell) and
    // never pinned/ (the 1.55.0 seed): a staged zip's copies of both are ignored.
    private static readonly string[] Items = { "WockstarEngine.exe", "_internal", "build.json" };

    public const string PinnedVersion = "1.55.0";
    private const string PinnedId = "pinned-1.55.0";
    private const string PinnedZipName = "wockstar-1.55.0-engine.zip";
    // The exact 1.55.0 engine zip (pinned/README.md); also pinned in
    // engine/updater.py, scripts/package_windows_app.bat and CI.
    private const string PinnedZipSha256 = "2ff39d7fb6f3a64fa98d56b2cc44ae564f25af7b0b2b891dc17037f11ba35d50";

    private static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Wockstar");
    private static string Upd => Path.Combine(DataDir, "update");
    private static string VersionsDir => Path.Combine(DataDir, "versions");
    public static string PinnedDir => Path.Combine(VersionsDir, PinnedId);
    public static string PinnedEngine => Path.Combine(PinnedDir, "WockstarEngine.exe");
    public static bool PinnedReady => File.Exists(PinnedEngine);
    private static string PinnedManifest => Path.Combine(VersionsDir, PinnedId + ".json");

    private static void Log(string msg)
    {
        try
        {
            Directory.CreateDirectory(Upd);
            File.AppendAllText(Path.Combine(Upd, "update.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} shell: {msg}\n");
        }
        catch { /* logging must never stop the app */ }
    }

    private static JsonObject? ReadJson(string path)
    {
        try { return JsonNode.Parse(File.ReadAllText(path)) as JsonObject; }
        catch { return null; }
    }

    private static void WriteJson(string path, JsonObject obj)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }

    private static string? Str(JsonObject? o, string key) =>
        o is not null && o.TryGetPropertyValue(key, out var v) ? v?.GetValue<string>() : null;

    private static int[]? ParseVersion(string? s)
    {
        if (s is null) return null;
        var parts = s.Split('.');
        if (parts.Length != 3) return null;
        var outv = new int[3];
        for (int i = 0; i < 3; i++) if (!int.TryParse(parts[i], out outv[i])) return null;
        return outv;
    }

    private static bool Newer(string? a, string? b)
    {
        var pa = ParseVersion(a); var pb = ParseVersion(b);
        if (pa is null || pb is null) return false;
        for (int i = 0; i < 3; i++) if (pa[i] != pb[i]) return pa[i] > pb[i];
        return false;
    }

    public static string InstalledVersion(string dir) =>
        Str(ReadJson(Path.Combine(dir, "build.json")), "version") ?? "";

    /// <summary>Copy/remove/move with backoff: an antivirus scanner can hold a
    /// freshly written exe or dll for a second or two.</summary>
    private static void Retry(Action action)
    {
        for (int i = 0; ; i++)
        {
            try { action(); return; }
            catch (Exception ex) when (i < 7 && (ex is IOException || ex is UnauthorizedAccessException))
            {
                Thread.Sleep(200 * (i + 1));
            }
        }
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void MoveDir(string src, string dst) => Retry(() => Directory.Move(src, dst));

    private static void CopyItem(string src, string dst)
    {
        if (Directory.Exists(src))
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src))
            {
                string from = f, to = Path.Combine(dst, Path.GetFileName(f));
                Retry(() => File.Copy(from, to, overwrite: true));
            }
            foreach (string d in Directory.GetDirectories(src))
                CopyItem(d, Path.Combine(dst, Path.GetFileName(d)));
        }
        else if (File.Exists(src))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            Retry(() => File.Copy(src, dst, overwrite: true));
        }
    }

    private static void RemoveItem(string path)
    {
        try
        {
            Retry(() =>
            {
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                else if (File.Exists(path)) File.Delete(path);
            });
        }
        catch { /* a locked leftover is tidied next start */ }
    }

    /// <summary>Copy the whole installed build into dest (previous\ or current\), with its version.</summary>
    private static void Snapshot(string dir, string dest, string version, string metaName)
    {
        // Build beside the destination and move it in, so a crash mid-copy
        // never leaves a half-written previous/current build.
        string tmp = dest + ".new";
        RemoveItem(tmp);
        Directory.CreateDirectory(tmp);
        foreach (string item in Items) CopyItem(Path.Combine(dir, item), Path.Combine(tmp, item));
        WriteJson(Path.Combine(tmp, metaName), new JsonObject
        {
            ["version"] = version,
            ["at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        RemoveItem(dest);
        MoveDir(tmp, dest);
    }

    /// <summary>Put the build in srcDir into the install folder: Items only,
    /// so a staged zip's Wockstar.exe and pinned/ are ignored and the running
    /// shell is never replaced.</summary>
    private static void SwapIn(string dir, string srcDir)
    {
        foreach (string item in Items)
        {
            string src = Path.Combine(srcDir, item);
            string dst = Path.Combine(dir, item);
            if (!File.Exists(src) && !Directory.Exists(src)) continue;
            if (item == "_internal") RemoveItem(dst);   // whole: no stale files of the old build
            CopyItem(src, dst);
        }
    }

    private static void WriteJournal(string kind, string from, string to, string phase) =>
        WriteJson(Path.Combine(Upd, "journal.json"), new JsonObject
        {
            ["kind"] = kind, ["from"] = from, ["to"] = to, ["phase"] = phase,
            ["at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });

    private static void ClearMarkers()
    {
        foreach (string n in new[] { "apply.json", "rollback.json" })
            RemoveItem(Path.Combine(Upd, n));
    }

    private static void MarkFailed(string version)
    {
        // Same state.json the engine's updater reads: this version is not tried again.
        string path = Path.Combine(Upd, "state.json");
        var rec = ReadJson(path) ?? new JsonObject();
        rec["failed"] = new JsonObject
        {
            ["version"] = version, ["reason"] = "start_failed",
            ["at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        try { WriteJson(path, rec); } catch { }
    }

    private static void SnapshotCurrentIfNeeded(string dir, string version)
    {
        string meta = Path.Combine(Upd, "current", "current.json");
        if (Str(ReadJson(meta), "version") == version && version != "") return;
        try
        {
            Snapshot(dir, Path.Combine(Upd, "current"), version, "current.json");
            Log($"kept a local copy of current build {version} in update/current");
        }
        catch (Exception ex) { Log($"could not snapshot current build: {ex.Message}"); }
    }

    /// <summary>Every file staged.json lists is there and hashes to what the
    /// engine verified against the signed release, so nothing that changed on
    /// disk since (a torn copy, another program) is ever swapped in.</summary>
    private static bool VerifyStaged(JsonObject? staged)
    {
        try
        {
            if (staged?["files"] is not JsonObject files || files.Count == 0) return false;
            foreach (var (rel, node) in files)
            {
                string? want = node?.GetValue<string>();
                if (want is null || rel.Contains("..") || Path.IsPathRooted(rel)) return false;
                string path = Path.Combine(Upd, "staged", rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path) || Sha256(path) != want)
                {
                    Log($"staged file {rel} is missing or changed since it was verified");
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex) { Log($"staged update could not be checked: {ex.Message}"); return false; }
    }

    /// <summary>The unpacked pin matches its manifest, file for file.</summary>
    private static bool PinnedIntact()
    {
        try
        {
            var manifest = ReadJson(PinnedManifest);
            if (Str(manifest, "version") != PinnedVersion || Str(manifest, "zipSha256") != PinnedZipSha256)
                return false;
            if (manifest?["files"] is not JsonObject files || files.Count == 0 || !PinnedReady) return false;
            foreach (var (rel, node) in files)
            {
                string path = Path.Combine(PinnedDir, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path) || Sha256(path) != node?.GetValue<string>()) return false;
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>Make sure the pinned 1.55.0 is unpacked in versions\, from the
    /// install's pinned\ seed: its hash must be the pinned one, it is unpacked
    /// beside the destination and moved in whole, and a per-file manifest is
    /// kept so a missing or damaged pin is re-seeded at the next start. A
    /// failure only logs -- the current version stays usable. This is the one
    /// path that writes to versions\; nothing ever writes to the seed.</summary>
    private static bool EnsurePinned(string dir)
    {
        try
        {
            if (PinnedIntact()) return true;
            string zip = Path.Combine(dir, "pinned", PinnedZipName);
            if (!File.Exists(zip)) { Log("pinned 1.55.0 seed is missing from the install folder"); return false; }
            if (Sha256(zip) != PinnedZipSha256) { Log("pinned 1.55.0 seed hash is wrong; not unpacking it"); return false; }
            Directory.CreateDirectory(VersionsDir);
            string tmp = PinnedDir + ".new";
            RemoveItem(tmp);
            ZipFile.ExtractToDirectory(zip, tmp);   // .NET refuses members outside tmp
            if (!File.Exists(Path.Combine(tmp, "WockstarEngine.exe")) || !Directory.Exists(Path.Combine(tmp, "_internal")))
            {
                Log("pinned 1.55.0 seed does not hold the 1.55.0 engine");
                RemoveItem(tmp);
                return false;
            }
            var files = new JsonObject();
            foreach (string f in Directory.GetFiles(tmp, "*", SearchOption.AllDirectories))
                files[Path.GetRelativePath(tmp, f).Replace(Path.DirectorySeparatorChar, '/')] = Sha256(f);
            RemoveItem(PinnedDir);
            MoveDir(tmp, PinnedDir);
            WriteJson(PinnedManifest, new JsonObject
            {
                ["version"] = PinnedVersion, ["zipSha256"] = PinnedZipSha256, ["files"] = files,
            });
            Log("pinned 1.55.0 unpacked into versions/pinned-1.55.0");
            return true;
        }
        catch (Exception ex) { Log($"pinned 1.55.0 could not be prepared: {ex.Message}"); return false; }
    }

    private static bool PinnedActive() =>
        Str(ReadJson(Path.Combine(Upd, "active.json")), "active") == PinnedId;

    /// <summary>Write the switch marker, keeping config.json from before the
    /// switch (the engines share one data folder). engine/updater.py writes
    /// the same two files for Go back to 1.55.0 in the page.</summary>
    public static void SetActive(bool pinned)
    {
        Directory.CreateDirectory(Upd);
        string cfg = Path.Combine(DataDir, "config.json");
        if (File.Exists(cfg))
        {
            try { File.Copy(cfg, Path.Combine(Upd, "config-before-switch.json"), overwrite: true); }
            catch { /* a copy that can't be made must not stop the switch */ }
        }
        WriteJson(Path.Combine(Upd, "active.json"), new JsonObject
        {
            ["active"] = pinned ? PinnedId : "current",
            ["at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        Log($"active version set to {(pinned ? PinnedId : "current")}");
    }

    /// <summary>The pinned engine did not come up: back to current, for good
    /// until the user chooses it again.</summary>
    public static void PinnedFailed()
    {
        Log("pinned 1.55.0 failed its health check; back to the current version");
        try { SetActive(false); } catch { }
    }

    /// <summary>Before the engine starts: recover a crashed swap first, make
    /// sure the pinned 1.55.0 is there, then start it where it sits when it is
    /// the active version (no staged update or rollback is applied under it),
    /// or swap in a staged update / the previous build.</summary>
    public static LaunchPlan Prepare(string dir)
    {
        try
        {
            Directory.CreateDirectory(Upd);
            foreach (string old in Directory.GetFiles(dir, "Wockstar.exe.old-*")) RemoveItem(old);
            string current = InstalledVersion(dir);

            // Crash/power cut during a swap or its first start: put the old
            // build back from the local copy. Offline, always.
            var journal = ReadJson(Path.Combine(Upd, "journal.json"));
            if (journal is not null)
            {
                string kind = Str(journal, "kind") ?? "update";
                string to = Str(journal, "to") ?? "";
                Log($"interrupted {kind} to {to}: putting the previous build back");
                string restoreFrom = kind == "rollback" && Directory.Exists(Path.Combine(Upd, "redo"))
                    ? Path.Combine(Upd, "redo") : Path.Combine(Upd, "previous");
                if (Directory.Exists(restoreFrom)) SwapIn(dir, restoreFrom);
                if (kind == "update" && to != "") MarkFailed(to);
                RemoveItem(Path.Combine(Upd, "journal.json"));
                RemoveItem(Path.Combine(Upd, "staged"));
                ClearMarkers();
                current = InstalledVersion(dir);
                // Fall through: the staged copy and markers are gone, so what
                // follows can only start the pin or the build just put back.
            }

            bool pinnedReady = EnsurePinned(dir);
            if (PinnedActive())
            {
                if (pinnedReady)
                {
                    Log("starting the pinned 1.55.0; the current build is untouched");
                    return new LaunchPlan { Pinned = true };
                }
                Log("pinned 1.55.0 was chosen but is not usable; back to the current version");
                try { SetActive(false); } catch { }
            }

            // Offline rollback: previous\ is already on this computer.
            var rollback = ReadJson(Path.Combine(Upd, "rollback.json"));
            string prevDir = Path.Combine(Upd, "previous");
            string? prevVersion = Str(ReadJson(Path.Combine(prevDir, "previous.json")), "version");
            if (rollback is not null && prevVersion is not null &&
                File.Exists(Path.Combine(prevDir, "WockstarEngine.exe")))
            {
                Log($"rolling back {current} -> {prevVersion} (offline, from update/previous)");
                WriteJournal("rollback", current, prevVersion, "swapping");
                Snapshot(dir, Path.Combine(Upd, "redo"), current, "previous.json");
                SwapIn(dir, prevDir);
                // The build we just left becomes the new previous, so going
                // back is itself reversible.
                RemoveItem(prevDir);
                MoveDir(Path.Combine(Upd, "redo"), prevDir);
                WriteJournal("rollback", current, prevVersion, "trial");
                ClearMarkers();
                return new LaunchPlan { Trial = new Trial { Kind = "rollback", FromVersion = current, ToVersion = prevVersion } };
            }
            if (rollback is not null) { Log("rollback asked but no previous build kept; ignoring"); ClearMarkers(); }

            // Staged update: install it when the user chose it (apply.json),
            // or automatically when auto-update is on and it is not skipped.
            var staged = ReadJson(Path.Combine(Upd, "staged", "staged.json"));
            string? stagedVersion = Str(staged, "version");
            string stagedTree = Path.Combine(Upd, "staged", "Wockstar");
            if (stagedVersion is not null && Str(staged, "flavour") == "windows-app" &&
                Newer(stagedVersion, current) && Directory.Exists(stagedTree))
            {
                var cfg = ReadJson(Path.Combine(DataDir, "config.json"));
                bool auto = cfg is null || !cfg.TryGetPropertyValue("autoUpdate", out var a) ||
                            a is null || a.GetValue<bool>();
                bool skipped = Str(cfg, "skipVersion") == stagedVersion;
                var apply = ReadJson(Path.Combine(Upd, "apply.json"));
                bool chosen = apply is not null && Str(apply, "to") == stagedVersion;
                if (apply is not null && !chosen)
                {
                    Log($"ignoring an apply marker for {Str(apply, "to")}: {stagedVersion} is staged");
                    RemoveItem(Path.Combine(Upd, "apply.json"));
                }
                string? shellMin = Str(ReadJson(Path.Combine(stagedTree, "build.json")), "shellMin");
                if (chosen || (auto && !skipped))
                {
                    if (Newer(shellMin, Program.Version))
                    {
                        // The engine refuses to stage this; never swap it in either.
                        Log($"staged {stagedVersion} needs shell {shellMin}, this is {Program.Version}; it must be downloaded by hand");
                    }
                    else if (!VerifyStaged(staged))
                    {
                        // Changed on disk since the engine verified it: drop it
                        // whole. The version is not marked failed -- the engine
                        // downloads it again at its next check.
                        Log($"staged {stagedVersion} did not match its verified hashes; dropped");
                        RemoveItem(Path.Combine(Upd, "staged"));
                        ClearMarkers();
                    }
                    else
                    {
                        Log($"installing staged update {current} -> {stagedVersion} (engine only; the shell and pin stay)");
                        WriteJournal("update", current, stagedVersion, "swapping");
                        Snapshot(dir, prevDir, current, "previous.json");
                        SwapIn(dir, stagedTree);
                        WriteJournal("update", current, stagedVersion, "trial");
                        ClearMarkers();
                        return new LaunchPlan { Trial = new Trial { Kind = "update", FromVersion = current, ToVersion = stagedVersion } };
                    }
                }
                else Log($"staged {stagedVersion} held: auto={auto} skipped={skipped} chosen={chosen}");
            }

            SnapshotCurrentIfNeeded(dir, current);
            return new LaunchPlan();
        }
        catch (Exception ex)
        {
            // Never let update bookkeeping stop the app from starting.
            Log($"update step skipped: {ex.Message}");
            return new LaunchPlan();
        }
    }

    /// <summary>Wait for the engine to answer /api/state with the expected version.</summary>
    public static bool WaitHealthy(Process engine, int port, string token, string version, int seconds)
    {
        using var handler = new HttpClientHandler { UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (engine.HasExited) return false;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/state");
                request.Headers.Add("X-Wockstar-Token", token);
                using var response = http.Send(request);
                if (response.IsSuccessStatusCode)
                {
                    string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    var state = JsonNode.Parse(body) as JsonObject;
                    if (Str(state, "version") == version) return true;
                }
            }
            catch { /* not up yet */ }
            Thread.Sleep(300);
        }
        return false;
    }

    /// <summary>The trial build is healthy: keep it, drop the journal/staged copy.</summary>
    public static void CommitTrial(string dir, Trial trial)
    {
        try
        {
            Log($"{trial.Kind} to {trial.ToVersion} healthy; kept. Previous build stays in update/previous");
            RemoveItem(Path.Combine(Upd, "journal.json"));
            RemoveItem(Path.Combine(Upd, "staged"));
            SnapshotCurrentIfNeeded(dir, trial.ToVersion);
        }
        catch (Exception ex) { Log($"commit tidy failed: {ex.Message}"); }
    }

    /// <summary>The trial build failed its health check: restore the old
    /// build from the local copy (offline) and do not try that version again.</summary>
    public static void RollBackTrial(string dir, Trial trial)
    {
        try
        {
            Log($"{trial.Kind} to {trial.ToVersion} failed health check; restoring {trial.FromVersion} offline");
            if (trial.Kind == "rollback")
            {
                // previous\ now holds the build we rolled back FROM.
                string prevDir = Path.Combine(Upd, "previous");
                if (Directory.Exists(prevDir))
                {
                    Snapshot(dir, Path.Combine(Upd, "redo"), trial.ToVersion, "previous.json");
                    SwapIn(dir, prevDir);
                    RemoveItem(prevDir);
                    MoveDir(Path.Combine(Upd, "redo"), prevDir);
                }
            }
            else
            {
                string prevDir = Path.Combine(Upd, "previous");
                if (Directory.Exists(prevDir)) SwapIn(dir, prevDir);
                MarkFailed(trial.ToVersion);
            }
            RemoveItem(Path.Combine(Upd, "journal.json"));
            RemoveItem(Path.Combine(Upd, "staged"));
            ClearMarkers();
        }
        catch (Exception ex) { Log($"rollback of failed trial failed: {ex.Message}"); }
    }
}
