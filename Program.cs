using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using SimpleWeather.Core;
using SimpleWeather.Interop;
using SimpleWeather.Ui;

namespace SimpleWeather;

internal static class Program
{
    private const string MutexName = @"Local\SimpleWeather.SingleInstance";
    private const string HostClassName = "SimpleWeatherHost";
    private const int WatchIntervalMs = 1000;
    private const int WatchTimerId = 1;
    private const int GuardTimerId = 4;
    // Fallback poll for z-order/band changes. Taskbar raises are normally caught immediately by
    // the WinEvent hook, so this timer no longer sits in the middle of the visible flicker.
    private const int GuardIntervalMs = 100;

    // Menu command ids.
    private const int CmdSettings = 100;
    private const int CmdRefresh = 101;
    private const int CmdExit = 102;

    private static TaskbarBand? _band;
    private static StripWindow? _strip;
    private static FlyoutWindow? _flyout;
    private static MenuWindow? _menu;
    private static SettingsWindow? _settingsWindow;
    private static WeatherController? _controller;
    private static AppSettings? _settings;
    private static string? _lastTaskbarSignature;
    private static string? _lastStripContentKey;
    private static IntPtr _stripOwner;
    private static IntPtr _taskbarHook;
    private static IntPtr _hostWindow;
    private static Win32.WndProc? _hostWndProc;
    private static readonly IntPtr DesktopWindow = Win32.GetDesktopWindow();

    // Kept in a static field: the OS holds the raw callback pointer for as long as the hook lives.
    private static readonly Win32.WinEventDelegate TaskbarZOrderChanged = OnTaskbarZOrderChanged;

    /// <summary>UI thread id, so a worker can post it a quit message.</summary>
    private static uint _uiThreadId;

    [STAThread]
    private static int Main()
    {
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance) return 0;

        Log.Write("=== start ===");
        Log.VerboseEnabled = Environment.GetEnvironmentVariable("SIMPLEWEATHER_VERBOSE") == "1";
        _uiThreadId = Win32.GetCurrentThreadId();

        // Undo a band left behind by a previous hard kill before reserving anything.
        Log.Write($"RestoreTaskbarBand -> {TaskbarBand.RestoreTaskbarBand()}");

        Loc.Initialize();
        Theme.Refresh();

        // The app is per-monitor DPI aware, so nothing is stretched for us: everything below is
        // sized from the taskbar monitor's DPI, scaled again for the card. See Metrics.
        ApplyDpi(TaskbarBand.Probe()?.Dpi ?? Metrics.BaselineDpi);

        // A hidden, process-owned window hosts the timers and the async-continuation sink. The
        // strip itself is destroyed when explorer restarts (it is owned by the taskbar), so it
        // cannot own the timers that are supposed to bring it back.
        if (!CreateHostWindow()) return 1;

        // Async work started from the UI thread must come back to it; without this the settings
        // window's continuations resume on a pool thread and poke UI-thread windows from there.
        UiSynchronizationContext.Install();
        UiSynchronizationContext.Installed?.AttachSink(_hostWindow);

        _settings = AppSettings.Load();
        _settings.StartWithWindows = StartupRegistration.IsEnabled();
        _settings.Save();
        Log.Write($"settings: unit={_settings.Unit} band={_settings.BandThicknessPx}->{BandThicknessPx}px "
                  + $"gap={_settings.BandGapPx}->{BandGapPx}px "
                  + $"lang={Loc.LanguageTag} shellLight={Theme.SystemUsesLightTheme} dpi={Metrics.Dpi} "
                  + $"scale={Metrics.DpiScale:0.##} cardScale={Metrics.CardScale:0.##}");

        AppDomain.CurrentDomain.ProcessExit += (_, _) => Cleanup();

        // Log the horizontal (bottom-docked) layout maths even though this machine docks the
        // taskbar vertically; the shell offers no way to reposition Shell_TrayWnd for testing.
        TaskbarBand.SelfTestHorizontal(BandThicknessPx, HorizontalBandWidthPx, BandGapPx);

