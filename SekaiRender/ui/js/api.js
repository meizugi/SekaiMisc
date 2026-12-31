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

  let pickerProgressActive = false;

  function syncModePickerProgress(show) {
    const bar = document.querySelector(".mode-picker-progress");
    const modal = $("modePickerModal");
    if (!bar) return;
    const modalOpen = Boolean(modal && !modal.classList.contains("hidden"));
    bar.classList.toggle("hidden", !(modalOpen && show));
  }

  function setProgress(percent, message) {
    const pct = Math.max(0, Math.min(100, Math.round(percent || 0)));
    $("progressFill").style.width = `${pct}%`;
    $("progressPct").textContent = `${pct}%`;
    $("progressText").textContent = message || "";
    const pFill = $("pickerProgressFill");
    const pPct = $("pickerProgressPct");
    const pText = $("pickerProgressText");
    if (pFill) pFill.style.width = `${pct}%`;
    if (pPct) pPct.textContent = `${pct}%`;
    if (pText) pText.textContent = message || "";
    const modal = $("modePickerModal");
    const modalOpen = Boolean(modal && !modal.classList.contains("hidden"));
    if (modalOpen && (state.busy || pickerProgressActive)) {
      syncModePickerProgress(true);
    } else if (!modalOpen) {
      pickerProgressActive = false;
      syncModePickerProgress(false);
    }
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
    const pBulk = $("btnPickerBulkDownload");
    if (pBulk) pBulk.disabled = busy;
    const pStop = $("btnPickerStop");
    if (pStop) pStop.disabled = !busy;
    const modal = $("modePickerModal");
    const modalOpen = Boolean(modal && !modal.classList.contains("hidden"));
    if (busy && modalOpen) {
      pickerProgressActive = true;
      syncModePickerProgress(true);
    } else if (!modalOpen) {
      pickerProgressActive = false;
      syncModePickerProgress(false);
    } else if (pickerProgressActive) {
      syncModePickerProgress(true);
    }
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

  function mysekaiFixtureThumbUrl(key) {
    return key ? `${thumbsBase()}/mysekai_fixture/${key}.webp` : "";
  }

  function groupCostumeItems(rawItems, localOnly = false, query = "", filterOpts = null) {
    const q = (query || "").trim().toLowerCase();
    const src = (filterOpts && filterOpts.source) || "all";
    const ownerId = Number((filterOpts && filterOpts.cardOwnerId) || 0);
    const groups = [];
    const byKey = new Map();
    for (const it of rawItems || []) {
      if (localOnly && !it.downloaded) continue;
      const itemOwner = Number(it.cardOwnerId || 0);
      if (src === "card") {
        if (itemOwner <= 0) continue;
        if (ownerId > 0 && itemOwner !== ownerId) continue;
      } else if (src === "noncard") {
        if (itemOwner > 0) continue;
      }
      if (q) {
        const hay = `${it.name || ""} ${it.assetName || ""} ${it.colorName || ""}`.toLowerCase();
        if (!hay.includes(q)) continue;
      }
      const key = it.groupKey || it.assetName || "__none__";
      let g = byKey.get(key);
      if (!g) {
        g = { key, assetName: it.assetName || "", baseName: it.name || it.assetName || "None", variants: [] };
        byKey.set(key, g);
        groups.push(g);
      }
      g.variants.push(it);
    }
    for (const g of groups) {
      if (g.variants.length > 1) g.variants.sort((a, b) => (a.colorId || 1) - (b.colorId || 1));
    }
    return groups;
  }

  function collectCardOwners(catalog) {
    const owners = new Set();
    if (!catalog) return [];
    for (const tab of ["body", "head", "hair"]) {
      for (const it of catalog[tab] || []) {
        const oid = Number(it.cardOwnerId || 0);
        if (oid > 0) owners.add(oid);
      }
    }
    const order = (state.characters || []).map((c) => c.id);
    return Array.from(owners).sort((a, b) => {
      const ia = order.indexOf(a);
      const ib = order.indexOf(b);
      if (ia >= 0 && ib >= 0) return ia - ib;
      return a - b;
    });
  }

  function renderCardOwnerStrip(container, owners, selectedOwnerId, onSelect) {
    if (!container) return;
    container.innerHTML = "";
    const frag = document.createDocumentFragment();

    const allBtn = document.createElement("button");
    allBtn.type = "button";
    allBtn.className = "card-owner-all" + (!selectedOwnerId ? " active" : "");
    allBtn.textContent = "All";
    allBtn.title = "All characters' card costumes";
    allBtn.addEventListener("click", () => onSelect(0));
    frag.appendChild(allBtn);

    for (const cid of owners || []) {
      const ch = state.charById[cid] || { name: `Char ${cid}`, color: "#00aba1" };
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "card-owner-pill" + (selectedOwnerId === cid ? " active" : "");
      btn.style.setProperty("--char-color", ch.color || "#00aba1");
      btn.title = `${ch.name}'s card costumes`;
      btn.innerHTML = `<img src="${charThumbUrl(cid)}" loading="lazy" alt="" />`;
      btn.addEventListener("click", () => onSelect(cid));
      frag.appendChild(btn);
    }
    container.appendChild(frag);
  }

  function pickColorPreferred(items, prefColorId) {
    if (!items || items.length === 0) return null;
    return (
      items.find((x) => (x.colorId || 1) === (prefColorId || 1)) ||
      items.find((x) => (x.colorId || 1) === 1) ||
      items[0]
    );
  }

  function collectMatchingSetParts(src, groupId, prefColorId) {
    if (!src || !groupId) return [];
    const parts = [];
    const bodies = (src.body || []).filter((x) => Number(x.groupId || 0) === groupId);
    const bodyPick = pickColorPreferred(bodies, prefColorId);
    if (bodyPick) parts.push({ tab: "body", label: "Body", item: bodyPick });

    const headsByKey = new Map();
    for (const h of src.head || []) {
      if (Number(h.groupId || 0) !== groupId || !h.assetName) continue;
      const gkey = h.groupKey || h.assetName;
      if (!headsByKey.has(gkey)) headsByKey.set(gkey, []);
      headsByKey.get(gkey).push(h);
    }
    let accIdx = 0;
    for (const list of headsByKey.values()) {
      const pick = pickColorPreferred(list, prefColorId);
      if (pick) {
        accIdx++;
        parts.push({ tab: "head", label: headsByKey.size > 1 ? `Acc ${accIdx}` : "Accessory", item: pick });
      }
    }

    const hairs = (src.hair || []).filter((x) => Number(x.groupId || 0) === groupId);
    if (hairs.length > 0) parts.push({ tab: "hair", label: "Hairstyle", item: hairs[0] });
    return parts;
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
    mysekaiFixtureThumbUrl,
    groupCostumeItems,
    collectCardOwners,
    renderCardOwnerStrip,
    pickColorPreferred,
    collectMatchingSetParts,
  };
})();
