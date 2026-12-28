using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using SnugWin.Core.Support;

namespace SnugWin.Windows.Display;

/// <summary>
/// Minimal, self-contained IOCTL client for Parsec Virtual Display Driver (Root\Parsec\VDA).
/// Compatible with Windows 10 1809+ (including LTSC 2019).
/// </summary>
public sealed class ParsecVddClient : IDisposable
{
    public const string AdapterHardwareId = @"Root\Parsec\VDA";
    public const string AdapterName = "Parsec Virtual Display Adapter";
    private const string AdapterInterfaceGuid = "{00b41627-04c4-429e-a26e-0265cf50c8fa}";
    private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string RegistryBasePath = @"SOFTWARE\Parsec\vdd";

    private const uint IOCTL_ADD = 0x22E004;
    private const uint IOCTL_REMOVE = 0x22A008;
    private const uint IOCTL_UPDATE = 0x22A00C;
    private const uint IOCTL_VERSION = 0x22E010;
    private const int AddRemoveTimeoutMs = 6000;

    private readonly object _gate = new();
    private IntPtr _handle = IntPtr.Zero;
    private System.Threading.Timer? _heartbeat;
    private bool _disposed;

    public static unsafe bool IsDriverAvailable()
    {
        try
        {
            if (TryFindAdapterDevInst(out uint devInst))
            {
                uint status = 0, problem = 0;
                if (Native.CM_Get_DevNode_Status(&status, &problem, devInst, 0) == Native.CR_SUCCESS
                    && (status & (Native.DN_DRIVER_LOADED | Native.DN_STARTED)) != 0
                    && (status & Native.DN_HAS_PROBLEM) == 0)
                {
                    return true;
                }
            }
            if (TryOpenRawHandle(out IntPtr h))
            {
                Native.CloseHandle(h);
                return true;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"检测 Parsec VDD 驱动异常：{ex.Message}");
        }
        return false;
    }

