import Foundation
import Testing
@testable import WhyFiBridge

/// Calls the C interface the way the Windows app does: JSON strings in, JSON strings out.
@Suite struct BridgeTests {
    static func call(_ f: (UnsafePointer<CChar>?) -> UnsafeMutablePointer<CChar>, _ json: String) -> [String: Any] {
        let out = json.withCString { f($0) }
        defer { whyfi_free(out) }
        return (try? JSONSerialization.jsonObject(with: Data(String(cString: out).utf8))) as? [String: Any] ?? [:]
    }

    static func state(_ h: UnsafeMutableRawPointer) -> [String: Any] {
        let out = whyfi_state(h)
        defer { whyfi_free(out) }
        return (try? JSONSerialization.jsonObject(with: Data(String(cString: out).utf8))) as? [String: Any] ?? [:]
    }

    static func tlv(_ id: UInt8, _ body: [UInt8]) -> [UInt8] { [id, UInt8(body.count)] + body }

    /// HT 40 above + VHT 80 (CCFS0 42): an 80 MHz network on 36–48.
    static let vht80 = Data(tlv(61, [36, 0x05] + Array(repeating: 0, count: 20)) + tlv(192, [1, 42, 0])
                            + tlv(11, [3, 0, 51, 0, 0])).base64EncodedString()

    static func sweep(time: Double = 1_766_160_000, _ obs: [String]) -> String {
        #"{"version":1,"time":\#(time),"observations":[\#(obs.joined(separator: ","))]}"#
    }

    static let neighbour = #"{"bssid":"02:00:00:00:00:01","ssid":"Example","rssi":-50,"frequencyMHz":5180,"beaconInterval":100,"security":"WPA2","ieData":"\#(vht80)"}"#

    @Test func sweepRoundTrip() throws {
        let h = whyfi_create("001A2B\tUbiquiti\n")
        defer { whyfi_destroy(h) }
        let mine = #"{"bssid":"00:1A:2B:00:00:02","ssid":"Home","rssi":-40,"frequencyMHz":2437,"security":null,"ieData":null}"#
        let bogus = [#"{"bssid":"02:00:00:00:00:09","rssi":-50,"frequencyMHz":4940}"#,
                     #"{"bssid":"02:00:00:00:00:0a","rssi":20,"frequencyMHz":5180}"#]
        let r = Self.call({ whyfi_apply_sweep(h, $0) }, Self.sweep([Self.neighbour, mine] + bogus))
        #expect(r["ok"] as? Bool == true)
        #expect(r["accepted"] as? Int == 2)
        #expect(r["rejected"] as? Int == 2)

        let link = Self.call({ whyfi_update_link(h, $0) }, #"{"version":1,"ssid":"Home","bssid":"00:1A:2B:00:00:02"}"#)
        #expect(link["ok"] as? Bool == true)

        let s = Self.state(h)
        #expect(s["version"] as? Int == 1)
        #expect(s["sweepCount"] as? Int == 1)
        #expect(s["lastSweep"] as? Double == 1_766_160_000)
        #expect(s["noiseFloorDBm"] as? Double == -95)
        #expect(s["ownBSSIDs"] as? [String] == ["00:1a:2b:00:00:02"])
        let nets = try #require(s["networks"] as? [[String: Any]])
        let n = try #require(nets.first { $0["bssid"] as? String == "02:00:00:00:00:01" })
        #expect(n["band"] as? String == "ghz5")
        #expect(n["primary"] as? Int == 36)
        #expect(n["widthMHz"] as? Int == 80)        // inferred from the IEs
        #expect(n["stationCount"] as? Int == 3)
        #expect(n["security"] as? String == "WPA2")
        let own = try #require(nets.first { $0["bssid"] as? String == "00:1a:2b:00:00:02" })
        #expect(own["isOwn"] as? Bool == true)
        #expect(own["vendor"] as? String == "Ubiquiti")
        #expect(own["security"] as? String == "—")
        #expect(own["band"] as? String == "ghz2_4")

        let rankings = try #require(s["rankings"] as? [[String: Any]])
        let five80 = try #require(rankings.first { $0["band"] as? String == "ghz5" && $0["widthMHz"] as? Int == 80 })
        let scores = try #require(five80["scores"] as? [[String: Any]])
        let best = try #require(scores.first)
        #expect(best["primary"] as? Int != 36)       // the neighbour's block isn't the pick
        #expect(["A", "B", "C", "D", "F"].contains(best["grade"] as? String ?? ""))
        #expect((s["channelScores"] as? [[String: Any]])?.isEmpty == false)
    }

    @Test func optionsChangeScores() throws {
        let h = whyfi_create(nil)
        defer { whyfi_destroy(h) }
        _ = Self.call({ whyfi_apply_sweep(h, $0) }, Self.sweep([Self.neighbour]))
        func hasDFS() -> Bool {
            let rankings = Self.state(h)["rankings"] as? [[String: Any]] ?? []
            return rankings.contains { ($0["scores"] as? [[String: Any]] ?? []).contains { $0["isDFS"] as? Bool == true } }
        }
        #expect(hasDFS())
        let r = Self.call({ whyfi_set_options(h, $0) }, #"{"version":1,"scoreWindow":"now","includeDFS":false,"excludeOwn":true}"#)
        #expect(r["ok"] as? Bool == true)
        #expect(!hasDFS())
    }

    @Test func errorsComeBackAsDocuments() {
        let h = whyfi_create(nil)
        defer { whyfi_destroy(h) }
        let cases = [
            "not json",
            #"{"version":2,"time":0,"observations":[]}"#,
            #"{"version":1,"observations":[]}"#,
            #"{"version":1,"time":0,"observations":[{"bssid":"x"}]}"#,
        ]
        for c in cases {
            let r = Self.call({ whyfi_apply_sweep(h, $0) }, c)
            #expect(r["error"] is String, "\(c)")
            #expect(r["ok"] == nil)
        }
        #expect(Self.call({ whyfi_set_options(h, $0) }, #"{"version":1,"scoreWindow":"5 min","includeDFS":true,"excludeOwn":true}"#)["error"] is String)
        let none = whyfi_apply_sweep(h, nil)
        defer { whyfi_free(none) }
        #expect(String(cString: none).contains("error"))
        // A failed call leaves the session untouched.
        #expect(Self.state(h)["sweepCount"] as? Int == 0)
    }

    @Test func emptyStringsSurvive() {
        let s = cString("")
        defer { whyfi_free(s) }
        #expect(String(cString: s) == "")
    }
}
