// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Security.Principal;
using System.Windows;
using MessageBox = System.Windows.MessageBox;
using WindowsCM.Core.Actions;
using WindowsCM.Core.Capture;
using WindowsCM.Core.Capture.Win32;
using WindowsCM.Core.Classification;
using WindowsCM.Core.Diagnostics;
using WindowsCM.Core.Feedback;
using WindowsCM.Core.History;
using WindowsCM.Core.Hotkeys;
using WindowsCM.Core.Hotkeys.Win32;
using WindowsCM.Core.Lifecycle;
using WindowsCM.Core.Lifecycle.Win32;
using WindowsCM.Core.Paste;
using WindowsCM.Core.Paste.Win32;
using WindowsCM.Core.Popup;
using WindowsCM.Core.Previews;
using WindowsCM.App.Localization;
using WindowsCM.Core.Localization;
using WindowsCM.Core.Settings;
using WindowsCM.Core.Transfer;
using WindowsCM.Core.Tray;

namespace WindowsCM.App;

// Composition root: builds every Core service with its production Win32
// adapter and owns the shutdown order. No domain logic lives here — only
// wiring (hotkey HWND, UI-thread marshaling, option bridges, file paths).
public partial class App : System.Windows.Application
{
    private readonly List<IDisposable> _disposables = [];
    private AppSettings _settings = AppSettings.Default();
    private string _settingsPath = AppFolders.SettingsPath();
    private ResourceDictionary? _localizationDict;
    private ResourceDictionary? _themeDict;
    private LockedHistoryStore? _store;
    private CaptureService? _capture;
    private CaptureOptions? _captureOptions;
    private PasteOptions? _pasteOptions;
    private PopupViewModel? _popupModel;
    private PopupWindow? _popup;
    private CompactPopupWindow? _compactPopup;
    private TrayManager? _tray;
    private HotkeyWindow? _hotkeyWindow;
    private HotkeyService? _hotkeys;
    private SettingsHotkeySettings? _hotkeySettings;
    private PasteOrchestrator? _orchestrator;
    private ActionExecutor? _executor;
    private ActionConfig _actions = BuiltinActions.Default();
    private string _actionsPath = ActionsPaths.Default();
    private IntPtr _pasteTarget;
    private long _lastFeedbackId = -1;
    private DateTime _lastFeedbackAt;
    private SettingsWindow? _settingsWindow;
    private WelcomeWindow? _welcomeWindow;
    private Win32WindowsThemeDetector? _themeDetector;
    private IncognitoSessionCoordinator? _coordinator;
    private LinkPreviewService? _linkPreviewService;
    private MiniTransferHttpServer? _transferServer;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _inFlightLinkFetches = new();
    private readonly ErrorLog _errorLog = new(ErrorLog.DefaultPath());
    // Same format and contract (never clipboard content), separate file.
    private readonly ErrorLog _timingLog = new(ErrorLog.TimingsPath());
    private readonly UnhandledErrorPolicy _errorPolicy = new();
    private System.Windows.Threading.DispatcherTimer? _viewRefreshTimer;
    private System.Windows.Threading.DispatcherTimer? _liveSettingsTimer;
    private System.Windows.Threading.DispatcherTimer? _hiddenSyncTimer;
    private Win32ForegroundTracker? _foregroundTracker;
    private ColorScheme _lastSystemScheme = ColorScheme.Dark;
    private ColorScheme _effectiveScheme = ColorScheme.Dark;
    private bool _servicesReady;
    private LinkImageCache? _linkImages;
    private HistoryOpenOutcome _historyOutcome;
    private static readonly UiActivity Activity = UiActivity.Shared;
    // Opens slower than this are logged (the first one always is).
    private const double SlowOpenMs = 250;

    internal AppSettings Settings => _settings;
    // What the popups act on (pin, edit, delete, paste): the history they
    // show — the normal one when the user switched to it during incognito.
    internal IHistoryStore Store => ViewedStore;

    private IHistoryStore ViewedStore =>
        _coordinator is { IsIncognito: true } coordinator && _popupModel is { IsViewingIncognito: false }
            ? coordinator.PersistentStore
            : _coordinator ?? (IHistoryStore?)_store ?? throw new InvalidOperationException("Services not built.");
    internal ActionExecutor Executor => _executor ?? throw new InvalidOperationException("Services not built.");
    internal ActionConfig Actions => _actions;
    internal bool IsIncognito => _coordinator?.IsIncognito ?? false;
    internal MiniTransferHttpServer? TransferServer => EnsureTransferServer();

    internal void SetIncognito(bool on)
    {
        if (_coordinator is null || _popupModel is null)
        {
            return;
        }
        _coordinator.SetIncognito(on);
        _popupModel.SetIncognito(on);
        RefreshOpenPopups();
        _tray?.UpdateIncognitoState(on);
    }

    // The two popups share one PopupViewModel but may order it differently
    // (recent first or last, per popup). Refreshing both re-queried the
    // model in the compact popup's order while the large popup kept showing
    // its own, so clicking card i there pasted a different item. Only an
    // open popup is refreshed, in its own order; a hidden one reloads when
    // it is shown.
    internal void RefreshOpenPopups()
    {
        if (_popupModel is null)
        {
            return;
        }
        using var stage = Activity.Enter("view-refresh");
        if (_popup?.IsVisible == true)
        {
            _popupModel.Refresh();
            _popup.RefreshView();
        }
        else if (_compactPopup?.IsVisible == true)
        {
            _popupModel.Refresh();
            _compactPopup.RefreshView();
        }
    }

