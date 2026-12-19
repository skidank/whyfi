using WhyFi;
using Xunit;

public class ViewLogicTests
{
    static StateDoc Fixture() =>
        BridgeJson.ParseState(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "state-v1.json")));

    [Fact]
    public void HeardBandsComeFromNetworks()
    {
        Assert.Equal(["ghz2_4", "ghz5", "ghz6"], ViewLogic.HeardBands(Fixture()));
        var onlyFive = Fixture() with { Networks = Fixture().Networks.Where(n => n.Band == "ghz5").ToList() };
        Assert.Equal(["ghz5"], ViewLogic.HeardBands(onlyFive));
    }

    [Fact]
    public void BandChoice()
    {
        List<string> heard = ["ghz2_4", "ghz5"];
        Assert.Equal("ghz2_4", ViewLogic.ChooseBand(heard, "ghz2_4", "ghz5"));
        Assert.Equal("ghz5", ViewLogic.ChooseBand(heard, "ghz6", null));
        Assert.Equal("ghz2_4", ViewLogic.ChooseBand(heard, null, "ghz2_4"));
        Assert.Equal("ghz2_4", ViewLogic.ChooseBand(["ghz2_4"], null, "ghz6"));
        Assert.Null(ViewLogic.ChooseBand([], null, null));
    }

    [Fact]
    public void WidthFallsBackLikeTheMac()
    {
        Assert.Equal(80, ViewLogic.Width(80, [20, 40, 80, 160]));
        Assert.Equal(80, ViewLogic.Width(160, [20, 40, 80]));
        Assert.Equal(20, ViewLogic.Width(10, [20, 40]));
        Assert.Equal(160, ViewLogic.Width(160, []));
    }

    [Fact]
    public void RankingForBandAndWidth()
    {
        var s = Fixture();
        Assert.Contains(80, ViewLogic.RankedWidths(s, "ghz5"));
        Assert.NotEmpty(ViewLogic.Ranking(s, "ghz5", 80));
        Assert.Empty(ViewLogic.Ranking(s, "ghz5", 320));
    }

    [Fact]
    public void StatusText()
    {
        Assert.Equal("Scanning…", ViewLogic.Status(null, DateTimeOffset.UnixEpoch));
        var s = Fixture();
        Assert.Equal("Sweep 1 · 9 s ago", ViewLogic.Status(s, DateTimeOffset.FromUnixTimeMilliseconds((long)(s.LastSweep!.Value * 1000) + 9_500)));
        var at = DateTimeOffset.FromUnixTimeMilliseconds((long)(s.LastSweep!.Value * 1000));
        Assert.Equal("Sweep 1 · 0 s ago · 2 networks skipped (unknown channel)", ViewLogic.Status(s, at, 2));
        Assert.Equal("Sweep 1 · 0 s ago · 1 network skipped (unknown channel)", ViewLogic.Status(s, at, 1));
        Assert.Equal("1200 Mbps", ViewLogic.Rate(1_200_000));
        Assert.Equal("—", ViewLogic.Rate(0));
    }

    [Fact]
    public void ScanPolicyWarnsAfterRepeatedEmptySweeps()
    {
        var p = new ScanPolicy();
        Assert.False(p.ShouldApply(0));
        Assert.False(p.ShouldApply(0));
        Assert.False(p.ShowNoFreshResults);
        Assert.False(p.ShouldApply(0));
        Assert.True(p.ShowNoFreshResults);
        Assert.True(p.ShouldApply(4));
        Assert.False(p.ShowNoFreshResults);
        Assert.Equal(TimeSpan.FromSeconds(13), ScanPolicy.WaitAfter(TimeSpan.FromSeconds(7)));
        Assert.Equal(TimeSpan.FromSeconds(1), ScanPolicy.WaitAfter(TimeSpan.FromSeconds(30)));
    }
}
