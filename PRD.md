# Dynamic Desktop Console — Product Requirements Document

| Field | Value |
|---|---|
| Product | Dynamic Desktop Console (DDC) |
| Version | 0.1.1 |
| Status | Draft — implementation baseline |
| Date | 2026-12-08 |
| Platform | Windows desktop |
| Repository | nabilrn/dynamic-desktop-console |
| Product category | Local software-based dashboard video wall |

## 1. Executive summary

Dynamic Desktop Console turns an ordinary external monitor or television into a configurable multi-dashboard display wall. An operator uses a laptop or desktop computer as the control station while a separate extended display renders multiple independent web browser viewports simultaneously.

The defining capability is **segment-scoped fullscreen**: each browser viewport behaves as its own borderless, fullscreen browser within its assigned region, without expanding across the physical display or disturbing adjacent dashboards. Web applications that request HTML fullscreen must remain within their segment. The operator can also deliberately expand a single segment to the entire target display and restore the previous layout.

DDC is a local-first Windows desktop application, not a dashboard authoring platform, screen mirroring system, virtual monitor driver or remote streaming service.

## 2. Problem statement

Infrastructure monitoring, NOC/SOC operations, observability and other dashboard-heavy workflows often require multiple web applications to remain visible concurrently. Conventional browser windows consume space through tabs, address bars and borders. Native browser F11 fullscreen generally occupies the complete monitor; ordinary window snapping does not solve that limitation. Iframe-based dashboard aggregators can be blocked by website embedding policies and may introduce unnecessary backend infrastructure.

Operators need a solution that works on existing displays of different resolutions and physical sizes, preserves normal website authentication and can run for extended periods with minimal administrative overhead.

## 3. Product goals and principles

- G1 — Transform a single extended display into independent browser regions without installing a display driver or running separate browser applications.
- G2 — Provide edge-to-edge, segment-scoped fullscreen for each browser, including supported website-level fullscreen.
- G3 — Make layouts configurable for different display sizes, aspect ratios, resolutions and viewing distances.
- G4 — Keep the operator control window separate from the presentation surface; normal laptop work remains uninterrupted.
- G5 — Restore configured dashboards, layout, zoom and authorized browser sessions after normal restart.
- G6 — Remain lightweight, local-first, recoverable and suitable for managed Windows environments.
- G7 — Provide an intuitive first-run workflow: select display, choose layout, enter URLs, authenticate and start presentation.

Design principles: no backend by default; no unnecessary dependencies; no mandatory account or cloud; clean presentation; predictable state changes; secure browser defaults; no hidden website modification.

### Non-goals

- Virtual monitors, EDID emulation, OS-level F11 remapping for external browsers, GPU video wall hardware control or TV firmware management.
- Dashboard authoring, metric collection, SIEM ingestion, alert correlation or dashboard data proxying.
- Bypassing SSO/MFA, CSP, TLS validation, endpoint protection, proxy or corporate access policies.
- Capturing credentials, storing passwords, unattended login scripts or injecting site-specific CSS/JavaScript to remove arbitrary site navigation.
- Remote screen sharing, remote administration, multi-host synchronization, arbitrary native application tiling or cross-platform support in the MVP.

## 4. Target users and use cases

| Persona | Needs |
|---|---|
| Infrastructure/NOC operator | Monitor service health, network connectivity, cloud and platform dashboards simultaneously. |
| SOC operator | View security alerts, WAF events and incident status from separate authorized web applications. |
| Operations engineer | Configure and restore layouts, authenticate and troubleshoot individual panels. |
| IT administrator | Deploy a small, supportable application with no server dependency and predictable security behavior. |

Primary scenarios:
1. A 55-inch 4K TV presents four dashboards in a 2×2 grid; the operator continues working on the laptop.
2. A 98-inch 4K TV presents nine dashboards in a 3×3 grid with independently configurable zoom and fullscreen.
3. An incident requires one panel to temporarily fill the entire TV; returning restores all panels without unnecessary reloads.
4. An HDMI cable is disconnected or the display resolution changes; DDC safely pauses or recalculates presentation without exposing dashboards on the wrong monitor.
5. A dashboard loses connectivity or a browser process crashes; DDC reports the affected scope and recovers without unnecessarily restarting unaffected panels.

## 5. Scope and priorities

P0 = mandatory MVP / release blocker; P1 = next release; P2 = optional future capability. A P0 capability is not considered implemented merely because the underlying SDK supports it.

