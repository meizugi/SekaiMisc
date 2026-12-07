/* Asset checker, Recent Renders, Watch Live / Export MP4 actions, and app boot */

(() => {
  const S = window.Studio;
  const { state, $, apiCall, fmtBytes, setProgress, setBusy } = S;

  async function refreshAssetCheck() {
    if (!state.currentMv) return;
    const vocal = $("vocalSelect").value || "";
    const res = await apiCall("check_assets", state.currentMv.mvId, state.slots, vocal);
    if (!res.ok) return;

    $("statTotalBundles").textContent = String(res.totalCount);
    $("statMissingBundles").textContent = String(res.missingCount);
    $("statUnsyncedBundles").textContent = String(res.unsyncedCount);
    $("statMissingSize").textContent = fmtBytes(res.missingBytes);
    if (typeof res.downloadedBytes === "number") {
      $("cacheDiskBadge").textContent = `${fmtBytes(res.downloadedBytes)} cached`;
    }

    const badge = $("assetBadge");
    if (res.readyToPlay) {
      badge.className = "status-pill pill-ok";
      badge.textContent = "READY";
    } else if (res.missingCount > 0) {
      badge.className = "status-pill pill-warn";
      badge.textContent = `${res.missingCount} MISSING`;
    } else {
      badge.className = "status-pill pill-sky";
      badge.textContent = `${res.unsyncedCount} TO SYNC`;
    }

    $("missingListPreview").textContent =
      res.missing && res.missing.length > 0
        ? res.missing.join("\n")
        : "All bundles for this lineup are cached locally.";
  }

  function renderRendersList(renders) {
    state.renders = renders || [];
    $("renderCountBadge").textContent = String(state.renders.length);
    const el = $("renderList");
    el.innerHTML = "";
    if (state.renders.length === 0) {
      el.innerHTML = `<div class="cdn-note">No exported MP4s yet.</div>`;
      return;
    }
    for (const r of state.renders) {
      const row = document.createElement("div");
      row.className = "render-item";
      row.innerHTML = `
        <div class="render-info">
          <span class="render-name"></span>
          <span class="render-meta">${fmtBytes(r.sizeBytes)}</span>
        </div>
        <button class="btn btn-xs btn-ghost" type="button">Play</button>
      `;
      row.querySelector(".render-name").textContent = r.name;
      row.querySelector(".render-name").title = r.name;
      row.querySelector("button").addEventListener("click", () => apiCall("open_render_file", r.name));
      el.appendChild(row);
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
      slots: state.slots,
      width: w || 1920,
      height: h || 1080,
      fps: state.settings.fps || 60,
      crf: state.settings.crf || 18,
      startSec: state.settings.startSec || 0,
      maxDurationSec: state.settings.maxDurationSec || 0,
      enableSpringBones: state.settings.enableSpringBones !== false,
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

      if (res.settings) S.applySettingsToUi(res.settings);
      $("cdnMetaBadge").textContent = res.cdnVersion || "JP CDN";
      $("cacheDiskBadge").textContent = `${fmtBytes(res.downloadedBytes)} cached`;
      renderRendersList(res.renders || []);
      S.renderPresetsDropdown(res.presets || []);
      S.renderMvList();

      const initialMv = state.mvs.some((m) => m.mvId === "0730")
        ? "0730"
        : state.mvs.length > 0
          ? state.mvs[0].mvId
          : "";
      if (initialMv) {
        await S.selectMv(initialMv);
      } else {
        setProgress(100, "Catalog ready.");
      }
    } catch (err) {
      setProgress(0, `Startup error: ${err && err.message ? err.message : String(err)}`);
    }
  }

  function wireActions() {
    $("vocalSelect").addEventListener("change", refreshAssetCheck);

    $("btnDownloadSync").addEventListener("click", async () => {
      if (!state.currentMv) return;
      setBusy(true);
      try {
        const res = await apiCall("download_and_sync", state.currentMv.mvId, state.slots, $("vocalSelect").value || "");
        if (!res.ok) setProgress(0, `Error: ${res.error}`);
        await refreshAssetCheck();
      } finally {
        setBusy(false);
      }
    });

    $("btnRefreshIndex").addEventListener("click", async () => {
      setBusy(true);
      try {
        const res = await apiCall("refresh_cdn_index");
        if (!res.ok) setProgress(0, `Error: ${res.error}`);
        else await boot();
      } finally {
        setBusy(false);
      }
    });

    $("btnWatchLive").addEventListener("click", async () => {
      if (!state.currentMv) return;
      setBusy(true);
      try {
        const res = await apiCall("launch_live", buildRunPayload());
        if (!res.ok) setProgress(0, `Live launch failed: ${res.error}`);
        await refreshAssetCheck();
      } finally {
        setBusy(false);
      }
    });

    $("btnExportMp4").addEventListener("click", async () => {
      if (!state.currentMv) return;
      setBusy(true);
      try {
        const res = await apiCall("export_mp4", buildRunPayload());
        if (!res.ok) setProgress(0, `Export failed: ${res.error || "check unity_render.log"}`);
        if (res.renders) renderRendersList(res.renders);
        await refreshAssetCheck();
      } finally {
        setBusy(false);
      }
    });

    $("btnStop").addEventListener("click", async () => {
      await apiCall("stop_unity");
      setBusy(false);
    });

    $("btnOpenOut").addEventListener("click", () => apiCall("open_output_folder"));

    window.addEventListener("keydown", (ev) => {
      if (ev.key === "Escape") {
        $("costumeModal").classList.add("hidden");
        $("settingsModal").classList.add("hidden");
        $("presetModal").classList.add("hidden");
      }
    });
  }

  S.refreshAssetCheck = refreshAssetCheck;
  S.renderRendersList = renderRendersList;

  S.wireSettings();
  S.wireLibrary();
  S.wireCast();
  S.wireCostumes();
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
