/* Left rail: 3DMV library browser, search/filter pills, and on-demand MV selection */

(() => {
  const S = window.Studio;
  const { state, $, apiCall, fmtBytes, setProgress, setBusy } = S;

  function renderMvList() {
    const q = ($("mvSearch").value || "").trim().toLowerCase();
    const listEl = $("mvList");
    listEl.innerHTML = "";

    const filtered = state.mvs.filter((m) => {
      if (state.mvFilter === "local" && !m.timelinesDownloaded) return false;
      if (state.mvFilter === "featured" && !m.featured) return false;
      if (!q) return true;
      return `${m.mvId} ${m.soloVlMvId || ""} ${m.isSoloVl ? "solo vl" : ""} ${m.title} ${m.composer}`.toLowerCase().includes(q);
    });

    $("mvCountBadge").textContent = `${filtered.length}/${state.mvs.length}`;

    if (filtered.length === 0) {
      listEl.innerHTML = `<div class="cdn-note" style="padding:12px 8px;">No matching 3DMVs.</div>`;
      return;
    }

    const activeId = state.currentMv ? state.currentMv.mvId : null;
    const frag = document.createDocumentFragment();
    for (const m of filtered) {
      const isSelected = m.mvId === activeId || Boolean(m.soloVlMvId && m.soloVlMvId === activeId);
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "mv-row" + (isSelected ? " active" : "");
      btn.dataset.mvId = m.mvId;
      btn.setAttribute("role", "option");
      btn.setAttribute("aria-selected", isSelected ? "true" : "false");

      const localBadge = m.timelinesDownloaded
        ? `<span class="dot-local">LOCAL</span>`
        : `<span>${fmtBytes(m.timelineBytes)}</span>`;
      const dancerBadge = m.isSoloVl
        ? `<span>SOLO VL</span>`
        : m.dancerCount > 1
          ? `<span>${m.dancerCount}P</span>`
          : (m.featured ? `<span>26P</span>` : "");

      btn.innerHTML = `
        <div class="mv-row-top">
          <span class="mv-row-id">${m.mvId}${m.featured ? " ★" : ""}</span>
          <span class="mv-row-tags">${dancerBadge}${localBadge}</span>
        </div>
        <div class="mv-row-title"></div>
        <div class="mv-row-sub"></div>
      `;
      btn.querySelector(".mv-row-title").textContent = m.title;
      btn.querySelector(".mv-row-sub").textContent = m.composer || `${(m.vocals || []).length} vocal(s)`;
      btn.addEventListener("click", () => {
        if (!state.busy) selectMv(m.mvId);
      });
      frag.appendChild(btn);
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

      renderMvList();
      S.renderSlots();
      await S.refreshAssetCheck();
      setProgress(100, `Loaded ${res.title} (${res.mvData.slotCount} positions).`);
    } finally {
      setBusy(false);
    }
  }

  function wireLibrary() {
    $("mvSearch").addEventListener("input", renderMvList);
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
  S.wireLibrary = wireLibrary;
})();