| Capability | Priority |
|---|---|
| Display enumeration, identification and selection | P0 |
| Single presentation window on one selected external display | P0 |
| Grid presets: 1×1, 2×1, 1×2, 2×2, 3×2, 2×3, 3×3 | P0 |
| Up to nine active independent browser views | P0 |
| Segment fullscreen, website fullscreen containment, display focus mode | P0 |
| Per-panel URL, navigation, zoom, reload and session handling | P0 |
| Separate controller window, clean wall and safe exit | P0 |
| Save/load local profiles and recover after disconnect/restart | P0 |
| Per-panel status, bounded retry, process recovery and diagnostics | P0 |
| Configurable rows/columns up to 4×4, mixed/merged cells and drag/drop | P1 |
| Multiple named browser identity profiles and per-profile data clearing UI | P1 |
| Configurable startup with Windows, optional keep-awake while presenting | P1 |
| Profile import/export with sensitive-data review | P1 |
| Concurrent presentation on multiple external displays | P2 |
| Rotation schedules, remote control and enterprise policy provisioning | P2 |

The MVP may include a custom rows/columns selector restricted to nine active cells, but the listed presets must work. No requirement to implement every future capability before shipping.

## 6. User experience

### 6.1 Controller window (operator display)

Default to the primary display, unless the operator explicitly selects another valid control display. Use a compact desktop-native layout, English UI, dark/light system-aware theme, clear typography and no unnecessary animation.

```text
+----------------------------------------------------------------+
| Dynamic Desktop Console                  [Settings] [Diagnostics]|
| Target: Display 2 / 3840×2160 / 100% / Extended    [Identify]    |
| Size: 55 in (manual override)   Layout: 2×2   Profile: NOC        |
| +----------------------+----------------------+                |
| | 01  Service Health   | 02  Network          |  Selected: 01   |
| | Connected            | Connected            |  Name           |
| +----------------------+----------------------+  URL            |
| | 03  Cloud            | 04  Security         |  Zoom 90%       |
| | Connecting           | Authentication req.  |  [Reload]       |
| +----------------------+----------------------+  [Segment FS]   |
| [Save profile] [Start / Stop wall]                [Focus on TV] |
+----------------------------------------------------------------+
```

The preview is a schematic grid with panel labels and status, not a second live copy of every browser. No additional browser instances should be created just for previews. Show explicit target display identity, resolution, orientation, scale, estimated diagonal (if available), grid dimensions and calculated tile dimensions. Provide a reset layout action with confirmation only where unsaved changes would be lost.

### 6.2 Presentation window (external display)

- One borderless native top-level window occupies the selected monitor's full pixel bounds, including the normal taskbar region where Windows permits.
- No toolbar, title bar, address bar, branding, persistent overlays or grid controls in clean wall mode.
- Default gap = 0 physical pixels; optional configured gap may be added later. Empty cells show a neutral local placeholder.
- Each occupied region contains one live top-level WebView2 control. Virtual Desktop is the default. Each independent browser presents a fixed logical desktop, fitted uniformly inside the physical tile. Native Viewport is an explicit per-panel option that reflows to tile size.
- Normal-mode navigation chrome is optional per panel and never required for the clean wall. Operator navigation is available from the controller; editing/login can be performed directly in the actual panel.
- Errors use a concise local error surface within the affected region; detailed information remains in the controller.

### 6.3 First-run flow

1. Open DDC; check browser runtime and enumerate connected displays.
2. If Windows is in Duplicate mode or there is no usable second display, explain how to use Win+P → Extend. Do not silently reconfigure Windows display topology.
3. Identify and select the intended presentation display.
4. Confirm physical size if available or enter it manually; choose the suggested or custom supported grid.
5. Assign names and URLs, validate configuration and save a profile.
6. Start presentation, sign in using normal website flows and adjust each panel's zoom.
7. Switch individual panels to segment fullscreen; optionally focus one dashboard on the entire target display.
8. Stop presentation or close DDC; restore the desktop and persist saved configuration.

Controller actions must remain available when the target wall has focus. The controller cannot rely exclusively on keyboard shortcuts. Provide visible Stop and Restore controls.

## 7. Functional requirements

### FR-01 — Display discovery and topology (P0)

Enumerate active Windows displays with stable device identity where available, friendly name, primary flag, desktop coordinates (including negative coordinates), pixel resolution, orientation, DPI scale and available EDID physical dimensions. Use an Identify overlay on explicit request, automatically dismiss it and avoid exposing dashboard content during identification. Detect hot-plug, resolution, orientation and DPI changes. Do not identify displays solely by their enumeration index. If identity is ambiguous, require selection rather than moving a sensitive dashboard to an arbitrary display.

MVP supports one target display at a time. With only one display, permit configuration and explicit single-monitor testing, not automatic wall launch over the operator's desktop.

