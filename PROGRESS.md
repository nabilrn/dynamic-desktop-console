## 0.1.6 Per-panel network recovery — phase 1

A restored network-availability or network-address event now accelerates an already-scheduled transient top-level GET retry for each affected panel. It does not create retries for healthy, manually stopped, authentication-required, or otherwise unscheduled panels. The existing bounded jittered retry budget is preserved, and an origin-provided Retry-After value is never bypassed. No retry is driven by the optional health probe; no TLS, redirect, credential, or dashboard-data-freshness policy changes. Windows fixture checks cover network restoration acceleration and Retry-After preservation. Hosted Windows CI pending.

## 0.1.5 Panel health monitoring — phase 3

Added opt-in per-panel HTTP GET health probes with configurable endpoint and 15–3600 second interval (30 seconds by default). Each probe uses an isolated HttpClient with cookies and default credentials disabled, redirects disabled, a five-second timeout, and the platform's normal certificate validation and proxy behavior. Only 2xx is Healthy; non-2xx (including redirects) is Failed, timeout is Timeout, and transport errors are Unavailable. Probe state, last status, latency and timestamp are shown separately from WebView navigation health. Empty endpoint disables probing. Settings persist in existing schema v1; older profiles default to disabled. Core and Windows fixtures cover profile validation/roundtrip, legacy defaults, 200, 302 without redirect following, 503, recovery, and absence of Authorization/Cookie headers. No dashboard data freshness is inferred. Awaiting hosted Windows CI.

## 0.1.5 Panel health monitoring — phase 2

Added a compact aggregate health summary directly beneath the wall preview. It counts assigned panels by live state (Healthy, Loading, Retrying, Auth Required, Failed, Stopped) and reports Configured when the wall is not running. Empty slots are excluded. The summary uses a polite UI Automation live region and updates through the existing panel status refresh path; it adds no polling loop, network requests, profile fields, or TLS/retry changes. Packaged-controller smoke test asserts that one live fixture panel appears as "1 healthy". Awaiting the new Windows workflow result and physical operator review.

## 0.1.5 Panel health monitoring — phase 1.1

The controller now shows the age of each panel's last successful top-level navigation and refreshes the elapsed label every second while the wall is active. The selected panel tooltip explicitly labels the HTTP result as top-level navigation and states that dashboard data freshness is not measured. Deterministic Windows checks cover missing timestamps, minute/day formatting, and future-clock skew. This remains navigation health, not API, WebSocket, or dashboard-content monitoring. No TLS, retry, or network policy changes.

## 0.1.5 Panel health monitoring — phase 1

The controller preview now shows a compact per-panel health dot and label: Healthy, Loading, Retrying, Auth Required, Failed, or Stopped. It exposes the last completed top-level HTTP response and the selected panel's last successful navigation time. Retry state is derived from the existing bounded GET retry mechanism; no retry policy or TLS behavior changed. Windows fixture checks cover HTTP 200, operator-marked authentication, HTTP 503 with Retry-After, HTTP 403, and successful recovery, including unaffected neighboring panels. "Healthy" describes top-level browser navigation only; it is not a dashboard data-freshness guarantee. No API polling, WebSocket inspection, or synthetic dashboard health probes are included in this phase. Hosted Windows CI and physical operator review are pending.

# Development checkpoint

