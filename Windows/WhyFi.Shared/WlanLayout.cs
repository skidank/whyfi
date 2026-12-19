using System.Buffers.Binary;
using System.Text;

namespace WhyFi;

/// One BSS from WlanGetNetworkBssList, copied out of native memory.
public sealed record RawBss(
    string Bssid,
    string? Ssid,
    int Rssi,
    int FrequencyMHz,
    int BeaconInterval,
    /// When the host received the beacon, as a Windows FILETIME (100 ns ticks since 1601, UTC).
    long HostTimestamp,
    int PhyType,
    byte[] IeData);

/// The connected network, from WlanQueryInterface(current_connection).
public sealed record RawConnection(
    string? Ssid,
    string? Bssid,
    int PhyType,
    int SignalQuality,
    long RxRateKbps,
    long TxRateKbps,
    bool SecurityEnabled,
    int AuthAlgorithm);

/// Byte layouts of the wlanapi.h structures WhyFi reads (x64; all offsets from the Windows SDK headers).
/// Parsing works on byte arrays copied out of native memory, so it can be unit-tested with fixtures.
public static class WlanLayout
{
    // WLAN_BSS_LIST: DWORD dwTotalSize, DWORD dwNumberOfItems, WLAN_BSS_ENTRY[].
    public const int BssListHeader = 8;
    // WLAN_BSS_ENTRY (360 bytes).
    public const int BssEntrySize = 360;
    const int BssSsidLength = 0, BssSsid = 4, BssBssid = 40, BssPhyType = 52, BssRssi = 56,
        BssBeaconPeriod = 66, BssHostTimestamp = 80, BssFrequencyKHz = 92, BssIeOffset = 352, BssIeSize = 356;

    // WLAN_AVAILABLE_NETWORK_LIST: DWORD dwNumberOfItems, DWORD dwIndex, WLAN_AVAILABLE_NETWORK[] (628 bytes each).
    public const int AvailableListHeader = 8;
    public const int AvailableEntrySize = 628;
    const int AvSsidLength = 512, AvSsid = 516, AvSecurityEnabled = 608, AvAuthAlgorithm = 612;

    // WLAN_CONNECTION_ATTRIBUTES (604 bytes): state, mode, profile name, then association and security attributes.
    public const int ConnectionSize = 604;
    const int CoSsidLength = 520, CoSsid = 524, CoBssid = 560, CoPhyType = 568, CoSignalQuality = 576,
        CoRxRate = 580, CoTxRate = 584, CoSecurityEnabled = 588, CoAuthAlgorithm = 596;