### FR-02 — Adaptive layout engine (P0)

Support the P0 grid presets, maximum nine live panels, portrait/landscape bounds and arbitrary valid monitor coordinates. Separate physical pixel layout from WPF device-independent units. Distribute rounding remainder deterministically so tiles cover the available surface without unintended overlap or gaps.

For a zero-gap uniform grid of C columns and R rows:
- Tile x boundaries = floor(i × displayWidth / C), i = 0..C.
- Tile y boundaries = floor(j × displayHeight / R), j = 0..R.
- Tile bounds are consecutive boundary pairs, offset by the target monitor origin.
- The physical grid and the browser desktop have separate coordinate spaces. At 100% browser zoom Virtual Desktop exposes the configured CSS viewport and screen dimensions and DPR 1. Support 1280×720, 1920×1080 (default), 2560×1440 and custom dimensions. Preserve the desktop and its media queries across layout, focus, and monitor DPI changes. Center the complete desktop with aspect-preserving fit, optionally cap upscaling. Keep operator zoom independent of fit. Use the live browser input path and preserve fullscreen, sign-in and popup policy. Native Viewport uses normal WebView2 sizing and Windows DPI.
- For acceptance, a 4K 2×2 wall fits four Full HD desktops at 1:1, and a Full HD 2×2 wall fits those same desktops at 1:2. A 3×3 grid changes scale without changing logical resolution. Test screen/viewport metrics, media queries, native pointer coordinates and 100%, 125%, 150%, 200% Windows scaling. Record physical display evidence separately.

Suggest, rather than force, layouts using resolution, reported/manual diagonal and user preference. For a uniform square grid on a 16:9 screen, tile diagonal is approximately display diagonal divided by the grid dimension.

| Display | Suggested grid | Approx. tile diagonal | Physical pixel size per tile |
|---|---|---|---|
| 43-inch FHD | 2×2 | 21.5 in | 960×540 |
| 55-inch 4K | 2×2 | 27.5 in | 1920×1080 |
| 65-inch 4K | 2×2 | 32.5 in | 1920×1080 |
| 85-inch 4K | 3×3 | 28.3 in | 1280×720 |
| 98-inch 4K | 3×3 | 32.7 in | 1280×720 |
| 98-inch 4K (P1) | 4×4 | 24.5 in | 960×540 |

Recommended baseline tile resolution is 1280×720 physical pixels for dense desktop dashboards; warn below that threshold, but allow user override. Readability depends on content, scaling and viewing distance. EDID is advisory; manual size override is saved. Do not change the OS resolution or scaling automatically.

On layout shrink, preserve unassigned panel configurations in the profile and warn before deactivating live panels. On expansion, restore assignments where possible; empty cells remain empty. Reflow existing controls without unnecessary navigation or recreation.

### FR-03 — Independent browser views (P0)

Each occupied panel has its own WebView2 instance, navigation state, current URL, configured startup URL, zoom, status and lifecycle. Use a shared CoreWebView2Environment and default local browser profile for resource reuse and normal shared sign-in where origin and site policy permit. Multiple views are not a guarantee of separate OS renderer processes or isolated authentication identities.

Supported actions: navigate (HTTP/HTTPS), back, forward, reload, stop loading, edit startup URL, select/focus, set zoom and clear/reset panel assignment. Back/forward state is panel-specific. Zoom defaults to 100%; expose 50–200% plus reset, restore on navigation if the runtime changes it and persist per-panel desired values. Do not allow a zoom change in panel A to intentionally alter panel B.

A popup required by approved sign-in may open in a tracked user-visible browser dialog on the operator display using the appropriate profile; ordinary popups are blocked or require explicit operator action. Never silently transfer an authenticated session to an unrelated external browser. Provide a clear unsupported-authentication message and browser compatibility guidance where necessary.

### FR-04 — Fullscreen semantics (P0, critical)

Define three distinct presentation behaviors:
- NORMAL: selected segment shows application-owned navigation chrome when explicitly enabled.
- SEGMENT_FULLSCREEN: WebView fills exactly its assigned tile; all application chrome is hidden. Other tiles retain their bounds, mode and navigation state.
- DISPLAY_FOCUS: selected segment temporarily fills the target wall; previous grid and panel modes are retained for restoration.

