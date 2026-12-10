# Maintenance

## Upgrade checks

Run `scripts/verify-release.sh` before releasing an implementation change. Its upgrade test installs the published 1.1.0.0 ZIP into disposable Jellyfin 12.4.0, creates a partial upload and a completed batch, then installs the candidate through Jellyfin's package API.

The test checks library IDs and settings, explicit destination authorisation, committed offsets and chunk digests, permanent receipt replay, administrator ownership, resumed movie/subtitle content and cancellation. Results are included in the CI artifacts and the commit-bound release gates.

While the source version is still 1.1.0.0, the test compiles a temporary 1.1.0.1 candidate to exercise version selection. It is served only on a disposable Docker network and is never published. This is a state-preservation test, not verification of a new release. Future source versions use their actual version and must be newer than the baseline.

For a shorter run, use `python3 scripts/test-upgrade.py`. It needs Docker and network access to obtain the checksum-verified baseline and pinned images. It creates generated administrator credentials, uses a dynamically allocated loopback port and cleans up only its own containers and network. Fixtures stay under `.test-artifacts/upgrade/`.

## Completion history

The 8,192-completion limit applies across the plugin's recovered destinations. Receipts are permanent; there is no supported compaction or reset operation. Review receipt growth before approaching the limit. A future capacity display needs its own implementation change and versioned release.

Receipts are stored under each ingestion root at `.grab/jellyfin-media-upload/.receipts/`. A host-side inventory can count JSON files there, including retained roots whose upload destination is disabled. This is an inventory rather than validation of the records. Do not delete receipts to make room: doing so loses the recorded outcome used to reconcile old batches.

## Backups

A Jellyfin configuration backup does not include ingestion directories mounted elsewhere. Include all of these in the backup plan:

- The complete Jellyfin configuration, databases and plugin configuration.
- Committed media in every ingestion root.
- Hidden `.grab/jellyfin-media-upload` directories, including sessions, journals, digests and `.receipts`.
- The Compose configuration, environment inputs and exact image reference needed to restore the service.

Before creating a destination or restoring files, verify that its intended filesystem is mounted. Preserve ownership and permissions. For a consistent pre-upgrade backup, stop Jellyfin during capture, or use coordinated storage snapshots that cover the configuration and ingestion state together. Independently copying live databases and staging files is not a consistent recovery point.

Test restoration into separate directories and an isolated Jellyfin instance. Check completed receipt replay, partial-upload recovery and published movie/subtitle hashes. Keep production media and newer receipts when rolling back; restoring an older configuration must not silently discard uploads committed since the backup.

## Jellyfin compatibility

Before declaring another Jellyfin version supported, run the complete suite against its pinned image and matching SDK/API references. Check catalogue installation, artwork and attribution, named-administrator authentication, API-key rejection, upload/resume, finalisation recovery, external subtitle discovery and browser navigation. Record the tested version and filesystem; do not infer compatibility from a successful build.

## Repository and releases

Changes to `main` go through pull requests with the `verify` GitHub Actions check passing against an up-to-date base. No independent approval is required for this single-maintainer project. Force pushes and branch deletion are blocked. Release tags matching `v*` cannot be moved or deleted under the active tag ruleset.

GitHub release immutability is enabled for future releases. Prepare all assets in a draft, verify their checksums and provenance, and publish only after the required gates pass. GitHub does not apply that setting retroactively to 1.1.0.0; its tag is protected and its original checksums remain authoritative. Do not replace its ZIP or republish a rebuild with the same version.
