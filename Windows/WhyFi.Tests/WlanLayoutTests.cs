using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using WhyFi;
using Xunit;

/// Builds wlanapi structures byte by byte (made-up networks only), so parsing is tested without a Wi-Fi card.
static class Fake
{
    public static byte[] Bss(string bssid, string? ssid, int rssi, int freqKHz, long hostTimestamp, byte[] ies, ushort beacon = 100, int phy = 8)
    {
        var e = new byte[WlanLayout.BssEntrySize + ies.Length];
        var ssidBytes = Encoding.UTF8.GetBytes(ssid ?? "");
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(0), (uint)ssidBytes.Length);
        ssidBytes.CopyTo(e, 4);
        Mac(bssid).CopyTo(e, 40);
        BinaryPrimitives.WriteInt32LittleEndian(e.AsSpan(48), 1);
        BinaryPrimitives.WriteInt32LittleEndian(e.AsSpan(52), phy);
        BinaryPrimitives.WriteInt32LittleEndian(e.AsSpan(56), rssi);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(66), beacon);
        BinaryPrimitives.WriteInt64LittleEndian(e.AsSpan(80), hostTimestamp);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(92), (uint)freqKHz);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(352), WlanLayout.BssEntrySize);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(356), (uint)ies.Length);
        ies.CopyTo(e, WlanLayout.BssEntrySize);
        return e;
    }

    /// A WLAN_BSS_LIST. Each entry's IEs sit right after it, so the real IE offsets are relative to each entry;
    /// here every entry is laid out at a fixed stride with IEs appended at the end of the buffer instead.
    public static byte[] BssList(params (string Bssid, string? Ssid, int Rssi, int FreqKHz, long Host, byte[] Ies)[] items)
    {
        var entries = items.Select(i => Bss(i.Bssid, i.Ssid, i.Rssi, i.FreqKHz, i.Host, [])).ToList();
        var buf = new List<byte>(new byte[WlanLayout.BssListHeader]);
        foreach (var e in entries) buf.AddRange(e);
        var arr = buf.ToArray();
        var tail = new List<byte>();
        for (var i = 0; i < items.Length; i++)
        {
            var entryAt = WlanLayout.BssListHeader + i * WlanLayout.BssEntrySize;
            var ieAt = arr.Length + tail.Count;
            BinaryPrimitives.WriteUInt32LittleEndian(arr.AsSpan(entryAt + 352), (uint)(ieAt - entryAt));
            BinaryPrimitives.WriteUInt32LittleEndian(arr.AsSpan(entryAt + 356), (uint)items[i].Ies.Length);
            tail.AddRange(items[i].Ies);
        }
        var all = arr.Concat(tail).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(all.AsSpan(0), (uint)all.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(all.AsSpan(4), (uint)items.Length);
        return all;
    }

    public static byte[] Mac(string s) => s.Split(':').Select(x => Convert.ToByte(x, 16)).ToArray();

    public static byte[] Available(params (string? Ssid, bool Secure, int Auth)[] items)
    {
        var buf = new byte[WlanLayout.AvailableListHeader + items.Length * WlanLayout.AvailableEntrySize];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), (uint)items.Length);
        for (var i = 0; i < items.Length; i++)
        {
            var at = WlanLayout.AvailableListHeader + i * WlanLayout.AvailableEntrySize;
            var ssid = Encoding.UTF8.GetBytes(items[i].Ssid ?? "");
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at + 512), (uint)ssid.Length);
            ssid.CopyTo(buf, at + 516);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at + 608), items[i].Secure ? 1u : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at + 612), (uint)items[i].Auth);
        }
        return buf;
    }
}

public class WlanLayoutTests
{
    static readonly byte[] Ies = [61, 2, 36, 5, 192, 3, 1, 42, 0];

