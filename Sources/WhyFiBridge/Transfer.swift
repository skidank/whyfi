import Foundation
import WhyFiCore

// JSON transfer types for the C interface. The schema is written down in docs/design/windows-app.md
// ("Bridge schema"); change both together, and bump `schemaVersion` for anything a v1 reader would misread.

let schemaVersion = 1

struct ErrorDoc: Encodable {
    var version = schemaVersion
    var error: String
}

struct OKDoc: Encodable {
    var version = schemaVersion
    var ok = true
}

struct SweepResultDoc: Encodable {
    var version = schemaVersion
    var ok = true
    var accepted: Int
    var rejected: Int
}

/// Every input document starts with its version, checked before anything else is read.
struct VersionProbe: Decodable {
    var version: Int
}

struct SweepIn: Decodable {
    struct Observation: Decodable {
        var bssid: String
        var ssid: String?
        var rssi: Int
        var frequencyMHz: Int
        var beaconInterval: Int?
        var security: String?
        var ieData: Data?
    }

    var time: Double
    var observations: [Observation]

    /// Observations the core can use, plus how many were skipped (unknown frequency, implausible RSSI).
    func sweep() -> (Sweep, rejected: Int) {
        var rejected = 0
        let obs: [ScanObservation] = observations.compactMap { o in
            guard (-127...0).contains(o.rssi), let (band, channel) = ChannelPlan.channel(centerMHz: o.frequencyMHz) else {
                rejected += 1
                return nil
            }
            return ScanObservation(bssid: o.bssid.lowercased(), ssid: o.ssid, rssi: o.rssi, noise: 0, band: band,
                                   channel: channel, width: nil, beaconInterval: o.beaconInterval ?? 0,
                                   security: o.security ?? "—", countryCode: nil, ieData: o.ieData)
        }
        return (Sweep(time: Date(timeIntervalSince1970: time), observations: obs), rejected)
    }
}

struct LinkIn: Decodable {
    var ssid: String?
    var bssid: String?
}

struct OptionsIn: Decodable {
    var scoreWindow: ScoreWindow
    var includeDFS: Bool
    var excludeOwn: Bool
}

/// Band ids on the wire. `Band`'s raw values are display labels, which the other side must not key on.
func bandID(_ b: Band) -> String {
    switch b {
    case .ghz2_4: "ghz2_4"
    case .ghz5: "ghz5"
    case .ghz6: "ghz6"
    }
}

struct ScoreOut: Encodable {
    var band: String
    var primary: Int
    var widthMHz: Int
    var rangeLabel: String
    var lowMHz: Double
    var highMHz: Double
    var noiseRiseDB: Double
    var peakNoiseRiseDB: Double?
    var contenders: Int
    var utilization: Double?
    var overlapping: Int
    var isDFS: Bool
    var isPSC: Bool
    var grade: String
    var samples: Int

    init(_ s: ChannelScore) {
        band = bandID(s.spec.band)
        primary = s.spec.primary
        widthMHz = s.spec.width.rawValue
        rangeLabel = s.spec.rangeLabel
        lowMHz = s.spec.lowMHz
        highMHz = s.spec.highMHz
        noiseRiseDB = s.noiseRiseDB
        peakNoiseRiseDB = s.peakNoiseRiseDB
        contenders = s.contenders
        utilization = s.utilization
        overlapping = s.overlapping
        isDFS = s.isDFS
        isPSC = s.isPSC
        grade = s.grade.rawValue
        samples = s.samples
    }
}

struct NetworkOut: Encodable {
    var bssid: String
    var ssid: String?
    var displaySSID: String
    var vendor: String?
    var band: String
    var primary: Int
    var widthMHz: Int
    var rangeLabel: String
    var lowMHz: Double
    var highMHz: Double
    var rssi: Int
    var smoothedRSSI: Double
    var generation: String
    var security: String
    var stationCount: Int?
    var utilization: Double?
    var isOwn: Bool
    var isStale: Bool
    var isReported: Bool
    var reportedBy: String?
    var firstSeen: Double
    var lastSeen: Double
}

struct RankingOut: Encodable {
    var band: String
    var widthMHz: Int
    var scores: [ScoreOut]
}

struct StripOut: Encodable {
    var band: String
    var scores: [ScoreOut]
}

struct StateOut: Encodable {
    var version = schemaVersion
    var sweepCount: Int
    var lastSweep: Double?
    var windowSamples: Int
    var noiseFloorDBm: Double
    var ownBSSIDs: [String]
    var networks: [NetworkOut]
    var rankings: [RankingOut]
    var channelScores: [StripOut]

    init(_ s: Session) {
        sweepCount = s.network.sweepCount
        lastSweep = s.network.lastSweep?.timeIntervalSince1970
        windowSamples = s.windowSampleCount
        noiseFloorDBm = s.noiseFloor
        ownBSSIDs = s.ownBSSIDs.sorted()
        networks = s.allRecords.sorted { $0.id < $1.id }.map { r in
            NetworkOut(bssid: r.id, ssid: r.latest.ssid, displaySSID: r.displaySSID, vendor: s.vendors[r.id]?.label,
                       band: bandID(r.spec.band), primary: r.spec.primary, widthMHz: r.spec.width.rawValue,
                       rangeLabel: r.spec.rangeLabel, lowMHz: r.spec.lowMHz, highMHz: r.spec.highMHz,
                       rssi: r.latest.rssi, smoothedRSSI: r.smoothedRSSI, generation: r.generation,
                       security: r.latest.security, stationCount: r.ies?.bssLoad?.stationCount,
                       utilization: r.ies?.bssLoad?.channelUtilization, isOwn: s.ownBSSIDs.contains(r.id),
                       isStale: r.isStale, isReported: r.isReported, reportedBy: r.reportedBy,
                       firstSeen: r.firstSeen.timeIntervalSince1970, lastSeen: r.lastSeen.timeIntervalSince1970)
        }
        rankings = s.rankings.keys.sorted().flatMap { band in
            (s.rankings[band] ?? [:]).keys.sorted().map { w in
                RankingOut(band: bandID(band), widthMHz: w.rawValue, scores: (s.rankings[band]?[w] ?? []).map(ScoreOut.init))
            }
        }
        channelScores = s.channelScores.keys.sorted().map { band in
            StripOut(band: bandID(band), scores: (s.channelScores[band] ?? []).map(ScoreOut.init))
        }
    }
}
