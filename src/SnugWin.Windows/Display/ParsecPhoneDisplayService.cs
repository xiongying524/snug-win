using System.Collections.Concurrent;
using System.Diagnostics;
using SnugWin.Core.Persistence;
using SnugWin.Core.PhoneScreen;
using SnugWin.Core.Support;
using SnugWin.Windows.Native;

namespace SnugWin.Windows.Display;

/// <summary>
/// IPhoneDisplays implementation backed by Parsec Virtual Display Driver (Root\Parsec\VDA).
/// Enables full SnugWin functionality (App Library, Touch Mode, Window Fitting, Gestures, UU Remote)
/// on Windows 10 1809 / LTSC 2019 where virtual-display-rs cannot start.
/// </summary>
public sealed class ParsecPhoneDisplayService : IWindowsPhoneDisplays
{
    private sealed record ParsecScreen(
        uint DisplayId,
        int ParsecIndex,
        string DeviceName,
        uint StableId,
        ScreenFit Fit,
        string Name,
        DateTimeOffset OnlineAt,
        IReadOnlyList<int> RegisteredWidths);

    private static readonly TimeSpan OnlineTimeout = TimeSpan.FromSeconds(15);
    private readonly ParsecVddClient _vdd = new();
    private readonly PhoneDisplayTopology _topology = new();
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly ConcurrentDictionary<uint, ParsecScreen> _ready = new();
    private readonly ConcurrentDictionary<string, byte> _observedPhysicalDevices = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _hasObservedPhysicalDisplay;

    public ParsecPhoneDisplayService(SnugPaths? paths = null)
    {
        _ = paths;
        ObservePhysicalDisplays(_topology.Active());
    }

    public bool IsDriverReady => ParsecVddClient.IsDriverAvailable();

    public string DriverDisplayName => "Parsec Virtual Display Driver（Win10 1809 适配）";

    public Task CleanupOrphansAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<uint> CreateAsync(ScreenFit fit, CancellationToken ct = default) => CreateAsync(fit, null, ct);

