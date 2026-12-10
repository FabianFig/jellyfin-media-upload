# Changelog

## 1.1.0.0

- Upload one movie and up to 32 subtitles through the administrator dashboard.
- Resume interrupted transfers with full-file SHA-256 checks and persisted chunk digests.
- Recover interrupted finalisation with owner-bound permanent completion receipts.
- Publish without replacing existing directories, using Linux descriptor-relative filesystem operations.
- Require explicit destination authorisation and reject generic API keys.
- Preserve Unicode names and keep video/subtitle stems within filename limits.
- Refresh the target collection, with a coalesced scan fallback when discovery is incomplete.

Verified with Jellyfin 12.4.0, .NET 10, Linux, ext4 and XFS. This public release retains the previously verified 1.1.0.0 binary; documentation, catalogue artwork and test/release tooling were prepared for publication separately.
