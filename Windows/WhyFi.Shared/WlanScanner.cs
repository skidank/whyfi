using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace WhyFi;

public enum ScanErrorKind { NoInterface, AccessDenied, Failed }

public sealed class ScanException(ScanErrorKind kind, string message) : Exception(message)
{
    public ScanErrorKind Kind { get; } = kind;
}

public sealed record ScanResult(List<RawBss> Entries, Dictionary<string, string> SecurityBySsid,
                                DateTimeOffset Started, TimeSpan Duration, bool ScanCompleted);

/// Wraps wlanapi.dll. Every Wlan call goes through one lock, so calls from the scan and link threads never
/// interleave; the lock is not held while waiting for a scan to finish, so link polls continue during a scan.
/// Native data is copied into byte arrays and parsed by WlanLayout.
[SupportedOSPlatform("windows")]
public sealed partial class WlanScanner : IDisposable
{
    const string Wlan = "wlanapi.dll";
    const uint ErrorSuccess = 0, ErrorAccessDenied = 5, ErrorServiceNotActive = 1062, ErrorInvalidState = 5023;
    const uint SourceAcm = 0x8, ScanComplete = 7, ScanFail = 8;
    const uint OpcodeCurrentConnection = 7;
    const uint BssTypeAny = 3;

    [StructLayout(LayoutKind.Sequential)]
    struct NotificationData
    {
        public uint Source;
        public uint Code;
        public Guid Interface;
        public uint DataSize;
        public IntPtr Data;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void NotificationCallback(IntPtr data, IntPtr context);

    [LibraryImport(Wlan)] private static partial uint WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr handle);
    [LibraryImport(Wlan)] private static partial uint WlanCloseHandle(IntPtr handle, IntPtr reserved);
    [LibraryImport(Wlan)] private static partial uint WlanEnumInterfaces(IntPtr handle, IntPtr reserved, out IntPtr list);
    [LibraryImport(Wlan)] private static partial uint WlanScan(IntPtr handle, in Guid iface, IntPtr ssid, IntPtr ie, IntPtr reserved);
    [LibraryImport(Wlan)] private static partial uint WlanGetNetworkBssList(IntPtr handle, in Guid iface, IntPtr ssid, uint bssType,
        [MarshalAs(UnmanagedType.Bool)] bool securityEnabled, IntPtr reserved, out IntPtr list);
    [LibraryImport(Wlan)] private static partial uint WlanGetAvailableNetworkList(IntPtr handle, in Guid iface, uint flags, IntPtr reserved, out IntPtr list);
    [LibraryImport(Wlan)] private static partial uint WlanQueryInterface(IntPtr handle, in Guid iface, uint opcode, IntPtr reserved,
        out uint size, out IntPtr data, out uint valueType);
    [LibraryImport(Wlan)] private static partial uint WlanRegisterNotification(IntPtr handle, uint source,
        [MarshalAs(UnmanagedType.Bool)] bool ignoreDuplicate, IntPtr callback, IntPtr context, IntPtr reserved, out uint previous);
    [LibraryImport(Wlan)] private static partial void WlanFreeMemory(IntPtr memory);

    readonly Lock _lock = new();
    readonly IntPtr _handle;
    // Kept in a field so the delegate outlives the native registration.
    readonly NotificationCallback _callback;
    TaskCompletionSource<bool>? _pendingScan;
    Guid _scanInterface;

    public WlanScanner()
    {
        Check(WlanOpenHandle(2, IntPtr.Zero, out _, out _handle), "open the Wi-Fi service");
        _callback = OnNotification;
        try
        {
            Check(WlanRegisterNotification(_handle, SourceAcm, true, Marshal.GetFunctionPointerForDelegate(_callback),
                                           IntPtr.Zero, IntPtr.Zero, out _), "register for scan notifications");
        }
        catch
        {
            // The caller retries; don't leak a handle per attempt.
            WlanCloseHandle(_handle, IntPtr.Zero);
            throw;
        }
    }

    const string NoAdapterMessage = "No Wi-Fi adapter found. WhyFi needs one to scan; it keeps checking.";

