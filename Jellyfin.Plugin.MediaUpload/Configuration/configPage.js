function authHeaders() {
  const api = window.ApiClient;
  const token = api && (typeof api.accessToken === 'function' ? api.accessToken() : api.accessToken);
  return token ? { Authorization: `MediaBrowser Token="${token}"` } : {};
}

export default function MediaUploadSettingsController(view) {
  const $form = view.querySelector('#MediaUploadSettingsForm');
  const $locations = view.querySelector('#muLocationsList');
  const $chunkSize = view.querySelector('#cfgChunkSizeMiB');
  const $maxSize = view.querySelector('#cfgMaxUploadSizeGiB');
  const $reserve = view.querySelector('#cfgReserveGiB');
  const $ttl = view.querySelector('#cfgSessionTtlHours');
  const $maxConc = view.querySelector('#cfgMaxConcurrent');
  const $videoExts = view.querySelector('#cfgVideoExts');
  const $subExts = view.querySelector('#cfgSubExts');
  const $normDefault = view.querySelector('#cfgNormalizeDefault');
  const $refresh = view.querySelector('#cfgTargetedRefresh');

  async function loadAll() {
    window.Dashboard.showLoadingMsg();
    try {
      const url = window.ApiClient.getUrl('MediaUpload/Settings');
      const resp = await fetch(url, { headers: authHeaders() });
      if (!resp.ok) {
        throw new Error(`HTTP ${resp.status}`);
      }
      const data = await resp.json();

      $chunkSize.value = data.chunkSizeMiB ?? 8;
      $maxSize.value = data.maxUploadSizeGiB ?? 100;
      $reserve.value = data.minimumFreeSpaceReserveGiB ?? 20;
      $ttl.value = data.sessionTtlHours ?? 24;
      $maxConc.value = data.maxConcurrentSessions ?? 4;
      $videoExts.value = data.allowedVideoExtensions ?? '';
      $subExts.value = data.allowedSubtitleExtensions ?? '';
      $normDefault.checked = !!data.defaultNormalizeVideoFilename;
      $refresh.checked = data.triggerTargetedRefresh !== false;

      $locations.innerHTML = '';
      for (const loc of data.locations || []) {
        const row = document.createElement('div');
        row.className = 'mu-loc-row';

        const lbl = document.createElement('label');
        lbl.className = 'mu-loc-label';

        const cb = document.createElement('input');
        cb.type = 'checkbox';
        cb.dataset.destinationId = loc.destinationId;
        cb.checked = !!loc.enabled;
        cb.disabled = !loc.isMovieLibrary || (!loc.isWritable && !loc.enabled);

        const textWrap = document.createElement('div');
        const nameEl = document.createElement('div');
        nameEl.textContent = loc.libraryName;
        const pathEl = document.createElement('div');
        pathEl.className = 'mu-loc-path';
        pathEl.textContent = loc.locationPath;
        textWrap.append(nameEl, pathEl);

        lbl.append(cb, textWrap);

        const statusEl = document.createElement('span');
        statusEl.className = 'mu-loc-status';
        statusEl.textContent = loc.statusNote || '';

        row.append(lbl, statusEl);
        $locations.appendChild(row);
      }
    } finally {
      window.Dashboard.hideLoadingMsg();
    }
  }

  $form.addEventListener('submit', async e => {
    e.preventDefault();
    window.Dashboard.showLoadingMsg();
    try {
      const enabledIds = Array.from($locations.querySelectorAll('input[type="checkbox"]'))
        .filter(cb => cb.checked && !cb.disabled)
        .map(cb => cb.dataset.destinationId);

      const resp = await fetch(window.ApiClient.getUrl('MediaUpload/Settings'), {
        method: 'PUT', headers: {...authHeaders(), 'Content-Type': 'application/json'},
        body: JSON.stringify({
          enabledDestinationIds: enabledIds,
          chunkSizeMiB: Number($chunkSize.value), maxUploadSizeGiB: Number($maxSize.value),
          minimumFreeSpaceReserveGiB: Number($reserve.value), sessionTtlHours: Number($ttl.value),
          maxConcurrentSessions: Number($maxConc.value), allowedVideoExtensions: $videoExts.value.trim(),
          allowedSubtitleExtensions: $subExts.value.trim(), defaultNormalizeVideoFilename: $normDefault.checked,
          triggerTargetedRefresh: $refresh.checked
        })
      });
      if (!resp.ok) throw new Error(`Settings were not saved (HTTP ${resp.status}).`);
      await loadAll();
    } catch (err) {
      window.Dashboard.hideLoadingMsg();
      window.Dashboard.alert(err.message || 'Failed to save Media Upload settings.');
    }
  });

  view.addEventListener('viewshow', () => {
    void loadAll().catch(() => window.Dashboard.alert('Unable to load upload settings.'));
  });

  void loadAll().catch(() => window.Dashboard.alert('Unable to load upload settings.'));
}
