/* Interactive 3D Costume Viewer UI (Character Strip, Game-Order Tabs, Live Swaps & Docked Viewport Sync) */

(() => {
  const S = window.Studio;
  const { state, $, apiCall, setProgress, charThumbUrl, costumeThumbUrl, groupCostumeItems, collectCardOwners, renderCardOwnerStrip, collectMatchingSetParts } = S;

  const cv = {
    initialized: false,
    characterId: 21, // Default: Hatsune Miku
    tab: "body", // "body" | "head" | "hair"
    query: "",
    localOnly: false,
    sourceFilter: "all", // "all" | "card" | "noncard"
    cardOwnerId: 0, // 0 = all card owners, 1..26 = specific character's cards
    catalog: null,
    bodyName: "",
    bodyDisplayName: "",
    bodyThumb: "",
    bodyColorId: 1,
    bodyColorBundle: "",
    faceName: "",
    faceDisplayName: "",
    faceThumb: "",
    headName: "",
    headDisplayName: "None",
    headThumb: "",
    headColorId: 1,
    headColorBundle: "",
    activeSetGroupId: 0,
    activeSetColorId: 1,
    backdrop: "light",
    cameraPreset: "full",
    autoRotate: false,
    enableSpringBones: true,
    motionPaused: false,
    docked: true,
    loadingOutfit: false,
    selectGen: 0,
    loadGen: 0,
    thumbTimer: 0,
    pendingThumbs: new Set(),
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
    const host = $("costumeViewportHost");
    if (!host) return null;
    const r = host.getBoundingClientRect();
    return {
      left: r.left,
      top: r.top,
      width: r.width,
      height: r.height,
      dpr: window.devicePixelRatio || 1,
    };
  }

  async function syncViewportVisibility(forceHide = false) {
    const visible = !forceHide && state.appMode === "costume" && !isAnyBlockingModalOpen() && !document.hidden;
    const rect = visible ? getViewportRect() : null;
    try {
      await apiCall("costume_viewer_sync_bounds", rect, visible, cv.docked);
    } catch {
      // ignore if viewer not started yet
    }
  }

  function scheduleViewportSync() {
    clearTimeout(cv.syncTimer);
    cv.syncTimer = setTimeout(() => {
      syncViewportVisibility(false);
    }, 35);
  }

  function renderCharacterStrip() {
    const strip = $("cvCharStrip");
    if (!strip) return;
    strip.innerHTML = "";
    const frag = document.createDocumentFragment();
    for (const ch of state.characters || []) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "cv-char-pill" + (ch.id === cv.characterId ? " active" : "");
      btn.style.setProperty("--char-color", ch.color || "#00aba1");
      btn.title = `${ch.name} (${ch.unitLabel || ""})`;
      btn.innerHTML = `<img src="${charThumbUrl(ch.id)}" loading="lazy" alt="" />`;
      btn.addEventListener("click", () => selectCharacter(ch.id));
      frag.appendChild(btn);
    }
    strip.appendChild(frag);
  }

  function updateCharacterHeader() {
    const ch = state.charById[cv.characterId];
    if (!ch) return;
    if ($("cvCharSwatch")) $("cvCharSwatch").style.background = ch.color || "#00aba1";
    if ($("cvCharName")) $("cvCharName").textContent = ch.name || `Character #${ch.id}`;
    if ($("cvCharUnit")) $("cvCharUnit").textContent = ch.unitLabel || "";
    document.querySelectorAll("#cvCharStrip .cv-char-pill").forEach((el, idx) => {
      const item = (state.characters || [])[idx];
      if (item) el.classList.toggle("active", item.id === cv.characterId);
    });
  }

  function groupItems(rawItems, localOnly, query) {
    return groupCostumeItems(rawItems, localOnly, query, {
      source: cv.sourceFilter,
      cardOwnerId: cv.cardOwnerId,
    });
  }

  function renderCvSourceControls() {
    document.querySelectorAll("#cvSourceGroup .seg").forEach((b) => {
      b.classList.toggle("active", b.dataset.cvSource === cv.sourceFilter);
    });
    const strip = $("cvCardOwnerStrip");
    if (!strip) return;
    if (cv.sourceFilter !== "card" || !cv.catalog) {
      strip.classList.add("hidden");
      return;
    }
    const owners = collectCardOwners(cv.catalog);
    if (cv.cardOwnerId > 0 && !owners.includes(cv.cardOwnerId)) {
      cv.cardOwnerId = owners.includes(cv.characterId) ? cv.characterId : 0;
    }
    renderCardOwnerStrip(strip, owners, cv.cardOwnerId, (oid) => {
      cv.cardOwnerId = oid;
      renderCvSourceControls();
      renderCostumeGrid();
    });
    strip.classList.remove("hidden");
  }

  function scheduleThumbHydration(thumbName, imgEl) {
    if (!thumbName) return;
    if (imgEl.dataset.retried === "1") {
      imgEl.style.opacity = "0";
      return;
    }
    imgEl.dataset.retried = "1";
    cv.pendingThumbs.add(thumbName);
    if (cv.thumbTimer) return;
    cv.thumbTimer = setTimeout(async () => {
      cv.thumbTimer = 0;
      const batch = [...cv.pendingThumbs];
      cv.pendingThumbs.clear();
      if (batch.length === 0) return;
      try {
        const res = await apiCall("ensure_thumbs", batch);
        const ts = Date.now();
        document.querySelectorAll("#costumeViewerView img[data-cv-thumb]").forEach((el) => {
          const t = el.getAttribute("data-cv-thumb");
          if (!batch.includes(t)) return;
          if (res && res.ok && res.written > 0) {
            el.style.opacity = "1";
            el.src = `${costumeThumbUrl(t)}?t=${ts}`;
          } else {
            el.style.opacity = "0";
          }
        });
      } catch {
        // ignore offline miss
      }
    }, 60);
  }

  function renderEquippedBar() {
    const el = $("cvEquippedSlots");
    if (!el) return;
    const mkChip = (label, name, thumb, targetTab) => {
      const imgHtml = thumb
        ? `<img data-cv-thumb="${thumb}" src="${costumeThumbUrl(thumb)}" alt="" />`
        : `<span class="cv-eq-empty">${label}</span>`;
      return `
        <button type="button" class="cv-eq-chip" data-jump-tab="${targetTab}" title="${name || "None"}">
          ${imgHtml}
          <span class="cv-eq-copy">
            <span class="cv-eq-label">${label}</span>
            <span class="cv-eq-name"></span>
          </span>
        </button>`;
    };
    el.innerHTML =
      mkChip("BODY", cv.bodyDisplayName || cv.bodyName, cv.bodyThumb, "body") +
      mkChip("ACC", cv.headDisplayName || "None", cv.headThumb, "head") +
      mkChip("HAIR", cv.faceDisplayName || cv.faceName, cv.faceThumb, "hair");

    const names = [cv.bodyDisplayName || cv.bodyName || "Default", cv.headDisplayName || "None", cv.faceDisplayName || cv.faceName || "Default"];
    el.querySelectorAll(".cv-eq-chip").forEach((btn, i) => {
      btn.querySelector(".cv-eq-name").textContent = names[i];
      const img = btn.querySelector("img[data-cv-thumb]");
      if (img) img.addEventListener("error", () => scheduleThumbHydration(img.getAttribute("data-cv-thumb"), img));
      btn.addEventListener("click", () => {
        const t = btn.dataset.jumpTab;
        if (t && t !== cv.tab) setTab(t);
      });
    });
  }

  function isCvItemSelected(it, tab) {
    if (!it) return false;
    if (tab === "body") return cv.bodyName === it.assetName && (cv.bodyColorId || 1) === (it.colorId || 1);
    if (tab === "hair") return cv.faceName === it.assetName;
    if (tab === "head") return (cv.headName || "") === (it.assetName || "") && (cv.headColorBundle || "") === (it.colorBundle || "");
    return false;
  }

  function collectCvMatchingSet(groupId, prefColorId) {
    return collectMatchingSetParts(cv.catalog, groupId, prefColorId);
  }

  function resolveInitialCvSetAnchor() {
    const src = cv.catalog;
    if (!src) {
      cv.activeSetGroupId = 0;
      cv.activeSetColorId = 1;
      return;
    }
    const candidates = [
      { item: (src.hair || []).find((x) => isCvItemSelected(x, "hair")), colorId: 1 },
      { item: (src.body || []).find((x) => isCvItemSelected(x, "body")), colorId: cv.bodyColorId || 1 },
      { item: (src.head || []).find((x) => isCvItemSelected(x, "head")), colorId: cv.headColorId || 1 },
    ];
    for (const c of candidates) {
      const gid = Number((c.item && c.item.groupId) || 0);
      if (gid > 0 && collectCvMatchingSet(gid, c.colorId).length >= 2) {
        cv.activeSetGroupId = gid;
        cv.activeSetColorId = c.item.colorId || c.colorId || 1;
        return;
      }
    }
    cv.activeSetGroupId = 0;
    cv.activeSetColorId = 1;
  }

  function renderCvMatchingSetBar() {
    const bar = $("cvMatchingSetBar");
    if (!bar) return;
    if (!cv.catalog || !cv.activeSetGroupId) {
      bar.classList.add("hidden");
      bar.innerHTML = "";
      return;
    }

    const parts = collectCvMatchingSet(cv.activeSetGroupId, cv.activeSetColorId);
    if (parts.length < 2) {
      bar.classList.add("hidden");
      bar.innerHTML = "";
      return;
    }

    bar.innerHTML = "";
    const left = document.createElement("div");
    left.className = "matching-set-left";
    const label = document.createElement("span");
    label.className = "matching-set-label";
    label.textContent = "Matching Set";
    left.appendChild(label);

    const chips = document.createElement("div");
    chips.className = "matching-set-chips";

    for (const p of parts) {
      const equipped = isCvItemSelected(p.item, p.tab);
      const chip = document.createElement("button");
      chip.type = "button";
      chip.className = "matching-set-chip" + (equipped ? " is-equipped" : "");
      chip.title = `${p.label}: ${p.item.name}${equipped ? " (Equipped)" : " - Click to equip"}`;

      if (p.item.thumb) {
        const img = document.createElement("img");
        img.className = "matching-set-thumb";
        img.alt = "";
        img.setAttribute("data-cv-thumb", p.item.thumb);
        img.src = costumeThumbUrl(p.item.thumb);
        img.addEventListener("error", () => scheduleThumbHydration(p.item.thumb, img));
        chip.appendChild(img);
      } else {
        const ph = document.createElement("div");
        ph.className = "matching-set-thumb";
        ph.textContent = p.label.slice(0, 1);
        chip.appendChild(ph);
      }

      const copy = document.createElement("div");
      copy.className = "matching-set-chip-copy";
      const partEl = document.createElement("span");
      partEl.className = "matching-set-part";
      partEl.textContent = equipped ? `${p.label} · Equipped` : p.label;
      const nameEl = document.createElement("span");
      nameEl.className = "matching-set-name";
      nameEl.textContent = p.item.name || p.item.assetName;
      copy.appendChild(partEl);
      copy.appendChild(nameEl);
      chip.appendChild(copy);

      chip.addEventListener("click", () => {
        equipItem(p.item, p.tab, true, false);
      });
      chips.appendChild(chip);
    }
    left.appendChild(chips);
    bar.appendChild(left);

    const bodyPart = parts.find((p) => p.tab === "body");
    const headParts = parts.filter((p) => p.tab === "head");
    const hairParts = parts.filter((p) => p.tab === "hair");
    const bodyOk = !bodyPart || isCvItemSelected(bodyPart.item, "body");
    const headOk = headParts.length === 0 || headParts.some((hp) => isCvItemSelected(hp.item, "head"));
    const hairOk = hairParts.length === 0 || hairParts.some((hp) => isCvItemSelected(hp.item, "hair"));
    const allEquipped = bodyOk && headOk && hairOk;

    const cta = document.createElement("button");
    cta.type = "button";
    cta.className = "btn btn-xs btn-primary matching-set-cta";
    cta.disabled = allEquipped;
    cta.textContent = allEquipped ? "Set Equipped" : "Equip Matching Set";
    cta.addEventListener("click", () => {
      if (bodyPart) equipItem(bodyPart.item, "body", false, false);
      if (hairParts.length > 0 && !hairParts.some((hp) => isCvItemSelected(hp.item, "hair"))) {
        equipItem(hairParts[0].item, "hair", false, false);
      }
      if (headParts.length > 0 && !headParts.some((hp) => isCvItemSelected(hp.item, "head"))) {
        equipItem(headParts[0].item, "head", false, false);
      }
      pushOutfitToUnity(false);
    });
    bar.appendChild(cta);
    bar.classList.remove("hidden");
  }

  function renderInlineVariantsAndSets() {
    renderCvMatchingSetBar();
    const bar = $("cvInlineStrip");
    if (!bar || !cv.catalog) return;
    bar.innerHTML = "";

    // Inline color variants for the active Body or Accessory (when >1 color exists)
    const activeTab = cv.tab === "head" ? "head" : "body";
    const srcList = cv.catalog[activeTab] || [];
    const activeAsset = activeTab === "body" ? cv.bodyName : cv.headName;
    const activeColorId = activeTab === "body" ? cv.bodyColorId : cv.headColorId;

    const activeItem = activeAsset ? srcList.find((it) => it.assetName === activeAsset) : null;
    const activeGroupKey = activeItem ? (activeItem.groupKey || activeItem.assetName) : activeAsset;
    const matchingVariants = activeGroupKey
      ? srcList
          .filter((it) => (it.groupKey || it.assetName) === activeGroupKey)
          .sort((a, b) => (a.colorId || 1) - (b.colorId || 1))
      : [];

    if (matchingVariants.length <= 1) {
      bar.classList.add("hidden");
      return;
    }
    bar.classList.remove("hidden");

    const lbl = document.createElement("span");
    lbl.className = "cv-strip-label";
    lbl.textContent = activeTab === "head" ? "ACC COLORS" : "COLORS";
    bar.appendChild(lbl);

    for (const v of matchingVariants) {
      const pill = document.createElement("button");
      pill.type = "button";
      const isSel = (v.colorId || 1) === (activeColorId || 1);
      pill.className = "cv-variant-pill" + (isSel ? " active" : "");
      const cname = (v.colorId || 1) <= 1 ? "OG" : (v.colorName && v.colorName !== "-" ? v.colorName : `C${v.colorId}`);
      pill.innerHTML = `${v.thumb ? `<img data-cv-thumb="${v.thumb}" src="${costumeThumbUrl(v.thumb)}" alt="" />` : ""}<span></span>`;
      pill.querySelector("span").textContent = cname;
      const vImg = pill.querySelector("img[data-cv-thumb]");
      if (vImg) vImg.addEventListener("error", () => scheduleThumbHydration(v.thumb, vImg));
      pill.addEventListener("click", () => equipItem(v, activeTab, true, true));
      bar.appendChild(pill);
    }
  }

  function updateTabCounts() {
    if (!cv.catalog) return;
    if ($("cvTabCntBody")) $("cvTabCntBody").textContent = String(groupItems(cv.catalog.body, cv.localOnly, "").length);
    if ($("cvTabCntHead")) $("cvTabCntHead").textContent = String(groupItems(cv.catalog.head, cv.localOnly, "").length);
    if ($("cvTabCntHair")) $("cvTabCntHair").textContent = String(groupItems(cv.catalog.hair, cv.localOnly, "").length);
  }

  function renderCostumeGrid() {
    const grid = $("cvGridScroll");
    if (!grid || !cv.catalog) return;
    grid.innerHTML = "";
    updateTabCounts();

    const groups = groupItems(cv.catalog[cv.tab] || [], cv.localOnly, cv.query);
    if (groups.length === 0) {
      grid.innerHTML = `<div class="cdn-note" style="grid-column:1/-1;padding:18px;">No matching items.</div>`;
      return;
    }

    const frag = document.createDocumentFragment();
    for (const g of groups) {
      const rep = g.variants[0];
      const isSelected = g.variants.some((v) => {
        if (cv.tab === "body") return v.assetName === cv.bodyName;
        if (cv.tab === "hair") return v.assetName === cv.faceName;
        return (v.assetName || "") === (cv.headName || "");
      });

      const card = document.createElement("button");
      card.type = "button";
      card.className = "cv-item-card" + (isSelected ? " active" : "");
      const varBadge = g.variants.length > 1 ? `<span class="cv-item-badge">${g.variants.length} col</span>` : "";
      const locBadge = rep.downloaded ? `<span class="cv-item-badge is-local">LOCAL</span>` : "";
      const thumbHtml = rep.thumb
        ? `<img loading="lazy" data-cv-thumb="${rep.thumb}" src="${costumeThumbUrl(rep.thumb)}" alt="" />`
        : `<span class="mono-muted" style="font-size:11px;">None</span>`;

      card.innerHTML = `
        <div class="cv-item-thumb-wrap">
          ${thumbHtml}
          ${locBadge}
          ${varBadge}
        </div>
        <div class="cv-item-name"></div>
      `;
      card.querySelector(".cv-item-name").textContent = g.baseName;
      const img = card.querySelector("img[data-cv-thumb]");
      if (img) {
        img.addEventListener("error", () => scheduleThumbHydration(rep.thumb, img));
      }

      card.addEventListener("click", () => {
        // Prefer matching current colorId if available, else OG variant
        const desiredColor = cv.tab === "body" ? cv.bodyColorId : cv.headColorId;
        const pick = g.variants.find((v) => (v.colorId || 1) === desiredColor) || rep;
        equipItem(pick, cv.tab, true);
      });
      frag.appendChild(card);
    }
    grid.appendChild(frag);
  }

  function setTab(tab) {
    cv.tab = tab;
    document.querySelectorAll("#cvTabGroup .seg").forEach((b) => {
      b.classList.toggle("active", b.dataset.cvTab === tab);
    });
    renderInlineVariantsAndSets();
    renderCostumeGrid();
  }

  function equipItem(it, tab, triggerLoad, updateAnchor = true) {
    if (!it) return;
    if (tab === "body") {
      cv.bodyName = it.assetName;
      cv.bodyDisplayName = it.name || it.assetName;
      cv.bodyThumb = it.thumb || "";
      cv.bodyColorId = it.colorId || 1;
      cv.bodyColorBundle = it.colorBundle || "";
    } else if (tab === "hair") {
      cv.faceName = it.assetName;
      cv.faceDisplayName = it.name || it.assetName;
      cv.faceThumb = it.thumb || "";
      // Clear incompatible hah: combined accessory if hairstyle changed
      if (cv.headName && cv.headName.startsWith("hah:") && cv.catalog) {
        const curH = (cv.catalog.head || []).find((h) => h.assetName === cv.headName);
        if (curH && curH.combinedRequiredFace && curH.combinedRequiredFace !== cv.faceName) {
          cv.headName = "";
          cv.headDisplayName = "None";
          cv.headThumb = "";
          cv.headColorId = 1;
          cv.headColorBundle = "";
        }
      }
    } else if (tab === "head") {
      cv.headName = it.assetName || "";
      cv.headDisplayName = it.assetName ? ((it.colorId || 1) > 1 ? `${it.name} (C${it.colorId})` : it.name) : "None";
      cv.headThumb = it.thumb || "";
      cv.headColorId = it.colorId || 1;
      cv.headColorBundle = it.colorBundle || "";
      // Auto-pair required hairstyle for head_and_hair-only accessories
      if (cv.headName.startsWith("hah:") && it.combinedRequiredFace && cv.catalog) {
        const reqHair = (cv.catalog.hair || []).find((h) => h.assetName === it.combinedRequiredFace);
        if (reqHair) {
          cv.faceName = reqHair.assetName;
          cv.faceDisplayName = reqHair.name || reqHair.assetName;
          cv.faceThumb = reqHair.thumb || "";
        }
      }
    }
    if (updateAnchor) {
      const gid = Number(it.groupId || 0);
      if (gid > 0 && collectCvMatchingSet(gid, it.colorId || 1).length >= 2) {
        cv.activeSetGroupId = gid;
        if (tab === "body" || tab === "head") {
          cv.activeSetColorId = it.colorId || 1;
        } else {
          const curBody = (cv.catalog && cv.catalog.body || []).find((b) => isCvItemSelected(b, "body"));
          cv.activeSetColorId = curBody && Number(curBody.groupId || 0) === gid ? (curBody.colorId || 1) : 1;
        }
      } else {
        cv.activeSetGroupId = 0;
      }
    }
    renderEquippedBar();
    renderInlineVariantsAndSets();
    renderCostumeGrid();
    if (triggerLoad) {
      pushOutfitToUnity(false);
    }
  }

  async function selectCharacter(cid, useBnw = false) {
    const ch = state.charById[cid];
    if (!ch) return;
    const charGen = ++cv.selectGen;
    cv.characterId = cid;
    if (cv.sourceFilter === "card") {
      cv.cardOwnerId = cid;
    }
    cv.bodyName = useBnw ? (ch.bnwBody || ch.defaultBody) : ch.defaultBody;
    cv.bodyDisplayName = useBnw ? "Brand New World" : "Default";
    cv.bodyThumb = useBnw ? (ch.bnwBodyThumb || ch.defaultBodyThumb) : ch.defaultBodyThumb;
    cv.bodyColorId = 1;
    cv.bodyColorBundle = "";
    cv.faceName = ch.defaultFace;
    cv.faceDisplayName = "Default";
    cv.faceThumb = ch.defaultFaceThumb;
    cv.headName = "";
    cv.headDisplayName = "None";
    cv.headThumb = "";
    cv.headColorId = 1;
    cv.headColorBundle = "";

    updateCharacterHeader();
    renderEquippedBar();

    const grid = $("cvGridScroll");
    if (grid) grid.innerHTML = `<div class="cdn-note" style="grid-column:1/-1;padding:18px;">Loading ${ch.name}'s wardrobe...</div>`;

    try {
      const res = await apiCall("get_char_costumes", cid, "", 0);
      if (charGen !== cv.selectGen) return;
      if (res && res.ok) {
        cv.catalog = res;
        // Hydrate real display names from catalog
        const bItem = (res.body || []).find((b) => b.assetName === cv.bodyName && (b.colorId || 1) === 1);
        if (bItem) {
          cv.bodyDisplayName = bItem.name || cv.bodyDisplayName;
          cv.bodyThumb = bItem.thumb || cv.bodyThumb;
        }
        const fItem = (res.hair || []).find((h) => h.assetName === cv.faceName);
        if (fItem) {
          cv.faceDisplayName = fItem.name || cv.faceDisplayName;
          cv.faceThumb = fItem.thumb || cv.faceThumb;
        }
        resolveInitialCvSetAnchor();
        renderEquippedBar();
        renderInlineVariantsAndSets();
        renderCvSourceControls();
        renderCostumeGrid();
      }
    } catch (err) {
      if (charGen !== cv.selectGen) return;
      if (grid) grid.innerHTML = `<div class="cdn-note" style="grid-column:1/-1;padding:18px;">Failed to load costumes: ${err}</div>`;
    }

    if (charGen !== cv.selectGen) return;
    await pushOutfitToUnity(true);
  }

  async function pushOutfitToUnity(playReaction = true) {
    const gen = ++cv.loadGen;
    cv.loadingOutfit = true;
    const statusEl = $("cvViewportStatus");
    if (statusEl) statusEl.textContent = "Loading 3D model...";

    try {
      const res = await apiCall("costume_viewer_load", {
        characterId: cv.characterId,
        bodyName: cv.bodyName,
        bodyColorBundle: cv.bodyColorBundle,
        faceName: cv.faceName,
        headName: cv.headName,
        headColorBundle: cv.headColorBundle,
        enableSpringBones: cv.enableSpringBones,
        playReaction: Boolean(playReaction),
        backdrop: cv.backdrop,
        cameraPreset: cv.cameraPreset,
        autoRotate: cv.autoRotate,
      });
      if (gen !== cv.loadGen) return;
      if (!res || !res.ok) {
        if (statusEl) statusEl.textContent = `Viewer error: ${(res && res.error) || "failed to start"}`;
        setProgress(0, `Costume Viewer error: ${(res && res.error) || "failed"}`);
        return;
      }
      if (statusEl) {
        statusEl.textContent = cv.docked
          ? "3D Viewport active — drag to orbit, right-drag to pan, scroll to zoom."
          : "3D Viewport popped out in separate window.";
      }
      await syncViewportVisibility(false);
      S.refreshCacheStats?.();
    } catch (err) {
      if (gen === cv.loadGen && statusEl) {
        statusEl.textContent = `Viewer error: ${err && err.message ? err.message : String(err)}`;
      }
    } finally {
      if (gen === cv.loadGen) cv.loadingOutfit = false;
    }
  }

  async function sendCam(cmd) {
    try {
      await apiCall("costume_viewer_camera", cmd);
    } catch {
      // ignore if viewer not running yet
    }
  }

  async function enterCostumeMode() {
    if (!state.characters || state.characters.length === 0) {
      return;
    }
    if (!cv.initialized || !cv.catalog) {
      cv.initialized = true;
      renderCharacterStrip();
      await selectCharacter(cv.characterId || 21, false);
    } else {
      await syncViewportVisibility(false);
    }
  }

  async function leaveCostumeMode() {
    await syncViewportVisibility(true);
  }

  function wireCostumeViewer() {
    $("btnPickCostume")?.addEventListener("click", () => S.setAppMode?.("costume", true));

    // Game-order tabs: Body -> Accessory -> Hairstyle
    document.querySelectorAll("#cvTabGroup .seg").forEach((btn) => {
      btn.addEventListener("click", () => setTab(btn.dataset.cvTab));
    });

    // Source filter: All / Card (with character owner picker) / Non-Card
    document.querySelectorAll("#cvSourceGroup .seg").forEach((btn) => {
      btn.addEventListener("click", () => {
        const nextSrc = btn.dataset.cvSource || "all";
        cv.sourceFilter = nextSrc;
        if (nextSrc === "card") {
          cv.cardOwnerId = cv.characterId || 0;
        }
        renderCvSourceControls();
        renderCostumeGrid();
      });
    });

    let searchT = 0;
    $("cvSearchInput")?.addEventListener("input", (ev) => {
      clearTimeout(searchT);
      searchT = setTimeout(() => {
        cv.query = ev.target.value || "";
        renderCostumeGrid();
      }, 90);
    });

    $("cvLocalOnly")?.addEventListener("change", (ev) => {
      cv.localOnly = Boolean(ev.target.checked);
      renderCostumeGrid();
    });

    $("btnCvRandomOutfit")?.addEventListener("click", () => {
      if (!cv.catalog) return;
      const bodies = cv.catalog.body || [];
      const hairs = cv.catalog.hair || [];
      const heads = (cv.catalog.head || []).filter((h) => h.assetName);
      if (bodies.length > 0) {
        const b = bodies[Math.floor(Math.random() * bodies.length)];
        equipItem(b, "body", false);
        const grpId = b.groupId || 0;
        const matchH = grpId ? heads.find((h) => h.groupId === grpId) : null;
        const matchHair = grpId ? hairs.find((h) => h.groupId === grpId) : null;
        if (matchHair) equipItem(matchHair, "hair", false);
        else if (hairs.length > 0) equipItem(hairs[Math.floor(Math.random() * hairs.length)], "hair", false);
        if (matchH) equipItem(matchH, "head", false);
        else equipItem({ assetName: "", name: "None", thumb: "", colorId: 1, colorBundle: "" }, "head", false);
        pushOutfitToUnity(false);
      }
    });
    $("btnCvDefaultOutfit")?.addEventListener("click", () => selectCharacter(cv.characterId, false));
    $("btnCvBnwOutfit")?.addEventListener("click", () => selectCharacter(cv.characterId, true));

    // Camera presets
    document.querySelectorAll("#cvCameraPresetGroup .seg").forEach((btn) => {
      btn.addEventListener("click", () => {
        cv.cameraPreset = btn.dataset.camPreset || "full";
        document.querySelectorAll("#cvCameraPresetGroup .seg").forEach((b) => b.classList.toggle("active", b === btn));
        sendCam({ preset: cv.cameraPreset });
      });
    });

    $("btnCvSpin")?.addEventListener("click", () => {
      cv.autoRotate = !cv.autoRotate;
      $("btnCvSpin").classList.toggle("active", cv.autoRotate);
      sendCam({ autoRotate: cv.autoRotate ? 1 : 0 });
    });

    $("btnCvReplayPose")?.addEventListener("click", () => {
      cv.motionPaused = false;
      $("btnCvPausePose")?.classList.remove("active");
      sendCam({ playReaction: true, motionPaused: 0 });
    });

    $("btnCvPausePose")?.addEventListener("click", () => {
      cv.motionPaused = !cv.motionPaused;
      $("btnCvPausePose").classList.toggle("active", cv.motionPaused);
      sendCam({ motionPaused: cv.motionPaused ? 1 : 0 });
    });

    $("btnCvSpring")?.addEventListener("click", () => {
      cv.enableSpringBones = !cv.enableSpringBones;
      $("btnCvSpring").classList.toggle("active", cv.enableSpringBones);
      sendCam({ enableSpringBones: cv.enableSpringBones ? 1 : 0 });
    });

    document.querySelectorAll("#cvBackdropSwatches .cv-swatch").forEach((btn) => {
      btn.addEventListener("click", () => {
        cv.backdrop = btn.dataset.backdrop || "light";
        document.querySelectorAll("#cvBackdropSwatches .cv-swatch").forEach((b) => b.classList.toggle("active", b === btn));
        sendCam({ backdrop: cv.backdrop });
      });
    });

    $("btnCvDockToggle")?.addEventListener("click", async () => {
      cv.docked = !cv.docked;
      $("btnCvDockToggle").textContent = cv.docked ? "Pop Out" : "Dock Left";
      const statusEl = $("cvViewportStatus");
      if (statusEl) {
        statusEl.textContent = cv.docked
          ? "3D Viewport active — drag to orbit, right-drag to pan, scroll to zoom."
          : "3D Viewport popped out in a separate resizable window — click 'Dock Left' to snap it back.";
      }
      await syncViewportVisibility(false);
    });

    $("btnCvOpenOut")?.addEventListener("click", async () => {
      await apiCall("open_output_folder");
    });

    $("btnCvSnapshot")?.addEventListener("click", async () => {
      const transparent = Boolean($("cvSnapTransparent")?.checked);
      try {
        const res = await apiCall("costume_viewer_snapshot", transparent);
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

    // Keep docked Win32 viewport locked to #costumeViewportHost on resize & modal open/close
    window.addEventListener("resize", () => {
      if (state.appMode === "costume") scheduleViewportSync();
    });
    document.addEventListener("visibilitychange", () => {
      if (state.appMode === "costume") syncViewportVisibility(document.hidden);
    });

    const host = $("costumeViewportHost");
    if (host && typeof ResizeObserver !== "undefined") {
      cv.resizeObs = new ResizeObserver(() => {
        if (state.appMode === "costume") scheduleViewportSync();
      });
      cv.resizeObs.observe(host);
    }

    // Observe blocking modals (Settings, Update, Mode Picker) so docked 3D viewport hides automatically underneath
    const modalObs = new MutationObserver(() => {
      if (state.appMode === "costume") syncViewportVisibility(false);
    });
    for (const id of ["modePickerModal", "settingsModal", "updateModal", "downloadModal", "presetModal", "costumeModal", "bulkDownloadModal"]) {
      const el = $(id);
      if (el) modalObs.observe(el, { attributes: true, attributeFilter: ["class"] });
    }
  }

  S.wireCostumeViewer = wireCostumeViewer;
  S.enterCostumeMode = enterCostumeMode;
  S.leaveCostumeMode = leaveCostumeMode;
  S.isCostumeLoading = () => cv.loadingOutfit;
  S.launchCostumeLive = async () => {
    if (cv.loadingOutfit) return;
    await pushOutfitToUnity(true);
  };
  S.onCacheClearedCostume = async () => {
    cv.catalog = null;
    cv.initialized = false;
    if ($("cvViewportStatus")) {
      $("cvViewportStatus").textContent = "3D Viewport stopped (cache cleared) — click Reload 3D Model or select an outfit.";
    }
    if (state.appMode === "costume") await enterCostumeMode();
  };
  S.refreshCostumeViewerCatalog = async (reload = true) => {
    cv.catalog = null;
    cv.initialized = false;
    if (reload && state.appMode === "costume") await enterCostumeMode();
  };
})();