    static void Check(uint code, string what)
    {
        if (code == ErrorSuccess) return;
        if (code == ErrorAccessDenied)
            throw new ScanException(ScanErrorKind.AccessDenied, "Windows denied Wi-Fi scan data. Location access is off for desktop apps.");
        // The WLAN AutoConfig service isn't running, which is what a PC without a Wi-Fi adapter usually looks like.
        if (code == ErrorServiceNotActive)
            throw new ScanException(ScanErrorKind.NoInterface, NoAdapterMessage + " (The WLAN AutoConfig service isn't running.)");
        throw new ScanException(ScanErrorKind.Failed, $"Couldn't {what} (error {code}).");
    }

    void OnNotification(IntPtr data, IntPtr context)
    {
        var n = Marshal.PtrToStructure<NotificationData>(data);
        if (n.Source != SourceAcm || n.Interface != _scanInterface) return;
        if (n.Code == ScanComplete) _pendingScan?.TrySetResult(true);
        else if (n.Code == ScanFail) _pendingScan?.TrySetResult(false);
    }

    static byte[] Copy(IntPtr p, int length)
    {
        var bytes = new byte[length];
        Marshal.Copy(p, bytes, 0, length);
        return bytes;
    }

    /// The first Wi-Fi interface, or throws NoInterface.
    Guid FirstInterface()
    {
        Check(WlanEnumInterfaces(_handle, IntPtr.Zero, out var list), "list Wi-Fi interfaces");
        try
        {
            // WLAN_INTERFACE_INFO_LIST: DWORD count, DWORD index, then WLAN_INTERFACE_INFO (GUID first).
            var count = Marshal.ReadInt32(list);
            if (count == 0) throw new ScanException(ScanErrorKind.NoInterface, NoAdapterMessage);
            return Marshal.PtrToStructure<Guid>(list + 8);
        }
        finally { WlanFreeMemory(list); }
    }

    /// Starts a scan, waits for it to finish (or `timeout`), then reads the BSS list. Runs on a worker thread.
    public async Task<ScanResult> ScanAsync(TimeSpan timeout)
    {
        var started = DateTimeOffset.UtcNow;
        Guid iface;
        Task<bool> done;
        lock (_lock)
        {
            iface = FirstInterface();
            _scanInterface = iface;
            _pendingScan = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            done = _pendingScan.Task;
            Check(WlanScan(_handle, iface, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero), "start a scan");
        }
        var completed = await Task.WhenAny(done, Task.Delay(timeout)) == done && done.Result;
        lock (_lock)
        {
            _pendingScan = null;
            Check(WlanGetNetworkBssList(_handle, iface, IntPtr.Zero, BssTypeAny, false, IntPtr.Zero, out var bss), "read the scan results");
            List<RawBss> entries;
            try { entries = WlanLayout.ParseBssList(Copy(bss, Marshal.ReadInt32(bss))); }
            finally { WlanFreeMemory(bss); }

            Check(WlanGetAvailableNetworkList(_handle, iface, 0, IntPtr.Zero, out var nets), "read network security");
            Dictionary<string, string> security;
            try
            {
                var count = Marshal.ReadInt32(nets);
                security = WlanLayout.ParseSecurityBySsid(Copy(nets, WlanLayout.AvailableListHeader + count * WlanLayout.AvailableEntrySize));
            }
            finally { WlanFreeMemory(nets); }
            return new ScanResult(entries, security, started, DateTimeOffset.UtcNow - started, completed);
        }
    }

    /// Reads the current connection (null when not connected). Returns false when another Wlan call holds the
    /// lock for more than 200 ms; callers keep their last value then.
    public bool TryReadConnection(out RawConnection? connection)
    {
        connection = null;
        if (!_lock.TryEnter(TimeSpan.FromMilliseconds(200))) return false;
        try
        {
            var iface = FirstInterface();
            var code = WlanQueryInterface(_handle, iface, OpcodeCurrentConnection, IntPtr.Zero, out var size, out var data, out _);
            if (code == ErrorInvalidState) return true;   // not connected
            Check(code, "read the connection");
            try { connection = WlanLayout.ParseConnection(Copy(data, (int)size)); }
            finally { WlanFreeMemory(data); }
            return true;
        }
        finally { _lock.Exit(); }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            WlanRegisterNotification(_handle, 0, true, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out _);
            WlanCloseHandle(_handle, IntPtr.Zero);
        }
    }
}
