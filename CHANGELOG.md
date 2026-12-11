# Changelog

## 0.1.4 — live panel zoom controls

- Add selected-panel minus/plus controls, direct percentage apply (including Enter), reset and per-panel zoom readouts in the controller preview.
- Changes apply to the existing WebView without navigation or changes to the other panels; Save profile retains zoom.
- Add packaged-controller regression checks for live zoom, reset and persistence.

## 0.1.3 — certificate compatibility

- Offer an explicit verified session certificate exception for eligible private IPv4 certificate name mismatches.

## 0.1.2 — connection diagnostics

- Add private HTTP regression checks, WebView2 baseline comparison and redacted connection diagnostics.

## 0.1.1 — independent desktop viewports

- Default each panel to a 1920×1080 logical desktop. Save custom or preset desktop sizes, aspect-preserving fit, and Native Viewport mode per panel.
- Retain the live browser across logical resolution, fit, fullscreen and grid changes. Added Windows input and DPI checks against a deterministic page.

## 0.1.0 — Windows MVP development build

- Added an operator controller and one borderless, DPI-aware presentation wall with up to nine independent WebView2 panels.
- Added extended-display discovery, identification, seven adaptive grid presets, segment and HTML fullscreen containment, and reversible display focus.
- Added per-panel navigation, zoom, refresh and bounded recovery. Shared browser data supports normal interactive authentication and consented popups.
- Added schema-versioned profiles, atomic backups, dormant assignments, disconnect and lock handling, and redacted diagnostics.
- Added Windows build and packaging automation, SHA-256 checksums, portable and real-browser checks, a local fixture and a physical acceptance runbook.