Website fullscreen is orthogonal: a page may request fullscreen through the HTML Fullscreen API. Subscribe to ContainsFullScreenElementChanged and keep the WebView constrained to its existing assigned bounds; **never automatically maximize the wall or change Windows display topology**. If the segment is already in DISPLAY_FOCUS, the website may fill that existing full-wall viewport. HTML fullscreen must not alter unrelated panel state. Exit website fullscreen before exiting host focus when Esc is handled; provide an explicit controller restore path. Do not assume arbitrary web applications can enter fullscreen without a user gesture. App fullscreen is borderless rendering, not an injected document.requestFullscreen() call.

Keyboard shortcuts (when DDC has focus):
- F11: toggle NORMAL / SEGMENT_FULLSCREEN for the selected panel.
- Ctrl+F11: toggle DISPLAY_FOCUS for the selected panel.
- Esc: exit website fullscreen first if active, then display focus, then segment fullscreen on subsequent action as applicable.
- Ctrl+R / F5: reload selected panel; Ctrl+L: edit selected URL in controller; Ctrl+0: reset selected zoom.

Intercept applicable WebView accelerator events and WPF input handlers without globally hijacking other applications. Schedule expensive work outside synchronous accelerator callbacks. Provide visible controller equivalents and deterministic focus selection. Confirm no shortcut changes all panels unintentionally. Entering/exiting presentation must not steal focus from unrelated laptop work beyond explicitly initiated actions.

Display focus should resize/reposition the existing view, not create a second authenticated browser. Keep other views mounted where practical, hidden and not disposed; background website timers may be throttled by Chromium. Restore previous grid, mode and sessions, with no intentional reload. Page responsive resize behavior is expected.

### FR-05 — Authentication and browser state (P0)

Persist WebView2 user data in a writable directory scoped to the signed-in Windows user. Reuse normal site cookies, cache and local storage across restart according to website policies and expiry. No promise of indefinite sign-in, MFA compatibility or support for every IdP. Show normal interactive login flows. A browser profile is distinct from a layout profile. MVP uses one shared browser identity profile; P1 supports named separate identities under the same environment where supported.

Provide explicit clear-all browser data action with warning that all shared sessions may be signed out. No passwords, access tokens or cookie values in app configuration, logs or source code. Prefer read-only dashboard accounts and avoid high-privilege sessions on public-facing walls.

### FR-06 — Profile management (P0)

Create, name, duplicate, update, load and delete saved layouts with confirmation for destructive actions. Store schema-versioned JSON locally per Windows user. Profiles include stable display preference, optional physical-size override, layout, panel assignments, per-panel zoom, presentation preferences and refresh policy. Store startup URL separately from transient current navigation; do not automatically persist redirect/callback URLs. Save atomically via temp file and replacement; keep last-known-good backup. Validate schema, reject impossible grids and handle corruption with recovery UI, never silently overwrite unreadable user data. Restore last selected profile on app launch; automatic presentation launch is opt-in and requires a positively matched target.

### FR-07 — Reliability and status (P0)

Track each view using initialization, navigation and process events. Controller status: Empty, Initializing, Loading, Loaded, Navigation Failed, Recovering, Crashed, and operator-marked Authentication Required when applicable. Loaded means successful browser navigation, not guaranteed healthy backend, current data or successful authentication. Show last successful navigation timestamp; do not treat the absence of a page load as proof of stale dashboard data.

Default periodic reload OFF to preserve streaming updates, sessions and interactive filters. Allow optional per-panel periodic reload >=60 seconds, staggered across panels; suspend scheduled reload while the operator is interacting or authentication is in progress where detectable. Do not reload arbitrary POST forms or replay sensitive transactions. Provide manual reload.

On transient eligible navigation failure use bounded exponential retry (5, 15, 30, 60, 120 seconds; jitter ±20%; max five attempts), then wait for explicit retry or network-restored action with rate limiting. No automatic retry loops for certificate errors, authentication failures or policy denial. Respect Retry-After when available. Reset budget after successful recovery. A renderer failure may affect multiple WebViews; identify affected scope, recreate only affected views when supported and recover shared runtime failures with a single coordinated environment restart. Never claim per-panel fault isolation at the OS process level.

On target disconnect, pause/hide wall immediately when notified, keep controller accessible, preserve layout and do not relocate sensitive content to primary display. On reconnect to uniquely matched target, offer Resume (automatic only if explicitly enabled); if ambiguous, ask operator to select display. Recompute layout on mode changes.

### FR-08 — Lifecycle, diagnostics and packaging (P0)

Single instance per Windows user; second launch activates controller. Start/stop wall independently from app exit. Dispose controls and detach handlers when permanently removed; gracefully release child windows and resources. Do not kill shared unrelated Edge processes. During session lock, hide/pause presentation; on unlock, require safe target validation before resuming. Do not bypass Windows power or lock policies. Provide normal uninstall and optional user data cleanup; uninstall must not delete unrelated browser data.