    static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);

    static string Mac(ReadOnlySpan<byte> b, int at) =>
        string.Join(":", b.Slice(at, 6).ToArray().Select(x => x.ToString("x2")));

    /// SSID bytes as text; null when hidden (empty or all zero). Invalid UTF-8 becomes replacement characters.
    static string? Ssid(ReadOnlySpan<byte> b, int lengthAt, int bytesAt)
    {
        var len = (int)Math.Min(U32(b, lengthAt), 32u);
        var raw = b.Slice(bytesAt, len);
        if (len == 0 || raw.IndexOfAnyExcept((byte)0) < 0) return null;
        return Encoding.UTF8.GetString(raw);
    }

    /// Parses a WLAN_BSS_LIST. Entries whose IE range falls outside the buffer keep their other fields and
    /// get no IEs, rather than failing the whole list.
    public static List<RawBss> ParseBssList(ReadOnlySpan<byte> b)
    {
        if (b.Length < BssListHeader) throw new FormatException("BSS list shorter than its header.");
        var count = U32(b, 4);
        var list = new List<RawBss>();
        for (long i = 0; i < count; i++)
        {
            var at = BssListHeader + (int)i * BssEntrySize;
            if (at + BssEntrySize > b.Length) throw new FormatException($"BSS list truncated at entry {i} of {count}.");
            var e = b.Slice(at, BssEntrySize);
            var ieOffset = (long)U32(e, BssIeOffset);
            var ieSize = (long)U32(e, BssIeSize);
            var ies = ieSize > 0 && at + ieOffset + ieSize <= b.Length
                ? b.Slice(at + (int)ieOffset, (int)ieSize).ToArray()
                : [];
            list.Add(new RawBss(
                Bssid: Mac(e, BssBssid),
                Ssid: Ssid(e, BssSsidLength, BssSsid),
                Rssi: BinaryPrimitives.ReadInt32LittleEndian(e[BssRssi..]),
                FrequencyMHz: (int)(U32(e, BssFrequencyKHz) / 1000),
                BeaconInterval: BinaryPrimitives.ReadUInt16LittleEndian(e[BssBeaconPeriod..]),
                HostTimestamp: BinaryPrimitives.ReadInt64LittleEndian(e[BssHostTimestamp..]),
                PhyType: (int)U32(e, BssPhyType),
                IeData: ies));
        }
        return list;
    }

    /// Security label per SSID from a WLAN_AVAILABLE_NETWORK_LIST. Windows lists a network once per profile, so
    /// the strongest mode seen for an SSID wins. Hidden networks (no SSID) are left out.
    public static Dictionary<string, string> ParseSecurityBySsid(ReadOnlySpan<byte> b)
    {
        if (b.Length < AvailableListHeader) throw new FormatException("Network list shorter than its header.");
        var count = U32(b, 0);
        var best = new Dictionary<string, (int Rank, string Label)>();
        for (long i = 0; i < count; i++)
        {
            var at = AvailableListHeader + (int)i * AvailableEntrySize;
            if (at + AvailableEntrySize > b.Length) throw new FormatException($"Network list truncated at entry {i} of {count}.");
            var e = b.Slice(at, AvailableEntrySize);
            if (Ssid(e, AvSsidLength, AvSsid) is not { } ssid) continue;
            var (rank, label) = Security(U32(e, AvSecurityEnabled) != 0, (int)U32(e, AvAuthAlgorithm));
            if (!best.TryGetValue(ssid, out var cur) || rank > cur.Rank) best[ssid] = (rank, label);
        }
        return best.ToDictionary(kv => kv.Key, kv => kv.Value.Label);
    }

    public static RawConnection ParseConnection(ReadOnlySpan<byte> b)
    {
        if (b.Length < ConnectionSize) throw new FormatException("Connection attributes truncated.");
        var bssid = Mac(b, CoBssid);
        return new RawConnection(
            Ssid: Ssid(b, CoSsidLength, CoSsid),
            Bssid: bssid == "00:00:00:00:00:00" ? null : bssid,
            PhyType: (int)U32(b, CoPhyType),
            SignalQuality: (int)U32(b, CoSignalQuality),
            RxRateKbps: U32(b, CoRxRate),
            TxRateKbps: U32(b, CoTxRate),
            SecurityEnabled: U32(b, CoSecurityEnabled) != 0,
            AuthAlgorithm: (int)U32(b, CoAuthAlgorithm));
    }

    /// DOT11_AUTH_ALGORITHM to a label matching the Mac app's, with a rank so the strongest wins.
    public static (int Rank, string Label) Security(bool enabled, int auth) => auth switch
    {
        1 => enabled ? (1, "WEP") : (0, "Open"),   // 802.11 open; with security on it's static WEP
        2 => (1, "WEP"),                            // shared key
        3 => (3, "WPA Enterprise"),
        4 => (2, "WPA"),
        6 => (5, "WPA2 Enterprise"),
        7 => (4, "WPA2"),
        8 or 11 => (7, "WPA3 Enterprise"),          // WPA3 (192-bit) and WPA3 Enterprise
        9 => (6, "WPA3"),                           // SAE
        10 => (2, "OWE"),
        _ => (0, "Unknown"),
    };

    /// DOT11_PHY_TYPE to the Mac app's PHY labels.
    public static string PhyName(int phy) => phy switch
    {
        4 => "802.11a",
        5 => "802.11b",
        6 => "802.11g",
        7 => "802.11n (Wi-Fi 4)",
        8 => "802.11ac (Wi-Fi 5)",
        10 => "802.11ax (Wi-Fi 6)",
        11 => "802.11be (Wi-Fi 7)",
        _ => "—",
    };
}
