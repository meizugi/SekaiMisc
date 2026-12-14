/* Asset checker, Recent Renders, Watch Live / Export MP4 actions, and app boot */

(() => {
  const S = window.Studio;
  const { state, $, apiCall, fmtBytes, setProgress, setBusy } = S;

  function isCutInChecked() {
    return Boolean(state.currentMv && state.currentMv.hasCutIn && $("cutInToggle") && $("cutInToggle").checked);
  }

  async function refreshAssetCheck() {
    if (!state.currentMv) return;
    const vocal = $("vocalSelect").value || "";
    try {
      const res = await apiCall("check_assets", state.currentMv.mvId, state.slots, vocal, isCutInChecked());
      if (!res || !res.ok) {
        if (res && res.error) setProgress(0, `Asset check failed: ${res.error}`);
        return;
      }

      state.lastAssetCheck = res;
      if (typeof res.downloadedBytes === "number") {
        $("cacheDiskBadge").textContent = `${fmtBytes(res.downloadedBytes)} cached`;
      }

      const badge = $("assetBadge");
      const alertText = $("assetAlertText");
      const downloadRow = $("assetDownloadRow");
      const downloadBtn = $("btnDownloadSync");

      if (res.readyToPlay) {
        badge.className = "status-pill pill-ok";
        badge.textContent = "Ready";
        alertText.className = "asset-status-msg is-ok";
        alertText.textContent = "Ready on this computer.";
        downloadRow.classList.add("hidden");
        downloadBtn.disabled = true;
      } else {
        badge.className = "status-pill pill-danger";
        badge.textContent = "Missing";
        alertText.className = "asset-status-msg is-missing";
        alertText.textContent =
          res.missingCount > 0
            ? "Missing assets for this 3DMV."
            : "Assets cached, needs setup for this 3DMV.";
        downloadRow.classList.remove("hidden");
        downloadBtn.disabled = state.busy;
        downloadBtn.textContent = "Download";
      }
    } catch (err) {
      setProgress(0, `Asset check error: ${err && err.message ? err.message : String(err)}`);
    }
  }

  function openDownloadModal() {
    if (!state.currentMv || state.busy) return;
    const check = state.lastAssetCheck || {};
    const bytes = Math.max(0, Number(check.missingBytes || 0));
    const sizeText = bytes > 0 ? `${(bytes / (1024 * 1024)).toFixed(bytes >= 10 * 1024 * 1024 ? 1 : 2)} MB` : "0 MB (local setup)";

    $("dlModalSong").textContent = state.currentMv.title || `MV ${state.currentMv.mvId}`;
    $("dlModalSize").textContent = sizeText;
    $("dlModalDesc").textContent =
      bytes > 0
        ? "Missing files for this 3DMV and selected outfits will be downloaded and prepared on your computer."
        : "Files are already cached on disk and only need to be prepared for playback.";
    $("btnConfirmDownload").textContent = bytes > 0 ? `Download (${sizeText})` : "Prepare Assets";
    $("downloadModal").classList.remove("hidden");
  }

  function closeDownloadModal() {
    $("downloadModal").classList.add("hidden");
  }

  let lastRenderSyncMs = 0;

  async function refreshRenders(force = false) {
    const now = Date.now();
    if (!force && now - lastRenderSyncMs < 500) return;
    lastRenderSyncMs = now;
    try {
      const res = await apiCall("list_renders");
      if (res && res.ok) renderRendersList(res.renders || []);
    } catch {
      // ignore transient focus refresh errors
    }
  }

  async function refreshCacheStats() {
    try {
      const res = await apiCall("get_cache_stats");
      if (!res || !res.ok || !res.disk) return;
      const d = res.disk;
      const clearable = Number(d.clearableBytes ?? d.downloadedBytes ?? 0);
      $("cacheDiskBadge").textContent = `${fmtBytes(clearable)} cached`;
      const summary = $("settingsCacheSummary");
      const btn = $("btnClearCache");
      if (summary) {
        const count = Number(d.clearableFileCount || 0);
        summary.textContent =
          clearable > 0
            ? `${fmtBytes(clearable)} clearable (${count} cached files). Keeps MP4 renders, presets & core shaders.`
            : "Cache is clean (0 B clearable). Keeps MP4 renders, presets & core shaders.";
      }
      if (btn && !btn.classList.contains("is-confirming")) {
        btn.disabled = state.busy || clearable <= 0;
      }
    } catch {
      // ignore
    }
  }

  function renderRendersList(renders) {
    state.renders = renders || [];
    for (const badgeId of ["renderCountBadge", "gachaRenderCountBadge", "storyRenderCountBadge"]) {
      const b = $(badgeId);
      if (b) b.textContent = String(state.renders.length);
    }
    for (const listId of ["renderList", "gachaRenderList", "storyRenderList"]) {
      const el = $(listId);
      if (!el) continue;
      el.innerHTML = "";
      if (state.renders.length === 0) {
        el.innerHTML = `<div class="cdn-note">No exported MP4s yet.</div>`;
        continue;
      }
      for (const r of state.renders) {
        const row = document.createElement("div");
        row.className = "render-item";
        row.innerHTML = `
          <div class="render-info">
            <span class="render-name"></span>
            <span class="render-meta">${fmtBytes(r.sizeBytes)}</span>
          </div>
          <div class="render-actions">
            <button class="btn btn-xs btn-ghost btn-render-play" type="button">Play</button>
            <button class="btn btn-xs btn-danger-ghost btn-render-del" type="button" title="Delete MP4 from disk">Del</button>
          </div>
        `;
        row.querySelector(".render-name").textContent = r.name;
        row.querySelector(".render-name").title = r.name;
        row.querySelector(".btn-render-play").addEventListener("click", async () => {
          const res = await apiCall("open_render_file", r.name);
          if (res && !res.ok) {
            setProgress(0, res.error || "Render file no longer exists on disk.");
            if (res.renders) renderRendersList(res.renders);
            else refreshRenders(true);
          }
        });
        const delBtn = row.querySelector(".btn-render-del");
        let confirmTimer = 0;
        delBtn.addEventListener("click", async () => {
          if (!delBtn.classList.contains("is-confirming")) {
            delBtn.classList.add("is-confirming");
            delBtn.textContent = "Sure?";
            clearTimeout(confirmTimer);
            confirmTimer = setTimeout(() => {
              delBtn.classList.remove("is-confirming");
              delBtn.textContent = "Del";
            }, 3500);
            return;
          }
          clearTimeout(confirmTimer);
          delBtn.disabled = true;
          const res = await apiCall("delete_render_file", r.name);
          if (res && res.renders) renderRendersList(res.renders);
          else await refreshRenders(true);
          if (res && res.ok) {
            setProgress(100, `Deleted ${r.name}`);
          } else {
            setProgress(0, (res && res.error) || "Failed to delete render.");
          }
        });
        el.appendChild(row);
      }
    }
  }

  function buildRunPayload() {
    const [w, h] = (state.settings.resolution || "1920x1080").split("x").map((x) => parseInt(x, 10));
    return {
      mvId: state.currentMv.mvId,
      title: state.currentMv.title,
      fillerSec: state.currentMv.fillerSec,
      vocalAssetName: $("vocalSelect").value || "",
      muteAudio: $("muteToggle").checked,
      enableCutIn: isCutInChecked(),
      slots: state.slots,
      width: w || 1920,
      height: h || 1080,
      fps: state.settings.fps || 60,
      crf: state.settings.crf || 18,
      videoEncoder: state.settings.videoEncoder || "nv12_auto",
      startSec: state.settings.startSec || 0,
      maxDurationSec: state.settings.maxDurationSec || 0,
      trimSilentIntro: state.settings.trimSilentIntro !== false,
      enableSpringBones: state.settings.enableSpringBones !== false,
      enableDof: state.settings.enableDof !== false,
    };
  }

  async function boot() {
    setProgress(10, "Loading JP catalog...");
    try {
      const res = await apiCall("init_app");
      if (!res || !res.ok) {
        setProgress(0, `Init failed: ${(res && res.error) || "unknown error"}`);
        return;
      }

      state.mvs = res.mvs || [];
      state.characters = res.characters || [];
      state.charById = {};
      for (const c of state.characters) state.charById[c.id] = c;

      if (window.location.protocol === "file:" && res.thumbsBaseUrl) {
        state.thumbsBaseUrl = res.thumbsBaseUrl;
      }
      if (res.settings) S.applySettingsToUi(res.settings);
      state.appVersion = res.appVersion || "1.1.2";
      const updSum = $("settingsAppUpdateSummary");
      if (updSum) updSum.textContent = `SekaiRender v${state.appVersion} · Checks GitHub Releases on startup.`;
      const envSum = $("settingsSystemEnvSummary");
      if (envSum && res.preflight) {
        const parts = [res.preflight.opengl, res.preflight.webview2].filter(Boolean);
        envSum.textContent = parts.length ? parts.join(" · ") : "Environment checks passed.";
      }
      $("cdnMetaBadge").textContent = res.cdnVersion || "JP CDN";
      $("cacheDiskBadge").textContent = `${fmtBytes(res.downloadedBytes)} cached`;
      renderRendersList(res.renders || []);
      S.renderPresetsDropdown(res.presets || []);
      S.renderMvList();
      if (state.appMode === "costume") S.enterCostumeMode?.();
      else if (state.appMode === "mysekai") S.enterMysekaiMode?.();
      else if (state.appMode === "story") S.enterStoryMode?.();
      else if (state.appMode === "vl") S.enterVirtualLiveMode?.();
      setProgress(100, `Catalog ready (${state.mvs.length} 3DMVs).`);
      S.checkCatalogUpdateAsync?.();
      S.checkAppUpdateAsync?.(false);
    } catch (err) {
      setProgress(0, `Startup error: ${err && err.message ? err.message : String(err)}`);
    }
  }

  function wireActions() {
    $("vocalSelect").addEventListener("change", refreshAssetCheck);
    $("cutInToggle").addEventListener("change", refreshAssetCheck);

    $("btnDownloadSync").addEventListener("click", openDownloadModal);
    $("btnCloseDownloadModal").addEventListener("click", closeDownloadModal);
    $("btnCancelDownload").addEventListener("click", closeDownloadModal);
    $("downloadModalBackdrop").addEventListener("click", closeDownloadModal);

    $("btnConfirmDownload").addEventListener("click", async () => {
      if (!state.currentMv || state.busy) return;
      closeDownloadModal();
      setBusy(true);
      try {
        const res = await apiCall("download_and_sync", state.currentMv.mvId, state.slots, $("vocalSelect").value || "", isCutInChecked());
        if (!res || !res.ok) setProgress(0, `Error: ${(res && res.error) || "unknown error"}`);
        await refreshAssetCheck();
      } catch (err) {
        setProgress(0, `Download error: ${err && err.message ? err.message : String(err)}`);
      } finally {
        setBusy(false);
      }
    });

    const clearCacheBtn = $("btnClearCache");
    if (clearCacheBtn) {
      let cacheConfirmTimer = 0;
      clearCacheBtn.addEventListener("click", async () => {
        if (state.busy) return;
        if (!clearCacheBtn.classList.contains("is-confirming")) {
          clearCacheBtn.classList.add("is-confirming");
          clearCacheBtn.textContent = "Confirm Clear?";
          clearTimeout(cacheConfirmTimer);
          cacheConfirmTimer = setTimeout(() => {
            clearCacheBtn.classList.remove("is-confirming");
            clearCacheBtn.textContent = "Clear Cache";
          }, 4000);
          return;
        }
        clearTimeout(cacheConfirmTimer);
        clearCacheBtn.classList.remove("is-confirming");
        clearCacheBtn.textContent = "Clearing...";
        clearCacheBtn.disabled = true;
        setBusy(true);
        try {
          const res = await apiCall("clear_cache");
          if (!res || !res.ok) {
            setProgress(0, `Clear cache failed: ${(res && res.error) || "unknown error"}`);
          } else {
            if (Array.isArray(res.mvs)) {
              state.mvs = res.mvs;
              S.renderMvList?.();
            }
            S.resetCostumeThumbCache?.();
            S.resetVlState?.();
            await S.onCacheClearedCostume?.();
            await S.onCacheClearedMysekai?.();
            S.onCacheClearedStory?.();
            await refreshAssetCheck();
            await S.refreshGachaAssetCheck?.();
          }
        } catch (err) {
          setProgress(0, `Clear cache error: ${err && err.message ? err.message : String(err)}`);
        } finally {
          clearCacheBtn.textContent = "Clear Cache";
          setBusy(false);
          await refreshCacheStats();
        }
      });
    }

    $("btnWatchLive").addEventListener("click", async () => {
      if (state.appMode === "gacha") {
        if (S.launchGachaLive) await S.launchGachaLive();
        return;
      }
      if (state.appMode === "story") {
        if (S.launchStoryLive) await S.launchStoryLive();
        return;
      }
      if (state.appMode === "costume") {
        if (state.busy || S.isCostumeLoading?.()) return;
        if (S.launchCostumeLive) {
          setBusy(true);
          try {
            await S.launchCostumeLive();
          } catch (err) {
            setProgress(0, `Costume Viewer error: ${err && err.message ? err.message : String(err)}`);
          } finally {
            setBusy(false);
          }
        }
        return;
      }
      if (state.appMode === "mysekai") {
        if (state.busy) return;
        if (S.reloadMysekaiChibi) {
          setBusy(true);
          try {
            await S.reloadMysekaiChibi();
          } catch (err) {
            setProgress(0, `MySEKAI error: ${err && err.message ? err.message : String(err)}`);
          } finally {
            setBusy(false);
          }
        }
        return;
      }
      if (state.appMode === "vl") {
        if (S.launchVirtualLive) await S.launchVirtualLive();
        return;
      }
      if (!state.currentMv) return;
      setBusy(true);
      try {
        const res = await apiCall("launch_live", buildRunPayload());
        if (!res || !res.ok) setProgress(0, `Live launch failed: ${(res && res.error) || "unknown error"}`);
        await refreshAssetCheck();
      } catch (err) {
        setProgress(0, `Live launch error: ${err && err.message ? err.message : String(err)}`);
      } finally {
        setBusy(false);
      }
    });

    $("btnExportMp4").addEventListener("click", async () => {
      if (!state.currentMv) return;
      setBusy(true);
      try {
        const res = await apiCall("export_mp4", buildRunPayload());
        if (!res || !res.ok) setProgress(0, `Export failed: ${(res && res.error) || "check unity_render.log"}`);
        if (res && res.renders) renderRendersList(res.renders);
        await refreshAssetCheck();
      } catch (err) {
        setProgress(0, `Export error: ${err && err.message ? err.message : String(err)}`);
      } finally {
        setBusy(false);
      }
    });

    const handleStopClick = async () => {
      try {
        await apiCall("stop_unity");
      } catch (err) {
        setProgress(0, `Stop error: ${err && err.message ? err.message : String(err)}`);
      } finally {
        setBusy(false);
      }
    };
    $("btnStop").addEventListener("click", handleStopClick);
    $("btnPickerStop")?.addEventListener("click", handleStopClick);

    $("btnOpenOut").addEventListener("click", async () => {
      await apiCall("open_output_folder");
      refreshRenders(true);
    });

    window.addEventListener("focus", () => refreshRenders(false));
    document.addEventListener("visibilitychange", () => {
      if (!document.hidden) refreshRenders(false);
    });

    window.addEventListener("keydown", (ev) => {
      if (ev.key === "Escape") {
        const varOverlay = $("costumeVariantOverlay");
        if (varOverlay && !varOverlay.classList.contains("hidden")) {
          if (S.closeVariantOverlay) S.closeVariantOverlay();
          else varOverlay.classList.add("hidden");
          return;
        }
        if (S.closeCostumeModal) S.closeCostumeModal();
        else $("costumeModal").classList.add("hidden");
        $("settingsModal").classList.add("hidden");
        $("presetModal").classList.add("hidden");
        $("downloadModal").classList.add("hidden");
        if ($("bulkDownloadModal")) $("bulkDownloadModal").classList.add("hidden");
        if ($("updateModal")) $("updateModal").classList.add("hidden");
      }
    });
  }

  S.boot = boot;
  S.refreshAssetCheck = refreshAssetCheck;
  S.renderRendersList = renderRendersList;
  S.refreshRenders = refreshRenders;
  S.refreshCacheStats = refreshCacheStats;

  S.wireSettings();
  S.wireLibrary();
  S.wireCast();
  S.wireCostumes();
  if (S.wireGacha) S.wireGacha();
  if (S.wireStory) S.wireStory();
  if (S.wireCostumeViewer) S.wireCostumeViewer();
  if (S.wireMysekai) S.wireMysekai();
  if (S.wireVirtualLive) S.wireVirtualLive();
  if (S.wireUpdater) S.wireUpdater();
  wireActions();

  let booted = false;
  const startOnce = () => {
    if (booted) return;
    booted = true;
    boot();
  };

  if (window.location.protocol === "file:") {
    // Native pywebview desktop mode: wait until pywebview has populated API methods
    const apiReady = () => Boolean(window.pywebview && window.pywebview.api && typeof window.pywebview.api.init_app === "function");
    if (apiReady()) {
      startOnce();
    } else {
      window.addEventListener("pywebviewready", () => {
        if (apiReady()) startOnce();
      }, { once: true });
      const poll = setInterval(() => {
        if (apiReady()) {
          clearInterval(poll);
          startOnce();
        }
      }, 40);
    }
  } else {
    // Local HTTP preview mode (--preview-port)
    startOnce();
  }
})();