Branch `develop/desktop-mvp` tracks draft [PR #1](https://github.com/nabilrn/dynamic-desktop-console/pull/1). Initial commit `9d8492a` contained only the PRD. Code, tests, evidence and packaging are maintained on the development branch. The next acceptance work is in TASKS.md.

## Disconnect cleanup and stale-view recovery

Added a two-second display topology fallback while a wall is active or paused, with explicit target matching, complete old canvas/tile cleanup, and opt-in resume only on the matched external display. Browser callbacks ignore disposed tiles; stale failed pages stay hidden during retry and reappear only after successful navigation. Existing GET retry limits, TLS policy, saved profiles, and shared browser identity remain unchanged. Windows regression assertions cover nine-tile disposal and fresh wall creation after native placement invalidation, and hidden stale content during failed/recovering navigation in both viewport modes. Build and physical HDMI/VPN validation are not yet verified; this does not detect failed in-page streams without a navigation failure.

## Desktop workspace visual polish

The follow-up checkpoint `e5e3a07d3191c722bba460576ab0f4368f8327dc` supersedes the initial styling at the owner's request: native title bar only, flat sections, tighter 960×680 DIP window, a single primary action, and collapsed Startup options and Tools. All 67 named-control/name and event references matched the preceding XAML. Windows build and visual validation are not yet verified.

Controller source checkpoint `328e51475f71c7b68b3b3ceeaec5fb259e272ac8` replaces the long vertical form with a two-column operator workspace: display and layout, schematic wall preview and saved profiles on the left; selected segment assignment, rendering and zoom, live navigation and browser data on the right. Persistent Start/Stop/Restore controls, native Windows window chrome and system theme resources are retained. The preview now has wrapped labels and an accent outline for the selected slot. No WebView, wall placement, profile or networking code changed. All original named controls and event handler references were statically checked against the previous XAML; this is not a runtime test. [Windows verification run](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48688320006) was in progress when recorded. Check the exact current push run before using its development artifact. Visual review on a real Windows desktop, light/dark/high contrast, keyboard access and narrow-window/DPI checks remain open. No production release or main merge is approved.

## 0.1.4 Live panel zoom

Added direct selected-panel zoom controls in the controller, ±10 percentage points, manual 50–200%, Enter/apply and reset. Grid preview shows each assigned panel's percentage. Reuses the existing BrowserTile.Apply path without navigation or changes to layout geometry. Save profile persists changes. Packaged-controller regression added; verify CI on this revision and physical TV before claiming field validation.

## 0.1.3 Certificate compatibility patch

Added explicit session-only certificate approval for an operator-navigated RFC1918 HTTPS IP with a certificate name mismatch. Default is No; the prompt displays the SHA-256 certificate fingerprint and requires independent administrator verification and permission. Expired, revoked, invalid and other certificate errors retain strict cancellation. No global certificate-ignore flags, private production URLs or persistent trust changes. The runtime caches approval by host and certificate for the session, including other ports/shared panels. Eligibility regression checks are included. Actual approved private-IP TLS navigation and the operator's endpoint require Windows validation; do not mark them verified until observed.

## 0.1.2 HTTP connectivity checkpoint

Source checkpoint `91a6407977c3d8f292f7ac3b4f3221b980b04a45` passed [Windows build and verification](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48456362939) on 2026-12-10. The [installer artifact](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48456362939/artifacts/16357559872) and [portable package](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48456362939/artifacts/16357759359) are available. These are unsigned development builds; no production release is approved.

Verified from the Windows job log: stock WebView2 with separate and shared-profile test directories loaded a private IPv4 HTTP endpoint on a custom port through a 302 redirect to HTTP 200. Both Native and Virtual Desktop DDC tiles passed the same fixture, explicit Stop and superseding-navigation checks. Nine-browser, fullscreen, zoom, input, recovery and DPI regressions also passed. The fixture is local to the hosted runner, not an enterprise endpoint.

The operator reports that an internal HTTP IP endpoint loads in Firefox on the same workstation but DDC reports ConnectionAborted. Root cause remains unverified. The 0.1.2 connection diagnostics captures redacted top-level CDP network events and navigation outcomes, permission decisions, runtime version, and an estimated Windows proxy route. It also launches standalone WebView2 comparison windows with separate and shared DDC profiles. Start with a real workstation trace; do not assume the reported failure is fixed by hosted tests.

Known separate observation: the controlled HTTP 204 fixture results in Chromium ERR_ABORTED and WebView2 ConnectionAborted with reported completion HTTP=0 in both rendering modes, although CDP observes HTTP 204. It is a no-document response, not proof of a transport failure. Do not indiscriminately retry all aborted navigations or disable security settings.

Next: install the verified 0.1.2 artifact using approved software deployment, select the failed panel, open Connection diagnostics, wait for the observer-ready message and choose Navigate once. Compare the same URL with the separate-profile baseline, shared-profile baseline, Native Viewport and Edge. Keep traces redacted and out of the public repository if they reveal private information. Use actual evidence to choose the next targeted fix. Preserve TLS validation, network policy and the independent viewport implementation.

## 0.1.1 Virtual Desktop checkpoint

The updated PRD makes Virtual Desktop the default. Source checkpoint `262be49` implements independent logical browser screens, aspect-preserving fit, Native Viewport, and persisted panel controls. The directly downloadable unsigned installer is on the dedicated development build branch at `b9bd898`. SHA-256 is `b490a9e0ef9459f5a34af36e4fe61250dbac02bce586b6d9434946950a25c91c`. [Installer](https://raw.githubusercontent.com/nabilrn/dynamic-desktop-console/b9bd898c2f2199b4fee839c55e63ab1c9bacfc62/downloads/DynamicDesktopConsole-Setup-x64.exe) · [Installer verification](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48451032106)

Hosted Windows verified the Full HD logical viewport and screen, desktop media query, baseline DPR, fractional native pointer coordinates, keyboard, wheel input, scoped HTML fullscreen, approved shared-storage popup, native mode restoration and neighbor isolation. At 125% browser zoom the page reported `[1536,864,1920,1080,1.25]` for inner size, screen size and DPR. FHD and 4K grid geometries were applied as real browser tile extents. The largest actual runner display mode was 1920×1080. [Windows test log](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48450979348)

System scaling passed at 100%, 125% and 150%, confirmed using HWND DPI and the native browser DPR before applying the logical override. Geometry checks also passed at 200%. The virtual display clamped an explicit 192-DPI request to 168 DPI (175%). The 200% live test remains in the matrix for a capable test machine. Physical TV size, actual 4K output and mixed-monitor hot-plug remain hardware gates.

## Earlier cloud evidence

- Core checks pass on Linux and hosted Windows. The suite exercises 7,000 generated grids, URL validation, retry cap and jitter, dormant assignments, atomic saves, backup loading and preservation of corrupt/newer-schema originals.
- On hosted Windows, commit `1813ec4` verified nine live browsers, independent zoom, HTML fullscreen through a focused fixture button, neighbor document identity, display focus/restore and shrink/expand. The initial test timed out without a focused user gesture. [Windows run](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48029741963)
- Commit `c19210d` verified the packaged controller's accessible editor, save, second launch, Stop and graceful exit. The test also terminated its dedicated browser and renderer and observed successful recovery. [Windows run](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48030155687)
- Commit `f683590` passed the native placement regression. A requested out-of-bounds move hid the wall on the hosted Windows display. [Windows run](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48030537696)

- Commit `b529503` passed the full Windows workflow. CI uploaded and retrieved the ZIP, matched SHA-256, extracted it and exercised the packaged controller. Native browser F11/Ctrl+F11/Esc, fixture sign-in popup consent and shared storage, invalid certificate cancellation, geolocation denial and HTTP 503 recovery respecting Retry-After passed. The Release build reported zero warnings and errors. The retry test now observes the actual TLS cancellation event before starting the next request. [Verified Windows run and artifact](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48031822657)

## Resume point

Resume from the development branch tip. Use the 0.1.1 checkpoint above for the rendering contract and installer. Use the latest green **Windows build and verification** run on its tip for the evaluation binary. Start with the physical test matrix and record hardware, raw measurements and observed failures in a new evidence entry. Do not repeat completed cloud checks manually unless the application or environment changes.

## Release assessment

The hosted runner has one virtual target. Actual external-display behavior, managed-site authentication, the controlled 24-hour soak, performance targets and operator trials remain unverified. No production release has been approved. Use the Windows workflow artifact from a passing push run for evaluation and the acceptance runbook for physical evidence.
