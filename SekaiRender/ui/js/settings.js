/* Theme toggle, Settings modal (Export & Offline Asset preferences), persistence */

(() => {
  const S = window.Studio;
  const { state, $, apiCall } = S;

  function applyTheme(theme, persist = false) {
    const t = theme === "dark" ? "dark" : "light";
    state.settings.theme = t;
    document.documentElement.setAttribute("data-theme", t);
    $("btnTheme").textContent = t === "dark" ? "Daylight" : "Night";
    const pt = $("btnPickerTheme");
    if (pt) pt.textContent = t === "dark" ? "Daylight" : "Night";
    try {
      localStorage.setItem("sekai_3dmv_theme", t);
    } catch {
      // ignore
    }
    if (persist) {
      apiCall("save_settings", { theme: t }).catch(() => {});
    }
  }

  function applySettingsToUi(cfg) {
    if (!cfg) return;
    Object.assign(state.settings, cfg);
    $("expRes").value = state.settings.resolution || "1920x1080";
    $("expFps").value = String(state.settings.fps || 60);
    $("expCrf").value = String(state.settings.crf || 18);
    const normEnc = (v) => (v === "auto" || !v ? "nv12_auto" : v);
    if ($("expEncoder")) $("expEncoder").value = normEnc(state.settings.videoEncoder);
    $("expStart").value = String(state.settings.startSec || 0);
    $("expDur").value = String(state.settings.maxDurationSec || 0);
    $("expSpring").checked = state.settings.enableSpringBones !== false;
    $("expDof").checked = state.settings.enableDof !== false;
    if ($("expTrimIntro")) $("expTrimIntro").checked = state.settings.trimSilentIntro !== false;
    if ($("expSyncInsert")) $("expSyncInsert").checked = state.settings.syncInsertCharacters !== false;
    if (cfg.theme) applyTheme(cfg.theme, false);
    updateExportSummary();
  }

  function readSettingsFromUi() {
    state.settings.resolution = $("expRes").value || "1920x1080";
    state.settings.fps = parseInt($("expFps").value, 10) || 60;
    state.settings.crf = parseInt($("expCrf").value, 10) || 18;
    if ($("expEncoder")) state.settings.videoEncoder = $("expEncoder").value || "nv12_auto";
    state.settings.startSec = Math.max(0, parseFloat($("expStart").value) || 0);
    state.settings.maxDurationSec = Math.max(0, parseFloat($("expDur").value) || 0);
    const prevSyncInsert = state.settings.syncInsertCharacters !== false;
    state.settings.enableSpringBones = $("expSpring").checked;
    state.settings.enableDof = $("expDof").checked;
    if ($("expTrimIntro")) state.settings.trimSilentIntro = $("expTrimIntro").checked;
    if ($("expSyncInsert")) state.settings.syncInsertCharacters = $("expSyncInsert").checked;
    updateExportSummary();
    apiCall("save_settings", state.settings).catch(() => {});
    const nextSyncInsert = state.settings.syncInsertCharacters !== false;
    if (nextSyncInsert !== prevSyncInsert && S.onSyncInsertToggleChanged) {
      S.onSyncInsertToggleChanged(nextSyncInsert);
    }
  }

  function updateExportSummary() {
    const [, h] = (state.settings.resolution || "1920x1080").split("x");
    const encVal = state.settings.videoEncoder || "nv12_auto";
    const encTag = encVal === "libx264" ? "Legacy x264" : (encVal === "nv12_x264" ? "NV12 x264" : "NV12 GPU");
    const parts = [`${h || "1080"}p`, `${state.settings.fps || 60} fps`, `CRF ${state.settings.crf || 18}`, encTag];
    if (state.settings.startSec > 0 || state.settings.maxDurationSec > 0) {
      const endTag = state.settings.maxDurationSec > 0 ? `+${state.settings.maxDurationSec}s` : "end";
      parts.push(`${state.settings.startSec}s..${endTag}`);
    }
    $("exportSpecSummary").textContent = parts.join(" · ");
    const gSpec = $("gachaExportSpecSummary");
    if (gSpec) {
      gSpec.textContent = [`${h || "1080"}p`, `${state.settings.fps || 60} fps`, `CRF ${state.settings.crf || 18}`, encTag].join(" · ");
    }
    const sSpec = $("storyExportSpecSummary");
    if (sSpec) {
      sSpec.textContent = [`${h || "1080"}p`, `${state.settings.fps || 60} fps`, `CRF ${state.settings.crf || 18}`, encTag].join(" · ");
    }
  }

  function openSettingsModal() {
    $("settingsModal").classList.remove("hidden");
    if (S.refreshCacheStats) S.refreshCacheStats();
  }

  function closeSettingsModal() {
    $("settingsModal").classList.add("hidden");
  }

  function fmtSizeLong(bytes) {
    const b = Math.max(0, Number(bytes || 0));
    if (b >= 1024 ** 3) return `${(b / 1024 ** 3).toFixed(2)} GB`;
    if (b >= 1024 ** 2) return `${(b / 1024 ** 2).toFixed(1)} MB`;
    if (b >= 1024) return `${(b / 1024).toFixed(0)} KB`;
    return `${b} B`;
  }

  function renderBulkDownloadSummary(res) {
    const list = $("bulkDownloadList");
    if (!list) return;
    if (!res || !res.ok) {
      list.innerHTML = "";
      const err = document.createElement("div");
      err.className = "cdn-note";
      err.textContent = (res && res.error) || "Failed to load asset summary.";
      list.appendChild(err);
      return;
    }

    const items = [];
    if (res.all) items.push({ ...res.all, isAll: true });
    for (const st of res.studios || []) items.push({ ...st, isAll: false });

    list.innerHTML = "";
    for (const it of items) {
      const pct = it.totalFiles > 0 ? Math.min(100, Math.round((it.downloadedFiles / it.totalFiles) * 100)) : 0;
      const card = document.createElement("div");
      card.className = `bulk-dl-card${it.isAll ? " is-all" : ""}`;

      const info = document.createElement("div");
      info.className = "bulk-dl-card-info";

      const titleRow = document.createElement("div");
      titleRow.className = "bulk-dl-card-title";
      const titleSpan = document.createElement("span");
      titleSpan.textContent = it.label;
      titleRow.appendChild(titleSpan);
      if (it.ready) {
        const pill = document.createElement("span");
        pill.className = "status-pill pill-ok";
        pill.textContent = "Offline Ready";
        titleRow.appendChild(pill);
      }

      const desc = document.createElement("div");
      desc.className = "bulk-dl-card-desc";
      desc.textContent = it.desc;

      const stats = document.createElement("div");
      stats.className = "bulk-dl-card-stats";
      stats.textContent = it.ready
        ? `${it.totalFiles.toLocaleString()} files · ${fmtSizeLong(it.totalBytes)} downloaded (100%)`
        : `${it.downloadedFiles.toLocaleString()} / ${it.totalFiles.toLocaleString()} files (${pct}%) · ${fmtSizeLong(it.missingBytes)} remaining of ${fmtSizeLong(it.totalBytes)}`;

      const bar = document.createElement("div");
      bar.className = "bulk-dl-bar";
      const fill = document.createElement("div");
      fill.className = "bulk-dl-bar-fill";
      fill.style.width = `${pct}%`;
      bar.appendChild(fill);

      info.appendChild(titleRow);
      info.appendChild(desc);
      info.appendChild(stats);
      info.appendChild(bar);

      const act = document.createElement("div");
      act.className = "bulk-dl-card-act";
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = it.ready ? "btn btn-sm btn-ghost" : (it.isAll ? "btn btn-sm btn-primary btn-chamfer" : "btn btn-sm btn-primary");
      btn.textContent = it.ready ? "Downloaded ✓" : `Download (${fmtSizeLong(it.missingBytes)})`;
      btn.disabled = it.ready || state.busy;
      btn.addEventListener("click", () => startBulkStudioDownload(it.key, it.label));
      act.appendChild(btn);

      card.appendChild(info);
      card.appendChild(act);
      list.appendChild(card);
    }
  }

  async function refreshBulkDownloadSummary() {
    const list = $("bulkDownloadList");
    if (list) list.innerHTML = `<div class="cdn-note">Scanning local bundles and JP catalog sizes...</div>`;
    try {
      const res = await apiCall("get_bulk_download_summary");
      renderBulkDownloadSummary(res);
    } catch (err) {
      renderBulkDownloadSummary({ ok: false, error: err && err.message ? err.message : String(err) });
    }
  }

  function openBulkDownloadModal() {
    closeSettingsModal();
    const modal = $("bulkDownloadModal");
    if (!modal) return;
    modal.classList.remove("hidden");
    refreshBulkDownloadSummary();
  }

  function closeBulkDownloadModal() {
    const modal = $("bulkDownloadModal");
    if (modal) modal.classList.add("hidden");
  }

  async function startBulkStudioDownload(studioKey, label) {
    if (state.busy) return;
    closeBulkDownloadModal();
    S.setBusy(true);
    S.setProgress(2, `Preparing ${label} download...`);
    try {
      const res = await apiCall("download_studio_assets", studioKey);
      if (res && Array.isArray(res.mvs)) {
        state.mvs = res.mvs;
        S.renderMvList?.();
      }
      if (res && res.summary) {
        renderBulkDownloadSummary(res.summary);
      }
      if (res && res.cancelled) {
        S.setProgress(0, `${label} download cancelled.`);
      } else if (!res || (!res.ok && !res.cancelled)) {
        S.setProgress(0, `Download failed: ${(res && res.error) || "unknown error"}`);
      }
      await S.refreshCacheStats?.();
      await S.refreshAssetCheck?.();
      await S.refreshGachaAssetCheck?.();
    } catch (err) {
      S.setProgress(0, `Download error: ${err && err.message ? err.message : String(err)}`);
    } finally {
      S.setBusy(false);
    }
  }

  function wireSettings() {
    try {
      const cachedTheme = localStorage.getItem("sekai_3dmv_theme");
      if (cachedTheme) applyTheme(cachedTheme, false);
    } catch {
      // ignore
    }

    $("btnTheme").addEventListener("click", () => {
      const cur = document.documentElement.getAttribute("data-theme");
      applyTheme(cur === "dark" ? "light" : "dark", true);
    });

    $("btnSettings").addEventListener("click", openSettingsModal);
    $("btnOpenExportSettings").addEventListener("click", openSettingsModal);
    $("btnCloseSettings").addEventListener("click", closeSettingsModal);
    $("settingsModalBackdrop").addEventListener("click", closeSettingsModal);

    for (const id of ["btnOpenBulkDownload", "btnBulkDownloadTop", "btnPickerBulkDownload"]) {
      if ($(id)) $(id).addEventListener("click", openBulkDownloadModal);
    }
    if ($("btnCloseBulkDownload")) $("btnCloseBulkDownload").addEventListener("click", closeBulkDownloadModal);
    if ($("bulkDownloadBackdrop")) $("bulkDownloadBackdrop").addEventListener("click", closeBulkDownloadModal);

    for (const id of ["expRes", "expFps", "expCrf", "expEncoder", "expStart", "expDur", "expSpring", "expDof", "expTrimIntro", "expSyncInsert"]) {
      if ($(id)) $(id).addEventListener("change", readSettingsFromUi);
    }
  }

  S.applySettingsToUi = applySettingsToUi;
  S.openSettingsModal = openSettingsModal;
  S.closeSettingsModal = closeSettingsModal;
  S.openBulkDownloadModal = openBulkDownloadModal;
  S.closeBulkDownloadModal = closeBulkDownloadModal;
  S.wireSettings = wireSettings;
})();