    [Fact]
    public void ParsesBssEntries()
    {
        var list = WlanLayout.ParseBssList(Fake.BssList(
            ("02:00:00:00:00:01", "Example", -52, 5_180_000, 1000, Ies),
            ("02:00:00:00:00:02", null, -70, 2_437_000, 2000, [])));
        Assert.Equal(2, list.Count);
        var a = list[0];
        Assert.Equal("02:00:00:00:00:01", a.Bssid);
        Assert.Equal("Example", a.Ssid);
        Assert.Equal(-52, a.Rssi);
        Assert.Equal(5180, a.FrequencyMHz);
        Assert.Equal(100, a.BeaconInterval);
        Assert.Equal(1000, a.HostTimestamp);
        Assert.Equal(Ies, a.IeData);
        Assert.Null(list[1].Ssid);
        Assert.Empty(list[1].IeData);
    }

    [Fact]
    public void ZeroFilledSsidIsHidden()
    {
        var e = Fake.Bss("02:00:00:00:00:01", null, -50, 5_180_000, 0, []);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(0), 5);   // 5 zero bytes
        var list = new byte[WlanLayout.BssListHeader].Concat(e).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(4), 1);
        Assert.Null(WlanLayout.ParseBssList(list)[0].Ssid);
    }

    [Fact]
    public void IeRangeOutsideBufferIsDroppedNotFatal()
    {
        var buf = Fake.BssList(("02:00:00:00:00:01", "X", -50, 5_180_000, 0, Ies));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(WlanLayout.BssListHeader + 356), 10_000);
        var list = WlanLayout.ParseBssList(buf);
        Assert.Single(list);
        Assert.Empty(list[0].IeData);
    }

    [Fact]
    public void TruncatedListThrows()
    {
        var buf = Fake.BssList(("02:00:00:00:00:01", "X", -50, 5_180_000, 0, []));
        Assert.Throws<FormatException>(() => WlanLayout.ParseBssList(buf.AsSpan(0, 100)));
        Assert.Throws<FormatException>(() => WlanLayout.ParseBssList(new byte[4]));
    }

    [Fact]
    public void SecurityStrongestPerSsid()
    {
        var map = WlanLayout.ParseSecurityBySsid(Fake.Available(
            ("Home", true, 7), ("Home", true, 9), ("Cafe", false, 1), ("Old", true, 1), (null, true, 7)));
        Assert.Equal("WPA3", map["Home"]);
        Assert.Equal("Open", map["Cafe"]);
        Assert.Equal("WEP", map["Old"]);
        Assert.Equal(3, map.Count);
    }

    [Fact]
    public void ParsesConnection()
    {
        var b = new byte[WlanLayout.ConnectionSize];
        var ssid = Encoding.UTF8.GetBytes("Home");
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(520), (uint)ssid.Length);
        ssid.CopyTo(b, 524);
        Fake.Mac("02:00:00:00:00:05").CopyTo(b, 560);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(568), 10);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(576), 80);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(580), 866_000);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(584), 1_200_000);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(588), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(596), 9);
        var c = WlanLayout.ParseConnection(b);
        Assert.Equal("Home", c.Ssid);
        Assert.Equal("02:00:00:00:00:05", c.Bssid);
        Assert.Equal("802.11ax (Wi-Fi 6)", WlanLayout.PhyName(c.PhyType));
        Assert.Equal(80, c.SignalQuality);
        Assert.Equal(1_200_000, c.TxRateKbps);
        Assert.Equal("WPA3", WlanLayout.Security(c.SecurityEnabled, c.AuthAlgorithm).Label);
    }
}

