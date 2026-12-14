/* SekaiRender 3-Tab Story Hub Studio (Main & Event, Card Side Stories, Area Conversations) */

(() => {
  const S = window.Studio;
  const {
    state,
    $,
    apiCall,
    fmtBytes,
    setProgress,
    setBusy,
    charThumbUrl,
    eventBannerThumbUrl,
    cardArtThumbUrl,
    areaBgThumbUrl,
  } = S;

  const UNIT_COLORS = {
    light_sound: "#4455dd",
    idol: "#88dd44",
    street: "#ee1166",
    theme_park: "#ff9900",
    school_refusal: "#884499",
    piapro: "#33ccbb",
  };

  let searchTimer = 0;
  let detailSearchTimer = 0;

  // Batched lazy WebP fetcher for wide event banners, card artwork, and clean area backgrounds
  const pendingThumbs = {
    event_banner: new Set(),
    card_art: new Set(),
    area_bg: new Set(),
  };
  const thumbTimers = {
    event_banner: 0,
    card_art: 0,
    area_bg: 0,
  };

  function scheduleStoryThumbFetch(kind, assetName, imgEl) {
    if (!assetName || !pendingThumbs[kind]) return;
    if (imgEl.dataset.retried === "1") {
      imgEl.style.opacity = "0";
      return;
    }
    imgEl.dataset.retried = "1";
    pendingThumbs[kind].add(assetName);
    if (thumbTimers[kind]) return;
    thumbTimers[kind] = setTimeout(async () => {
      thumbTimers[kind] = 0;
      const allPending = [...pendingThumbs[kind]];
      pendingThumbs[kind].clear();
      if (allPending.length === 0) return;
      const attr =
        kind === "event_banner"
          ? "data-banner-asset"
          : kind === "card_art"
            ? "data-card-asset"
            : "data-area-bg";
      const urlFn =
        kind === "event_banner"
          ? eventBannerThumbUrl
          : kind === "card_art"
            ? cardArtThumbUrl
            : areaBgThumbUrl;
      // Stream in progressive chunks of 24 (in-process keep-alive downloader fetches 24 tiny bundles in ~0.4s)
      const chunkSize = 24;
      for (let i = 0; i < allPending.length; i += chunkSize) {
        const batch = allPending.slice(i, i + chunkSize);
        try {
          const res = await apiCall("ensure_story_thumbs", kind, batch);
          if (res && res.ok && res.written > 0) {
            const ts = Date.now();
            document.querySelectorAll(`img[${attr}]`).forEach((el) => {
              const a = el.getAttribute(attr);
              if (batch.includes(a)) {
                el.style.opacity = "1";
                el.src = `${urlFn(a)}?t=${ts}`;
              }
            });
          }
        } catch {
          // ignore offline miss
        }
      }
    }, 40);
  }

  function applyStoryStepVisibility() {
    const step = state.story.step || "hub";
    $("storyHubView")?.classList.toggle("hidden", step !== "hub");
    $("storyBrowserView")?.classList.toggle("hidden", step !== "browser");
    $("storyDetailView")?.classList.toggle("hidden", step !== "detail");

    const resumeBtn = $("btnStoryResumeEpisode");
    if (resumeBtn) {
      const hasEp = Boolean(state.story.currentEpisode && state.story.currentGroup);
      resumeBtn.classList.toggle("hidden", !hasEp);
      if (hasEp) {
        resumeBtn.textContent = `Resume ${state.story.currentGroup.title || "Story"} →`;
      }
    }
    setBusy(state.busy);
  }

  function showStoryHub() {
    state.story.step = "hub";
    applyStoryStepVisibility();
  }

  async function ensureHubMetaLoaded() {
    if (state.story.meta) return state.story.meta;
    const setHubError = (errMsg) => {
      if ($("storyHubTotalBadge")) $("storyHubTotalBadge").textContent = "Offline / Error";
      if ($("storyHubMainCount")) $("storyHubMainCount").textContent = "—";
      if ($("storyHubCardCount")) $("storyHubCardCount").textContent = "—";
      if ($("storyHubAreaCount")) $("storyHubAreaCount").textContent = "—";
      setProgress(0, errMsg);
    };
    try {
      const res = await apiCall("get_story_hub_meta");
      if (!res || !res.ok) {
        setHubError(`Story catalog error: ${(res && res.error) || "unknown error"}`);
        return null;
      }
      state.story.meta = res;

      const c = res.counts || {};
      const totalStories = (c.mainEventTotal || 0) + (c.card || 0) + (c.area || 0);
      if ($("storyHubTotalBadge")) $("storyHubTotalBadge").textContent = `${totalStories.toLocaleString()} entries`;
      if ($("storyHubMainCount")) $("storyHubMainCount").textContent = `${c.unit || 6} Main · ${c.event || 0} Events`;
      if ($("storyHubCardCount")) $("storyHubCardCount").textContent = `${(c.card || 0).toLocaleString()} Cards`;
      if ($("storyHubAreaCount")) $("storyHubAreaCount").textContent = `${(c.area || 0).toLocaleString()} Talks`;

      buildCharacterFilterStrips();
      return res;
    } catch (err) {
      setHubError(`Story catalog error: ${err && err.message ? err.message : String(err)}`);
      return null;
    }
  }

  function buildCharStrip(containerId, onSelect) {
    const el = $(containerId);
    if (!el || el.childElementCount > 1) return;
    el.innerHTML = "";
    const chars = state.characters || [];

    const allBtn = document.createElement("button");
    allBtn.type = "button";
    allBtn.className = "story-char-btn is-all active";
    allBtn.dataset.charId = "0";
    allBtn.textContent = "All";
    allBtn.addEventListener("click", () => onSelect(0));
    el.appendChild(allBtn);

    for (const ch of chars) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "story-char-btn";
      btn.dataset.charId = String(ch.id);
      btn.title = ch.name || `Char ${ch.id}`;
      const img = document.createElement("img");
      img.src = charThumbUrl(ch.id);
      img.loading = "lazy";
      img.alt = ch.name || "";
      btn.appendChild(img);
      btn.addEventListener("click", () => onSelect(ch.id));
      el.appendChild(btn);
    }
  }

  function buildCharacterFilterStrips() {
    buildCharStrip("storyCardCharStrip", selectBrowserCharFilter);
    buildCharStrip("storyAreaCharStrip", selectBrowserCharFilter);
    buildCharStrip("storyDetailCharStrip", selectDetailCharFilter);
  }

  function syncStripActive(containerIds, cid) {
    const activeCid = String(cid || 0);
    for (const containerId of containerIds) {
      const el = $(containerId);
      if (!el) continue;
      el.querySelectorAll(".story-char-btn").forEach((btn) => {
        btn.classList.toggle("active", btn.dataset.charId === activeCid);
      });
    }
  }

  function selectBrowserCharFilter(cid) {
    state.story.charFilter = Number(cid) || 0;
    state.story.offset = 0;
    syncStripActive(["storyCardCharStrip", "storyAreaCharStrip"], state.story.charFilter);
    loadActiveBrowserTab(false);
  }

  function selectDetailCharFilter(cid) {
    state.story.detailCharFilter = Number(cid) || 0;
    syncStripActive(["storyDetailCharStrip"], state.story.detailCharFilter);
    if (state.story.detailArea) {
      reloadAreaLocationDetail();
    }
  }

  async function enterStoryMode() {
    applyStoryStepVisibility();
    await ensureHubMetaLoaded();
    if (state.story.step === "browser") {
      await loadActiveBrowserTab(false);
    }
  }

  async function openStoryBrowser(tab) {
    state.story.tab = tab || state.story.tab || "main_event";
    state.story.step = "browser";
    state.story.offset = 0;

    document.querySelectorAll("#storyTabSwitch .filter-pill").forEach((b) => {
      b.classList.toggle("active", b.dataset.storyTab === state.story.tab);
    });
    $("storyMainEventFilters")?.classList.toggle("hidden", state.story.tab !== "main_event");
    $("storyCardFilters")?.classList.toggle("hidden", state.story.tab !== "card");
    $("storyAreaFilters")?.classList.toggle("hidden", state.story.tab !== "area");

    const searchEl = $("storyBrowserSearch");
    if (searchEl) {
      searchEl.value = state.story.query || "";
      searchEl.placeholder =
        state.story.tab === "main_event"
          ? "Search main story, event name, or episode..."
          : state.story.tab === "card"
            ? "Search card title, character, or ID..."
            : "Search location name or character...";
    }

    applyStoryStepVisibility();
    await ensureHubMetaLoaded();
    syncStripActive(["storyCardCharStrip", "storyAreaCharStrip"], state.story.charFilter);
    await loadActiveBrowserTab(false);
  }

  async function loadActiveBrowserTab(append = false) {
    const scrollEl = $("storyBrowserScroll");
    if (!scrollEl) return;
    if (!append) {
      state.story.offset = 0;
      scrollEl.innerHTML = `<div class="cdn-note" style="padding:18px 4px;">Loading JP story archive...</div>`;
    }

    const tab = state.story.tab;
    const filters = {
      query: state.story.query || "",
      unit: state.story.unitFilter || "all",
      characterId: state.story.charFilter || 0,
      rarity: state.story.rarityFilter || "all",
      areaType: state.story.areaTypeFilter || "all",
      limit: tab === "main_event" ? 300 : 90,
      offset: append ? state.story.offset : 0,
    };

    try {
      const res = await apiCall("list_story_hub", tab, filters);
      if (!res || !res.ok) {
        scrollEl.innerHTML = `<div class="cdn-note">Failed to load stories: ${(res && res.error) || "unknown error"}</div>`;
        return;
      }

      if (tab === "main_event") {
        state.story.mainEventData = {
          unitStories: res.unitStories || [],
          eventStories: res.eventStories || [],
          specialStories: res.specialStories || [],
        };
        const total =
          state.story.mainEventData.unitStories.length +
          state.story.mainEventData.eventStories.length +
          state.story.mainEventData.specialStories.length;
        if ($("storyBrowserCount")) $("storyBrowserCount").textContent = `${total} stories`;
        renderMainEventBrowser();
      } else if (tab === "card") {
        const items = res.items || [];
        state.story.cardItems = append ? [...state.story.cardItems, ...items] : items;
        state.story.total = Number(res.total || state.story.cardItems.length);
        state.story.offset = state.story.cardItems.length;
        if ($("storyBrowserCount")) {
          $("storyBrowserCount").textContent = `${state.story.cardItems.length} / ${state.story.total} cards`;
        }
        renderCardBrowser();
      } else if (tab === "area") {
        state.story.areaLocations = res.locations || [];
        const totalTalks = Number(res.totalTalks || 0);
        if ($("storyBrowserCount")) {
          $("storyBrowserCount").textContent = `${state.story.areaLocations.length} locations · ${totalTalks.toLocaleString()} talks`;
        }
        renderAreaLocationsBrowser();
      }
    } catch (err) {
      scrollEl.innerHTML = `<div class="cdn-note">Story catalog error: ${err && err.message ? err.message : String(err)}</div>`;
    }
  }

  function renderMainEventBrowser() {
    const scrollEl = $("storyBrowserScroll");
    if (!scrollEl) return;
    scrollEl.innerHTML = "";
    const { unitStories, eventStories, specialStories } = state.story.mainEventData;

    if (unitStories.length === 0 && eventStories.length === 0 && specialStories.length === 0) {
      scrollEl.innerHTML = `<div class="cdn-note">No matching Main or Event stories found.</div>`;
      return;
    }

    if (unitStories.length > 0) {
      const sec = document.createElement("section");
      sec.className = "story-section";
      sec.innerHTML = `<div class="story-section-head"><span class="eyebrow">UNIT MAIN STORIES</span><span class="mono-count">${unitStories.length}</span></div>`;
      const grid = document.createElement("div");
      grid.className = "story-unit-grid";
      for (const grp of unitStories) {
        const card = document.createElement("button");
        card.type = "button";
        card.className = "story-unit-card";
        card.style.setProperty("--unit-color", UNIT_COLORS[grp.unit] || "#00aba1");
        card.innerHTML = `
          <div class="story-unit-logo-wrap">
            <img src="${grp.logoPath || ""}" alt="" />
          </div>
          <div class="story-unit-meta">
            <span class="story-unit-name"></span>
            <span class="mono-muted">${(grp.episodes || []).length} eps</span>
          </div>
        `;
        card.querySelector(".story-unit-name").textContent = grp.title;
        card.addEventListener("click", () => openStoryDetail(grp));
        grid.appendChild(card);
      }
      sec.appendChild(grid);
      scrollEl.appendChild(sec);
    }

    if (eventStories.length > 0) {
      const sec = document.createElement("section");
      sec.className = "story-section";
      sec.innerHTML = `<div class="story-section-head"><span class="eyebrow">EVENT STORIES</span><span class="mono-count">${eventStories.length}</span></div>`;
      const grid = document.createElement("div");
      grid.className = "story-event-grid";
      const frag = document.createDocumentFragment();
      for (const grp of eventStories) {
        const card = document.createElement("button");
        card.type = "button";
        card.className = "story-banner-card";
        card.innerHTML = `
          <div class="story-banner-art-wrap">
            <img loading="lazy" alt="" />
            <div class="mv-card-badges">
              <span class="mv-card-pill">EV #${grp.eventId}</span>
              <span class="mv-card-pill">${(grp.episodes || []).length} eps</span>
            </div>
          </div>
          <div class="mv-card-body">
            <div class="mv-card-title"></div>
            <div class="mv-card-sub"></div>
          </div>
        `;
        const img = card.querySelector("img");
        if (grp.bannerAsset) {
          img.setAttribute("data-banner-asset", grp.bannerAsset);
          img.src = eventBannerThumbUrl(grp.bannerAsset);
          img.addEventListener("error", () => scheduleStoryThumbFetch("event_banner", grp.bannerAsset, img));
        } else {
          img.style.opacity = "0";
        }
        card.querySelector(".mv-card-title").textContent = grp.title;
        card.querySelector(".mv-card-sub").textContent = grp.unitLabel || grp.subtitle || "";
        card.addEventListener("click", () => openStoryDetail(grp));
        frag.appendChild(card);
      }
      grid.appendChild(frag);
      sec.appendChild(grid);
      scrollEl.appendChild(sec);
    }

    if (specialStories.length > 0) {
      const sec = document.createElement("section");
      sec.className = "story-section";
      sec.innerHTML = `<div class="story-section-head"><span class="eyebrow">SPECIAL STORIES</span><span class="mono-count">${specialStories.length}</span></div>`;
      const grid = document.createElement("div");
      grid.className = "story-unit-grid";
      for (const grp of specialStories) {
        const card = document.createElement("button");
        card.type = "button";
        card.className = "story-ep-item";
        card.innerHTML = `<span class="story-item-title"></span><span class="story-item-sub"></span>`;
        card.querySelector(".story-item-title").textContent = grp.title;
        card.querySelector(".story-item-sub").textContent = grp.subtitle || "";
        card.addEventListener("click", () => openStoryDetail(grp));
        grid.appendChild(card);
      }
      sec.appendChild(grid);
      scrollEl.appendChild(sec);
    }
  }

  function renderRarityIconsHtml(rarity) {
    if (rarity === "rarity_birthday") {
      return `<span class="story-rarity-icons is-birthday" title="Birthday"><img class="story-rarity-icon is-birthday" src="assets/rarity/birthday.webp" alt="Birthday" /></span>`;
    }
    const countMap = { rarity_4: 4, rarity_3: 3, rarity_2: 2, rarity_1: 1 };
    const n = countMap[rarity] || 0;
    if (n <= 0) return "";
    const stars = Array.from(
      { length: n },
      () => `<img class="story-rarity-icon" src="assets/rarity/star_normal.webp" alt="" />`
    ).join("");
    return `<span class="story-rarity-icons" title="${n}★">${stars}</span>`;
  }

  function renderCardBrowser() {
    const scrollEl = $("storyBrowserScroll");
    if (!scrollEl) return;
    scrollEl.innerHTML = "";
    const items = state.story.cardItems || [];
    if (items.length === 0) {
      scrollEl.innerHTML = `<div class="cdn-note">No matching card side stories found.</div>`;
      return;
    }

    const grid = document.createElement("div");
    grid.className = "story-card-grid";
    const frag = document.createDocumentFragment();
    for (const grp of items) {
      const card = document.createElement("button");
      card.type = "button";
      card.className = "story-banner-card";
      const rarityIconsHtml = renderRarityIconsHtml(grp.rarity);
      card.innerHTML = `
        <div class="story-card-art-wrap">
          <img class="story-card-art-img" loading="lazy" alt="" />
          <div class="mv-card-badges">
            ${rarityIconsHtml}
          </div>
        </div>
        <div class="mv-card-body">
          <div class="mv-card-title"></div>
          <div class="mv-card-meta">
            <span></span>
            <span>${(grp.episodes || []).length} parts</span>
          </div>
        </div>
      `;
      const img = card.querySelector(".story-card-art-img");
      if (grp.cardArtAsset) {
        img.setAttribute("data-card-asset", grp.cardArtAsset);
        img.src = cardArtThumbUrl(grp.cardArtAsset);
        img.addEventListener("error", () => scheduleStoryThumbFetch("card_art", grp.cardArtAsset, img));
      } else {
        img.style.opacity = "0";
      }
      card.querySelector(".mv-card-title").textContent = grp.prefix || grp.title;
      card.querySelector(".mv-card-meta span:first-child").textContent = grp.characterName || "";
      card.addEventListener("click", () => openStoryDetail(grp));
      frag.appendChild(card);
    }
    grid.appendChild(frag);
    scrollEl.appendChild(grid);

    if (items.length < state.story.total) {
      const row = document.createElement("div");
      row.className = "story-load-more-row";
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "btn btn-sm btn-ghost";
      btn.textContent = `Load More Cards (${items.length} / ${state.story.total})`;
      btn.addEventListener("click", () => loadActiveBrowserTab(true));
      row.appendChild(btn);
      scrollEl.appendChild(row);
    }
  }

  function renderAreaLocationsBrowser() {
    const scrollEl = $("storyBrowserScroll");
    if (!scrollEl) return;
    scrollEl.innerHTML = "";
    const locs = state.story.areaLocations || [];
    if (locs.length === 0) {
      scrollEl.innerHTML = `<div class="cdn-note">No matching locations found.</div>`;
      return;
    }

    const grid = document.createElement("div");
    grid.className = "story-area-grid";
    const frag = document.createDocumentFragment();
    for (const loc of locs) {
      const card = document.createElement("button");
      card.type = "button";
      card.className = "story-area-card";
      const cids = (loc.sampleCharacterIds || []).slice(0, 6);
      const avatarsHtml = cids.map((cid) => `<img src="${charThumbUrl(cid)}" loading="lazy" alt="" />`).join("");
      const bgName = loc.fallbackBackground || "bg_a002301";
      const cnt = Number(loc.matchCount || loc.count || 0);

      card.innerHTML = `
        <div class="story-area-thumb-wrap">
          <img loading="lazy" alt="" />
          <div class="story-area-thumb-grad">
            <div class="story-area-top-row">
              <span class="mv-card-pill">${loc.areaType === "spirit_world" ? "SEKAI" : "REAL"}</span>
              <span class="mv-card-pill is-local">${cnt} talk${cnt === 1 ? "" : "s"}</span>
            </div>
            <div class="story-area-loc"></div>
          </div>
        </div>
        <div class="story-area-body">
          <div class="story-area-avatars">${avatarsHtml}</div>
          <div class="story-area-copy">
            <div class="story-area-cast"></div>
            <div class="story-area-id"></div>
          </div>
        </div>
      `;
      const img = card.querySelector(".story-area-thumb-wrap > img");
      img.setAttribute("data-area-bg", bgName);
      img.src = areaBgThumbUrl(bgName);
      img.addEventListener("error", () => scheduleStoryThumbFetch("area_bg", bgName, img));
      card.querySelector(".story-area-loc").textContent = loc.name || `Area #${loc.id}`;
      card.querySelector(".story-area-cast").textContent = loc.shortName || loc.name || "";
      card.querySelector(".story-area-id").textContent = loc.subName || (loc.areaType === "spirit_world" ? "SEKAI Location" : "Real World");
      card.addEventListener("click", () => openAreaLocationDetail(loc));
      frag.appendChild(card);
    }
    grid.appendChild(frag);
    scrollEl.appendChild(grid);
  }

  async function openAreaLocationDetail(loc) {
    state.story.detailArea = loc;
    state.story.detailCharFilter = state.story.charFilter || 0;
    state.story.detailQuery = state.story.query || "";
    const detailSearchEl = $("storyDetailSearch");
    if (detailSearchEl) detailSearchEl.value = state.story.detailQuery;
    syncStripActive(["storyDetailCharStrip"], state.story.detailCharFilter);
    await reloadAreaLocationDetail();
  }

  async function reloadAreaLocationDetail() {
    const loc = state.story.detailArea;
    if (!loc) return;
    try {
      const res = await apiCall(
        "list_area_location_convos",
        loc.id,
        state.story.detailCharFilter || 0,
        state.story.detailQuery || "",
        400,
        0
      );
      const eps = (res && res.ok && res.items) ? res.items : [];
      const grp = {
        id: `area:${loc.id}`,
        category: "area",
        title: loc.name || `Area #${loc.id}`,
        subtitle: `${loc.areaType === "spirit_world" ? "SEKAI" : "Real World"} · ${res && typeof res.total === "number" ? res.total : eps.length} conversations`,
        fallbackBackground: loc.fallbackBackground || "bg_a002301",
        outline: "",
        episodes: eps,
      };
      openStoryDetail(grp);
    } catch (err) {
      setProgress(0, `Area conversations error: ${err && err.message ? err.message : String(err)}`);
    }
  }

  function openStoryDetail(grp, selectUid = "") {
    if (grp.category !== "area") {
      state.story.detailArea = null;
    }
    state.story.currentGroup = grp;
    state.story.step = "detail";

    const backBtn = $("btnStoryBackBrowser");
    if (backBtn) {
      backBtn.textContent =
        state.story.tab === "card"
          ? "← Back to Cards"
          : state.story.tab === "area"
            ? "← Back to Locations"
            : "← Back to Main & Events";
    }

    $("storyAreaDetailFilters")?.classList.toggle("hidden", grp.category !== "area");

    const eye = $("storyDetailEyebrow");
    const titleEl = $("storyDetailTitle");
    const subEl = $("storyDetailSub");
    const visualWrap = $("storyDetailVisualWrap");
    const visualImg = $("storyDetailVisual");
    const outlineEl = $("storySelectedOutline");
    const epCountEl = $("storyDetailEpCount");

    if (eye) {
      eye.textContent =
        grp.category === "unit"
          ? "UNIT MAIN STORY"
          : grp.category === "event"
            ? `EVENT STORY · ${grp.unitLabel || ""}`
            : grp.category === "card"
              ? `CARD SIDE STORY · ${grp.rarityLabel || ""}`
              : grp.category === "area"
                ? "AREA CONVERSATIONS"
                : "SPECIAL STORY";
    }
    if (titleEl) titleEl.textContent = grp.title || "Story";
    if (subEl) subEl.textContent = grp.subtitle || "";

    if (visualWrap && visualImg) {
      visualWrap.className = "story-detail-visual-wrap";
      visualImg.removeAttribute("data-banner-asset");
      visualImg.removeAttribute("data-card-asset");
      visualImg.removeAttribute("data-area-bg");
      visualImg.style.opacity = "1";
      visualImg.dataset.retried = "0";
      visualImg.onerror = null;

      if (grp.category === "unit" && grp.logoPath) {
        visualWrap.classList.add("is-logo");
        visualImg.src = grp.logoPath;
      } else if (grp.category === "event" && grp.bannerAsset) {
        visualWrap.classList.add("is-banner");
        visualImg.setAttribute("data-banner-asset", grp.bannerAsset);
        visualImg.src = eventBannerThumbUrl(grp.bannerAsset);
        visualImg.onerror = () => scheduleStoryThumbFetch("event_banner", grp.bannerAsset, visualImg);
      } else if (grp.category === "card" && grp.cardArtAsset) {
        visualWrap.classList.add("is-card");
        visualImg.setAttribute("data-card-asset", grp.cardArtAsset);
        visualImg.src = cardArtThumbUrl(grp.cardArtAsset);
        visualImg.onerror = () => scheduleStoryThumbFetch("card_art", grp.cardArtAsset, visualImg);
      } else if (grp.category === "area" && grp.fallbackBackground) {
        visualWrap.classList.add("is-area");
        visualImg.setAttribute("data-area-bg", grp.fallbackBackground);
        visualImg.src = areaBgThumbUrl(grp.fallbackBackground);
        visualImg.onerror = () => scheduleStoryThumbFetch("area_bg", grp.fallbackBackground, visualImg);
      } else {
        visualWrap.classList.add("hidden");
      }
    }

    if (outlineEl) {
      if (grp.outline) {
        outlineEl.textContent = grp.outline;
        outlineEl.classList.remove("hidden");
      } else {
        outlineEl.classList.add("hidden");
      }
    }

    const episodes = grp.episodes || [];
    if (epCountEl) {
      epCountEl.textContent =
        grp.category === "card"
          ? `${episodes.length} side story part${episodes.length === 1 ? "" : "s"}`
          : grp.category === "area"
            ? `${episodes.length} conversation${episodes.length === 1 ? "" : "s"}`
            : `${episodes.length} episode${episodes.length === 1 ? "" : "s"}`;
    }

    applyStoryStepVisibility();
    renderEpisodeList(grp, selectUid);
  }

  function renderEpisodeList(grp, selectUid = "") {
    const epEl = $("storyEpisodeList");
    if (!epEl) return;
    const episodes = grp.episodes || [];
    epEl.className = "story-ep-grid" + (grp.category === "card" ? " is-card-parts" : "");
    epEl.innerHTML = "";

    if (episodes.length === 0) {
      epEl.innerHTML = `<div class="cdn-note">No matching conversations in this location.</div>`;
      state.story.currentEpisode = null;
      setBusy(state.busy);
      return;
    }

    const targetUid =
      selectUid ||
      (state.story.currentEpisode && episodes.some((e) => e.uid === state.story.currentEpisode.uid)
        ? state.story.currentEpisode.uid
        : episodes[0]?.uid || "");

    const frag = document.createDocumentFragment();
    for (const ep of episodes) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "story-ep-item" + (ep.uid === targetUid ? " active" : "");
      btn.dataset.uid = ep.uid;

      const badgeText =
        grp.category === "card"
          ? ep.partLabel || `Part ${ep.episodeNo}`
          : grp.category === "area"
            ? ep.hasVoice ? "VOICED" : "AREA TALK"
            : ep.episodeNo
              ? `EPISODE ${String(ep.episodeNo).padStart(2, "0")}`
              : "EPISODE";

      const subGrpHtml = ep.subGroup ? `<span class="story-ep-subgrp">${ep.subGroup}</span>` : "";

      let avatarsHtml = "";
      if (grp.category === "area" && Array.isArray(ep.characterIds) && ep.characterIds.length > 0) {
        const extraCount = Math.max(0, ep.characterIds.length - 6);
        avatarsHtml =
          `<div class="story-area-avatars" style="margin-bottom:4px;">` +
          ep.characterIds
            .slice(0, 6)
            .map((cid) => `<img src="${charThumbUrl(cid)}" loading="lazy" alt="" />`)
            .join("") +
          (extraCount > 0 ? `<span class="story-area-more-badge">+${extraCount}</span>` : "") +
          `</div>`;
      }

      btn.innerHTML = `
        <div class="story-ep-top">
          <span class="story-ep-badge">${badgeText}</span>
          ${subGrpHtml}
        </div>
        ${avatarsHtml}
        <span class="story-item-title"></span>
        <span class="story-item-sub"></span>
      `;
      btn.querySelector(".story-item-title").textContent = ep.title || ep.scenarioId;
      btn.querySelector(".story-item-sub").textContent = `${ep.scenarioId}${ep.voiceBundle ? " · Voiced" : ""}`;
      btn.addEventListener("click", () => selectEpisode(ep));
      frag.appendChild(btn);
    }
    epEl.appendChild(frag);

    const toSelect = episodes.find((e) => e.uid === targetUid) || episodes[0];
    if (toSelect) selectEpisode(toSelect);
  }

  async function selectEpisode(ep) {
    state.story.currentEpisode = ep;
    state.story.lastPlan = null;
    document.querySelectorAll("#storyEpisodeList .story-ep-item").forEach((el) => {
      el.classList.toggle("active", el.dataset.uid === ep.uid);
    });
    setBusy(state.busy);

    const badge = $("storyAssetBadge");
    const msg = $("storyAssetMsg");
    const chips = $("storyMetaChips");
    if (badge) {
      badge.className = "status-pill pill-warn";
      badge.textContent = "Checking";
    }
    if (msg) msg.textContent = `Inspecting ${ep.scenarioId} dependencies...`;
    if (chips) chips.innerHTML = "";

    try {
      const res = await apiCall("check_story_episode", ep.uid);
      if (state.story.currentEpisode?.uid !== ep.uid) return;
      if (!res || !res.ok) {
        if (badge) {
          badge.className = "status-pill pill-danger";
          badge.textContent = "Error";
        }
        if (msg) msg.textContent = (res && res.error) || "Could not inspect episode.";
        return;
      }
      state.story.lastPlan = res;
      if (typeof res.downloadedBytes === "number") {
        $("cacheDiskBadge").textContent = `${fmtBytes(res.downloadedBytes)} cached`;
      }
      if (res.readyToPlay) {
        if (badge) {
          badge.className = "status-pill pill-ok";
          badge.textContent = "Ready";
        }
        if (msg) msg.textContent = `Cached locally (${fmtBytes(res.totalBytes)}). Instant launch!`;
      } else {
        if (badge) {
          badge.className = "status-pill pill-warn";
          badge.textContent = `CDN ${fmtBytes(res.missingBytes)}`;
        }
        if (msg) {
          msg.textContent = `${res.missingCount} bundles (${fmtBytes(res.missingBytes)}) will auto-download when you Read Live or Export MP4.`;
        }
      }
      if (chips) {
        const parts = [`${res.talksCount || 0} lines`, `${(res.appearCharacters || []).length} Live2D models`];
        if (ep.areaName) parts.push(ep.areaName);
        chips.innerHTML = parts.map((p) => `<span class="meta-chip">${p}</span>`).join("");
      }
    } catch (err) {
      if (msg) msg.textContent = `Inspection error: ${err && err.message ? err.message : String(err)}`;
    }
  }

  function buildStoryPayload() {
    const ep = state.story.currentEpisode;
    const [w, h] = (state.settings.resolution || "1920x1080").split("x").map((v) => parseInt(v, 10) || 0);
    return {
      uid: ep ? ep.uid : "",
      width: w || 1920,
      height: h || 1080,
      fps: Number(state.settings.fps || 60),
      crf: Number(state.settings.crf || 18),
      videoEncoder: state.settings.videoEncoder || "nv12_auto",
      autoAdvance: Boolean($("storyAutoToggle")?.checked ?? true),
      muteAudio: Boolean($("storyMuteToggle")?.checked ?? false),
      muteBgm: Boolean($("storyMuteBgmToggle")?.checked ?? false),
      hideUi: Boolean($("storyHideUiToggle")?.checked ?? false),
    };
  }

  async function launchStoryLive() {
    if (!state.story.currentEpisode || state.busy) return;
    setBusy(true);
    try {
      const res = await apiCall("launch_story_live", buildStoryPayload());
      if (!res || !res.ok) {
        setProgress(0, `Story launch failed: ${(res && res.error) || "unknown error"}`);
      } else {
        await selectEpisode(state.story.currentEpisode);
      }
    } catch (err) {
      setProgress(0, `Story launch error: ${err && err.message ? err.message : String(err)}`);
    } finally {
      setBusy(false);
    }
  }

  async function exportStoryMp4() {
    if (!state.story.currentEpisode || state.busy) return;
    setBusy(true);
    try {
      const res = await apiCall("export_story_mp4", buildStoryPayload());
      if (!res || !res.ok) {
        setProgress(0, `Story export failed: ${(res && res.error) || "check story_render.log"}`);
      }
      if (res && res.renders && S.renderRendersList) S.renderRendersList(res.renders);
      await selectEpisode(state.story.currentEpisode);
    } catch (err) {
      setProgress(0, `Story export error: ${err && err.message ? err.message : String(err)}`);
    } finally {
      setBusy(false);
    }
  }

  function wireStory() {
    $("btnPickStory")?.addEventListener("click", () => {
      state.story.step = "hub";
      S.setAppMode?.("story", true);
    });

    $("btnStoryHubMainEvent")?.addEventListener("click", () => openStoryBrowser("main_event"));
    $("btnStoryHubCard")?.addEventListener("click", () => openStoryBrowser("card"));
    $("btnStoryHubArea")?.addEventListener("click", () => openStoryBrowser("area"));
    $("btnStoryResumeEpisode")?.addEventListener("click", () => {
      if (state.story.currentGroup) {
        state.story.step = "detail";
        applyStoryStepVisibility();
      }
    });

    $("btnStoryBackHub")?.addEventListener("click", () => showStoryHub());
    document.querySelectorAll("#storyTabSwitch .filter-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        const nextTab = btn.dataset.storyTab || "main_event";
        if (nextTab !== state.story.tab) {
          state.story.query = "";
          openStoryBrowser(nextTab);
        }
      });
    });

    document.querySelectorAll("#storyUnitFilterBar .filter-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        document.querySelectorAll("#storyUnitFilterBar .filter-pill").forEach((b) => b.classList.remove("active"));
        btn.classList.add("active");
        state.story.unitFilter = btn.dataset.unit || "all";
        loadActiveBrowserTab(false);
      });
    });

    document.querySelectorAll("#storyRarityFilterBar .filter-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        document.querySelectorAll("#storyRarityFilterBar .filter-pill").forEach((b) => b.classList.remove("active"));
        btn.classList.add("active");
        state.story.rarityFilter = btn.dataset.rarity || "all";
        loadActiveBrowserTab(false);
      });
    });

    document.querySelectorAll("#storyAreaTypeBar .filter-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        document.querySelectorAll("#storyAreaTypeBar .filter-pill").forEach((b) => b.classList.remove("active"));
        btn.classList.add("active");
        state.story.areaTypeFilter = btn.dataset.areaType || "all";
        loadActiveBrowserTab(false);
      });
    });

    $("storyBrowserSearch")?.addEventListener("input", () => {
      clearTimeout(searchTimer);
      searchTimer = setTimeout(() => {
        state.story.query = $("storyBrowserSearch").value || "";
        loadActiveBrowserTab(false);
      }, 180);
    });

    $("storyDetailSearch")?.addEventListener("input", () => {
      clearTimeout(detailSearchTimer);
      detailSearchTimer = setTimeout(() => {
        state.story.detailQuery = $("storyDetailSearch").value || "";
        if (state.story.detailArea) reloadAreaLocationDetail();
      }, 180);
    });

    $("btnStoryBackBrowser")?.addEventListener("click", () => {
      state.story.step = "browser";
      applyStoryStepVisibility();
    });
    $("btnStoryExportMp4")?.addEventListener("click", exportStoryMp4);
    $("btnStoryOpenOut")?.addEventListener("click", async () => {
      await apiCall("open_output_folder");
      if (S.refreshRenders) S.refreshRenders(true);
    });
    $("btnStoryOpenSettings")?.addEventListener("click", () => S.openSettingsModal?.());
  }

  S.wireStory = wireStory;
  S.enterStoryMode = enterStoryMode;
  S.showStoryHub = showStoryHub;
  S.launchStoryLive = launchStoryLive;
  S.onCacheClearedStory = () => {
    if (state.appMode === "story" && state.story.currentEpisode) selectEpisode(state.story.currentEpisode);
  };
  S.resetStoryCatalogState = (reload = true) => {
    state.story.meta = null;
    state.story.loadedOnce = false;
    if (reload && state.appMode === "story") enterStoryMode();
  };
})();