    private void OnStartup(object sender, StartupEventArgs e)
    {
        // Runtime start, single-file setup and WPF init, before any app code.
        var beforeStartupMs = ProcessAge().TotalMilliseconds;
        var startup = new PhaseTimeline();
        using var stage = Activity.Enter("startup");
        InstallCrashHandlers();
        // Before anything slow: a startup that hangs (a cold disk after a
        // reboot, a locked database) is logged with the step it hung in.
        TrackDispatcherWork();
        StartUiWatchdog();
        using (startup.Measure("settings", Activity))
        {
            AppFolders.EnsureCreated();
            _settingsPath = AppFolders.SettingsPath();
            _settings = SettingsStore.Load(_settingsPath);
            _actionsPath = ActionsPaths.Resolve(null);
            _actions = ActionsStore.Load(_actionsPath);
        }

        using (startup.Measure("language", Activity))
        {
            LocalizationManager.CurrentLanguage = _settings.Language;
            UpdateLanguage(_settings.Language);
        }

        var cli = CliOptions.Parse(e.Args);
        if (cli.ShowHelp)
        {
            MessageBox.Show(
                LocalizationManager.Strings.CliHelpText,
                "WindowsCM", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        var sid = WindowsIdentity.GetCurrent().User?.Value;
        if (string.IsNullOrWhiteSpace(sid))
        {
            MessageBox.Show(LocalizationManager.Strings.ErrorSidDetermination,
                "WindowsCM", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        SingleInstanceOutcome outcome;
        string pipeName;
        using (startup.Measure("single-instance", Activity))
        {
            var mutex = new MutexSingleInstanceLock(InstanceNames.BuildMutexName(sid));
            _disposables.Add(mutex);
            pipeName = InstanceNames.BuildPipeName(sid);
            outcome = SingleInstanceCoordinator.Decide(
                mutex, new NamedPipeForwarder(), cli, pipeName);
        }
        if (outcome != SingleInstanceOutcome.IsPrimary)
        {
            if (outcome == SingleInstanceOutcome.ForwardFailed)
            {
                MessageBox.Show(LocalizationManager.Strings.ErrorForwardFailed,
                    "WindowsCM", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }
            Shutdown(0);
            return;
        }

        BuildServices(pipeName, startup);
        _servicesReady = true;
        using (startup.Measure("updater", Activity))
        {
            var updater = new AutoUpdater(this);
            _disposables.Add(updater);
            updater.Start();
        }
        // Also on a --hidden (autostart) first start: a tray-only app is
        // otherwise invisible to someone who never opened it themselves.
        ShowWelcomeOnFirstRun();
        if (!cli.StartHidden)
        {
            // Normal start stays tray-only; the popup opens via hotkey/tray.
        }
        // Phase names and durations only (ErrorLog contract: never clipboard
        // content).
        _timingLog.Note("startup", string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "{0} start; before app code {1:0} ms; {2}; {3}",
            cli.StartHidden ? "hidden" : "normal", beforeStartupMs, startup.Format(), DescribeAges()));
        ScheduleIdleStartupWork();
    }

    private static readonly DateTime ProcessStartedUtc = ReadProcessStart();

    private static DateTime ReadProcessStart()
    {
        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return DateTime.UtcNow;
        }
    }

    private static TimeSpan ProcessAge() => DateTime.UtcNow - ProcessStartedUtc;

    // How long after process start (and after boot) something happened: the
    // slow first open after a reboot is a question of when.
    private static string DescribeAges() => string.Format(System.Globalization.CultureInfo.InvariantCulture,
        "process age {0:0.0} s, system uptime {1:0} s", ProcessAge().TotalSeconds, Environment.TickCount64 / 1000.0);

    // The dispatcher operation the UI thread is running, for the watchdog:
    // a hang outside the named stages (a layout pass, a render, a timer)
    // still says what it was in.
    private void TrackDispatcherWork()
    {
        var method = typeof(System.Windows.Threading.DispatcherOperation).GetField("_method",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Activity.DescribeWork = work =>
        {
            if (work is not System.Windows.Threading.DispatcherOperation operation)
            {
                return "dispatcher operation";
            }
            var name = method?.GetValue(operation) is Delegate callback
                ? $"{callback.Method.DeclaringType?.Name}.{callback.Method.Name}"
                : "operation";
            return $"dispatcher {operation.Priority} {name}";
        };
        var hooks = Dispatcher.Hooks;
        hooks.OperationStarted += (_, args) => Activity.EnterWork(args.Operation);
        hooks.OperationCompleted += (_, args) => Activity.ExitWork(args.Operation);
        hooks.OperationAborted += (_, args) => Activity.ExitWork(args.Operation);
    }

    // A frozen UI leaves a trace in the log (start, duration, the stages it
    // was in, resources) even when the user ends up killing the app. Two
    // seconds: the 55 s hang seen after a logon was the only one logged, and
    // shorter stalls (a slow first open) left nothing to go on.
    private void StartUiWatchdog()
    {
        var dispatcher = Dispatcher;
        var watchdog = new UiHangWatchdog(
            work => dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send, work),
            detail => _errorLog.Note("ui-hang", detail),
            threshold: TimeSpan.FromSeconds(2),
            describeProcess: DescribeProcessResources,
            describeActivity: Activity.Describe);
        _disposables.Add(watchdog);
        watchdog.Start();
    }

    // Startup work that does not have to happen before the tray icon and
    // the hotkey exist: warm caches + pre-decode visible assets immediately on
    // a worker thread, warm up BOTH popups on idle UI frames, and defer heavy
    // %TEMP%/orphan disk sweeps until after boot I/O has settled.
    private void ScheduleIdleStartupWork()
    {
        var startedUtc = DateTime.UtcNow;
        _ = Task.Run(() => PrewarmHistoryAssets());
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            RunStartupHousekeeping(startedUtc);
        });

        // Keep both popups responsive after long idle / system sleep:
        // PowerModes.Resume fires when Windows wakes from Sleep or Hibernate.
        Microsoft.Win32.PowerModeChangedEventHandler powerHandler = (_, args) =>
        {
            if (args.Mode == Microsoft.Win32.PowerModes.Resume)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    PrewarmHistoryAssets();
                });
            }
        };
        Microsoft.Win32.SystemEvents.PowerModeChanged += powerHandler;
        _disposables.Add(new DisposableAction(() => Microsoft.Win32.SystemEvents.PowerModeChanged -= powerHandler));

        var warmUp = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        warmUp.Tick += async (_, _) =>
        {
            warmUp.Stop();
            try
            {
                if (_compactPopup is not null)
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    await _compactPopup.WarmUpAsync().ConfigureAwait(true);
                    _timingLog.Note("warm-up", string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "compact popup {0:0} ms; {1}", watch.Elapsed.TotalMilliseconds, DescribeAges()));
                }

                // Yield between the two popups so any user input or hotkey
                // runs with zero contention.
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

                var largeWatch = System.Diagnostics.Stopwatch.StartNew();
                var large = EnsureLargePopup();
                await large.WarmUpAsync().ConfigureAwait(true);
                _timingLog.Note("warm-up", string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "large popup {0:0} ms; {1}", largeWatch.Elapsed.TotalMilliseconds, DescribeAges()));
            }
            catch (Exception ex)
            {
                LogError("warm-up", ex);
            }
        };
        warmUp.Start();
    }

    // Populates the SQLite in-memory snapshot cache and pre-decodes visible
    // card assets (image thumbnails, link banners, disk favicons, color emojis,
    // and file facts/icons) off the UI thread so the first open is instant.
    private void PrewarmHistoryAssets()
    {
        if (_store is null)
        {
            return;
        }
        try
        {
            var all = _store.Search("");
            var imagePaths = new List<string>();
            var linkBannerPaths = new List<string>();
            var linkUrls = new List<string>();
            var emojiTexts = new List<string>();
            var filePaths = new List<string>();

            var limit = Math.Min(all.Count, 48);
            for (var i = 0; i < limit; i++)
            {
                var item = all[i];
                switch (item.Kind)
                {
                    case ItemKind.Image when imagePaths.Count < 24:
                        if (ItemDisplayFormatter.TryGetLocalImagePath(item) is { } imgPath)
                        {
                            imagePaths.Add(imgPath);
                        }
                        break;
                    case ItemKind.Link when linkUrls.Count < 24:
                        linkUrls.Add(item.Content);
                        if (LinkPreviewImages.LocalPath(item) is { } bannerPath)
                        {
                            linkBannerPaths.Add(bannerPath);
                        }
                        break;
                    case ItemKind.Character when emojiTexts.Count < 12:
                        emojiTexts.Add(item.Content);
                        break;
                    case ItemKind.File or ItemKind.Files when filePaths.Count < 16:
                        var first = TextPreview.FirstNonEmptySegment(item.Content);
                        if (!string.IsNullOrWhiteSpace(first))
                        {
                            filePaths.Add(first);
                        }
                        break;
                }
            }

            ImageThumbnailCache.Prewarm(imagePaths);
            foreach (var banner in linkBannerPaths)
            {
                _ = ImageThumbnailCache.GetOrQueue(banner, banner: true);
            }
            FaviconService.PrewarmFromDisk(linkUrls);
            EmojiService.Prewarm(emojiTexts);
            CardFileFacts.Prewarm(filePaths);
        }
        catch (Exception ex)
        {
            LogError("asset-prewarm", ex);
        }
    }

    // Rotation and orphan sweeps (spec Janitor/history limits). Runs after
    // startup and popup warm-up have settled so scanning %TEMP% (which can
    // take seconds right after boot) never delays the first popup open.
    private void RunStartupHousekeeping(DateTime startedUtc)
    {
        if (_store is null || _capture is null)
        {
            return;
        }
        var timeline = new PhaseTimeline();
        var evicted = 0;
        try
        {
            using (timeline.Measure("evict"))
            {
                evicted = _store.Evict(_settings.History.MaxItems, _settings.History.MaxAgeMinutes,
                    DateTime.UtcNow, _settings.Behavior.ProtectPinned, _settings.Behavior.ProtectTagged);
            }
            // Under the capture gate: never between a capture's file and row.
            using (timeline.Measure("image-sweep"))
            {
                _capture.SweepOrphanImages();
            }
            using (timeline.Measure("incognito-sweep"))
            {
                EphemeralImageAssetStore.SweepStaleSessions(TimeSpan.FromDays(1));
            }
        }
        catch (Exception ex)
        {
            LogError("startup-housekeeping", ex);
        }
        try
        {
            // Nothing else removes preview images of links that left the
            // history: the folder only grew. Only against the real history,
            // and only files older than this start (captures go on meanwhile).
            if (_historyOutcome == HistoryOpenOutcome.Opened && _linkImages is not null)
            {
                using (timeline.Measure("link-image-sweep"))
                {
                    _linkImages.SweepOrphans(_store.Search("", kind: ItemKind.Link).Select(i => i.Content), startedUtc);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            LogError("link-image-sweep", ex);
        }
        _timingLog.Note("housekeeping", $"{timeline.Format()} (worker thread); evicted {evicted}");
        if (evicted > 0)
        {
            RequestViewRefresh();
        }
    }

    // The large window, built during idle warm-up (or on first use if opened
    // before warm-up runs). Shares the frozen theme dictionary to avoid
    // rebuilding 90 brushes twice.
    internal PopupWindow EnsureLargePopup()
    {
        if (_popup is not null)
        {
            return _popup;
        }
        using var stage = Activity.Enter("large.create");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _popup = new PopupWindow(
            _popupModel ?? throw new InvalidOperationException("Services not built."),
            this,
            _effectiveScheme,
            _themeDict);
        _timingLog.Note("popup-create", string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "large popup built in {0:0} ms; {1}", watch.Elapsed.TotalMilliseconds, DescribeAges()));
        return _popup;
    }

    private sealed class DisposableAction(Action dispose) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                dispose();
            }
        }
    }

    // One log line per first open of each popup, and per slow open after:
    // the step times of ShowAtCursor, then when the first frame was drawn.
    internal void ReportPopupOpen(string popup, int openNumber, PhaseTimeline timeline, bool warmedUp)
    {
        var shown = timeline.Format();
        if (openNumber > 1 && timeline.TotalMilliseconds < SlowOpenMs)
        {
            return;
        }
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            _timingLog.Note("popup-open", string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0} open #{1}: {2} in ShowAtCursor; drawn at {3:0} ms; warmed up {4}; {5}",
                popup, openNumber, shown, timeline.TotalMilliseconds, warmedUp ? "yes" : "no", DescribeAges())));
    }

    // Safety net: before this any exception in a UI handler closed the app
    // without a trace. Errors are logged (never clipboard content); isolated
    // UI errors are survived, a burst (a per-frame failure) is not. A
    // failure while services are still being built is never swallowed: a
    // half-built app would keep running without a tray icon, holding the
    // single-instance mutex.
    private void InstallCrashHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogError("ui", args.Exception);
            args.Handled = _servicesReady && _errorPolicy.ShouldContinue(DateTime.UtcNow);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogError(args.IsTerminating ? "fatal" : "background",
                args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString()));
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogError("task", args.Exception);
            args.SetObserved();
        };
        // The tray icon is WinForms: an exception in its click or menu
        // handlers never reaches DispatcherUnhandledException. WinForms
        // showed its own "unhandled exception" dialog instead, whose Quit
        // ended the process without cleanup and without a log line.
        try
        {
            System.Windows.Forms.Application.SetUnhandledExceptionMode(
                System.Windows.Forms.UnhandledExceptionMode.CatchException);
        }
        catch (InvalidOperationException)
        {
            // A WinForms window already exists on this thread: the handler
            // below still receives the exceptions.
        }
        System.Windows.Forms.Application.ThreadException += (_, args) =>
        {
            LogError("tray", args.Exception);
            if (!_errorPolicy.ShouldContinue(DateTime.UtcNow))
            {
                Shutdown(1);
            }
        };
    }

    internal void LogError(string context, Exception exception) => _errorLog.Write(context, exception);

    private void BuildServices(string pipeName, PhaseTimeline startup)
    {
        var dispatcher = Dispatcher;
        var clock = new SystemClock();
        // Coalesces background refresh requests (link previews finishing,
        // one per link) into a single model + view refresh.
        _viewRefreshTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(150),
        };
        _viewRefreshTimer.Tick += (_, _) =>
        {
            _viewRefreshTimer.Stop();
            RefreshOpenPopups();
        };
        // Silently syncs hidden warmed popups during idle after new copies so
        // reopening hours later already has the latest cards realized in RAM.
        _hiddenSyncTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(1500),
        };
        _hiddenSyncTimer.Tick += (_, _) =>
        {
            _hiddenSyncTimer.Stop();
            SyncHiddenPopups();
        };

        // Never throws: a damaged or unreachable database used to end every
        // launch here, before the tray icon existed.
        HistoryOpenResult history;
        using (startup.Measure("history-open", Activity))
        {
            history = HistoryStoreOpener.Open(
                _settings.History.ResolveDatabasePath(), DatabasePaths.Default(), clock.UtcNow);
        }
        _historyOutcome = history.Outcome;
        if (history.Error is not null)
        {
            LogError("history-open", history.Error);
        }
        _store = new LockedHistoryStore(history.Store);
        _disposables.Add(_store);

        var persistentImages = new FileImageAssetStore(AppFolders.ImagesDir());
        _coordinator = new IncognitoSessionCoordinator(_store, persistentImages);
        _disposables.Add(_coordinator);

        var captureOptions = _settings.ToCaptureOptions();
        // The images folder is shared by every history: only the user's own,
        // opened normally, may decide which images are orphans.
        captureOptions.SweepOrphanImages = history.Outcome == HistoryOpenOutcome.Opened;
        _captureOptions = captureOptions;
        _capture = new CaptureService(
            _coordinator, _coordinator, captureOptions, clock);
        // Rotation and orphan sweeps run after startup, on a worker thread
        // (RunStartupHousekeeping).

        var capturePhase = startup.Measure("capture", Activity);
        var listener = new MessageOnlyClipboardListener();
        _disposables.Add(listener);
        listener.HandlerFailed += (_, ex) => LogError("clipboard-listener", ex);
        var monitor = new ClipboardMonitor(listener, new Win32ClipboardReader(),
            _capture, new Win32SequenceProvider(), new Win32ForegroundProcess(), clock);
        _disposables.Add(monitor);
        monitor.CaptureFailed += (_, ex) => LogError("capture", ex);
        listener.ClipboardChanged += OnClipboardChangedFeedback;

        var foreground = new Win32ForegroundWindow();
        // Must be built on this (UI) thread: the foreground hook calls back
        // through its message loop.
        _foregroundTracker = new Win32ForegroundTracker();
        _disposables.Add(_foregroundTracker);
        var pasteOptions = _settings.ToPasteOptions();
        _pasteOptions = pasteOptions;
        _orchestrator = new PasteOrchestrator(new ViewedHistoryStore(() => ViewedStore), _capture,
            new FileImageReader(AppFolders.ImagesDir()), new Win32ClipboardWriter(),
            foreground, new Win32ElevationProbe(), new Win32PasteInjector(),
            new SystemPasteDelay(), pasteOptions, clock);
        _pasteTarget = CapturePasteTarget();

        _executor = new ActionExecutor(new ProcessRunner(), new ShellLauncher());

        _linkImages = new LinkImageCache(Path.Combine(AppFolders.CacheDir(), "link-images"));
        _linkPreviewService = new LinkPreviewService(new LinkPreviewHttpClient(),
            _linkImages, _settings.ToLinkPreviewOptions());

        // Started on first use (EnsureTransferServer): listening on the
        // network from every startup put a firewall prompt in front of every
        // user and kept a port open for a feature most never touch.
        _transferServer = new MiniTransferHttpServer();
        _transferServer.PayloadReceived += OnTransferPayloadReceived;
        _disposables.Add(_transferServer);

        capturePhase.Dispose();

        using (startup.Measure("compact-popup", Activity))
        {
            _popupModel = new PopupViewModel(_coordinator);
            // The large window is built on first use (EnsureLargePopup).
            _compactPopup = new CompactPopupWindow(_popupModel, this);
        }
        var hotkeyPhase = startup.Measure("hotkeys", Activity);
        _hotkeyWindow = new HotkeyWindow(OnHotkey);
        var hwnd = _hotkeyWindow.EnsureHandle();
        // Before the first parse: gestures may use layout keys (Ç, Cyrillic, ...).
        KeyCodes.Layout = new Win32KeyboardLayout();
        _hotkeySettings = new SettingsHotkeySettings(_settings, _settingsPath);
        _hotkeys = new HotkeyService(new Win32HotkeyRegistrar(), _hotkeySettings);
        var registration = _hotkeys.RegisterAll(hwnd);
        var conflictGuidance = string.Join("\n",
            new[] { registration.Open.Diagnostics, registration.Incognito.Diagnostics }
                .Where(d => !string.IsNullOrWhiteSpace(d)));

        hotkeyPhase.Dispose();
        var trayPhase = startup.Measure("tray", Activity);
        var incognito = new ShellIncognito(this);
        var shell = new ShellPopup(() => _popup, EnsureLargePopup, dispatcher, incognito);
        // Ticket 22: tray and pipe shows capture the paste target too —
        // otherwise the orchestrator pastes with the stale hotkey-time
        // handle and misreports focus loss.
        var popup = new TargetCapturingPopup(
            shell,
            captureTarget: CapturePasteTarget,
            onCaptured: hw => _pasteTarget = hw);
        var clearHistory = new ShellHistory(_coordinator, RefreshOpenPopups);
        var settings = new ShellSettingsOpener(dispatcher, () => OpenSettings());
        var exiter = new ShellExiter(() => Shutdown(0));
        var controller = new TrayController(popup, incognito, clearHistory, settings, exiter);

        _tray = new TrayManager(controller, incognito, dispatcher, () => ShowCompactPopup(),
            isAutoPaste: () => _settings.Behavior.AutoPaste,
            setAutoPaste: SetAutoPaste);
        _disposables.Add(_tray);
        if (!string.IsNullOrWhiteSpace(conflictGuidance))
        {
            _tray.ShowBalloon(LocalizationManager.Strings.TrayShortcutConflictTitle, conflictGuidance);
        }
        var historyNotice = history.Outcome switch
        {
            HistoryOpenOutcome.RecoveredDamaged =>
                LocalizationManager.Strings.HistoryDatabaseRecoveredBalloon(history.Detail ?? ""),
            HistoryOpenOutcome.FellBackToDefault =>
                LocalizationManager.Strings.HistoryDatabaseFallbackBalloon(history.Detail ?? ""),
            HistoryOpenOutcome.MemoryOnly => LocalizationManager.Strings.HistoryDatabaseMemoryOnlyBalloon,
            _ => null,
        };
        if (historyNotice is not null)
        {
            _tray.ShowBalloon("WindowsCM", historyNotice);
        }

        trayPhase.Dispose();
        using (startup.Measure("ipc", Activity))
        {
            var dispatcherFacade = new IpcDispatcher(popup, _coordinator);
            var server = new NamedPipeServer(pipeName, dispatcherFacade);
            server.Start();
            _disposables.Add(server);
        }
        var themePhase = startup.Measure("theme", Activity);

        var janitor = new SessionJanitor(new SystemEventsSessionEndingSource(),
            _store, () => _settings.History.EndOfSession);
        _disposables.Add(janitor);

        _themeDetector = new Win32WindowsThemeDetector();
        _disposables.Add(_themeDetector);
        _lastSystemScheme = _themeDetector.DetectSystemScheme();
        // Queued, not waited for: the detector's thread never waits on a
        // busy UI.
        _themeDetector.ThemeChanged += (_, scheme) =>
            dispatcher.BeginInvoke(() =>
            {
                try
                {
                    // Windows raises this for many unrelated preference
                    // changes; each rebuilt every window's theme, hidden
                    // popups full of cards included.
                    if (scheme == _lastSystemScheme)
                    {
                        return;
                    }
                    _lastSystemScheme = scheme;
                    UpdateTheme(scheme);
                }
                catch (Exception ex)
                {
                    LogError("theme", ex);
                }
            });
        UpdateTheme(_lastSystemScheme);
        themePhase.Dispose();

        WatchActionsFile();
    }

    // Memory and handle counts: tells a hang from resource exhaustion
    // (the process dies at 10,000 GDI or USER objects).
    private static string DescribeProcessResources()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return $"private {process.PrivateMemorySize64 / (1024 * 1024)} MB, {process.HandleCount} handles, "
            + $"{process.Threads.Count} threads, GDI {GetGuiResources(process.Handle, 0)}, USER {GetGuiResources(process.Handle, 1)}";
    }

    private void UpdateTheme(ColorScheme systemScheme)
    {
        using var stage = Activity.Enter("theme");
        var effectiveScheme = _settings.Theme.Scheme == ColorScheme.System
            ? systemScheme
            : _settings.Theme.Scheme;
        _effectiveScheme = effectiveScheme;
        var themeDict = PopupThemeBrushes.CreateThemeDictionary(effectiveScheme, _settings.ItemColors);
        _themeDict = themeDict;
        Resources.MergedDictionaries.Clear();
        Resources.MergedDictionaries.Add(themeDict);
        if (_localizationDict is not null)
        {
            Resources.MergedDictionaries.Add(_localizationDict);
        }
        _popup?.ApplyTheme(effectiveScheme, themeDict);
        _compactPopup?.ApplyTheme(effectiveScheme, themeDict);
        _settingsWindow?.ApplyTheme(effectiveScheme);
    }

    internal void UpdateLanguage(AppLanguage language)
    {
        using var stage = Activity.Enter("language");
        LocalizationManager.CurrentLanguage = language;
        var strings = LocalizationManager.Strings;
        if (_localizationDict is not null)
        {
            Resources.MergedDictionaries.Remove(_localizationDict);
        }
        _localizationDict = AppLocalizationResources.BuildResourceDictionary(strings);
        Resources.MergedDictionaries.Add(_localizationDict);
        MediaMetadataService.ClearCache();
        CardFileFacts.Clear();

        _tray?.UpdateLanguage();
        _popup?.UpdateLanguage();
        _compactPopup?.UpdateLanguage();
        _settingsWindow?.UpdateLanguage();
    }

    // The window a pick pastes into, resolved when the popup is asked for:
    // the app the user was in (even when opened from the tray, where the
    // taskbar holds the foreground), or Zero when the last place was the
    // desktop — then a pick only copies (PasteTargetPolicy).
    private IntPtr CapturePasteTarget()
    {
        try
        {
            return _foregroundTracker?.ResolveTarget() ?? IntPtr.Zero;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or System.ComponentModel.Win32Exception)
        {
            return IntPtr.Zero;
        }
    }

    // Tray menu toggle: applies live and persists.
    internal void SetAutoPaste(bool on)
    {
        _settings.Behavior.AutoPaste = on;
        ApplyAutoPaste();
        SaveSettingsQuietly();
        _settingsWindow?.SyncAutoPaste(on);
    }

    // Free placement: the large window reports where the user dropped or
    // resized it (per orientation) and it reopens exactly there.
    internal void SaveLargeFreeBounds(DialogOrientation orientation, WindowBounds bounds)
    {
        _settings.Dialog.SetFreeBounds(orientation, bounds);
        SaveSettingsQuietly();
    }

    private void SaveSettingsQuietly()
    {
        try
        {
            SettingsStore.Save(_settingsPath, _settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogError("settings-save", ex);
        }
    }

    private void ApplyAutoPaste()
    {
        if (_pasteOptions is not null)
        {
            _pasteOptions.AutoPaste = _settings.Behavior.AutoPaste;
        }
    }

    private void OnHotkey(HotkeySlot slot)
    {
        if (_compactPopup is null || _capture is null || _coordinator is null)
        {
            return;
        }
        using var stage = Activity.Enter("hotkey");
        _pasteTarget = CapturePasteTarget();
        if (_popup?.IsVisible == true)
        {
            _popup.Hide();
            return;
        }
        if (_compactPopup.IsVisible)
        {
            _compactPopup.Hide();
            return;
        }

        if (slot == HotkeySlot.Incognito)
        {
            if (!_coordinator.IsIncognito)
            {
                SetIncognito(true);
            }
            _compactPopup.ShowAtCursor(incognito: true);
            return;
        }
        _compactPopup.ShowAtCursor(incognito: _coordinator.IsIncognito);
    }

    internal void ShowCompactPopup()
    {
        if (_compactPopup is null || _coordinator is null)
        {
            return;
        }
        _pasteTarget = CapturePasteTarget();
        if (_popup?.IsVisible == true)
        {
            _popup.Hide();
        }
        _compactPopup.ShowAtCursor(incognito: _coordinator.IsIncognito);
    }


    // Copy-feedback for captures the monitor stored: runs after the
    // monitor's handler (subscribed later), so the store head is current.
    // Head identity (id + datetime) dedups bumps vs. genuinely new items.
    // It runs on the clipboard listener thread, so the head is one indexed
    // query (not the whole history per copy) and nothing may escape.
    private void OnClipboardChangedFeedback(object? sender, EventArgs e)
    {
        if (_coordinator is null || _tray is null)
        {
            return;
        }
        try
        {
            var head = _coordinator.GetLatest();
            if (head is null || (head.Id == _lastFeedbackId && head.CapturedAt == _lastFeedbackAt))
            {
                return;
            }
            _lastFeedbackId = head.Id;
            _lastFeedbackAt = head.CapturedAt;
            CopyFeedbackService.NotifyCopied(_settings.ToCopyFeedbackOptions(), _tray, _tray);
            SoundFeedback.PlayIfEnabled(_settings.ToSoundOptions(),
                new MediaPlayerSoundPlayer(Dispatcher, AppContext.BaseDirectory));

            if (head.Kind == ItemKind.Link)
            {
                FetchPreviewInBackground(head);
                FaviconService.PrewarmFromDisk([head.Content]);
            }
            else if (head.Kind == ItemKind.Image)
            {
                PrewarmImageThumbnails([head]);
            }
            else if (head.Kind == ItemKind.Character)
            {
                _ = Task.Run(() => EmojiService.Prewarm([head.Content]));
            }
            else if (head.Kind is ItemKind.File or ItemKind.Files)
            {
                var first = TextPreview.FirstNonEmptySegment(head.Content);
                if (!string.IsNullOrWhiteSpace(first))
                {
                    CardFileFacts.Prewarm([first]);
                }
            }
            ScheduleHiddenPopupSync();
        }
        catch (Exception ex)
        {
            LogError("copy-feedback", ex);
        }
    }

    private void ScheduleHiddenPopupSync() =>
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
        {
            if (_hiddenSyncTimer is null)
            {
                return;
            }
            _hiddenSyncTimer.Stop();
            _hiddenSyncTimer.Start();
        });

    private void SyncHiddenPopups()
    {
        if (_store is null || IsIncognito)
        {
            return;
        }
        var latest = _store.Search("");
        _compactPopup?.SyncHiddenFromStore(latest);
        _popup?.SyncHiddenFromStore(latest);
    }

    private static void PrewarmImageThumbnails(IEnumerable<ClipboardItem> items) =>
        ImageThumbnailCache.Prewarm(items
            .Where(i => i.Kind == ItemKind.Image)
            .Select(ItemDisplayFormatter.TryGetLocalImagePath)
            .OfType<string>());

    // Thread-safe: coalesces into one refresh on the dispatcher.
    private void RequestViewRefresh() =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_viewRefreshTimer is null)
            {
                return;
            }
            _viewRefreshTimer.Stop();
            _viewRefreshTimer.Start();
        });

    // Runs on every popup open. A link whose fetch failed or found nothing
    // (offline, a 404, a PDF, a page with only a description) was fetched
    // again on every open; each is now retried after a while.
    internal void EnsureLinkPreviewsForRecentItems()
    {
        if (_coordinator is null || _linkPreviewService is null) return;
        var now = DateTime.UtcNow;
        var links = _coordinator.Search("", kind: ItemKind.Link).Take(15);
        foreach (var link in links)
        {
            var (title, _, img) = ItemMetadataJson.GetLink(link.MetadataJson);
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(img)
                && !(_linkPreviewAttempts.TryGetValue(link.Content, out var at) && now - at < LinkPreviewRetryAfter))
            {
                FetchPreviewInBackground(link);
            }
        }
    }

    private static readonly TimeSpan LinkPreviewRetryAfter = TimeSpan.FromMinutes(30);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _linkPreviewAttempts = new();

    private void FetchPreviewInBackground(ClipboardItem item)
    {
        if (_linkPreviewService is null || _coordinator is null)
        {
            return;
        }
        if (item.Kind != ItemKind.Link || string.IsNullOrWhiteSpace(item.Content))
        {
            return;
        }
        // A re-copied link that already has its preview is not fetched again.
        var (knownTitle, _, knownImage) = ItemMetadataJson.GetLink(item.MetadataJson);
        if (!string.IsNullOrWhiteSpace(knownTitle) || !string.IsNullOrWhiteSpace(knownImage))
        {
            return;
        }
        if (!_inFlightLinkFetches.TryAdd(item.Id, 0))
        {
            return;
        }
        if (_linkPreviewAttempts.Count > 500)
        {
            _linkPreviewAttempts.Clear();
        }
        _linkPreviewAttempts[item.Content] = DateTime.UtcNow;
        var session = _coordinator.IsIncognito;

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _linkPreviewService.FetchAsync(item.Content).ConfigureAwait(false);
                if (result is null)
                {
                    return;
                }

                var title = result.Metadata.Title;
                var description = result.Metadata.Description;
                // Only the cached copy: a remote URL (download failed, or
                // preview images turned off) was never displayed and made
                // each card realization start a throwaway download.
                var image = result.CachedImagePath;

                if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(description) && string.IsNullOrWhiteSpace(image))
                {
                    return;
                }

                var overlay = ItemMetadataJson.EncodeLink(title, description, image);
                var merged = ItemMetadataJson.Merge(item.MetadataJson, overlay);

                // Ids are per session: after an incognito toggle during the
                // fetch, the same id names an item of the other history.
                if (_coordinator.IsIncognito != session)
                {
                    return;
                }
                // A title the user gave the card stays.
                _coordinator.SetMetadataAndTitle(item.Id, merged,
                    string.IsNullOrWhiteSpace(item.Title) ? title : item.Title);

                RequestViewRefresh();
            }
            catch (Exception ex)
            {
                // Best-effort background enrichment
                LogError("link-preview", ex);
            }
            finally
            {
                _inFlightLinkFetches.TryRemove(item.Id, out _);
            }
        });
    }

    // Popups fire and forget these (a click, Enter): nothing may escape, or
    // the failure only surfaced when the GC finalized the task and the user
    // saw nothing happen.
    internal async Task ActivateAsync(ActivationRequest request, bool shiftHeld)
    {
        try
        {
            await ActivateCoreAsync(request, shiftHeld).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            LogError("activate", ex);
            _tray?.ShowBalloon("WindowsCM", LocalizationManager.Strings.TrayActivationFailedBalloon(ex.Message));
        }
    }

    private async Task ActivateCoreAsync(ActivationRequest request, bool shiftHeld)
    {
        if (_coordinator is null || _orchestrator is null || _executor is null)
        {
            return;
        }
        var item = ViewedStore.GetById(request.ItemId);
        if (item is null)
        {
            var missing = ActivationFeedbackPolicy.ForMissingItem(request.ItemId);
            // Never silent: the list went stale (e.g. cleared via tray/pipe
            // between show and Enter), so refresh and explain instead of
            // vanishing.
            RefreshOpenPopups();
            if (!string.IsNullOrWhiteSpace(missing.BalloonText))
            {
                _tray?.ShowBalloon("WindowsCM", missing.BalloonText);
            }
            return;
        }
        if (request.RunDefaultAction)
        {
            var defaultResult = await _executor.ExecuteDefaultAsync(_actions, item).ConfigureAwait(true);
            await HandleActionResultAsync(defaultResult, item).ConfigureAwait(true);
            return;
        }
        var captured = _pasteTarget;
        var outcome = await _orchestrator.ExecuteAsync(
            item.Id, captured, shiftHeld,
            () =>
            {
                _popup?.Hide();
                _compactPopup?.Hide();
                return Task.CompletedTask;
            }).ConfigureAwait(true);
        // Ticket 22, never silent: success signals the copy; copy-with-a-
        // warning signals plus balloons the reason (focus lost / elevated);
        // hard failures balloon without a copy signal.
        var feedback = ActivationFeedbackPolicy.ForOutcome(outcome);
        if (feedback.SignalCopy)
        {
            ExplicitCopyFeedback();
        }
        if (shiftHeld || outcome.Status is PasteStatus.CopiedOnly or PasteStatus.CopiedOnlyForegroundLost or PasteStatus.CopiedOnlyElevated)
        {
            SubtleToastWindow.ShowToast(LocalizationManager.Strings.ToastAddedToClipboard);
        }
        if (!string.IsNullOrWhiteSpace(feedback.BalloonText))
        {
            _tray?.ShowBalloon("WindowsCM", feedback.BalloonText);
        }
    }

    internal async Task RunActionAsync(ClipboardAction action, ClipboardItem item)
    {
        if (_executor is null)
        {
            return;
        }
        try
        {
            var result = await _executor.ExecuteAsync(action, item).ConfigureAwait(true);
            await HandleActionResultAsync(result, item).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            LogError("action", ex);
            _tray?.ShowBalloon("WindowsCM", LocalizationManager.Strings.TrayActionFailedBalloon(ex.Message));
        }
    }

    internal void ShowQr(string payload)
    {
        ShowInFront(new QrWindow(payload));
    }

    // The transfer server, started on first use; null (and explained)
    // when no port can be opened.
    private MiniTransferHttpServer? EnsureTransferServer()
    {
        if (_transferServer is null || _transferServer.IsRunning)
        {
            return _transferServer;
        }
        try
        {
            _transferServer.Start();
            return _transferServer;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            LogError("transfer-start", ex);
            _tray?.ShowBalloon("WindowsCM", LocalizationManager.Strings.TransferServerUnavailableBalloon);
            return null;
        }
    }

    internal void ShowQr(ClipboardItem item)
    {
        var needsServer = item.Kind == ItemKind.File || item.Kind == ItemKind.Files || item.Kind == ItemKind.Image || item.Content.Length > 250;
        if (needsServer && EnsureTransferServer() is { } transferServer)
        {
            string? filePath = null;
            List<string>? filePaths = null;

            if (item.Kind == ItemKind.File)
            {
                filePath = item.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            }
            else if (item.Kind == ItemKind.Files)
            {
                filePaths = item.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
                filePath = filePaths.FirstOrDefault();
            }
            else if (item.Kind == ItemKind.Image)
            {
                filePath = ItemDisplayFormatter.TryGetLocalImagePath(item);
            }

            var session = transferServer.RegisterShare(
                title: ItemDisplayFormatter.GetTitle(item),
                kindLabel: ItemDisplayFormatter.GetTypeLabel(item, _settings.FileCategories),
                filePath: filePath,
                filePaths: filePaths,
                textContent: (item.Kind != ItemKind.File && item.Kind != ItemKind.Files && item.Kind != ItemKind.Image) ? item.Content : null,
                itemId: item.Id);

            var ip = LocalNetworkResolver.GetPreferredLocalIp();
            var url = transferServer.BuildUrl(ip, $"/d/{session.Token}");
            ShowInFront(new QrWindow(session, url, this));
            return;
        }

        var textPayload = WindowsCM.Core.Actions.QrActions.Payload(item.Kind, item.Content);
        if (textPayload != null)
        {
            try
            {
                ShowInFront(new QrWindow(textPayload));
            }
            catch (QRCoder.Exceptions.DataTooLongException ex)
            {
                // Only when the transfer server could not start (long text
                // normally goes through it): already explained by a balloon.
                LogError("qr", ex);
            }
        }
    }

    internal void ShowMobileTransfer()
    {
        if (EnsureTransferServer() is not { } transferServer) return;
        var ip = LocalNetworkResolver.GetPreferredLocalIp();
        ShowInFront(new MobileTransferWindow(transferServer, ip));
    }

    // The large popup stays up behind a QR opened from it and is Topmost, so
    // a plain Show() left the QR covered by the strip.
    private void ShowInFront(Window window)
    {
        _popup?.LeaveTopmostBand();
        window.Show();
        window.Activate();
    }

    // Raised on the server's connection thread: queued, not waited for (a
    // busy UI thread held the phone's request open, and at exit the
    // server's disposal could wait on a handler blocked here).
    private void OnTransferPayloadReceived(IncomingTransferPayload payload)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!string.IsNullOrWhiteSpace(payload.Text))
            {
                try
                {
                    System.Windows.Clipboard.SetText(payload.Text);
                }
                catch
                {
                }

                _capture?.CaptureNow(
                    new ClipboardPayload(Image: null, Files: null, Text: payload.Text, Formats: ["CF_UNICODETEXT"], Html: null),
                    "Mobile Transfer");

                RefreshOpenPopups();

                SubtleToastWindow.ShowToast(LocalizationManager.Strings.MobileTextCopiedSuccess);
            }

            if (payload.Files != null && payload.Files.Count > 0)
            {
                var paths = payload.Files.Select(f => f.SavedPath).Where(File.Exists).ToList();
                if (paths.Count > 0)
                {
                    try
                    {
                        var col = new System.Collections.Specialized.StringCollection();
                        col.AddRange(paths.ToArray());
                        System.Windows.Clipboard.SetFileDropList(col);
                    }
                    catch
                    {
                    }

                    _capture?.CaptureNow(
                        new ClipboardPayload(Image: null, Files: new FileSnapshot(paths, FileOperation.Copy), Text: null, Formats: ["CF_HDROP"], Html: null),
                        "Mobile Transfer");

                    RefreshOpenPopups();

                    var first = payload.Files[0].FileName;
                    var count = payload.Files.Count;
                    var msg = count > 1 ? LocalizationManager.Strings.MobileFilesReceived(count, first) : LocalizationManager.Strings.MobileSingleFileReceived(first);
                    SubtleToastWindow.ShowToast(msg);
                }
            }
        });
    }

    private async Task HandleActionResultAsync(ActionResult result, ClipboardItem item)
    {
        _compactPopup?.Hide();
        switch (result.Status)
        {
            case ActionStatus.Done:
            case ActionStatus.NoDefault:
            case ActionStatus.NotApplicable:
                _popup?.Hide();
                break;
            case ActionStatus.Copy when result.Output is not null:
                _popup?.Hide();
                try
                {
                    // Another app holding the clipboard open throws here.
                    System.Windows.Clipboard.SetText(result.Output);
                }
                catch (System.Runtime.InteropServices.ExternalException ex)
                {
                    LogError("action-copy", ex);
                    _tray?.ShowBalloon("WindowsCM", LocalizationManager.Strings.TrayCopyFailedBalloon(ex.Message));
                    break;
                }
                ExplicitCopyFeedback();
                SubtleToastWindow.ShowToast(LocalizationManager.Strings.ToastAddedToClipboard);
                break;
            case ActionStatus.Paste when result.Output is not null:
                // Best-effort direct paste (no orchestrator item involved):
                // write, hide, inject the configured chord.
                try
                {
                    System.Windows.Clipboard.SetText(result.Output);
                    _popup?.Hide();
                    await Task.Delay(_settings.Paste.DelayMs).ConfigureAwait(true);
                    new Win32PasteInjector().Inject(_settings.ToPasteOptions().PasteSequence);
                    ExplicitCopyFeedback();
                }
                catch (Exception ex) when (ex is PasteInjectionException or System.Runtime.InteropServices.ExternalException)
                {
                    _tray?.ShowBalloon("WindowsCM", LocalizationManager.Strings.TrayPasteFailedBalloon(ex.Message));
                    SubtleToastWindow.ShowToast(LocalizationManager.Strings.ToastAddedToClipboard);
                }
                break;
            case ActionStatus.ShowQr when result.Output is not null:
                _popup?.Hide();
                ShowInFront(new QrWindow(result.Output));
                break;
            case ActionStatus.Failed:
                _popup?.Hide();
                if (!string.IsNullOrWhiteSpace(result.Diagnostics))
                {
                    _tray?.ShowBalloon("WindowsCM", result.Diagnostics);
                }
                break;
            default:
                _popup?.Hide();
                break;
        }
    }

    // Feedback for copies the shell performed itself: the monitor's echo is
    // suppressed by design (CopiedFromHistory), so no head change fires —
    // the shell reports its own copy explicitly instead.
    private void ExplicitCopyFeedback()
    {
        if (_tray is null)
        {
            return;
        }
        CopyFeedbackService.NotifyCopied(_settings.ToCopyFeedbackOptions(), _tray, _tray);
        SoundFeedback.PlayIfEnabled(_settings.ToSoundOptions(),
            new MediaPlayerSoundPlayer(Dispatcher, AppContext.BaseDirectory));
    }

    internal void ApplyTagSlot(ClipboardItem item, int slot)
    {
        if (_store is null || _popupModel is null)
        {
            return;
        }
        // Slots 1..9 address the nine tag colors; slot 0 clears the tag.
        ViewedStore.SetTag(item.Id, slot == 0 ? null : ItemTags.All[(slot - 1) % ItemTags.All.Count]);
        RefreshOpenPopups();
    }

    private void ShowWelcomeOnFirstRun()
    {
        if (_settings.Onboarding.WelcomeShown)
        {
            return;
        }
        // Persist before showing so a crash or kill never re-greets.
        _settings.Onboarding.WelcomeShown = true;
        SaveSettingsQuietly();
        ShowWelcome();
    }

    internal void ShowWelcome()
    {
        if (_welcomeWindow is not null)
        {
            _welcomeWindow.Activate();
            return;
        }
        _welcomeWindow = new WelcomeWindow(
            _hotkeys?.OpenChord.ToString() ?? HotkeyDefaults.OpenGesture,
            _hotkeys?.IncognitoChord.ToString() ?? HotkeyDefaults.IncognitoGesture,
            openSettings: () => OpenSettings());
        _welcomeWindow.Closed += (_, _) => _welcomeWindow = null;
        _welcomeWindow.Show();
        _welcomeWindow.Activate();
    }

    internal void OpenSettings()
    {
        if (_settingsWindow is not null)
        {
            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                _settingsWindow.WindowState = WindowState.Normal;
            }
            _settingsWindow.Show();
            _settingsWindow.Activate();
            _settingsWindow.Focus();
            var handle = new System.Windows.Interop.WindowInteropHelper(_settingsWindow).Handle;
            if (handle != IntPtr.Zero)
            {
                SetForegroundWindow(handle);
            }
            return;
        }

        var effectiveScheme = _settings.Theme.Scheme == ColorScheme.System
            ? (_themeDetector?.DetectSystemScheme() ?? ColorScheme.Dark)
            : _settings.Theme.Scheme;

        _settingsWindow = new SettingsWindow(
            _settings,
            _settingsPath,
            _hotkeys,
            _hotkeyWindow?.Handle ?? IntPtr.Zero,
            effectiveScheme,
            onSettingsLiveUpdated: RequestLiveSettingsApply,
            onClosed: () => _settingsWindow = null,
            onShowWelcome: ShowWelcome);

        _settingsWindow.Closed += (_, _) => OnSettingsClosed();
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    // Settings apply while the window is open, but a slider drag or typing
    // raises this per tick or keystroke. Each call used to re-theme every
    // window, reload the history — and evict it: dragging the history limit
    // down and back up deleted everything past the lowest value for good.
    // One apply once the input settles; eviction waits for the window to
    // close (and captures meanwhile honor the settled limit).
    private void RequestLiveSettingsApply()
    {
        if (_liveSettingsTimer is null)
        {
            _liveSettingsTimer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(200),
            };
            _liveSettingsTimer.Tick += (_, _) =>
            {
                _liveSettingsTimer.Stop();
                ApplyLiveSettings();
            };
        }
        _liveSettingsTimer.Stop();
        _liveSettingsTimer.Start();
    }

    private void ApplyLiveSettings()
    {
        using var stage = Activity.Enter("settings-live-apply");
        UpdateTheme(_themeDetector?.DetectSystemScheme() ?? ColorScheme.Dark);
        ApplyHistoryLimitsToCapture();
        ApplyAutoPaste();
        RefreshOpenPopups();
    }

    // History limits are enforced on every capture, so slider changes must
    // reach the live options before the settings window closes.
    private void ApplyHistoryLimitsToCapture()
    {
        if (_captureOptions is null)
        {
            return;
        }
        var fresh = _settings.ToCaptureOptions();
        _captureOptions.HistoryMaxItems = fresh.HistoryMaxItems;
        _captureOptions.HistoryMaxAgeMinutes = fresh.HistoryMaxAgeMinutes;
        _captureOptions.ProtectPinned = fresh.ProtectPinned;
        _captureOptions.ProtectTagged = fresh.ProtectTagged;
    }

    private void OnSettingsClosed()
    {
        using var stage = Activity.Enter("settings-closed");
        // First: when anything below threw (a locked settings file, a busy
        // database), the field kept the closed window and every later
        // OpenSettings threw on Show() until restart.
        _settingsWindow = null;
        _liveSettingsTimer?.Stop();
        SaveSettingsQuietly();
        try
        {
            ApplyClosedSettings();
        }
        catch (Exception ex)
        {
            LogError("settings-apply", ex);
        }
    }

    private void ApplyClosedSettings()
    {
        // Reapply live:Ctor-held option shapes are mutated in place because
        // the services keep the same references (no restart needed).
        if (_captureOptions is not null)
        {
            var fresh = _settings.ToCaptureOptions();
            _captureOptions.ExcludedProcesses = fresh.ExcludedProcesses;
            _captureOptions.MaxCharacters = fresh.MaxCharacters;
            _captureOptions.UpdateDateOnCopy = fresh.UpdateDateOnCopy;
        }
        ApplyHistoryLimitsToCapture();
        if (_pasteOptions is not null)
        {
            var fresh = _settings.ToPasteOptions();
            _pasteOptions.PasteSequence = fresh.PasteSequence;
            _pasteOptions.PasteDelayMs = fresh.PasteDelayMs;
            _pasteOptions.SwapCopyPaste = fresh.SwapCopyPaste;
            _pasteOptions.AutoPaste = fresh.AutoPaste;
        }
        _store?.Evict(_settings.History.MaxItems, _settings.History.MaxAgeMinutes,
            DateTime.UtcNow, _settings.Behavior.ProtectPinned, _settings.Behavior.ProtectTagged);
        RefreshOpenPopups();
        UpdateTheme(_themeDetector?.DetectSystemScheme() ?? ColorScheme.Dark);
    }

    private void WatchActionsFile()
    {
        try
        {
            var directory = Path.GetDirectoryName(_actionsPath);
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }
            Directory.CreateDirectory(directory);
            var watcher = new FileSystemWatcher(directory, Path.GetFileName(_actionsPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            watcher.Changed += (_, _) => ReloadActions();
            watcher.Created += (_, _) => ReloadActions();
            watcher.Error += (_, args) => LogError("actions-watcher", args.GetException());
            _disposables.Add(watcher);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Live reload is convenience: a missing/unwatchable config dir
            // never blocks startup (Load already degraded to built-ins).
        }
    }

    private void ReloadActions()
    {
        try
        {
            _actions = ActionsStore.Load(_actionsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the last good config; corrupt files degrade on next load.
        }
    }

    private void OnExit(object sender, ExitEventArgs e)
    {
        try
        {
            SettingsStore.Save(_settingsPath, _settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        for (var i = _disposables.Count - 1; i >= 0; i--)
        {
            try
            {
                _disposables[i].Dispose();
            }
            catch
            {
            }
        }
        _hotkeyWindow?.Close();
        _compactPopup?.CloseForExit();
        _popup?.CloseForExit();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetGuiResources(IntPtr hProcess, int uiFlags);
}