Diagnostics include app/runtime versions, display topology, panel IDs, state transitions, sanitized failure codes, retry counts and process failures. Local rolling logs (proposed default 7 days / 20 MB total, whichever limit reached first). Never log full URL queries, fragments, userinfo, page content, credentials or cookies. Export diagnostics only by explicit operator action; redact sensitive hostnames/paths where practical and let user review before sharing.

## 8. Proposed technical architecture

Windows-first native desktop application; C# with supported .NET LTS and WPF; WebView2 Evergreen runtime; Win32 display APIs. Select current supported SDK versions at implementation time and pin NuGet package versions. No Electron, database, local HTTP server, backend API or service required. WebView2 still uses Chromium multiprocess architecture and consumes resources according to page workload.

```text
Windows user session
  Controller window (operator monitor)
      | command/state binding
  Application coordinator / profile repository
      | layout and lifecycle commands
  Presentation window (selected monitor)
      |-- Grid / layout engine
      |-- WebView2 panel 1
      |-- WebView2 panel 2
      |-- ...
      |-- WebView2 panel N
      |
  Shared WebView2 environment / local browser profile
      | direct HTTP(S) using authorized network access
  Existing dashboard web applications
```

| Component | Responsibility |
|---|---|
| App coordinator | Single source of truth, state transitions, orchestration and shutdown. |
| Display service | QueryDisplayConfig / monitor APIs, topology notifications, DPI conversion and stable target matching. |
| Layout engine | Pure deterministic grid calculations, validation and focus-mode geometry. |
| Controller view | MVVM bindings, schematic preview, configuration and commands. |
| Wall host | Native borderless placement, grid and safe display lifecycle. |
| Browser panel host | WebView initialization, navigation, zoom, fullscreen events, permissions and disposal. |
| Browser environment manager | Shared environment, profile directory and coordinated browser recovery. |
| Profile store | JSON validation, versioning, atomic writes and migration. |
| Recovery coordinator | Retry budgets, crash recovery and cancellation. |
| Diagnostics | Structured redacted local logging and export. |

Evaluate standard WPF WebView2 HWND hosting vs WebView2CompositionControl in the initial technical spike. Standard HWND controls have airspace constraints; avoid WPF overlays on top of live WebViews unless using a compatible composition approach. Prefer the simplest option satisfying focus, keyboard, performance and z-order tests. No framework-heavy architecture, event bus, dependency injection container or plugin system unless justified by implementation complexity. Browser calls run on the appropriate UI dispatcher; background I/O and timers must not block UI. Use cancellation tokens and avoid concurrent initialization/recovery races. Initialize panels in small batches (proposed concurrency 2–3) to avoid a startup spike.

Suggested project structure:
```text
PRD.md
README.md
src/
  DynamicDesktopConsole.App/       # WPF host and controller
  DynamicDesktopConsole.Core/      # Layout, models, state and contracts
tests/
  DynamicDesktopConsole.Tests/     # Unit and state-machine tests
  DynamicDesktopConsole.UiTests/   # Windows integration / smoke tests
docs/
  architecture.md
  test-plan.md
  security.md
.github/workflows/
  ci.yml
```
This is a proposed structure, not existing files.

## 9. Configuration contract (illustrative)

Use a single versioned local JSON document or one document per saved profile; implementation may choose either while preserving semantics. Example uses reserved example.com URLs, not production endpoints.

```json
{
  "schemaVersion": 1,
  "profileId": "sample-wall",
  "name": "Operations Wall",
  "display": {
    "preferredDeviceId": null,
    "physicalDiagonalInches": 55,
    "autoResumeOnReconnect": false
  },
  "layout": {
    "rows": 2,
    "columns": 2,
    "gapPx": 0
  },
  "browserProfile": "default",
  "panels": [
    {
      "id": "panel-1",
      "slot": 0,
      "name": "Service Health",
      "startupUrl": "https://example.com/dashboard",
      "zoom": 0.9,
      "mode": "segmentFullscreen",
      "refreshSeconds": 0
    },
    {
      "id": "panel-2",
      "slot": 1,
      "name": "Network",
      "startupUrl": "https://example.com/network",
      "zoom": 1.0,
      "mode": "segmentFullscreen",
      "refreshSeconds": 0
    }
  ],
  "autoStartPresentation": false
}
```

