# Dynamic Desktop Console

Dynamic Desktop Console presents up to nine independent web dashboards on one extended Windows display. The controller stays on the operator's desktop. Each dashboard has a real browser viewport, its own navigation history and zoom, and access to a shared per-user browser profile.

## Windows installer

Download the installer from the latest successful [Windows build and verification run](https://github.com/nabilrn/dynamic-desktop-console/actions/workflows/windows.yml?query=branch%3Adevelop%2Fdesktop-mvp). Run DynamicDesktopConsole-Setup-x64.exe and open **Dynamic Desktop Console** from Start. The unsigned development installer installs for the current user and supports removal through Installed apps. It requires the x64 .NET 10 Desktop Runtime and Microsoft Edge WebView2 Evergreen Runtime.

## Install and run

Use a supported Windows 11 x64 system with the .NET 10 **Desktop Runtime** (x64) and Microsoft Edge WebView2 Evergreen Runtime. Install prerequisites through your organization's approved channels. Download the artifact from a successful **Windows build and verification** run, extract the outer Actions archive, and compare the inner ZIP's SHA-256 with the adjacent checksum using `Get-FileHash -Algorithm SHA256`. Extract the inner ZIP to a writable folder, then launch `DynamicDesktopConsole.exe`. This development package is unsigned.

1. Press Win+P and choose **Extend**. Open the controller and choose **Identify displays** to confirm the target. Explicit primary-display testing is available for a single monitor.
2. Choose the target and grid. Enter the diagonal if the display omits or misreports its size. **Use suggested grid** applies the recommendation. The tile dimensions are physical pixels. Virtual Desktop fits a 1920×1080 desktop into each tile by default.
3. Select a tile, enter its name and HTTP(S) startup URL, and choose **Apply assignment**. Repeat for other tiles. Select **Save profile**, then **Start / Resume wall**. Sign in directly in the browser. Only use approved sites and accounts.
4. Use **Toggle segment fullscreen** to show or hide the selected tile's navigation controls. **Focus on display** enlarges that tile. **Restore grid** restores its neighbors. **Exit website fullscreen** exits a webpage's own fullscreen mode.
5. Use **Stop wall** to return the display to the desktop. Save profile changes before closing. Last-used saved layouts reopen on launch. Automatic start and reconnect require a saved preference and a uniquely matched external display.

| Shortcut while DDC has focus | Action |
|---|---|
| F11 | Toggle selected segment chrome |
| Ctrl+F11 | Focus or restore selected panel |
| Esc | Exit website fullscreen, display focus, then segment fullscreen on successive presses |
| Ctrl+R or F5 | Reload selected panel |
| Ctrl+L | Edit transient navigation address in controller |
| Ctrl+0 | Reset selected zoom to 100% |

## Browser rendering modes

Select a tile, choose **Virtual Desktop** or **Native Viewport**, then **Apply assignment**. In Virtual Desktop choose a resolution or type a custom width and height, e.g. `1600x1000`. **Fit entire desktop** centers the complete image and scales it up or down. **Shrink only** caps magnification at one physical pixel per desktop pixel at 100% browser zoom. Both preserve aspect ratio. Extremely small custom desktops on large walls are centered at Chromium’s maximum 10× compositor magnification. Unused space stays black. Zoom remains a separate browser setting. At 125% browser zoom, a 1920×1080 desktop exposes a 1536×864 CSS viewport and the same 1920×1080 screen. Save the profile to keep your choices. Existing profiles without rendering settings open with the Full HD Virtual Desktop default.

Select a panel in the controller preview and use **− / +** to decrease or increase its browser zoom by 10 percentage points, or type a value and press Enter / **Apply zoom**. **Reset zoom** returns it to 100%. Changes apply live to the selected panel without intentional navigation; other panels retain their own zoom. The preview displays each assigned panel's percentage. Use **Save profile** to retain the setting across restarts. Zoom range: 50–200%.

Native Viewport follows the physical tile and the monitor's DPI. It is useful for sites whose responsive layouts are preferred on a smaller tile. Switching rendering modes, changing resolution or focusing a panel preserves its live document.

## Certificate name mismatch

For a private IPv4 HTTPS address explicitly opened by the operator, DDC may offer a session-only certificate exception if the hostname does not match the server certificate. The default is No. Compare the displayed SHA-256 fingerprint with a trusted administrator-provided fingerprint and proceed only if authorized. The approval applies to the host and certificate for the current shared browser session, including other ports; it is not saved in profiles. Other certificate errors remain blocked. Prefer the DNS hostname on the certificate or a correctly issued IP SAN certificate. No global TLS validation bypass.

## Panel health indicators

The controller preview reports each assigned panel independently: Healthy, Loading, Retrying, Auth Required, Failed, or Stopped. It also shows the most recently completed top-level HTTP response when WebView2 provides one, and the selected panel's last successful top-level navigation time. Authentication-required is an operator marker. **Healthy means the browser completed its top-level navigation successfully; it does not prove that dashboard APIs, WebSockets, embedded panels, or displayed telemetry are current.** Data freshness requires an application-specific heartbeat or timestamp and is not inferred by DDC.

## Operator notes

**Loaded** records successful top-level navigation. A dashboard can still display stale data or a sign-in screen. Mark authentication required during sign-in. Periodic refresh defaults to off. Automatic retries use a bounded budget for transient transport and eligible HTTP failures on known operator-initiated GET navigations. HTTP 429 and 503 responses can extend the delay through Retry-After. Automatic refresh only revisits a known GET and pauses while the view has keyboard focus or is marked for authentication. Use manual reload for other pages.

Profiles keep configured startup addresses separately from current browsing. Save ordinary dashboard addresses and avoid signed links. Normal sessions share the same Windows-user WebView2 cookie store and remain subject to expiry, MFA, proxy and IdP policy. User-initiated HTTP(S) popups require approval. Some providers disallow embedded browsers. Consult your identity administrator for compatibility. Clearing shared browser data can sign every dashboard out.

If the display disappears or Windows locks, use the controller to select or resume the verified target. Check Windows display settings and the TV's PC/Just Scan setting for clipping. If a profile is unreadable, load the offered backup as a new copy. An unreadable original is preserved. Use **Export diagnostics** for local troubleshooting and review the ZIP before sharing.

The application runs as a standard user. Its JSON profiles, rolling logs and dedicated browser data live under `%LOCALAPPDATA%\DynamicDesktopConsole`. To uninstall, close DDC and delete the extracted application directory. To also erase DDC profiles and shared sessions, delete only that DDC user-data directory.

## Build and verify

Install the SDK in `global.json`. From the repository root run:

```powershell
dotnet restore DynamicDesktopConsole.slnx --locked-mode
dotnet build DynamicDesktopConsole.slnx -c Release --no-restore
dotnet run --project tests/CoreChecks -c Release --no-build
dotnet publish src/App -c Release --no-restore --self-contained false -o artifacts/app
```

On a Windows test desktop run `python tests/fixture/serve.py` with OpenSSL on PATH in a second terminal, then `dotnet run --project tests/WindowsChecks -c Release --no-build`. The suite opens fixture windows on the primary screen, uses a temporary browser profile and closes the windows on completion. The fixture server is only a test dependency.

See [PROGRESS.md](PROGRESS.md) for verified evidence, [TASKS.md](TASKS.md) for open release gates and [the acceptance runbook](docs/acceptance.md) for physical tests.
