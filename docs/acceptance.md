# Windows acceptance runbook

Use a dedicated standard Windows test account. Record commit, package checksum, OS build, hardware/GPU, logical processors, RAM, runtime version, connector, orientation, refresh rate, resolution, DPI, fixture network and physical diagonal. Use only authorized dashboards. Keep an observer at the operator display during disconnect and session tests.

| PRD criteria | Procedure and required evidence |
|---|---|
| AC-01–03, 10 | On extended FHD and 4K displays run all seven presets, including portrait and negative origins. Verify pixel boundaries, seams and taskbar coverage at 100%, 125%, 150%, 200% and mixed DPI. Compare 2×2 and 3×3 with 1920×1080 and 1280×720 tiles on 4K. |
| AC-04–08 | Enable normal chrome in one panel. Focus the actual browser, press F11, Ctrl+F11 and Esc. Repeat using controller buttons, including the fixture fullscreen button with a physical user gesture. Record adjacent bounds, independent zoom, current page and live fixture instance across transitions. |
| AC-09, 16–18 | Save, duplicate, restart and load. Verify cookies with an approved site, zoom and startup addresses. Corrupt a disposable JSON, try a future schema and recover the backup. Check approved sign-in popup, MFA expiry, clear-all, delete and clean shutdown. Test second launch activation and missing runtime on a clean machine. |
| AC-11–12, 19 | While displaying identifiable harmless fixtures, unplug HDMI/DP, change orientation and resolution, duplicate, lock and unlock. Observe both screens for transient disclosure. Test same-port reattach, swapped outputs, ambiguous identity and opt-in auto-resume. |
| AC-13–15, 20 | Interrupt fixture network, restore it, cancel during recovery, deny permission and use an invalid test certificate. Confirm bounded retries, no secret-bearing diagnostics and unaffected neighbors. End only a disposable test renderer, then the dedicated test browser process; verify bounded recovery and controller availability. |
| AC-21 | Start nine panels, shrink to four, cancel once, then confirm. Expand and inspect restored assignments and unchanged live documents in retained views. |
| AC-22 and NFR-01–06 | Benchmark idle, four and nine fixture views. Run 20 cold and 20 warm starts and record controller usable, first navigation complete in all nine and focus/grid host layout times. Calculate p95. After ten minutes warmup collect ten minutes of CPU/private working set. Run the nine-view fixture wall for 24 hours; record host and attributable runtime metrics, operator observations, retries and errors. Compare against PRD section 11, including the 20% memory-growth threshold. Repeat for approved enterprise pages separately. |
| NFR-08–10 and usability | Exercise offline configuration, keyboard-only flow, light/dark and contrast settings, screen reader names and focus. Observe five representative first-run trials and record completion time and fullscreen comprehension. |

For resource measurements run `tests/Measure-Wall.ps1 -HostProcessId <PID> -Panels 9 -Minutes 1440 -OutputCsv <new-path.csv>` in PowerShell on the test PC. The sampler follows only the selected host and its WebView2 descendants. Store the raw CSV beside the run record. Document any missing samples or process churn. A completed sampler alone cannot establish that the wall remained visually correct.

## Architecture and dependency inventory

The .NET 10 WPF controller owns saved configuration, target identity and the wall lifecycle. QueryDisplayConfig maps each GDI source to a target device path. Multiple paths on one source prevent automatic selection. The wall uses physical Win32 placement and converts deterministic pixel boundaries to WPF units at its actual DPI. Disconnects and locks close the wall. Reconnect can recreate browsers from startup addresses. Grid and display-focus changes reuse retained controls.

The standard HWND-backed WebView2 was chosen because tile chrome occupies a separate layout region, errors replace the browser, and all wall controls live in the controller. Composition hosting adds complexity without a current overlay requirement. Mixed-DPI focus, keyboard forwarding and airspace still require interactive validation. A shared Evergreen environment stages initialization two controls at a time. No application server or external browser is needed.

Production dependencies are the .NET 10 Windows Desktop Runtime, Microsoft's WebView2 .NET SDK and native loader (version and content hash in src/App/packages.lock.json), and the separately serviced Evergreen runtime. The application disables host objects and web messages, denies permission and download requests, cancels external schemes and certificate errors, and blocks unapproved popups. Diagnostics use generated IDs, state and error codes. The package is unsigned. Distribution licensing and enterprise signing ownership remain owner decisions.

## Independent desktop viewports

Each panel owns a WebView2 target and its desktop metrics override. The wall allocates physical tile bounds. A WPF canvas centers the live HWND below optional chrome. Fit uses the smaller physical width/height ratio, optionally capped at one. Chromium's desktop emulation receives the logical screen and viewport dimensions, desktop input mode, baseline DPR 1 and a uniform compositor scale. WebView2 handles hit testing and keyboard input.

Browser zoom alone changes content density and cannot define screen dimensions. Rasterization scale alone changes pixel density and cannot define an independent logical monitor. Native Viewport clears the metrics override. Browser zoom remains per view. Fit and focus reconfigure the existing target. Popups retain normal operator-window geometry and the shared identity.

Run the fixture in a 2×2 and 3×3 wall. At 100% browser zoom check innerWidth, innerHeight, screen.width, screen.height, DPR, the 1200px desktop media query, corner target, text input, scrolling and fullscreen. Repeat with different resolutions in adjacent panels and after returning to Native. The Windows CI DPI matrix temporarily switches the sole disposable virtual display through 96/120/144/192 DPI, reads HWND DPI and native browser DPR and restores the starting mode. A runner-reported unavailable level needs a corresponding hardware run.
