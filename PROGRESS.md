# Development checkpoint

Branch `develop/desktop-mvp` tracks draft [PR #1](https://github.com/nabilrn/dynamic-desktop-console/pull/1). Initial commit `9d8492a` contained only the PRD. Code, tests, evidence and packaging are maintained on the development branch. The next acceptance work is in TASKS.md.

## Cloud evidence

- Core checks pass on Linux and hosted Windows. The suite exercises 7,000 generated grids, URL validation, retry cap and jitter, dormant assignments, atomic saves, backup loading and preservation of corrupt/newer-schema originals.
- On hosted Windows, commit `1813ec4` verified nine live browsers, independent zoom, HTML fullscreen through a focused fixture button, neighbor document identity, display focus/restore and shrink/expand. The initial test timed out without a focused user gesture. [Windows run](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48029741963)
- Commit `c19210d` verified the packaged controller's accessible editor, save, second launch, Stop and graceful exit. The test also terminated its dedicated browser and renderer and observed successful recovery. [Windows run](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48030155687)
- Commit `f683590` passed the native placement regression. A requested out-of-bounds move hid the wall on the hosted Windows display. [Windows run](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48030537696)

- Commit `b529503` passed the full Windows workflow. CI uploaded and retrieved the ZIP, matched SHA-256, extracted it and exercised the packaged controller. Native browser F11/Ctrl+F11/Esc, fixture sign-in popup consent and shared storage, invalid certificate cancellation, geolocation denial and HTTP 503 recovery respecting Retry-After passed. The Release build reported zero warnings and errors. The retry test now observes the actual TLS cancellation event before starting the next request. [Verified Windows run and artifact](https://github.com/nabilrn/dynamic-desktop-console/actions/runs/48031822657)

## Resume point

Application and test code through `b529503` are verified on hosted Windows. Subsequent workflow pinning and checkpoint documentation are tracked on the branch. Use the latest green **Windows build and verification** run on its tip for the evaluation binary. Start with the physical test matrix and record hardware, raw measurements and observed failures in a new evidence entry. Do not repeat completed cloud checks manually unless the application or environment changes.

## Release assessment

The hosted runner has one virtual target. Actual external-display behavior, managed-site authentication, the controlled 24-hour soak, performance targets and operator trials remain unverified. No production release has been approved. Use the Windows workflow artifact from a passing push run for evaluation and the acceptance runbook for physical evidence.
