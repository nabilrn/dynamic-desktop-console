# Privacy Policy — Dynamic Desktop Console

**Effective Date:** December 15, 2026

Dynamic Desktop Console is a local Windows desktop application for organizing and displaying web dashboards across monitors and TV walls.

## Data Collection

Dynamic Desktop Console **does not collect, sell, transmit, or share** personal data, usage analytics, crash telemetry, or browsing activity with the developer or any third party.

## Local Storage on Your Device

All application state stays strictly on your Windows device under `%LocalAppData%\DynamicDesktopConsole` (or the app's isolated MSIX package storage when installed from the Microsoft Store):

- **Saved layout profiles (`profiles/`):** panel names, grid layouts, startup URLs, zoom levels, viewport settings, and display preferences you configure.
- **WebView2 browser profile (`webview2/`):** cookies, cache, and sign-in sessions managed locally by the Microsoft Edge WebView2 Runtime for the websites you choose to open.
- **Console preview snapshots (`previews/`):** local JPEG thumbnails rendered on your device to display panel previews inside the console.
- **Diagnostic logs (`logs/`):** local operational logs (URL credentials and query tokens are redacted). Diagnostics are never uploaded automatically; they are only exported if you explicitly click **Export diagnostics**.

You can remove all local browsing sessions and cached preview thumbnails at any time from **Settings → Clear browser data**, or by uninstalling the application.

## Third-Party Websites

Dynamic Desktop Console displays third-party web pages and dashboards that you explicitly configure via Microsoft Edge WebView2. Those websites operate under their own privacy policies and authentication mechanisms.

## Contact & Support

If you have questions about this privacy policy or want to report a security or privacy issue, please open an issue on GitHub:
https://github.com/nabilrn/dynamic-desktop-console/issues
