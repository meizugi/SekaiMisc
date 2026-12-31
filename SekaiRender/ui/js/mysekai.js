/* MySEKAI Chibi & Interactive Furniture Studio UI */

(() => {
  const S = window.Studio;
  const { state, $, apiCall, setProgress, charThumbUrl, mysekaiFixtureThumbUrl } = S;

  const UNIT_SHORT = {
    light_sound: "L/n",
    idol: "MMJ",
    street: "VBS",
    theme_park: "WxS",
    school_refusal: "N25",
    piapro: "VS",
  };

  const ms = {
    initialized: false,
    chibis: [],
    chibiByUnit: {},
    unitId: 1,
    tab: "furniture", // "furniture" | "basic" | "emote"
    showAllFurniture: false,
    query: "",
    interactions: null,
    activeActionId: "",
    activeFixtureLabel: "",
    activeFixtureItem: null,
    partnerUnits: [], // Companion unitIds (length = maxSlots - 1, 0 = empty/solo)
    fixtureSurface: "ground", // "ground" (0m), "low" (0.22m), "table" (0.35m)
    backdrop: "light",
    autoGround: false, // When true: "room"-only furniture -> House Floor, outdoor/idle -> Grass
    cameraPreset: "front",
    autoRotate: false,
    docked: true,
    loadingGen: 0,
    actionGen: 0,
    thumbTimer: 0,
    thumbFlushing: false,
    thumbRetries: new Map(), // iconKey -> retry count
    pendingThumbItems: new Map(), // iconKey -> { key, bundle, imgs: Set<HTMLImageElement> }
    resizeObs: null,
    syncTimer: 0,
  };

  function isAnyBlockingModalOpen() {
    for (const id of ["modePickerModal", "settingsModal", "updateModal", "downloadModal", "presetModal", "costumeModal", "bulkDownloadModal"]) {
      const el = $(id);
      if (el && !el.classList.contains("hidden")) return true;
    }
    return false;
  }

  function getViewportRect() {
    const host = $("msViewportHost");
    if (!host) return null;
    const r = host.getBoundingClientRect();
    const dpr = window.devicePixelRatio || 1;
    return {
      x: Math.round(r.left * dpr),
      y: Math.round(r.top * dpr),
      width: Math.max(120, Math.round(r.width * dpr)),
      height: Math.max(120, Math.round(r.height * dpr)),
    };
  }

  async function syncViewportVisibility(forceHide = false) {
    const visible = !forceHide && state.appMode === "mysekai" && !isAnyBlockingModalOpen() && !document.hidden;
    const rect = visible ? getViewportRect() : null;
    try {
      await apiCall("mysekai_sync_bounds", rect, visible, ms.docked);
    } catch {
      // ignore if viewer not started yet
    }
  }

  function scheduleViewportSync() {
    clearTimeout(ms.syncTimer);
    ms.syncTimer = setTimeout(() => syncViewportVisibility(false), 35);
  }

  function renderChibiStrip() {
    const strip = $("msCharStrip");
    if (!strip) return;
    strip.innerHTML = "";
    const frag = document.createDocumentFragment();
    for (const ch of ms.chibis) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "ms-char-pill" + (ch.unitId === ms.unitId ? " active" : "");
      btn.dataset.unitId = String(ch.unitId);
      btn.style.setProperty("--char-color", ch.color || "#00aba1");
      btn.title = `${ch.name} · ${ch.unitLabel} (${ch.officialFurnitureCount || 0} official furniture)`;
      const showDot = ch.characterId >= 21 && ch.unit !== "piapro";
      const dotHtml = showDot ? `<span class="ms-char-unit-dot">${UNIT_SHORT[ch.unit] || ""}</span>` : "";
      btn.innerHTML = `<img src="${charThumbUrl(ch.characterId)}" loading="lazy" alt="" />${dotHtml}`;
      btn.addEventListener("click", () => selectChibi(ch.unitId));
      frag.appendChild(btn);
    }
    strip.appendChild(frag);
  }

  function updateChibiHeader() {
    const ch = ms.chibiByUnit[ms.unitId];
    if (!ch) return;
    if ($("msCharSwatch")) $("msCharSwatch").style.background = ch.color || "#00aba1";
    if ($("msCharName")) $("msCharName").textContent = ch.name;
    if ($("msCharUnit")) $("msCharUnit").textContent = `${ch.unitLabel} · MySEKAI Chibi`;
    document.querySelectorAll("#msCharStrip .ms-char-pill").forEach((el) => {
      el.classList.toggle("active", Number(el.dataset.unitId) === ms.unitId);
    });
  }

  function syncBackdropUi() {
    const autoBtn = $("btnMsAutoGround");
    if (autoBtn) autoBtn.classList.toggle("active", ms.autoGround);
    for (const b of document.querySelectorAll("#msBackdropSwatches .cv-swatch")) {
      b.classList.toggle("active", b.dataset.msBackdrop === ms.backdrop);
    }
  }

  function applyAutoGroundForItem(fixtureItem) {
    if (!ms.autoGround) return;
    const nextBg = fixtureItem && fixtureItem.siteType === "room" ? "room" : "grass";
    if (ms.backdrop !== nextBg) {
      ms.backdrop = nextBg;
      syncBackdropUi();
      apiCall("mysekai_backdrop", ms.backdrop).catch(() => {});
    }
  }

  function updateActiveStatusPill(label, hasFurniture = false) {
    const pill = $("msActiveActionPill");
    if (pill) pill.textContent = label || "Idle";
    const clrBtn = $("btnMsClearFixture");
    if (clrBtn) clrBtn.classList.toggle("hidden", !hasFurniture);
  }

  function scheduleFixtureThumbHydration(key, bundle, imgEl) {
    if (!key || !bundle) return;
    let entry = ms.pendingThumbItems.get(key);
    if (!entry) {
      entry = { key, bundle, imgs: new Set() };
      ms.pendingThumbItems.set(key, entry);
    }
    entry.imgs.add(imgEl);
    if (!ms.thumbFlushing) {
      clearTimeout(ms.thumbTimer);
      ms.thumbTimer = setTimeout(flushFixtureThumbs, 50);
    }
  }

  async function flushFixtureThumbs() {
    if (ms.thumbFlushing || ms.pendingThumbItems.size === 0) return;
    ms.thumbFlushing = true;
    const batch = Array.from(ms.pendingThumbItems.values()).slice(0, 48);
    for (const b of batch) ms.pendingThumbItems.delete(b.key);
    let anyRetryQueued = false;
    try {
      const res = await apiCall(
        "ensure_mysekai_fixture_thumbs",
        batch.map((b) => ({ key: b.key, bundle: b.bundle }))
      );
      const ready = new Set((res && res.ok && Array.isArray(res.readyKeys)) ? res.readyKeys : []);
      const bust = Date.now();
      for (const b of batch) {
        if (ready.has(b.key)) {
          ms.thumbRetries.delete(b.key);
          const baseUrl = mysekaiFixtureThumbUrl(b.key);
          for (const img of b.imgs) {
            if (!img.isConnected) continue;
            img.classList.remove("is-placeholder");
            img.src = `${baseUrl}?v=${bust}`;
          }
          if (ms.interactions && Array.isArray(ms.interactions.furnitureInteractions)) {
            for (const fi of ms.interactions.furnitureInteractions) {
              if (fi.iconKey === b.key) fi.iconCached = true;
            }
          }
        } else {
          // Re-queue transient CDN failures (up to 3 retries) so icons never stay blank permanently
          const tries = (ms.thumbRetries.get(b.key) || 0) + 1;
          if (tries <= 3) {
            ms.thumbRetries.set(b.key, tries);
            const liveImgs = new Set(Array.from(b.imgs).filter((im) => im.isConnected));
            if (liveImgs.size > 0) {
              const existing = ms.pendingThumbItems.get(b.key);
              if (existing) {
                for (const im of liveImgs) existing.imgs.add(im);
              } else {
                ms.pendingThumbItems.set(b.key, { key: b.key, bundle: b.bundle, imgs: liveImgs });
              }
              anyRetryQueued = true;
            }
          }
        }
      }
    } catch {
      // Re-queue entire batch on unexpected IPC/network error (up to 3 retries)
      for (const b of batch) {
        const tries = (ms.thumbRetries.get(b.key) || 0) + 1;
        if (tries <= 3) {
          ms.thumbRetries.set(b.key, tries);
          const liveImgs = new Set(Array.from(b.imgs).filter((im) => im.isConnected));
          if (liveImgs.size > 0) {
            ms.pendingThumbItems.set(b.key, { key: b.key, bundle: b.bundle, imgs: liveImgs });
            anyRetryQueued = true;
          }
        }
      }
    } finally {
      ms.thumbFlushing = false;
    }
    if (ms.pendingThumbItems.size > 0) {
      clearTimeout(ms.thumbTimer);
      ms.thumbTimer = setTimeout(flushFixtureThumbs, anyRetryQueued ? 450 : 60);
    }
  }

  function renderInteractionsPane() {
    const scroll = $("msGridScroll");
    const subbar = $("msFurnitureSubbar");
    if (!scroll) return;
    ms.pendingThumbItems.clear();
    scroll.innerHTML = "";

    const data = ms.interactions;
    if (!data || !data.ok) {
      scroll.innerHTML = `<div class="ms-empty">Loading MySEKAI animations...</div>`;
      return;
    }

    if ($("msTabCntFurniture")) $("msTabCntFurniture").textContent = String((data.furnitureInteractions || []).length);
    if ($("msTabCntBasic")) $("msTabCntBasic").textContent = String((data.basicMotions || []).length);
    const emoteTotal = (data.soloMotions || []).length + (data.emoteMotions || []).length;
    if ($("msTabCntEmote")) $("msTabCntEmote").textContent = String(emoteTotal);

    if (subbar) subbar.classList.toggle("hidden", ms.tab !== "furniture");
    if ($("msFurnitureScopeNote")) {
      const ch = ms.chibiByUnit[ms.unitId];
      const offCnt = Number(data.officialFurnitureCount || 0);
      const totCnt = Number(data.totalFurnitureCount || 0);
      $("msFurnitureScopeNote").textContent = ms.showAllFurniture
        ? `Showing all ${totCnt} interactive furniture (${offCnt} official for ${ch ? ch.shortName : "character"})`
        : `Showing ${offCnt} official furniture interactions for ${ch ? ch.shortName : "character"}`;
    }

    const q = (ms.query || "").trim().toLowerCase();

    if (ms.tab === "furniture") {
      const items = (data.furnitureInteractions || []).filter((it) => {
        if (!q) return true;
        return `${it.label || ""} ${it.fixtureName || ""} ${it.fixtureAsset || ""} ${it.timelineName || ""}`.toLowerCase().includes(q);
      });

      if (items.length === 0) {
        scroll.innerHTML = `<div class="ms-empty">${
          q
            ? "No matching interactive furniture found."
            : "No official furniture interactions for this character yet — toggle 'Show All' above to try any furniture!"
        }</div>`;
        return;
      }

      const grid = document.createElement("div");
      grid.className = "ms-fixture-grid";
      const frag = document.createDocumentFragment();
      for (const it of items) {
        const card = document.createElement("button");
        card.type = "button";
        card.className = "ms-fixture-card" + (ms.activeActionId === it.id ? " active" : "");
        card.dataset.actionId = it.id;
        card.title = `${it.label} — clicks spawns furniture & plays interaction`;

        const thumbWrap = document.createElement("div");
        thumbWrap.className = "ms-fixture-thumb-wrap";
        const img = document.createElement("img");
        img.className = "ms-fixture-thumb" + (it.iconCached ? "" : " is-placeholder");
        img.loading = "lazy";
        img.alt = "";
        if (it.iconKey && it.iconCached) {
          img.src = mysekaiFixtureThumbUrl(it.iconKey);
          img.addEventListener("error", () => {
            if (img.dataset.retried === "1") return;
            img.dataset.retried = "1";
            img.classList.add("is-placeholder");
            img.src = "data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg'/%3E";
            if (it.iconBundle) scheduleFixtureThumbHydration(it.iconKey, it.iconBundle, img);
          });
        } else {
          img.src = "data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg'/%3E";
          if (it.iconKey && it.iconBundle) {
            scheduleFixtureThumbHydration(it.iconKey, it.iconBundle, img);
          }
        }
        thumbWrap.appendChild(img);

        if (ms.showAllFurniture && it.isOfficial) {
          const badge = document.createElement("span");
          badge.className = "ms-official-badge";
          badge.textContent = "OFFICIAL";
          thumbWrap.appendChild(badge);
        }

        if ((it.maxSlots || 1) >= 2) {
          const sBadge = document.createElement("span");
          sBadge.className = "ms-slots-badge";
          sBadge.textContent = `${it.maxSlots}P`;
          thumbWrap.appendChild(sBadge);
        }

        const title = document.createElement("div");
        title.className = "ms-fixture-title";
        title.textContent = it.label || it.fixtureName;

        const sub = document.createElement("div");
        sub.className = "ms-fixture-sub";
        const slotTag = (it.maxSlots || 1) >= 2 ? ` · ${it.maxSlots}P` : "";
        const siteTag = it.siteType === "room" ? " · Indoor" : (it.siteType === "home" ? " · Outdoor" : "");
        sub.textContent = (it.isOfficial ? "Auto-spawn · Official" : "Auto-spawn · Shared Rig") + slotTag + siteTag;

        card.appendChild(thumbWrap);
        card.appendChild(title);
        card.appendChild(sub);
        card.addEventListener("click", () => playFurnitureInteraction(it));
        frag.appendChild(card);
      }
      grid.appendChild(frag);
      scroll.appendChild(grid);
      return;
    }

    if (ms.tab === "basic") {
      const items = (data.basicMotions || []).filter((it) => !q || `${it.label} ${it.clipBase}`.toLowerCase().includes(q));
      appendMotionSection(scroll, "Signature Idle & Movement", items);
      return;
    }

    // Emotes & Solo tab
    const solo = (data.soloMotions || []).filter((it) => !q || `${it.label} ${it.clipBase}`.toLowerCase().includes(q));
    const emotes = (data.emoteMotions || []).filter((it) => !q || `${it.label} ${it.clipBase}`.toLowerCase().includes(q));
    if (solo.length > 0) appendMotionSection(scroll, `Character Solo Actions (${solo.length})`, solo);
    if (emotes.length > 0) appendMotionSection(scroll, `Common Chibi Emotes (${emotes.length})`, emotes);
    if (solo.length === 0 && emotes.length === 0) {
      scroll.innerHTML = `<div class="ms-empty">${
        q ? "No matching animations found." : "Select a character to download & index chibi emotes."
      }</div>`;
    }
  }

  function appendMotionSection(container, heading, items) {
    const head = document.createElement("div");
    head.className = "ms-section-head";
    head.innerHTML = `<span>${heading}</span><span>${items.length}</span>`;
    container.appendChild(head);

    const grid = document.createElement("div");
    grid.className = "ms-motion-grid";
    const frag = document.createDocumentFragment();
    for (const it of items) {
      const card = document.createElement("button");
      card.type = "button";
      card.className = "ms-motion-card" + (ms.activeActionId === it.id ? " active" : "");
      card.dataset.actionId = it.id;
      card.innerHTML = `<div class="ms-motion-title"></div><div class="ms-motion-meta"></div>`;
      card.querySelector(".ms-motion-title").textContent = it.label;
      card.querySelector(".ms-motion-meta").textContent =
        it.eyePreset && it.eyePreset !== "normal"
          ? `${it.clipBase} · ${it.eyePreset}`
          : it.clipBase;
      card.addEventListener("click", () => playChibiMotion(it));
      frag.appendChild(card);
    }
    grid.appendChild(frag);
    container.appendChild(grid);
  }

  function highlightActiveCard() {
    document.querySelectorAll("#msGridScroll [data-action-id]").forEach((el) => {
      el.classList.toggle("active", el.dataset.actionId === ms.activeActionId);
    });
  }

  async function refreshInteractionsList(expectedLoadGen = ms.loadingGen) {
    const reqUnitId = ms.unitId;
    const reqShowAll = ms.showAllFurniture;
    try {
      const res = await apiCall("get_mysekai_interactions", reqUnitId, reqShowAll);
      if (expectedLoadGen !== ms.loadingGen || reqUnitId !== ms.unitId) return;
      if (res && res.ok) {
        ms.interactions = res;
        renderInteractionsPane();
      }
    } catch {
      // ignore transient fetch errors
    }
  }

  function formatChibiOptionLabel(ch) {
    if (!ch) return "";
    if (ch.characterId >= 21 && ch.unit && ch.unit !== "piapro") {
      return `${ch.shortName || ch.name} (${UNIT_SHORT[ch.unit] || ch.unitLabel})`;
    }
    return ch.name || ch.shortName || `Unit ${ch.unitId}`;
  }

  function renderPartnerBar() {
    const bar = $("msPartnerBar");
    if (!bar) return;
    const item = ms.activeFixtureItem;
    const maxSlots = item ? Number(item.maxSlots || 1) : 1;
    const hasSurface = !!(item && item.hasSurfaceVariants);
    if (!item || (maxSlots < 2 && !hasSurface) || ms.tab !== "furniture") {
      bar.classList.add("hidden");
      bar.innerHTML = "";
      return;
    }

    bar.classList.remove("hidden");
    bar.innerHTML = "";

    if (hasSurface) {
      const surfRow = document.createElement("div");
      surfRow.className = "ms-surface-row";
      const lbl = document.createElement("span");
      lbl.className = "ms-surface-label";
      lbl.textContent = "PLACEMENT";
      surfRow.appendChild(lbl);

      const opts = [
        { key: "ground", label: "Ground" },
        { key: "low", label: "Low Table" },
        { key: "table", label: "Table" },
      ];
      for (const opt of opts) {
        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = "btn btn-xs " + (ms.fixtureSurface === opt.key ? "btn-primary" : "btn-ghost");
        btn.textContent = opt.label;
        btn.addEventListener("click", () => {
          if (ms.fixtureSurface === opt.key) return;
          ms.fixtureSurface = opt.key;
          renderPartnerBar();
          playFurnitureInteraction(item, true);
        });
        surfRow.appendChild(btn);
      }
      bar.appendChild(surfRow);
    }

    if (maxSlots < 2) return;

    const head = document.createElement("div");
    head.className = "ms-partner-head";
    head.innerHTML = `<span class="ms-partner-badge">${maxSlots}P CAST</span><span class="ms-partner-title"></span>`;
    head.querySelector(".ms-partner-title").textContent = item.label || item.fixtureName;

    const actions = document.createElement("div");
    actions.className = "ms-partner-actions";
    const btnOfficial = document.createElement("button");
    btnOfficial.type = "button";
    btnOfficial.className = "btn btn-xs btn-ghost";
    btnOfficial.textContent = "Official";
    btnOfficial.title = "Reset companion slots to the official pair/group";
    btnOfficial.addEventListener("click", () => {
      ms.partnerUnits = Array.isArray(item.defaultPartners) ? item.defaultPartners.slice(0, maxSlots - 1) : [];
      renderPartnerBar();
      playFurnitureInteraction(item, true);
    });

    const btnRandom = document.createElement("button");
    btnRandom.type = "button";
    btnRandom.className = "btn btn-xs btn-ghost";
    btnRandom.textContent = "Random";
    btnRandom.title = "Pick random companion character(s)";
    btnRandom.addEventListener("click", () => {
      const pool = ms.chibis.map((c) => c.unitId).filter((u) => u !== ms.unitId);
      const picked = [];
      for (let i = 0; i < maxSlots - 1; i++) {
        const avail = pool.filter((u) => !picked.includes(u));
        const src = avail.length > 0 ? avail : pool;
        if (src.length > 0) picked.push(src[Math.floor(Math.random() * src.length)]);
      }
      ms.partnerUnits = picked;
      renderPartnerBar();
      playFurnitureInteraction(item, true);
    });

    actions.appendChild(btnOfficial);
    actions.appendChild(btnRandom);
    head.appendChild(actions);
    bar.appendChild(head);

    const slotsRow = document.createElement("div");
    slotsRow.className = "ms-partner-slots";

    // Slot 1: current primary chibi
    const primaryCh = ms.chibiByUnit[ms.unitId];
    const slot1 = document.createElement("div");
    slot1.className = "ms-partner-slot is-primary";
    slot1.title = "Slot 1 is your active chibi (change from the character strip above)";
    slot1.innerHTML = `<span class="ms-slot-tag">P1</span>${
      primaryCh ? `<img class="ms-slot-avatar" src="${charThumbUrl(primaryCh.characterId)}" alt="" />` : ""
    }<span class="ms-slot-name"></span>`;
    slot1.querySelector(".ms-slot-name").textContent = primaryCh ? formatChibiOptionLabel(primaryCh) : `Unit ${ms.unitId}`;
    slotsRow.appendChild(slot1);

    // Slots 2..maxSlots: customizable companion selectors
    for (let s = 0; s < maxSlots - 1; s++) {
      const curUid = Number(ms.partnerUnits[s] || 0);
      const curCh = curUid > 0 ? ms.chibiByUnit[curUid] : null;
      const slotEl = document.createElement("div");
      slotEl.className = "ms-partner-slot";

      const tag = document.createElement("span");
      tag.className = "ms-slot-tag";
      tag.textContent = `P${s + 2}`;
      slotEl.appendChild(tag);

      if (curCh) {
        const av = document.createElement("img");
        av.className = "ms-slot-avatar";
        av.src = charThumbUrl(curCh.characterId);
        av.alt = "";
        slotEl.appendChild(av);
      }

      const sel = document.createElement("select");
      sel.className = "select-field ms-slot-select";
      sel.setAttribute("aria-label", `Partner Slot ${s + 2}`);

      const soloOpt = document.createElement("option");
      soloOpt.value = "0";
      soloOpt.textContent = s === 0 ? "None (Solo 1P)" : "Empty";
      if (curUid === 0) soloOpt.selected = true;
      sel.appendChild(soloOpt);

      for (const ch of ms.chibis) {
        const opt = document.createElement("option");
        opt.value = String(ch.unitId);
        opt.textContent = formatChibiOptionLabel(ch);
        if (ch.unitId === curUid) opt.selected = true;
        sel.appendChild(opt);
      }

      const slotIdx = s;
      sel.addEventListener("change", () => {
        ms.partnerUnits[slotIdx] = Number(sel.value) || 0;
        renderPartnerBar();
        playFurnitureInteraction(item, true);
      });

      slotEl.appendChild(sel);
      slotsRow.appendChild(slotEl);
    }

    bar.appendChild(slotsRow);
  }

  async function selectChibi(unitId) {
    ms.unitId = Number(unitId) || 1;
    ms.activeActionId = "";
    ms.activeFixtureLabel = "";
    ms.activeFixtureItem = null;
    ms.partnerUnits = [];
    renderPartnerBar();
    updateChibiHeader();
    updateActiveStatusPill("Loading chibi...", false);

    const gen = ++ms.loadingGen;
    ++ms.actionGen;
    const statusEl = $("msViewportStatus");
    if (statusEl) statusEl.textContent = "Loading MySEKAI chibi & motions...";

    // Fetch interaction list immediately so furniture icons start showing right away
    refreshInteractionsList(gen).catch(() => {});

    let res;
    try {
      res = await apiCall("mysekai_load_chibi", {
        unitId: ms.unitId,
        backdrop: ms.backdrop,
        cameraPreset: ms.cameraPreset,
        autoRotate: ms.autoRotate,
      });
    } catch (err) {
      if (gen !== ms.loadingGen) return;
      const msg = err && err.message ? err.message : String(err);
      setProgress(0, `MySEKAI error: ${msg}`);
      updateActiveStatusPill("Idle", false);
      if (statusEl) statusEl.textContent = msg;
      return;
    }
    if (gen !== ms.loadingGen) return;

    if (!res || !res.ok) {
      const err = (res && res.error) || "Failed to load MySEKAI chibi";
      setProgress(0, `MySEKAI error: ${err}`);
      updateActiveStatusPill("Idle", false);
      if (statusEl) statusEl.textContent = err;
      return;
    }

    // Re-fetch interactions once character_motion bundle has finished downloading so all common emotes populate!
    await refreshInteractionsList(gen);
    if (gen !== ms.loadingGen) return;
    const ch = ms.chibiByUnit[ms.unitId];
    ms.activeActionId = ch ? `basic_idle_${ch.idleMotion}` : "";
    updateActiveStatusPill("Idle", false);
    highlightActiveCard();
    if (statusEl) statusEl.textContent = "3D Chibi active in viewport.";
    await syncViewportVisibility(false);
  }

  async function playChibiMotion(item) {
    const myActGen = ++ms.actionGen;
    const myLoadGen = ms.loadingGen;
    ms.activeActionId = item.id;
    ms.activeFixtureLabel = "";
    ms.activeFixtureItem = null;
    ms.partnerUnits = [];
    renderPartnerBar();
    highlightActiveCard();
    updateActiveStatusPill(item.label, false);
    applyAutoGroundForItem(null);

    try {
      const res = await apiCall("mysekai_play_motion", {
        clipBase: item.clipBase,
        eyePreset: item.eyePreset || "normal",
        mouthPreset: item.mouthPreset || "normal01",
        loop: item.loop !== false,
      });
      if (myActGen !== ms.actionGen || myLoadGen !== ms.loadingGen) return;
      if (res && !res.ok) {
        setProgress(0, `Motion error: ${res.error}`);
      }
    } catch (err) {
      if (myActGen !== ms.actionGen || myLoadGen !== ms.loadingGen) return;
      setProgress(0, `Motion error: ${err && err.message ? err.message : String(err)}`);
    }
  }

  async function playFurnitureInteraction(item, keepPartners = false) {
    const myActGen = ++ms.actionGen;
    const myLoadGen = ms.loadingGen;
    const prevAsset = ms.activeFixtureItem ? ms.activeFixtureItem.fixtureAsset : "";
    ms.activeActionId = item.id;
    ms.activeFixtureLabel = item.label || item.fixtureName;
    ms.activeFixtureItem = item;
    if (!keepPartners || prevAsset !== item.fixtureAsset) {
      ms.fixtureSurface = "ground";
    }
    const maxSlots = Number(item.maxSlots || 1);
    if (maxSlots >= 2) {
      if (!keepPartners || ms.partnerUnits.length !== maxSlots - 1) {
        ms.partnerUnits = Array.isArray(item.defaultPartners)
          ? item.defaultPartners.slice(0, maxSlots - 1)
          : [];
      }
    } else {
      ms.partnerUnits = [];
    }
    renderPartnerBar();
    highlightActiveCard();
    applyAutoGroundForItem(item);

    const companionUnitIds = maxSlots >= 2
      ? ms.partnerUnits.map((u) => Number(u) || 0).filter((u) => u > 0)
      : [];
    const castLabel = companionUnitIds.length > 0 ? ` (${1 + companionUnitIds.length}P)` : "";
    updateActiveStatusPill(`Spawning: ${ms.activeFixtureLabel}${castLabel}...`, true);

    try {
      const res = await apiCall("mysekai_play_fixture", {
        fixtureName: item.fixtureName,
        fixtureBundle: item.fixtureBundle,
        timelineBundle: item.timelineBundle,
        timelineName: item.timelineName || "",
        companionUnitIds,
        surface: item.hasSurfaceVariants ? ms.fixtureSurface : "ground",
        loop: false,
      });
      if (myActGen !== ms.actionGen || myLoadGen !== ms.loadingGen) return;
      if (!res || !res.ok) {
        setProgress(0, `Furniture error: ${(res && res.error) || "failed to spawn fixture"}`);
        updateActiveStatusPill("Idle", false);
        return;
      }
      updateActiveStatusPill(`Furniture: ${ms.activeFixtureLabel}${castLabel}`, true);
    } catch (err) {
      if (myActGen !== ms.actionGen || myLoadGen !== ms.loadingGen) return;
      setProgress(0, `Furniture error: ${err && err.message ? err.message : String(err)}`);
      updateActiveStatusPill("Idle", false);
    }
  }

  async function clearActiveFurniture() {
    ++ms.actionGen;
    const ch = ms.chibiByUnit[ms.unitId];
    if (!ch) return;
    await playChibiMotion({
      id: `basic_idle_${ch.idleMotion}`,
      clipBase: ch.idleMotion,
      label: "Idle",
      eyePreset: "normal",
      mouthPreset: "normal01",
      loop: true,
    });
  }

  async function enterMysekaiMode() {
    if (!ms.initialized) {
      try {
        const res = await apiCall("get_mysekai_catalog");
        if (res && res.ok && Array.isArray(res.chibis) && res.chibis.length > 0) {
          ms.chibis = res.chibis;
          ms.chibiByUnit = {};
          for (const ch of ms.chibis) ms.chibiByUnit[ch.unitId] = ch;
          ms.initialized = true;
          renderChibiStrip();
        } else {
          setProgress(0, `Could not load MySEKAI catalog: ${(res && res.error) || "unknown error"}`);
          return;
        }
      } catch (err) {
        setProgress(0, `Could not load MySEKAI catalog: ${err && err.message ? err.message : String(err)}`);
        return;
      }
    }
    await selectChibi(ms.unitId || 1);
  }

  function leaveMysekaiMode() {
    syncViewportVisibility(true);
  }

  function wireMysekai() {
    const pickBtn = $("btnPickMysekai");
    if (pickBtn) {
      pickBtn.addEventListener("click", () => S.setAppMode?.("mysekai", true));
    }

    // Sub-tabs (Furniture / Idle & Move / Emotes & Solo)
    for (const btn of document.querySelectorAll("#msTabGroup .seg")) {
      btn.addEventListener("click", () => {
        ms.tab = btn.dataset.msTab || "furniture";
        for (const b of document.querySelectorAll("#msTabGroup .seg")) {
          b.classList.toggle("active", b === btn);
        }
        renderPartnerBar();
        renderInteractionsPane();
      });
    }

    // Option A Show All Furniture toggle
    const showAllCb = $("msShowAllFurniture");
    if (showAllCb) {
      showAllCb.addEventListener("change", () => {
        ms.showAllFurniture = Boolean(showAllCb.checked);
        refreshInteractionsList();
      });
    }

    // Search filter
    const searchInp = $("msSearchInput");
    if (searchInp) {
      searchInp.addEventListener("input", () => {
        ms.query = searchInp.value || "";
        renderInteractionsPane();
      });
    }

    // Clear active furniture button
    const clearBtn = $("btnMsClearFixture");
    if (clearBtn) {
      clearBtn.addEventListener("click", clearActiveFurniture);
    }

    // Snap PNG (with Transparent BG option), Pop Out / Dock Left, and Open Folder
    $("btnMsSnapshot")?.addEventListener("click", async () => {
      const transparent = Boolean($("msSnapTransparent")?.checked);
      try {
        const res = await apiCall("mysekai_snapshot", transparent);
        if (res && res.ok) {
          setProgress(100, `Saved PNG -> output/${res.filename}`);
          S.refreshRenders?.(true);
        } else {
          setProgress(0, `Snapshot failed: ${(res && res.error) || "unknown"}`);
        }
      } catch (err) {
        setProgress(0, `Snapshot error: ${err && err.message ? err.message : String(err)}`);
      }
    });

    $("btnMsDockToggle")?.addEventListener("click", async () => {
      ms.docked = !ms.docked;
      $("btnMsDockToggle").textContent = ms.docked ? "Pop Out" : "Dock Left";
      const statusEl = $("msViewportStatus");
      if (statusEl) {
        statusEl.textContent = ms.docked
          ? "MySEKAI 3D Viewport active — drag to orbit, right-drag to pan, scroll to zoom."
          : "3D Viewport popped out in a separate resizable window — click 'Dock Left' to snap it back.";
      }
      await syncViewportVisibility(false);
    });

    $("btnMsOpenOut")?.addEventListener("click", async () => {
      await apiCall("open_output_folder");
    });

    // Camera presets
    for (const btn of document.querySelectorAll("#msCameraPresetGroup .seg")) {
      btn.addEventListener("click", () => {
        ms.cameraPreset = btn.dataset.msCam || "front";
        for (const b of document.querySelectorAll("#msCameraPresetGroup .seg")) {
          b.classList.toggle("active", b === btn);
        }
        apiCall("mysekai_camera", { preset: ms.cameraPreset }).catch(() => {});
      });
    }

    // Spin toggle
    const spinBtn = $("btnMsSpin");
    if (spinBtn) {
      spinBtn.addEventListener("click", () => {
        ms.autoRotate = !ms.autoRotate;
        spinBtn.classList.toggle("active", ms.autoRotate);
        apiCall("mysekai_camera", { autoRotate: ms.autoRotate }).catch(() => {});
      });
    }

    // Replay current furniture interaction or animation
    const replayBtn = $("btnMsReplay");
    if (replayBtn) {
      replayBtn.addEventListener("click", () => {
        apiCall("mysekai_replay").catch(() => {});
      });
    }

    // Auto ground toggle (House Floor for indoor-only furniture, Grass for outdoor & idle)
    const autoGroundBtn = $("btnMsAutoGround");
    if (autoGroundBtn) {
      autoGroundBtn.addEventListener("click", () => {
        ms.autoGround = !ms.autoGround;
        if (ms.autoGround) {
          ms.backdrop = ms.activeFixtureItem && ms.activeFixtureItem.siteType === "room" ? "room" : "grass";
          apiCall("mysekai_backdrop", ms.backdrop).catch(() => {});
        }
        syncBackdropUi();
      });
    }

    // Backdrop swatches (manual choice turns Auto ground off)
    for (const sw of document.querySelectorAll("#msBackdropSwatches .cv-swatch")) {
      sw.addEventListener("click", () => {
        ms.autoGround = false;
        ms.backdrop = sw.dataset.msBackdrop || "light";
        syncBackdropUi();
        apiCall("mysekai_backdrop", ms.backdrop).catch(() => {});
      });
    }

    // Keep docked Unity HWND aligned on window resize, scroll, or modal open/close
    const host = $("msViewportHost");
    if (host && typeof ResizeObserver !== "undefined") {
      ms.resizeObs = new ResizeObserver(() => {
        if (state.appMode === "mysekai") scheduleViewportSync();
      });
      ms.resizeObs.observe(host);
    }
    window.addEventListener("resize", () => {
      if (state.appMode === "mysekai") scheduleViewportSync();
    });
    document.addEventListener("visibilitychange", () => {
      if (state.appMode === "mysekai") scheduleViewportSync();
    });

    // Observe blocking modals so docked HWND hides cleanly whenever Settings / Update / etc. opens
    const modalIds = ["modePickerModal", "settingsModal", "updateModal", "downloadModal", "presetModal", "costumeModal", "bulkDownloadModal"];
    const mutObs = new MutationObserver(() => {
      if (state.appMode === "mysekai") scheduleViewportSync();
    });
    for (const id of modalIds) {
      const el = $(id);
      if (el) mutObs.observe(el, { attributes: true, attributeFilter: ["class"] });
    }
  }

  S.wireMysekai = wireMysekai;
  S.enterMysekaiMode = enterMysekaiMode;
  S.leaveMysekaiMode = leaveMysekaiMode;
  S.reloadMysekaiChibi = () => selectChibi(ms.unitId || 1);
  S.onCacheClearedMysekai = async () => {
    ms.interactions = null;
    ms.activeActionId = "";
    ms.activeFixtureLabel = "";
    ms.activeFixtureItem = null;
    ms.partnerUnits = [];
    renderPartnerBar();
    updateActiveStatusPill("Idle", false);
    if ($("msViewportStatus")) {
      $("msViewportStatus").textContent = "3D Viewport stopped (cache cleared) — select a chibi or click Reload Chibi 3D.";
    }
    if (state.appMode === "mysekai") await enterMysekaiMode();
  };
  S.resetMysekaiState = () => {
    ms.initialized = false;
    ms.interactions = null;
  };
})();
