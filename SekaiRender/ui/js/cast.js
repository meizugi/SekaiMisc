/* Center stage: Position & Cast Matrix with character portraits & costume previews */

(() => {
  const S = window.Studio;
  const { state, $, apiCall, setProgress, charThumbUrl, costumeThumbUrl } = S;

  const UNIT_ORDER = ["piapro", "light_sound", "idol", "street", "theme_park", "school_refusal"];
  const SWAP_FIELDS = [
    "characterId",
    "bodyType",
    "bodyName",
    "bodyDisplayName",
    "bodyThumb",
    "bodyColorId",
    "bodyColorBundle",
    "faceName",
    "faceDisplayName",
    "faceThumb",
    "headName",
    "headDisplayName",
    "headThumb",
    "headColorBundle",
  ];

  function isSyncInsertEnabled() {
    return state.settings.syncInsertCharacters !== false;
  }

  /**
   * Map each linked INSERT slot index -> its parent MAIN slot index using the MV's
   * original official cast (`state.officialSlots`), so links stay stable even after
   * the user swaps characters or puts duplicates in MAIN slots.
   * INSERT slots whose official character never appears in MAIN are left unmapped
   * so cameo/guest insert characters stay visible and editable.
   */
  function getInsertParentMap() {
    const src =
      state.officialSlots && state.officialSlots.length === state.slots.length
        ? state.officialSlots
        : state.slots;
    const mainsByChar = new Map();
    for (let i = 0; i < src.length; i++) {
      const s = src[i];
      if (!s || s.isInsertCharacter) continue;
      if (!mainsByChar.has(s.characterId)) mainsByChar.set(s.characterId, []);
      mainsByChar.get(s.characterId).push(i);
    }
    const parentMap = new Map();
    const seenByChar = new Map();
    for (let i = 0; i < src.length; i++) {
      const s = src[i];
      if (!s || !s.isInsertCharacter) continue;
      const mains = mainsByChar.get(s.characterId);
      if (!mains || mains.length === 0) continue;
      const k = seenByChar.get(s.characterId) || 0;
      seenByChar.set(s.characterId, k + 1);
      parentMap.set(i, mains[k % mains.length]);
    }
    return parentMap;
  }

  function isSlotLockedInsert(slotIdx, parentMap = null) {
    if (!isSyncInsertEnabled()) return false;
    const map = parentMap || getInsertParentMap();
    return map.has(slotIdx);
  }

  function syncLinkedInsertSlots(onlyMainIdx = null) {
    if (!isSyncInsertEnabled()) return false;
    const parentMap = getInsertParentMap();
    let changed = false;
    for (const [insIdx, mainIdx] of parentMap.entries()) {
      if (onlyMainIdx !== null && mainIdx !== onlyMainIdx) continue;
      const src = state.slots[mainIdx];
      const dst = state.slots[insIdx];
      if (!src || !dst) continue;
      for (const f of SWAP_FIELDS) {
        if (dst[f] !== src[f]) {
          dst[f] = src[f];
          changed = true;
        }
      }
    }
    return changed;
  }

  function onSyncInsertToggleChanged(enabled) {
    if (enabled) {
      const parentMap = getInsertParentMap();
      if (state.swapSourceIdx !== null && parentMap.has(state.swapSourceIdx)) {
        state.swapSourceIdx = null;
        updateSwapBanner();
      }
      if (state.modalSlotIdx !== null && parentMap.has(state.modalSlotIdx) && S.closeCostumeModal) {
        S.closeCostumeModal();
      }
      syncLinkedInsertSlots();
      renderSlots();
      S.refreshAssetCheck();
    } else {
      renderSlots();
    }
  }

  function buildGroupedCharacterSelect(selectedId) {
    const csel = document.createElement("select");
    csel.className = "select-field char-select";

    const byUnit = new Map();
    for (const c of state.characters) {
      if (!byUnit.has(c.unit)) byUnit.set(c.unit, []);
      byUnit.get(c.unit).push(c);
    }

    const ordered = [
      ...UNIT_ORDER.filter((u) => byUnit.has(u)),
      ...[...byUnit.keys()].filter((u) => !UNIT_ORDER.includes(u)),
    ];

    for (const u of ordered) {
      const chars = byUnit.get(u);
      const og = document.createElement("optgroup");
      og.label = chars[0].unitLabel || u;
      for (const c of chars) {
        const opt = document.createElement("option");
        opt.value = String(c.id);
        opt.textContent = `${String(c.id).padStart(2, "0")} ${c.name}`;
        og.appendChild(opt);
      }
      csel.appendChild(og);
    }
    csel.value = String(selectedId);
    return csel;
  }

  function updateSwapBanner() {
    const banner = $("swapBanner");
    if (state.swapSourceIdx === null) {
      banner.classList.add("hidden");
    } else {
      $("swapSourceLabel").textContent = `#${String(state.swapSourceIdx + 1).padStart(2, "0")}`;
      banner.classList.remove("hidden");
    }
  }

  function handleSwapClick(slotIdx) {
    if (isSlotLockedInsert(slotIdx)) return;
    if (state.swapSourceIdx === null) {
      state.swapSourceIdx = slotIdx;
    } else if (state.swapSourceIdx === slotIdx) {
      state.swapSourceIdx = null;
    } else {
      const a = state.slots[state.swapSourceIdx];
      const b = state.slots[slotIdx];
      for (const f of SWAP_FIELDS) {
        const tmp = a[f];
        a[f] = b[f];
        b[f] = tmp;
      }
      state.swapSourceIdx = null;
      syncLinkedInsertSlots();
      S.refreshAssetCheck();
    }
    updateSwapBanner();
    renderSlots();
  }

  async function onCharacterChanged(slotIdx, newCharId) {
    if (isSlotLockedInsert(slotIdx)) return;
    const ch = state.charById[newCharId];
    if (!ch) return;
    const s = state.slots[slotIdx];
    s.characterId = newCharId;
    s.bodyType = ch.bodyType;
    s.bodyColorId = 1;
    s.bodyColorBundle = "";
    s.headName = "";
    s.headDisplayName = "None";
    s.headThumb = "";
    s.headColorBundle = "";

    const def = await apiCall("resolve_char_defaults", newCharId, true).catch(() => null);
    if (def && def.ok) {
      s.bodyName = def.bodyName;
      s.bodyDisplayName = def.bodyDisplayName;
      s.bodyThumb = def.bodyThumb || "";
      s.faceName = def.faceName;
      s.faceDisplayName = def.faceDisplayName;
      s.faceThumb = def.faceThumb || "";
    } else {
      s.bodyName = ch.bnwBody || ch.defaultBody;
      s.bodyDisplayName = s.bodyName;
      s.bodyThumb = ch.bnwBodyThumb || ch.defaultBodyThumb || "";
      s.faceName = ch.defaultFace;
      s.faceDisplayName = ch.defaultFace;
      s.faceThumb = ch.defaultFaceThumb || "";
    }
    syncLinkedInsertSlots(slotIdx);
    renderSlots();
    S.refreshAssetCheck();
  }

  function makeThumbButton(thumbName, tab, title, slotIdx, placeholder, disabled = false) {
    const btn = document.createElement("button");
    btn.type = "button";
    btn.className = "slot-thumb-btn";
    btn.disabled = disabled;
    btn.title = disabled ? title : `${title} (click to edit)`;
    if (thumbName) {
      const img = document.createElement("img");
      img.src = costumeThumbUrl(thumbName);
      img.alt = title;
      img.loading = "lazy";
      img.onerror = () => {
        btn.innerHTML = `<span class="slot-thumb-empty">${placeholder}</span>`;
      };
      btn.appendChild(img);
    } else {
      btn.innerHTML = `<span class="slot-thumb-empty">${placeholder}</span>`;
    }
    if (!disabled) {
      btn.addEventListener("click", () => S.openCostumeModal(slotIdx, tab));
    }
    return btn;
  }

  function renderSlots() {
    const grid = $("slotGrid");
    grid.innerHTML = "";
    let visible = 0;
    let hiddenSynced = 0;
    const syncOn = isSyncInsertEnabled();
    const parentMap = getInsertParentMap();
    const frag = document.createDocumentFragment();

    for (let i = 0; i < state.slots.length; i++) {
      const s = state.slots[i];
      const parentMainIdx = parentMap.has(i) ? parentMap.get(i) : null;
      const isLocked = syncOn && parentMainIdx !== null;

      if (state.slotFilter === "main" && s.isInsertCharacter) continue;
      if (state.slotFilter === "insert" && !s.isInsertCharacter) continue;
      if (state.slotFilter === "all" && isLocked) {
        hiddenSynced++;
        continue;
      }
      visible++;

      const ch = state.charById[s.characterId] || { name: `Char ${s.characterId}`, color: "#00aba1" };
      const card = document.createElement("div");
      card.className = "slot-card";
      card.style.borderLeftColor = ch.color || "#00aba1";
      if (isLocked) {
        card.classList.add("is-synced-insert");
      } else if (state.swapSourceIdx === i) {
        card.classList.add("swap-source");
      } else if (state.swapSourceIdx !== null) {
        card.classList.add("swap-target");
      }

      const parentPosStr = parentMainIdx !== null ? String(parentMainIdx + 1).padStart(2, "0") : "";
      const lockTip = isLocked
        ? `Synced with POS ${parentPosStr} — turn off "Sync insert characters" in Settings to edit separately`
        : "";

      const top = document.createElement("div");
      top.className = "slot-top";

      const pos = document.createElement("div");
      pos.className = "slot-pos";
      const roleClass = s.isInsertCharacter
        ? isLocked
          ? "role-insert role-insert-synced"
          : "role-insert"
        : "role-main";
      const roleLabel = s.isInsertCharacter
        ? isLocked
          ? `INSERT · #${parentPosStr}`
          : "INSERT"
        : "MAIN";
      pos.innerHTML = `<span>POS ${String(i + 1).padStart(2, "0")}</span><span class="role-tag ${roleClass}"></span>`;
      const roleEl = pos.querySelector(".role-tag");
      roleEl.textContent = roleLabel;
      if (lockTip) roleEl.title = lockTip;

      const btns = document.createElement("div");
      btns.className = "slot-btns";

      const btnSwap = document.createElement("button");
      btnSwap.type = "button";
      btnSwap.className = "btn btn-xs btn-ghost";
      btnSwap.textContent = state.swapSourceIdx === i ? "Cancel" : state.swapSourceIdx !== null && !isLocked ? "Swap Here" : "Swap";
      btnSwap.disabled = isLocked;
      if (lockTip) btnSwap.title = lockTip;
      else btnSwap.addEventListener("click", () => handleSwapClick(i));
      btns.appendChild(btnSwap);

      const btnOutfit = document.createElement("button");
      btnOutfit.type = "button";
      btnOutfit.className = "btn btn-xs btn-sky";
      btnOutfit.textContent = "Outfit";
      btnOutfit.disabled = isLocked;
      if (lockTip) btnOutfit.title = lockTip;
      else btnOutfit.addEventListener("click", () => S.openCostumeModal(i, "body"));
      btns.appendChild(btnOutfit);

      top.appendChild(pos);
      top.appendChild(btns);
      card.appendChild(top);

      // Character portrait + selector + visual outfit thumbnails
      const visual = document.createElement("div");
      visual.className = "slot-visual";

      const portrait = document.createElement("img");
      portrait.className = "slot-portrait";
      portrait.src = charThumbUrl(s.characterId);
      portrait.alt = ch.name;
      portrait.loading = "lazy";
      portrait.style.borderColor = ch.color || "#00aba1";
      visual.appendChild(portrait);

      const visualRight = document.createElement("div");
      visualRight.className = "slot-visual-right";

      const csel = buildGroupedCharacterSelect(s.characterId);
      csel.disabled = isLocked;
      if (lockTip) csel.title = lockTip;
      else csel.addEventListener("change", () => onCharacterChanged(i, parseInt(csel.value, 10)));
      visualRight.appendChild(csel);

      const thumbStrip = document.createElement("div");
      thumbStrip.className = "slot-thumb-strip";
      thumbStrip.appendChild(makeThumbButton(s.bodyThumb, "body", lockTip || `Body: ${s.bodyDisplayName || s.bodyName}`, i, "BDY", isLocked));
      thumbStrip.appendChild(makeThumbButton(s.headThumb, "head", lockTip || `Accessory: ${s.headDisplayName || "None"}`, i, "ACC", isLocked));
      thumbStrip.appendChild(makeThumbButton(s.faceThumb, "hair", lockTip || `Hairstyle: ${s.faceDisplayName || s.faceName}`, i, "HAIR", isLocked));
      visualRight.appendChild(thumbStrip);

      visual.appendChild(visualRight);
      card.appendChild(visual);

      // Compact text readout
      const rows = document.createElement("div");
      rows.className = "outfit-rows";
      const bodyText = `${s.bodyDisplayName || s.bodyName || "Default"}${s.bodyColorId > 1 ? ` (C${s.bodyColorId})` : ""}`;
      const headText = s.headDisplayName || s.headName || "None";
      const hairText = s.faceDisplayName || s.faceName || "Default";

      for (const [tab, label, val, tip] of [
        ["body", "Body", bodyText, s.bodyName || ""],
        ["head", "Acc", headText, s.headName || "None"],
        ["hair", "Hair", hairText, s.faceName || ""],
      ]) {
        const rbtn = document.createElement("button");
        rbtn.type = "button";
        rbtn.className = "outfit-row";
        rbtn.disabled = isLocked;
        rbtn.title = lockTip || `${label}: ${tip} (click to change)`;
        rbtn.innerHTML = `<span class="outfit-k">${label}</span><span class="outfit-v"></span>`;
        rbtn.querySelector(".outfit-v").textContent = val;
        if (!isLocked) {
          rbtn.addEventListener("click", () => S.openCostumeModal(i, tab));
        }
        rows.appendChild(rbtn);
      }
      card.appendChild(rows);
      frag.appendChild(card);
    }

    grid.appendChild(frag);
    $("slotVisibleCount").textContent =
      hiddenSynced > 0
        ? `${visible} of ${state.slots.length} positions (${hiddenSynced} synced hidden)`
        : `${visible} of ${state.slots.length} positions`;
  }

  function renderPresetsDropdown(presets) {
    state.presets = presets || [];
    const sel = $("presetSelect");
    const prev = sel.value;
    sel.innerHTML = `<option value="">Presets (${state.presets.length})</option>`;
    for (const p of state.presets) {
      const opt = document.createElement("option");
      opt.value = p.name;
      opt.textContent = `${p.name} [${p.mvId}]`;
      sel.appendChild(opt);
    }
    if (prev && state.presets.some((p) => p.name === prev)) sel.value = prev;
  }

  function wireCast() {
    document.querySelectorAll("#slotFilterGroup .seg").forEach((btn) => {
      btn.addEventListener("click", () => {
        document.querySelectorAll("#slotFilterGroup .seg").forEach((b) => b.classList.remove("active"));
        btn.classList.add("active");
        state.slotFilter = btn.dataset.filter;
        renderSlots();
      });
    });

    $("btnCancelSwap").addEventListener("click", () => {
      state.swapSourceIdx = null;
      updateSwapBanner();
      renderSlots();
    });

    $("btnResetCast").addEventListener("click", () => {
      state.slots = JSON.parse(JSON.stringify(state.officialSlots));
      state.swapSourceIdx = null;
      updateSwapBanner();
      renderSlots();
      S.refreshAssetCheck();
    });

    $("btnApplyBnw").addEventListener("click", async () => {
      const uniqueIds = [...new Set(state.slots.map((s) => s.characterId))];
      const defaultsByChar = {};
      await Promise.all(
        uniqueIds.map(async (cid) => {
          const def = await apiCall("resolve_char_defaults", cid, true).catch(() => null);
          if (def && def.ok) defaultsByChar[cid] = def;
        })
      );
      for (const s of state.slots) {
        const ch = state.charById[s.characterId];
        if (!ch) continue;
        const def = defaultsByChar[s.characterId];
        s.bodyName = def ? def.bodyName : (ch.bnwBody || ch.defaultBody);
        s.bodyDisplayName = def ? def.bodyDisplayName : `${s.bodyName} (BNW)`;
        s.bodyThumb = def ? def.bodyThumb : (ch.bnwBodyThumb || "");
        s.bodyColorId = 1;
        s.bodyColorBundle = "";
        s.faceName = def ? def.faceName : ch.defaultFace;
        s.faceDisplayName = def ? def.faceDisplayName : ch.defaultFace;
        s.faceThumb = def ? def.faceThumb : (ch.defaultFaceThumb || "");
        s.headName = "";
        s.headDisplayName = "None";
        s.headThumb = "";
        s.headColorBundle = "";
      }
      syncLinkedInsertSlots();
      renderSlots();
      S.refreshAssetCheck();
    });

    $("btnRandomCast").addEventListener("click", () => {
      const parentMap = isSyncInsertEnabled() ? getInsertParentMap() : new Map();
      const editableIdxs = [];
      for (let i = 0; i < state.slots.length; i++) {
        if (!parentMap.has(i)) editableIdxs.push(i);
      }
      for (let k = editableIdxs.length - 1; k > 0; k--) {
        const r = Math.floor(Math.random() * (k + 1));
        const a = state.slots[editableIdxs[k]];
        const b = state.slots[editableIdxs[r]];
        for (const f of SWAP_FIELDS) {
          const tmp = a[f];
          a[f] = b[f];
          b[f] = tmp;
        }
      }
      syncLinkedInsertSlots();
      renderSlots();
      S.refreshAssetCheck();
    });

    $("presetSelect").addEventListener("change", async (e) => {
      const name = e.target.value;
      if (!name) return;
      const p = state.presets.find((x) => x.name === name);
      if (!p) return;
      if (!state.currentMv || state.currentMv.mvId !== p.mvId) await S.selectMv(p.mvId);
      state.slots = JSON.parse(JSON.stringify(p.slots));
      const thumbs = state.slots.flatMap((s) => [s.bodyThumb, s.faceThumb, s.headThumb]).filter(Boolean);
      if (thumbs.length > 0) await apiCall("ensure_thumbs", thumbs).catch(() => {});
      if (p.vocalAssetName) $("vocalSelect").value = p.vocalAssetName;
      renderSlots();
      await S.refreshAssetCheck();
      setProgress(100, `Loaded preset "${p.name}".`);
    });

    $("btnSavePreset").addEventListener("click", () => {
      if (!state.currentMv) return;
      $("presetNameInput").value = `${state.currentMv.title} (${state.currentMv.mvId})`;
      $("presetModal").classList.remove("hidden");
      $("presetNameInput").focus();
      $("presetNameInput").select();
    });

    $("btnClosePresetModal").addEventListener("click", () => $("presetModal").classList.add("hidden"));
    $("presetModalBackdrop").addEventListener("click", () => $("presetModal").classList.add("hidden"));

    $("btnConfirmSavePreset").addEventListener("click", async () => {
      const name = ($("presetNameInput").value || "").trim();
      if (!name || !state.currentMv) return;
      const res = await apiCall("save_preset", name, state.currentMv.mvId, $("vocalSelect").value || "", state.slots);
      if (res.ok) {
        renderPresetsDropdown(res.presets);
        $("presetSelect").value = name;
        $("presetModal").classList.add("hidden");
        setProgress(100, `Saved preset "${name}".`);
      }
    });

    $("btnDeletePreset").addEventListener("click", async () => {
      const name = $("presetSelect").value;
      if (!name) return;
      const res = await apiCall("delete_preset", name);
      if (res.ok) {
        renderPresetsDropdown(res.presets);
        setProgress(100, `Deleted preset "${name}".`);
      }
    });
  }

  S.renderSlots = renderSlots;
  S.updateSwapBanner = updateSwapBanner;
  S.renderPresetsDropdown = renderPresetsDropdown;
  S.isSlotLockedInsert = isSlotLockedInsert;
  S.syncLinkedInsertSlots = syncLinkedInsertSlots;
  S.onSyncInsertToggleChanged = onSyncInsertToggleChanged;
  S.wireCast = wireCast;
})();
