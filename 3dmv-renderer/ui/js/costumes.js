/* Costume Picker modal with visual outfit thumbnails & live equipped preview */

(() => {
  const S = window.Studio;
  const { state, $, apiCall, fmtBytes, charThumbUrl, costumeThumbUrl } = S;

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
        state.modalTab = tab;
        updateModalTabs();
        renderModalOutfitPreview();
        renderModalCostumeList();
      });
      wrap.appendChild(box);
    }
  }

  async function openCostumeModal(slotIdx, initialTab = "body") {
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
    $("modalSub").textContent = `Body type: ${ch.bodyType} · Click any thumbnail to equip`;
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
    const s = state.slots[state.modalSlotIdx];
    $("costumeList").innerHTML = `<div class="cdn-note">Loading costume previews...</div>`;
    const res = await apiCall("get_char_costumes", s.characterId, search, 180);
    if (!res.ok) return;
    state.modalCatalog = res;
    $("tabCntBody").textContent = String(res.totalBody ?? 0);
    $("tabCntHair").textContent = String(res.totalHair ?? 0);
    $("tabCntHead").textContent = String(res.totalHead ?? 0);
    renderModalCostumeList();
  }

  function renderModalCostumeList() {
    const listEl = $("costumeList");
    listEl.innerHTML = "";
    if (!state.modalCatalog || state.modalSlotIdx === null) return;
    const s = state.slots[state.modalSlotIdx];
    const localOnly = $("costumeLocalOnly").checked;
    let items = state.modalCatalog[state.modalTab] || [];
    if (localOnly) items = items.filter((it) => it.downloaded);

    if (items.length === 0) {
      listEl.innerHTML = `<div class="cdn-note">No matching costumes found.</div>`;
      return;
    }

    const frag = document.createDocumentFragment();
    for (const it of items) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "costume-item";

      let isSelected = false;
      if (state.modalTab === "body") {
        isSelected = s.bodyName === it.assetName && (s.bodyColorId || 1) === (it.colorId || 1);
      } else if (state.modalTab === "hair") {
        isSelected = s.faceName === it.assetName;
      } else if (state.modalTab === "head") {
        isSelected = (s.headName || "") === (it.assetName || "") && (s.headColorBundle || "") === (it.colorBundle || "");
      }
      if (isSelected) btn.classList.add("selected");

      const title = it.name + (it.colorName && it.colorName !== "-" && it.colorId > 1 ? ` / ${it.colorName}` : "");
      const statusHtml = it.downloaded
        ? `<span class="tag-local">LOCAL</span>`
        : `<span class="tag-cdn">CDN ${fmtBytes(it.size)}</span>`;

      const thumbHtml = it.thumb
        ? `<img class="costume-thumb" src="${costumeThumbUrl(it.thumb)}" alt="" loading="lazy" />`
        : `<div class="costume-thumb costume-thumb-empty">None</div>`;

      btn.innerHTML = `
        ${thumbHtml}
        <div class="costume-item-body">
          <div class="costume-item-title"></div>
          <div class="costume-item-meta"><span></span>${statusHtml}</div>
        </div>
      `;
      btn.querySelector(".costume-item-title").textContent = title;
      btn.querySelector(".costume-item-meta span").textContent = it.assetName || "none";
      btn.addEventListener("click", () => {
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
          s.headDisplayName = it.name;
          s.headThumb = it.thumb || "";
          s.headColorBundle = it.colorBundle || "";
        }
        renderModalOutfitPreview();
        renderModalCostumeList();
        S.renderSlots();
        S.refreshAssetCheck();
      });
      frag.appendChild(btn);
    }
    listEl.appendChild(frag);
  }

  function wireCostumes() {
    $("btnCloseModal").addEventListener("click", () => $("costumeModal").classList.add("hidden"));
    document.querySelector("#costumeModal .modal-backdrop").addEventListener("click", () => {
      $("costumeModal").classList.add("hidden");
    });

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
    $("costumeLocalOnly").addEventListener("change", renderModalCostumeList);
  }

  S.openCostumeModal = openCostumeModal;
  S.wireCostumes = wireCostumes;
})();