    public unsafe bool EnsureOpen()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (IsValidHandle(_handle)) return true;
            if (!TryOpenRawHandle(out IntPtr h)) return false;
            _handle = h;
            SendIoControl(_handle, IOCTL_UPDATE, null, null, 1000);
            _heartbeat?.Dispose();
            _heartbeat = new System.Threading.Timer(_ => SendHeartbeat(), null, 250, 250);
            Log.Info("已打开 Parsec Virtual Display Driver 句柄并启动心跳");
            return true;
        }
    }

    public void CloseHandle()
    {
        lock (_gate)
        {
            _heartbeat?.Dispose();
            _heartbeat = null;
            if (IsValidHandle(_handle))
            {
                Native.CloseHandle(_handle);
                _handle = IntPtr.Zero;
            }
        }
    }

    public unsafe int? AddDisplay()
    {
        lock (_gate)
        {
            if (!EnsureOpen()) return null;
            int index = -1;
            if (!SendIoControl(_handle, IOCTL_ADD, null, &index, AddRemoveTimeoutMs))
            {
                Log.Warn("Parsec VDD IOCTL_ADD 失败");
                return null;
            }
            SendIoControl(_handle, IOCTL_UPDATE, null, null, 1000);
            Log.Info($"Parsec VDD 已添加虚拟屏 index={index}");
            return index;
        }
    }

    public unsafe bool RemoveDisplay(int index)
    {
        lock (_gate)
        {
            if (!IsValidHandle(_handle)) return false;
            byte[] input = new byte[2];
            input[1] = (byte)(index & 0xFF);
            bool ok = SendIoControl(_handle, IOCTL_REMOVE, input, null, AddRemoveTimeoutMs);
            SendIoControl(_handle, IOCTL_UPDATE, null, null, 1000);
            Log.Info($"Parsec VDD 移除虚拟屏 index={index} -> {(ok ? "成功" : "失败")}");
            return ok;
        }
    }

    private unsafe void SendHeartbeat()
    {
        lock (_gate)
        {
            if (_disposed || !IsValidHandle(_handle)) return;
            SendIoControl(_handle, IOCTL_UPDATE, null, null, 500);
        }
    }

    /// <summary>
    /// Ensures the requested (Width, Height) modes (up to 4, stored in slots 1..4 so slot 0 stays intact)
    /// are present in HKLM\SOFTWARE\Parsec\vdd. Returns true if the registry was modified and an adapter restart is required.
    /// </summary>
    public static bool SyncRegistryModes(IReadOnlyList<(int Width, int Height)> requiredModes, int hz = 60)
    {
        var desired = requiredModes
            .Where(m => m.Width > 0 && m.Height > 0)
            .Distinct()
            .Take(4)
            .ToList();
        if (desired.Count == 0) return false;

        var existing = ReadRegistryModes();
        if (desired.All(m => existing.Contains((m.Width, m.Height, hz))))
            return false;

        using var baseKey = Registry.LocalMachine.CreateSubKey(RegistryBasePath, writable: true)
            ?? throw new InvalidOperationException($@"无法写入注册表 HKLM\{RegistryBasePath}（需要管理员权限）");

        // Keep slot 0 intact (e.g. 1920x1080@60); write SnugWin modes to slots 1..4.
        for (int i = 0; i < 4; i++)
        {
            string slotName = (i + 1).ToString();
            if (i < desired.Count)
            {
                using var slotKey = baseKey.CreateSubKey(slotName, writable: true);
                if (slotKey is not null)
                {
                    slotKey.SetValue("width", desired[i].Width, RegistryValueKind.DWord);
                    slotKey.SetValue("height", desired[i].Height, RegistryValueKind.DWord);
                    slotKey.SetValue("hz", hz, RegistryValueKind.DWord);
                }
            }
        }

        Log.Info($"已更新 Parsec VDD 自定义分辨率槽位：{string.Join(", ", desired.Select(m => $"{m.Width}x{m.Height}@{hz}Hz"))}");
        return true;
    }

    public static HashSet<(int Width, int Height, int Hz)> ReadRegistryModes()
    {
        var set = new HashSet<(int, int, int)>();
        try
        {
            using var baseKey = Registry.LocalMachine.OpenSubKey(RegistryBasePath, writable: false);
            if (baseKey is null) return set;
            for (int i = 0; i < 5; i++)
            {
                using var sub = baseKey.OpenSubKey(i.ToString(), writable: false);
                if (sub is null) continue;
                if (sub.GetValue("width") is int w && sub.GetValue("height") is int h)
                {
                    int hz = sub.GetValue("hz") is int r && r > 0 ? r : 60;
                    set.Add((w, h, hz));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"读取 Parsec VDD 注册表失败：{ex.Message}");
        }
        return set;
    }

    public async Task<bool> RestartAdapterAsync(CancellationToken ct = default)
    {
        CloseHandle();
        Log.Info("正在重启 Parsec Virtual Display Adapter 以加载新的自定义分辨率...");

        bool restarted = false;
        if (TryFindAdapterDevInst(out uint devInst))
        {
            uint r1 = Native.CM_Disable_DevNode(devInst, 0);
            if (r1 == Native.CR_SUCCESS)
            {
                await Task.Delay(1500, ct).ConfigureAwait(false);
                uint r2 = Native.CM_Enable_DevNode(devInst, 0);
                if (r2 == Native.CR_SUCCESS)
                {
                    restarted = true;
                }
                else
                {
                    Log.Warn($"CM_Enable_DevNode 返回 {r2}");
                }
            }
            else
            {
                Log.Warn($"CM_Disable_DevNode 返回 {r1}，改用 PowerShell 重启适配器");
            }
        }

        if (!restarted)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -Command \"$d = Get-PnpDevice -Class Display | Where-Object { $_.FriendlyName -like '*Parsec Virtual Display*' } | Select-Object -First 1; if ($d) { Disable-PnpDevice -InstanceId $d.InstanceId -Confirm:$false; Start-Sleep -Seconds 2; Enable-PnpDevice -InstanceId $d.InstanceId -Confirm:$false }\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using var proc = Process.Start(psi);
                if (proc is not null)
                    await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"PowerShell 重启 Parsec 适配器失败：{ex.Message}");
            }
        }

        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            ct.ThrowIfCancellationRequested();
            if (EnsureOpen())
            {
                Log.Info("Parsec Virtual Display Adapter 重启完成并重新就绪");
                return true;
            }
            await Task.Delay(300, ct).ConfigureAwait(false);
        }

        Log.Warn("重启 Parsec Virtual Display Adapter 后未能重新打开设备句柄");
        return false;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _heartbeat?.Dispose();
            _heartbeat = null;
            if (IsValidHandle(_handle))
            {
                Native.CloseHandle(_handle);
                _handle = IntPtr.Zero;
            }
        }
    }

    private static bool IsValidHandle(IntPtr h) => h != IntPtr.Zero && h != (IntPtr)(-1);

    private static unsafe bool TryFindAdapterDevInst(out uint devInst)
    {
        devInst = 0;
        var guid = Guid.Parse(DisplayClassGuid);
        IntPtr devInfo = Native.SetupDiGetClassDevsA(ref guid, null, null, Native.DIGCF_PRESENT);
        if (!IsValidHandle(devInfo)) return false;

        try
        {
            const int bufSize = 512;
            byte* hwidBuf = stackalloc byte[bufSize];
            var devInfoData = new Native.SP_DEVINFO_DATA { cbSize = sizeof(Native.SP_DEVINFO_DATA) };

            for (uint index = 0; Native.SetupDiEnumDeviceInfo(devInfo, index, &devInfoData); index++)
            {
                uint regType = 0;
                if (Native.SetupDiGetDeviceRegistryPropertyA(devInfo, &devInfoData,
                    Native.SPDRP_HARDWAREID, &regType, hwidBuf, bufSize, null))
                {
                    if (regType == Native.REG_SZ || regType == Native.REG_MULTI_SZ)
                    {
                        int len = Native.lstrlenA(hwidBuf);
                        if (len > 0)
                        {
                            string? id = Marshal.PtrToStringAnsi((IntPtr)hwidBuf, len);
                            if (string.Equals(id, AdapterHardwareId, StringComparison.OrdinalIgnoreCase))
                            {
                                devInst = devInfoData.DevInst;
                                return true;
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            Native.SetupDiDestroyDeviceInfoList(devInfo);
        }
        return false;
    }

    private static unsafe bool TryOpenRawHandle(out IntPtr handle)
    {
        handle = IntPtr.Zero;
        var interfaceGuid = Guid.Parse(AdapterInterfaceGuid);
        IntPtr devInfo = Native.SetupDiGetClassDevsA(ref interfaceGuid, null, null,
            Native.DIGCF_PRESENT | Native.DIGCF_DEVICEINTERFACE);
        if (!IsValidHandle(devInfo)) return false;

        try
        {
            var devInterface = new Native.SP_DEVICE_INTERFACE_DATA { cbSize = sizeof(Native.SP_DEVICE_INTERFACE_DATA) };
            for (uint i = 0; Native.SetupDiEnumDeviceInterfaces(devInfo, null, ref interfaceGuid, i, &devInterface); i++)
            {
                int detailSize = 0;
                Native.SetupDiGetDeviceInterfaceDetailA(devInfo, &devInterface, null, 0, &detailSize, null);
                if (detailSize <= 0) continue;

                var detail = (Native.SP_DEVICE_INTERFACE_DETAIL_DATA_A*)Marshal.AllocHGlobal(detailSize);
                try
                {
                    detail->cbSize = IntPtr.Size == 8 ? 8 : 5;
                    if (Native.SetupDiGetDeviceInterfaceDetailA(devInfo, &devInterface, detail, detailSize, &detailSize, null))
                    {
                        handle = Native.CreateFileA(
                            &detail->DevicePath,
                            Native.GENERIC_READ | Native.GENERIC_WRITE,
                            Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                            null,
                            Native.OPEN_EXISTING,
                            Native.FILE_ATTRIBUTE_NORMAL | Native.FILE_FLAG_NO_BUFFERING | Native.FILE_FLAG_OVERLAPPED | Native.FILE_FLAG_WRITE_THROUGH,
                            null);
                        if (IsValidHandle(handle))
                            return true;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal((IntPtr)detail);
                }
            }
        }
        finally
        {
            Native.SetupDiDestroyDeviceInfoList(devInfo);
        }
        handle = IntPtr.Zero;
        return false;
    }

    private static unsafe bool SendIoControl(IntPtr handle, uint code, byte[]? input, int* result, int timeoutMs)
    {
        if (!IsValidHandle(handle)) return false;
        byte[] inBuf = new byte[32];
        if (input is not null && input.Length > 0)
            Array.Copy(input, inBuf, Math.Min(input.Length, inBuf.Length));

        var overlapped = new Native.OVERLAPPED();
        overlapped.hEvent = Native.CreateEventW(null, false, false, null);
        if (overlapped.hEvent == IntPtr.Zero) return false;

        try
        {
            fixed (byte* buffer = inBuf)
            {
                int outLen = result != null ? sizeof(int) : 0;
                Native.DeviceIoControl(handle, code, buffer, inBuf.Length, result, outLen, null, ref overlapped);
                bool success = Native.GetOverlappedResultEx(handle, ref overlapped, out _, timeoutMs, false);
                if (!success)
                {
                    Native.CancelIoEx(handle, ref overlapped);
                    Native.GetOverlappedResult(handle, ref overlapped, out _, true);
                }
                return success;
            }
        }
        finally
        {
            Native.CloseHandle(overlapped.hEvent);
        }
    }

    private static unsafe class Native
    {
        public const uint GENERIC_READ = 0x80000000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint FILE_SHARE_READ = 0x1;
        public const uint FILE_SHARE_WRITE = 0x2;
        public const uint OPEN_EXISTING = 3;
        public const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
        public const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
        public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        public const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;
        public const uint DIGCF_PRESENT = 0x2;
        public const uint DIGCF_DEVICEINTERFACE = 0x10;
        public const uint SPDRP_HARDWAREID = 0x1;
        public const uint REG_SZ = 1;
        public const uint REG_MULTI_SZ = 7;
        public const uint CR_SUCCESS = 0;
        public const uint DN_DRIVER_LOADED = 0x00000002;
        public const uint DN_STARTED = 0x00000008;
        public const uint DN_HAS_PROBLEM = 0x00000400;

        [StructLayout(LayoutKind.Sequential)]
        public struct OVERLAPPED
        {
            public IntPtr Internal;
            public IntPtr InternalHigh;
            public IntPtr Pointer;
            public IntPtr hEvent;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            private IntPtr _reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVINFO_DATA
        {
            public int cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            private IntPtr _reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DETAIL_DATA_A
        {
            public int cbSize;
            public byte DevicePath;
        }

        [DllImport("kernel32.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int lstrlenA(byte* lpString);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr CreateFileA(
            byte* lpFileName, uint dwDesiredAccess, uint dwShareMode,
            void* lpSecurityAttributes, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, void* hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeviceIoControl(
            IntPtr device, uint code, void* lpInBuffer, int nInBufferSize,
            void* lpOutBuffer, int nOutBufferSize, void* lpBytesReturned,
            ref OVERLAPPED lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetOverlappedResultEx(
            IntPtr handle, ref OVERLAPPED lpOverlapped, out uint lpNumberOfBytesTransferred,
            int dwMilliseconds, [MarshalAs(UnmanagedType.Bool)] bool bAlertable);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CancelIoEx(IntPtr handle, ref OVERLAPPED lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetOverlappedResult(
            IntPtr handle, ref OVERLAPPED lpOverlapped, out uint lpNumberOfBytesTransferred,
            [MarshalAs(UnmanagedType.Bool)] bool bWait);

        [DllImport("kernel32.dll", EntryPoint = "CreateEventW", CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateEventW(void* lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevsA(ref Guid classGuid, void* enumerator, void* hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiEnumDeviceInterfaces(
            IntPtr deviceInfoSet, SP_DEVINFO_DATA* deviceInfoData,
            ref Guid interfaceClassGuid, uint memberIndex, SP_DEVICE_INTERFACE_DATA* deviceInterfaceData);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiGetDeviceInterfaceDetailA(
            IntPtr deviceInfoSet, SP_DEVICE_INTERFACE_DATA* deviceInterfaceData,
            void* deviceInterfaceDetailData, int deviceInterfaceDetailDataSize,
            int* requiredSize, SP_DEVINFO_DATA* deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, SP_DEVINFO_DATA* deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiGetDeviceRegistryPropertyA(
            IntPtr deviceInfoSet, SP_DEVINFO_DATA* deviceInfoData, uint property,
            uint* propertyRegDataType, void* propertyBuffer, int propertyBufferSize, int* requiredSize);

        [DllImport("CfgMgr32.dll")]
        public static extern uint CM_Get_DevNode_Status(uint* pulStatus, uint* pulProblemNumber, uint dnDevInst, uint ulFlags);

        [DllImport("CfgMgr32.dll")]
        public static extern uint CM_Disable_DevNode(uint dnDevInst, uint ulFlags);

        [DllImport("CfgMgr32.dll")]
        public static extern uint CM_Enable_DevNode(uint dnDevInst, uint ulFlags);
    }
}
