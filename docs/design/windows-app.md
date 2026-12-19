# WhyFi for Windows: design

Status: approved 2026-12-19. Phase 1 in progress.

## Scope

- **Goal:** a Windows build of WhyFi that recommends the best AP channel the same way the Mac app does, built and attached to every tagged GitHub Release.
- **In:** a Windows scanner; a Windows UI; a bridge so the Windows UI uses the existing Swift core; moving the Mac app's platform-neutral session logic into the core so both apps share it; inferring channel width from beacon IEs in the core (Windows doesn't report width); CI and release packaging for Windows.
- **Out:** code signing or a Microsoft Store listing, an installer (MSI/MSIX), auto-update, ARM64-native builds (x64 runs under emulation on ARM Windows), any change to how channels are scored.
- **Delivery:** two phases, each its own PR.
  - **Phase 1 done when:** a `vX.Y.Z` tag produces a draft release with both `WhyFi-macOS-X.Y.Z.zip` and `WhyFi-Windows-x64-X.Y.Z.zip`; on a real Windows 11 PC the Windows app scans, lists networks and recommends channels matching the Mac app in the same room, checked by hand; the Mac app behaves exactly as before.
  - **Phase 2 done when:** the Windows app has the remaining Mac features (below), checked by hand.

## Settled decisions

- The scoring core stays in Swift (WhyFiCore) and is shared; it already builds and passes all tests on Windows with Swift 6.4.4 (Windows CI, PR #4). The Windows build uses Swift 6.4 or newer.
- The Windows UI is C# with WinUI 3, the standard Microsoft desktop stack. SwiftUI does not exist on Windows.

## What the Windows app does

The same product as the Mac app, so the README's feature list applies.

- **Phase 1:** continuous scanning; the network table (SSID, BSSID, vendor, channel, width, signal, generation, security, BSS Load); the recommendation strip and channel ranking per band and width, with the score window, DFS and "ignore my network" options; the connection panel (signal, rate, PHY mode).
- **Phase 2:** the spectrum view, saved locations and comparison, the details side panel with signal history, and scan export.

Differences from the Mac, all caused by what Windows reports:

- **No noise reading.** Windows' Wi-Fi API gives none, so scoring uses the default noise floor (−95 dBm per 20 MHz), which the core already falls back to when noise is 0. The connection panel shows no noise or SNR.
- **Bands shown.** Windows has no call listing the channels the card may use. The app uses the core's default candidates and shows a band once the card has heard any network on it. Consequence: a 6 GHz-capable PC in a home with no 6 GHz neighbours shows no 6 GHz recommendations, even though an empty 6 GHz band is the best answer. (Decided at design review; the alternative, always showing 6 GHz, gives all-A grades on PCs whose card can't hear 6 GHz.)
- **Security per network name.** Windows reports security per SSID, not per BSSID, so a BSSID shows its SSID's security, and hidden networks show "—".
- **Location permission.** On Windows 11 24H2 and later, Windows shows a one-time system prompt, and while location access is off the Wi-Fi calls fail with "access denied". The app then shows a short explanation with a button that opens Settings ▸ Privacy & security ▸ Location. It never reads the location itself.
- **Unsigned.** The zip is not code-signed, so SmartScreen warns on first launch ("Windows protected your PC" ▸ More info ▸ Run anyway). On PCs where Smart App Control is enforcing, an unsigned app is blocked outright; the README says how to check. The README already has the equivalent note for the unnotarized Mac app.

## Architecture

```
Windows app (C#, WinUI 3)          Mac app (SwiftUI)
  views, settings, files             views, settings, files
  WlanScanner (wlanapi.dll)          WhyFiScan (CoreWLAN)
        │ JSON over a C interface          │ Swift calls
        ▼                                  ▼
  WhyFiBridge (Swift DLL) ───────► WhyFiCore (Swift, shared, tested)
                                     + Session (new, moved from AppModel)
```

### 1. Core changes (WhyFiCore, all unit-tested)

- **Session.** Today `AppModel` (Mac app layer) holds logic both apps need: applying sweeps, the per-sweep interferer history and its cap, rescoring for the chosen window, own-network detection, the vendor cache, and building a location snapshot. That logic moves, unchanged, into a new `Session` value type in the core, together with `ScoreWindow` (keyed by an id, not its display label). `AppModel` keeps only Mac concerns (scan loop timing, CoreWLAN, Location authorization, save panel) and forwards to `Session`. The Mac app's behaviour does not change.
- **Frequency to channel.** A `ChannelPlan` function from centre frequency to (band, channel), since Windows reports frequency.
- **Width from IEs.** When the scanner reports no width, the core infers it from the beacon's operation elements it already parses: HT secondary offset (40 MHz), VHT/HE operation channel width and centre segments (80/160/80+80), HE 6 GHz and EHT operation (up to 320). `ScanObservation.width` becomes optional; a missing width means "infer". Old exports and saved files, where it is always present, decode as before. On the Mac nothing changes, since CoreWLAN always reports a width.
- **No traps on scanner input.** A Swift crash inside the DLL kills the Windows app with no error to show. The bridge rejects out-of-range input (unknown frequencies, implausible RSSI) before it reaches the core, and tests feed truncated and malformed IE bytes through the parser and width inference. The core's remaining force-unwraps (`Observation.swift`, `Locations.swift:71`, `Scoring.swift`) were audited: each follows a check that guarantees the value exists, so they were kept rather than rewritten in shared Mac code.

