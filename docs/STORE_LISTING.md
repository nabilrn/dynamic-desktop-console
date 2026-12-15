# Microsoft Store Submission Guide — Dynamic Desktop Console

## 1. Partner Center Identity Setup

Once you reserve **Dynamic Desktop Console** in [Microsoft Partner Center](https://partner.microsoft.com/dashboard), copy your assigned identity values from **Product management → Product Identity**:

- `Package/Identity/Name` (e.g., `12345Publisher.DynamicDesktopConsole`)
- `Package/Identity/Publisher` (e.g., `CN=XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX`)
- `Package/Properties/PublisherDisplayName` (your registered publisher name)

Set these three optional GitHub repository variables under **Settings → Secrets and variables → Actions → Variables**:

- `STORE_PACKAGE_IDENTITY`
- `STORE_PUBLISHER`
- `STORE_PUBLISHER_DISPLAY_NAME`

Every subsequent CI run on `.github/workflows/windows.yml` will automatically output a Store-ready, self-contained **`DynamicDesktopConsole-<version>-win-x64.msix`** artifact signed automatically by Microsoft upon Store upload.

## 2. Store Listing Copy

- **App Name:** Dynamic Desktop Console
- **Category:** Utilities & tools / Productivity
- **Short Description:**
  Turn any external monitor or 4K TV into a fast, resilient multi-panel web dashboard wall with live console previews, independent virtual viewports, and one-click session sharing.
- **Privacy Policy URL:**
  `https://github.com/nabilrn/dynamic-desktop-console/blob/main/PRIVACY.md`
- **Support URL:**
  `https://github.com/nabilrn/dynamic-desktop-console/issues`
- **Store Icon (300×300 PNG):** `packaging/msix/Assets/StoreListingLogo.png`

## 3. Notes for Certification (Copy into Partner Center)

> **Capability justification (`runFullTrust`):**
> Dynamic Desktop Console is a WPF desktop wall controller that enumerates physical displays, places borderless presentation windows accurately across multi-monitor DPI setups via Win32 display APIs, and hosts multiple Microsoft Edge WebView2 panels with per-panel virtual viewports and crash recovery.
>
> **How to test:**
> 1. Launch Dynamic Desktop Console.
> 2. Click any tile in the 2×2 preview grid to open the panel inspector, enter any public HTTPS URL (for example `https://example.com`), and click **Apply**.
> 3. If testing on a single-monitor machine, open **Settings** in the bottom-left sidebar and check **Allow primary display (testing)**, then select the display from the bottom bar and click **Go Live**.
> 4. Press `Esc` to restore grid / exit fullscreen, or click **Stop** in the controller to close the presentation wall.

## 4. Pre-Upload Local Verification (WACK)

Before uploading the `.msix` to Partner Center, optionally run **Windows App Certification Kit (WACK)** from the Windows SDK on a local Windows 10/11 machine to verify manifest compliance and clean launch/shutdown behavior.
