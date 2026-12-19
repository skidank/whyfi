import Foundation
import Testing
@testable import WhyFiCore

/// Input as the Windows scanner gives it: centre frequency instead of a channel, and no width.
@Suite struct WindowsInputTests {
    static func tlv(_ id: UInt8, _ body: [UInt8]) -> [UInt8] { [id, UInt8(body.count)] + body }
    static func ies(_ bytes: [UInt8]...) -> InformationElements { InformationElements(data: Data(bytes.flatMap { $0 })) }

    static let ht40Above = tlv(61, [36, 0x05] + Array(repeating: 0, count: 20))
    static let htNoSecondary = tlv(61, [36, 0x00] + Array(repeating: 0, count: 20))

    @Test func frequencyToChannel() {
        #expect(ChannelPlan.channel(centerMHz: 2412)! == (.ghz2_4, 1))
        #expect(ChannelPlan.channel(centerMHz: 2472)! == (.ghz2_4, 13))
        #expect(ChannelPlan.channel(centerMHz: 2484)! == (.ghz2_4, 14))
        #expect(ChannelPlan.channel(centerMHz: 5180)! == (.ghz5, 36))
        #expect(ChannelPlan.channel(centerMHz: 5885)! == (.ghz5, 177))
        #expect(ChannelPlan.channel(centerMHz: 5955)! == (.ghz6, 1))
        #expect(ChannelPlan.channel(centerMHz: 6135)! == (.ghz6, 37))
        #expect(ChannelPlan.channel(centerMHz: 7115)! == (.ghz6, 233))
    }

    @Test func unknownFrequenciesAreRejected() {
        // Off-grid, between channels, 4.9 GHz public safety, 6 GHz channel 2, 60 GHz, zero.
        for f in [2413, 2500, 4940, 5190, 5935, 5960, 58_320, 0, -5] {
            #expect(ChannelPlan.channel(centerMHz: f) == nil, "\(f)")
        }
    }

    @Test func noIEsMeans20() {
        #expect(ChannelPlan.inferredWidth(band: .ghz5, ies: nil) == .w20)
        #expect(ChannelPlan.spec(band: .ghz5, primary: 36, reportedWidth: nil, ies: nil).segments == [5170...5190])
    }

    @Test func twoFourFromHT() {
        #expect(ChannelPlan.inferredWidth(band: .ghz2_4, ies: Self.ies(Self.htNoSecondary)) == .w20)
        #expect(ChannelPlan.inferredWidth(band: .ghz2_4, ies: Self.ies(Self.ht40Above)) == .w40)
        let spec = ChannelPlan.spec(band: .ghz2_4, primary: 6, reportedWidth: nil, ies: Self.ies(Self.ht40Above))
        #expect(spec.segments == [2427...2467])
    }

    @Test func fiveFromVHT() {
        let w = { (body: [UInt8]) in ChannelPlan.inferredWidth(band: .ghz5, ies: Self.ies(Self.ht40Above, Self.tlv(192, body))) }
        #expect(w([0, 0, 0]) == .w40)
        #expect(w([1, 42, 0]) == .w80)
        #expect(w([1, 42, 50]) == .w160)     // 160 signalled with CCFS1
        #expect(w([2, 50, 0]) == .w160)      // deprecated 160 encoding
        #expect(ChannelPlan.inferredWidth(band: .ghz5, ies: Self.ies(Self.ht40Above)) == .w40)
        #expect(ChannelPlan.inferredWidth(band: .ghz5, ies: Self.ies(Self.htNoSecondary)) == .w20)
    }

    @Test func fiveInferredSpecs() {
        let vht80 = Self.ies(Self.ht40Above, Self.tlv(192, [1, 42, 0]))
        #expect(ChannelPlan.spec(band: .ghz5, primary: 36, reportedWidth: nil, ies: vht80).segments == [5170...5250])
        let vht160 = Self.ies(Self.ht40Above, Self.tlv(192, [1, 42, 50]))
        #expect(ChannelPlan.spec(band: .ghz5, primary: 36, reportedWidth: nil, ies: vht160).segments == [5170...5330])
        // 80+80 still splits into two segments.
        let vht8080 = Self.ies(Self.tlv(192, [1, 42, 155]))
        #expect(ChannelPlan.spec(band: .ghz5, primary: 36, reportedWidth: nil, ies: vht8080).segments == [5170...5250, 5735...5815])
    }

