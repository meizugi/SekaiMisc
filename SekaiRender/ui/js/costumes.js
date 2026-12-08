/* Costume Picker modal with base-costume grouping, Another-color selector box & lazy thumbnails */

(() => {
  const S = window.Studio;
  const { state, $, apiCall, fmtBytes, charThumbUrl, costumeThumbUrl } = S;

  const PREWARM_LIMIT = 60;
  const THUMB_BATCH_SIZE = 60;

  const prewarmedThumbs = new Set();
  const pendingThumbBtns = new Set();
  let thumbObserver = null;
  let flushTimer = null;
  let hydratingThumbs = false;
  let catalogReqGen = 0;
  let renderGen = 0;
  let variantGen = 0;

  function makeThumbImg(thumbName, cls = "costume-thumb", emptyCls = "costume-thumb-empty") {
    const img = document.createElement("img");
    img.className = cls;
    img.alt = "";
    img.src = costumeThumbUrl(thumbName);
    img.addEventListener("error", () => {
      const empty = document.createElement("div");
      empty.className = `${cls} ${emptyCls}`;
      empty.textContent = "-";
      if (img.parentNode) img.replaceWith(empty);
    });
    return img;
  }

  function isItemSelected(it, slot, tab) {
    if (!it || !slot) return false;
    if (tab === "body") {
      return slot.bodyName === it.assetName && (slot.bodyColorId || 1) === (it.colorId || 1);
    }
    if (tab === "hair") {
      return slot.faceName === it.assetName;
    }
    if (tab === "head") {
      return (slot.headName || "") === (it.assetName || "") && (slot.headColorBundle || "") === (it.colorBundle || "");
    }
    return false;
  }

  function variantColorTitle(it) {
    const cid = it.colorId || 1;
    if (cid <= 1) {
      return it.colorName && it.colorName !== "-" ? it.colorName : "オリジナル";
    }
    return it.colorName && it.colorName !== "-" ? it.colorName : `アナザー${cid - 1}`;
  }

  function variantColorBadge(it) {
    const cid = it.colorId || 1;
    return cid <= 1 ? "OG" : `C${cid}`;
  }

  function groupCostumes(rawItems, localOnly) {
    const filtered = localOnly ? rawItems.filter((it) => it.downloaded) : rawItems;
    const groups = [];
    const byKey = new Map();
    for (const it of filtered) {
      const key = it.assetName || "__none__";
      let g = byKey.get(key);
      if (!g) {
        g = {
          key,
          assetName: it.assetName || "",
          baseName: it.name || it.assetName || "None",
          variants: [],
        };
        byKey.set(key, g);
        groups.push(g);
      }
      g.variants.push(it);
    }
    for (const g of groups) {
      if (g.variants.length > 1) {
        g.variants.sort((a, b) => (a.colorId || 1) - (b.colorId || 1));
      }
    }
    return groups;
  }

  function updateTabCounts() {
    if (!state.modalCatalog) return;
    const localOnly = $("costumeLocalOnly").checked;
    $("tabCntBody").textContent = String(groupCostumes(state.modalCatalog.body || [], localOnly).length);
    $("tabCntHair").textContent = String(groupCostumes(state.modalCatalog.hair || [], localOnly).length);
    $("tabCntHead").textContent = String(groupCostumes(state.modalCatalog.head || [], localOnly).length);
  }

  function equipItem(it) {
    if (state.modalSlotIdx === null || !it) return;
    const s = state.slots[state.modalSlotIdx];
    if (state.modalTab === "body") {
      s.bodyName = it.assetName;
      s.bodyDisplayName = it.name;
      s.bodyThumb = it.thumb || "";
      s.bodyColorId = it.colorId || 1;
      s.bodyColorBundle = it.colorBundle || "";
    } else if (state.modalTab === "hair") {
      s.faceName = it.assetName;
      s.faceDisplayName = it.name;
      s.faceThumb = it.thumb || "";
    } else if (state.modalTab === "head") {
      s.headName = it.assetName || "";
      s.headDisplayName = (it.colorId || 1) > 1 ? `${it.name} (C${it.colorId})` : it.name;
      s.headThumb = it.thumb || "";
      s.headColorBundle = it.colorBundle || "";
    }
    renderModalOutfitPreview();
    updateModalSelection();
    S.renderSlots();
    S.refreshAssetCheck();
  }

  function syncGroupCard(btn, slot, tab) {
    const g = btn._costumeGroup;
    if (!g) return;
    const active = g.variants.find((v) => isItemSelected(v, slot, tab)) || null;
    const displayItem = active || g.variants[0];
    btn.classList.toggle("selected", Boolean(active));

    const metaEl = btn.querySelector(".costume-item-meta");
    if (metaEl) {
      const variantHtml =
        g.variants.length > 1
          ? active
            ? `<span class="variant-pill is-active">${variantColorBadge(active)} · ${g.variants.length} ver</span>`
            : `<span class="variant-pill">${g.variants.length} colors</span>`
          : "";
      const statusHtml = displayItem.downloaded
        ? `<span class="tag-local">LOCAL</span>`
        : `<span class="tag-cdn">CDN ${fmtBytes(displayItem.size)}</span>`;
      metaEl.innerHTML = `<span class="costume-asset-id"></span>${variantHtml}${statusHtml}`;
      metaEl.querySelector(".costume-asset-id").textContent = g.assetName || "none";
    }

    const nextThumb = displayItem.thumb || "";
    if (btn._thumbName !== nextThumb) {
      btn._thumbName = nextThumb;
      if (!btn._thumbPending && nextThumb && prewarmedThumbs.has(nextThumb)) {
        const cur = btn.firstElementChild;
        if (cur) cur.replaceWith(makeThumbImg(nextThumb));
      }
    }
  }

  function updateModalSelection() {
    if (state.modalSlotIdx === null) return;
    const s = state.slots[state.modalSlotIdx];
    const buttons = $("costumeList").querySelectorAll(".costume-item");
    for (const btn of buttons) {
      syncGroupCard(btn, s, state.modalTab);
    }
  }

  function closeVariantOverlay() {
    variantGen++;
    $("costumeVariantOverlay").classList.add("hidden");
    $("variantGrid").innerHTML = "";
  }

  async function openVariantOverlay(group) {
    if (state.modalSlotIdx === null) return;
    const myVarGen = ++variantGen;
    const tab = state.modalTab;
    const s = state.slots[state.modalSlotIdx];

    $("variantAssetMeta").textContent = `${(group.assetName || "none").toUpperCase()} · ${group.variants.length} COLOR VARIATIONS`;
    $("variantModalTitle").textContent = group.baseName;
    const grid = $("variantGrid");
    grid.innerHTML = `<div class="cdn-note">Loading color previews...</div>`;
    $("costumeVariantOverlay").classList.remove("hidden");

    const needExtract = [];
    for (const v of group.variants) {
      if (v.thumb && !prewarmedThumbs.has(v.thumb) && !needExtract.includes(v.thumb)) {
        needExtract.push(v.thumb);
      }
    }
    if (needExtract.length > 0) {
      try {
        const res = await apiCall("ensure_thumbs", needExtract);
        if (myVarGen !== variantGen) return;
        if (res && res.ok) {
          for (const t of needExtract) prewarmedThumbs.add(t);
        }
      } catch (_) {
        if (myVarGen !== variantGen) return;
      }
    }

    grid.innerHTML = "";
    const frag = document.createDocumentFragment();
    for (const v of group.variants) {
      const card = document.createElement("button");
      card.type = "button";
      card.className = "variant-card" + (isItemSelected(v, s, tab) ? " selected" : "");

      const thumbEl = v.thumb
        ? makeThumbImg(v.thumb, "variant-thumb", "variant-thumb-empty")
        : (() => {
            const empty = document.createElement("div");
            empty.className = "variant-thumb variant-thumb-empty";
            empty.textContent = "None";
            return empty;
          })();

      const selected = isItemSelected(v, s, tab);
      const badge = variantColorBadge(v);
      const statusHtml = v.downloaded
        ? `<span class="tag-local">LOCAL</span>`
        : `<span class="tag-cdn">CDN ${fmtBytes(v.size)}</span>`;

      const body = document.createElement("div");
      body.className = "variant-card-body";
      body.innerHTML = `
        <div class="variant-card-title"><span class="variant-color-name"></span><span class="variant-pill ${selected ? "is-active" : ""}">${badge}</span></div>
        <div class="variant-card-sub">${statusHtml}${selected ? `<span class="tag-local">EQUIPPED</span>` : `<span>Equip</span>`}</div>
      `;
      body.querySelector(".variant-color-name").textContent = variantColorTitle(v);

      card.appendChild(thumbEl);
      card.appendChild(body);
      card.addEventListener("click", () => {
        closeVariantOverlay();
        equipItem(v);
      });
      frag.appendChild(card);
    }
    grid.appendChild(frag);
  }

  function resetThumbHydration() {
    renderGen++;
    if (flushTimer) {
      clearTimeout(flushTimer);
      flushTimer = null;
    }
    pendingThumbBtns.clear();
    if (thumbObserver) {
      thumbObserver.disconnect();
      thumbObserver = null;
    }
  }

  function scheduleThumbFlush(gen) {
    if (flushTimer) clearTimeout(flushTimer);
    flushTimer = setTimeout(() => {
      flushTimer = null;
      flushPendingThumbs(gen);
    }, 35);
  }

  async function flushPendingThumbs(gen) {
    if (gen !== renderGen || hydratingThumbs || pendingThumbBtns.size === 0) return;

    const batchBtns = [];
    for (const btn of pendingThumbBtns) {
      batchBtns.push(btn);
      if (batchBtns.length >= THUMB_BATCH_SIZE) break;
    }
    for (const btn of batchBtns) pendingThumbBtns.delete(btn);

    const toExtract = [];
    const seen = new Set();
    for (const btn of batchBtns) {
      const name = btn._thumbName;
      if (name && !prewarmedThumbs.has(name) && !seen.has(name)) {
        seen.add(name);
        toExtract.push(name);
      }
    }

    hydratingThumbs = true;
    try {
      if (toExtract.length > 0) {
        const res = await apiCall("ensure_thumbs", toExtract);
        if (gen !== renderGen) return;
        if (res && res.ok) {
          for (const name of toExtract) prewarmedThumbs.add(name);
        }
      }
      if (gen !== renderGen) return;
      for (const btn of batchBtns) {
        if (!btn.isConnected || !btn._thumbPending) continue;
        btn._thumbPending = false;
        if (thumbObserver) thumbObserver.unobserve(btn);
        const placeholder = btn.firstElementChild;
        if (placeholder && btn._thumbName) {
          placeholder.replaceWith(makeThumbImg(btn._thumbName));
        }
      }
    } catch (_) {
      // Keep placeholders unobtrusive if a transient IPC error happens during fast close/tab switch
    } finally {
      hydratingThumbs = false;
      if (gen === renderGen && pendingThumbBtns.size > 0) {
        flushPendingThumbs(gen);
      }
    }
  }

  function updateModalTabs() {
    document.querySelectorAll("#modalTabGroup .seg").forEach((btn) => {
      btn.classList.toggle("active", btn.dataset.tab === state.modalTab);
    });
  }

  function renderModalOutfitPreview() {
    const wrap = $("modalOutfitPreview");
    wrap.innerHTML = "";
    if (state.modalSlotIdx === null) return;
    const s = state.slots[state.modalSlotIdx];
    const parts = [
      ["body", "Body", s.bodyThumb, s.bodyDisplayName || s.bodyName || "Default"],
      ["hair", "Hair", s.faceThumb, s.faceDisplayName || s.faceName || "Default"],
      ["head", "Acc", s.headThumb, s.headDisplayName || "None"],
    ];
    for (const [tab, label, thumb, tip] of parts) {
      const box = document.createElement("button");
      box.type = "button";
      box.className = "preview-chip" + (state.modalTab === tab ? " active" : "");
      box.title = `${label}: ${tip}`;
      if (thumb) {
        box.innerHTML = `<img src="${costumeThumbUrl(thumb)}" alt="${label}" /><span>${label}</span>`;
      } else {
        box.innerHTML = `<div class="preview-chip-none">-</div><span>${label}</span>`;
      }
      box.addEventListener("click", () => {
        closeVariantOverlay();
        state.modalTab = tab;
        updateModalTabs();
        renderModalOutfitPreview();
        renderModalCostumeList();
      });
      wrap.appendChild(box);
    }
  }

  async function openCostumeModal(slotIdx, initialTab = "body") {
    closeVariantOverlay();
    state.modalSlotIdx = slotIdx;
    state.modalTab = initialTab;
    const s = state.slots[slotIdx];
    const ch = state.charById[s.characterId] || { name: `Char ${s.characterId}`, bodyType: "", color: "#00aba1" };

    const portrait = $("modalCharPortrait");
    portrait.src = charThumbUrl(s.characterId);
    portrait.alt = ch.name;
    portrait.style.borderColor = ch.color || "#00aba1";

    $("modalCharSwatch").style.background = ch.color || "#00aba1";
    $("modalPosLabel").textContent = `POS ${String(slotIdx + 1).padStart(2, "0")} / ${ch.unitLabel || ""}`;
    $("modalTitle").textContent = ch.name;
    $("modalSub").textContent = `Body type: ${ch.bodyType} · Click any outfit to equip or pick Another colors`;
    $("costumeSearch").value = "";
    $("costumeLocalOnly").checked = false;
    updateModalTabs();
    renderModalOutfitPreview();
    $("costumeModal").classList.remove("hidden");
    await loadModalCostumes("");
    $("costumeSearch").focus();
  }

  async function loadModalCostumes(search) {
    if (state.modalSlotIdx === null) return;
    const reqGen = ++catalogReqGen;
    const s = state.slots[state.modalSlotIdx];
    closeVariantOverlay();
    resetThumbHydration();
    $("costumeList").innerHTML = `<div class="cdn-note">Loading costume previews...</div>`;
    const res = await apiCall("get_char_costumes", s.characterId, search, 0);
    if (reqGen !== catalogReqGen || !res || !res.ok) return;
    state.modalCatalog = res;
    for (const tab of ["body", "hair", "head"]) {
      const seenAssets = new Set();
      for (const it of res[tab] || []) {
        if (!it.thumb) continue;
        const ab = it.assetName || it.thumb;
        if (seenAssets.has(ab)) continue;
        seenAssets.add(ab);
        prewarmedThumbs.add(it.thumb);
        if (seenAssets.size >= PREWARM_LIMIT) break;
      }
    }
    updateTabCounts();
    renderModalCostumeList();
  }

  function renderModalCostumeList() {
    const listEl = $("costumeList");
    closeVariantOverlay();
    resetThumbHydration();
    const myGen = renderGen;
    listEl.innerHTML = "";
    listEl.scrollTop = 0;
    if (!state.modalCatalog || state.modalSlotIdx === null) return;
    const s = state.slots[state.modalSlotIdx];
    const localOnly = $("costumeLocalOnly").checked;
    const groups = groupCostumes(state.modalCatalog[state.modalTab] || [], localOnly);

    if (groups.length === 0) {
      listEl.innerHTML = `<div class="cdn-note">No matching costumes found.</div>`;
      return;
    }

    const lazyBtns = [];
    const frag = document.createDocumentFragment();
    for (const g of groups) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "costume-item";
      btn._costumeGroup = g;

      const active = g.variants.find((v) => isItemSelected(v, s, state.modalTab)) || null;
      const displayItem = active || g.variants[0];
      btn._thumbName = displayItem.thumb || "";

      let thumbEl;
      if (!displayItem.thumb) {
        thumbEl = document.createElement("div");
        thumbEl.className = "costume-thumb costume-thumb-empty";
        thumbEl.textContent = "None";
      } else if (prewarmedThumbs.has(displayItem.thumb)) {
        thumbEl = makeThumbImg(displayItem.thumb);
      } else {
        thumbEl = document.createElement("div");
        thumbEl.className = "costume-thumb costume-thumb-empty";
        btn._thumbPending = true;
        lazyBtns.push(btn);
      }

      const bodyEl = document.createElement("div");
      bodyEl.className = "costume-item-body";
      bodyEl.innerHTML = `<div class="costume-item-title"></div><div class="costume-item-meta"></div>`;
      bodyEl.querySelector(".costume-item-title").textContent = g.baseName;

      btn.appendChild(thumbEl);
      btn.appendChild(bodyEl);
      syncGroupCard(btn, s, state.modalTab);

      btn.addEventListener("click", () => {
        if (g.variants.length > 1) {
          openVariantOverlay(g);
        } else {
          equipItem(g.variants[0]);
        }
      });
      frag.appendChild(btn);
    }
    listEl.appendChild(frag);

    if (lazyBtns.length > 0 && typeof IntersectionObserver === "function") {
      thumbObserver = new IntersectionObserver(
        (entries) => {
          if (myGen !== renderGen) return;
          for (const entry of entries) {
            const btn = entry.target;
            if (entry.isIntersecting) {
              if (btn._thumbPending) pendingThumbBtns.add(btn);
            } else {
              pendingThumbBtns.delete(btn);
            }
          }
          if (pendingThumbBtns.size > 0) scheduleThumbFlush(myGen);
        },
        { root: listEl, rootMargin: "360px 0px" }
      );
      for (const btn of lazyBtns) thumbObserver.observe(btn);
    }
  }

  function closeCostumeModal() {
    catalogReqGen++;
    closeVariantOverlay();
    resetThumbHydration();
    $("costumeModal").classList.add("hidden");
  }

  function wireCostumes() {
    $("btnCloseModal").addEventListener("click", closeCostumeModal);
    document.querySelector("#costumeModal .modal-backdrop").addEventListener("click", closeCostumeModal);

    $("btnCloseVariant").addEventListener("click", closeVariantOverlay);
    $("variantBackdrop").addEventListener("click", closeVariantOverlay);

    document.querySelectorAll("#modalTabGroup .seg").forEach((btn) => {
      btn.addEventListener("click", () => {
        state.modalTab = btn.dataset.tab;
        updateModalTabs();
        renderModalOutfitPreview();
        renderModalCostumeList();
      });
    });

    let searchTimer = null;
    $("costumeSearch").addEventListener("input", (e) => {
      clearTimeout(searchTimer);
      searchTimer = setTimeout(() => loadModalCostumes(e.target.value), 140);
    });
    $("costumeLocalOnly").addEventListener("change", () => {
      updateTabCounts();
      renderModalCostumeList();
    });
  }

  S.openCostumeModal = openCostumeModal;
  S.closeCostumeModal = closeCostumeModal;
  S.closeVariantOverlay = closeVariantOverlay;
  S.wireCostumes = wireCostumes;
})();