Validation: positive grid dimensions, supported maximum active views, unique panel IDs and assigned slots, valid HTTP(S) startup URLs without userinfo, zoom range 0.5–2.0, refresh 0 or >=60 seconds, no duplicate occupied slot, valid schema version. Persist dormant panels with unassigned/null slot if layout shrinks. Reject unknown newer schema without data loss; migration for known older schemas must preserve backup. No secrets in JSON. URL query parameters may contain secrets; avoid token-bearing URLs, warn on known sensitive parameter names, reject obvious credential-bearing startup URLs and redact diagnostics. Export policy must not serialize browser data.

Suggested storage: %LOCALAPPDATA%/DynamicDesktopConsole/{profiles,logs,webview2}; protect with normal Windows per-user filesystem permissions.

## 10. Security and enterprise compatibility

- Run with standard user privileges; no administrator or driver requirement for normal execution. Runtime installation may require enterprise IT approval.
- Preserve TLS certificate validation, browser sandbox, origin isolation, browser permissions, corporate proxy and network controls. Do not disable web security, certificate checks or sandboxing.
- Permit HTTP(S) navigation only for configured web content; HTTPS preferred. Reject file:, javascript:, data: and arbitrary external protocol launches as startup URLs. Handle necessary authentication redirects through documented runtime behavior with explicit user consent where required; never relax security globally.
- Disable native host objects and unrestricted web-to-host messages for arbitrary sites. If a trusted local UI requires messaging later, validate origin, schema and allowed commands; remote websites must not control the desktop.
- Deny camera, microphone, geolocation, notifications, downloads and external application launches by default unless explicitly enabled by a future approved policy. Allow only permissions needed for normal dashboard use; handle user-consented authentication separately.
- No credential harvesting, password logging, automatic screen capture, remote telemetry or background network calls unrelated to browser runtime and configured dashboards.
- Do not use personal or production URLs in repository samples. Review logs and configurations before sharing. Use separate dedicated low-privilege browser identities where supported and avoid showing PII/secrets on shared displays.
- Keep runtime patched through enterprise-approved Evergreen update channels. Provide a dependency inventory and release checksums; code signing is a recommended release/enterprise rollout requirement, not an assertion that a signing certificate exists.
- Normal dashboard access depends on DNS, VPN, proxy, firewall, SSO and organizational policy. Embedded browsers may be rejected by some authentication providers; test real integrations before adoption.

## 11. Non-functional requirements and measurement plan

All numeric values are **proposed engineering targets**, not measured results. Baseline: supported Windows 11 x64, modern 4-core/8-thread CPU or better, 16 GB RAM, hardware-accelerated graphics, external 4K60 display and a controlled local-network test fixture. Measure app and attributable WebView2 process tree, not all Edge processes on the computer. Record OS/runtime versions, DPI, refresh interval, number and type of dashboards, network conditions and CPU normalization.

| ID | Target / measurement |
|---|---|
| NFR-01 | Controller usable within 3 s p95 after warm start; 5 s p95 cold start with runtime present, across at least 20 runs. Excludes external network/auth time. |
| NFR-02 | Nine lightweight fixture views initialized and first navigation completed within 15 s p95 on local test network. Real dashboards measured separately. |
| NFR-03 | Grid and display-focus transitions complete within 300 ms p95 for host layout update; website rendering time measured separately. |
| NFR-04 | Host private working set <=150 MB when idle without live panels, stretch target. Aggregate app + runtime private working set <=1.5 GB with four light fixture views and <=3 GB with nine after 10 min warmup. Investigate overruns; real web workloads may exceed these values. |
| NFR-05 | App + runtime CPU average <=10% of total logical CPU capacity with nine light fixtures refreshing every 30 s, sampled over 10 min after warmup. Heavy graphs/video excluded and reported separately. |
| NFR-06 | 24 h soak test without unhandled crash, uncontrolled retry or unexplained blank wall; post-warmup memory growth <=20% under stable fixture workload. Extend to 72 h before operational rollout. |
| NFR-07 | No unintended tile overlap/gap, monitor spill or taskbar intrusion in supported configurations where OS permits. Test at 100%, 125%, 150%, 200% scaling and mixed DPI. |
| NFR-08 | Normal presentation and configuration work offline except for pages requiring network and first-time prerequisite installation. No cloud service dependency. |
| NFR-09 | Full keyboard-operable controller, accessible names, focus visibility and readable error text; WCAG-inspired contrast for controller chrome. |
| NFR-10 | Missing runtime, corrupt config, failed panel, unplugged display and unsupported authentication must produce recoverable operator-facing outcomes rather than silent failure. |

Fixture: nine independent responsive pages, each with static labels, 100-point SVG chart, small table, 30-second periodic update and a button invoking HTML fullscreen via user gesture. Host locally for testing only; no test server ships as a required production service. Benchmark representative authorized Grafana-like and other enterprise applications separately, recording behavior rather than assuming performance.