    public async Task<uint> CreateAsync(ScreenFit fit, string? displayName, CancellationToken ct = default)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsDriverReady)
                throw Failed("未检测到可用的 Parsec Virtual Display Driver");

            uint id = PhoneScreenSpec.CandidateIds.FirstOrDefault(i => !_ready.ContainsKey(i), uint.MaxValue);
            if (id == uint.MaxValue)
                throw Failed("没有可安全使用的虚拟屏编号");

            string name = string.IsNullOrWhiteSpace(displayName) ? PhoneScreenSpec.Name : displayName;
            var screen = await CreateScreenCoreAsync(id, fit, name, ct).ConfigureAwait(false);
            _ready[id] = screen;
            Log.Info($"Parsec 手机屏 #{id}（index={screen.ParsecIndex}, {screen.DeviceName}）已上线并切到 {fit}");
            return id;
        }
        finally
        {
            _changes.Release();
        }
    }

    private async Task<ParsecScreen> CreateScreenCoreAsync(uint displayId, ScreenFit fit, string name, CancellationToken ct)
    {
        var registeredWidths = PickRegisteredWidths(fit);
        var requiredModes = registeredWidths.Select(fit.PixelSize).Distinct().ToList();

        // Update registry slots 1..4 if this fit's resolutions aren't registered yet.
        // Only restart adapter when no other SnugWin Parsec screens are active (or caller retired them).
        bool needRestart = ParsecVddClient.SyncRegistryModes(requiredModes, hz: 60);
        if (needRestart)
        {
            if (_ready.IsEmpty)
            {
                if (!await _vdd.RestartAdapterAsync(ct).ConfigureAwait(false))
                    throw Failed("重启 Parsec 虚拟显卡以加载新分辨率失败");
            }
            else
            {
                Log.Warn("已有活动 Parsec 虚拟屏，跳过驱动重启，将使用现有已注册分辨率");
            }
        }

        if (!_vdd.EnsureOpen())
            throw Failed("无法打开 Parsec Virtual Display Driver 设备句柄");

        var beforeDevices = ActiveDisplays()
            .Select(m => m.DeviceName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int? parsecIndex = _vdd.AddDisplay();
        if (parsecIndex is null)
            throw Failed("Parsec VDD 添加虚拟显示器失败");

        try
        {
            var (basePxW, basePxH) = fit.PixelSize(fit.BaseWidth);
            var attachTimer = Stopwatch.StartNew();
            var sinceAttach = Stopwatch.StartNew();
            bool triedAttach = false;

            MonitorSnapshot? arrived = await PollAsync(() =>
            {
                var active = ActiveDisplays();
                var found = active.FirstOrDefault(m =>
                    IsParsecMonitor(m)
                    && !m.IsPrimary
                    && m.HasDedicatedTarget
                    && !beforeDevices.Contains(m.DeviceName));
                if (found is not null) return found;

                // If Windows recalled a "Second screen only" topology for this display combo,
                // Parsec temporarily steals Primary and detaches the real monitor; switch back to Extend immediately.
                bool parsecStolePrimary = active.Any(m => IsParsecMonitor(m) && m.IsPrimary);
                if (parsecStolePrimary && (!triedAttach || sinceAttach.ElapsedMilliseconds >= 1500))
                {
                    triedAttach = true;
                    sinceAttach.Restart();
                    int err = Win32.SetDisplayConfig(0, [], 0, [], Win32.SDC_TOPOLOGY_EXTEND | Win32.SDC_APPLY);
                    Log.Info($"检测到 Parsec 虚拟屏独占主屏，已自动切换回扩展模式（SetDisplayConfig={err}）");
                    return null;
                }

                // In single-monitor mode or when Windows remembers the virtual display as detached,
                // explicitly attach the newly arrived Parsec target path to the desktop (Extend).
                if (attachTimer.ElapsedMilliseconds >= 1200 && (!triedAttach || sinceAttach.ElapsedMilliseconds >= 2000))
                {
                    triedAttach = true;
                    sinceAttach.Restart();
                    string? attached = DisplayConfigService.TryAttachParsecDisplay(basePxW, basePxH);
                    if (attached is not null)
                        Log.Info($"已通过 CCD 主动挂载 Parsec 虚拟屏 {attached}（{basePxW}x{basePxH}）");
                }
                return null;
            }, OnlineTimeout, ct).ConfigureAwait(false);

            if (arrived is null)
            {
                Log.Warn($"Parsec 手机屏 #{displayId}（index={parsecIndex.Value}）上线超时");
                throw new PhoneScreenException(PhoneScreenErrorKind.NeverOnline);
            }

            // Determine which widths from `fit` are actually supported by this Parsec monitor.
            IReadOnlyList<int> supportedWidths = registeredWidths
                .Where(w =>
                {
                    var (pw, ph) = fit.PixelSize(w);
                    return DisplayConfigService.HasDisplayMode(arrived.DeviceName, pw, ph);
                })
                .ToList();
            if (supportedWidths.Count == 0)
                supportedWidths = registeredWidths;

            var screen = new ParsecScreen(
                displayId,
                parsecIndex.Value,
                arrived.DeviceName,
                arrived.StableId,
                fit,
                name,
                DateTimeOffset.Now,
                supportedWidths);

            await ApplyWidthCoreAsync(screen, fit.BaseWidth, ct).ConfigureAwait(false);

            var latest = Online(screen);
            if (latest is not null)
                screen = screen with { DeviceName = latest.DeviceName, StableId = latest.StableId };

            return screen;
        }
        catch
        {
            _vdd.RemoveDisplay(parsecIndex.Value);
            throw;
        }
    }

    public async Task<bool> ReshapeAsync(uint displayId, ScreenFit fit, CancellationToken ct = default)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_ready.TryGetValue(displayId, out var old)) return false;
            var mon = Online(old);
            var (pw, ph) = fit.PixelSize(fit.BaseWidth);

            if (mon is not null && DisplayConfigService.HasDisplayMode(mon.DeviceName, pw, ph))
            {
                var supported = PickRegisteredWidths(fit)
                    .Where(w =>
                    {
                        var (rw, rh) = fit.PixelSize(w);
                        return DisplayConfigService.HasDisplayMode(mon.DeviceName, rw, rh);
                    })
                    .ToList();
                if (supported.Count == 0) supported = [fit.BaseWidth];
                var updated = old with { Fit = fit, RegisteredWidths = supported };
                await ApplyWidthCoreAsync(updated, fit.BaseWidth, ct).ConfigureAwait(false);
                _ready[displayId] = updated;
                return true;
            }

            // Need new custom modes in Parsec registry -> retire old, sync, restart, recreate.
            _ready.TryRemove(displayId, out _);
            _vdd.RemoveDisplay(old.ParsecIndex);
            await WaitGoneAsync(old.DeviceName, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

            var next = await CreateScreenCoreAsync(displayId, fit, old.Name, ct).ConfigureAwait(false);
            _ready[displayId] = next;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn($"Parsec 手机屏 #{displayId} 换比例失败：{ex.Message}");
            return false;
        }
        finally
        {
            _changes.Release();
        }
    }

    public async Task<bool> RetireAsync(uint displayId, CancellationToken ct = default)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_ready.TryRemove(displayId, out var screen)) return false;
            var active = ActiveDisplays();
            if (active.Any(m => m.DeviceName.Equals(screen.DeviceName, StringComparison.OrdinalIgnoreCase)
                                && (m.IsPrimary || active.Count == 1)))
            {
                Log.Warn($"拒绝移除 Parsec 手机屏 #{displayId}：当前为唯一活动输出或主显示器");
                _ready[displayId] = screen;
                return false;
            }

            _vdd.RemoveDisplay(screen.ParsecIndex);
            await WaitGoneAsync(screen.DeviceName, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
            _topology.RestoreCursorIfStranded();
            return true;
        }
        finally
        {
            _changes.Release();
        }
    }

    public ScreenFit? FitOf(uint displayId) => Confirmed(displayId)?.Fit;

    public DateTimeOffset? OnlineAtOf(uint displayId) =>
        _ready.TryGetValue(displayId, out var screen) ? screen.OnlineAt : null;

    public bool IsOnline(uint displayId) =>
        _ready.TryGetValue(displayId, out var screen) && Online(screen) is not null;

    public bool IsAttachedToDesktop(uint displayId) => IsOnline(displayId);

    public void ObserveActiveMonitors(IReadOnlyList<MonitorSnapshot> active) => ObservePhysicalDisplays(active);

    public bool IsRemoteExclusiveDisplayActive()
    {
        var active = ActiveDisplays();
        if (!_hasObservedPhysicalDisplay) return false;
        bool uuActive = active.Any(m =>
            m.DeviceString.Contains("GameViewer Virtual Display Adapter", StringComparison.OrdinalIgnoreCase)
            || m.AdapterHardwareId.Contains("GameViewer", StringComparison.OrdinalIgnoreCase));
        if (!uuActive) return false;
        bool realStillHere = active.Any(m => !IsVirtualDisplayAdapter(m));
        return !realStillHere;
    }

    public async Task<bool> TryReactivateAsync(uint displayId, int width, CancellationToken ct = default)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_ready.TryGetValue(displayId, out var screen)) return false;
            if (IsRemoteExclusiveDisplayActive()) return false;
            if (Online(screen) is not null)
            {
                await ApplyWidthCoreAsync(screen, width, ct).ConfigureAwait(false);
                return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn($"Parsec 手机屏 #{displayId} 恢复失败：{ex.Message}");
            return false;
        }
        finally
        {
            _changes.Release();
        }
    }

    public async Task SetWidthAsync(uint displayId, int width, CancellationToken ct = default)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_ready.TryGetValue(displayId, out var screen))
                throw Failed($"手机屏 #{displayId} 未就绪");
            await ApplyWidthCoreAsync(screen, width, ct).ConfigureAwait(false);
        }
        finally
        {
            _changes.Release();
        }
    }

    private async Task ApplyWidthCoreAsync(ParsecScreen screen, int requestedWidth, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = Online(screen) ?? throw Failed($"未找到活动的 Parsec 手机屏 #{screen.DisplayId}");
        int actualWidth = ResolveRegisteredWidth(screen.RegisteredWidths, screen.Fit.BaseWidth, requestedWidth);
        var (w, h) = screen.Fit.PixelSize(actualWidth);

        bool Sized(MonitorSnapshot? m) =>
            m is not null && m.Mode.Width == w && m.Mode.Height == h && Math.Abs(m.Mode.RefreshRate - 60.0) < 2.0;

        MonitorSnapshot? ReadSize() => Online(screen) is { } m && Sized(m) ? m : null;

        if (!Sized(current))
        {
            if (!DisplayConfigService.SetResolution(current.DeviceName, w, h, 60))
                throw Failed($"Parsec 手机屏 #{screen.DisplayId} 切换 {w}x{h} @ 60Hz 失败");
            current = await PollAsync(ReadSize, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false)
                ?? throw Failed($"未确认 Parsec 手机屏已切换 {w}x{h} @ 60Hz");
        }

        // Apply DPI scale (best effort on Windows 10 1809; log warning if unsupported rather than failing screen creation)
        int requestedDpi = screen.Fit.TargetDpiPercent(actualWidth);
        if (current.DpiRange is null)
        {
            current = await PollAsync(() => ReadSize() is { DpiRange: not null } m ? m : null, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false)
                ?? current;
        }
        if (current.DpiRange is not null && current.ResolveDpiScalePercent(requestedDpi) is { } dpi)
        {
            if (dpi != requestedDpi)
                Log.Info($"Parsec 手机屏 #{screen.DisplayId} 请求 {requestedDpi}% 缩放，最接近的支持档位为 {dpi}%");
            if (current.Mode.DpiScalePercent != dpi)
            {
                if (DisplayConfigService.SetDpiScalePercent(current.AdapterId, current.SourceId, dpi))
                {
                    await PollAsync(() => ReadSize() is { } m && m.Mode.DpiScalePercent == dpi ? m : null,
                        TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                }
                else
                {
                    Log.Warn($"Parsec 手机屏 #{screen.DisplayId} 设置 {dpi}% 缩放未生效，继续使用当前缩放");
                }
            }
        }
    }

    public int? WidthOf(uint displayId) => Confirmed(displayId)?.Width;

    public bool NeedsScaleRestore(uint displayId, int width)
    {
        if (!_ready.TryGetValue(displayId, out var screen) || Online(screen) is not { } mon)
            return false;
        int actualWidth = ResolveRegisteredWidth(screen.RegisteredWidths, screen.Fit.BaseWidth, width);
        var (pw, ph) = screen.Fit.PixelSize(actualWidth);
        if (mon.Mode.Width != pw || mon.Mode.Height != ph)
            return false;
        int? expected = mon.ResolveDpiScalePercent(screen.Fit.TargetDpiPercent(actualWidth));
        return expected is not null && mon.Mode.DpiScalePercent != expected;
    }

    public RectD? BoundsOf(uint displayId) => Confirmed(displayId)?.Monitor.Bounds;

    public RectD? WindowAreaOf(uint displayId) =>
        Confirmed(displayId) is { } screen
            ? WindowArea(screen, withHomeBar: screen.Fit.Kind != DeviceKind.Computer)
            : null;

    public RectD? WindowAreaOf(uint displayId, bool withHomeBar) =>
        Confirmed(displayId) is { } screen
            ? WindowArea(screen, withHomeBar)
            : null;

    public RectD? HomeBarAreaOf(uint displayId)
    {
        if (Confirmed(displayId) is not { } screen) return null;
        var work = screen.Monitor.WorkArea;
        var area = WindowArea(screen, withHomeBar: true);
        return new RectD(work.X, area.MaxY, work.Width, Math.Max(28, work.MaxY - area.MaxY));
    }

    private static RectD WindowArea((MonitorSnapshot Monitor, ScreenFit Fit, int Width) screen, bool withHomeBar)
    {
        var work = screen.Monitor.WorkArea;
        if (!withHomeBar) return work;
        double scale = Math.Max(1.0, screen.Monitor.Mode.Width / (double)screen.Width);
        double bar = Math.Round(ScreenFit.HomeBarHeight(screen.Fit.Size(screen.Width)) * scale);
        return new(work.X, work.Y, work.Width, Math.Max(100, work.Height - bar));
    }

    public RectD? MainArea()
    {
        var others = ActiveDisplays().Where(m => !IsParsecMonitor(m)).ToList();
        return (others.FirstOrDefault(m => m.IsPrimary) ?? others.FirstOrDefault())?.WorkArea;
    }

    public IReadOnlyList<OtherDisplay> OtherDisplays() =>
        ActiveDisplays()
            .Where(PhoneDisplayTopology.IsRestorable)
            .Select(m => new OtherDisplay(m.StableId, m.DeviceName, m.FriendlyName, m.Mode, Bounds: m.Bounds))
            .ToList();

    public IReadOnlyList<RectD> ActiveSnugBounds() =>
        _ready.Values
            .Select(s => Online(s)?.Bounds)
            .Where(b => b is not null)
            .Select(b => b!.Value)
            .ToList();

    public IReadOnlyDictionary<uint, RectD> ActiveSnugDisplayBounds()
    {
        var map = new Dictionary<uint, RectD>();
        foreach (var (id, screen) in _ready)
        {
            if (Online(screen)?.Bounds is { } bounds)
                map[id] = bounds;
        }
        return map;
    }

    public Task<bool> PlaceDisplaysAsync(IReadOnlyDictionary<uint, PointD> origins, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (origins.Count == 0) return Task.FromResult(false);
        var restorableById = ActiveDisplays()
            .Where(PhoneDisplayTopology.IsRestorable)
            .GroupBy(m => m.StableId)
            .ToDictionary(g => g.Key, g => g.First().DeviceName);

        var devicePositions = new Dictionary<string, Win32.POINT>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, origin) in origins)
        {
            bool physical = restorableById.TryGetValue(id, out var deviceName);
            if (_ready.TryGetValue(id, out var screen))
            {
                if (physical || Online(screen) is not { } monitor)
                    return Task.FromResult(false);
                deviceName = monitor.DeviceName;
            }
            if (deviceName is null) return Task.FromResult(false);
            devicePositions[deviceName] = new Win32.POINT
            {
                X = (int)Math.Round(origin.X),
                Y = (int)Math.Round(origin.Y)
            };
        }
        return Task.FromResult(devicePositions.Count == origins.Count && _topology.Place(devicePositions));
    }

    public Task SetModeAsync(uint displayId, DisplayModeInfo mode, bool permanently, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        MonitorSnapshot? Other() => ActiveDisplays().FirstOrDefault(m => m.StableId == displayId && PhoneDisplayTopology.IsRestorable(m));
        if (Other() is not { } target) return Task.CompletedTask;
        if (target.Mode.Width != mode.Width || target.Mode.Height != mode.Height || Math.Abs(target.Mode.RefreshRate - mode.RefreshRate) >= 1.0)
            DisplayConfigService.SetResolution(target.DeviceName, mode.Width, mode.Height, mode.RefreshRate);
        if (Other() is { } after && mode.DpiScalePercent is { } wantDpi && after.Mode.DpiScalePercent != wantDpi)
            DisplayConfigService.SetDpiScalePercent(after.AdapterId, after.SourceId, wantDpi);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var (_, screen) in _ready.ToArray())
        {
            try { _vdd.RemoveDisplay(screen.ParsecIndex); }
            catch { /* best effort on shutdown */ }
        }
        _ready.Clear();
        _vdd.Dispose();
        return ValueTask.CompletedTask;
    }

    private (MonitorSnapshot Monitor, ScreenFit Fit, int Width)? Confirmed(uint id)
    {
        if (!_ready.TryGetValue(id, out var screen) || Online(screen) is not { } mon) return null;
        int? width = WidthIn(screen.Fit, mon);
        if (width is null && screen.RegisteredWidths.Count > 0)
            width = screen.RegisteredWidths[0];
        return width is { } w ? (mon, screen.Fit, w) : null;
    }

    private static int? WidthIn(ScreenFit fit, MonitorSnapshot mon)
    {
        foreach (int width in fit.Widths)
        {
            if (fit.PixelSize(width) == (mon.Mode.Width, mon.Mode.Height))
                return width;
        }
        return null;
    }

    private MonitorSnapshot? Online(ParsecScreen screen)
    {
        var active = ActiveDisplays();
        var mon = active.FirstOrDefault(m =>
            IsParsecMonitor(m) && !m.IsPrimary && m.HasDedicatedTarget
            && (m.DeviceName.Equals(screen.DeviceName, StringComparison.OrdinalIgnoreCase) || m.StableId == screen.StableId));
        return mon;
    }

    private IReadOnlyList<MonitorSnapshot> ActiveDisplays()
    {
        var active = _topology.Active();
        ObservePhysicalDisplays(active);
        return active;
    }

    private void ObservePhysicalDisplays(IReadOnlyList<MonitorSnapshot> active)
    {
        foreach (var monitor in active)
        {
            if (monitor.HasCompleteMetadata
                && !string.IsNullOrWhiteSpace(monitor.DeviceName)
                && monitor.AdapterHardwareId.Length > 0
                && !IsVirtualDisplayAdapter(monitor))
            {
                _observedPhysicalDevices.TryAdd(monitor.DeviceName, 0);
                _hasObservedPhysicalDisplay = true;
            }
        }
    }

    private static bool IsParsecMonitor(MonitorSnapshot m) =>
        m.AdapterHardwareId.Equals(ParsecVddClient.AdapterHardwareId, StringComparison.OrdinalIgnoreCase)
        || m.DeviceString.Contains("Parsec Virtual Display", StringComparison.OrdinalIgnoreCase);

    private static bool IsVirtualDisplayAdapter(MonitorSnapshot m) =>
        m.Cherry is not null
        || IsParsecMonitor(m)
        || m.DeviceString.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
        || m.DeviceString.Contains("VirtuDisplay", StringComparison.OrdinalIgnoreCase)
        || m.AdapterHardwareId.StartsWith(@"Root\", StringComparison.OrdinalIgnoreCase)
        || m.AdapterHardwareId.Equals("usbmmidd", StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<int> PickRegisteredWidths(ScreenFit fit)
    {
        var widths = fit.Widths;
        if (widths.Count <= 4)
            return widths.Distinct().ToList();

        // Pick BaseWidth + 3 spread steps up to the widest ladder step (fits Parsec VDD's 4 custom slots).
        var picked = new List<int> { fit.BaseWidth };
        int baseIdx = 0;
        for (int i = 0; i < widths.Count; i++)
        {
            if (widths[i] == fit.BaseWidth) { baseIdx = i; break; }
        }
        int span = widths.Count - 1 - baseIdx;
        if (span > 0)
        {
            int[] indices =
            [
                baseIdx + Math.Max(1, span / 3),
                baseIdx + Math.Max(2, (span * 2) / 3),
                widths.Count - 1
            ];
            foreach (int idx in indices)
            {
                if (idx >= 0 && idx < widths.Count && !picked.Contains(widths[idx]))
                    picked.Add(widths[idx]);
            }
        }
        return picked
            .GroupBy(fit.PixelSize)
            .Select(g => g.First())
            .Take(4)
            .OrderBy(w => w)
            .ToList();
    }

    internal static int ResolveRegisteredWidth(IReadOnlyList<int> registeredWidths, int fallbackWidth, int requestedWidth)
    {
        if (registeredWidths.Count == 0) return fallbackWidth;
        foreach (int w in registeredWidths)
        {
            if (w >= requestedWidth) return w;
        }
        return registeredWidths[^1];
    }

    private async Task WaitGoneAsync(string deviceName, TimeSpan timeout, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (!ActiveDisplays().Any(m => m.DeviceName.Equals(deviceName, StringComparison.OrdinalIgnoreCase)))
                return;
            await Task.Delay(150, ct).ConfigureAwait(false);
        }
    }

    private static PhoneScreenException Failed(string detail, bool isSafetyAbort = false) =>
        new(PhoneScreenErrorKind.CreateFailed, detail, isSafetyAbort);

    private static async Task<T?> PollAsync<T>(Func<T?> read, TimeSpan timeout, CancellationToken ct) where T : class
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (read() is { } result) return result;
            var remaining = timeout - timer.Elapsed;
            if (remaining <= TimeSpan.Zero) return null;
            await Task.Delay(remaining.TotalMilliseconds < 100 ? remaining : TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
        }
    }
}
