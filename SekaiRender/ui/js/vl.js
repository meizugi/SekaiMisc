/* Virtual Live Browser + Free-Roam Launcher */

(() => {
  const S = window.Studio;
  const { state, $, apiCall, setProgress, setBusy } = S;

  let vlGridGen = 0;
  let bannerObserver = null;
  let scrollSentinelObserver = null;
  const pendingBannerMap = new Map();
  let activeBannerWorkers = 0;
  const MAX_BANNER_WORKERS = 3;
  const BANNER_BATCH_SIZE = 8;
  const PAGE_BATCH_SIZE = 60;
  let bannerFlushTimer = 0;
  let currentFilteredLives = [];
  let renderedCount = 0;

  function thumbUrl(rel) {
    if (state.thumbsBaseUrl) return `${state.thumbsBaseUrl}/${rel}`;
    if (window.location.protocol === "file:") return `../../data/thumbs/${rel}`;
    return `/thumbs/${rel}`;
  }

  function queueBannerFetch(key, bundle) {
    if (!key || !bundle) return;
    pendingBannerMap.set(key, bundle);
    clearTimeout(bannerFlushTimer);
    bannerFlushTimer = setTimeout(() => {
      pumpBannerQueue();
    }, 25);
  }

  function pumpBannerQueue() {
    while (activeBannerWorkers < MAX_BANNER_WORKERS && pendingBannerMap.size > 0) {
      const gen = vlGridGen;
      const batch = Array.from(pendingBannerMap.entries())
        .slice(0, BANNER_BATCH_SIZE)
        .map(([k, b]) => ({ key: k, bundle: b }));
      for (const it of batch) pendingBannerMap.delete(it.key);
      if (batch.length === 0) break;
      activeBannerWorkers++;
      fetchMissingBanners(batch, gen).finally(() => {
        activeBannerWorkers--;
        if (pendingBannerMap.size > 0) {
          pumpBannerQueue();
        }
      });
    }
  }

  function categoryBadge(lv) {
    if (lv.category === "connect_live") return { text: lv.hasFullArchive ? "CONNECT · ARCHIVE" : "CONNECT LIVE", cls: "is-connect" };
    if (lv.category === "solo_live") return { text: "SOLO VL · PAID", cls: "is-solo" };
    if (lv.category === "special_message") return { text: "MESSAGE", cls: "" };
    if (lv.category === "birthday") return { text: "BIRTHDAY", cls: "" };
    if (lv.category === "after_live") return { text: "AFTER LIVE", cls: "" };
    return { text: "VIRTUAL LIVE", cls: "" };
  }

  async function ensureVirtualLivesLoaded() {
    if (state.vl.loadedOnce && state.vl.lives.length > 0) {
      renderVlGrid();
      return;
    }
    setProgress(20, "Loading Virtual Live catalog...");
    try {
      const res = await apiCall("get_virtual_lives");
      if (!res || !res.ok) {
        setProgress(0, `Failed to load Virtual Lives: ${(res && res.error) || "unknown error"}`);
        return;
      }
      state.vl.lives = res.lives || [];
      state.vl.counts = res.counts || {};
      state.vl.loadedOnce = true;
      updateCategoryCounts();
      renderVlGrid();
      setProgress(100, `Loaded ${state.vl.lives.length} Virtual Lives.`);
    } catch (err) {
      setProgress(0, `Virtual Live catalog error: ${err}`);
    }
  }

  function updateCategoryCounts() {
    const c = state.vl.counts || {};
    for (const pill of document.querySelectorAll("#vlFilterGroup .filter-pill")) {
      const key = pill.dataset.vlCat;
      const baseLabel = pill.dataset.label || pill.textContent;
      pill.dataset.label = baseLabel;
      const n = c[key];
      pill.textContent = typeof n === "number" ? `${baseLabel} (${n})` : baseLabel;
    }
  }

  function getFilteredLives() {
    const cat = state.vl.category || "all";
    const q = (state.vl.query || "").trim().toLowerCase();
    return state.vl.lives.filter((lv) => {
      if (cat !== "all" && lv.category !== cat) return false;
      if (q) {
        const hay = `${lv.name} ${lv.id} ${lv.assetbundleName || ""}`.toLowerCase();
        if (!hay.includes(q)) return false;
      }
      return true;
    });
  }

  function createVlCard(lv) {
    const card = document.createElement("button");
    card.type = "button";
    card.className = "vl-card" + (state.vl.selectedId === lv.id ? " is-selected" : "");
    card.dataset.vlId = String(lv.id);

    const bdg = categoryBadge(lv);
    const paidBadge = lv.isPaid && lv.category !== "connect_live" && lv.category !== "solo_live"
      ? `<span class="vl-badge is-paid">ARCHIVE</span>`
      : "";

    const bannerSrcAttr = lv.bannerCached ? ` src="${thumbUrl(`vl_banner/${lv.bannerKey}.webp`)}"` : "";
    const bannerImg = lv.bannerKey
      ? `<img data-banner-key="${lv.bannerKey}" data-banner-bundle="${lv.bannerBundle || ""}"${bannerSrcAttr} alt="" loading="lazy" ${lv.bannerCached ? "" : 'style="opacity:0"'} />`
      : "";

    const charHtml = (lv.characterIds || [])
      .slice(0, 6)
      .map((cid) => `<img class="vl-char-dot" src="${thumbUrl(`char/${cid}.webp`)}" alt="" loading="lazy" />`)
      .join("");

    const chapterText = lv.category === "connect_live"
      ? (lv.hasFullArchive ? `${lv.archiveParts} full archive(s)` : "Connect Stage Show")
      : `${lv.mcCount} MC · ${lv.musicCount} Song${lv.musicCount === 1 ? "" : "s"}`;

    card.innerHTML = `
      <div class="vl-card-banner">
        ${bannerImg}
        <div class="vl-card-badges">
          <span class="vl-badge ${bdg.cls}">${bdg.text}</span>
          ${paidBadge}
        </div>
      </div>
      <div class="vl-card-body">
        <div class="vl-card-name"></div>
        <div class="vl-card-meta">
          <span>${chapterText}</span>
          <div class="vl-char-dots">${charHtml}</div>
        </div>
      </div>
    `;
    const bImg = card.querySelector("img[data-banner-key]");
    if (bImg) {
      bImg.onerror = () => {
        if (!bImg.getAttribute("src")) return;
        bImg.style.opacity = "0";
        lv.bannerCached = false;
        bImg.removeAttribute("src");
        if (bImg.dataset.errRetried === "1") return;
        bImg.dataset.errRetried = "1";
        if (lv.bannerKey && lv.bannerBundle) {
          queueBannerFetch(lv.bannerKey, lv.bannerBundle);
        }
      };
    }
    card.querySelector(".vl-card-name").textContent = lv.name;
    card.addEventListener("click", () => selectVirtualLive(lv.id));
    return card;
  }

  function appendNextVlBatch(grid, sentinel) {
    if (renderedCount >= currentFilteredLives.length) {
      if (sentinel && sentinel.parentNode) sentinel.remove();
      return;
    }
    const end = Math.min(currentFilteredLives.length, renderedCount + PAGE_BATCH_SIZE);
    const frag = document.createDocumentFragment();
    const newImgs = [];
    for (let i = renderedCount; i < end; i++) {
      const lv = currentFilteredLives[i];
      const card = createVlCard(lv);
      const img = card.querySelector("img[data-banner-key]");
      if (img && img.style.opacity === "0") newImgs.push(img);
      frag.appendChild(card);
    }
    renderedCount = end;
    if (sentinel && sentinel.parentNode === grid) {
      grid.insertBefore(frag, sentinel);
    } else {
      grid.appendChild(frag);
    }
    if (bannerObserver) {
      for (const img of newImgs) bannerObserver.observe(img);
    }
    if (renderedCount >= currentFilteredLives.length && sentinel && sentinel.parentNode) {
      sentinel.remove();
    }
  }

  function renderVlGrid() {
    const grid = $("vlGrid");
    if (!grid) return;
    const filtered = getFilteredLives();
    const badge = $("vlCountBadge");
    if (badge) badge.textContent = String(filtered.length);

    if (bannerObserver) {
      bannerObserver.disconnect();
      bannerObserver = null;
    }
    if (scrollSentinelObserver) {
      scrollSentinelObserver.disconnect();
      scrollSentinelObserver = null;
    }
    vlGridGen++;
    pendingBannerMap.clear();
    currentFilteredLives = filtered;
    renderedCount = 0;
    grid.innerHTML = "";

    // Lazy-load banners just before they enter the scroll viewport (600px prefetch ahead)
    if (typeof IntersectionObserver === "function") {
      bannerObserver = new IntersectionObserver(
        (entries) => {
          for (const ent of entries) {
            if (!ent.isIntersecting) continue;
            const img = ent.target;
            bannerObserver.unobserve(img);
            const k = img.dataset.bannerKey;
            const b = img.dataset.bannerBundle;
            if (k && b && img.style.opacity === "0") {
              queueBannerFetch(k, b);
            }
          }
        },
        { root: grid, rootMargin: "600px" }
      );
    }

    const sentinel = document.createElement("div");
    sentinel.className = "vl-scroll-sentinel";
    sentinel.style.gridColumn = "1 / -1";
    sentinel.style.height = "1px";
    grid.appendChild(sentinel);

    // Render initial batch and pre-queue visible uncached banners immediately across 3 workers
    appendNextVlBatch(grid, sentinel);
    let queued = 0;
    for (let i = 0; i < Math.min(renderedCount, 24); i++) {
      const lv = currentFilteredLives[i];
      if (lv.bannerKey && lv.bannerBundle && !lv.bannerCached) {
        pendingBannerMap.set(lv.bannerKey, lv.bannerBundle);
        queued++;
      }
    }
    if (queued > 0) pumpBannerQueue();

    // Infinite scroll: seamlessly append remaining lives as user scrolls through all 508
    if (renderedCount < currentFilteredLives.length && typeof IntersectionObserver === "function") {
      scrollSentinelObserver = new IntersectionObserver(
        (entries) => {
          for (const ent of entries) {
            if (ent.isIntersecting) {
              appendNextVlBatch(grid, sentinel);
              break;
            }
          }
        },
        { root: grid, rootMargin: "500px" }
      );
      scrollSentinelObserver.observe(sentinel);
    } else if (renderedCount < currentFilteredLives.length) {
      while (renderedCount < currentFilteredLives.length) appendNextVlBatch(grid, sentinel);
    }
  }

  async function fetchMissingBanners(items, gen = vlGridGen) {
    try {
      const res = await apiCall("ensure_vl_banners", items);
      if (!res || !res.ok || gen !== vlGridGen) return;
      const readyList = Array.isArray(res.readyKeys)
        ? res.readyKeys
        : (Number(res.extracted || 0) > 0 ? items.map((x) => x.key) : []);
      if (readyList.length === 0) return;
      const doneKeys = new Set(readyList);
      for (const lv of state.vl.lives) {
        if (doneKeys.has(lv.bannerKey)) lv.bannerCached = true;
      }
      const ts = Date.now();
      for (const img of document.querySelectorAll("#vlGrid img[data-banner-key]")) {
        const k = img.dataset.bannerKey;
        if (doneKeys.has(k)) {
          img.src = `${thumbUrl(`vl_banner/${k}.webp`)}?t=${ts}`;
          img.style.opacity = "1";
        }
      }
      const detImg = $("vlDetailBanner");
      if (detImg && detImg.dataset.bannerKey && doneKeys.has(detImg.dataset.bannerKey)) {
        detImg.src = `${thumbUrl(`vl_banner/${detImg.dataset.bannerKey}.webp`)}?t=${ts}`;
        detImg.classList.remove("hidden");
      }
    } catch {
      // non-fatal thumbnail fetch
    }
  }

  async function selectVirtualLive(vlId) {
    state.vl.selectedId = vlId;
    for (const card of document.querySelectorAll("#vlGrid .vl-card")) {
      card.classList.toggle("is-selected", Number(card.dataset.vlId) === vlId);
    }
    const empty = $("vlDetailEmpty");
    const content = $("vlDetailContent");
    if (empty) empty.classList.add("hidden");
    if (content) content.classList.remove("hidden");

    const chList = $("vlChaptersList");
    if (chList) {
      chList.innerHTML = "";
      const note = document.createElement("div");
      note.className = "cdn-note";
      note.textContent = "Loading setlist & chapters...";
      chList.appendChild(note);
    }

    try {
      const res = await apiCall("get_virtual_live_detail", vlId);
      if (!res || !res.ok) {
        if (chList) {
          chList.innerHTML = "";
          const errDiv = document.createElement("div");
          errDiv.className = "cdn-note";
          errDiv.textContent = `Error: ${(res && res.error) || "failed"}`;
          chList.appendChild(errDiv);
        }
        return;
      }
      state.vl.detail = res;
      renderVlDetail(res);
      setBusy(state.busy);
    } catch (err) {
      if (chList) {
        chList.innerHTML = "";
        const errDiv = document.createElement("div");
        errDiv.className = "cdn-note";
        errDiv.textContent = `Error: ${err}`;
        chList.appendChild(errDiv);
      }
    }
  }

  function renderVlDetail(detail) {
    const lv = detail.live;
    const chapters = detail.chapters || [];

    const bannerEl = $("vlDetailBanner");
    if (bannerEl) {
      if (lv.bannerKey) {
        bannerEl.dataset.bannerKey = lv.bannerKey;
        bannerEl.onerror = () => bannerEl.classList.add("hidden");
        if (lv.bannerCached) {
          bannerEl.src = thumbUrl(`vl_banner/${lv.bannerKey}.webp`);
          bannerEl.classList.remove("hidden");
        } else {
          bannerEl.classList.add("hidden");
          if (lv.bannerBundle) queueBannerFetch(lv.bannerKey, lv.bannerBundle);
        }
      } else {
        bannerEl.classList.add("hidden");
      }
    }

    $("vlDetailTitle").textContent = lv.name;
    const noteEl = $("vlDetailNote");
    if (noteEl) {
      if (detail.connectNote) {
        noteEl.textContent = detail.connectNote;
        noteEl.classList.remove("hidden");
      } else {
        noteEl.classList.add("hidden");
      }
    }

    $("vlChaptersCount").textContent = `${chapters.length} chapter${chapters.length === 1 ? "" : "s"}`;
    const list = $("vlChaptersList");
    list.innerHTML = "";

    if (chapters.length === 0) {
      list.innerHTML = `<div class="cdn-note">No playable CDN chapters found for this live.</div>`;
      return;
    }

    chapters.forEach((ch, idx) => {
      const row = document.createElement("button");
      row.type = "button";
      row.className = "vl-chapter-row";
      const tag = ch.kind === "connect_music" ? "CONNECT" : ch.kind === "music" ? "SONG" : "MC";
      const tagCls = ch.kind === "connect_music" ? "is-cl" : ch.kind === "music" ? "" : "is-mc";
      row.innerHTML = `
        <div class="vl-chapter-info">
          <span class="vl-chapter-title"></span>
          <span class="vl-chapter-sub"></span>
        </div>
        <span class="vl-chapter-tag ${tagCls}">${tag}</span>
      `;
      row.querySelector(".vl-chapter-title").textContent = `${idx + 1}. ${ch.title}`;
      row.querySelector(".vl-chapter-sub").textContent = ch.subtitle || "";
      row.title = "Click to jump straight into this chapter in Free-Roam 3D Viewer";
      row.addEventListener("click", () => launchVirtualLive(idx, false));
      list.appendChild(row);
    });
  }

  async function launchVirtualLive(startChapter = 0, singleChapter = false) {
    if (!state.vl.selectedId || state.busy) return;
    setBusy(true);
    try {
      const res = await apiCall("watch_virtual_live", {
        virtualLiveId: state.vl.selectedId,
        startChapter,
        singleChapter,
      });
      if (!res || !res.ok) {
        setProgress(0, `Virtual Live launch failed: ${(res && res.error) || "unknown error"}`);
      } else {
        setProgress(100, `Watching ${res.liveName} (${res.chapters} chapter${res.chapters === 1 ? "" : "s"}) — Drag: Look, WASD/QE: Fly`);
        S.refreshCacheStats?.();
      }
    } catch (err) {
      setProgress(0, `Virtual Live launch error: ${err && err.message ? err.message : String(err)}`);
    } finally {
      setBusy(false);
    }
  }

  function enterVirtualLiveMode() {
    ensureVirtualLivesLoaded().catch(() => {});
  }

  function wireVirtualLive() {
    const pickBtn = $("btnPickVirtualLive");
    if (pickBtn) {
      pickBtn.addEventListener("click", () => S.setAppMode("vl", true));
    }

    for (const pill of document.querySelectorAll("#vlFilterGroup .filter-pill")) {
      pill.addEventListener("click", () => {
        state.vl.category = pill.dataset.vlCat || "all";
        for (const p of document.querySelectorAll("#vlFilterGroup .filter-pill")) {
          p.classList.toggle("active", p === pill);
        }
        renderVlGrid();
      });
    }

    const search = $("vlSearchInput");
    if (search) {
      search.addEventListener("input", () => {
        state.vl.query = search.value || "";
        renderVlGrid();
      });
    }

    const watchFull = $("btnVlWatchFull");
    if (watchFull) {
      watchFull.addEventListener("click", () => launchVirtualLive(0, false));
    }
  }

  S.enterVirtualLiveMode = enterVirtualLiveMode;
  S.launchVirtualLive = () => launchVirtualLive(0, false);
  S.resetVlState = (reload = true) => {
    state.vl.loadedOnce = false;
    state.vl.detail = null;
    for (const lv of state.vl.lives) lv.bannerCached = false;
    const detBanner = $("vlDetailBanner");
    if (detBanner) {
      detBanner.classList.add("hidden");
      detBanner.removeAttribute("src");
    }
    if (reload && state.appMode === "vl") {
      ensureVirtualLivesLoaded().then(() => {
        if (state.vl.selectedId) selectVirtualLive(state.vl.selectedId);
      });
    }
  };
  S.wireVirtualLive = wireVirtualLive;
})();
