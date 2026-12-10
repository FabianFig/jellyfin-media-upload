# Media Upload

A Jellyfin plugin for uploading movies and subtitles through the web interface.

Uploads support interruption and resumption, SHA-256 verification and automatic subtitle naming. Administrators can restrict uploads to specific library directories without granting Jellyfin write access to existing media collections.

Currently tested with Jellyfin 12.4.0 on Linux using ext4 and XFS.

![Movie and subtitle selection in Jellyfin](assets/upload.png)

## Install

In Jellyfin, open **Dashboard → Plugins → Repositories** and add:

- Name: `Media Upload`
- URL: `https://raw.githubusercontent.com/FabianFig/jellyfin-media-upload/main/manifest.json`

Open the **Catalogue**, select **Media Upload**, install it and restart Jellyfin. Open **Dashboard → Plugins → Media Upload → Settings** to authorise upload destinations. No destination is enabled on first use.

For manual installation, download `MediaUpload_1.1.0.0.zip` and its SHA-256 file from the [release page](https://github.com/FabianFig/jellyfin-media-upload/releases/tag/v1.1.0.0). Verify the download, stop Jellyfin and extract it into `<config>/plugins/MediaUpload_1.1.0.0/`. The DLL and `meta.json` must be directly inside that directory. Start Jellyfin again.

```sh
sha256sum -c MediaUpload_1.1.0.0.zip.sha256
```

If 1.1.0.0 is already installed, add the repository without reinstalling it. The catalogue identifies the plugin by its existing GUID. Reopen its details from the Plugins page to refresh catalogue information. No restart is needed for repository registration. It does not grant access to upload destinations.

## Storage

Keep existing collections read-only and create a dedicated writable ingestion directory. Add it as another folder in the existing Movies library. Users continue browsing the same library.

The ingestion root must belong to the Jellyfin process UID and must not be writable by group or others. Mode `0750` is suitable. The plugin refuses unsafe permissions; it does not change ownership or permissions for you. If the directory is on a separate drive, verify that the drive is mounted before creating it.

For a container running as UID/GID 1000:1000:

```sh
sudo install -d -o 1000 -g 1000 -m 0750 /srv/media-upload/movies
```

Add the writable bind alongside the existing read-only collection:

```yaml
services:
  jellyfin:
    user: "1000:1000"
    volumes:
      - /srv/media/movies:/media/movies:ro
      - type: bind
        source: /srv/media-upload/movies
        target: /media/uploads/movies
        read_only: false
        bind:
          create_host_path: false
```

In the existing Movies library, retain `/media/movies` and add `/media/uploads/movies`. Then enable only `/media/uploads/movies` in Media Upload settings. Repeat with another private ingestion root if another movie library needs uploads. Staging and final publication must remain on the same filesystem; nested mount points below an authorised root are refused.

## Upload

Sign in as a named administrator and open **Dashboard → Plugins → Media Upload**. Choose a destination, select one movie and use **Add Subtitles** for companion files. Review the folder and filenames, then select **Start Upload**.

The plugin accepts up to 32 subtitles per batch. Arabic and other Unicode names are preserved. Subtitle filenames use the final video stem, with language and flags such as `.en`, `.ar`, `.forced` and `.sdh`. Review automatic language detection and use the controls when it is wrong. Names that cannot fit the filesystem limit with a consistent shared stem are rejected.

![Completed upload on a narrow screen](assets/upload-mobile.png)

Pause an upload before leaving the page when practical. After a reload or interruption, select the resume entry and reselect the original files. The browser checks the whole file, including content beyond the uploaded prefix. A different same-size file is not accepted merely because its beginning and end match.

If the final response is lost, retry or reconcile the existing batch. Do not start another upload to work around an uncertain result. Existing destination folders are never overwritten; a collision can be resolved by choosing a different folder name.

## Compatibility and limits

Version 1.1.0.0 targets Jellyfin ABI 12.4.0.0 and .NET 10. Verification covers Linux, local ext4 and XFS, and Chromium desktop/mobile emulation. Windows, macOS, network filesystems and older Jellyfin releases have not been verified.

The browser hashes every selected file before upload and on reselection. The server verifies staged content before publication. Hashing uses bounded memory but adds disk reads and time, particularly for large files. A 4.20 GiB HTTP transfer was tested; the default 100 GiB limit was not physically transferred during verification.

Very large finalisation requests can exceed a reverse proxy timeout. Keep the batch identity and reconcile its outcome after processing completes. Default chunks are 8 MiB, configurable from 4 to 64 MiB. Proxy body limits must allow a chunk, and upload timeouts must allow its transfer.

Completion receipts are permanent. At 8,192 recorded completions, the plugin refuses new sessions rather than expiring successful outcomes; batches already active can finish. Preserve receipts and staging during maintenance. Sessions from the older sampled-fingerprint protocol cannot be resumed automatically.

## Security

Sensitive plugin endpoints require an authenticated, identifiable administrator. Generic Jellyfin API keys are rejected. Session and completion records belong to the administrator who created them.

Filesystem operations use Linux `openat2`, pinned directory descriptors and `renameat2(RENAME_NOREPLACE)`. Symlinks and nested mount crossings are refused. Regular files are checked for ownership and unexpected hard links. Unsupported native operations fail closed.

Processes sharing Jellyfin's UID, privileged processes and administrators controlling root ancestry or mounts remain trusted. Reservations account for plugin uploads, not unrelated writers. Durability depends on the filesystem and storage honouring flush requests. Abrupt process termination was tested; physical power loss was not.

Use HTTPS for access outside a trusted local connection. Jellyfin's static plugin HTML/JavaScript can be served without authentication; data and upload operations require administrator authentication. See [SECURITY.md](SECURITY.md) for reporting vulnerabilities.

## Troubleshooting

- **No destinations:** add a movie-library location, verify its mount, ownership and write access, then explicitly enable it in Media Upload settings. Shows and non-movie libraries are excluded.
- **Unsafe permissions:** correct the dedicated ingestion root and staging permissions while uploads are inactive. Do not make existing collections writable to fix this error.
- **Resume verification fails:** select the exact original content. Corrupted staging or legacy sessions may require deliberate recovery or a new upload. Do not delete unrelated staging.
- **Finalisation times out:** check the existing batch before uploading again. Publication and indexing are separate; an indexing warning does not mean the movie needs uploading again.
- **Movie not visible:** allow targeted discovery to finish. A coalesced library-scan fallback runs when targeted refresh does not find the movie and subtitles. Check Jellyfin's logs if indexing still fails.
- **Unknown catalogue details:** check that the repository URL is enabled and reachable, then reload the catalogue. See [catalogue metadata](docs/catalogue.md).

## Build and test

Use Docker, Python 3, Node.js, ffmpeg and Chromium. The SDK image and CI actions are pinned, and NuGet dependencies have lock files.

```sh
scripts/verify-release.sh
scripts/run-xfs-tests.sh
```

Run verification from a clean commit. It builds Release with warnings as errors, runs unit, process-kill recovery and upgrade tests, starts disposable Jellyfin/Nginx containers, transfers 4.20 GiB and runs browser tests. The XFS suite needs `mkfs.xfs` and a privileged disposable container to mount its image. Test passwords are generated for each run; test data stays under `.test-artifacts/`. Do not run concurrent integration suites on the same checkout.

For shorter iteration, use `RUN_LARGE=0 scripts/run-integration-tests.sh`. This does not satisfy release gates. See [CONTRIBUTING.md](CONTRIBUTING.md) for release changes and [source provenance](docs/provenance.md) for the retained 1.1.0.0 binary.

See [maintenance](docs/maintenance.md) for upgrade verification, receipt capacity, backups and compatibility checks.

## Licence

GPL-3.0-only. Copyright (C) 2026 Fabian Figueroa. See [LICENSE](LICENSE) and [NOTICE](NOTICE). This is an independent project, not an official Jellyfin plugin.
