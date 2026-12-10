const STORAGE_KEY = 'jf_media_upload_active_batches_v1';

const LANGUAGE_OPTIONS = [
  ['', 'Unspecified'],
  ['en', 'en — English'],
  ['ar', 'ar — Arabic'],
  ['fr', 'fr — French'],
  ['es', 'es — Spanish'],
  ['de', 'de — German'],
  ['it', 'it — Italian'],
  ['pt', 'pt — Portuguese'],
  ['ja', 'ja — Japanese'],
  ['ko', 'ko — Korean'],
  ['zh', 'zh — Chinese'],
  ['ru', 'ru — Russian'],
  ['tr', 'tr — Turkish'],
  ['hi', 'hi — Hindi'],
  ['fa', 'fa — Persian'],
  ['ur', 'ur — Urdu'],
  ['nl', 'nl — Dutch'],
  ['pl', 'pl — Polish'],
  ['sv', 'sv — Swedish'],
  ['no', 'no — Norwegian'],
  ['da', 'da — Danish'],
  ['fi', 'fi — Finnish'],
  ['he', 'he — Hebrew'],
  ['el', 'el — Greek'],
  ['cs', 'cs — Czech'],
  ['hu', 'hu — Hungarian'],
  ['ro', 'ro — Romanian'],
  ['th', 'th — Thai'],
  ['vi', 'vi — Vietnamese'],
  ['id', 'id — Indonesian'],
  ['uk', 'uk — Ukrainian']
];

// Compact pure-JS SHA-256 so file fingerprinting works identically on plain HTTP LAN and HTTPS origins.
function createSha256() {
  const k = new Uint32Array([
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
    0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
    0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
    0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2
  ]);
  const h = new Uint32Array([
    0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a,
    0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19
  ]);

  let length = 0;
  let pending = new Uint8Array(0);
  const w = new Uint32Array(64);
  const rotr = (v, n) => (v >>> n) | (v << (32 - n));

  function compress(msg) {
  const view = new DataView(msg.buffer, msg.byteOffset, msg.byteLength);
  for (let off = 0; off < msg.length; off += 64) {
    for (let i = 0; i < 16; i++) {
      w[i] = view.getUint32(off + i * 4, false);
    }
    for (let i = 16; i < 64; i++) {
      const s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >>> 3);
      const s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >>> 10);
      w[i] = (w[i - 16] + s0 + w[i - 7] + s1) >>> 0;
    }

    let [a, b, c, d, e, f, g, hh] = h;
    for (let i = 0; i < 64; i++) {
      const S1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25);
      const ch = (e & f) ^ ((~e) & g);
      const t1 = (hh + S1 + ch + k[i] + w[i]) >>> 0;
      const S0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22);
      const maj = (a & b) ^ (a & c) ^ (b & c);
      const t2 = (S0 + maj) >>> 0;
      hh = g;
      g = f;
      f = e;
      e = (d + t1) >>> 0;
      d = c;
      c = b;
      b = a;
      a = (t1 + t2) >>> 0;
    }

    h[0] = (h[0] + a) >>> 0;
    h[1] = (h[1] + b) >>> 0;
    h[2] = (h[2] + c) >>> 0;
    h[3] = (h[3] + d) >>> 0;
    h[4] = (h[4] + e) >>> 0;
    h[5] = (h[5] + f) >>> 0;
    h[6] = (h[6] + g) >>> 0;
    h[7] = (h[7] + hh) >>> 0;
  }

  }
  return {
    update(bytes) {
      length += bytes.length;
      const combined = new Uint8Array(pending.length + bytes.length);
      combined.set(pending); combined.set(bytes, pending.length);
      const complete = combined.length - combined.length % 64;
      compress(combined.subarray(0, complete));
      pending = combined.slice(complete);
    },
    finish() {
      const tail = new Uint8Array(Math.ceil((pending.length + 9) / 64) * 64);
      tail.set(pending); tail[pending.length] = 0x80;
      const view = new DataView(tail.buffer);
      view.setUint32(tail.length - 8, Math.floor(length / 0x20000000), false);
      view.setUint32(tail.length - 4, (length * 8) >>> 0, false);
      compress(tail);
      return Array.from(h).map(x => x.toString(16).padStart(8, '0')).join('');
    }
  };
}

function sha256Hex(bytes) {
  const hash = createSha256(); hash.update(bytes); return hash.finish();
}

// A worker keeps hashing off the UI thread, including on HTTP LAN origins.
// The whole-file commitment prevents a resumed upload combining different files.
async function computeFileFingerprint(file) {
  const source = `${createSha256.toString()}; onmessage = async ({data: file}) => {
    try {
      const hash = createSha256();
      for (let offset = 0; offset < file.size; offset += 1024 * 1024) {
        hash.update(new Uint8Array(await file.slice(offset, offset + 1024 * 1024).arrayBuffer()));
      }
      postMessage({hash: hash.finish()});
    } catch { postMessage({error: 'Could not read selected file.'}); }
  };`;
  const url = URL.createObjectURL(new Blob([source], {type: 'text/javascript'}));
  const worker = new Worker(url);
  try {
    return await new Promise((resolve, reject) => {
      worker.onmessage = ({data}) => data.error ? reject(new Error(data.error)) : resolve(data.hash);
      worker.onerror = () => reject(new Error('File verification worker failed. Reselect the file and retry.'));
      worker.postMessage(file);
    });
  } finally { worker.terminate(); URL.revokeObjectURL(url); }
}

function formatBytes(bytes) {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B';
  const units = ['B', 'KiB', 'MiB', 'GiB', 'TiB'];
  let idx = 0;
  let val = bytes;
  while (val >= 1024 && idx < units.length - 1) {
    val /= 1024;
    idx++;
  }
  return `${val >= 100 || idx === 0 ? val.toFixed(0) : val.toFixed(2)} ${units[idx]}`;
}

