# Release verification

Version 1.1.0.0 retains the ZIP recorded in [source provenance](provenance.md). The public release tag points to `3088112f24070b55312691cbcb6a7f9fcd5e8efc`. Plugin implementation and embedded resources match the original verified source; publication changes affect documentation, catalogue metadata and test/release tooling.

## Automated checks

- Release build: no warnings or errors; assembly and file versions are 1.1.0.0.
- Unit suite: 70 tests passed on ext4 and 70 on disposable XFS.
- Fault injection: nine SIGKILL preparation/publication/receipt boundaries recovered, plus interrupted HTTP chunk recovery.
- Live Jellyfin 12.4.0: API authentication, two-administrator isolation, API-key rejection, interruption/restart recovery, Unicode naming and external subtitle discovery passed.
- Browser suite: Chromium desktop and mobile emulation passed selection, keyboard controls, accessible labels, pause/reload/resume, wrong-middle-content rejection and lost-finalisation-response recovery.
- A genuine 4.20 GiB transfer through Nginx passed. The final local source run measured 81.33 MiB/s during transfer and 17.6 seconds for finalisation. Physical power loss was not tested.

Hosted [CI](https://github.com/FabianFig/jellyfin-media-upload/actions/runs/48467095939) and [release gates](https://github.com/FabianFig/jellyfin-media-upload/actions/runs/48467107797) passed. The hosted release artifact matched the retained ZIP, tracked manifest and exact source-commit gate record. Initial workflow setup failures were corrected by installing ffmpeg and granting the release job the access GitHub requires to read draft assets.

## Published installation

Disposable Jellyfin 12.4.0 downloaded the public manifest and installed the ZIP through its package API. The installed DLL SHA-256 matched the retained artifact, the plugin loaded as Active, and first-run upload destinations were empty until explicitly authorised.

The catalogue displayed the film/upload artwork, Fabian Figueroa attribution, Media Upload repository link and version 1.1.0.0. A browser upload of a small valid synthetic MP4 and SRT completed; Jellyfin discovered the movie and external subtitle. Finalisation replay returned the existing successful outcome.

A separate manually installed copy recognised the public repository without restart or reinstall. Its DLL, licence and notice remained unchanged. Jellyfin refreshed local catalogue metadata and cached artwork. No production installation was used for these tests.

The privacy audit covered all objects in the original local history and the separate public repository. The public history excludes private deployment documents, configuration, logs and historical bundles. A separate editorial review covered public documentation, issue templates, release notes and catalogue text.