### 2. WhyFiBridge: a small C interface

A Swift target built as a DLL (a `.library(type: .dynamic)` product declared only for Windows builds), exposing a few C functions that exchange UTF-8 JSON:

- `create(ouiTable)` / `destroy`: the vendor table text is passed in, so it isn't tied to the Mac app bundle;
- `applySweep`: a sweep as the Windows scanner sees it (centre frequency, no width);
- `updateLink`, `setOptions` (score window id, include DFS, exclude own network);
- `state`: records, rankings, strip scores, own BSSIDs and vendors as one document;
- `free` for every returned string.
- Phase 2 adds `combineLocations` and location-file load/save, so the "move an unreadable file aside, never overwrite it" rule stays in shared code.

Rules:

- **Written schema first.** The bridge has its own Codable transfer types (the core's `BSSRecord` isn't Codable, and Swift encodes enum-keyed dictionaries as flat arrays). Their JSON schema is added to this doc as the first step of phase 1, before either side is built. Every document carries a `version`; unknown versions are refused with an error.
- **Errors** come back as a JSON error object, never as an empty result.
- **Threading.** All bridge calls come from the Windows app's UI thread. The scan thread only produces sweep JSON and hands it to the UI thread. `destroy` runs only after the scan loop has stopped. No locks needed in the bridge.
- The bridge also builds on macOS for testing, so its tests run in `make test` as well as on Windows CI.

#### Bridge schema, version 1

C functions (all strings UTF-8, NUL-terminated; every returned string is freed with `whyfi_free`):

| Function | Returns |
|---|---|
| `void* whyfi_create(const char* ouiTSV)` | session handle, never null |
| `void whyfi_destroy(void*)` | |
| `char* whyfi_apply_sweep(void*, const char* json)` | `{"version":1,"ok":true,"accepted":n,"rejected":m}` or an error |
| `char* whyfi_update_link(void*, const char* json)` | `{"version":1,"ok":true}` or an error |
| `char* whyfi_set_options(void*, const char* json)` | `{"version":1,"ok":true}` or an error |
| `char* whyfi_state(void*)` | the state document |
| `void whyfi_free(char*)` | |

Error: `{"version":1,"error":"message"}`. A value shown as `| null` may also be omitted; readers treat a missing key as null. Times are Unix seconds (double), so neither side parses date strings. Bands are ids `"ghz2_4"`, `"ghz5"`, `"ghz6"`; widths are MHz integers; grades are `"A"`…`"F"`; score windows are `"now"`, `"fiveMinutes"`, `"fifteenMinutes"`, `"hour"`, `"session"`.

Sweep in:

```json
{"version": 1, "time": 1766160000.5, "observations": [
  {"bssid": "02:00:00:00:00:01", "ssid": "Example" | null, "rssi": -61,
   "frequencyMHz": 5180, "beaconInterval": 100, "security": "WPA2" | null,
   "ieData": "<base64>" | null}]}
```

An observation whose frequency isn't a known channel, or whose RSSI is outside −127…0, is skipped and counted in `rejected` rather than failing the sweep. A malformed document fails the whole call.

Link in: `{"version": 1, "ssid": "Example" | null, "bssid": "02:00:00:00:00:01" | null}`. Noise is not reported on Windows, so the default noise floor applies.

Options in: `{"version": 1, "scoreWindow": "fifteenMinutes", "includeDFS": true, "excludeOwn": true}`.

State out:

```json
{"version": 1, "sweepCount": 12, "lastSweep": 1766160000.5 | null, "windowSamples": 12,
 "noiseFloorDBm": -95, "ownBSSIDs": ["02:00:00:00:00:01"],
 "networks": [{"bssid": "...", "ssid": "..." | null, "displaySSID": "...", "vendor": "Ubiquiti*" | null,
   "band": "ghz5", "primary": 36, "widthMHz": 80, "rangeLabel": "36–48", "lowMHz": 5170, "highMHz": 5250,
   "rssi": -61, "smoothedRSSI": -60.4, "generation": "Wi-Fi 6", "security": "WPA2",
   "stationCount": 3 | null, "utilization": 0.12 | null, "isOwn": false, "isStale": false,
   "isReported": false, "reportedBy": "..." | null, "firstSeen": 1766160000, "lastSeen": 1766160000}],
 "rankings": [{"band": "ghz5", "widthMHz": 80, "scores": [<score>, ...]}],
 "channelScores": [{"band": "ghz5", "scores": [<score>, ...]}]}
```

