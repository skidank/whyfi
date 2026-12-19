import Foundation

/// How far back channel scores look.
public enum ScoreWindow: String, Codable, Sendable, CaseIterable, Identifiable {
    case now, fiveMinutes, fifteenMinutes, hour, session

    public var id: String { rawValue }

    public var label: String {
        switch self {
        case .now: "Now"
        case .fiveMinutes: "5 min"
        case .fifteenMinutes: "15 min"
        case .hour: "1 hour"
        case .session: "Whole session"
        }
    }

    /// nil for `now` (live smoothed values) and `session` (everything recorded).
    public var seconds: TimeInterval? {
        switch self {
        case .now, .session: nil
        case .fiveMinutes: 300
        case .fifteenMinutes: 900
        case .hour: 3600
        }
    }
}

/// One scanning session's state, shared by the Mac and Windows apps: the networks heard, the per-sweep
/// interference history, own-network detection, vendors, and the channel scores derived from them.
/// The apps own timing, the platform scanner and the UI; everything they both need to decide lives here.
public struct Session: Sendable {
    public private(set) var network = NetworkModel()
    public private(set) var rankings: [Band: [ChannelWidth: [ChannelScore]]] = [:]
    /// Score of every 20 MHz channel, for the strip under the spectrum.
    public private(set) var channelScores: [Band: [ChannelScore]] = [:]
    public private(set) var ownBSSIDs: Set<String> = []
    /// All candidate scores for the current window (unfiltered by DFS), what a saved location captures.
    public private(set) var windowScores: [ChannelScore] = []
    public private(set) var vendors: [String: Vendor] = [:]
    /// Recent raw sweeps, for export.
    public private(set) var recentSweeps: [Sweep] = []
    /// Candidate channels the card may use; empty until set.
    public private(set) var candidates: [ChannelSpec] = []

    public var includeDFS = true { didSet { rescore() } }
    public var excludeOwn = true { didSet { rescore() } }
    public var scoreWindow: ScoreWindow = .fifteenMinutes { didSet { rescore() } }

    /// Raw per-sweep interferers (all BSSes, own included; filtered at scoring time).
    private var interfererHistory: [(time: Date, interferers: [Interferer])] = []
    private var connectedSSID: String?
    private var connectedBSSID: String?
    private var linkNoise = 0
    private var linkWidth: ChannelWidth?
    private let vendorDB: VendorDatabase

    /// Sweeps of interference history kept: 6 hours at the default 20 s interval.
    public static let defaultHistoryCapacity = 1080
    public static let recentSweepCapacity = 90
    public let historyCapacity: Int

    public init(vendorDB: VendorDatabase, historyCapacity: Int = Self.defaultHistoryCapacity) {
        self.vendorDB = vendorDB
        self.historyCapacity = historyCapacity
    }

    /// Sets the channels to score and rescores.
    public mutating func setCandidates(_ supported: [Candidate]) {
        candidates = Scorer.recommendable(supported.isEmpty ? Scorer.defaultCandidates() : supported)
        rescore()
    }

    public mutating func apply(_ sweep: Sweep) {
        network.apply(sweep)
        recentSweeps.append(sweep)
        if recentSweeps.count > Self.recentSweepCapacity { recentSweeps.removeFirst() }
        interfererHistory.append((sweep.time, interferers(smoothed: false, excluding: [])))
        if interfererHistory.count > historyCapacity { interfererHistory.removeFirst() }
        updateVendors()
        rescore()
    }

    /// The connected network, for own-network detection and the noise floor. `noise` is 0 when unknown.
    /// Rescores only when the connected BSSID changes, as before the move; other changes apply at the next sweep.
    public mutating func updateLink(ssid: String?, bssid: String?, noise: Int, width: ChannelWidth?) {
        let changed = bssid != connectedBSSID
        connectedSSID = ssid
        connectedBSSID = bssid
        linkNoise = noise
        linkWidth = width
        if changed { rescore() }
    }

    private mutating func updateVendors() {
        let ids = Array(network.records.keys)
        for id in ids where vendors[id] == nil {
            if let v = vendorDB.vendor(for: id, siblings: ids) { vendors[id] = v }
        }
        for r in network.reported.values where vendors[r.id] == nil {
            if let v = vendorDB.vendor(for: r.id, siblings: ids + [r.reportedBy].compactMap { $0 }) { vendors[r.id] = v }
        }
    }

    // MARK: - Scoring

    /// Per-20 MHz noise floor: the link's measured noise, normalized from the link's width.
    public var noiseFloor: Double {
        guard linkNoise != 0 else { return Scorer.defaultNoiseFloorDBm }
        return Double(linkNoise) - 10 * log10(Double(linkWidth?.rawValue ?? 20) / 20)
    }

    private func interferers(smoothed: Bool, excluding own: Set<String>) -> [Interferer] {
        (network.active + network.activeReported)
            .filter { $0.isScorable && !own.contains($0.id) }
            .map { Interferer(id: $0.id, spec: $0.spec, rssi: $0.rssi(smoothed: smoothed),
                              utilization: $0.ies?.bssLoad?.channelUtilization) }
    }

    private static let stripSpecs: [ChannelSpec] = Band.allCases.flatMap { b in
        ChannelPlan.twentyMHzChannels(b).map { ChannelPlan.spec(band: b, primary: $0, width: .w20) }
    }

    public mutating func rescore() {
        ownBSSIDs = network.ownBSSIDs(connectedSSID: connectedSSID, connectedBSSID: connectedBSSID)
        let excluded = excludeOwn ? ownBSSIDs : []
        let all = candidates + Self.stripSpecs
        let scores: [ChannelScore]
        switch scoreWindow {
        case .now:
            let live = interferers(smoothed: true, excluding: excluded)
            scores = all.map { Scorer.score($0, against: live, noiseFloorDBm: noiseFloor) }
        default:
            let cutoff = scoreWindow.seconds.map { (network.lastSweep ?? .now).addingTimeInterval(-$0) } ?? .distantPast
            let sweeps = interfererHistory.filter { $0.time >= cutoff }.map { $0.interferers.filter { !excluded.contains($0.id) } }
            scores = Scorer.aggregate(all, over: sweeps, noiseFloorDBm: noiseFloor)
        }
        windowScores = Array(scores.prefix(candidates.count))
        rankings = Scorer.rank(windowScores, includeDFS: includeDFS)
        channelScores = Dictionary(grouping: scores.dropFirst(candidates.count), by: \.spec.band)
    }

    public var windowSampleCount: Int { network.sweepCount == 0 ? 0 : windowScores.first?.samples ?? 0 }
    public var canSaveLocation: Bool { network.sweepCount > 0 && !windowScores.isEmpty }

    /// Every record, heard directly or only reported by a neighbour.
    public var allRecords: [BSSRecord] { Array(network.records.values) + network.reported.values }

    public func record(_ bssid: String) -> BSSRecord? { network.records[bssid] ?? network.reported[bssid] }

    // MARK: - Locations

    public func locationSnapshot(named name: String, date: Date) -> LocationSnapshot {
        let nets = (network.active + network.activeReported).map {
            LocationSnapshot.Network(bssid: $0.id, ssid: $0.latest.ssid, vendor: vendors[$0.id]?.label, spec: $0.spec,
                                     rssi: Int($0.smoothedRSSI.rounded()), isOwn: ownBSSIDs.contains($0.id))
        }
        return LocationSnapshot(name: name, date: date, sweeps: windowSampleCount, scores: windowScores, networks: nets)
    }
}
