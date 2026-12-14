(() => {
  const S = window.Studio;
  const { state, $, apiCall, fmtBytes, setProgress, setBusy } = S;

  let pendingAppUpdate = null;

  async function runCatalogRefresh() {
    if (state.busy) return;
    S.closeSettingsModal?.();
    const pill = $("btnCatalogUpdate");
    if (pill) pill.disabled = true;
    setBusy(true);
    try {
      const res = await apiCall("refresh_cdn_index");
      if (!res || !res.ok) {
        setProgress(0, `Error: ${(res && res.error) || "refresh failed"}`);
        if (pill) pill.disabled = false;
      } else {
        if (pill) {
          pill.classList.add("hidden");
          pill.disabled = false;
        }
        S.resetStoryCatalogState?.(false);
        S.resetVlState?.(false);
        S.refreshCostumeViewerCatalog?.(false);
        S.resetMysekaiState?.();
        await S.boot?.();
      }
    } catch (err) {
      setProgress(0, `Refresh error: ${err && err.message ? err.message : String(err)}`);
      if (pill) pill.disabled = false;
    } finally {
      setBusy(false);
    }
  }

  async function checkCatalogUpdateAsync() {
    const pill = $("btnCatalogUpdate");
    if (!pill) return;
    try {
      const res = await apiCall("check_catalog_update");
      if (res && res.ok && res.updateAvailable) {
        const verTag = res.remoteAssetVersion || res.remoteDataVersion || "new";
        pill.title = `New JP catalog available (${res.localAssetVersion || "local"} → ${verTag}) — click to refresh`;
        pill.classList.remove("hidden");
      } else {
        pill.classList.add("hidden");
      }
    } catch {
      // Offline or transient network error — keep silent on startup
    }
  }

  function openUpdateModal() {
    if (!pendingAppUpdate) return;
    const u = pendingAppUpdate;
    $("updModalVersion").textContent = u.playerRepairNeeded
      ? `v${u.currentVersion} (Unity player update)`
      : `v${u.currentVersion} → v${u.latestVersion}`;
    let kindLabel = "Full in-place update (includes Unity player)";
    if (u.updateKind === "app_patch") {
      kindLabel = "Quick app patch (keeps player & cache)";
    } else if (u.updateKind === "installer_then_patch") {
      kindLabel = "Unity player base + latest app patch (1-click in-place)";
    } else if (u.updateKind === "player_update_required") {
      kindLabel = u.error || "Full Unity player installer required on GitHub Releases";
    }
    $("updModalKindLabel").textContent = kindLabel;
    $("updModalSize").textContent = u.sizeBytes > 0 ? fmtBytes(u.sizeBytes) : "Ready";
    const notesEl = $("updModalNotes");
    if (notesEl) {
      if (u.releaseNotes) {
        notesEl.textContent = u.releaseNotes;
        notesEl.classList.remove("hidden");
      } else {
        notesEl.classList.add("hidden");
      }
    }
    const installBtn = $("btnConfirmAppUpdate");
    if (installBtn) {
      installBtn.disabled = state.busy;
      installBtn.textContent = u.canAutoInstall
        ? `Install & Restart${u.sizeBytes > 0 ? ` (${fmtBytes(u.sizeBytes)})` : ""}`
        : "Open Release on GitHub";
    }
    $("updateModal").classList.remove("hidden");
  }

  function closeUpdateModal() {
    const modal = $("updateModal");
    if (modal) modal.classList.add("hidden");
  }

  async function checkAppUpdateAsync(manual = false) {
    const pill = $("btnAppUpdate");
    const sumEl = $("settingsAppUpdateSummary");
    const checkBtn = $("btnCheckAppUpdate");
    if (manual && checkBtn) {
      checkBtn.disabled = true;
      checkBtn.textContent = "Checking...";
    }
    try {
      const res = await apiCall("check_app_update");
      if (res && res.ok && res.updateAvailable) {
        pendingAppUpdate = res;
        if (pill) {
          pill.textContent = res.playerRepairNeeded ? "Update Player" : `Update v${res.latestVersion}`;
          pill.classList.remove("hidden");
        }
        if (sumEl) {
          sumEl.textContent = res.playerRepairNeeded
            ? `Unity player update required for v${res.currentVersion}.`
            : `Update v${res.latestVersion} available (current: v${res.currentVersion}).`;
        }
        if (manual) {
          S.closeSettingsModal?.();
          openUpdateModal();
        }
      } else {
        pendingAppUpdate = null;
        if (pill) pill.classList.add("hidden");
        if (manual && sumEl) {
          sumEl.textContent =
            res && res.ok
              ? `Up to date (SekaiRender v${res.currentVersion || state.appVersion || "1.1.3"}).`
              : `Could not reach GitHub Releases (${(res && res.error) || "offline"}).`;
        }
      }
    } catch {
      if (manual && sumEl) sumEl.textContent = "Could not check GitHub Releases (offline).";
    } finally {
      if (manual && checkBtn) {
        checkBtn.disabled = false;
        checkBtn.textContent = "Check Updates";
      }
    }
  }

  function wireUpdater() {
    if ($("btnRefreshIndex")) $("btnRefreshIndex").addEventListener("click", runCatalogRefresh);
    if ($("btnCatalogUpdate")) $("btnCatalogUpdate").addEventListener("click", runCatalogRefresh);
    if ($("btnAppUpdate")) $("btnAppUpdate").addEventListener("click", openUpdateModal);
    if ($("btnCheckAppUpdate")) $("btnCheckAppUpdate").addEventListener("click", () => checkAppUpdateAsync(true));
    if ($("btnCloseUpdateModal")) $("btnCloseUpdateModal").addEventListener("click", closeUpdateModal);
    if ($("updateModalBackdrop")) $("updateModalBackdrop").addEventListener("click", closeUpdateModal);
    if ($("btnOpenReleasePage")) {
      $("btnOpenReleasePage").addEventListener("click", () => {
        if (pendingAppUpdate && pendingAppUpdate.releaseUrl) {
          apiCall("open_external_url", pendingAppUpdate.releaseUrl).catch(() => {});
        }
      });
    }
    if ($("btnConfirmAppUpdate")) {
      $("btnConfirmAppUpdate").addEventListener("click", async () => {
        if (!pendingAppUpdate || state.busy) return;
        if (!pendingAppUpdate.canAutoInstall) {
          if (pendingAppUpdate.releaseUrl) apiCall("open_external_url", pendingAppUpdate.releaseUrl).catch(() => {});
          closeUpdateModal();
          return;
        }
        closeUpdateModal();
        setBusy(true);
        try {
          const res = await apiCall("install_app_update", pendingAppUpdate);
          if (!res || !res.ok) {
            setProgress(0, `Update failed: ${(res && res.error) || "unknown error"}`);
            setBusy(false);
          } else {
            setProgress(100, "Installing update and restarting SekaiRender...");
          }
        } catch (err) {
          setProgress(0, `Update error: ${err && err.message ? err.message : String(err)}`);
          setBusy(false);
        }
      });
    }
  }

  S.checkCatalogUpdateAsync = checkCatalogUpdateAsync;
  S.checkAppUpdateAsync = checkAppUpdateAsync;
  S.wireUpdater = wireUpdater;
})();
