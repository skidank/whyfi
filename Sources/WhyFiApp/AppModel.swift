import AppKit
import Foundation
import Observation
import UniformTypeIdentifiers
import WhyFiCore
import WhyFiScan

@MainActor @Observable
final class AppModel {
    let location = LocationGate()
    @ObservationIgnored private let scanner = WiFiScanner()

    /// Shared session logic (networks, history, scoring); this class adds the Mac scan loop and UI state.
    private(set) var session: Session
    private(set) var link: LinkStatus?
    private(set) var linkHistory: [RSSISample] = []
    private(set) var isScanning = false
    private(set) var lastError: String?
    /// Bands the Wi-Fi card can use; nil until the card has been asked.
    private(set) var supportedBands: Set<Band>?
    let locations = LocationStore()

    var isPaused = false { didSet { isPaused ? stop() : start() } }
    var scanInterval: Double = 20
    var includeDFS: Bool {
        get { session.includeDFS }
        set { session.includeDFS = newValue }
    }
    var excludeOwn: Bool {
        get { session.excludeOwn }
        set { session.excludeOwn = newValue }
    }
    var scoreWindow: ScoreWindow {
        get { session.scoreWindow }
        set { session.scoreWindow = newValue }
    }
    var showStale = true
    var band: Band = .ghz5 { didSet { bandChosen = true } }
    var selectedWidth: [Band: ChannelWidth] = [.ghz2_4: .w20, .ghz5: .w80, .ghz6: .w160]
    var selectedBSSID: String?
    /// A channel the user picked from the ranking; overrides the best one in the spectrum highlight.
    var pinnedSpec: ChannelSpec?

    @ObservationIgnored private var scanTask: Task<Void, Never>?
    @ObservationIgnored private var linkTask: Task<Void, Never>?
    @ObservationIgnored private var bandChosen = false

    init() {
        let vendorDB: VendorDatabase = {
            guard let url = Bundle.module.url(forResource: "oui", withExtension: "tsv"),
                  let tsv = try? String(contentsOf: url, encoding: .utf8) else { return VendorDatabase(tsv: "") }
            return VendorDatabase(tsv: tsv)
        }()
        session = Session(vendorDB: vendorDB)
        Task { [weak self] in
            guard let self else { return }
            let supported = await scanner.supportedCandidates()
            session.setCandidates(supported)
            supportedBands = Set(session.candidates.map(\.band))
        }
        startLinkPolling()
    }

    // MARK: - Scanning

    func locationChanged() {
        if location.state == .authorized { start() } else { location.request() }
    }

    func start() {
        guard scanTask == nil, !isPaused, location.state == .authorized else { return }
        scanTask = Task { [weak self] in await self?.scanLoop() }
    }

    func stop() {
        scanTask?.cancel()
        scanTask = nil
    }

    private func scanLoop() async {
        defer { isScanning = false }
        while !Task.isCancelled {
            isScanning = true
            var wait = 2.0
            do {
                let result = try await scanner.scan()
                // Paused while the sweep was running: drop it so the scores the user froze stay put.
                guard !Task.isCancelled else { break }
                // Cached results are a growing union of everything seen recently, so they're only
                // good for a first paint.
                if result.isFresh || network.sweepCount == 0 {
                    apply(result.sweep)
                    wait = result.isFresh ? max(1, scanInterval - result.duration) : 2
                }
                lastError = nil
            } catch {
                lastError = error.localizedDescription
                wait = 5
            }
            isScanning = false
            try? await Task.sleep(for: .seconds(wait))
        }
    }

    private func apply(_ sweep: Sweep) {
        // The link's noise feeds the noise floor; refreshing it here rather than on every 2 s link poll keeps
        // the session (and every view reading it) from changing between sweeps.
        if let l = link { session.updateLink(ssid: l.ssid, bssid: l.bssid, noise: l.noise, width: l.width) }
        session.apply(sweep)
    }

    private func startLinkPolling() {
        linkTask = Task { [weak self] in
            while !Task.isCancelled {
                guard let self else { return }
                if let l = await self.scanner.link() { self.updateLink(l) }
                try? await Task.sleep(for: .seconds(2))
            }
        }
    }

    private func updateLink(_ l: LinkStatus) {
        if l.ssid != link?.ssid || l.bssid != link?.bssid {
            session.updateLink(ssid: l.ssid, bssid: l.bssid, noise: l.noise, width: l.width)
        }
        link = l
        if l.isAssociated {
            linkHistory.append(RSSISample(time: l.time, rssi: l.rssi))
            if linkHistory.count > 1800 { linkHistory.removeFirst() }
        }
        if !bandChosen, let b = l.band { band = b }
    }

    // MARK: - Session state

    var network: NetworkModel { session.network }
    var rankings: [Band: [ChannelWidth: [ChannelScore]]] { session.rankings }
    var channelScores: [Band: [ChannelScore]] { session.channelScores }
    var ownBSSIDs: Set<String> { session.ownBSSIDs }
    var windowScores: [ChannelScore] { session.windowScores }
    var vendors: [String: Vendor] { session.vendors }
    var windowSampleCount: Int { session.windowSampleCount }
    var canSaveLocation: Bool { session.canSaveLocation }

    // MARK: - Locations

    func saveLocation(named name: String) {
        locations.add(session.locationSnapshot(named: name, date: .now))
    }

    // MARK: - Derived

    /// The chosen width for this band, falling back to the widest available one not above it when the card
    /// doesn't offer it (e.g. no 160 MHz on 6 GHz).
    var width: ChannelWidth {
        get {
            let want = selectedWidth[band] ?? .w20
            let have = widthsForBand
            if have.isEmpty || have.contains(want) { return want }
            return have.last(where: { $0 < want }) ?? have[0]
        }
        set { selectedWidth[band] = newValue; pinnedSpec = nil }
    }

    var widthsForBand: [ChannelWidth] {
        (rankings[band] ?? [:]).keys.sorted()
    }

    var currentRanking: [ChannelScore] { rankings[band]?[width] ?? [] }

    var highlightedSpec: ChannelSpec? {
        if let p = pinnedSpec, p.band == band { return p }
        return currentRanking.first?.spec
    }

    var records: [BSSRecord] {
        session.allRecords.filter { showStale || !$0.isStale }
    }

    var selectedRecord: BSSRecord? { selectedBSSID.flatMap { session.record($0) } }

    func isOwn(_ r: BSSRecord) -> Bool { ownBSSIDs.contains(r.id) }

    var hasLocationAccess: Bool { location.state == .authorized }

    // MARK: - Export

    func exportScans() {
        let panel = NSSavePanel()
        panel.allowedContentTypes = [.json]
        panel.nameFieldStringValue = "whyfi-scan-\(Int(Date().timeIntervalSince1970)).json"
        guard panel.runModal() == .OK, let url = panel.url else { return }
        let enc = JSONEncoder()
        enc.outputFormatting = [.prettyPrinted, .sortedKeys]
        enc.dateEncodingStrategy = .iso8601
        do {
            try enc.encode(session.recentSweeps).write(to: url)
        } catch {
            lastError = "Export failed: \(error.localizedDescription)"
        }
    }
}