function formatEta(seconds) {
  if (!Number.isFinite(seconds) || seconds < 0) return '--:--';
  const s = Math.ceil(seconds);
  const hrs = Math.floor(s / 3600);
  const mins = Math.floor((s % 3600) / 60);
  const secs = s % 60;
  if (hrs > 0) {
    return `${hrs}h ${String(mins).padStart(2, '0')}m ${String(secs).padStart(2, '0')}s`;
  }
  return `${mins}m ${String(secs).padStart(2, '0')}s`;
}

function getAuthHeaders() {
  const api = window.ApiClient;
  const token = api && (typeof api.accessToken === 'function' ? api.accessToken() : api.accessToken);
  return token ? { Authorization: `MediaBrowser Token="${token}"` } : {};
}

async function apiJson(path, method = 'GET', bodyObj = null) {
  const url = window.ApiClient.getUrl(path);
  const headers = { ...getAuthHeaders() };
  const init = { method, headers };
  if (bodyObj !== null) {
    headers['Content-Type'] = 'application/json';
    init.body = JSON.stringify(bodyObj);
  }
  const resp = await fetch(url, init);
  let data = null;
  const text = await resp.text();
  if (text) {
    try { data = JSON.parse(text); } catch { data = null; }
  }
  if (!resp.ok) {
    const err = new Error((data && (data.error || data.title || data.message)) || `HTTP ${resp.status}`);
    err.status = resp.status;
    err.data = data;
    throw err;
  }
  return data;
}

function loadLocalBatchIds() {
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    const parsed = raw ? JSON.parse(raw) : [];
    return Array.isArray(parsed) ? parsed : [];
  } catch {
    return [];
  }
}

function saveLocalBatchId(batchId) {
  try {
    const list = loadLocalBatchIds().filter(id => id !== batchId);
    list.unshift(batchId);
    localStorage.setItem(STORAGE_KEY, JSON.stringify(list.slice(0, 10)));
  } catch {
  }
}

function removeLocalBatchId(batchId) {
  try {
    const list = loadLocalBatchIds().filter(id => id !== batchId);
    localStorage.setItem(STORAGE_KEY, JSON.stringify(list));
  } catch {
  }
}

