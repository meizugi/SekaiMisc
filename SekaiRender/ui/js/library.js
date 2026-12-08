/* Full-width 3DMV Song Browser (with jackets), search/filter pills, and Step 1 <-> Step 2 switching */

(() => {
  const S = window.Studio;
  const { state, $, apiCall, fmtBytes, setProgress, setBusy, jacketThumbUrl } = S;

  const missingJacketsPending = new Set();
  let jacketFlushTimer = 0;

  function scheduleMissingJacketFetch(assetName, imgEl) {
    if (!assetName) return;
    if (imgEl.dataset.retried === "1") {
      imgEl.style.opacity = "0";
      return;
    }
    imgEl.dataset.retried = "1";
    missingJacketsPending.add(assetName);
    if (jacketFlushTimer) return;
    jacketFlushTimer = setTimeout(async () => {
      jacketFlushTimer = 0;
      const batch = [...missingJacketsPending];
      missingJacketsPending.clear();
      if (batch.length === 0) return;
      try {
        const res = await apiCall("ensure_jackets", batch);
        if (res && res.written > 0) {
          const ts = Date.now();
          document.querySelectorAll("img[data-jacket-asset]").forEach((el) => {
            const a = el.dataset.jacketAsset;
            if (batch.includes(a)) {
              el.style.opacity = "1";
              el.src = `${jacketThumbUrl(a)}?t=${ts}`;
            }
          });
        }
      } catch {
        // ignore offline jacket miss
      }
    }, 180);
  }

  function showMvBrowser() {
    state.mvStep = "browser";
    if (state.appMode === "3dmv") {
      $("mvBrowserView").classList.remove("hidden");
      $("mvStageView").classList.add("hidden");
    }
    const resumeBtn = $("btnResumeSong");
    if (resumeBtn) {
      resumeBtn.classList.toggle("hidden", !state.currentMv);
      if (state.currentMv) {
        resumeBtn.textContent = `Back to ${state.currentMv.title} →`;
      }
    }
    setBusy(state.busy);
    renderMvList();
  }

  function showMvStage() {
    if (!state.currentMv) {
      showMvBrowser();
      return;
    }
    state.mvStep = "stage";
    if (state.appMode === "3dmv") {
      $("mvBrowserView").classList.add("hidden");
      $("mvStageView").classList.remove("hidden");
    }
    setBusy(state.busy);
  }

  function renderMvList() {
    const q = ($("mvSearch").value || "").trim().toLowerCase();
    const listEl = $("mvList");
    if (!listEl) return;
    listEl.innerHTML = "";

    const filtered = state.mvs.filter((m) => {
      if (state.mvFilter === "local" && !m.timelinesDownloaded) return false;
      if (state.mvFilter === "featured" && !m.featured) return false;
      if (state.mvFilter === "solovl" && !m.isSoloVl && !m.soloVlMvId) return false;
      if (!q) return true;
      return `${m.mvId} ${m.soloVlMvId || ""} ${m.isSoloVl ? "solo vl" : ""} ${m.title} ${m.composer}`.toLowerCase().includes(q);
    });

    $("mvCountBadge").textContent = `${filtered.length}/${state.mvs.length}`;

    if (filtered.length === 0) {
      listEl.innerHTML = `<div class="cdn-note" style="padding:18px 8px;">No matching 3DMVs.</div>`;
      return;
    }

    const activeId = state.currentMv ? state.currentMv.mvId : null;
    const frag = document.createDocumentFragment();
    for (const m of filtered) {
      const isSelected = m.mvId === activeId || Boolean(m.soloVlMvId && m.soloVlMvId === activeId);
      const card = document.createElement("div");
      card.className = "mv-card" + (isSelected ? " active" : "");
      card.dataset.mvId = m.mvId;
      card.tabIndex = 0;
      card.setAttribute("role", "option");
      card.setAttribute("aria-selected", isSelected ? "true" : "false");

      const leftPill = m.isSoloVl
        ? `<span class="mv-card-pill is-solo">SOLO VL</span>`
        : m.dancerCount > 1
          ? `<span class="mv-card-pill">${m.dancerCount}P</span>`
          : (m.featured ? `<span class="mv-card-pill">26P ★</span>` : `<span class="mv-card-pill">${m.mvId}</span>`);

      const rightPill = m.timelinesDownloaded
        ? `<span class="mv-card-pill is-local">LOCAL</span>`
        : `<span class="mv-card-pill">${fmtBytes(m.timelineBytes)}</span>`;

      const jacketUrl = jacketThumbUrl(m.jacketAsset);
      card.innerHTML = `
        <div class="mv-card-art-wrap">
          <img class="mv-card-art" loading="lazy" alt="" />
          <div class="mv-card-badges">${leftPill}${rightPill}</div>
        </div>
        <div class="mv-card-body">
          <div class="mv-card-title"></div>
          <div class="mv-card-sub"></div>
          <div class="mv-card-meta">
            <span>MV ${m.mvId}${m.featured ? " ★" : ""}</span>
            <span>${(m.vocals || []).length} vocal${(m.vocals || []).length === 1 ? "" : "s"}</span>
          </div>
        </div>
      `;
      const img = card.querySelector(".mv-card-art");
      if (jacketUrl) {
        img.dataset.jacketAsset = m.jacketAsset;
        img.src = jacketUrl;
        img.addEventListener("error", () => scheduleMissingJacketFetch(m.jacketAsset, img));
      } else {
        img.style.opacity = "0";
      }
      card.querySelector(".mv-card-title").textContent = m.title;
      card.querySelector(".mv-card-sub").textContent = m.composer || "Project SEKAI";
      card.addEventListener("click", () => {
        if (!state.busy) selectMv(m.mvId);
      });
      card.addEventListener("keydown", (ev) => {
        if ((ev.key === "Enter" || ev.key === " ") && !state.busy) {
          ev.preventDefault();
          selectMv(m.mvId);
        }
      });
      frag.appendChild(card);
    }
    listEl.appendChild(frag);
  }

  async function selectMv(mvId) {
    if (!mvId) return;
    setBusy(true);
    setProgress(15, `Loading MV ${mvId} metadata...`);
    try {
      const res = await apiCall("get_mv_details", mvId);
      if (!res.ok) {
        setProgress(0, `Error: ${res.error}`);
        return;
      }
      state.currentMv = res;
      state.officialSlots = JSON.parse(JSON.stringify(res.mvData.slots));
      state.slots = JSON.parse(JSON.stringify(res.mvData.slots));
      state.swapSourceIdx = null;
      S.updateSwapBanner();

      $("mvTitleHeading").textContent = res.title;
      $("mvComposer").textContent = res.composer || "Project SEKAI 3DMV";

      const heroImg = $("mvHeroJacket");
      if (heroImg) {
        const jUrl = jacketThumbUrl(res.jacketAsset);
        if (jUrl) {
          heroImg.dataset.jacketAsset = res.jacketAsset;
          heroImg.dataset.retried = "0";
          heroImg.style.opacity = "1";
          heroImg.src = jUrl;
          heroImg.classList.remove("hidden");
          heroImg.onerror = () => scheduleMissingJacketFetch(res.jacketAsset, heroImg);
        } else {
          heroImg.classList.add("hidden");
        }
      }

      const cutInWrap = $("cutInWrap");
      const cutInToggle = $("cutInToggle");
      if (cutInToggle) cutInToggle.checked = false;
      if (cutInWrap) cutInWrap.classList.toggle("hidden", !res.hasCutIn);

      const soloVlWrap = $("soloVlWrap");
      const soloVlToggle = $("soloVlToggle");
      const hasSoloAlt = Boolean(res.soloVlMvId && res.baseMvId && res.soloVlMvId !== res.baseMvId);
      if (soloVlToggle) soloVlToggle.checked = Boolean(res.isSoloVl);
      if (soloVlWrap) soloVlWrap.classList.toggle("hidden", !hasSoloAlt);

      const vsel = $("vocalSelect");
      vsel.innerHTML = "";
      if (!res.vocals || res.vocals.length === 0) {
        const opt = document.createElement("option");
        opt.value = "";
        opt.textContent = "No song audio found";
        vsel.appendChild(opt);
      } else {
        for (const v of res.vocals) {
          const opt = document.createElement("option");
          opt.value = v.assetbundleName;
          const tag = v.downloaded ? " [Local]" : ` (${fmtBytes(v.size)})`;
          opt.textContent = `${v.caption}${tag}`;
          vsel.appendChild(opt);
        }
        if (res.defaultVocal) vsel.value = res.defaultVocal;
      }

      S.renderSlots();
      showMvStage();
      await S.refreshAssetCheck();
      setProgress(100, `Loaded ${res.title} (${res.mvData.slotCount} positions).`);
    } finally {
      setBusy(false);
    }
  }

  function wireLibrary() {
    $("mvSearch").addEventListener("input", renderMvList);
    $("btnChangeSong").addEventListener("click", () => {
      if (!state.busy) showMvBrowser();
    });
    $("btnResumeSong").addEventListener("click", () => {
      if (!state.busy && state.currentMv) showMvStage();
    });
    $("soloVlToggle").addEventListener("change", () => {
      if (!state.currentMv || state.busy) return;
      const target = $("soloVlToggle").checked ? state.currentMv.soloVlMvId : state.currentMv.baseMvId;
      if (target && target !== state.currentMv.mvId) {
        selectMv(target);
      }
    });
    document.querySelectorAll("#mvFilterGroup .filter-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        document.querySelectorAll("#mvFilterGroup .filter-pill").forEach((b) => b.classList.remove("active"));
        btn.classList.add("active");
        state.mvFilter = btn.dataset.mvFilter;
        renderMvList();
      });
    });
  }

  S.renderMvList = renderMvList;
  S.selectMv = selectMv;
  S.showMvBrowser = showMvBrowser;
  S.showMvStage = showMvStage;
  S.wireLibrary = wireLibrary;
})();
