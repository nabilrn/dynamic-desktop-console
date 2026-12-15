# MVP acceptance work

## Implemented

- [x] Independent logical desktops, native responsive mode, per-panel resolution and fit settings, and installer version 0.1.1.

- [x] Seven grid presets, nine independently configured WebView2 surfaces, deterministic physical tiles, manual diagonal and EDID-based recommendation.
- [x] Explicit extended target, private controller, display identification, target identity checks, native move guard, lock pause, manual and opt-in resume.
- [x] Separate website fullscreen, segment fullscreen and display focus. Controller navigation, keyboard accelerators, zoom, clear assignment and authentication indicators.
- [x] Local profiles, dormant assignments, normal shared sign-in, consented operator popups, clear-all, startup/runtime detection and diagnostics export.
- [x] Navigation retry budget, explicit retry, staggered GET refresh, staged initialization, browser/renderer failure recovery and single-instance activation.
- [x] Per-panel navigation health, retry/auth state, last HTTP response, last successful navigation, and minimal controller status indicators; Windows fixture regressions cover healthy, auth-required, HTTP 503 retry, HTTP 403 failure and recovery.
- [x] Aggregate wall health summary beneath the preview; packaged-controller smoke test verifies the live healthy-panel count.
- [x] Live age of last successful top-level navigation, with explicit UI wording that dashboard data freshness is not measured; deterministic Windows formatting checks.
- [x] Per-panel network restoration recovery: availability/address-change events accelerate only an already-scheduled transient GET retry; bounded jittered budget and origin Retry-After are preserved. Windows fixture regressions cover acceleration and Retry-After.
- [x] Optional per-panel HTTP health probe with persisted URL/interval, isolated no-cookie/no-credential GET, no redirects, strict TLS, timeout and independent status; core and Windows fixture regressions cover success, redirect, failure, recovery and legacy profiles.
- [x] Windows CI, locked restore, Release build, framework-dependent ZIP, SHA-256, packaged controller test, real WebView2 tests, fixture and physical acceptance runbook.

- [x] Verified actual browser shortcut forwarding, scoped HTML fullscreen, shared-profile popup consent, secure TLS failure, denied geolocation, HTTP Retry-After, renderer/runtime recovery and native move suppression on hosted Windows.

## Release gates still requiring evidence

- [ ] Verify operator-approved name-mismatch TLS navigation to an authorized private IPv4 fixture with independently verified SHA-256 certificate fingerprint; verify decline, changed certificate, restart and existing TLS rejection. Confirm the real internal endpoint and record only redacted evidence.

- [ ] Run the live 200% DPI matrix on a disposable Windows desktop that actually reports 192 HWND DPI. Hosted geometry coverage includes 200%; live input on the current hosted display passed at 100%, 125% and 150%.

- [ ] AC-01–03, 10–12, 18–19 on physical extended displays. Observe both outputs during real disconnect, reconnect, Duplicate/Extend, sleep/lock/unlock and resolution changes. Include negative-origin portrait and mixed DPI.
- [ ] AC-09, 15–17 with approved enterprise dashboards, real session expiry/MFA, enterprise TLS/proxy policy and managed-runtime prerequisites. Exercise missing runtime and deliberate removal of DDC data in a disposable Windows account.
- [ ] NFR-01–07 and AC-22 on the specified Windows hardware. Collect 20 warm/cold samples, four/nine-view CPU and private working set, p95 transition timings and a 24-hour soak with visual observations. Use tests/Measure-Wall.ps1 after warmup.
- [ ] NFR-09 and PRD section 14. Complete screen-reader/keyboard checks, five representative setup trials and fullscreen comprehension measurements.
- [ ] Record observations and resolve failures before requesting release approval. Distribution licensing and signing ownership remain with the owner.

Use docs/acceptance.md for the full AC-01–22 matrix. Simulated topology and hosted CI do not close the physical gates.