export default function MediaUploadPageController(view) {
  const $destSelect = view.querySelector('#muDestinationSelect');
  const $destHint = view.querySelector('#muDestinationHint');
  const $statusBanner = view.querySelector('#muStatusBanner');
  const $resumeSection = view.querySelector('#muResumeSection');
  const $resumeList = view.querySelector('#muResumeList');
  const $resumeFileInput = view.querySelector('#muResumeFileInput');

  const $dropZone = view.querySelector('#muDropZone');
  const $dropLabel = view.querySelector('#muDropLabel');
  const $pickAllBtn = view.querySelector('#muPickAllBtn');
  const $addSubBtn = view.querySelector('#muAddSubBtn');
  const $clearBtn = view.querySelector('#muClearBtn');
  const $fileInput = view.querySelector('#muFileInput');
  const $subInput = view.querySelector('#muSubInput');

  const $reviewSection = view.querySelector('#muReviewSection');
  const $destPreview = view.querySelector('#muDestinationPreview');
  const $folderInput = view.querySelector('#muFolderInput');
  const $videoNameInput = view.querySelector('#muVideoNameInput');
  const $normalizeChk = view.querySelector('#muNormalizeVideoCheckbox');
  const $subtitlesWrap = view.querySelector('#muSubtitlesWrap');
  const $subtitlesList = view.querySelector('#muSubtitlesList');
  const $planErrors = view.querySelector('#muPlanErrors');
  const $startBtn = view.querySelector('#muStartUploadBtn');

  const $progressSection = view.querySelector('#muProgressSection');
  const $overallState = view.querySelector('#muOverallState');
  const $speedEta = view.querySelector('#muSpeedEta');
  const $overallBar = view.querySelector('#muOverallBar');
  const $overallBytes = view.querySelector('#muOverallBytes');
  const $overallPct = view.querySelector('#muOverallPct');
  const $currentFileName = view.querySelector('#muCurrentFileName');
  const $currentFileBar = view.querySelector('#muCurrentFileBar');
  const $currentFileBytes = view.querySelector('#muCurrentFileBytes');
  const $currentFilePct = view.querySelector('#muCurrentFilePct');
  const $pauseBtn = view.querySelector('#muPauseBtn');
  const $resumeBtn = view.querySelector('#muResumeBtn');
  const $cancelBtn = view.querySelector('#muCancelBtn');

  let bootstrap = null;
  let selectedFiles = []; // [{ clientKey, file, language, languageExplicitlySet, isDefault, isForced, hearingImpairedFlag }]
  let lastPlan = null;
  let planTimer = null;
  let folderEdited = false;
  let videoNameEdited = false;
  let keyCounter = 0;

  // Active transfer state
  let activeUpload = null; // { session, fileById: Map<string, File>, paused, cancelled, xhr, speedEwma, lastSampleTime, lastSampleBytes }
  let pendingResumeSession = null;
  let preparingUpload = false;

  function showStatus(kind, message) {
    $statusBanner.className = 'mu-banner';
    if (!message) {
      $statusBanner.classList.add('mu-hidden');
      $statusBanner.textContent = '';
      return;
    }
    if (kind === 'error') $statusBanner.classList.add('mu-banner-error');
    else if (kind === 'success') $statusBanner.classList.add('mu-banner-success');
    else if (kind === 'warn') $statusBanner.classList.add('mu-banner-warn');
    $statusBanner.textContent = message;
  }

  function updateDestinationHint() {
    if (!bootstrap) return;
    const id = $destSelect.value;
    const dest = bootstrap.destinations.find(d => d.destinationId === id);
    if (!dest) {
      $destHint.textContent = 'No writable movie libraries enabled. Configure Media Upload settings.';
      return;
    }
    $destHint.textContent = dest.isWritable
      ? `${formatBytes(dest.effectiveAvailableBytes)} available for upload`
      : `Read-only / unavailable: ${dest.unwritableReason || 'Destination cannot accept uploads.'}`;
  }

  async function loadBootstrapAndSessions() {
    try {
      const [boot, sessions] = await Promise.all([
        apiJson('MediaUpload/Bootstrap'),
        apiJson('MediaUpload/Sessions')
      ]);
      bootstrap = boot;
      $normalizeChk.checked = !!boot.defaultNormalizeVideoFilename;

      const prevDest = $destSelect.value;
      $destSelect.innerHTML = '';
      for (const dest of boot.destinations) {
        const opt = document.createElement('option');
        opt.value = dest.destinationId;
        opt.disabled = !dest.isWritable;
        opt.textContent = dest.isWritable
          ? `${dest.displayName} (${formatBytes(dest.effectiveAvailableBytes)} free)`
          : `${dest.displayName} (read-only / unavailable)`;
        $destSelect.appendChild(opt);
      }
      if (prevDest && boot.destinations.some(d => d.destinationId === prevDest)) {
        $destSelect.value = prevDest;
      }
      updateDestinationHint();

      const recovered = [...(sessions.sessions || [])];
      for (const id of loadLocalBatchIds()) {
        if (recovered.some(s => s.batchId === id)) continue;
        try {
          const state = await apiJson(`MediaUpload/Sessions/${encodeURIComponent(id)}`);
          if (state.state === 'Completed') {
            showStatus('success', `Upload already completed: ${state.destinationName} / ${state.folderName}.`);
            removeLocalBatchId(id);
          } else recovered.push(state);
        } catch (err) { if (err.status === 404) removeLocalBatchId(id); }
      }
      renderResumeList(recovered);
      if (!boot.destinations.some(d => d.isWritable)) {
        showStatus('warn', 'No writable movie libraries are currently enabled. Check Media Upload Settings and Docker mount permissions.');
      }
    } catch (err) {
      showStatus('error', err.message || 'Failed to load Media Upload configuration.');
    }
  }

  function renderResumeList(sessions) {
    $resumeList.innerHTML = '';
    const incomplete = sessions || [];
    if (!incomplete.length) {
      $resumeSection.classList.add('mu-hidden');
      return;
    }

    for (const sess of incomplete) {
      const row = document.createElement('div');
      row.className = 'mu-resume-item';

      const info = document.createElement('div');
      const pct = sess.totalBytes > 0 ? Math.round((sess.committedBytes / sess.totalBytes) * 100) : 0;
      const title = document.createElement('div');
      title.textContent = `${sess.destinationName} / ${sess.folderName} — ${pct}% (${formatBytes(sess.committedBytes)} / ${formatBytes(sess.totalBytes)})`;
      info.appendChild(title);

      const filesDesc = document.createElement('div');
      filesDesc.className = 'mu-mono-sm';
      filesDesc.textContent = sess.files.map(f => f.originalFileName).join(', ');
      info.appendChild(filesDesc);

      const btns = document.createElement('div');
      btns.style.display = 'flex';
      btns.style.gap = '0.5rem';

      const resumeBtn = document.createElement('button');
      resumeBtn.type = 'button';
      resumeBtn.className = 'mu-btn-secondary';
      resumeBtn.textContent = sess.state === 'Uploading' ? 'Resume (Select Files)' : 'Reconcile / Retry Finalisation';
      resumeBtn.addEventListener('click', async () => {
        if (sess.state !== 'Uploading') {
          try { await reconcileFinalisation(sess); await loadBootstrapAndSessions(); }
          catch (err) { showStatus('error', err.message); }
          return;
        }
        pendingResumeSession = sess;
        $resumeFileInput.value = '';
        $resumeFileInput.click();
      });

      const discardBtn = document.createElement('button');
      discardBtn.type = 'button';
      discardBtn.className = 'mu-btn-secondary mu-btn-danger';
      discardBtn.textContent = 'Discard';
      discardBtn.addEventListener('click', async () => {
        try {
          await apiJson(`MediaUpload/Sessions/${encodeURIComponent(sess.batchId)}`, 'DELETE');
          removeLocalBatchId(sess.batchId);
          await loadBootstrapAndSessions();
        } catch (err) {
          showStatus('error', err.message || 'Failed to discard session.');
        }
      });

      btns.append(resumeBtn, discardBtn);
      row.append(info, btns);
      $resumeList.appendChild(row);
    }

    $resumeSection.classList.remove('mu-hidden');
  }

  function hasVideoExtension(fileName) {
    if (!bootstrap) return false;
    const dot = fileName.lastIndexOf('.');
    if (dot < 0) return false;
    return bootstrap.allowedVideoExtensions.includes(fileName.slice(dot).toLowerCase());
  }

  function hasSubtitleExtension(fileName) {
    if (!bootstrap) return false;
    const dot = fileName.lastIndexOf('.');
    if (dot < 0) return false;
    return bootstrap.allowedSubtitleExtensions.includes(fileName.slice(dot).toLowerCase());
  }

  function addPickedFiles(fileList, subtitlesOnly = false) {
    if (!bootstrap) return;
    showStatus('', '');
    const incoming = Array.from(fileList || []);
    if (!incoming.length) return;

    if (!subtitlesOnly) {
      const incomingVideos = incoming.filter(f => hasVideoExtension(f.name));
      const incomingSubs = incoming.filter(f => hasSubtitleExtension(f.name));
      const unknown = incoming.filter(f => !hasVideoExtension(f.name) && !hasSubtitleExtension(f.name));

      if (unknown.length) {
        showStatus('error', `Unsupported file extension: ${unknown.map(f => f.name).join(', ')}`);
        return;
      }
      if (incomingVideos.length > 1) {
        showStatus('error', 'Select one movie video file per upload.');
        return;
      }

      if (incomingVideos.length === 1) {
        // Replace entire batch when dropping/selecting a new movie
        selectedFiles = [];
        folderEdited = false;
        videoNameEdited = false;
        selectedFiles.push({
          clientKey: `k${++keyCounter}`,
          file: incomingVideos[0],
          language: '',
          languageExplicitlySet: false,
          isDefault: null,
          isForced: null,
          hearingImpairedFlag: null
        });
      } else if (!selectedFiles.some(x => hasVideoExtension(x.file.name))) {
        showStatus('error', 'Include a movie video file alongside subtitles.');
        return;
      }

      for (const s of incomingSubs) {
        selectedFiles.push({
          clientKey: `k${++keyCounter}`,
          file: s,
          language: '',
          languageExplicitlySet: false,
          isDefault: null,
          isForced: null,
          hearingImpairedFlag: null
        });
      }
    } else {
      for (const f of incoming) {
        if (!hasSubtitleExtension(f.name)) {
          showStatus('error', `'${f.name}' is not an allowed subtitle file.`);
          return;
        }
        selectedFiles.push({
          clientKey: `k${++keyCounter}`,
          file: f,
          language: '',
          languageExplicitlySet: false,
          isDefault: null,
          isForced: null,
          hearingImpairedFlag: null
        });
      }
    }

    syncDropZoneUi();
    schedulePlanRefresh(0);
  }

  function syncDropZoneUi() {
    const hasFiles = selectedFiles.length > 0;
    const videoEntry = selectedFiles.find(x => hasVideoExtension(x.file.name));
    if (videoEntry) {
      const subCount = selectedFiles.length - 1;
      $dropLabel.textContent = subCount > 0
        ? `${videoEntry.file.name} (${formatBytes(videoEntry.file.size)}) + ${subCount} subtitle(s)`
        : `${videoEntry.file.name} (${formatBytes(videoEntry.file.size)})`;
      $addSubBtn.classList.remove('mu-hidden');
      $clearBtn.classList.remove('mu-hidden');
      $reviewSection.classList.remove('mu-hidden');
    } else {
      $dropLabel.textContent = 'Drop a movie file and optional subtitles here';
      $addSubBtn.classList.add('mu-hidden');
      $clearBtn.classList.add('mu-hidden');
      $reviewSection.classList.add('mu-hidden');
    }
    if (!hasFiles) {
      lastPlan = null;
      $startBtn.disabled = true;
    }
  }

  function schedulePlanRefresh(delayMs = 200) {
    if (planTimer) clearTimeout(planTimer);
    planTimer = setTimeout(() => { void refreshPlan(); }, delayMs);
  }

  function buildPlanRequestPayload() {
    return {
      destinationId: $destSelect.value || '',
      folderName: folderEdited ? $folderInput.value : null,
      videoFileName: videoNameEdited ? $videoNameInput.value : null,
      normalizeVideoFilename: $normalizeChk.checked,
      files: selectedFiles.map(entry => ({
        clientKey: entry.clientKey,
        fileName: entry.file.name,
        sizeBytes: entry.file.size,
        language: entry.language,
        languageExplicitlySet: entry.languageExplicitlySet,
        isDefault: entry.isDefault,
        isForced: entry.isForced,
        hearingImpairedFlag: entry.hearingImpairedFlag
      }))
    };
  }

  async function refreshPlan() {
    if (!selectedFiles.length || !$destSelect.value) return;

    try {
      const plan = await apiJson('MediaUpload/Plan', 'POST', buildPlanRequestPayload());
      lastPlan = plan;

      if (!folderEdited) {
        $folderInput.value = plan.folderName || '';
      }

      const plannedVideo = (plan.files || []).find(f => f.role === 'video');
      if (!videoNameEdited && plannedVideo) {
        $videoNameInput.value = plannedVideo.targetFileName || '';
      }

      const videoTargetName = plannedVideo ? plannedVideo.targetFileName : '';
      $destPreview.textContent = `${plan.displayDestination || plan.destinationName || ''} / ${videoTargetName}`;

      renderSubtitleRows(plan.files || []);
      renderPlanErrors(plan.errors || []);
      $startBtn.disabled = !plan.isValid || !!activeUpload || preparingUpload;
    } catch (err) {
      $startBtn.disabled = true;
      renderPlanErrors([err.message || 'Failed to validate upload plan.']);
    }
  }

  function renderPlanErrors(errors) {
    $planErrors.innerHTML = '';
    if (!errors.length) {
      $planErrors.classList.add('mu-hidden');
      return;
    }
    for (const msg of errors) {
      const div = document.createElement('div');
      div.textContent = msg;
      $planErrors.appendChild(div);
    }
    $planErrors.classList.remove('mu-hidden');
  }

  function renderSubtitleRows(plannedFiles) {
    const subs = plannedFiles.filter(f => f.role === 'subtitle');
    $subtitlesList.innerHTML = '';
    if (!subs.length) {
      $subtitlesWrap.classList.add('mu-hidden');
      return;
    }
    $subtitlesWrap.classList.remove('mu-hidden');

    for (const sub of subs) {
      const stateEntry = selectedFiles.find(x => x.clientKey === sub.clientKey);
      if (!stateEntry) continue;

      // Sync auto-detected metadata back if user hasn't explicitly overridden
      if (!stateEntry.languageExplicitlySet) {
        stateEntry.language = sub.language || '';
      }
      if (stateEntry.isDefault === null) stateEntry.isDefault = !!sub.isDefault;
      if (stateEntry.isForced === null) stateEntry.isForced = !!sub.isForced;
      if (stateEntry.hearingImpairedFlag === null) stateEntry.hearingImpairedFlag = sub.hearingImpairedFlag || '';

      const row = document.createElement('div');
      row.className = 'mu-sub-row';

      const top = document.createElement('div');
      top.className = 'mu-sub-top';

      const orig = document.createElement('span');
      orig.className = 'mu-mono-sm';
      orig.textContent = `${sub.originalFileName} (${formatBytes(sub.sizeBytes)})`;

      const removeBtn = document.createElement('button');
      removeBtn.type = 'button';
      removeBtn.className = 'mu-btn-secondary';
      removeBtn.textContent = 'Remove';
      removeBtn.addEventListener('click', () => {
        selectedFiles = selectedFiles.filter(x => x.clientKey !== sub.clientKey);
        syncDropZoneUi();
        schedulePlanRefresh(0);
      });

      top.append(orig, removeBtn);

      const controls = document.createElement('div');
      controls.className = 'mu-sub-controls';

      const langSelect = document.createElement('select');
      langSelect.setAttribute('aria-label', `Subtitle language for ${sub.originalFileName}`);
      const knownCodes = new Set(LANGUAGE_OPTIONS.map(([code]) => code));
      for (const [code, label] of LANGUAGE_OPTIONS) {
        const opt = document.createElement('option');
        opt.value = code;
        opt.textContent = label;
        langSelect.appendChild(opt);
      }
      const customOpt = document.createElement('option');
      customOpt.value = '__custom__';
      customOpt.textContent = 'Custom ISO code...';
      langSelect.appendChild(customOpt);

      const currentLang = stateEntry.language || '';
      const isKnown = knownCodes.has(currentLang);
      langSelect.value = isKnown ? currentLang : '__custom__';

      const customLangInput = document.createElement('input');
      customLangInput.type = 'text';
      customLangInput.setAttribute('aria-label', `Custom subtitle language for ${sub.originalFileName}`);
      customLangInput.placeholder = 'e.g. zho';
      customLangInput.style.width = '6.5rem';
      customLangInput.value = isKnown ? '' : currentLang;
      if (isKnown) customLangInput.classList.add('mu-hidden');

      langSelect.addEventListener('change', () => {
        if (langSelect.value === '__custom__') {
          customLangInput.classList.remove('mu-hidden');
          customLangInput.focus();
          stateEntry.languageExplicitlySet = true;
          stateEntry.language = customLangInput.value.trim();
        } else {
          customLangInput.classList.add('mu-hidden');
          stateEntry.languageExplicitlySet = true;
          stateEntry.language = langSelect.value;
          schedulePlanRefresh(0);
        }
      });

      customLangInput.addEventListener('input', () => {
        stateEntry.languageExplicitlySet = true;
        stateEntry.language = customLangInput.value.trim();
        schedulePlanRefresh(200);
      });

      const makeCheckbox = (label, checked, onChange) => {
        const lbl = document.createElement('label');
        lbl.className = 'mu-flag-label';
        const cb = document.createElement('input');
        cb.type = 'checkbox';
        cb.checked = checked;
        cb.addEventListener('change', () => onChange(cb.checked));
        const sp = document.createElement('span');
        sp.textContent = label;
        lbl.append(cb, sp);
        return lbl;
      };

      const defChk = makeCheckbox('Default', !!stateEntry.isDefault, v => {
        stateEntry.isDefault = v;
        schedulePlanRefresh(0);
      });
      const frcChk = makeCheckbox('Forced', !!stateEntry.isForced, v => {
        stateEntry.isForced = v;
        schedulePlanRefresh(0);
      });
      const hiChk = makeCheckbox('HI / SDH', !!stateEntry.hearingImpairedFlag, v => {
        stateEntry.hearingImpairedFlag = v ? 'hi' : '';
        schedulePlanRefresh(0);
      });

      controls.append(langSelect, customLangInput, defChk, frcChk, hiChk);

      const targetLine = document.createElement('div');
      targetLine.className = 'mu-mono-sm';
      targetLine.textContent = `-> ${sub.targetFileName}`;
      if (sub.error) {
        targetLine.style.color = '#ff8a80';
        targetLine.textContent += ` (${sub.error})`;
      }

      row.append(top, controls, targetLine);
      $subtitlesList.appendChild(row);
    }
  }

  function sendChunkXhr(batchId, fileId, start, endInclusive, total, blob, digest, onInFlightProgress) {
    return new Promise((resolve, reject) => {
      const xhr = new XMLHttpRequest();
      const url = window.ApiClient.getUrl(`MediaUpload/Sessions/${encodeURIComponent(batchId)}/Files/${encodeURIComponent(fileId)}`);
      xhr.open('PATCH', url, true);
      xhr.setRequestHeader('X-MediaUpload-Chunk-Sha256', digest);
      xhr.setRequestHeader('Content-Range', `bytes ${start}-${endInclusive}/${total}`);
      const headers = getAuthHeaders();
      for (const [k, v] of Object.entries(headers)) {
        xhr.setRequestHeader(k, v);
      }

      xhr.upload.onprogress = evt => {
        if (evt.lengthComputable) {
          onInFlightProgress(evt.loaded);
        }
      };

      xhr.onload = () => {
        let data = null;
        try { data = xhr.responseText ? JSON.parse(xhr.responseText) : null; } catch { data = null; }
        if (xhr.status >= 200 && xhr.status < 300) {
          resolve(data || {});
          return;
        }
        const err = new Error((data && data.error) || `HTTP ${xhr.status}`);
        err.status = xhr.status;
        err.data = data;
        reject(err);
      };

      xhr.onerror = () => {
        const err = new Error('Network error during chunk upload.');
        err.status = 0;
        reject(err);
      };

      xhr.onabort = () => {
        const err = new Error('Upload aborted.');
        err.aborted = true;
        reject(err);
      };

      if (activeUpload) {
        activeUpload.xhr = xhr;
      }
      xhr.send(blob);
    });
  }

  function updateProgressUi(session, currentFile, currentOffset, inFlightBytes) {
    const totalBatch = session.files.reduce((acc, f) => acc + f.totalBytes, 0);
    const committedBefore = session.files.reduce((acc, f) => {
      if (currentFile && f.fileId === currentFile.fileId) {
        return acc + currentOffset;
      }
      return acc + f.committedBytes;
    }, 0);
    const uploadedBatch = Math.min(totalBatch, committedBefore + inFlightBytes);
    const pctBatch = totalBatch > 0 ? Math.min(100, (uploadedBatch / totalBatch) * 100) : 0;

    $overallBar.setAttribute('aria-valuenow', pctBatch.toFixed(1));
    $overallBar.style.width = `${pctBatch.toFixed(1)}%`;
    $overallBytes.textContent = `${formatBytes(uploadedBatch)} / ${formatBytes(totalBatch)}`;
    $overallPct.textContent = `${pctBatch.toFixed(1)}%`;

    if (currentFile) {
      const curDone = Math.min(currentFile.totalBytes, currentOffset + inFlightBytes);
      const curPct = currentFile.totalBytes > 0 ? Math.min(100, (curDone / currentFile.totalBytes) * 100) : 0;
      $currentFileName.textContent = currentFile.targetFileName;
      $currentFileBar.setAttribute('aria-valuenow', curPct.toFixed(1));
      $currentFileBar.style.width = `${curPct.toFixed(1)}%`;
      $currentFileBytes.textContent = `${formatBytes(curDone)} / ${formatBytes(currentFile.totalBytes)}`;
      $currentFilePct.textContent = `${curPct.toFixed(1)}%`;
    }

    if (activeUpload) {
      const now = performance.now();
      const dt = (now - activeUpload.lastSampleTime) / 1000;
      if (dt >= 0.4) {
        const deltaBytes = Math.max(0, uploadedBatch - activeUpload.lastSampleBytes);
        const instantRate = deltaBytes / dt;
        activeUpload.speedEwma = activeUpload.speedEwma > 0
          ? (0.3 * instantRate + 0.7 * activeUpload.speedEwma)
          : instantRate;
        activeUpload.lastSampleTime = now;
        activeUpload.lastSampleBytes = uploadedBatch;
      }

      const rate = activeUpload.speedEwma;
      const remaining = Math.max(0, totalBatch - uploadedBatch);
      if (rate > 1024) {
        const eta = formatEta(remaining / rate);
        $speedEta.textContent = `${formatBytes(rate)}/s · ETA ${eta}`;
      } else {
        $speedEta.textContent = 'Calculating speed...';
      }
    }
  }

  async function reconcileFinalisation(session) {
    try {
      const fin = await apiJson(`MediaUpload/Sessions/${encodeURIComponent(session.batchId)}/Finalise`, 'POST');
      removeLocalBatchId(session.batchId);
      showStatus('success', `Uploaded ${fin.finalisedFiles.length} file(s) to ${fin.displayDestination}. ${fin.libraryRefreshMessage || ''}`);
      return fin;
    } catch (err) {
      const fresh = await apiJson(`MediaUpload/Sessions/${encodeURIComponent(session.batchId)}`);
      session.state = fresh.state;
      if (fresh.state === 'Completed' && fresh.outcome) {
        removeLocalBatchId(session.batchId);
        showStatus('success', `Uploaded ${fresh.outcome.finalisedFiles.length} file(s) to ${fresh.outcome.displayDestination}. Verified completion after connection loss.`);
        return fresh.outcome;
      }
      if (err.status === 409 && fresh.state === 'Prepared') {
        const folderName = window.prompt('Destination collision. Enter a different movie folder name (uploaded data is preserved):', fresh.folderName);
        if (folderName) return apiJson(`MediaUpload/Sessions/${encodeURIComponent(session.batchId)}/Finalise`, 'POST', {folderName});
      }
      throw new Error(`${err.message} Uploaded data is preserved. Retry finalisation to reconcile the result; do not start another upload.`);
    }
  }

  async function runTransferLoop() {
    if (!activeUpload) return;
    const { session, fileById } = activeUpload;
    if (session.state !== 'Uploading') {
      try { await reconcileFinalisation(session); activeUpload = null; $progressSection.classList.add('mu-hidden'); await loadBootstrapAndSessions(); }
      catch (err) { showStatus('error', err.message); }
      return;
    }
    const chunkSize = session.chunkSizeBytes || (8 * 1024 * 1024);

    $progressSection.classList.remove('mu-hidden');
    $reviewSection.classList.add('mu-hidden');
    $dropZone.classList.add('mu-hidden');
    $pauseBtn.classList.remove('mu-hidden');
    $resumeBtn.classList.add('mu-hidden');
    $cancelBtn.disabled = false;
    $overallState.textContent = `Uploading to ${session.destinationName} / ${session.folderName}...`;

    try {
      for (const fileMeta of session.files) {
        const localFile = fileById.get(fileMeta.fileId);
        if (!localFile) {
          throw new Error(`Missing local file handle for '${fileMeta.originalFileName}'.`);
        }

        let offset = fileMeta.committedBytes || 0;
        const total = fileMeta.totalBytes;
        let retries = 0;

        while (offset < total) {
          if (!activeUpload || activeUpload.cancelled || activeUpload.paused) {
            return;
          }

          const next = Math.min(offset + chunkSize, total);
          const blob = localFile.slice(offset, next);

          try {
            const resp = await sendChunkXhr(
              session.batchId,
              fileMeta.fileId,
              offset,
              next - 1,
              total,
              blob,
              await computeFileFingerprint(blob),
              loaded => updateProgressUi(session, fileMeta, offset, loaded));

            retries = 0;
            offset = typeof resp.committedBytes === 'number' ? resp.committedBytes : next;
            fileMeta.committedBytes = offset;
            updateProgressUi(session, fileMeta, offset, 0);
          } catch (err) {
            if (activeUpload && activeUpload.xhr === null) {
              // ignore
            }
            if (!activeUpload || activeUpload.cancelled || activeUpload.paused) {
              return;
            }

            // Reconcile server offset if response was lost or duplicate offset conflict returned
            if (err.status === 409 && err.data && typeof err.data.committedBytes === 'number') {
              offset = err.data.committedBytes;
              fileMeta.committedBytes = offset;
              updateProgressUi(session, fileMeta, offset, 0);
              retries = 0;
              continue;
            }

            // Non-retryable client or policy errors
            if (err.status === 401 || err.status === 403 || err.status === 404 || err.status === 409 || err.status === 413 || err.status === 507) {
              throw err;
            }

            retries++;
            if (retries > 5) {
              throw err;
            }

            $overallState.textContent = `Connection interrupted; retrying (${retries}/5)...`;
            await new Promise(r => setTimeout(r, Math.min(15000, 1000 * Math.pow(2, retries - 1))));

            if (!activeUpload || activeUpload.cancelled || activeUpload.paused) {
              return;
            }

            // Query authoritative server offset before retry (handles lost HTTP 200 cleanly)
            const freshSession = await apiJson(`MediaUpload/Sessions/${encodeURIComponent(session.batchId)}`);
            const freshFile = freshSession.files.find(f => f.fileId === fileMeta.fileId);
            if (freshFile) {
              offset = freshFile.committedBytes;
              fileMeta.committedBytes = offset;
              updateProgressUi(session, fileMeta, offset, 0);
            }
            $overallState.textContent = `Uploading to ${session.destinationName} / ${session.folderName}...`;
          }
        }
      }

      if (!activeUpload || activeUpload.cancelled || activeUpload.paused) {
        return;
      }

      $overallState.textContent = 'Finalising files and refreshing library...';
      $pauseBtn.disabled = true;
      $cancelBtn.disabled = true;

      session.state = 'Publishing';
      const fin = await reconcileFinalisation(session);
      removeLocalBatchId(session.batchId);
      activeUpload = null;

      $progressSection.classList.add('mu-hidden');
      $dropZone.classList.remove('mu-hidden');
      selectedFiles = [];
      folderEdited = false;
      videoNameEdited = false;
      syncDropZoneUi();

      if (fin.libraryRefreshStatus === 'Warning') {
        showStatus(
          'warn',
          `Uploaded ${fin.finalisedFiles.length} file(s) to ${fin.displayDestination}. ${fin.libraryRefreshMessage || 'Library refresh reported a warning.'}`);
      } else {
        showStatus(
          'success',
          `Uploaded ${fin.finalisedFiles.length} file(s) to ${fin.displayDestination}. ${fin.libraryRefreshMessage || 'Library scan queued.'}`);
      }

      await loadBootstrapAndSessions();
    } catch (err) {
      if (activeUpload) {
        activeUpload.paused = true;
        $pauseBtn.classList.add('mu-hidden');
        $resumeBtn.classList.remove('mu-hidden');
        $pauseBtn.disabled = false;
        $cancelBtn.disabled = false;
      }
      $overallState.textContent = 'Upload paused due to error';
      showStatus('error', err.message || 'Upload failed.');
    } finally {
      $pauseBtn.disabled = false;
      $cancelBtn.disabled = false;
    }
  }

  async function startNewUpload() {
    if (!lastPlan || !lastPlan.isValid || activeUpload || preparingUpload) return;
    preparingUpload = true;
    const uploadEntries = selectedFiles.slice();

    $startBtn.disabled = true;
    showStatus('', '');
    try {
      const payload = buildPlanRequestPayload();
      // Commit to every byte before the first chunk is sent.
      showStatus('warn', 'Verifying selected files before upload…');
      for (let i = 0; i < uploadEntries.length; i++) {
        payload.files[i].fingerprint = await computeFileFingerprint(uploadEntries[i].file);
      }

      const session = await apiJson('MediaUpload/Sessions', 'POST', payload);
      saveLocalBatchId(session.batchId);

      const fileById = new Map();
      for (const sf of session.files) {
        const entry = uploadEntries.find(x => x.clientKey === sf.clientKey);
        if (entry) {
          fileById.set(sf.fileId, entry.file);
        }
      }

      activeUpload = {
        session,
        fileById,
        paused: false,
        cancelled: false,
        xhr: null,
        speedEwma: 0,
        lastSampleTime: performance.now(),
        lastSampleBytes: session.committedBytes || 0
      };

      updateProgressUi(session, session.files[0], 0, 0);
      await runTransferLoop();
    } catch (err) {
      showStatus('error', err.message || 'Could not start upload session.');
      $startBtn.disabled = false;
    } finally {
      preparingUpload = false;
    }
  }

  async function handleResumePickedFiles(fileList) {
    const sess = pendingResumeSession;
    pendingResumeSession = null;
    if (!sess) return;

    const picked = Array.from(fileList || []);
    if (!picked.length) return;

    showStatus('', '');
    try {
      // Refresh authoritative session state from server first
      const freshSession = await apiJson(`MediaUpload/Sessions/${encodeURIComponent(sess.batchId)}`);
      const pickedFingerprints = await Promise.all(picked.map(async f => ({
        file: f,
        size: f.size,
        fp: await computeFileFingerprint(f)
      })));

      const fileById = new Map();
      for (const serverFile of freshSession.files) {
        const match = pickedFingerprints.find(p =>
          p.size === serverFile.totalBytes
          && serverFile.fingerprint && p.fp === serverFile.fingerprint);
        if (!match) {
          showStatus(
            'error',
            `Could not verify local file matching '${serverFile.originalFileName}' (${formatBytes(serverFile.totalBytes)}). Select the exact original file(s).`);
          return;
        }
        // Verify committed disk content, not merely the stored digest journal.
        for (let start = 0; start < serverFile.committedChunkCount; start += 64) {
          const page = await apiJson(`MediaUpload/Sessions/${encodeURIComponent(sess.batchId)}/Files/${encodeURIComponent(serverFile.fileId)}/Checksums?startChunk=${start}&maxCount=64`);
          if (!page.chunks.length) throw new Error('Committed checksum journal is incomplete; uploaded data is preserved.');
          for (const chunk of page.chunks) {
            if (await computeFileFingerprint(match.file.slice(chunk.offset, chunk.offset + chunk.length)) !== chunk.sha256) {
              throw new Error('Committed content does not match selected file. Uploaded data is preserved.');
            }
          }
        }
        fileById.set(serverFile.fileId, match.file);
      }

      activeUpload = {
        session: freshSession,
        fileById,
        paused: false,
        cancelled: false,
        xhr: null,
        speedEwma: 0,
        lastSampleTime: performance.now(),
        lastSampleBytes: freshSession.committedBytes || 0
      };

      $resumeSection.classList.add('mu-hidden');
      updateProgressUi(freshSession, freshSession.files[0], freshSession.files[0].committedBytes || 0, 0);
      await runTransferLoop();
    } catch (err) {
      showStatus('error', err.message || 'Failed to resume upload session.');
    }
  }

  // Event bindings
  $destSelect.addEventListener('change', () => {
    updateDestinationHint();
    schedulePlanRefresh(0);
  });

  $pickAllBtn.addEventListener('click', e => {
    e.stopPropagation();
    $fileInput.value = '';
    $fileInput.click();
  });

  $addSubBtn.addEventListener('click', e => {
    e.stopPropagation();
    $subInput.value = '';
    $subInput.click();
  });

  $clearBtn.addEventListener('click', e => {
    e.stopPropagation();
    selectedFiles = [];
    folderEdited = false;
    videoNameEdited = false;
    showStatus('', '');
    syncDropZoneUi();
  });

  $dropZone.addEventListener('click', e => {
    if (e.target === $dropZone || e.target === $dropLabel) {
      $fileInput.value = '';
      $fileInput.click();
    }
  });

  $dropZone.addEventListener('keydown', e => {
    if (e.target === $dropZone && (e.key === 'Enter' || e.key === ' ')) {
      e.preventDefault();
      $fileInput.value = '';
      $fileInput.click();
    }
  });

  $dropZone.addEventListener('dragenter', e => {
    e.preventDefault();
    e.stopPropagation();
    $dropZone.classList.add('mu-dragover');
  });

  $dropZone.addEventListener('dragover', e => {
    e.preventDefault();
    e.stopPropagation();
    $dropZone.classList.add('mu-dragover');
  });

  $dropZone.addEventListener('dragleave', e => {
    e.preventDefault();
    e.stopPropagation();
    $dropZone.classList.remove('mu-dragover');
  });

  $dropZone.addEventListener('drop', e => {
    e.preventDefault();
    e.stopPropagation();
    $dropZone.classList.remove('mu-dragover');
    if (e.dataTransfer && e.dataTransfer.files && e.dataTransfer.files.length) {
      addPickedFiles(e.dataTransfer.files, false);
    }
  });

  $fileInput.addEventListener('change', () => addPickedFiles($fileInput.files, false));
  $subInput.addEventListener('change', () => addPickedFiles($subInput.files, true));
  $resumeFileInput.addEventListener('change', () => { void handleResumePickedFiles($resumeFileInput.files); });

  $folderInput.addEventListener('input', () => {
    folderEdited = true;
    schedulePlanRefresh(200);
  });

  $videoNameInput.addEventListener('input', () => {
    videoNameEdited = true;
    schedulePlanRefresh(200);
  });

  $normalizeChk.addEventListener('change', () => {
    videoNameEdited = false;
    schedulePlanRefresh(0);
  });

  $startBtn.addEventListener('click', () => { void startNewUpload(); });

  $pauseBtn.addEventListener('click', () => {
    if (!activeUpload) return;
    activeUpload.paused = true;
    if (activeUpload.xhr) {
      activeUpload.xhr.abort();
      activeUpload.xhr = null;
    }
    $pauseBtn.classList.add('mu-hidden');
    $resumeBtn.classList.remove('mu-hidden');
    $overallState.textContent = 'Paused';
    $speedEta.textContent = '';
  });

  $resumeBtn.addEventListener('click', async () => {
    if (!activeUpload) return;
    showStatus('', '');
    activeUpload.paused = false;
    activeUpload.lastSampleTime = performance.now();
    try {
      const fresh = await apiJson(`MediaUpload/Sessions/${encodeURIComponent(activeUpload.session.batchId)}`);
      activeUpload.session = fresh;
      activeUpload.lastSampleBytes = fresh.committedBytes || 0;
      await runTransferLoop();
    } catch (err) {
      showStatus('error', err.message || 'Unable to resume upload.');
    }
  });

  $cancelBtn.addEventListener('click', async () => {
    if (!activeUpload) return;
    const batchId = activeUpload.session.batchId;
    activeUpload.cancelled = true;
    if (activeUpload.xhr) {
      activeUpload.xhr.abort();
      activeUpload.xhr = null;
    }
    try {
      await apiJson(`MediaUpload/Sessions/${encodeURIComponent(batchId)}`, 'DELETE');
      removeLocalBatchId(batchId);
    } catch (err) {
      showStatus('error', err.message || 'Failed to delete server staging files.');
    }
    activeUpload = null;
    $progressSection.classList.add('mu-hidden');
    $dropZone.classList.remove('mu-hidden');
    syncDropZoneUi();
    await loadBootstrapAndSessions();
  });

  view.addEventListener('viewshow', () => {
    if (!activeUpload) {
      void loadBootstrapAndSessions();
    }
  });

  void loadBootstrapAndSessions();
}
