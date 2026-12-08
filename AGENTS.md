# Resuming Dynamic Desktop Console

Read PRD.md in full, then PROGRESS.md and TASKS.md. Fetch origin and check out `develop/desktop-mvp`. Inspect the draft PR and the **push** workflow on the current branch SHA. The repository began at 9d8492a with the PRD alone. All source and test projects are now in DynamicDesktopConsole.slnx.

Use .NET 10 LTS and the locked WebView2 SDK. Follow the README for locked restore, Release build, portable checks, Windows smoke suite and packaging. Keep the single shared browser identity under the DDC per-user folder. Geometric calculations use physical pixels. Never automatically rehome a wall to another display. Preserve retained live views across layout and focus changes.

Record evidence by exact revision and runner or physical machine. A successful virtual Windows run supports the assertions printed by its tests. Physical display, production authentication, operator and baseline performance gates require the observations in docs/acceptance.md. Add fresh evidence to PROGRESS.md and close corresponding items in TASKS.md. Commit and push incremental changes to the development branch. Main merges and production releases require explicit approval.