    @Test func sixFromHEAndEHT() {
        let he160 = Self.ies(Self.tlv(255, [36, 0x00, 0x00, 0x02, 0x01, 0xff, 0xff, 37, 0x03, 39, 47, 0]))
        #expect(ChannelPlan.inferredWidth(band: .ghz6, ies: he160) == .w160)
        let eht320 = Self.ies(Self.tlv(255, [106, 0x01, 0, 0, 0, 0, 0x04, 47, 31]))
        #expect(ChannelPlan.inferredWidth(band: .ghz6, ies: eht320) == .w320)
        #expect(ChannelPlan.spec(band: .ghz6, primary: 37, reportedWidth: nil, ies: eht320).segments == [5945...6265])
        #expect(ChannelPlan.inferredWidth(band: .ghz6, ies: InformationElements()) == .w20)
    }

    @Test func reportedWidthStillWins() {
        // On the Mac CoreWLAN reports a width; inference must not change those results.
        let vht80 = Self.ies(Self.tlv(192, [1, 42, 0]))
        #expect(ChannelPlan.spec(band: .ghz5, primary: 36, reportedWidth: .w40, ies: vht80).width == .w40)
    }

    @Test func networkModelInfersWidthForWindowsObservations() {
        var m = NetworkModel()
        let o = ScanObservation(bssid: "02:00:00:00:00:01", ssid: "Test", rssi: -60, noise: 0, band: .ghz5, channel: 36,
                                width: nil, beaconInterval: 100, security: "WPA2", countryCode: nil,
                                ieData: Data(Self.ht40Above + Self.tlv(192, [1, 42, 0])))
        m.apply(Sweep(time: Date(), observations: [o]))
        #expect(m.records["02:00:00:00:00:01"]?.spec.width == .w80)
    }

    @Test func oldExportsWithWidthStillDecode() throws {
        let json = #"{"bssid":"02:00:00:00:00:01","rssi":-60,"noise":0,"band":"5 GHz","channel":36,"width":80,"beaconInterval":100,"security":"WPA2"}"#
        let o = try JSONDecoder().decode(ScanObservation.self, from: Data(json.utf8))
        #expect(o.width == .w80)
    }

    @Test func malformedIEsDoNotCrash() {
        // Truncated and oversized elements of every kind the parser reads, including the extension IDs.
        let ids: [UInt8] = [0, 3, 7, 11, 45, 48, 61, 191, 192, 201, 255]
        for id in ids {
            for len in 0...12 {
                let body = (0..<len).map { UInt8(truncatingIfNeeded: $0 &* 37 &+ Int(id)) }
                let ie = InformationElements(data: Data([id, UInt8(len + 3)] + body))   // claims more than it has
                _ = ChannelPlan.spec(band: .ghz5, primary: 36, reportedWidth: nil, ies: ie)
                let ie2 = InformationElements(data: Data([id, UInt8(len)] + body))
                for band in Band.allCases { _ = ChannelPlan.spec(band: band, primary: 1, reportedWidth: nil, ies: ie2) }
            }
        }
        for ext: UInt8 in [35, 36, 106, 108] {
            for len in 0...12 {
                let body = [ext] + Array(repeating: UInt8(0xff), count: len)
                let ie = InformationElements(data: Data([255, UInt8(body.count)] + body))
                for band in Band.allCases { _ = ChannelPlan.spec(band: band, primary: 37, reportedWidth: nil, ies: ie) }
            }
        }
        // RNR with every header shape.
        for header in stride(from: 0, through: 0xffff, by: 0x0101) {
            let body: [UInt8] = [UInt8(header & 0xff), UInt8(header >> 8), 131, 37] + Array(repeating: 0xaa, count: 20)
            _ = InformationElements(data: Data([201, UInt8(body.count)] + body))
        }
    }
}