        if (!CreateStrip()) return 1;
        Win32.SetTimer(_hostWindow, WatchTimerId, WatchIntervalMs, IntPtr.Zero);
        Win32.SetTimer(_hostWindow, GuardTimerId, GuardIntervalMs, IntPtr.Zero);

        _controller = new WeatherController(_settings);
        _controller.Attach(_strip!.Handle);
        _controller.Start();

        UpdateStripContent();
        StartAutoCloseTimer();
        RunMessageLoop();
        Cleanup();
        return 0;
    }

    // ------------------------------------------------------------- scaling

    /// <summary>
    /// Band length on a vertical taskbar, in device pixels. The stored setting is a 96-DPI value,
    /// so a high-DPI taskbar reserves proportionally more room for the (also scaled) content.
    /// </summary>
    private static int BandThicknessPx => Math.Max(16, Metrics.Round(_settings!.BandThicknessPx));

    private static int HorizontalBandWidthPx => Math.Max(32, Metrics.Round(_settings!.HorizontalBandWidthPx));

    private static int BandGapPx => Math.Max(0, Metrics.Round(_settings!.BandGapPx));

    /// <summary>
    /// Adopts a monitor DPI. <c>SIMPLEWEATHER_DPI</c> overrides it so the scaled layout can be
    /// exercised on a 96-DPI machine (see README §4). Returns true when the scale changed.
    /// </summary>
    private static bool ApplyDpi(int dpi)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("SIMPLEWEATHER_DPI"), out int forced) && forced > 0)
            dpi = forced;

        if (dpi == Metrics.Dpi) return false;

        Metrics.SetDpi(dpi);
        return true;
    }

    // ------------------------------------------------------------ host window

    private static bool CreateHostWindow()
    {
        _hostWndProc = HostWindowProc;
        var wc = new Win32.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEX>(),
            lpfnWndProc = _hostWndProc,
            hInstance = Win32.GetModuleHandle(null),
            lpszClassName = HostClassName,
            hCursor = Win32.LoadCursor(IntPtr.Zero, Win32.IDC_ARROW),
        };

        Marshal.SetLastPInvokeError(0);
        ushort atom = Win32.RegisterClassEx(ref wc);
        if (atom == 0 && Marshal.GetLastPInvokeError() != 1410 /* ERROR_CLASS_ALREADY_EXISTS */)
        {
            Log.Write($"HostWindow: RegisterClassEx failed err={Marshal.GetLastPInvokeError()}");
            return false;
        }

        _hostWindow = Win32.CreateWindowEx(0, HostClassName, null, Win32.WS_POPUP,
            0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, Win32.GetModuleHandle(null), IntPtr.Zero);
        if (_hostWindow == IntPtr.Zero)
        {
            Log.Write($"HostWindow: CreateWindowEx failed err={Marshal.GetLastPInvokeError()}");
            return false;
        }

        return true;
    }

    private static IntPtr HostWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_TIMER:
                if (wParam.ToInt64() == WatchTimerId) FollowTaskbar();
                else if (wParam.ToInt64() == GuardTimerId) GuardTaskbar();
                return IntPtr.Zero;

            case UiSynchronizationContext.WmInvoke:
                UiSynchronizationContext.Installed?.Drain();
                return IntPtr.Zero;
        }

        return Win32.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    /// <summary>Reserves taskbar space with the DPI-scaled band sizes.</summary>
    private static bool ReserveBand()
        => _band is not null && _band.Reserve(BandThicknessPx, HorizontalBandWidthPx, BandGapPx);

    private static bool CreateStrip()
    {
        _band = new TaskbarBand();
        if (!ReserveBand())
        {
            Log.Write("FATAL: could not reserve taskbar band");
            return false;
        }

        var rect = _band.StripScreenRect;
        _strip = new StripWindow(rect.Width, rect.Height);
        if (!_strip.Create())
        {
            Log.Write("FATAL: could not create strip window");
            return false;
        }

        // The taskbar is the strip's owner, not merely the window underneath it. Owned windows
        // stay above their owner, so a shell re-layout or the taskbar's own context menu cannot
        // put the taskbar over the widget between two guard ticks.
        _stripOwner = _band.Current?.Handle ?? TaskbarBand.Probe()?.Handle ?? IntPtr.Zero;
        if (_stripOwner != IntPtr.Zero && !_strip.SetOwner(_stripOwner))
            Log.Write($"could not set taskbar 0x{_stripOwner.ToInt64():X} as strip owner");
        EnsureTaskbarHook();

        _strip.SetBounds(rect.Left, rect.Top, rect.Width, rect.Height);
        _strip.Activated += (_, _) => ToggleFlyout();
        _strip.ContextRequested += (_, _) => ShowContextMenu();
        _strip.WeatherUpdated += (_, _) => UpdateStripContent();
        _strip.SetVisible(true);
        KeepStripAboveTaskbar();

        _lastTaskbarSignature = TaskbarBand.Probe()?.Signature;
        Log.Write($"strip placed at ({rect.Left},{rect.Top}) size {rect.Width}x{rect.Height}");
        return true;
    }

    private static void RunMessageLoop()
    {
        while (true)
        {
            int result = Win32.GetMessage(out var msg, IntPtr.Zero, 0, 0);
            if (result is 0 or -1) break;   // WM_QUIT or error
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessage(ref msg);
        }
    }

    // ------------------------------------------------------------ content

    /// <summary>Strip glyph size in device pixels; matches the strip's own drawing.</summary>
    private static int StripGlyphPx => Math.Max(8, Metrics.Round(21f));

    private static void UpdateStripContent()
    {
        if (_strip is null || _controller is null || _settings is null) return;

        var snapshot = _controller.Snapshot;
        string caption;
        int weatherCode;
        bool isDay;

        if (snapshot is null)
        {
            caption = Loc.T(string.IsNullOrEmpty(_controller.StatusKey) ? "Status.Loading" : _controller.StatusKey);
            weatherCode = -1;   // distinct from every WMO code, so it keys the Unknown glyph
            isDay = true;
        }
        else
        {
            caption = _settings.TaskbarTemperatureMode == TaskbarTemperatureMode.Range
                ? TemperatureUnits.FormatRange(snapshot.TodayMinC, snapshot.TodayMaxC, _settings.Unit)
                : TemperatureUnits.Format(snapshot.TemperatureC, _settings.Unit);
            weatherCode = snapshot.CurrentCode;
            isDay = snapshot.IsDay;
        }

        // A status change or a refresh that rounds to the same temperature must not push an
        // identical surface through UpdateLayeredWindow again: that repaint is invisible at best
        // and reads as a flash at worst. Repaint only when something the strip draws changed.
        string key = $"{caption}|{weatherCode}|{isDay}|{_settings.TaskbarTemperatureMode}|"
                     + $"{Theme.SystemUsesLightTheme}|{StripGlyphPx}";
        if (key != _lastStripContentKey)
        {
            Bitmap glyph = snapshot is null
                ? WeatherIcons.Render(WeatherKind.Unknown, isDay, Theme.SystemUsesLightTheme, StripGlyphPx)
                : WeatherIcons.Render(weatherCode, isDay, Theme.SystemUsesLightTheme, StripGlyphPx);
            _strip.SetContent(caption, glyph);
            _strip.Render();
            _lastStripContentKey = key;
        }

        if (_flyout is { IsVisible: true }) _flyout.Apply(_controller);
    }

    // ---------------------------------------------------------------- flyout

    private static void ToggleFlyout()
    {
        if (_controller is null || _band is null) return;

        if (_flyout is null)
        {
            _flyout = new FlyoutWindow();
            if (!_flyout.Create())
            {
                Log.Write("could not create flyout window");
                _flyout = null;
                return;
            }
        }

        if (_flyout.IsVisible)
        {
            _flyout.HideCard();
            return;
        }

        // A click that lands within a second of the card closing is almost certainly the second
        // half of a double-click through it, not a request to re-open. Swallow it.
        if (_flyout.IsReopenSuppressed)
        {
            Log.Verbose("strip click ignored: card closed less than a second ago");
            return;
        }

        // Apply anchors the card to the work-area corner itself, so no probe or placement is
        // needed here; if the taskbar is unreachable it simply repaints where it already is.
        _flyout.Apply(_controller);
        _flyout.ShowCard();
    }

    private static void OpenSettings()
    {
        if (_controller is null) return;

        _settingsWindow ??= new SettingsWindow(_controller);
        _settingsWindow.Show();
    }

    // --------------------------------------------------------- taskbar glue

    /// <summary>
    /// Keeps the popup glued to the taskbar. Unlike a child window it does not move by itself,
    /// so position, reservation, auto-hide and z-order are re-checked once a second.
    /// </summary>
    private static void FollowTaskbar()
    {
        if (_strip is null || _band is null || _settings is null) return;

        var info = TaskbarBand.Probe();
        if (info is null)
        {
            // Explorer is restarting; hide until it is back.
            _strip.SetVisible(false);
            _lastTaskbarSignature = null;
            return;
        }

        bool shellMoved = info.Signature != _lastTaskbarSignature;
        bool bandLost = !_band.IsBandIntact();

        // A monitor change (or a DPI change on the same monitor) rescales every surface.
        if (ApplyDpi(info.Dpi)) UpdateStripContent();

        if (shellMoved || bandLost)
        {
            Log.Write($"taskbar changed (shellMoved={shellMoved} bandLost={bandLost}); re-reserving");
            if (!RestoreBand())
            {
                _strip.SetVisible(false);
                return;
            }

            _lastTaskbarSignature = TaskbarBand.Probe()?.Signature;
        }

        // If explorer restarts, destroying the taskbar also destroys the strip it owns. Putting
        // the strip back is cheaper than losing the widget until the program is restarted, and
        // the new taskbar becomes the new owner.
        if (_strip.Handle == IntPtr.Zero || !Win32.IsWindow(_strip.Handle))
        {
            if (!RecreateStripWindow(info.Handle)) return;
        }
        else if (info.Handle != _stripOwner)
        {
            if (_strip.SetOwner(info.Handle)) _stripOwner = info.Handle;
            else Log.Write($"could not move strip ownership to taskbar 0x{info.Handle.ToInt64():X}");
        }
        EnsureTaskbarHook();

        // Auto-hide slides the bar off-screen; mirror that so the strip is not left floating.
        bool offScreen = info.IsAutoHidden && (info.TaskbarRect.Left < info.MonitorRect.Left
                                               || info.TaskbarRect.Top < info.MonitorRect.Top
                                               || info.TaskbarRect.Right > info.MonitorRect.Right
                                               || info.TaskbarRect.Bottom > info.MonitorRect.Bottom);

        // A fullscreen game or presentation covers the taskbar entirely; the strip must not
        // float on top of it.
        if (Win32.IsShellBusy())
        {
            _flyout?.HideCard();
            _strip.SetVisible(false);
            return;
        }

        // Stable state needs no z-order write. The hit test below only raises the strip when the
        // taskbar is really above it, so an ordinary re-layout does not recompose the widget.
        _strip.SetVisible(!offScreen);
        KeepStripAboveTaskbar();
    }

    /// <summary>
    /// Re-applies the reservation and geometry. Deliberately does not touch z-order: both callers
    /// use <see cref="KeepStripAboveTaskbar"/> afterwards, and only if the taskbar is actually on
    /// top. Used by both the follow tick and the fast guard; each step is a no-op when nothing changed.
    /// </summary>
    private static bool RestoreBand()
    {
        if (_band is null || _settings is null || _strip is null) return false;

        if (!ReserveBand()) return false;

        var rect = _band.StripScreenRect;
        _strip.SetBounds(rect.Left, rect.Top, rect.Width, rect.Height);
        return true;
    }

    /// <summary>
    /// Recreates the strip after its window was destroyed with the previous taskbar (explorer
    /// restart). Event subscriptions live on the StripWindow object, so re-creating on the same
    /// instance keeps the click and weather wiring intact; the timers live on the separate host
    /// window and keep running across the destruction. Only the weather notification target has
    /// to be pointed at the new handle.
    /// </summary>
    private static bool RecreateStripWindow(IntPtr taskbar)
    {
        if (_strip is null || _band is null) return false;

        if (!_strip.Create())
        {
            Log.Write("FATAL: could not recreate strip window");
            return false;
        }

        _stripOwner = IntPtr.Zero;
        if (taskbar != IntPtr.Zero && _strip.SetOwner(taskbar)) _stripOwner = taskbar;
        EnsureTaskbarHook();

        var rect = _band.StripScreenRect;
        _strip.SetBounds(rect.Left, rect.Top, rect.Width, rect.Height);
        _strip.SetVisible(true);
        _controller?.Attach(_strip.Handle);

        _lastStripContentKey = null;
        UpdateStripContent();
        KeepStripAboveTaskbar();

        Log.Write($"strip recreated at ({rect.Left},{rect.Top}) size {rect.Width}x{rect.Height}");
        return true;
    }

    /// <summary>
    /// Puts the strip back above the taskbar only when its centre is actually covered. The old
    /// code re-applied HWND_TOPMOST after every restore and twice per guard tick, even while the
    /// strip was already on top: each needless z-order write made the compositor recompose the
    /// area, which is the flicker. A hit test is cheaper and is enough to decide.
    /// </summary>
    private static void KeepStripAboveTaskbar()
    {
        if (_strip is null || !_strip.IsVisible) return;
        if (!_strip.IsCoveredByTaskbar()) return;

        Log.Verbose("strip is covered by the taskbar; reasserting topmost");
        _strip.ReassertTopMost();
    }

    /// <summary>
    /// Hooks z-order changes system-wide and checks them against the taskbar's window. Explorer
    /// occasionally forces Shell_TrayWnd over every other topmost window, and that is exactly
    /// what happens while its context menu opens; a 100 ms guard timer restores the strip only
    /// after the user sees it vanish. This event lets us put it back within a millisecond or two
    /// of the taskbar moving, before the taskbar is presented, so the widget no longer flashes.
    /// The periodic guard stays as a fallback.
    /// </summary>
    private static void OnTaskbarZOrderChanged(IntPtr hook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint eventThread, uint eventTime)
    {
        // A top-level z-order change is reported against the desktop window (class #32769), not
        // against the window that moved, so accept both that and the taskbar itself. Everything
        // else is a quick reject; the hook is global because any thread can raise the bar.
        if (hwnd != _stripOwner && hwnd != DesktopWindow) return;
        KeepStripAboveTaskbar();
    }

    private static void EnsureTaskbarHook()
    {
        if (_taskbarHook != IntPtr.Zero) return;

        _taskbarHook = Win32.SetWinEventHook(Win32.EVENT_OBJECT_REORDER, Win32.EVENT_OBJECT_REORDER,
            IntPtr.Zero, TaskbarZOrderChanged, 0, 0,
            Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
        if (_taskbarHook == IntPtr.Zero)
            Log.Write("could not hook taskbar z-order changes");
    }

    /// <summary>
    /// Undoes the shell's own taskbar re-layout, checking a few times a second but writing only when
    /// the band really changed.
    ///
    /// Opening or closing the notification area's hidden-icons flyout makes explorer raise
    /// Shell_TrayWnd above the strip *and* expand ReBarWindow32 back to its full height. Measured
    /// timeline for one chevron click: covered at 0.20 s, band back at 865, and still covered at
    /// 0.68 s because the follow tick only runs once a second — the widget vanishes and pops back,
    /// which is the "refresh" users complain about.
    ///
    /// Only two cheap window queries run per tick, and only the taskbar itself is fought: a
    /// fullscreen app covering the strip is legitimate and stays the follow tick's business.
    /// </summary>
    private static void GuardTaskbar()
    {
        if (_strip is null || _band is null || _settings is null) return;
        if (!_strip.IsVisible) return;

        bool bandLost = !_band.IsBandIntact();
        if (bandLost)
        {
            // Do NOT hide the strip when the reservation cannot be re-taken. Hiding is what turned
            // a momentary shell re-layout into a visible 0.6 s disappearance: the log showed
            // "Reserve: degenerate rebar geometry (0,38)-(1920,38) 1920x0" — for one instant the
            // shell reports ReBarWindow32 with zero height, Reserve fails, and the old code took
            // that as a reason to vanish. The band is retried on the next tick anyway, and if the
            // taskbar really did cover the strip the z-order check below puts it back.
            if (RestoreBand())
                _lastTaskbarSignature = TaskbarBand.Probe()?.Signature;
        }

        // RestoreBand no longer re-asserts z-order by itself, and the guard does not repeat the
        // check twice. One hit test decides whether the shell really raised the taskbar above us.
        KeepStripAboveTaskbar();
    }

    // --------------------------------------------------------------- menu

    private static void ShowContextMenu()
    {
        if (_strip is null) return;

        IReadOnlyList<MenuEntry> entries =
        [
            new MenuEntry(Loc.T("Menu.Settings"), CmdSettings),
            new MenuEntry(Loc.T("Menu.Refresh"), CmdRefresh),
            new MenuEntry(string.Empty, null),
            new MenuEntry(Loc.T("Menu.Exit"), CmdExit),
        ];

        Win32.GetCursorPos(out var pt);
        var pos = MenuWindow.ClampToMonitor(pt.X, pt.Y, MenuWindow.WidthPx, MenuWindow.MeasureHeight(entries));

        _menu ??= CreateMenu();
        _menu.ShowMenu(pos.X, pos.Y, entries);
    }

    private static MenuWindow CreateMenu()
    {
        var menu = new MenuWindow();
        if (!menu.Create()) Log.Write("could not create menu window");

        menu.ItemChosen += (_, command) =>
        {
            switch (command)
            {
                case CmdSettings:
                    OpenSettings();
                    break;

                case CmdRefresh:
                    _ = _controller?.RefreshAsync(forceLocate: true);
                    break;

                case CmdExit:
                    Log.Write("exit requested from menu");
                    Win32.PostQuitMessage(0);
                    break;
            }
        };

        return menu;
    }

    // ------------------------------------------------------------ teardown

    /// <summary>
    /// Test hook so the spike can be driven from a script. The quit has to be posted to the UI
    /// thread's queue: <see cref="Win32.PostQuitMessage"/> only affects the calling thread, so
    /// calling it from this worker left the widget running forever.
    /// </summary>
    private static void StartAutoCloseTimer()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("SIMPLEWEATHER_AUTOCLOSE"), out int seconds) || seconds <= 0)
            return;

        uint uiThread = _uiThreadId;
        var thread = new Thread(() =>
        {
            Thread.Sleep(seconds * 1000);
            Log.Write($"autoclose after {seconds}s");
            if (!Win32.PostThreadMessage(uiThread, Win32.WM_QUIT, IntPtr.Zero, IntPtr.Zero))
                Log.Write($"autoclose: PostThreadMessage failed err={System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}");
        })
        { IsBackground = true };

        thread.Start();
    }

    private static void Cleanup()
    {
        _controller?.Dispose();
        _controller = null;

        _settingsWindow?.Dispose();
        _settingsWindow = null;

        _menu?.Dispose();
        _menu = null;

        _flyout?.Dispose();
        _flyout = null;

        _strip?.Dispose();
        _strip = null;
        _stripOwner = IntPtr.Zero;

        if (_taskbarHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_taskbarHook);
            _taskbarHook = IntPtr.Zero;
        }

        if (_hostWindow != IntPtr.Zero)
        {
            _ = Win32.KillTimer(_hostWindow, new IntPtr(WatchTimerId));
            _ = Win32.KillTimer(_hostWindow, new IntPtr(GuardTimerId));
            _ = Win32.DestroyWindow(_hostWindow);
            _hostWindow = IntPtr.Zero;
        }

        _band?.Dispose();
        _band = null;

        Log.Write("=== exit ===");
    }
}
