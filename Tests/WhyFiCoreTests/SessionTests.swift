import Foundation
import Testing
@testable import WhyFiCore

@Suite struct SessionTests {
    static let db = VendorDatabase(tsv: "001A2B\tUbiquiti\n")

    static func obs(_ bssid: String, ssid: String? = "Net", rssi: Int = -60, channel: Int = 36) -> ScanObservation {
        ScanObservation(bssid: bssid, ssid: ssid, rssi: rssi, noise: 0, band: .ghz5, channel: channel, width: .w20,
                        beaconInterval: 100, security: "WPA2", countryCode: nil, ieData: nil)
    }

    static func session() -> Session {
        var s = Session(vendorDB: db)
        s.setCandidates([])   // default candidates
        return s
    }

    static func score(_ s: Session, channel: Int) -> ChannelScore? {
        s.rankings[.ghz5]?[.w20]?.first { $0.spec.primary == channel }
    }

    @Test func emptyCandidatesFallBackToDefaults() {
        let s = Self.session()
        #expect(!s.candidates.isEmpty)
        #expect(s.rankings[.ghz5]?[.w80]?.isEmpty == false)
        #expect(s.windowSampleCount == 0)
        #expect(!s.canSaveLocation)
    }

    @Test func sweepRaisesNoiseOnItsChannel() {
        var s = Self.session()
        s.apply(Sweep(time: .now, observations: [Self.obs("00:1a:2b:00:00:01", rssi: -50, channel: 36)]))
        #expect(s.network.sweepCount == 1)
        #expect(s.vendors["00:1a:2b:00:00:01"]?.name == "Ubiquiti")
        let busy = Self.score(s, channel: 36)!, quiet = Self.score(s, channel: 149)!
        #expect(busy.noiseRiseDB > quiet.noiseRiseDB)
        #expect(s.rankings[.ghz5]?[.w20]?.first?.spec.primary != 36)
        #expect(s.windowSampleCount == 1)
        #expect(s.canSaveLocation)
        #expect(s.channelScores[.ghz5]?.isEmpty == false)
    }

    @Test func ownNetworkIsExcludedOnlyWhenAsked() {
        var s = Self.session()
        s.updateLink(ssid: "Home", bssid: "00:11:22:33:44:55", noise: 0, width: nil)
        s.apply(Sweep(time: .now, observations: [Self.obs("00:11:22:33:44:55", ssid: "Home", rssi: -40, channel: 36)]))
        #expect(s.ownBSSIDs == ["00:11:22:33:44:55"])
        let excluded = Self.score(s, channel: 36)!.noiseRiseDB
        s.excludeOwn = false
        let included = Self.score(s, channel: 36)!.noiseRiseDB
        #expect(included > excluded)
    }

    @Test func linkChangeRescoresOwnNetwork() {
        var s = Self.session()
        s.apply(Sweep(time: .now, observations: [Self.obs("00:11:22:33:44:55", ssid: "Home", rssi: -40)]))
        #expect(s.ownBSSIDs.isEmpty)
        s.updateLink(ssid: "Home", bssid: "00:11:22:33:44:55", noise: 0, width: nil)
        #expect(s.ownBSSIDs == ["00:11:22:33:44:55"])
    }

    @Test func noiseFloorNormalizesLinkWidth() {
        var s = Self.session()
        #expect(s.noiseFloor == Scorer.defaultNoiseFloorDBm)
        s.updateLink(ssid: nil, bssid: nil, noise: -89, width: .w80)
        #expect(abs(s.noiseFloor - (-89 - 10 * log10(4.0))) < 1e-9)
    }

    @Test func windowLimitsHistory() {
        var s = Self.session()
        let start = Date(timeIntervalSince1970: 1_000_000)
        // A loud neighbour 10 minutes ago, then quiet sweeps.
        s.apply(Sweep(time: start, observations: [Self.obs("02:00:00:00:00:01", rssi: -30, channel: 36)]))
        for i in 1...3 {
            s.apply(Sweep(time: start.addingTimeInterval(Double(i) * 200), observations: []))
        }
        s.scoreWindow = .fiveMinutes
        #expect(s.windowSampleCount == 2)
        s.scoreWindow = .session
        #expect(s.windowSampleCount == 4)
    }

    @Test func dfsToggleFiltersRankings() {
        var s = Self.session()
        #expect(s.rankings[.ghz5]?[.w20]?.contains { $0.isDFS } == true)
        s.includeDFS = false
        #expect(s.rankings[.ghz5]?[.w20]?.contains { $0.isDFS } == false)
        // Saved snapshots keep DFS channels regardless.
        #expect(s.windowScores.contains { $0.isDFS })
    }

    @Test func historyIsCapped() {
        var s = Session(vendorDB: Self.db, historyCapacity: 20)
        s.setCandidates([])
        let start = Date(timeIntervalSince1970: 1_000_000)
        for i in 0..<(Session.recentSweepCapacity + 5) {
            s.apply(Sweep(time: start.addingTimeInterval(Double(i)), observations: []))
        }
        s.scoreWindow = .session
        #expect(s.windowSampleCount == 20)
        #expect(s.recentSweeps.count == Session.recentSweepCapacity)
    }

    @Test func snapshotCapturesNetworksAndScores() {
        var s = Self.session()
        s.updateLink(ssid: "Home", bssid: "00:11:22:33:44:55", noise: 0, width: nil)
        s.apply(Sweep(time: .now, observations: [Self.obs("00:11:22:33:44:55", ssid: "Home", rssi: -40),
                                                 Self.obs("00:1a:2b:00:00:01", ssid: "Other", rssi: -70)]))
        let snap = s.locationSnapshot(named: "Kitchen", date: Date(timeIntervalSince1970: 0))
        #expect(snap.name == "Kitchen")
        #expect(snap.sweeps == 1)
        #expect(snap.scores.count == s.candidates.count)
        #expect(snap.networks.first { $0.bssid == "00:11:22:33:44:55" }?.isOwn == true)
        #expect(snap.networks.first { $0.bssid == "00:1a:2b:00:00:01" }?.vendor == "Ubiquiti")
    }

    @Test func scoreWindowIdsAreStable() {
        // The Windows app keys on these ids; they must not change with display labels.
        #expect(ScoreWindow.allCases.map(\.id) == ["now", "fiveMinutes", "fifteenMinutes", "hour", "session"])
    }
}
