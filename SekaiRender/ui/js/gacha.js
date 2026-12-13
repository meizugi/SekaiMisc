/* SekaiRender Startup Mode Chooser & Gacha Renderer Studio */

(() => {
  const S = window.Studio;
  const { state, $, apiCall, fmtBytes, setProgress, setBusy } = S;

  const RARITY_LABELS = { 2: "2★", 3: "3★", 4: "4★" };

  function effectiveGachaOutcome() {
    const g = state.gacha;
    if (g.outcome && g.outcome !== "auto") return g.outcome;
    const active = g.pullType === "1" ? g.slots.slice(0, 1) : g.slots;
    const maxR = Math.max(...active);
    if (maxR >= 4) return "4star";
    if (maxR === 3) return "3star";
    return "2star";
  }

  function updateAudioVariantBadge() {
    const pill = $("gachaAudioVariant");
    if (!pill) return;
    const out = effectiveGachaOutcome();
    const isRainbow = out === "4star" || out === "3to4";
    if (state.gacha.muteAudio) {
      pill.textContent = "Audio: Muted";
      pill.className = "audio-variant-pill";
    } else if (isRainbow) {
      pill.textContent = "Audio: 3rd Anniv BGM + Rainbow 4★ SE";
      pill.className = "audio-variant-pill is-rainbow";
    } else {
      pill.textContent = "Audio: 3rd Anniv BGM + Standard SE";
      pill.className = "audio-variant-pill";
    }
  }

  function renderOrbGrid() {
    const grid = $("gachaOrbGrid");
    if (!grid) return;
    const isSingle = state.gacha.pullType === "1";
    grid.classList.toggle("is-single", isSingle);
    grid.innerHTML = "";

    const count = isSingle ? 1 : 10;
    for (let i = 0; i < count; i++) {
      const r = state.gacha.slots[i] || 2;
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "gacha-orb-slot";
      btn.dataset.rarity = String(r);
      btn.title = "Click to cycle rarity (2★ → 3★ → 4★)";
      btn.innerHTML = `
        <span class="gacha-orb-slot-idx">${isSingle ? "SINGLE" : String(i + 1).padStart(2, "0")}</span>
        <span class="gacha-orb-stars">${RARITY_LABELS[r] || "2★"}</span>
      `;
      btn.addEventListener("click", () => {
        const cur = state.gacha.slots[i] || 2;
        state.gacha.slots[i] = cur === 2 ? 3 : cur === 3 ? 4 : 2;
        renderOrbGrid();
      });
      grid.appendChild(btn);
    }

    const active = state.gacha.slots.slice(0, count);
    const c4 = active.filter((x) => x === 4).length;
    const c3 = active.filter((x) => x === 3).length;
    const c2 = active.filter((x) => x === 2).length;
    const summaryEl = $("gachaSlotSummary");
    if (summaryEl) {
      summaryEl.textContent = `${c4}× 4★ · ${c3}× 3★ · ${c2}× 2★`;
    }
    updateAudioVariantBadge();
  }

  function rollRandomPull() {
    const isSingle = state.gacha.pullType === "1";
    const count = isSingle ? 1 : 10;
    const next = [...state.gacha.slots];
    for (let i = 0; i < count; i++) {
      const u = Math.random();
      if (i === 9 && !isSingle) {
        // Slot 10 guaranteed 3★+ (3% 4★, 97% 3★)
        next[i] = u < 0.03 ? 4 : 3;
      } else {
        // Standard Colorful Stage rates: 3% 4★, 8.5% 3★, 88.5% 2★
        next[i] = u < 0.03 ? 4 : u < 0.115 ? 3 : 2;
      }
    }
    state.gacha.slots = next;
    state.gacha.outcome = "auto";
    $("gachaOutcomeSelect").value = "auto";
    renderOrbGrid();
  }

  async function refreshGachaAssetCheck() {
    const res = await apiCall("check_gacha_assets");
    if (!res || !res.ok) return;
    state.gacha.lastAssetCheck = res;
    if (typeof res.downloadedBytes === "number") {
      $("cacheDiskBadge").textContent = `${fmtBytes(res.downloadedBytes)} cached`;
    }
    const badge = $("gachaAssetBadge");
    const msg = $("gachaAssetAlertText");
    const row = $("gachaAssetDownloadRow");
    const btn = $("btnGachaDownload");
    if (res.readyToPlay) {
      badge.className = "status-pill pill-ok";
      badge.textContent = "Ready";
      msg.className = "asset-status-msg is-ok";
      msg.textContent = "Gacha 3D assets & audio bundles ready.";
      row.classList.add("hidden");
      btn.disabled = true;
    } else {
      badge.className = "status-pill pill-danger";
      badge.textContent = "Missing";
      msg.className = "asset-status-msg is-missing";
      const mb = Math.max(0, Number(res.missingBytes || 0)) / (1024 * 1024);
      msg.textContent =
        res.missingCount > 0
          ? `Missing ${res.missingCount} gacha bundles (~${mb.toFixed(1)} MB).`
          : "Gacha bundles cached, needs Win64 setup.";
      row.classList.remove("hidden");
      btn.disabled = state.busy;
      btn.textContent = res.missingCount > 0 ? `Download (${mb.toFixed(1)} MB)` : "Prepare Assets";
    }
  }

  function buildGachaPayload() {
    const [w, h] = (state.settings.resolution || "1920x1080").split("x").map((x) => parseInt(x, 10));
    const pull = state.gacha.pullType === "1" ? state.gacha.slots.slice(0, 1) : state.gacha.slots.slice(0, 10);
    return {
      gachaMode: effectiveGachaOutcome(),
      gachaPull: pull,
      muteAudio: Boolean(state.gacha.muteAudio),
      width: w || 1920,
      height: h || 1080,
      fps: state.settings.fps || 60,
      crf: state.settings.crf || 18,
      videoEncoder: state.settings.videoEncoder || "nv12_auto",
      enableSpringBones: false,
      enableDof: Boolean(state.settings.enableDof),
    };
  }

  async function launchGachaLive() {
    if (state.busy) return;
    setBusy(true);
    try {
      const res = await apiCall("launch_gacha_live", buildGachaPayload());
      if (!res || !res.ok) setProgress(0, `Gacha live launch failed: ${(res && res.error) || "unknown error"}`);
      await refreshGachaAssetCheck();
    } finally {
      setBusy(false);
    }
  }

  async function exportGachaMp4() {
    if (state.busy) return;
    state.gacha.renderPaused = false;
    updatePauseBtn();
    setBusy(true);
    const pauseBtn = $("btnGachaPauseRender");
    if (pauseBtn) pauseBtn.disabled = false;
    try {
      const res = await apiCall("export_gacha_mp4", buildGachaPayload());
      if (!res || !res.ok) {
        setProgress(0, `Gacha export failed: ${(res && res.error) || "check unity_render.log"}`);
      }
      if (res && res.renders && S.renderRendersList) S.renderRendersList(res.renders);
      await refreshGachaAssetCheck();
    } finally {
      state.gacha.renderPaused = false;
      updatePauseBtn();
      if (pauseBtn) pauseBtn.disabled = true;
      setBusy(false);
    }
  }

  function updatePauseBtn() {
    const btn = $("btnGachaPauseRender");
    if (!btn) return;
    btn.textContent = state.gacha.renderPaused ? "Resume" : "Pause";
  }

  function setAppMode(mode, closePicker = true) {
    const prev = state.appMode;
    const target =
      mode === "gacha"
        ? "gacha"
        : mode === "story"
          ? "story"
          : mode === "costume"
            ? "costume"
            : mode === "mysekai"
              ? "mysekai"
              : mode === "vl"
                ? "vl"
                : "3dmv";
    state.appMode = target;
    $("gachaView").classList.toggle("hidden", target !== "gacha");
    if ($("storyView")) $("storyView").classList.toggle("hidden", target !== "story");
    if ($("costumeViewerView")) $("costumeViewerView").classList.toggle("hidden", target !== "costume");
    if ($("mysekaiView")) $("mysekaiView").classList.toggle("hidden", target !== "mysekai");
    if ($("virtualLiveView")) $("virtualLiveView").classList.toggle("hidden", target !== "vl");
    if (prev === "costume" && target !== "costume") {
      S.leaveCostumeMode?.();
    }
    if (prev === "mysekai" && target !== "mysekai") {
      S.leaveMysekaiMode?.();
    }
    if (target === "3dmv") {
      if (state.mvStep === "stage" && state.currentMv) {
        $("mvBrowserView").classList.add("hidden");
        $("mvStageView").classList.remove("hidden");
      } else {
        state.mvStep = "browser";
        $("mvBrowserView").classList.remove("hidden");
        $("mvStageView").classList.add("hidden");
        if (S.renderMvList) S.renderMvList();
      }
    } else {
      $("mvBrowserView").classList.add("hidden");
      $("mvStageView").classList.add("hidden");
    }
    for (const btn of document.querySelectorAll("#modeSwitchGroup .mode-tab")) {
      btn.classList.toggle("active", btn.dataset.appMode === target);
    }
    $("btnWatchLive").textContent =
      target === "gacha"
        ? "Watch Gacha 3D"
        : target === "story"
          ? "Read Live Story"
          : target === "costume"
            ? "Reload 3D Model"
            : target === "mysekai"
              ? "Reload Chibi 3D"
              : target === "vl"
                ? "Watch Virtual Live"
                : "Watch Live 3D";
    setBusy(state.busy);
    if (closePicker) {
      $("modePickerModal").classList.add("hidden");
    }
    if (target === "gacha") {
      renderOrbGrid();
      refreshGachaAssetCheck().catch(() => {});
    } else if (target === "story") {
      S.enterStoryMode?.();
    } else if (target === "costume") {
      S.enterCostumeMode?.();
    } else if (target === "mysekai") {
      S.enterMysekaiMode?.();
    } else if (target === "vl") {
      S.enterVirtualLiveMode?.();
    }
    if (S.refreshRenders) S.refreshRenders(true);
  }

  function wireGacha() {
    // Topbar switcher
    for (const btn of document.querySelectorAll("#modeSwitchGroup .mode-tab")) {
      btn.addEventListener("click", () => {
        if (state.busy) return;
        const m = btn.dataset.appMode;
        if (m === "3dmv" && state.appMode === "3dmv" && state.mvStep === "stage") {
          S.showMvBrowser?.();
        } else if (m === "story" && state.appMode === "story" && state.story.step !== "hub") {
          S.showStoryHub?.();
        } else {
          setAppMode(m, true);
        }
      });
    }

    // Startup mode picker cards
    $("btnPick3dmv").addEventListener("click", () => {
      state.mvStep = "browser";
      setAppMode("3dmv", true);
    });
    $("btnPickGacha").addEventListener("click", () => setAppMode("gacha", true));
    const pickerThemeBtn = $("btnPickerTheme");
    if (pickerThemeBtn) {
      pickerThemeBtn.addEventListener("click", () => $("btnTheme").click());
    }

    // Pull type segmented buttons
    for (const btn of document.querySelectorAll("#gachaPullTypeGroup .seg")) {
      btn.addEventListener("click", () => {
        state.gacha.pullType = btn.dataset.pullType === "1" ? "1" : "10";
        for (const b of document.querySelectorAll("#gachaPullTypeGroup .seg")) {
          b.classList.toggle("active", b === btn);
        }
        renderOrbGrid();
      });
    }

    $("gachaOutcomeSelect").addEventListener("change", () => {
      state.gacha.outcome = $("gachaOutcomeSelect").value || "auto";
      updateAudioVariantBadge();
    });

    $("gachaMuteToggle").addEventListener("change", () => {
      state.gacha.muteAudio = $("gachaMuteToggle").checked;
      updateAudioVariantBadge();
    });

    $("btnGachaRoll").addEventListener("click", rollRandomPull);
    $("btnGachaPresetAll4").addEventListener("click", () => {
      state.gacha.slots = [4, 4, 4, 4, 4, 4, 4, 4, 4, 4];
      state.gacha.outcome = "4star";
      $("gachaOutcomeSelect").value = "4star";
      renderOrbGrid();
    });
    $("btnGachaPresetFlip").addEventListener("click", () => {
      state.gacha.slots = [4, 2, 2, 3, 2, 2, 2, 3, 2, 2];
      state.gacha.outcome = "3to4";
      $("gachaOutcomeSelect").value = "3to4";
      renderOrbGrid();
    });
    $("btnGachaPresetMin").addEventListener("click", () => {
      state.gacha.slots = [2, 2, 2, 2, 2, 2, 2, 2, 2, 3];
      state.gacha.outcome = "3star";
      $("gachaOutcomeSelect").value = "3star";
      renderOrbGrid();
    });

    $("btnGachaDownload").addEventListener("click", async () => {
      if (state.busy) return;
      setBusy(true);
      try {
        const res = await apiCall("download_gacha_assets");
        if (!res || !res.ok) setProgress(0, `Gacha download failed: ${(res && res.error) || "unknown error"}`);
        await refreshGachaAssetCheck();
      } finally {
        setBusy(false);
      }
    });

    $("btnGachaExportMp4").addEventListener("click", exportGachaMp4);
    $("btnGachaPauseRender").addEventListener("click", async () => {
      const next = !state.gacha.renderPaused;
      const res = await apiCall("set_render_paused", next);
      if (res && res.ok) {
        state.gacha.renderPaused = Boolean(res.paused);
        updatePauseBtn();
      }
    });
    $("btnGachaOpenOut").addEventListener("click", async () => {
      await apiCall("open_output_folder");
      if (S.refreshRenders) S.refreshRenders(true);
    });
    $("btnGachaOpenSettings").addEventListener("click", () => S.openSettingsModal?.());

    renderOrbGrid();
  }

  S.setAppMode = setAppMode;
  S.wireGacha = wireGacha;
  S.launchGachaLive = launchGachaLive;
  S.refreshGachaAssetCheck = refreshGachaAssetCheck;
})();