## 12. Acceptance criteria and test matrix

| ID | Given / when | Expected result |
|---|---|---|
| AC-01 | Laptop + 55-inch 4K TV in Extend mode; choose 2×2 | Four exact 1920×1080 physical-pixel regions at gap 0, independent pages, controller remains on laptop. |
| AC-02 | 98-inch 4K TV; choose 3×3 | Nine exact 1280×720 physical-pixel regions, no chrome in default clean mode. |
| AC-03 | FHD or odd-sized display / mixed DPI | All regions tile bounds correctly, no unintended overlap or missing edge pixels. |
| AC-04 | Panel A selected; press F11 | Only A toggles segment chrome; B–I bounds, URL and mode unchanged. |
| AC-05 | A webpage invokes HTML fullscreen | Fullscreen content remains within A; wall window bounds unchanged. Esc/controller exit restores normal page state. |
| AC-06 | Press Ctrl+F11 on B | B fills only target display; restore returns previous grid and preserves live state without deliberate reload. |
| AC-07 | Set A zoom to 75% and B to 125% | Values apply independently; persist after restart. |
| AC-08 | Navigate/reload A | No deliberate navigation or reload of B. |
| AC-09 | Save profile and restart | Layout, display preference, startup URLs, modes and zoom restored; valid browser session retained subject to site policy. |
| AC-10 | Select display with negative origin, portrait or 150% DPI | Correct placement and grid; controller and wall stay on intended displays. |
| AC-11 | Disconnect target during presentation | No sensitive content automatically appears on primary display; controller shows target missing; layout preserved. |
| AC-12 | Reconnect same display / ambiguous display | Correct identity match or operator confirmation; safe resume. |
| AC-13 | One eligible page fails navigation | Affected panel reports error and retries within cap; others remain usable. |
| AC-14 | Renderer/runtime crash | Affected views recover where feasible, bounded recovery, explicit error if exhausted. |
| AC-15 | Invalid certificate / denied permission | Secure failure shown; no silent override or infinite retry. |
| AC-16 | Corrupt JSON or future schema | Recoverable error and last-known-good option; original retained. |
| AC-17 | Authentication expires | Normal login or compatibility message; app does not extract credentials or bypass MFA. |
| AC-18 | Exit or stop wall | External display returned to desktop; no leaked owned windows; controller remains available when only wall stopped. |
| AC-19 | Lock Windows or change target resolution | Safe pause/hide on lock; recalculation or safe resume after verified topology. |
| AC-20 | Try non-HTTP(S) startup URL or malicious page bridge | Rejected / no privileged host actions; sanitized logs. |
| AC-21 | Shrink grid 3×3 to 2×2 then expand | Warning for deactivated panels; assignments recover; active panels do not reload unnecessarily. |
| AC-22 | 24 h controlled soak | Meets NFR-06; performance report includes host and runtime metrics. |

Unit tests: tile geometry property tests (odd dimensions, origins, orientation, gaps), layout/profile validation and migration, state machine, display matching, retry budget and cancellation, URL validation and redaction. Integration tests: real WebView2 navigation, popup handling, zoom, fullscreen API, accelerator handling, browser failure, DPI and topology. UI tests: controller workflows, accessibility and safe exits. Manual hardware tests: physical HDMI/DP hot-plug, 55/98-inch TVs or equivalent resolution displays, mixed DPI and enterprise-approved authentication. Simulated displays do not substitute for final physical display verification.

## 13. Delivery roadmap and release gates

| Milestone | Deliverables and exit criteria |
|---|---|
| M0 — Feasibility spike | WPF host, two then nine WebViews, actual fullscreen fixture, F11 containment, display focus and mixed DPI tests; verify WebView2 popup/auth flow and benchmark resource usage. Decide standard/composition control. |
| M1 — Core MVP | Display service, pure layout engine, controller + wall, seven presets, URL/zoom/navigation and independent fullscreen; AC-01–08 and AC-10 pass. |
| M2 — Persistence and recovery | Local profiles, browser session reuse, reconnect, retries, crash handling and logs; relevant AC-09 and AC-11–21 pass. |
| M3 — Release hardening | CI, security review, 24 h soak, representative compatibility checks, packaging, setup/troubleshooting documentation and checksum. All P0 criteria tested or documented release-blocking defects resolved. |
| M4 — P1 enhancements | 4×4/custom layouts, merged cells, drag/drop, named browser profiles, import/export, opt-in startup/keep-awake. Prioritize after MVP feedback and 16-view resource validation. |
| M5 — P2 evaluation | Multiple presentation displays, schedules and authenticated remote control if demand justifies added complexity. |