`<score>`: `{"band", "primary", "widthMHz", "rangeLabel", "lowMHz", "highMHz", "noiseRiseDB", "peakNoiseRiseDB" | null, "contenders", "utilization" | null, "overlapping", "isDFS", "isPSC", "grade", "samples"}`. Rankings are best first.

### 3. Windows scanner (C#)

A `WlanScanner` class wrapping `wlanapi.dll` through P/Invoke, owning one Wlan handle:

- `WlanScan`, then wait for the scan-complete notification (with a timeout), then `WlanGetNetworkBssList`: BSSID, SSID, RSSI, centre frequency, beacon interval, host timestamp and the raw beacon IE bytes, which the core's existing parser reads.
- **Stale entries:** drivers may keep departed APs in the list. Entries whose host timestamp is older than the scan start are dropped, so the core's staleness logic sees them as missed. If no entry is fresh the sweep counts as a cache hit, as on the Mac. Some drivers may report a zero or differently based timestamp, which would drop everything; so after three sweeps in a row with no fresh entries the app shows a visible message instead of a silently empty table. The real behaviour is checked on a real PC in phase 1.
- `WlanGetAvailableNetworkList` for security per SSID; `WlanQueryInterface` (current connection) for the link panel.
- It produces the bridge's sweep JSON and nothing else; all interpretation stays in the core. Conversion is unit-tested with made-up byte fixtures (no real BSSIDs or SSIDs, per the repo's privacy rule).

### 4. Windows UI (C#, WinUI 3)

Views mirror the Mac ones and stay glue: they render the bridge's state document and send option changes back. The phase 2 spectrum view is drawn on a XAML canvas. Saved locations live in `%LOCALAPPDATA%\WhyFi\locations.json`, same format as on the Mac. The OUI vendor table (`oui.tsv`) ships in the app folder and is passed to `create`.

### 5. Build, CI and release

- **Layout:** `Sources/WhyFiBridge` (Swift), `Windows/WhyFi` (the C# app), `Windows/WhyFi.Tests` (C# tests).
- **Build:** `swift build -c release --product WhyFiBridge`; `dotnet publish` for win-x64 as an unpackaged, fully self-contained app (`WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`, self-contained .NET), so a clean PC needs nothing installed; copy `WhyFiBridge.dll`, the Swift runtime DLLs it depends on (found transitively, not by a hand list) and the MSVC runtime DLLs next to `WhyFi.exe`; zip the folder.
- **Smoke test:** CI launches the packaged `WhyFi.exe` with a `--self-test` flag, with the Swift toolchain removed from `PATH`. The app starts its XAML window, loads the bridge, runs a canned sweep through it, waits for the window's first frame and exits 0. This catches a missing Swift DLL or control style. CI then launches the app normally on the runner, which has no Wi-Fi, and fails if it exits within 30 seconds. The runner already has the MSVC runtime installed, so CI also asserts that the expected MSVC and Windows App SDK DLLs are in the zip; a clean PC is the final check.
- **CI:** the existing Windows workflow grows to also build the app, run the C# tests and the smoke test, and upload the zip as a workflow artifact on every push. That artifact is how a build gets tested a build before any release.
- **Release:** `release.yml` gets a `windows` job beside `macos` doing the same build with the tag's version stamped in; the `release` job attaches `WhyFi-Windows-x64-X.Y.Z.zip` to the draft. Actions stay pinned by commit SHA. A failing Windows job blocks the whole draft, Mac zip included, so a release never ships one platform silently.

## What could break

- **Mac regressions from the Session move:** logic moves unchanged, `Session` gets its own tests, and the Mac app is checked by hand before the phase 1 merge.
- **Saved locations across platforms and versions:** same format both sides; the core keeps `decodeIfPresent` for later fields and `width` stays decodable as before.
- **WlanScan throttling and flushing:** handled by the timeout and the per-entry timestamp filter above; actual driver behaviour is checked on a real PC in phase 1.

## Verification

- Swift: `Session`, frequency mapping, width inference, malformed-IE and bridge tests in `make test` and on Windows CI.
- C#: scanner conversion tests and the packaged smoke test on Windows CI.
- By eye: download the CI artifact zip to a Windows 11 PC, run it, and compare networks, widths and recommended channels with the Mac app in the same room. Once per phase.
