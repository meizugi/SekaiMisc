/* Shared Studio namespace, state store, dual pywebview/HTTP bridge, and helpers */

window.Studio = (() => {
  const state = {
    mvs: [],
    mvFilter: "all",
    characters: [],
    charById: {},
    presets: [],
    renders: [],
    settings: {
      resolution: "1920x1080",
      fps: 60,
      crf: 18,
      startSec: 0,
      maxDurationSec: 0,
      enableSpringBones: true,
      enableDof: true,
      trimSilentIntro: true,
      syncInsertCharacters: true,
      theme: "light",
    },
    thumbsBaseUrl: "",
    currentMv: null,
    officialSlots: [],
    slots: [],
    slotFilter: "all",
    swapSourceIdx: null,
    modalSlotIdx: null,
    modalTab: "body",
    modalCatalog: null,
    lastAssetCheck: null,
    busy: false,
    appMode: "3dmv",
    mvStep: "browser", // "browser" (song select) or "stage" (cast & export)
    gacha: {
      pullType: "10",
      slots: [4, 2, 2, 2, 2, 3, 2, 2, 2, 2],
      outcome: "auto",
      muteAudio: false,
      lastAssetCheck: null,
      renderPaused: false,
    },
    story: {
      step: "hub", // "hub" | "browser" | "detail"
      tab: "main_event", // "main_event" | "card" | "area"
      meta: null,
      unitFilter: "all",
      charFilter: 0,
      rarityFilter: "all",
      areaTypeFilter: "all",
      query: "",
      offset: 0,
      total: 0,
      mainEventData: { unitStories: [], eventStories: [], specialStories: [] },
      cardItems: [],
      areaLocations: [],
      detailArea: null,
      detailCharFilter: 0,
      detailQuery: "",
      currentGroup: null,
      currentEpisode: null,
      lastPlan: null,
      loadedOnce: false,
    },
    vl: {
      loadedOnce: false,
      lives: [],
      counts: {},
      category: "all",
      query: "",
      selectedId: null,
      detail: null,
    },
  };

  const $ = (id) => document.getElementById(id);

  async function apiCall(method, ...args) {
    if (window.pywebview && window.pywebview.api && typeof window.pywebview.api[method] === "function") {
      return window.pywebview.api[method](...args);
    }
    if (window.location.protocol === "file:") {
      throw new Error(`Desktop bridge method "${method}" is not ready.`);
    }
    const res = await fetch(`/api/${method}`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ args }),
    });
    return res.json();
  }

  function fmtBytes(b) {
    if (!b || b <= 0) return "0 B";
    if (b < 1024 * 1024) return `${(b / 1024).toFixed(0)} KB`;
    if (b < 1024 * 1024 * 1024) return `${(b / (1024 * 1024)).toFixed(1)} MB`;
    return `${(b / (1024 * 1024 * 1024)).toFixed(2)} GB`;
  }

  function setProgress(percent, message) {
    const pct = Math.max(0, Math.min(100, Math.round(percent || 0)));
    $("progressFill").style.width = `${pct}%`;
    $("progressPct").textContent = `${pct}%`;
    $("progressText").textContent = message || "";
  }

  function setBusy(busy) {
    state.busy = busy;
    $("btnWatchLive").disabled =
      busy ||
      (state.appMode === "3dmv" && (!state.currentMv || state.mvStep !== "stage")) ||
      (state.appMode === "story" && (!state.story.currentEpisode || state.story.step !== "detail")) ||
      (state.appMode === "vl" && !state.vl.selectedId);
    $("btnExportMp4").disabled = busy || !state.currentMv;
    $("btnDownloadSync").disabled = busy || !state.currentMv || Boolean(state.lastAssetCheck && state.lastAssetCheck.readyToPlay);
    $("btnConfirmDownload").disabled = busy;
    $("btnRefreshIndex").disabled = busy;
    const gExp = $("btnGachaExportMp4");
    if (gExp) gExp.disabled = busy;
    const gDl = $("btnGachaDownload");
    if (gDl) gDl.disabled = busy || Boolean(state.gacha.lastAssetCheck && state.gacha.lastAssetCheck.readyToPlay);
    const sExp = $("btnStoryExportMp4");
    if (sExp) sExp.disabled = busy || !state.story.currentEpisode;
  }

  window.__onProgress = (payload) => {
    if (!payload) return;
    setProgress(payload.percent ?? 0, payload.message ?? "");
  };

  function thumbsBase() {
    if (window.location.protocol !== "file:") return "/thumbs";
    if (state.thumbsBaseUrl) return state.thumbsBaseUrl.replace(/\/+$/, "");
    return window.location.pathname.includes("/_internal/ui/") ? "../../data/thumbs" : "../data/thumbs";
  }

  function charThumbUrl(cid) {
    return `${thumbsBase()}/char/${cid}.webp`;
  }

  function costumeThumbUrl(name) {
    return name ? `${thumbsBase()}/costume/${name}.webp` : "";
  }

  function jacketThumbUrl(asset) {
    return asset ? `${thumbsBase()}/jacket/${asset}.webp` : "";
  }

  function eventBannerThumbUrl(asset) {
    return asset ? `${thumbsBase()}/event_banner/${asset}.webp` : "";
  }

  function cardArtThumbUrl(asset) {
    return asset ? `${thumbsBase()}/card_art/${asset}.webp` : "";
  }

  function areaBgThumbUrl(bgName) {
    if (!bgName) return "";
    const safe = String(bgName).replace(/[^A-Za-z0-9_.-]+/g, "_");
    return `${thumbsBase()}/area_bg/${safe}.webp`;
  }

  return {
    state,
    $,
    apiCall,
    fmtBytes,
    setProgress,
    setBusy,
    charThumbUrl,
    costumeThumbUrl,
    jacketThumbUrl,
    eventBannerThumbUrl,
    cardArtThumbUrl,
    areaBgThumbUrl,
  };
})();
