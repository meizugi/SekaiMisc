/* SekaiRender Story Reader Studio (Event, Unit, Card Side, Special Stories) */

(() => {
  const S = window.Studio;
  const { state, $, apiCall, fmtBytes, setProgress, setBusy } = S;

  let searchTimer = 0;

  async function loadStories(category = state.story.category, query = state.story.query) {
    state.story.category = category;
    state.story.query = query;
    const listEl = $("storyGroupList");
    if (listEl) listEl.innerHTML = `<div class="cdn-note">Loading JP story catalog...</div>`;
    try {
      const res = await apiCall("list_stories", category, query, 120);
      if (!res || !res.ok) {
        if (listEl) listEl.innerHTML = `<div class="cdn-note">Failed to load stories: ${(res && res.error) || "unknown error"}</div>`;
        return;
      }
      state.story.groups = res.stories || [];
      const counts = res.counts || {};
      for (const btn of document.querySelectorAll("#storyCatGroup .filter-pill")) {
        const c = btn.dataset.storyCat;
        btn.classList.toggle("active", c === category);
        const cntEl = btn.querySelector(".tab-cnt");
        if (cntEl && typeof counts[c] === "number") cntEl.textContent = String(counts[c]);
      }
      const cntBadge = $("storyGroupCount");
      if (cntBadge) cntBadge.textContent = String(state.story.groups.length);
      renderStoryGroups();
    } catch (err) {
      if (listEl) listEl.innerHTML = `<div class="cdn-note">Story catalog error: ${err && err.message ? err.message : String(err)}</div>`;
    }
  }

  function renderStoryGroups() {
    const listEl = $("storyGroupList");
    if (!listEl) return;
    listEl.innerHTML = "";
    const groups = state.story.groups || [];
    if (groups.length === 0) {
      listEl.innerHTML = `<div class="cdn-note">No matching stories found.</div>`;
      return;
    }
    const activeId = state.story.currentGroup ? state.story.currentGroup.id : "";
    for (const grp of groups) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "story-group-item" + (grp.id === activeId ? " active" : "");
      btn.innerHTML = `<span class="story-item-title"></span><span class="story-item-sub"></span>`;
      btn.querySelector(".story-item-title").textContent = grp.title || grp.id;
      btn.querySelector(".story-item-sub").textContent = grp.subtitle || "";
      btn.addEventListener("click", () => selectStoryGroup(grp));
      listEl.appendChild(btn);
    }
    if (!state.story.currentGroup && groups.length > 0) {
      selectStoryGroup(groups[0]);
    }
  }

  function selectStoryGroup(grp) {
    state.story.currentGroup = grp;
    for (const el of document.querySelectorAll("#storyGroupList .story-group-item")) {
      el.classList.toggle("active", el.querySelector(".story-item-title")?.textContent === (grp.title || grp.id));
    }
    const titleEl = $("storySelectedGroupTitle");
    if (titleEl) titleEl.textContent = grp.title || "Episodes";
    const outlineEl = $("storySelectedOutline");
    if (outlineEl) {
      if (grp.outline) {
        outlineEl.textContent = grp.outline;
        outlineEl.classList.remove("hidden");
      } else {
        outlineEl.classList.add("hidden");
      }
    }
    renderEpisodeList(grp.episodes || []);
  }

  function renderEpisodeList(episodes) {
    const epEl = $("storyEpisodeList");
    if (!epEl) return;
    epEl.innerHTML = "";
    const activeUid = state.story.currentEpisode ? state.story.currentEpisode.uid : "";
    for (const ep of episodes) {
      const btn = document.createElement("button");
      btn.type = "button";
      btn.className = "story-ep-item" + (ep.uid === activeUid ? " active" : "");
      btn.innerHTML = `<span class="story-item-title"></span><span class="story-item-sub"></span>`;
      const epPrefix = ep.episodeNo ? `Ep. ${String(ep.episodeNo).padStart(2, "0")} · ` : "";
      btn.querySelector(".story-item-title").textContent = `${epPrefix}${ep.title || ep.scenarioId}`;
      btn.querySelector(".story-item-sub").textContent = `${ep.scenarioId}${ep.voiceBundle ? " · Voiced" : ""}`;
      btn.addEventListener("click", () => selectEpisode(ep));
      epEl.appendChild(btn);
    }
    if (episodes.length > 0 && !episodes.some((e) => e.uid === activeUid)) {
      selectEpisode(episodes[0]);
    }
  }

  async function selectEpisode(ep) {
    state.story.currentEpisode = ep;
    state.story.lastPlan = null;
    for (const el of document.querySelectorAll("#storyEpisodeList .story-ep-item")) {
      el.classList.toggle("active", el.querySelector(".story-item-sub")?.textContent.startsWith(ep.scenarioId));
    }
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
        if (msg) msg.textContent = `${res.missingCount} bundles (${fmtBytes(res.missingBytes)}) will auto-download when you Read Live or Export MP4.`;
      }
      if (chips) {
        const parts = [
          `${res.talksCount || 0} lines`,
          `${(res.appearCharacters || []).length} Live2D models`,
        ];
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
    } finally {
      setBusy(false);
    }
  }

  function wireStory() {
    const pickStoryBtn = $("btnPickStory");
    if (pickStoryBtn) {
      pickStoryBtn.addEventListener("click", () => S.setAppMode?.("story", true));
    }

    for (const btn of document.querySelectorAll("#storyCatGroup .filter-pill")) {
      btn.addEventListener("click", () => {
        const cat = btn.dataset.storyCat || "event";
        state.story.currentGroup = null;
        loadStories(cat, $("storySearch")?.value || "");
      });
    }

    const searchInput = $("storySearch");
    if (searchInput) {
      searchInput.addEventListener("input", () => {
        clearTimeout(searchTimer);
        searchTimer = setTimeout(() => {
          state.story.currentGroup = null;
          loadStories(state.story.category, searchInput.value || "");
        }, 180);
      });
    }

    $("btnStoryExportMp4")?.addEventListener("click", exportStoryMp4);
    $("btnStoryOpenOut")?.addEventListener("click", async () => {
      await apiCall("open_output_folder");
      if (S.refreshRenders) S.refreshRenders(true);
    });
    $("btnStoryOpenSettings")?.addEventListener("click", () => S.openSettingsModal?.());
  }

  S.wireStory = wireStory;
  S.loadStories = loadStories;
  S.launchStoryLive = launchStoryLive;
  S.exportStoryMp4 = exportStoryMp4;
})();