public class SweepBuilderTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    static long FileTime(DateTimeOffset t) => t.UtcDateTime.ToFileTimeUtc();

    [Fact]
    public void DropsEntriesFromBeforeTheScan()
    {
        var entries = new[]
        {
            new RawBss("02:00:00:00:00:01", "Fresh", -50, 5180, 100, FileTime(Start.AddSeconds(2)), 8, [61, 2, 36, 5]),
            new RawBss("02:00:00:00:00:02", "Old", -60, 5200, 100, FileTime(Start.AddSeconds(-30)), 8, []),
            new RawBss("02:00:00:00:00:03", null, -70, 2412, 100, 0, 7, []),   // a driver reporting no timestamp
        };
        var r = SweepBuilder.Build(entries, new Dictionary<string, string> { ["Fresh"] = "WPA2" }, Start, Start.AddSeconds(4));
        Assert.Equal(1, r.Fresh);
        Assert.Equal(2, r.Stale);
        using var doc = JsonDocument.Parse(r.Json);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.Equal(Start.AddSeconds(4).ToUnixTimeSeconds(), root.GetProperty("time").GetDouble());
        var o = root.GetProperty("observations")[0];
        Assert.Equal("02:00:00:00:00:01", o.GetProperty("bssid").GetString());
        Assert.Equal(5180, o.GetProperty("frequencyMHz").GetInt32());
        Assert.Equal("WPA2", o.GetProperty("security").GetString());
        Assert.Equal(Convert.ToBase64String(new byte[] { 61, 2, 36, 5 }), o.GetProperty("ieData").GetString());
    }

    [Fact]
    public void MissingSecurityAndIesAreNull()
    {
        var e = new RawBss("02:00:00:00:00:01", null, -50, 5180, 100, FileTime(Start), 8, []);
        var r = SweepBuilder.Build([e], new Dictionary<string, string>(), Start, Start);
        using var doc = JsonDocument.Parse(r.Json);
        var o = doc.RootElement.GetProperty("observations")[0];
        Assert.Equal(JsonValueKind.Null, o.GetProperty("security").ValueKind);
        Assert.Equal(JsonValueKind.Null, o.GetProperty("ieData").ValueKind);
        Assert.Equal(JsonValueKind.Null, o.GetProperty("ssid").ValueKind);
    }
}

public class BridgeJsonTests
{
    static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    /// state-v1.json is what WhyFiBridge produces for sweep-v1.json (the Swift tests check that side).
    [Fact]
    public void ParsesBridgeStateFixture()
    {
        var s = BridgeJson.ParseState(Fixture("state-v1.json"));
        Assert.Equal(1, s.SweepCount);
        Assert.Equal(-95, s.NoiseFloorDBm);
        Assert.Equal(["00:1a:2b:00:00:02"], s.OwnBSSIDs);
        var home = s.Networks.Single(n => n.Bssid == "00:1a:2b:00:00:02");
        Assert.True(home.IsOwn);
        Assert.Equal("Ubiquiti", home.Vendor);
        Assert.Equal("ghz2_4", home.Band);
        var hidden = s.Networks.Single(n => n.Bssid == "02:00:00:00:00:03");
        Assert.Null(hidden.Ssid);
        Assert.Null(hidden.StationCount);
        Assert.Equal("ghz6", hidden.Band);
        var neighbour = s.Networks.Single(n => n.Bssid == "02:00:00:00:00:01");
        Assert.Equal(80, neighbour.WidthMHz);
        Assert.Equal(3, neighbour.StationCount);
        var five80 = s.Rankings.Single(r => r.Band == "ghz5" && r.WidthMHz == 80);
        Assert.NotEmpty(five80.Scores);
        Assert.Contains(five80.Scores[0].Grade, new[] { "A", "B", "C", "D", "F" });
        Assert.Contains(s.Rankings.SelectMany(r => r.Scores), x => x.IsDFS);
        Assert.NotEmpty(s.ChannelScores);
    }

    [Fact]
    public void ErrorDocumentThrows()
    {
        var ex = Assert.Throws<BridgeException>(() => BridgeJson.CheckReply("""{"version":1,"error":"bad sweep"}"""));
        Assert.Equal("bad sweep", ex.Message);
        Assert.Throws<BridgeException>(() => BridgeJson.CheckReply("""{"version":2,"ok":true}"""));
    }
}
