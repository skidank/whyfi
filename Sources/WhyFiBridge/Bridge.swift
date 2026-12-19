import Foundation
import WhyFiCore

// The C interface the Windows app calls (see docs/design/windows-app.md, "Bridge schema").
//
// Threading: the caller makes every call for one handle from one thread (the Windows app's UI thread), and
// calls whyfi_destroy only after its last other call has returned. Nothing here locks.
//
// Memory: strings returned here are allocated here and must go back through whyfi_free, never the C
// runtime's free (the DLL and the app may not share a heap).

final class SessionBox {
    var session: Session
    init(_ s: Session) { session = s }
}

private func box(_ handle: UnsafeMutableRawPointer) -> SessionBox {
    Unmanaged<SessionBox>.fromOpaque(handle).takeUnretainedValue()
}

/// Copies a Swift string into a NUL-terminated buffer the caller frees with whyfi_free.
func cString(_ s: String) -> UnsafeMutablePointer<CChar> {
    let utf8 = Array(s.utf8)
    let buf = UnsafeMutablePointer<CChar>.allocate(capacity: utf8.count + 1)
    for (i, byte) in utf8.enumerated() { buf[i] = CChar(bitPattern: byte) }
    buf[utf8.count] = 0
    return buf
}

func encode<T: Encodable>(_ value: T) -> UnsafeMutablePointer<CChar> {
    do {
        return cString(String(decoding: try JSONEncoder().encode(value), as: UTF8.self))
    } catch {
        return failure("Couldn't encode the result: \(error)")
    }
}

func failure(_ message: String) -> UnsafeMutablePointer<CChar> {
    // ErrorDoc only holds an Int and a String, which always encode.
    cString(String(decoding: (try? JSONEncoder().encode(ErrorDoc(error: message))) ?? Data(), as: UTF8.self))
}

/// Decodes a versioned input document, refusing versions this build doesn't know.
func decode<T: Decodable>(_ type: T.Type, _ json: UnsafePointer<CChar>?) throws -> T {
    guard let json else { throw BridgeError("No document given.") }
    let data = Data(String(cString: json).utf8)
    let probe = try JSONDecoder().decode(VersionProbe.self, from: data)
    guard probe.version == schemaVersion else {
        throw BridgeError("Unsupported document version \(probe.version); this build reads version \(schemaVersion).")
    }
    return try JSONDecoder().decode(T.self, from: data)
}

struct BridgeError: Error, CustomStringConvertible {
    var description: String
    init(_ d: String) { description = d }
}

private func run(_ body: () throws -> UnsafeMutablePointer<CChar>) -> UnsafeMutablePointer<CChar> {
    do { return try body() } catch { return failure("\(error)") }
}

@_cdecl("whyfi_create")
public func whyfi_create(_ ouiTSV: UnsafePointer<CChar>?) -> UnsafeMutableRawPointer {
    var session = Session(vendorDB: VendorDatabase(tsv: ouiTSV.map { String(cString: $0) } ?? ""))
    // Windows can't list the card's supported channels, so score the default candidates.
    session.setCandidates([])
    return Unmanaged.passRetained(SessionBox(session)).toOpaque()
}

@_cdecl("whyfi_destroy")
public func whyfi_destroy(_ handle: UnsafeMutableRawPointer?) {
    guard let handle else { return }
    Unmanaged<SessionBox>.fromOpaque(handle).release()
}

@_cdecl("whyfi_apply_sweep")
public func whyfi_apply_sweep(_ handle: UnsafeMutableRawPointer, _ json: UnsafePointer<CChar>?) -> UnsafeMutablePointer<CChar> {
    run {
        let (sweep, rejected) = try decode(SweepIn.self, json).sweep()
        box(handle).session.apply(sweep)
        return encode(SweepResultDoc(accepted: sweep.observations.count, rejected: rejected))
    }
}

@_cdecl("whyfi_update_link")
public func whyfi_update_link(_ handle: UnsafeMutableRawPointer, _ json: UnsafePointer<CChar>?) -> UnsafeMutablePointer<CChar> {
    run {
        let link = try decode(LinkIn.self, json)
        box(handle).session.updateLink(ssid: link.ssid, bssid: link.bssid?.lowercased(), noise: 0, width: nil)
        return encode(OKDoc())
    }
}

@_cdecl("whyfi_set_options")
public func whyfi_set_options(_ handle: UnsafeMutableRawPointer, _ json: UnsafePointer<CChar>?) -> UnsafeMutablePointer<CChar> {
    run {
        let o = try decode(OptionsIn.self, json)
        let b = box(handle)
        // Each setter rescores; skip unchanged ones.
        if b.session.scoreWindow != o.scoreWindow { b.session.scoreWindow = o.scoreWindow }
        if b.session.includeDFS != o.includeDFS { b.session.includeDFS = o.includeDFS }
        if b.session.excludeOwn != o.excludeOwn { b.session.excludeOwn = o.excludeOwn }
        return encode(OKDoc())
    }
}

@_cdecl("whyfi_state")
public func whyfi_state(_ handle: UnsafeMutableRawPointer) -> UnsafeMutablePointer<CChar> {
    encode(StateOut(box(handle).session))
}

@_cdecl("whyfi_free")
public func whyfi_free(_ s: UnsafeMutablePointer<CChar>?) {
    s?.deallocate()
}
