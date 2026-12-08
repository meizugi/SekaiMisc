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
    }
    updateSwapBanner();
    renderSlots();
  }

  async function onCharacterChanged(slotIdx, newCharId) {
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
    renderSlots();
    S.refreshAssetCheck();
  }

  function makeThumbButton(thumbName, tab, title, slotIdx, placeholder) {
    const btn = document.createElement("button");
    btn.type = "button";
    btn.className = "slot-thumb-btn";
    btn.title = `${title} (click to edit)`;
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
    btn.addEventListener("click", () => S.openCostumeModal(slotIdx, tab));
    return btn;
  }

  function renderSlots() {
    const grid = $("slotGrid");
    grid.innerHTML = "";
    let visible = 0;
    const frag = document.createDocumentFragment();

    for (let i = 0; i < state.slots.length; i++) {
      const s = state.slots[i];
      if (state.slotFilter === "main" && s.isInsertCharacter) continue;
      if (state.slotFilter === "insert" && !s.isInsertCharacter) continue;
      visible++;

      const ch = state.charById[s.characterId] || { name: `Char ${s.characterId}`, color: "#00aba1" };
      const card = document.createElement("div");
      card.className = "slot-card";
      card.style.borderLeftColor = ch.color || "#00aba1";
      if (state.swapSourceIdx === i) card.classList.add("swap-source");
      else if (state.swapSourceIdx !== null) card.classList.add("swap-target");

      const top = document.createElement("div");
      top.className = "slot-top";

      const pos = document.createElement("div");
      pos.className = "slot-pos";
      pos.innerHTML = `<span>POS ${String(i + 1).padStart(2, "0")}</span><span class="role-tag ${s.isInsertCharacter ? "role-insert" : "role-main"}">${s.isInsertCharacter ? "INSERT" : "MAIN"}</span>`;

      const btns = document.createElement("div");
      btns.className = "slot-btns";

      const btnSwap = document.createElement("button");
      btnSwap.type = "button";
      btnSwap.className = "btn btn-xs btn-ghost";
      btnSwap.textContent = state.swapSourceIdx === i ? "Cancel" : state.swapSourceIdx !== null ? "Swap Here" : "Swap";
      btnSwap.addEventListener("click", () => handleSwapClick(i));
      btns.appendChild(btnSwap);

      const btnOutfit = document.createElement("button");
      btnOutfit.type = "button";
      btnOutfit.className = "btn btn-xs btn-sky";
      btnOutfit.textContent = "Outfit";
      btnOutfit.addEventListener("click", () => S.openCostumeModal(i, "body"));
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
      csel.addEventListener("change", () => onCharacterChanged(i, parseInt(csel.value, 10)));
      visualRight.appendChild(csel);

      const thumbStrip = document.createElement("div");
      thumbStrip.className = "slot-thumb-strip";
      thumbStrip.appendChild(makeThumbButton(s.bodyThumb, "body", `Body: ${s.bodyDisplayName || s.bodyName}`, i, "BDY"));
      thumbStrip.appendChild(makeThumbButton(s.faceThumb, "hair", `Hair: ${s.faceDisplayName || s.faceName}`, i, "HAIR"));
      thumbStrip.appendChild(makeThumbButton(s.headThumb, "head", `Head: ${s.headDisplayName || "None"}`, i, "ACC"));
      visualRight.appendChild(thumbStrip);

      visual.appendChild(visualRight);
      card.appendChild(visual);

      // Compact text readout
      const rows = document.createElement("div");
      rows.className = "outfit-rows";
      const bodyText = `${s.bodyDisplayName || s.bodyName || "Default"}${s.bodyColorId > 1 ? ` (C${s.bodyColorId})` : ""}`;
      const hairText = s.faceDisplayName || s.faceName || "Default";
      const headText = s.headDisplayName || s.headName || "None";

      for (const [tab, label, val, tip] of [
        ["body", "Body", bodyText, s.bodyName || ""],
        ["hair", "Hair", hairText, s.faceName || ""],
        ["head", "Head", headText, s.headName || "None"],
      ]) {
        const rbtn = document.createElement("button");
        rbtn.type = "button";
        rbtn.className = "outfit-row";
        rbtn.title = `${label}: ${tip} (click to change)`;
        rbtn.innerHTML = `<span class="outfit-k">${label}</span><span class="outfit-v"></span>`;
        rbtn.querySelector(".outfit-v").textContent = val;
        rbtn.addEventListener("click", () => S.openCostumeModal(i, tab));
        rows.appendChild(rbtn);
      }
      card.appendChild(rows);
      frag.appendChild(card);
    }

    grid.appendChild(frag);
    $("slotVisibleCount").textContent = `${visible} of ${state.slots.length} positions`;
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
      renderSlots();
      S.refreshAssetCheck();
    });

    $("btnRandomCast").addEventListener("click", () => {
      for (let i = state.slots.length - 1; i > 0; i--) {
        const j = Math.floor(Math.random() * (i + 1));
        for (const f of SWAP_FIELDS) {
          const tmp = state.slots[i][f];
          state.slots[i][f] = state.slots[j][f];
          state.slots[j][f] = tmp;
        }
      }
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
  S.wireCast = wireCast;
})();
