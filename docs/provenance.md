# Source provenance

The public repository starts from a sanitised snapshot of verified source commit `ad4b24109f28cd17cfb795e4015d9c6e224a995b`. The original history is retained privately because commit metadata and deployment documents contain host-specific information. Private Git objects, deployment reports, logs, configurations and historical binary/source bundles are not included in the public history.

The plugin implementation, project file, lock file and embedded HTML/JavaScript are byte-identical to that commit. `release-1.1.0.0-provenance.json` records their SHA-256 hashes. Public documentation and test/release tooling are separate changes; no functional or embedded plugin change is included in this release.

The retained ZIP has SHA-256 `c83beb013bbe8477611218bb4334001fed5bd7c88fbd121da49caa4d735d73e3`. Its DLL has SHA-256 `c5e3ce09ee4ecaf075490135151a6b3dd25bf75f70d4de45268f8a54f707c417`. The package's original source-commit field is retained. The public release tag identifies the public snapshot and its provenance record, not a rewritten copy of the private history.

A normal rebuild from the public commit may have a different source revision or debug identifier. The original release asset is therefore preserved rather than replaced by a same-version rebuild. Future implementation changes require a new version.

The test harness uses synthetic media and generated passwords. Public screenshots come from disposable Jellyfin instances, not a personal media collection.
