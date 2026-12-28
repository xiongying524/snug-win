using SnugWin.Core.PhoneScreen;

namespace SnugWin.Windows.Display;

public interface IWindowsPhoneDisplays : IPhoneDisplays, IAsyncDisposable
{
    bool IsDriverReady { get; }
    string DriverDisplayName { get; }
    Task CleanupOrphansAsync(CancellationToken ct = default);
    DateTimeOffset? OnlineAtOf(uint displayId);
    void ObserveActiveMonitors(IReadOnlyList<MonitorSnapshot> active);
}
