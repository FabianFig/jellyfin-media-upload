# Contributing

Keep changes focused on movie and subtitle uploads. Describe the problem, expected behaviour and a synthetic reproduction before proposing a larger change.

Use .NET 10 and the locked dependencies. Run the checks described in the README. Filesystem, authentication, recovery and integrity changes need regression tests that exercise the failure they fix. Do not weaken durability or containment checks to improve benchmark results.

Do not include credentials, server configuration, personal paths, real media or generated build output. Use generated test passwords and disposable storage. Never point the test harness at a live server.

Documentation uses British English. Keep instructions direct and preserve API names and code identifiers. Contributions are submitted under GPL-3.0-only.

## Releases

`Directory.Build.props` is the version and target-ABI source. Functional or embedded-resource changes need a new four-part version and the relevant regression checks. A release tag must match that version and point to the verified source commit.

Version 1.1.0.0 retains an existing verified ZIP. Do not rebuild or replace that release asset under the same version. Its public manifest, artwork and documentation may be maintained separately. Packaging verifies its fixed checksum and unchanged implementation files; future versions use the build path after the full release gates pass.

Open a pull request and wait for the required `verify` check before merging. The [maintenance guide](docs/maintenance.md) describes upgrade checks, compatibility verification and draft release preparation.
