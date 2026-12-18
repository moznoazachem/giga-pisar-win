// Application entry: tray icon, push-to-talk wiring, model bootstrap.
//
// Flow: single-instance check -> settings -> tray icon -> model (download on
// first run) -> recognizer warm-up -> keyboard hook. Hold the key: record.
// Release: recognize and insert the text where the caret is.

using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace GigaPisar.App;

public partial class PisarApp : Application
{
    public static readonly string Version = ReadVersion();
    public const string SiteUrl = "https://gigapisar.github.io";
    public const string RepoUrl = "https://github.com/moznoazachem/giga-pisar-win";

    private static Mutex? _instanceMutex;
    /// <summary>A second launch (Start menu, desktop shortcut) signals the running instance to open Settings.</summary>
    private static EventWaitHandle? _showSettingsSignal;
    private const string ShowSettingsSignalName = "GigaPisar.ShowSettings";
    private static bool JustUpdated;

    /// <summary>Peak below this (about -75 dBFS) is digital silence: nothing reached the input at all.</summary>
    private const float SilenceFloor = 0.0002f;

    /// <summary>Quiet takes are scaled up to this peak before recognition; the model expects normal speech levels.</summary>
    private const float TargetPeak = 0.5f;
    private const float MaxGain = 200f;

    /// <summary>Takes shorter than this are treated as an accidental key press.</summary>
    private const int MinTakeSamples = Recorder.SampleRate / 4;

    private Settings _settings = new();
    private Forms.NotifyIcon? _tray;
    private System.Drawing.Icon? _iconIdle;
    private System.Drawing.Icon? _iconBusy;
    private IntPtr _busyIconHandle;
    /// <summary>The speech model: loaded at startup, freed after the idle time chosen in Settings, and
    /// loaded again at the next key press, while the user speaks.</summary>
    private readonly IdleCache<Core.Recognizer> _model = new(LoadModel);
    /// <summary>The model has loaded once: the installation works and the hotkey may start takes.</summary>
    private bool _modelReady;
    private readonly DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    /// <summary>Test aid: PISAR_FREE_MODEL_AFTER=30 frees the model after 30 idle seconds.</summary>
    private static readonly TimeSpan? FreeModelOverride =
        int.TryParse(Environment.GetEnvironmentVariable("PISAR_FREE_MODEL_AFTER"), out int seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;
    private KeyboardHook? _hook;
    private readonly Recorder _recorder = new();
    private OverlayWindow? _overlay;

    // Hands-free recording (#13): a quick double press records without holding the key.
    // A single press stops, Esc cancels. Mirrors the macOS app.
    private bool _locked, _lockPending, _swallowRelease;
    private long _pressTick, _lastTapUpTick;
    private const long DoubleTapMs = 350, TapMaxMs = 300;
    private string? _lastText;
    private SettingsWindow? _settingsWindow;
    private UpdateWindow? _updateWindow;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _busy;
    /// <summary>Text selected when the key went down (read in the background); a take with a selection is a command on it.</summary>
    private Task<string?>? _selectionAtPress;
    /// <summary>Replacement dictionary compiled from Settings; applied to the raw transcript before the Brain.</summary>
    private WordDictionary.Compiled _wordDictionary = WordDictionary.Compile(Array.Empty<DictionaryRule>());

    /// <summary>The Brain can work right now: chosen, and set up (downloaded or configured).</summary>
    private bool BrainUsable => _settings.Brain switch
    {
        BrainSource.Local => LocalBrain.Downloaded,
        BrainSource.Server => Brain.ServerConfigured(_settings),
        _ => false,
    };

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--transcribe")
            return CliTranscribe(args[1], args[2]);
        if (args.Length >= 1 && args[0] == "--overlay-demo")
            return OverlayDemo(args.Length >= 2 ? args[1] : null);
        if (args.Length >= 2 && args[0] == "--mic-probe")
            return MicProbe(args[1]);
        if (args.Length >= 2 && args[0] == "--mic-test")
            return MicTest(args[1]);
        if (args.Length >= 3 && args[0] == "--brain-test")
            return BrainTest(args[1], args[2]);
        if (args.Length >= 2 && args[0] == "--brain-download")
            return BrainDownload(args[1]);
        if (args.Length >= 2 && args[0] == "--selection-test")
        {
            // Diagnostics: what UI Automation reports as selected in the foreground app.
            var sel = SelectionReader.TryGetAsync().GetAwaiter().GetResult();
            var before = SelectionReader.CharBeforeCaretAsync().GetAwaiter().GetResult();
            File.WriteAllText(args[1], (sel == null ? "(no selection)\n" : $"{sel.Length} chars:\n{sel}\n")
                + (before == null ? "(no character before the caret)\n" : $"before the caret: U+{(int)before.Value:X4}\n"));
            return 0;
        }
        if (args.Length >= 3 && args[0] == "--shot")
            return WindowShot(args[1], args[2], args.Length >= 4 ? args[3] : "ru", args.Length >= 5 ? args[4] : null);
        if (args.Length >= 2 && args[0] == "--storage-info")
        {
            // Diagnostics: where this copy keeps settings, models and logs (portable or installed).
            var current = Settings.Load();
            Settings.UseModelsDir(current.ModelsDir);
            File.WriteAllText(args[1],
                $"portable={AppPaths.IsPortable}\nbase={AppPaths.BaseDir}\nappData={AppPaths.AppDataDir}\nlocalData={AppPaths.LocalDataDir}\n" +
                $"settings={Settings.SettingsPath}\nmodelsRoot={Settings.ModelsRoot}\nmodel={Settings.ModelDir}\n");
            return 0;
        }
        JustUpdated = args.Length >= 1 && args[0] == "--updated";

        _instanceMutex = new Mutex(true, "GigaPisar.SingleInstance", out bool first);
        if (!first)
        {
            try
            {
                // We were started by the user and may take the foreground; pass that right on to the running instance.
                Native.AllowSetForegroundWindow(Native.ASFW_ANY);
                if (EventWaitHandle.TryOpenExisting(ShowSettingsSignalName, out var signal)) signal.Set();
            }
            catch { }
            return 0;
        }
        _showSettingsSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSettingsSignalName);