CI proposal: Windows runner restores pinned dependencies, builds Release x64, runs unit tests and packages versioned artifacts; UI/hardware tests run on a suitable interactive Windows environment. No credentials committed. Do not introduce automatic publication or deployment until release policy is agreed.

Packaging proposal: framework-dependent ZIP portable-style package where prerequisites are present, optionally self-contained Windows x64 build and approved installer. Evergreen WebView2 runtime remains a prerequisite; detect missing runtime and guide installation. Portable-style means no app installer required for that distribution, not a guarantee of one standalone executable or zero system dependencies. Normal run does not require elevation. Support only Windows builds still receiving vendor security updates; Windows 10/ARM64 support is deferred pending policy and testing.

## 14. Success metrics

- First-time operator can configure a four-dashboard wall within 3 minutes excluding site sign-in and prerequisites, validated with at least five representative usability trials.
- At least 90% of test operators correctly distinguish segment fullscreen from display focus without documentation after onboarding.
- 100% of P0 acceptance criteria pass before MVP release; no unresolved high-severity security or wrong-display defect.
- Controlled 24 h soak and NFR measurements recorded; deviations require documented remediation or explicit product-owner acceptance.
- No unnecessary backend infrastructure and no privileged runtime requirement in supported setup.

No external analytics by default. Measure these through local QA and consented operator feedback.

## 15. Risks and mitigations

| Risk | Mitigation |
|---|---|
| Site disallows embedded user agents or requires unavailable auth capabilities | Test approved sites early; document compatibility and do not bypass IdP policy. |
| Chromium pages dominate CPU/RAM | Shared environment, staged startup, no duplicate preview browsers, reasonable grid cap, per-panel refresh off by default, profiling and GPU acceleration. |
| Shared runtime crash impacts several panels | Coordinated process-failure handling and bounded restart. |
| WPF airspace/focus limitations | Validate native/composition approach in M0; use controller-based actions instead of overlays. |
| EDID unreliable or device identifiers change | Manual diagonal, stable matching hints, explicit selection on ambiguity. |
| TV overscan or incorrect Windows DPI makes content unreadable | Provide tile estimates and zoom; document TV PC/Just Scan mode and OS scaling; do not change display settings silently. |
| Sensitive content displayed to unintended audience | Explicit target selection, safe disconnect and lock behavior, read-only accounts, no auto-fallback. |
| Corporate software restrictions | Approved packaging, standard user privileges, signed release when feasible, runtime prerequisite and IT policy compliance. |
| Website timers throttled or navigation appears healthy despite stale data | Document limitations; leave streaming dashboards intact and distinguish browser state from service health. |

## 16. Decisions and open questions

Proposed baseline decisions (require owner validation, not prerequisites for drafting): Windows-first; English UI; C#/.NET LTS + WPF/WebView2; one external target and nine panels in MVP; JSON storage; shared identity by default; no backend; dark/light controller; zero-gap clean wall; manual grid override; no cloud telemetry.

Open items for M0:
- Representative target hardware, exact Windows edition/build and endpoint software restrictions.
- Website compatibility matrix including SSO/MFA, proxy and any client certificates.
- Whether nine real production dashboards fit the resource targets; establish measured baseline before promising capacity.
- Whether named separate identities and custom merged cells should move from P1 to P0.
- Whether unattended reconnect/startup and session lock policy are permitted by operational security requirements.
- Distribution and signing ownership; decide license explicitly before distribution as open-source software. Public repository visibility alone does not grant a license.

## 17. Technical references

- [WebView2 fullscreen event](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2.containsfullscreenelementchanged)
- [WebView2 WPF control](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.wpf.webview2)
- [WebView2 multiple profiles](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/multi-profile-support)
- [WebView2 process model](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/process-model)
- [Windows high-DPI desktop development](https://learn.microsoft.com/en-us/windows/win32/hidpi/high-dpi-desktop-application-development-on-windows)
- [Windows display hardware guidance](https://learn.microsoft.com/en-us/windows-hardware/design/component-guidelines/display)

## 18. Definition of done

The MVP is ready when a standard Windows user can select an authorized extended display, configure four or nine independent web dashboards, toggle fullscreen within each tile, temporarily focus a dashboard on the entire target display, restore the original grid, save and reopen the configuration, and handle common display/browser failures without a server or driver. All P0 acceptance criteria, security checks and documented performance gates must be satisfied. The product remains a browser presentation utility, not a replacement for monitoring systems or corporate security controls.
