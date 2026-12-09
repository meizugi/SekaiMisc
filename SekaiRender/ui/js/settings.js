/* Theme toggle, Settings modal (Export preferences + Live 3D hotkeys), persistence */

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
    const parts = [`${h || "1080"}p`, `${state.settings.fps || 60} fps`, `CRF ${state.settings.crf || 18}`];
    if (state.settings.startSec > 0 || state.settings.maxDurationSec > 0) {
      const endTag = state.settings.maxDurationSec > 0 ? `+${state.settings.maxDurationSec}s` : "end";
      parts.push(`${state.settings.startSec}s..${endTag}`);
    }
    $("exportSpecSummary").textContent = parts.join(" · ");
    const gSpec = $("gachaExportSpecSummary");
    if (gSpec) {
      gSpec.textContent = [`${h || "1080"}p`, `${state.settings.fps || 60} fps`, `CRF ${state.settings.crf || 18}`].join(" · ");
    }
    const sSpec = $("storyExportSpecSummary");
    if (sSpec) {
      sSpec.textContent = [`${h || "1080"}p`, `${state.settings.fps || 60} fps`, `CRF ${state.settings.crf || 18}`].join(" · ");
    }
  }

  function openSettingsModal() {
    $("settingsModal").classList.remove("hidden");
    if (S.refreshCacheStats) S.refreshCacheStats();
  }

  function closeSettingsModal() {
    $("settingsModal").classList.add("hidden");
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

    for (const id of ["expRes", "expFps", "expCrf", "expStart", "expDur", "expSpring", "expDof", "expTrimIntro", "expSyncInsert"]) {
      if ($(id)) $(id).addEventListener("change", readSettingsFromUi);
    }
  }

  S.applySettingsToUi = applySettingsToUi;
  S.updateExportSummary = updateExportSummary;
  S.openSettingsModal = openSettingsModal;
  S.closeSettingsModal = closeSettingsModal;
  S.wireSettings = wireSettings;
})();