        var app = new PisarApp();
        app.InitializeComponent();
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Write($"unhandled: {e.Exception}");
            e.Handled = true;
        };
        app.Startup += app.OnStartup;
        return app.Run();
    }

    private static string ReadVersion()
    {
        var info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        int plus = info.IndexOf('+');
        return plus > 0 ? info[..plus] : info;
    }

    /// <summary>Diagnostics: records two seconds from the default microphone and writes backend, sample count and peak to a file.</summary>
    private static int MicTest(string outPath)
    {
        try
        {
            var rec = new Recorder();
            rec.StartAsync().GetAwaiter().GetResult();
            Thread.Sleep(2000);
            var samples = rec.StopAsync().GetAwaiter().GetResult();
            File.WriteAllText(outPath, $"backend={rec.Backend} devices={Recorder.DeviceCount} default={Recorder.DefaultDeviceName()} samples={samples.Length} seconds={samples.Length / (double)Recorder.SampleRate:F2} peak={20 * Math.Log10(Math.Max(rec.TakePeak, 1e-9)):F0}dBFS\n");
            return 0;
        }
        catch (Exception e)
        {
            File.WriteAllText(outPath, "ERROR: " + e);
            return 1;
        }
    }

    /// <summary>
    /// Diagnostics for a microphone that will not open: tries every way of opening the default input
    /// (format by Windows or by the device, with and without conversion and event callback) and writes
    /// which call Windows refuses and with what code. Nothing is recorded or kept.
    /// </summary>
    private static int MicProbe(string outPath)
    {
        var sb = new StringBuilder();
        try
        {
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            foreach (var d in enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active))
                sb.AppendLine($"input: {d.FriendlyName}");
            using var device = enumerator.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.Role.Console);
            sb.AppendLine($"default: {device.FriendlyName}");
            NAudio.Wave.WaveFormat mix;
            using (var client = device.CreateAudioClient())
            {
                mix = client.MixFormat;
                sb.AppendLine($"mix format: {mix.Encoding} {mix.SampleRate} Hz {mix.Channels} ch {mix.BitsPerSample} bit, block {mix.BlockAlign}, extra {mix.ExtraSize}");
                sb.AppendLine($"device period: default {client.DefaultDevicePeriod / 10000.0} ms, minimum {client.MinimumDevicePeriod / 10000.0} ms");
            }
            var formats = new (string Name, NAudio.Wave.WaveFormat? Format)[]
            {
                ("16 kHz PCM16 mono", new NAudio.Wave.WaveFormat(16000, 16, 1)),
                ("device mix format", null),
                ("float, device rate and channels", NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, mix.Channels)),
            };
            const NAudio.CoreAudioApi.AudioClientStreamFlags convert =
                NAudio.CoreAudioApi.AudioClientStreamFlags.AutoConvertPcm | NAudio.CoreAudioApi.AudioClientStreamFlags.SrcDefaultQuality;
            var flagSets = new (string Name, NAudio.CoreAudioApi.AudioClientStreamFlags Flags)[]
            {
                ("convert + event", convert | NAudio.CoreAudioApi.AudioClientStreamFlags.EventCallback),
                ("convert, polled", convert),
                ("event", NAudio.CoreAudioApi.AudioClientStreamFlags.EventCallback),
                ("polled", NAudio.CoreAudioApi.AudioClientStreamFlags.None),
            };
            foreach (var (fname, format) in formats)
            foreach (var (flagName, flags) in flagSets)
            {
                string stage = "create";
                try
                {
                    using var client = device.CreateAudioClient();
                    var wf = format ?? client.MixFormat;
                    stage = "initialize";
                    client.Initialize(NAudio.CoreAudioApi.AudioClientShareMode.Shared, flags, 200 * 10000, 0, wf, Guid.Empty);
                    using var ev = new EventWaitHandle(false, EventResetMode.AutoReset);
                    if ((flags & NAudio.CoreAudioApi.AudioClientStreamFlags.EventCallback) != 0)
                    {
                        stage = "set event";
                        client.SetEventHandle(ev.SafeWaitHandle.DangerousGetHandle());
                    }
                    stage = "start";
                    client.Start();
                    Thread.Sleep(300);
                    stage = "read";
                    int packet = client.AudioCaptureClient.GetNextPacketSize();
                    client.Stop();
                    sb.AppendLine($"OK    {fname} / {flagName}: next packet {packet} frames");
                }
                catch (Exception e)
                {
                    sb.AppendLine($"FAIL  {fname} / {flagName}: at {stage}, 0x{e.HResult:X8} {e.GetType().Name}: {e.Message}");
                }
            }
        }
        catch (Exception e)
        {
            sb.AppendLine($"ERROR: 0x{e.HResult:X8} {e}");
        }
        File.WriteAllText(outPath, sb.ToString());
        return 0;
    }

    /// <summary>Diagnostics: runs the saved Brain settings on the text of <paramref name="inPath"/>.</summary>
    private static int BrainTest(string inPath, string outPath)
    {
        try
        {
            var s = Settings.Load();
            s.Save();   // rewrites the file, so a plain-text key from the first Brain build gets encrypted
            var sw = Stopwatch.StartNew();
            var input = File.ReadAllText(inPath).Trim();
            var cmd = Brain.ParseCommand(input);
            var log = new StringBuilder();
            var cleaned = Brain.TransformAsync(s, cmd?.body ?? input, cmd?.command,
                status => log.Append($"[{sw.ElapsedMilliseconds} ms] {status}\n"), CancellationToken.None).GetAwaiter().GetResult();
            File.WriteAllText(outPath, $"brain={s.Brain} server={SpeechCleanup.HostOf(s.CleanupEndpointUrl)} command={cmd?.command ?? "(every take)"} ms={sw.ElapsedMilliseconds}\n{log}{cleaned}\n");
            LocalBrain.Stop();
            return 0;
        }
        catch (Exception e)
        {
            File.WriteAllText(outPath, "ERROR: " + e);
            return 1;
        }
    }

    /// <summary>
    /// Screenshots for articles: opens Settings on a section with example values (nothing is saved),
    /// captures exactly its frame from the screen and exits. Needs the display on.
    /// kind: settings | brain (alias server) | about | offer. keyFile, if given, holds a real key so the
    /// key field shows its true length in dots; the file is the caller's to delete.
    /// </summary>
    private static int WindowShot(string kind, string outPath, string lang, string? keyFile)
    {
        var app = new PisarApp();
        app.InitializeComponent();
        app.Startup += async (_, _) =>
        {
            L.Apply(lang == "en" ? UiLanguage.English : UiLanguage.Russian);
            var s = new Settings
            {
                Brain = BrainSource.Server,
                CleanupEndpointUrl = "https://api.deepseek.com/v1",
                CleanupApiKey = keyFile != null && File.Exists(keyFile) ? File.ReadAllText(keyFile).Trim() : "sk-00000000000000000000000000000000",
                CleanupModel = "deepseek-flash",
            };
            var sw = new SettingsWindow(s, () => { }, () => { }, _ => Task.CompletedTask, () => Core.SpeechModel.V3, _ => Task.CompletedTask);   // as an updated install sees it
            sw.ShowPage(kind switch { "dictionary" => SettingsWindow.Page.Dictionary, "brain" or "server" => SettingsWindow.Page.Brain, "about" => SettingsWindow.Page.About, "edit" => SettingsWindow.Page.Edit, _ => SettingsWindow.Page.Dictation });
            Window w = kind == "offer" ? new OfferWindow(Core.SpeechModel.V4) : sw;
            w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            w.Topmost = true;
            w.Show();
            w.Activate();
            if (kind == "dictation-end")
            {
                await Task.Delay(300);
                sw.ScrollToEnd();
            }
            await Task.Delay(1500);
            var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
            if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out var r, System.Runtime.InteropServices.Marshal.SizeOf<Native.RECT>()) != 0)
                Native.GetWindowRect(hwnd, out r);
            using (var bmp = new System.Drawing.Bitmap(r.Right - r.Left, r.Bottom - r.Top))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                    g.CopyFromScreen(r.Left, r.Top, 0, 0, bmp.Size);
                bmp.Save(outPath, System.Drawing.Imaging.ImageFormat.Png);
            }
            app.Shutdown();
        };
        return app.Run();
    }

    /// <summary>Diagnostics: the local Brain download without the window, progress written to <paramref name="outPath"/>.</summary>
    private static int BrainDownload(string outPath)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            int lastPercent = -1;
            var progress = new SyncProgress(p =>
            {
                int pct = p.Total > 0 ? (int)(100 * p.Received / p.Total) : -1;
                if (p.Stage != "download" || pct / 10 != lastPercent / 10)
                {
                    lastPercent = pct;
                    File.AppendAllText(outPath, $"[{sw.Elapsed.TotalSeconds:F0}s] {p.Stage} {pct}%\n");
                }
            });
            LocalBrain.DownloadAsync(progress, CancellationToken.None).GetAwaiter().GetResult();
            File.AppendAllText(outPath, $"OK in {sw.Elapsed.TotalSeconds:F0}s, downloaded={LocalBrain.Downloaded}\n");
            return 0;
        }
        catch (Exception e)
        {
            File.AppendAllText(outPath, "ERROR: " + e + "\n");
            return 1;
        }
    }

    private sealed class SyncProgress(Action<ModelDownloader.Progress> report) : IProgress<ModelDownloader.Progress>
    {
        public void Report(ModelDownloader.Progress value) => report(value);
    }

    /// <summary>Design aid: shows the overlay with synthetic levels for a few seconds, then the "recognizing" state.</summary>
    private static void SaveShot(Window w, string path)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
        Native.GetWindowRect(hwnd, out var r);
        using var bmp = new System.Drawing.Bitmap(r.Right - r.Left, r.Bottom - r.Top);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen(r.Left, r.Top, 0, 0, bmp.Size);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static int OverlayDemo(string? lockedShot)
    {
        var app = new PisarApp();
        app.InitializeComponent();
        app.Startup += async (_, _) =>
        {
            L.Apply(UiLanguage.Russian);
            var overlay = new OverlayWindow(new Settings(), () => { });
            overlay.ShowListening(null, demo: true);
            await Task.Delay(3000);
            // Hands-free: lock, time and the first-time caption; with a path, the pill is saved as pictures.
            overlay.SetLocked(DateTime.UtcNow.AddSeconds(-42));
            overlay.ShowCaption(L.T("Запись идёт сама. Остановить: правый Ctrl, отменить: Esc",
                                    "Recording on its own. Stop: right Ctrl, cancel: Esc"), 2500);
            await Task.Delay(1200);
            if (lockedShot != null) SaveShot(overlay, lockedShot.Replace(".png", "-caption.png"));
            await Task.Delay(2500);
            if (lockedShot != null) SaveShot(overlay, lockedShot);
            await Task.Delay(1500);
            overlay.SetLocked(null);
            overlay.ShowRecognizing();
            await Task.Delay(3000);
            overlay.ShowHint(L.T("Тишина на входе. Проверьте микрофон", "Silence on input. Check the microphone"));
            await Task.Delay(3000);
            app.Shutdown();
        };
        return app.Run();
    }

    /// <summary>Headless mode for testing: recognize a WAV file, write the text to a file.</summary>
    private static int CliTranscribe(string wavPath, string outPath)
    {
        try
        {
            var modelDir = Environment.GetEnvironmentVariable("PISAR_MODEL_DIR") is { Length: > 0 } env ? env : Settings.ModelDir;
            var sw = Stopwatch.StartNew();
            using var rec = Core.Recognizer.Open(modelDir, Environment.GetEnvironmentVariable("PISAR_MODEL"));
            var load = sw.Elapsed.TotalSeconds;
            var (samples, rate) = Core.AudioUtils.ReadWav(wavPath);
            sw.Restart();
            var text = rec.Transcribe(samples, rate);
            var run = sw.Elapsed.TotalSeconds;
            File.WriteAllText(outPath,
                $"load={load:F2}s recognize={run:F2}s audio={(double)samples.Length / rate:F1}s rss={Process.GetCurrentProcess().WorkingSet64 / 1048576}MB model={rec.Model.Id}\n{Dashes.Removed(text)}\n");
            return 0;
        }
        catch (Exception e)
        {
            File.WriteAllText(outPath, "ERROR: " + e);
            return 1;
        }
    }

    private async void OnStartup(object sender, StartupEventArgs e)
    {
        _settings = Settings.Load();
        Settings.UseModelsDir(_settings.ModelsDir);
        _wordDictionary = WordDictionary.Compile(_settings.DictionaryRules);
        ChosenSpeechModel = _settings.SpeechModel;
        L.Apply(_settings.Language);
        Log.Write($"start v{Version}");

        _iconIdle = LoadIcon();
        _iconBusy = MakeBusyIcon(_iconIdle, out _busyIconHandle);
        _tray = new Forms.NotifyIcon
        {
            Icon = _iconIdle,
            Text = L.T("Гига Писарь", "Giga Pisar"),
            Visible = true,
            ContextMenuStrip = BuildMenu(),
        };
        _tray.DoubleClick += (_, _) => ShowSettings();
        new Thread(() =>
        {
            while (_showSettingsSignal!.WaitOne() && !_lifetime.IsCancellationRequested)
                Dispatcher.BeginInvoke(ShowSettings);
        }) { IsBackground = true, Name = "show-settings-signal" }.Start();

        // The key is listened to before the model is here, so that a press gets an answer instead of silence.
        try
        {
            _hook = new KeyboardHook(_settings.HotkeyVk);
            _hook.Pressed += () => Dispatcher.BeginInvoke(() => _ = HandlePressAsync());
            _hook.Released += () => Dispatcher.BeginInvoke(OnHotkeyReleased);
            _hook.EscapePressed += () => Dispatcher.BeginInvoke(() => _ = CancelHandsFreeAsync());
        }
        catch (Exception ex)
        {
            Log.Write($"hook failed: {ex}");
        }

        if (!Core.Recognizer.ModelExists(Settings.ModelDir))
        {
            // A fresh install gets the new model at once; v3 stays with those who already have it.
            var ok = await new DownloadWindow(Core.SpeechModel.V4, Settings.ModelDir).RunAsync();
            if (!ok) { Quit(); return; }
        }

        SetStatus(L.T("Загружаю модель…", "Loading the model…"));
        try
        {
            await _model.GetAsync();
            _modelReady = true;
        }
        catch (Exception ex)
        {
            Log.Write($"model load failed: {ex}");
            string why = ex.ToString().Contains("NativeMethods", StringComparison.Ordinal) || ex is DllNotFoundException
                ? L.T("Не загрузилась библиотека распознавания ONNX Runtime. Обычно это значит, что в Windows нет библиотек Visual C++. Поставьте их с сайта Microsoft (aka.ms/vs/17/release/vc_redist.x64.exe) и запустите Писаря снова.",
                      "The ONNX Runtime library did not load. Usually Windows is missing the Visual C++ runtime. Install it from Microsoft (aka.ms/vs/17/release/vc_redist.x64.exe) and start Pisar again.")
                : ex.Message;
            MessageBox.Show(L.T("Не удалось загрузить модель распознавания.", "Could not load the speech model.") + "\n\n" + why,
                L.T("Гига Писарь", "Giga Pisar"), MessageBoxButton.OK, MessageBoxImage.Error);
            Quit();
            return;
        }
        _idleTimer.Tick += (_, _) => FreeIdleModel();
        _idleTimer.Start();

        _recorder.TakeTooLong += () => Dispatcher.BeginInvoke(() => { EndLock(); _ = HandleReleaseAsync(); });
        SetStatus(null);
        if (JustUpdated)
        {
            Updater.Cleanup();
            _tray.ShowBalloonTip(6000, L.T($"Гига Писарь обновлён до {Version}", $"Giga Pisar updated to {Version}"),
                L.T("Всё готово, можно диктовать.", "All set, dictate away."), Forms.ToolTipIcon.None);
        }
        if (!AppPaths.IsPortable) _ = UpdateLoopAsync();
        if (!_settings.FirstRunDone)
        {
            _settings.FirstRunDone = true;
            _settings.Save();
            _tray.ShowBalloonTip(8000, L.T("Гига Писарь готов", "Giga Pisar is ready"),
                L.T($"Поставьте курсор в любой текст, зажмите {Settings.HotkeyTitle(_settings.HotkeyVk)} и говорите. Отпустите, и текст появится сам.",
                    $"Put the cursor in any text, hold {Settings.HotkeyTitle(_settings.HotkeyVk)} and speak. Release, and the text appears by itself."),
                Forms.ToolTipIcon.None);
        }
        else _ = OfferNewSpeechModelAsync();
    }

    // ── updates ──────────────────────────────────────────────────

    private async Task UpdateLoopAsync()
    {
        if (AppPaths.IsPortable) return;
        try
        {
            await Task.Delay(Updater.FirstCheckDelay, _lifetime.Token);
            while (!_lifetime.IsCancellationRequested)
            {
                if (_settings.CheckUpdates) await CheckForUpdatesAsync(silent: true);
                await Task.Delay(Updater.CheckInterval, _lifetime.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task CheckForUpdatesAsync(bool silent)
    {
        if (AppPaths.IsPortable)
        {
            if (!silent)
                _tray?.ShowBalloonTip(8000, L.T("Гига Писарь", "Giga Pisar"),
                    L.T("Это портативная версия: она не устанавливается и не обновляется сама. Скачайте новый архив и замените папку программы, сохранив settings.json.",
                        "This is the portable build: it does not install or update itself. Download the new archive and replace the app folder, keeping settings.json."),
                    Forms.ToolTipIcon.None);
            return;
        }
        if (_updateWindow != null) { if (!silent) _updateWindow.BringBack(); return; }
        UpdateInfo? info;
        try { info = await Updater.CheckAsync(_lifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (info == null)
        {
            if (!silent)
                _tray?.ShowBalloonTip(4000, L.T("Гига Писарь", "Giga Pisar"),
                    L.T($"У вас последняя версия, {Version}.", $"You have the latest version, {Version}."), Forms.ToolTipIcon.None);
            return;
        }
        _updateWindow = new UpdateWindow(info, Quit);
        _updateWindow.Closed += (_, _) => _updateWindow = null;
        _updateWindow.Show();
        _updateWindow.Activate();
    }

    // ── push-to-talk ─────────────────────────────────────────────

    /// <summary>As on macOS: once the selection is read, say how much is selected and what to do.</summary>
    private async Task HintSelectionAsync(Task<string?> read)
    {
        var selected = await read;
        if (selected == null || !_recorder.IsRecording) return;
        string text = L.T($"Выделено {selected.Length} знаков. Скажите, что с ними сделать",
                          $"{selected.Length} characters selected. Say what to do with them");
        if (_settings.ShowOverlay) _overlay?.ShowCaption(text);
        else _tray?.ShowBalloonTip(2500, L.T("Гига Писарь", "Giga Pisar"), text, Forms.ToolTipIcon.None);
    }

    private async Task HandlePressAsync()
    {
        if (!_modelReady)
        {
            Hint(Core.Recognizer.ModelExists(Settings.ModelDir)
                ? L.T("Модель распознавания ещё загружается. Диктовка заработает через несколько секунд.",
                      "The speech model is still loading. Dictation will work in a few seconds.")
                : L.T("Модель распознавания ещё качается. Диктовка заработает, как только она скачается.",
                      "The speech model is still downloading. Dictation will work as soon as it is here."));
            return;
        }
        if (_locked)
        {
            // A single press ends a hands-free recording; its release is ours too.
            _swallowRelease = true;
            _lastTapUpTick = 0;
            EndLock();
            _ = HandleReleaseAsync();
            return;
        }
        long now = Environment.TickCount64;
        bool doubleTap = _settings.HandsFree && _lastTapUpTick != 0 && now - _lastTapUpTick < DoubleTapMs;
        _lastTapUpTick = 0;
        _pressTick = now;
        if (doubleTap)
        {
            _lockPending = true;
            // The first tap's tiny take may still be closing the device.
            for (int i = 0; i < 40 && _busy; i++) await Task.Delay(15);
        }
        if (_busy || !_modelReady || _recorder.IsRecording) { _lockPending = false; return; }
        // A model freed while Pisar sat idle loads again now, while the user speaks; the release waits for it.
        if (!_model.IsLoaded) Log.Write("model: loading again for this take");
        _ = _model.GetAsync();
        _selectionAtPress = BrainUsable && _settings.BrainOnSelection ? SelectionReader.TryGetAsync(_lifetime.Token) : null;
        if (_selectionAtPress != null) _ = HintSelectionAsync(_selectionAtPress);
        try
        {
            await _recorder.StartAsync();
        }
        catch (Exception ex)
        {
            Log.Write($"mic failed: {ex.GetType().Name}: {ex.Message} (devices: {Recorder.DeviceCount})");
            string why = Recorder.DeviceCount == 0
                ? L.T("Windows не видит ни одного устройства записи. Подключите микрофон или включите его в Параметрах звука, раздел «Ввод».",
                      "Windows sees no recording device. Connect a microphone or enable one in Sound settings, Input.")
                : ex is MicrophoneBlockedException
                ? L.T("Похоже, запись звука запрещает антивирус или корпоративная политика, например Kaspersky («Предотвращение вторжений»). Разрешите Гига Писарю доступ к микрофону в настройках защиты или попросите об этом администратора.",
                      "Recording seems to be blocked by an antivirus or a corporate policy, for example Kaspersky (Intrusion prevention). Allow Giga Pisar to use the microphone in its settings or ask your administrator.")
                : ex is UnauthorizedAccessException || ex.Message.Contains("0x80070005") || ex.Message.Contains("denied", StringComparison.OrdinalIgnoreCase)
                ? L.T("Windows не даёт доступ к микрофону. Параметры → Конфиденциальность и защита → Микрофон: включите «Доступ к микрофону» и «Разрешить классическим приложениям доступ к микрофону».",
                      "Windows denies microphone access. Settings, Privacy and security, Microphone: turn on microphone access and let desktop apps use the microphone.")
                : L.T($"Не удалось открыть микрофон: {ex.Message}", $"Could not open the microphone: {ex.Message}");
            _tray?.ShowBalloonTip(8000, L.T("Микрофон недоступен", "Microphone unavailable"), why, Forms.ToolTipIcon.Warning);
            _lockPending = false;
            return;
        }
        // A tap shorter than the device open: the release has already ended this take, and nothing
        // would hide the pill again.
        if (!_recorder.IsRecording) { _lockPending = false; return; }
        if (_tray != null) _tray.Icon = _iconBusy;
        if (_settings.ShowOverlay)
        {
            _overlay ??= new OverlayWindow(_settings, _settings.Save);
            _overlay.ShowListening(_recorder);
        }
        if (_lockPending) { _lockPending = false; Lock(); }
    }

    private void OnHotkeyReleased()
    {
        if (_swallowRelease) { _swallowRelease = false; return; }
        long now = Environment.TickCount64;
        _lastTapUpTick = now - _pressTick < TapMaxMs ? now : 0;
        if (_locked || _lockPending) return;
        _ = HandleReleaseAsync();
    }

    private void Lock()
    {
        _locked = true;
        if (_hook != null) _hook.CaptureEscape = true;
        Log.Write("hands-free recording");
        if (_settings.ShowOverlay)
        {
            _overlay?.SetLocked(DateTime.UtcNow);
            if (_settings.HandsFreeHints < 3)
            {
                _settings.HandsFreeHints++;
                _settings.Save();
                string title = Settings.HotkeyTitle(_settings.HotkeyVk);
                string key = char.ToLower(title[0]) + title[1..];
                _overlay?.ShowCaption(L.T($"Запись идёт сама. Остановить: {key}, отменить: Esc",
                                          $"Recording on its own. Stop: {key}, cancel: Esc"), 3000);
            }
        }
    }

    private void EndLock()
    {
        _locked = false;
        _lockPending = false;
        if (_hook != null) _hook.CaptureEscape = false;
        _overlay?.SetLocked(null);
    }

    /// <summary>Esc during a hands-free recording: the take is dropped, nothing is pasted.</summary>
    private async Task CancelHandsFreeAsync()
    {
        if (!_locked) return;
        EndLock();
        if (!_recorder.IsRecording || _busy) return;
        _busy = true;
        try { await _recorder.StopAsync(); }
        catch (Exception ex) { Log.Write($"cancel: {ex.Message}"); }
        finally
        {
            _busy = false;
            _overlay?.HideNow();
            if (_tray != null) _tray.Icon = _iconIdle;
            Log.Write("hands-free recording canceled");
        }
    }

    /// <summary>Peaks of 0–0.5 s, 0.5–1 s and the rest, in dBFS: shows whether a quick re-press loses the start of a take.</summary>
    private static string PartPeaks(float[] samples)
    {
        int half = Recorder.SampleRate / 2;
        static string Db(float[] a, int from, int to)
        {
            float p = 0;
            for (int i = Math.Max(0, from); i < Math.Min(a.Length, to); i++) p = Math.Max(p, Math.Abs(a[i]));
            return p == 0 ? "-" : (20 * Math.Log10(p)).ToString("F0");
        }
        return $"{Db(samples, 0, half)}/{Db(samples, half, 2 * half)}/{Db(samples, 2 * half, samples.Length)}";
    }

    private async Task HandleReleaseAsync()
    {
        if (!_recorder.IsRecording || _busy) return;
        _busy = true;
        var overlay = _settings.ShowOverlay ? _overlay : null;
        try
        {
            var samples = await _recorder.StopAsync();
            overlay?.ShowRecognizing();

            float peak = _recorder.TakePeak;
            // The model invents words when fed silence or flat noise. Absolute level is a poor
            // test (a line-level receiver on a mic jack sits 50 dB down), so we look for speech
            // dynamics: loud stretches well above the quiet ones.
            bool silent = peak < SilenceFloor || !HasSpeechDynamics(samples);
            Log.Write($"take {samples.Length / (double)Recorder.SampleRate:F1}s peak {20 * Math.Log10(Math.Max(peak, 1e-9)):F0} dBFS silent={silent}"
                      + $" gap {_recorder.GapMs:F0}ms via {_recorder.Backend} parts {PartPeaks(samples)}");

            string text = "";
            string? brainFailure = null;
            bool editedSelection = false;
            bool brainCommand = false;
            if (!silent && samples.Length > MinTakeSamples)
            {
                if (_settings.KeepLastRecording)
                    Core.AudioUtils.WriteWav(samples, Recorder.SampleRate, Settings.LastTakePath);

                // Windows input levels vary wildly (a line-level receiver on a mic jack can sit
                // 50 dB down). Normalize quiet takes so the model sees ordinary speech.
                if (peak < TargetPeak)
                {
                    float gain = Math.Min(TargetPeak / peak, MaxGain);
                    for (int i = 0; i < samples.Length; i++) samples[i] *= gain;
                }
                Core.Recognizer model;
                try
                {
                    model = await _model.GetAsync();   // usually in memory; after an idle spell, loading since the press
                }
                catch (Exception ex)
                {
                    Log.Write($"model load failed: {ex}");
                    Hint(L.T($"Не удалось загрузить модель распознавания: {ex.Message}", $"Could not load the speech model: {ex.Message}"));
                    return;
                }
                text = Dashes.Removed(await Task.Run(() => model.Transcribe(samples, Recorder.SampleRate)));
                if (_settings.DropHesitations) text = Hesitations.Removed(text);
                // The person's dictionary fixes names and terms before the Brain reads the text.
                if (text.Length > 0) text = _wordDictionary.Apply(text);
                if (Brain.CancelledBody(text) is { } kept)
                {
                    // Said "Писарь, отмена": paste nothing, but keep the words for "Copy last dictation".
                    Log.Write("take canceled by voice");
                    if (kept.Length > 0) _lastText = kept;
                    _selectionAtPress = null;
                    Hint(L.T("Отменено, ничего не вставил", "Canceled, nothing pasted"));
                    return;
                }
                string? selected = _selectionAtPress != null && text.Length > 0 ? await _selectionAtPress : null;
                _selectionAtPress = null;
                if (selected != null)
                {
                    // Selected text + speech = a command on the selection ("make it shorter", "translate").
                    // The answer is pasted over the selection; Ctrl+Z in the app brings the original back.
                    Log.Write($"brain on selection, {selected.Length} chars");
                    var (answer, failure) = await RunBrainAsync(selected, Brain.StripAddress(text), selection: true, overlay);
                    if (_lifetime.IsCancellationRequested) return;
                    if (answer == null)
                    {
                        Hint(L.T($"Мозг не справился: {failure}. Выделенный текст не тронут.",
                                 $"The Brain failed: {failure}. The selection is untouched."));
                        return;   // never paste the spoken command over the user's text
                    }
                    text = answer;
                    editedSelection = true;
                }
                else if (text.Length > 0 && BrainUsable)
                {
                    var cmd = Brain.ParseCommand(text);
                    if (cmd != null || (_settings.BrainEveryTake && !Brain.TooShortToEdit(text, _settings.BrainSkipShort)))
                    {
                        string body = cmd?.body ?? text;
                        if (cmd != null) Log.Write($"brain command, {body.Length} chars");
                        brainCommand = cmd != null;
                        var (answer, failure) = await RunBrainAsync(body, cmd?.command, selection: false, overlay);
                        if (_lifetime.IsCancellationRequested) return;
                        brainFailure = failure;
                        text = answer ?? body;   // on failure the dictation goes in as recognized, without the command
                    }
                }
            }

            // Simple syntax is for dictation only: a Brain answer to a command or an edited selection goes in as is.
            if (text.Length > 0 && _settings.SimpleSyntax && !editedSelection && !brainCommand)
            {
                var simple = SimpleSyntax.Apply(text);
                Log.Write($"simple syntax: {(simple == text ? "unchanged" : "applied")}, {text.Length} chars");
                text = simple;
            }
            else if (text.Length > 0)
                Log.Write($"insert as is: simple={_settings.SimpleSyntax} selection={editedSelection} command={brainCommand}");

            // The person's own mark at the end of a dictation (#20); a Brain answer to a command or an edited selection goes in as is.
            if (text.Length > 0 && !editedSelection && !brainCommand && _settings.EndMark.Length > 0)
                text = EndMark.Apply(text, _settings.EndMark);

            // A trailing space, so the next dictation does not stick to this one ("работает.Хотя").
            // Not when the text replaces a selection: there it would be one space too many.
            if (text.Length > 0 && !editedSelection && !char.IsWhiteSpace(text[^1])) text += " ";

            if (text.Length > 0)
            {
                overlay?.HideNow();
                var mode = _settings.InsertMode;
                TextInserter.KeepOnClipboard = _settings.KeepOnClipboard;
                _lastText = text.TrimEnd();
                // The previous dictation's trailing space may not have survived the paste (#19):
                // when the caret stands right after a word, a space goes in first.
                bool spaceFirst = !editedSelection && mode == InsertMode.Paste
                    && Spacing.NeedsSeparator(await SelectionReader.CharBeforeCaretAsync(), text);
                if (spaceFirst) Log.Write("insert: a space first, the caret is right after a word");
                var result = await Task.Run(() => TextInserter.Insert(text, mode, _lifetime.Token, spaceFirst));
                if (result == InsertResult.Blocked)
                    Hint(L.T("Это окно запущено от администратора, вставить туда нельзя. Текст лежит в буфере обмена.",
                             "That window runs as administrator; typing into it is blocked. The text is on the clipboard."));
                else if (brainFailure != null)
                    Hint(L.T($"Мозг не справился: {brainFailure}. Вставлен текст без правки.",
                             $"The Brain failed: {brainFailure}. Inserted the text as recognized."));
                else if (editedSelection)
                    Hint(L.T("Готово. Вернуть как было: Ctrl+Z", "Done. Undo with Ctrl+Z"));
            }
            else if (samples.Length <= MinTakeSamples)
            {
                overlay?.HideNow();
            }
            else
            {
                Hint(silent
                    ? L.T("Тишина на входе. Проверьте микрофон и его громкость: " + Recorder.DefaultDeviceName(),
                          "Silence on input. Check the microphone and its level: " + Recorder.DefaultDeviceName())
                    : L.T("Не разобрал. Попробуйте ещё раз ближе к микрофону.",
                          "Could not make it out. Try again closer to the microphone."));
            }
        }
        catch (Exception ex)
        {
            Log.Write($"take failed: {ex}");
            overlay?.HideNow();
        }
        finally
        {
            _busy = false;
            _model.Touch();   // the idle time counts from the end of the take
            if (_tray != null) _tray.Icon = _iconIdle;
        }
    }

    /// <summary>The speech model download under way, started from Settings or the offer; null when none is.</summary>
    private DownloadWindow? _speechModelDownload;

    /// <summary>The person's pick, for the loader that runs on a pool thread.</summary>
    private static volatile string? ChosenSpeechModel;

    /// <summary>The model dictation runs on; null when none is on the disk.</summary>
    private Core.SpeechModel? SpeechModelInUse() =>
        Core.SpeechModel.Present(Settings.ModelDir, _settings.SpeechModel).FirstOrDefault();

    /// <summary>
    /// A person's pick in Settings or in the offer. A model already on the disk is switched to at once,
    /// another one is downloaded first; the old files stay for the way back.
    /// </summary>
    private async Task SelectSpeechModelAsync(Core.SpeechModel model)
    {
        // A pick in Settings answers the one-time offer too: it must not pop up over the download (#61).
        _settings.SpeechModelOffered = true;
        if (!model.ExistsIn(Settings.ModelDir))
        {
            // One download at a time: a second pick only brings the running one forward.
            if (_speechModelDownload != null)
            {
                _speechModelDownload.Activate();
                return;
            }
            _settings.Save();
            var window = new DownloadWindow(model, Settings.ModelDir);
            _speechModelDownload = window;
            bool ok;
            try { ok = await window.RunAsync(); }
            finally { _speechModelDownload = null; }
            if (!ok || !model.ExistsIn(Settings.ModelDir)) return;
        }
        _settings.SpeechModel = model.Id;
        _settings.Save();
        ChosenSpeechModel = model.Id;
        _settingsWindow?.Localize();   // the row shows the new model even when the pick came from the offer
        // Never under a take: the model in memory goes only when nothing is recording or recognizing.
        while (_busy || _recorder.IsRecording) await Task.Delay(200);
        _model.Reset();
        _ = _model.GetAsync();
        _tray?.ShowBalloonTip(4000, L.T("Гига Писарь", "Giga Pisar"),
            L.T($"Диктовка теперь на {model.Title}", $"Dictation now runs on {model.Title}"), Forms.ToolTipIcon.None);
    }

    /// <summary>Once, to people who came with an update and still run v3. Fresh installs get v4 at once.</summary>
    private async Task OfferNewSpeechModelAsync()
    {
        if (_settings.SpeechModelOffered || _speechModelDownload != null
            || _settings.SpeechModel != null || SpeechModelInUse() != Core.SpeechModel.V3) return;
        _settings.SpeechModelOffered = true;
        _settings.Save();
        var offer = new OfferWindow(Core.SpeechModel.V4) { Topmost = true };
        offer.ShowDialog();
        if (offer.Accepted) await SelectSpeechModelAsync(Core.SpeechModel.V4);
    }

    private static Core.Recognizer LoadModel()
    {
        var clock = Stopwatch.StartNew();
        var model = Core.Recognizer.Open(Settings.ModelDir, ChosenSpeechModel);
        Log.Write($"model {model.Model.Id} loaded in {clock.Elapsed.TotalSeconds:F1} s, working set {Environment.WorkingSet >> 20} MB");
        return model;
    }

    /// <summary>Frees the speech model once Pisar has sat idle for the time chosen in Settings.</summary>
    private void FreeIdleModel()
    {
        int minutes = _settings.EffectiveFreeModelMinutes;
        var after = FreeModelOverride ?? (minutes > 0 ? TimeSpan.FromMinutes(minutes) : (TimeSpan?)null);
        if (after is { } idle && _model.FreeIfIdle(idle, inUse: _busy || _recorder.IsRecording))
            Log.Write($"model freed after {idle.TotalMinutes:0.#} idle min, working set {Environment.WorkingSet >> 20} MB");
    }

    /// <summary>
    /// Runs the Brain on a text with the pill showing progress. Returns the answer, or null and a human reason.
    /// An empty answer counts as a failure: the dictation must never silently vanish or wipe a selection.
    /// </summary>
    private async Task<(string? answer, string? failure)> RunBrainAsync(string body, string? command, bool selection, OverlayWindow? overlay)
    {
        try
        {
            if (!ConfirmBrainMemory())
                return (null, L.T("мало свободной памяти, запуск отменён", "not enough free memory, start cancelled"));
            var answer = await Brain.TransformAsync(_settings, body, command,
                status => { overlay?.ShowStatus(status); SetStatus(status); }, _lifetime.Token, selection);
            return answer.Trim().Length > 0 ? (answer, null) : (null, L.T("нейросеть вернула пустой ответ", "the model returned an empty answer"));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return (null, null); }
        catch (Exception ex)
        {
            Log.Write($"brain failed: {ex.GetType().Name}: {ex.Message}");
            return (null, ex is BrainException ? ex.Message
                : _settings.Brain == BrainSource.Server ? L.T("сервер не ответил", "the server did not answer")
                : L.T("нейронка не ответила", "the Brain did not answer"));
        }
        finally { SetStatus(null); }
    }

    /// <summary>
    /// Before a cold start of the local Brain: if the model will not fit into free memory,
    /// Windows starts paging and the start drags on for minutes. Better to ask first.
    /// </summary>
    private bool ConfirmBrainMemory()
    {
        if (_settings.Brain != BrainSource.Local || LocalBrain.Running) return true;
        var (_, free) = LocalBrain.Memory();
        ulong need = LocalBrain.MemoryNeeded;
        if (free == 0 || free >= need) return true;
        var answer = System.Windows.MessageBox.Show(
            L.T($"Свободно {LocalBrain.Gb(free)} ГБ памяти, а Мозгу нужно около {LocalBrain.Gb(need)} ГБ. Он всё равно запустится, но Windows начнёт выгружать другие программы на диск, и ждать можно несколько минут. Закройте тяжёлые программы и попробуйте снова, или запускайте так.",
                $"{LocalBrain.Gb(free)} GB of memory is free and the Brain needs about {LocalBrain.Gb(need)} GB. It will still start, but Windows will page other apps to disk and it may take minutes. Close heavy apps and try again, or go ahead anyway."),
            L.T("Памяти впритык", "Memory is tight"), System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning);
        return answer == System.Windows.MessageBoxResult.Yes;
    }

    /// <summary>Switches the Brain; for the local one, downloads engine and model first (asking before 2 GB).</summary>
    public async Task SelectBrainAsync(BrainSource source)
    {
        if (source == BrainSource.Server && !Brain.ServerConfigured(_settings))
        {
            // Nothing to ask here: the service, key and model are filled in right in Settings.
            if (_settings.Brain == BrainSource.Local) LocalBrain.Stop();
            _settings.Brain = BrainSource.Server;
            ApplySettings();
            ShowSettings();
            _settingsWindow?.ShowPage(SettingsWindow.Page.Brain);
            _settingsWindow?.Localize();
            return;
        }
        if (source == BrainSource.Local && !LocalBrain.Downloaded)
        {
            var (total, _) = LocalBrain.Memory();
            string ram = total > 0 && total < LocalBrain.RecommendedRamBytes
                ? L.T($"\n\nВ этом компьютере {LocalBrain.Gb(total)} ГБ памяти, а Мозгу комфортно от 8 ГБ. Работать будет, но медленно и тесно.",
                      $"\n\nThis computer has {LocalBrain.Gb(total)} GB of memory; the Brain is comfortable from 8 GB. It will work, but slowly and tightly.")
                : "";
            var ok = System.Windows.MessageBox.Show(
                L.T($"Мозг на компьютере: нейросеть {LocalBrain.ModelTitle} и движок llama.cpp, около 2 ГБ. Скачиваются один раз, потом всё работает без интернета.\n\nПока Мозг работает, он занимает около 2,5 ГБ памяти и сам выгружается через 15 минут без дела. Правка фразы на обычном ноутбуке занимает от нескольких секунд до десяти.{ram}\n\nСкачать?",
                    $"The Brain on this computer: the {LocalBrain.ModelTitle} model and the llama.cpp engine, about 2 GB. Downloaded once, then everything works offline.\n\nWhile working it takes about 2.5 GB of memory and unloads itself after 15 idle minutes. Editing a phrase takes a few seconds up to ten on an ordinary laptop.{ram}\n\nDownload?"),
                L.T("Мозг на компьютере", "Brain on this computer"), System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
            if (ok != System.Windows.MessageBoxResult.Yes) return;
            var window = new DownloadWindow(
                L.T("Скачиваю Мозг", "Downloading the Brain"),
                L.T($"Нейросеть {LocalBrain.ModelTitle} и движок llama.cpp, около 2 ГБ. Если связь оборвётся, скачивание продолжится с того же места.",
                    $"The {LocalBrain.ModelTitle} model and the llama.cpp engine, about 2 GB. If the connection drops, the download resumes where it stopped."),
                LocalBrain.DownloadAsync,
                L.T("2,5 ГБ", "2.5 GB"));
            if (!await window.RunAsync()) return;
        }
        if (source != BrainSource.Local) LocalBrain.Stop();
        _settings.Brain = source;
        ApplySettings();
        _settingsWindow?.Localize();
        if (source != BrainSource.Off)
            _tray?.ShowBalloonTip(6000, L.T("Мозг включён", "Brain is on"),
                L.T("Скажите в конце фразы: «Писарь, исправь», «Писарь, сократи» или «Писарь, переведи на английский».",
                    "End a phrase with \"Pisar, fix it\", \"Pisar, make it shorter\" or \"Pisar, translate into English\" (in Russian)."),
                Forms.ToolTipIcon.None);
    }

    /// <summary>Short feedback for the user: on the overlay when it is enabled, otherwise as a balloon.</summary>
    private void Hint(string text)
    {
        if (_settings.ShowOverlay)
        {
            _overlay ??= new OverlayWindow(_settings, _settings.Save);
            _overlay.ShowHint(text);
        }
        else
        {
            _tray?.ShowBalloonTip(4000, L.T("Гига Писарь", "Giga Pisar"), text, Forms.ToolTipIcon.None);
        }
    }

    /// <summary>True when the take has bursts (speech) rather than a flat floor (silence or hum).</summary>
    private static bool HasSpeechDynamics(float[] samples)
    {
        const int window = Recorder.SampleRate / 10;   // 100 ms
        const double minLoudToQuietRatio = 2;          // permissive on purpose: a wrong "silence" verdict hides real speech
        int n = samples.Length / window;
        if (n < 3) return true;   // too short to judge; let the model decide
        var rms = new double[n];
        for (int w = 0; w < n; w++)
        {
            double sum = 0;
            for (int i = w * window; i < (w + 1) * window; i++) sum += samples[i] * samples[i];
            rms[w] = Math.Sqrt(sum / window);
        }
        Array.Sort(rms);
        double quiet = rms[n / 4] + 1e-7;          // lower quartile: the floor
        double loud = rms[n - 1 - n / 20];         // near the top, ignoring one-off clicks
        return loud / quiet > minLoudToQuietRatio;
    }

    // ── tray ─────────────────────────────────────────────────────

    private Forms.ContextMenuStrip BuildMenu()
    {
        var menu = new Forms.ContextMenuStrip();
        var title = new Forms.ToolStripMenuItem(L.T($"Гига Писарь {Version}", $"Giga Pisar {Version}")) { Enabled = false };
        var hint = new Forms.ToolStripMenuItem("") { Enabled = false };
        menu.Items.Add(title);
        menu.Items.Add(hint);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L.T("Настройки…", "Settings…"), null, (_, _) => ShowSettings());
        var copyLast = new Forms.ToolStripMenuItem(L.T("Скопировать последнюю диктовку", "Copy last dictation"));
        copyLast.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(_lastText)) return;
            try { System.Windows.Clipboard.SetText(_lastText); }
            catch (Exception ex) { Log.Write($"copy last: {ex.Message}"); }
        };
        menu.Items.Add(copyLast);
        // Always visible, so it is clear whether text leaves the computer.
        var brain = new Forms.ToolStripMenuItem("");
        var brainOff = new Forms.ToolStripMenuItem(L.T("Выключен", "Off"));
        var brainLocal = new Forms.ToolStripMenuItem("");
        var brainServer = new Forms.ToolStripMenuItem("");
        brainOff.Click += (_, _) => _ = SelectBrainAsync(BrainSource.Off);
        brainLocal.Click += (_, _) => _ = SelectBrainAsync(BrainSource.Local);
        brainServer.Click += (_, _) => _ = SelectBrainAsync(BrainSource.Server);
        brain.DropDownItems.Add(brainOff);
        if (LocalBrain.Offered || _settings.Brain == BrainSource.Local) brain.DropDownItems.Add(brainLocal);
        brain.DropDownItems.Add(brainServer);
        menu.Items.Add(brain);
        var editSel = new Forms.ToolStripMenuItem(L.T("Правка выделенного голосом", "Edit selection by voice")) { CheckOnClick = true };
        editSel.Click += (_, _) => { _settings.BrainOnSelection = editSel.Checked; ApplySettings(); _settingsWindow?.Localize(); };
        menu.Items.Add(editSel);
        var autostart = new Forms.ToolStripMenuItem(L.T("Запускать при входе в Windows", "Start when I sign in")) { CheckOnClick = true, Visible = Autostart.Supported };
        autostart.Click += (_, _) => Autostart.Set(autostart.Checked);
        menu.Items.Add(autostart);

        var language = new Forms.ToolStripMenuItem(L.T("Язык", "Language"));
        foreach (var (choice, name) in new[] { (UiLanguage.Auto, L.T("Как в системе", "Same as system")), (UiLanguage.Russian, "Русский"), (UiLanguage.English, "English") })
        {
            var item = new Forms.ToolStripMenuItem(name) { Checked = _settings.Language == choice };
            item.Click += (_, _) => { _settings.Language = choice; ApplySettings(); };
            language.DropDownItems.Add(item);
        }
        menu.Items.Add(language);

        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L.T("Проверить обновления", "Check for updates"), null, (_, _) => _ = CheckForUpdatesAsync(silent: false));
        menu.Items.Add(L.T("Сайт проекта", "Project website"), null, (_, _) => Open(SiteUrl));
        menu.Items.Add(L.T("Исходный код", "Source code"), null, (_, _) => Open(RepoUrl));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L.T("Выход", "Quit"), null, (_, _) => Quit());
        menu.Opening += (_, _) =>
        {
            autostart.Checked = Autostart.IsEnabled();
            copyLast.Enabled = !string.IsNullOrEmpty(_lastText);
            string host = SpeechCleanup.HostOf(_settings.CleanupEndpointUrl);
            brain.Text = _settings.Brain switch
            {
                BrainSource.Local => L.T("Мозг: на компьютере", "Brain: on this computer"),
                BrainSource.Server => L.T($"Мозг: в облаке ({host})", $"Brain: in the cloud ({host})"),
                _ => L.T("Мозг: выключен", "Brain: off"),
            };
            editSel.Checked = _settings.BrainOnSelection;
            editSel.Enabled = BrainUsable;
            brainOff.Checked = _settings.Brain == BrainSource.Off;
            brainLocal.Checked = _settings.Brain == BrainSource.Local;
            brainServer.Checked = _settings.Brain == BrainSource.Server;
            brainLocal.Text = LocalBrain.Downloaded
                ? L.T($"На компьютере ({LocalBrain.ModelTitle})", $"On this computer ({LocalBrain.ModelTitle})")
                : L.T("На компьютере (скачать 2 ГБ)…", "On this computer (download 2 GB)…");
            brainServer.Text = Brain.ServerConfigured(_settings)
                ? L.T($"В облаке ({host})", $"In the cloud ({host})")
                : L.T("В облаке…", "In the cloud…");
            hint.Text = !_modelReady ? L.T("Модель ещё не загружена", "Model not loaded yet")
                : L.T($"Зажмите {Settings.HotkeyTitle(_settings.HotkeyVk)} и говорите", $"Hold {Settings.HotkeyTitle(_settings.HotkeyVk)} and speak");
        };
        return menu;
    }

    private void SetStatus(string? status)
    {
        if (_tray == null) return;
        _tray.Text = status == null ? L.T("Гига Писарь", "Giga Pisar") : L.T($"Гига Писарь: {status}", $"Giga Pisar: {status}");
    }

    public void ShowSettings()
    {
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow(_settings, ApplySettings, () => { _overlay?.Unpin(); _settings.OverlayX = null; _settings.OverlayY = null; _settings.Save(); }, SelectBrainAsync,
                SpeechModelInUse, SelectSpeechModelAsync, ChangeModelsDirAsync);
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        }
        _settingsWindow.Show();
        if (_settingsWindow.WindowState == WindowState.Minimized) _settingsWindow.WindowState = WindowState.Normal;
        // Windows may refuse the foreground to a tray app; a topmost blink still brings the window above the rest.
        _settingsWindow.Topmost = true;
        _settingsWindow.Activate();
        _settingsWindow.Topmost = false;
    }

    /// <summary>
    /// Settings → Dictation → Models folder (#14): picks another folder for the speech model and
    /// the local Brain, moves what is already downloaded there and restarts the app.
    /// </summary>
    private async Task ChangeModelsDirAsync(bool reset)
    {
        string oldRoot = Settings.ModelsRoot;
        string? picked = null;
        if (!reset)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = L.T("Папка для моделей", "Models folder"),
                InitialDirectory = Directory.Exists(oldRoot) ? oldRoot : Settings.LocalDataDir,
                Multiselect = false,
            };
            if (dialog.ShowDialog() != true) return;
            picked = Path.GetFullPath(dialog.FolderName);
        }
        string newRoot = picked ?? Path.GetFullPath(Settings.DefaultModelsRoot);
        if (string.Equals(Path.GetFullPath(oldRoot), newRoot, StringComparison.OrdinalIgnoreCase)) return;
        string? stored = reset || string.Equals(newRoot, Path.GetFullPath(Settings.DefaultModelsRoot), StringComparison.OrdinalIgnoreCase)
            ? null : newRoot;
        var answer = MessageBox.Show(
            L.T($"Перенести уже скачанные модели в папку:\n{newRoot}\n\nПисарь перезапустится. Если в выбранной папке уже есть model или brain, они останутся как есть.",
                $"Move already downloaded models to:\n{newRoot}\n\nGiga Pisar will restart. If the chosen folder already has model or brain, they will be kept as is."),
            L.T("Папка для моделей", "Models folder"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        try
        {
            System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
            await Task.Run(() => ModelStorage.MoveModels(oldRoot, newRoot));
            _settings.ModelsDir = stored;
            Settings.UseModelsDir(stored);
            _settings.Save();
            Log.Write($"models folder: {oldRoot} -> {newRoot}");
        }
        catch (Exception ex)
        {
            Log.Write($"models folder move failed: {ex.Message}");
            MessageBox.Show(L.T($"Не получилось перенести модели: {ex.Message}\n\nПапка не изменена.",
                                $"Could not move the models: {ex.Message}\n\nThe folder is unchanged."),
                L.T("Папка для моделей", "Models folder"), MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally
        {
            System.Windows.Input.Mouse.OverrideCursor = null;
        }
        Restart();
    }

    /// <summary>Closes this instance and starts the executable again with fresh paths (a mutex is held until exit).</summary>
    private void Restart()
    {
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        try { _instanceMutex?.Dispose(); } catch { }
        _instanceMutex = null;
        Quit();
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe)) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Write($"restart failed: {ex.Message}"); }
    }

    private void ApplySettings()
    {
        _settings.Save();
        _wordDictionary = WordDictionary.Compile(_settings.DictionaryRules);
        if (_hook != null) _hook.HotkeyVk = _settings.HotkeyVk;
        if (!_settings.ShowOverlay) _overlay?.HideNow();

        bool wasRussian = L.Russian;
        L.Apply(_settings.Language);
        if (wasRussian != L.Russian)
        {
            // Language changed: rebuild everything that carries text.
            if (_tray != null) { _tray.ContextMenuStrip?.Dispose(); _tray.ContextMenuStrip = BuildMenu(); }
            SetStatus(null);
            _settingsWindow?.Localize();
        }
    }

    private static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private void Quit()
    {
        _lifetime.Cancel();
        LocalBrain.Stop();
        _hook?.Dispose();
        _recorder.Dispose();
        _overlay?.Close();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        _idleTimer.Stop();
        _model.Dispose();
        _iconBusy?.Dispose();
        if (_busyIconHandle != IntPtr.Zero) Native.DestroyIcon(_busyIconHandle);
        _iconIdle?.Dispose();
        Shutdown();
    }

    // ── icons ────────────────────────────────────────────────────

    private static System.Drawing.Icon LoadIcon()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(path)) return new System.Drawing.Icon(path, 32, 32);
        return System.Drawing.SystemIcons.Application;
    }

    /// <summary>Same icon with a red dot: "listening". The HICON must be destroyed by the caller.</summary>
    private static System.Drawing.Icon MakeBusyIcon(System.Drawing.Icon idle, out IntPtr handle)
    {
        using var bmp = idle.ToBitmap();
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int d = bmp.Width * 7 / 16;
        using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 226, 61, 61));
        using var pen = new System.Drawing.Pen(System.Drawing.Color.White, Math.Max(1, bmp.Width / 16));
        g.FillEllipse(brush, bmp.Width - d, bmp.Height - d, d - 1, d - 1);
        g.DrawEllipse(pen, bmp.Width - d, bmp.Height - d, d - 1, d - 1);
        handle = bmp.GetHicon();
        return System.Drawing.Icon.FromHandle(handle);
    }
}
