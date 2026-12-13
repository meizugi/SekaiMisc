using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Debug = UnityEngine.Debug;

public partial class StoryViewer
{
    private Canvas _uiCanvas;
    private Font _fontBody;
    private Font _fontBold;
    private TMP_FontAsset _tmpFontBody;
    private TMP_FontAsset _tmpFontBold;

    private Image _fadeOverlayImg;

    // Real Project SEKAI ScenarioTelop prefab + official Show/Hide clips (ac_scenario_telop_v2_01)
    private GameObject _telopRoot;
    private GameObject _telopAnimRoot;
    private CanvasGroup _telopGroup;
    private TMP_Text _telopTmpText;
    private AnimationClip _telopShowClip;
    private AnimationClip _telopHideClip;
    private RectTransform _telopBaseRect;
    private CanvasGroup _telopBaseGroup;
    private RectTransform _telopTextRect;
    private CanvasGroup _telopTextGroup;
    private float _telopShowDur = 1f / 3f;
    private float _telopHoldDur = 2.0f;
    private float _telopHideDur = 1f / 3f;

    // Centered FullScreenText narration overlay & SimpleSelectable choice overlay
    private GameObject _fullScreenTextRoot;
    private CanvasGroup _fullScreenTextGroup;
    private TMP_Text _fullScreenTextTmp;
    private GameObject _selectableRoot;
    private readonly List<GameObject> _selectableButtons = new List<GameObject>();

    // Real Project SEKAI TalkWindow prefab
    private GameObject _dialogueRoot;
    private RectTransform _dialogueRect;
    private Vector2 _dialogueBaseAnchoredPos = Vector2.zero;
    private GameObject _speakerBadgeGo;
    private TMP_Text _speakerTmp;
    private TMP_Text _speakerOutlineTmp;
    private TMP_Text _bodyTmp;
    private TMP_Text _bodyOutlineTmp;
    private GameObject _endSignGo;
    private RectTransform _endSignRect;
    private Vector2 _endSignBasePos;
    private float _nextArrowPhase;

    // Real Project SEKAI AutoSignal + Top-Right circular ••• MenuButton + official ScenarioMenu
    private GameObject _autoSignalGo;
    private TMP_Text _autoSignalTmp;
    private GameObject _skipSignalGo;
    private GameObject _hudControlsRoot;
    private GameObject _menuBtnRoot;
    private GameObject _menuBackdropGo;
    private GameObject _menuDrawerGo;
    private bool _menuDrawerOpen;
    private Image _menuAutoBg;
    private TMP_Text _menuAutoTxt;
    private Image _menuFastBg;
    private TMP_Text _menuFastTxt;
    private Image _menuSkipBg;
    private TMP_Text _menuSkipTxt;

    // Real Project SEKAI TalkLogWindowDialog + TalkLogWindowCell
    private GameObject _logModalRoot;
    private RectTransform _logContentContainer;
    private ScrollRect _logScrollRect;
    private GameObject _talkLogCellPrefab;
    private int _renderedLogCellCount;
    private bool _logOpen;
    private bool _uiHidden;

    private void SetupUiCanvas()
    {
        _fontBody = Resources.Load<Font>("font/fot-rodinntlgpro-db");
        _fontBold = Resources.Load<Font>("font/fot-rodinntlgpro-eb");
        if (_fontBody == null) _fontBody = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (_fontBold == null) _fontBold = _fontBody;

        _tmpFontBody = CreateDynamicTmpFont(_fontBody);
        _tmpFontBold = CreateDynamicTmpFont(_fontBold) ?? _tmpFontBody;

        if (!_renderMode && FindObjectOfType<EventSystem>() == null)
        {
            var esGo = new GameObject("StoryEventSystem");
            esGo.AddComponent<EventSystem>();
            esGo.AddComponent<StandaloneInputModule>();
        }

        var canvasGo = new GameObject("StoryUiCanvas");
        _uiCanvas = canvasGo.AddComponent<Canvas>();
        // ScreenSpaceCamera renders identically into both live window and headless MP4 RenderTexture
        _uiCanvas.renderMode = RenderMode.ScreenSpaceCamera;
        _uiCanvas.worldCamera = _cam;
        _uiCanvas.planeDistance = 1.0f;
        _uiCanvas.sortingOrder = 30000;

        // Exact Project SEKAI reference resolution & PPU (matches scenariostudio.prefab m_ReferencePixelsPerUnit: 1)
        var scaler = canvasGo.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
        scaler.matchWidthOrHeight = 1.0f;
        scaler.referencePixelsPerUnit = 1f;
        canvasGo.AddComponent<GraphicRaycaster>();

        // 1. Full-screen Fade Overlay
        _fadeOverlayImg = CreateUiPanel("FadeOverlay", canvasGo.transform, Color.black);
        StretchFull(_fadeOverlayImg.rectTransform);
        _fadeOverlayImg.raycastTarget = false;

        // 2. Official Project SEKAI TalkWindow prefab (Resources/scenario/prefabs/talkwindow.prefab)
        SetupOfficialTalkWindow(canvasGo.transform);

        // 3. Official Project SEKAI ScenarioTelop prefab (Resources/scenario/prefabs/scenariotelop.prefab)
        SetupOfficialTelop(canvasGo.transform);

        // 3b. FullScreenText narration & SimpleSelectable choice overlays
        SetupFullScreenAndSelectableOverlays(canvasGo.transform);

        // 4. Official Top-Right circular MenuButton (from screenlayerscenario.prefab) + collapsible drawer
        SetupOfficialMenuHud(canvasGo.transform);

        // 5. Talk Log Modal
        SetupTalkLogModal(canvasGo.transform);

        _uiHidden = _cfg.hideUi;
        if (_renderMode)
        {
            if (_hudControlsRoot != null) _hudControlsRoot.SetActive(false);
            if (_autoSignalGo != null) _autoSignalGo.SetActive(false);
            if (_skipSignalGo != null) _skipSignalGo.SetActive(false);
            if (_endSignGo != null) _endSignGo.SetActive(false);
        }
    }

    private static TMP_FontAsset CreateDynamicTmpFont(Font osFont)
    {
        if (osFont == null) return null;
        try
        {
            // Match official Project SEKAI FOT-RodinNTLGPro SDF spread ratio (5/35 == 10/70 == 14.29% of em)
            // at 2x glyph sampling resolution with a 2048x2048 dynamic atlas for full Japanese kanji coverage.
            var fa = TMP_FontAsset.CreateFontAsset(
                osFont,
                70,
                10,
                UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA,
                2048,
                2048
            );
            if (fa != null)
            {
                fa.atlasPopulationMode = AtlasPopulationMode.Dynamic;
                fa.isMultiAtlasTexturesEnabled = true;
            }
            return fa;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[StoryViewer] TMP_FontAsset.CreateFontAsset failed: {ex.Message}");
            return null;
        }
    }

    private void StripStubComponents(GameObject root)
    {
        if (root == null) return;
        // Destroy mobile-only gameplay/synchronizer scripts while preserving Images, CustomImages,
        // AtlasImages, GradientAlpha, CustomTextMesh (TMP_Text), RectTransforms, CanvasGroups!
        var mbs = root.GetComponentsInChildren<MonoBehaviour>(true);
        foreach (var mb in mbs)
        {
            if (mb == null) continue;
            string full = mb.GetType().FullName ?? "";
            if (full.StartsWith("UnityEngine.") || full.StartsWith("TMPro.")) continue;
            if (full == "Sekai.AtlasImage" || full == "Sekai.UI.CustomImage" ||
                full == "Sekai.UI.CustomTextMesh" || full == "UiEffect.GradientAlpha")
                continue;
            DestroyImmediate(mb);
        }
        foreach (var anim in root.GetComponentsInChildren<Animator>(true))
        {
            if (anim != null) anim.enabled = false;
        }
    }

    private void ApplyJapaneseTmpFont(TMP_Text tmp, bool bold, bool isOutline)
    {
        if (tmp == null) return;
        var fa = bold ? _tmpFontBold : _tmpFontBody;
        if (fa != null)
        {
            tmp.font = fa;
            if (fa.material != null)
            {
                var mat = new Material(fa.material);
                if (isOutline)
                {
                    // Exact Project SEKAI NameOutline / WordsOutline shader & parameters
                    // (Assets/Resources/font/scenario/fot-rodinntlgpro-*_scenario_outline.mat):
                    // _FaceDilate=0.5, _OutlineWidth=0.5, _OutlineSoftness=0, _OutlineColor=#444466 @ 60% alpha.
                    // Official 35pt/5px atlas has _GradientScale=6, _ScaleRatioA=0.7017544 -> outward reach = 6.015% of em.
                    // At 70pt/10px (_GradientScale=11), _ScaleRatioA=0.76555 matches that exact 6.015% outward reach 1:1.
                    var strokeCol = new Color(0.26666668f, 0.26666668f, 0.4f, 0.6f);
                    Shader sekaiOutlineShader = Resources.Load<Shader>("font/scenario/tmp_scenario_distancefield_outline")
                        ?? Shader.Find("Sekai/TextMeshPro/Mobile/Distance Field");
                    if (sekaiOutlineShader != null)
                    {
                        mat.shader = sekaiOutlineShader;
                        mat.SetColor(ShaderUtilities.ID_FaceColor, Color.white);
                    }
                    else
                    {
                        mat.SetColor(ShaderUtilities.ID_FaceColor, strokeCol);
                    }
                    mat.SetColor(ShaderUtilities.ID_OutlineColor, strokeCol);
                    mat.SetFloat(ShaderUtilities.ID_FaceDilate, 0.5f);
                    mat.SetFloat(ShaderUtilities.ID_OutlineWidth, 0.5f);
                    mat.SetFloat(ShaderUtilities.ID_OutlineSoftness, 0.0f);
                    mat.SetFloat(ShaderUtilities.ID_GradientScale, 11f);
                    mat.SetFloat("_ScaleRatioA", 0.76555f);
                    mat.SetFloat(ShaderUtilities.ID_WeightNormal, 0f);
                    mat.SetFloat(ShaderUtilities.ID_WeightBold, 0.75f);
                    mat.EnableKeyword("OUTLINE_ON");
                    tmp.color = Color.white;
                }
                else
                {
                    // Front foreground layer: pure crisp white with no inward outline bleed
                    mat.SetColor(ShaderUtilities.ID_FaceColor, Color.white);
                    mat.SetFloat(ShaderUtilities.ID_FaceDilate, 0f);
                    mat.SetFloat(ShaderUtilities.ID_OutlineWidth, 0f);
                    mat.DisableKeyword("OUTLINE_ON");
                }
                tmp.fontMaterial = mat;
            }
        }
        tmp.raycastTarget = false;
    }

    private GameObject InstantiateStripped(GameObject prefab, Transform parent, string name)
    {
        // Instantiate under an inactive parent so stripped mobile scripts never execute Awake()
        var hold = new GameObject("_StripHold");
        hold.SetActive(false);
        GameObject inst = Instantiate(prefab, hold.transform, false);
        inst.name = name;
        StripStubComponents(inst);
        inst.transform.SetParent(parent, false);
        Destroy(hold);
        return inst;
    }

    private void SetupOfficialTalkWindow(Transform canvasParent)
    {
        var prefab = Resources.Load<GameObject>("scenario/prefabs/talkwindow");
        if (prefab == null)
        {
            Debug.LogError("[StoryViewer] Official prefab missing: scenario/prefabs/talkwindow");
            return;
        }

        GameObject inst = InstantiateStripped(prefab, canvasParent, "OfficialTalkWindow");
        inst.SetActive(true);

        _dialogueRoot = inst;
        _dialogueRect = inst.GetComponent<RectTransform>();
        if (_dialogueRect != null)
        {
            StretchFull(_dialogueRect);
            _dialogueBaseAnchoredPos = _dialogueRect.anchoredPosition;
        }

        // Disable full-screen ClickArea raycast so our HandleLiveInput handles clicks cleanly
        Transform clickArea = FindDeepChild(inst.transform, "ClickArea");
        if (clickArea != null) clickArea.gameObject.SetActive(false);

        Transform nameTr = FindDeepChild(inst.transform, "Name");
        Transform nameOutTr = FindDeepChild(inst.transform, "NameOutline");
        Transform nameBgTr = FindDeepChild(inst.transform, "NameBackground");
        Transform wordsTr = FindDeepChild(inst.transform, "Words");
        Transform wordsOutTr = FindDeepChild(inst.transform, "WordsOutline");
        Transform autoSigTr = FindDeepChild(inst.transform, "AutoSignal");
        Transform autoTxtTr = FindDeepChild(inst.transform, "AutoSignalText");
        Transform skipTxtTr = FindDeepChild(inst.transform, "SkipSignalText");
        Transform endSignTr = FindDeepChild(inst.transform, "EndSign");

        _speakerTmp = nameTr != null ? nameTr.GetComponent<TMP_Text>() : null;
        _speakerOutlineTmp = nameOutTr != null ? nameOutTr.GetComponent<TMP_Text>() : null;
        _bodyTmp = wordsTr != null ? wordsTr.GetComponent<TMP_Text>() : null;
        _bodyOutlineTmp = wordsOutTr != null ? wordsOutTr.GetComponent<TMP_Text>() : null;
        _speakerBadgeGo = nameBgTr != null ? nameBgTr.gameObject : (nameTr != null ? nameTr.gameObject : null);

        ApplyJapaneseTmpFont(_speakerTmp, bold: true, isOutline: false);
        ApplyJapaneseTmpFont(_speakerOutlineTmp, bold: true, isOutline: true);
        ApplyJapaneseTmpFont(_bodyTmp, bold: false, isOutline: false);
        ApplyJapaneseTmpFont(_bodyOutlineTmp, bold: false, isOutline: true);

        if (_bodyTmp != null)
        {
            _bodyTmp.enableWordWrapping = true;
            _bodyTmp.overflowMode = TextOverflowModes.Overflow;
        }
        if (_bodyOutlineTmp != null)
        {
            _bodyOutlineTmp.enableWordWrapping = true;
            _bodyOutlineTmp.overflowMode = TextOverflowModes.Overflow;
        }

        if (autoSigTr != null)
        {
            _autoSignalGo = autoSigTr.gameObject;
            _autoSignalTmp = autoTxtTr != null ? autoTxtTr.GetComponent<TMP_Text>() : null;
            ApplyJapaneseTmpFont(_autoSignalTmp, bold: true, isOutline: false);
            if (_autoSignalTmp != null) _autoSignalTmp.text = "AUTO";
            var autoBg = autoSigTr.GetComponentInChildren<Graphic>(true);
            var btn = _autoSignalGo.GetComponent<Button>() ?? _autoSignalGo.AddComponent<Button>();
            if (autoBg != null)
            {
                autoBg.raycastTarget = true;
                btn.targetGraphic = autoBg;
            }
            btn.onClick.AddListener(ToggleAuto);
        }

        if (skipTxtTr != null)
        {
            _skipSignalGo = skipTxtTr.gameObject;
            _skipSignalGo.SetActive(false);
        }

        if (endSignTr != null)
        {
            _endSignGo = endSignTr.gameObject;
            _endSignRect = endSignTr.GetComponent<RectTransform>();
            if (_endSignRect != null) _endSignBasePos = _endSignRect.anchoredPosition;
            _endSignGo.SetActive(false);
        }

        Debug.Log($"[StoryViewer] Instantiated official TalkWindow prefab (name={_speakerTmp != null}, words={_bodyTmp != null}, auto={_autoSignalGo != null}, endSign={_endSignGo != null})");
    }

    private void SetupOfficialTelop(Transform canvasParent)
    {
        var prefab = Resources.Load<GameObject>("scenario/prefabs/scenariotelop");
        if (prefab == null)
        {
            Debug.LogError("[StoryViewer] Official prefab missing: scenario/prefabs/scenariotelop");
            return;
        }

        GameObject inst = InstantiateStripped(prefab, canvasParent, "OfficialScenarioTelop");

        _telopRoot = inst;
        _telopGroup = inst.GetComponent<CanvasGroup>() ?? inst.AddComponent<CanvasGroup>();
        _telopGroup.alpha = 1f;
        _telopGroup.blocksRaycasts = false;

        var rt = inst.GetComponent<RectTransform>();
        if (rt != null) StretchFull(rt);

        // Extract official Show (clip_scenario_telop_v2_01) and Hide (clip_scenario_telop_v2_02)
        // clips from anim_root's AnimatorController (kept disabled so SampleAnimation drives them deterministically).
        Transform animRootTr = FindDeepChild(inst.transform, "anim_root");
        _telopAnimRoot = animRootTr != null ? animRootTr.gameObject : inst;
        var telopAnim = _telopAnimRoot.GetComponent<Animator>();
        if (telopAnim != null && telopAnim.runtimeAnimatorController != null)
        {
            foreach (var clip in telopAnim.runtimeAnimatorController.animationClips)
            {
                if (clip == null) continue;
                if (clip.name.IndexOf("01", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    clip.name.IndexOf("start", StringComparison.OrdinalIgnoreCase) >= 0)
                    _telopShowClip = clip;
                else if (clip.name.IndexOf("02", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         clip.name.IndexOf("end", StringComparison.OrdinalIgnoreCase) >= 0)
                    _telopHideClip = clip;
            }
        }
        if (_telopShowClip == null)
            _telopShowClip = Resources.Load<AnimationClip>("scenario/animations/clip_scenario_telop_v2_01");
        if (_telopHideClip == null)
            _telopHideClip = Resources.Load<AnimationClip>("scenario/animations/clip_scenario_telop_v2_02");

        Transform baseTr = FindDeepChild(_telopAnimRoot.transform, "Base");
        if (baseTr != null)
        {
            _telopBaseRect = baseTr.GetComponent<RectTransform>();
            _telopBaseGroup = baseTr.GetComponent<CanvasGroup>();
        }

        Transform tap = FindDeepChild(inst.transform, "TapArea");
        if (tap != null) tap.gameObject.SetActive(false);

        Transform txtTr = FindDeepChild(inst.transform, "Text");
        if (txtTr != null)
        {
            _telopTextRect = txtTr.GetComponent<RectTransform>();
            _telopTextGroup = txtTr.GetComponent<CanvasGroup>();
        }
        _telopTmpText = txtTr != null ? txtTr.GetComponent<TMP_Text>() : inst.GetComponentInChildren<TMP_Text>(true);
        ApplyJapaneseTmpFont(_telopTmpText, bold: false, isOutline: false);
        if (_telopTmpText != null) _telopTmpText.text = "";

        // Ensure all telop base images are non-raycast and visible
        foreach (var img in inst.GetComponentsInChildren<Graphic>(true))
            img.raycastTarget = false;

        _telopRoot.SetActive(false);
        Debug.Log($"[StoryViewer] Instantiated official ScenarioTelop prefab (text={_telopTmpText != null}, showClip={_telopShowClip != null}, hideClip={_telopHideClip != null})");
    }

    private void ApplyMenuTmpFont(TMP_Text tmp, bool bold)
    {
        if (tmp == null) return;
        var fa = bold ? _tmpFontBold : _tmpFontBody;
        if (fa != null)
        {
            tmp.font = fa;
            if (fa.material != null)
            {
                var mat = new Material(fa.material);
                mat.SetColor(ShaderUtilities.ID_FaceColor, Color.white);
                mat.SetFloat(ShaderUtilities.ID_FaceDilate, 0f);
                mat.SetFloat(ShaderUtilities.ID_OutlineWidth, 0f);
                mat.DisableKeyword("OUTLINE_ON");
                tmp.fontMaterial = mat;
            }
        }
        tmp.raycastTarget = false;
    }

    private static Button WireOfficialButton(Transform tr, Action onClick, out Image bgImg, out TMP_Text labelTmp)
    {
        bgImg = null;
        labelTmp = null;
        if (tr == null) return null;

        Transform btnImgTr = FindDeepChild(tr, "ButtonImage");
        if (btnImgTr != null) bgImg = btnImgTr.GetComponent<Image>();
        if (bgImg == null) bgImg = tr.GetComponent<Image>() ?? tr.GetComponentInChildren<Image>(true);

        Transform txtTr = FindDeepChild(tr, "Text");
        if (txtTr != null) labelTmp = txtTr.GetComponent<TMP_Text>();

        Graphic targetG = bgImg != null ? (Graphic)bgImg : tr.GetComponentInChildren<Graphic>(true);
        var btn = tr.gameObject.GetComponent<Button>() ?? tr.gameObject.AddComponent<Button>();
        if (targetG != null)
        {
            targetG.raycastTarget = true;
            btn.targetGraphic = targetG;
        }
        btn.onClick.RemoveAllListeners();
        if (onClick != null)
            btn.onClick.AddListener(() => onClick());
        return btn;
    }

    private void SetupOfficialMenuHud(Transform canvasParent)
    {
        var hudGo = new GameObject("LiveHudControls");
        hudGo.transform.SetParent(canvasParent, false);
        _hudControlsRoot = hudGo;
        var hudRt = hudGo.AddComponent<RectTransform>();
        StretchFull(hudRt);

        var screenPrefab = Resources.Load<GameObject>("screen/prefabs/screenlayerscenario");

        // 1. Official top-right circular white ••• MenuButton
        bool clonedOfficialBtn = false;
        if (screenPrefab != null)
        {
            Transform rightTop = FindDeepChild(screenPrefab.transform, "RightTop");
            if (rightTop != null)
            {
                GameObject rtClone = InstantiateStripped(rightTop.gameObject, hudGo.transform, "OfficialRightTopMenu");
                rtClone.SetActive(true);
                _menuBtnRoot = rtClone;
                Transform menuBtnTr = FindDeepChild(rtClone.transform, "UIPartsMenuButton") ?? rtClone.transform;
                var targetG = menuBtnTr.GetComponentInChildren<Graphic>(true);
                var btn = menuBtnTr.gameObject.GetComponent<Button>() ?? menuBtnTr.gameObject.AddComponent<Button>();
                if (targetG != null)
                {
                    targetG.raycastTarget = true;
                    btn.targetGraphic = targetG;
                }
                btn.onClick.AddListener(ToggleMenuDrawer);
                clonedOfficialBtn = true;
            }
        }

        if (!clonedOfficialBtn)
        {
            var fallback = CreateUiPanel("FallbackMenuBtn", hudGo.transform, Color.white);
            fallback.rectTransform.anchorMin = new Vector2(1f, 1f);
            fallback.rectTransform.anchorMax = new Vector2(1f, 1f);
            fallback.rectTransform.pivot = new Vector2(1f, 1f);
            fallback.rectTransform.anchoredPosition = new Vector2(-34f, -26f);
            fallback.rectTransform.sizeDelta = new Vector2(66f, 66f);
            var btn = fallback.gameObject.AddComponent<Button>();
            btn.targetGraphic = fallback;
            btn.onClick.AddListener(ToggleMenuDrawer);
            var dots = CreateUiText("Dots", fallback.transform, "•••", _fontBold, 26, TextAnchor.MiddleCenter, new Color(0.24f, 0.27f, 0.36f, 1f));
            StretchFull(dots.rectTransform);
        }

        // 2. Full-screen transparent backdrop to dismiss ScenarioMenu when clicking outside
        var backdropImg = CreateUiPanel("ScenarioMenuBackdrop", hudGo.transform, new Color(0f, 0f, 0f, 0.001f));
        StretchFull(backdropImg.rectTransform);
        var backdropBtn = backdropImg.gameObject.AddComponent<Button>();
        backdropBtn.transition = Selectable.Transition.None;
        backdropBtn.targetGraphic = backdropImg;
        backdropBtn.onClick.AddListener(CloseMenuDrawer);
        _menuBackdropGo = backdropImg.gameObject;
        _menuBackdropGo.SetActive(false);

        // 3. Official Project SEKAI ScenarioMenu panel from screenlayerscenario.prefab
        Transform officialMenuSrc = screenPrefab != null ? FindDeepChild(screenPrefab.transform, "ScenarioMenu") : null;
        if (officialMenuSrc != null)
        {
            GameObject menuInst = InstantiateStripped(officialMenuSrc.gameObject, hudGo.transform, "OfficialScenarioMenu");
            _menuDrawerGo = menuInst;

            var mRt = menuInst.GetComponent<RectTransform>();
            if (mRt != null)
            {
                mRt.anchorMin = new Vector2(1f, 0f);
                mRt.anchorMax = new Vector2(1f, 1f);
                mRt.pivot = new Vector2(1f, 0.5f);
                mRt.anchoredPosition = Vector2.zero;
                mRt.sizeDelta = new Vector2(392f, 0f);
            }

            // Apply official Japanese bold font to all menu labels while preserving their #444466 fontColor
            foreach (var tmp in menuInst.GetComponentsInChildren<TMP_Text>(true))
                ApplyMenuTmpFont(tmp, bold: true);

            // Disable FrontGlowCover raycasts so clicks hit the buttons cleanly
            foreach (var g in menuInst.GetComponentsInChildren<Graphic>(true))
            {
                if (g.name.IndexOf("Glow", StringComparison.OrdinalIgnoreCase) >= 0)
                    g.raycastTarget = false;
            }

            // Wire Close (✕)
            Transform closeTr = FindDeepChild(menuInst.transform, "UIPartsCloseButton");
            WireOfficialButton(closeTr, CloseMenuDrawer, out _, out _);

            // Wire Auto (オート)
            WireOfficialButton(FindDeepChild(menuInst.transform, "Auto"), () => { ToggleAuto(); CloseMenuDrawer(); }, out _menuAutoBg, out _menuAutoTxt);

            // Wire Fast (早送り)
            WireOfficialButton(FindDeepChild(menuInst.transform, "Fast"), () => { ToggleFastForward(); CloseMenuDrawer(); }, out _menuFastBg, out _menuFastTxt);

            // Wire Skip (スキップ)
            WireOfficialButton(FindDeepChild(menuInst.transform, "Skip"), () => { ToggleSkip(); CloseMenuDrawer(); }, out _menuSkipBg, out _menuSkipTxt);

            // Wire Log (ログ)
            WireOfficialButton(FindDeepChild(menuInst.transform, "Log"), () => { CloseMenuDrawer(); ToggleLogModal(); }, out _, out _);

            // Wire Visible / Hide UI (非表示)
            WireOfficialButton(FindDeepChild(menuInst.transform, "Visible"), () => { CloseMenuDrawer(); ToggleHideUi(); }, out _, out _);

            // Dim offline-only BookMark / Consecutive covers cleanly
            foreach (string dimName in new[] { "BookMark", "Consecutive" })
            {
                Transform t = FindDeepChild(menuInst.transform, dimName);
                if (t != null)
                {
                    Transform cov = FindDeepChild(t, "Cover");
                    if (cov != null) cov.gameObject.SetActive(true);
                }
            }

            menuInst.SetActive(false);
            Debug.Log("[StoryViewer] Cloned official ScenarioMenu from screenlayerscenario.prefab");
        }
    }

    private void SetupTalkLogModal(Transform canvasParent)
    {
        _talkLogCellPrefab = Resources.Load<GameObject>("scenario/prefabs/talklogwindowcell");
        var dialogPrefab = Resources.Load<GameObject>("dialog/talklogwindowdialog");
        if (dialogPrefab == null)
        {
            Debug.LogWarning("[StoryViewer] Official prefab missing: dialog/talklogwindowdialog");
            return;
        }

        GameObject inst = InstantiateStripped(dialogPrefab, canvasParent, "OfficialTalkLogDialog");
        _logModalRoot = inst;
        var rootRt = inst.GetComponent<RectTransform>();
        if (rootRt != null) StretchFull(rootRt);

        // Wire CloseArea and UIPartsCloseButton
        Transform closeArea = FindDeepChild(inst.transform, "CloseArea");
        if (closeArea != null)
        {
            var g = closeArea.GetComponent<Graphic>();
            var btn = closeArea.gameObject.GetComponent<Button>() ?? closeArea.gameObject.AddComponent<Button>();
            btn.transition = Selectable.Transition.None;
            if (g != null) { g.raycastTarget = true; btn.targetGraphic = g; }
            btn.onClick.AddListener(ToggleLogModal);
        }
        WireOfficialButton(FindDeepChild(inst.transform, "UIPartsCloseButton"), ToggleLogModal, out _, out _);

        // Configure ScrollRect + Content layout on official ListView
        Transform listViewTr = FindDeepChild(inst.transform, "ListView");
        Transform viewportTr = listViewTr != null ? FindDeepChild(listViewTr, "Viewport") : FindDeepChild(inst.transform, "Viewport");
        Transform contentTr = viewportTr != null ? FindDeepChild(viewportTr, "Content") : null;
        Transform sbTr = listViewTr != null ? FindDeepChild(listViewTr, "ScrollbarVertical") : null;

        if (listViewTr != null && contentTr != null)
        {
            if (viewportTr != null && viewportTr.GetComponent<RectMask2D>() == null)
                viewportTr.gameObject.AddComponent<RectMask2D>();
            _logContentContainer = contentTr.GetComponent<RectTransform>();
            var vlg = contentTr.gameObject.GetComponent<VerticalLayoutGroup>() ?? contentTr.gameObject.AddComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(0, 0, 28, 36);
            vlg.spacing = 0f;
            vlg.childAlignment = TextAnchor.UpperCenter;
            vlg.childControlWidth = false;
            vlg.childControlHeight = false;
            vlg.childForceExpandWidth = false;
            vlg.childForceExpandHeight = false;

            var csf = contentTr.gameObject.GetComponent<ContentSizeFitter>() ?? contentTr.gameObject.AddComponent<ContentSizeFitter>();
            csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
            csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            _logScrollRect = listViewTr.gameObject.GetComponent<ScrollRect>() ?? listViewTr.gameObject.AddComponent<ScrollRect>();
            _logScrollRect.content = _logContentContainer;
            _logScrollRect.viewport = viewportTr.GetComponent<RectTransform>();
            _logScrollRect.horizontal = false;
            _logScrollRect.vertical = true;
            _logScrollRect.movementType = ScrollRect.MovementType.Clamped;
            _logScrollRect.scrollSensitivity = 42f;
            if (sbTr != null)
            {
                var sb = sbTr.GetComponent<Scrollbar>();
                if (sb != null) _logScrollRect.verticalScrollbar = sb;
            }
        }

        _renderedLogCellCount = 0;
        _logModalRoot.SetActive(false);
        Debug.Log($"[StoryViewer] Instantiated official TalkLogWindowDialog (cellPrefab={_talkLogCellPrefab != null}, scroll={_logScrollRect != null})");
    }

    private void SyncOfficialTalkLogCells()
    {
        if (_logContentContainer == null || _talkLogCellPrefab == null) return;

        while (_renderedLogCellCount < _talkLogEntries.Count)
        {
            var entry = _talkLogEntries[_renderedLogCellCount++];
            GameObject cell = InstantiateStripped(_talkLogCellPrefab, _logContentContainer, $"LogCell_{_renderedLogCellCount}");
            cell.SetActive(true);

            // Hide empty character icon frame (keep UIPartsCharacterIcon itself active because NameText is its child!)
            Transform charIconTr = FindDeepChild(cell.transform, "UIPartsCharacterIcon");
            if (charIconTr != null)
            {
                Transform bodyTr = charIconTr.Find("body");
                if (bodyTr != null) bodyTr.gameObject.SetActive(false);
                Transform abTr = charIconTr.Find("BodyAssetBundle");
                if (abTr != null) abTr.gameObject.SetActive(false);
            }

            Transform nameTr = FindDeepChild(cell.transform, "NameText");
            Transform nameOutTr = FindDeepChild(cell.transform, "NameText Outline");
            Transform bodyTxtTr = FindDeepChild(cell.transform, "BodyText");
            Transform bodyOutTr = FindDeepChild(cell.transform, "BodyText Outline");

            TMP_Text nameTmp = nameTr != null ? nameTr.GetComponent<TMP_Text>() : null;
            TMP_Text nameOutTmp = nameOutTr != null ? nameOutTr.GetComponent<TMP_Text>() : null;
            TMP_Text bodyTmp = bodyTxtTr != null ? bodyTxtTr.GetComponent<TMP_Text>() : null;
            TMP_Text bodyOutTmp = bodyOutTr != null ? bodyOutTr.GetComponent<TMP_Text>() : null;

            ApplyJapaneseTmpFont(nameTmp, bold: true, isOutline: false);
            ApplyJapaneseTmpFont(nameOutTmp, bold: true, isOutline: true);
            ApplyJapaneseTmpFont(bodyTmp, bold: false, isOutline: false);
            ApplyJapaneseTmpFont(bodyOutTmp, bold: false, isOutline: true);

            string sp = string.IsNullOrEmpty(entry.Speaker) ? "――" : entry.Speaker;
            if (nameTmp != null) nameTmp.text = sp;
            if (nameOutTmp != null) nameOutTmp.text = sp;
            if (bodyTmp != null) { bodyTmp.enableWordWrapping = true; bodyTmp.text = entry.Body ?? ""; }
            if (bodyOutTmp != null) { bodyOutTmp.enableWordWrapping = true; bodyOutTmp.text = entry.Body ?? ""; }

            Transform voiceBtnTr = FindDeepChild(cell.transform, "VoiceButton");
            if (voiceBtnTr != null)
            {
                string vid = entry.VoiceId;
                bool hasVoice = !string.IsNullOrEmpty(vid) && _audioPaths.ContainsKey(vid);
                voiceBtnTr.gameObject.SetActive(hasVoice);
                if (hasVoice)
                {
                    WireOfficialButton(voiceBtnTr, () => ReplayLogVoice(vid), out _, out _);
                }
            }
        }

        Canvas.ForceUpdateCanvases();
        LayoutRebuilder.ForceRebuildLayoutImmediate(_logContentContainer);
        if (_logScrollRect != null)
            _logScrollRect.verticalNormalizedPosition = 0f;
    }

    private static Transform FindDeepChild(Transform parent, string name)
    {
        if (parent == null) return null;
        for (int i = 0; i < parent.childCount; i++)
        {
            var c = parent.GetChild(i);
            if (string.Equals(c.name, name, StringComparison.OrdinalIgnoreCase))
                return c;
            var hit = FindDeepChild(c, name);
            if (hit != null) return hit;
        }
        return null;
    }

    private Image CreateUiPanel(string name, Transform parent, Color color)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        var img = go.AddComponent<Image>();
        img.color = color;
        return img;
    }

    private Text CreateUiText(string name, Transform parent, string content, Font font, int fontSize, TextAnchor align, Color color)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        var txt = go.AddComponent<Text>();
        txt.font = font;
        txt.fontSize = fontSize;
        txt.alignment = align;
        txt.color = color;
        txt.text = content;
        txt.raycastTarget = false;
        var shadow = go.AddComponent<Shadow>();
        shadow.effectColor = new Color(0f, 0f, 0f, 0.72f);
        shadow.effectDistance = new Vector2(1.5f, -1.5f);
        return txt;
    }

    private static void StretchFull(RectTransform rt, float left = 0f, float right = 0f, float top = 0f, float bottom = 0f)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = new Vector2(left, bottom);
        rt.offsetMax = new Vector2(-right, -top);
    }

    private void SetDialogueVisible(bool show)
    {
        if (_dialogueRoot != null)
            _dialogueRoot.SetActive(show && !_uiHidden);
    }

    private void SetSpeakerName(string name)
    {
        bool has = !string.IsNullOrEmpty(name);
        if (_speakerBadgeGo != null) _speakerBadgeGo.SetActive(has);
        if (_speakerTmp != null)
        {
            _speakerTmp.gameObject.SetActive(has);
            _speakerTmp.text = has ? name : "";
        }
        if (_speakerOutlineTmp != null)
        {
            _speakerOutlineTmp.gameObject.SetActive(has);
            _speakerOutlineTmp.text = has ? name : "";
        }
    }

    private void UpdateDialogueTextDisplay(int charCount)
    {
        string slice = "";
        if (!string.IsNullOrEmpty(_currentBodyFull))
        {
            int n = Mathf.Clamp(charCount, 0, _currentBodyFull.Length);
            slice = _currentBodyFull.Substring(0, n);
        }
        if (_bodyTmp != null) _bodyTmp.text = slice;
        if (_bodyOutlineTmp != null) _bodyOutlineTmp.text = slice;
    }

    private void SetupFullScreenAndSelectableOverlays(Transform canvasParent)
    {
        // FullScreenText centered narration layer
        var fsGo = new GameObject("FullScreenTextOverlay");
        fsGo.transform.SetParent(canvasParent, false);
        var fsRt = fsGo.AddComponent<RectTransform>();
        StretchFull(fsRt);
        _fullScreenTextGroup = fsGo.AddComponent<CanvasGroup>();
        _fullScreenTextGroup.alpha = 0f;
        _fullScreenTextGroup.blocksRaycasts = false;

        var fsBg = CreateUiPanel("FullScreenTextBg", fsGo.transform, new Color(0.03f, 0.04f, 0.07f, 0.62f));
        StretchFull(fsBg.rectTransform);
        fsBg.raycastTarget = false;

        var txtGo = new GameObject("FullScreenTextLabel");
        txtGo.transform.SetParent(fsGo.transform, false);
        var txtRt = txtGo.AddComponent<RectTransform>();
        StretchFull(txtRt, 180f, 180f, 140f, 140f);
        _fullScreenTextTmp = txtGo.AddComponent<TextMeshProUGUI>();
        _fullScreenTextTmp.fontSize = 44f;
        _fullScreenTextTmp.alignment = TextAlignmentOptions.Center;
        _fullScreenTextTmp.enableWordWrapping = true;
        ApplyJapaneseTmpFont(_fullScreenTextTmp, bold: false, isOutline: false);
        _fullScreenTextRoot = fsGo;
        _fullScreenTextRoot.SetActive(false);

        // SimpleSelectable choice container
        var selGo = new GameObject("SimpleSelectableOverlay");
        selGo.transform.SetParent(canvasParent, false);
        var selRt = selGo.AddComponent<RectTransform>();
        StretchFull(selRt);
        _selectableRoot = selGo;
        _selectableRoot.SetActive(false);
    }

    private void ShowFullScreenTextBanner(string text, float duration)
    {
        if (_fullScreenTextRoot == null || string.IsNullOrEmpty(text)) return;
        string playerName = (_cfg != null && !string.IsNullOrEmpty(_cfg.playerName)) ? _cfg.playerName : "プレイヤー";
        string clean = text.Replace("\\n", "\n").Replace("{{playerName}}", playerName).Replace("{playerName}", playerName);
        if (_fullScreenTextTmp != null) _fullScreenTextTmp.text = clean;
        _fullScreenTextDuration = Mathf.Max(1.0f, duration);
        _fullScreenTextTimer = _fullScreenTextDuration;
        _fullScreenTextRoot.SetActive(true);
        UpdateFullScreenTextVisual();
    }

    private void UpdateFullScreenTextVisual()
    {
        if (_fullScreenTextRoot == null || _fullScreenTextGroup == null) return;
        if (_fullScreenTextTimer <= 0.001f)
        {
            _fullScreenTextGroup.alpha = 0f;
            _fullScreenTextRoot.SetActive(false);
            return;
        }
        float elapsed = _fullScreenTextDuration - _fullScreenTextTimer;
        float alpha = 1f;
        if (elapsed < 0.25f) alpha = elapsed / 0.25f;
        else if (_fullScreenTextTimer < 0.35f) alpha = _fullScreenTextTimer / 0.35f;
        _fullScreenTextGroup.alpha = Mathf.Clamp01(alpha);
    }

    private void ShowSimpleSelectableChoices(string rawChoices)
    {
        if (_selectableRoot == null) return;
        for (int i = 0; i < _selectableButtons.Count; i++)
        {
            if (_selectableButtons[i] != null) Destroy(_selectableButtons[i]);
        }
        _selectableButtons.Clear();

        string[] options = string.IsNullOrEmpty(rawChoices)
            ? new[] { "Continue" }
            : rawChoices.Split(new[] { '\n', ',' }, StringSplitOptions.RemoveEmptyEntries);
        if (options.Length == 0) options = new[] { "Continue" };

        string playerName = (_cfg != null && !string.IsNullOrEmpty(_cfg.playerName)) ? _cfg.playerName : "プレイヤー";
        float spacing = 104f;
        float startY = (options.Length - 1) * spacing * 0.5f;

        for (int i = 0; i < options.Length; i++)
        {
            int choiceIdx = i;
            string label = options[i].Trim().Replace("{{playerName}}", playerName).Replace("{playerName}", playerName);
            var btnImg = CreateUiPanel($"ChoiceBtn_{i}", _selectableRoot.transform, new Color(0.97f, 0.98f, 1.0f, 0.94f));
            var rt = btnImg.rectTransform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(780f, 76f);
            rt.anchoredPosition = new Vector2(0f, startY - i * spacing);
            btnImg.raycastTarget = true;

            var btn = btnImg.gameObject.AddComponent<Button>();
            btn.targetGraphic = btnImg;
            btn.onClick.AddListener(() => SelectSimpleChoice(choiceIdx));

            var lblGo = new GameObject("Label");
            lblGo.transform.SetParent(btnImg.transform, false);
            var lblRt = lblGo.AddComponent<RectTransform>();
            StretchFull(lblRt, 24f, 24f, 8f, 8f);
            var tmp = lblGo.AddComponent<TextMeshProUGUI>();
            ApplyMenuTmpFont(tmp, bold: true);
            tmp.fontSize = 30f;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.color = new Color(0.20f, 0.22f, 0.34f, 1f);
            tmp.text = label;
            _selectableButtons.Add(btnImg.gameObject);
        }

        _waitingForSelectable = true;
        _selectableAutoTimer = 0.65f;
        _selectableRoot.SetActive(true);
    }

    private void SelectSimpleChoice(int choiceIndex)
    {
        _waitingForSelectable = false;
        if (_selectableRoot != null) _selectableRoot.SetActive(false);
        for (int i = 0; i < _selectableButtons.Count; i++)
        {
            if (_selectableButtons[i] != null) Destroy(_selectableButtons[i]);
        }
        _selectableButtons.Clear();
    }

    private void UpdateFadeVisual()
    {
        if (_fadeOverlayImg == null) return;
        var rt = _fadeOverlayImg.rectTransform;
        if (_fadeWipeMode == WipeMode.AlphaFade)
        {
            if (rt != null) rt.anchoredPosition = Vector2.zero;
            Color c = _fadeColor;
            c.a = Mathf.Clamp01(_fadeAlpha);
            _fadeOverlayImg.color = c;
            _fadeOverlayImg.enabled = c.a > 0.002f;
            return;
        }

        // Directional slide wipe matching ScenarioSideFadePlayer (smooth ease-out)
        float t = 1f - Mathf.Pow(1f - Mathf.Clamp01(_fadeWipeProgress), 2f);
        float w = 1920f;
        float h = 1080f;
        Vector2 startPos = Vector2.zero;
        Vector2 endPos = Vector2.zero;
        switch (_fadeWipeMode)
        {
            case WipeMode.FromLeft:
                startPos = _fadeWipeOpening ? Vector2.zero : new Vector2(-w, 0f);
                endPos = _fadeWipeOpening ? new Vector2(w, 0f) : Vector2.zero;
                break;
            case WipeMode.FromRight:
                startPos = _fadeWipeOpening ? Vector2.zero : new Vector2(w, 0f);
                endPos = _fadeWipeOpening ? new Vector2(-w, 0f) : Vector2.zero;
                break;
            case WipeMode.FromTop:
                startPos = _fadeWipeOpening ? Vector2.zero : new Vector2(0f, h);
                endPos = _fadeWipeOpening ? new Vector2(0f, -h) : Vector2.zero;
                break;
            case WipeMode.FromBottom:
                startPos = _fadeWipeOpening ? Vector2.zero : new Vector2(0f, -h);
                endPos = _fadeWipeOpening ? new Vector2(0f, h) : Vector2.zero;
                break;
        }
        if (rt != null) rt.anchoredPosition = Vector2.Lerp(startPos, endPos, t);
        Color wc = _fadeColor;
        wc.a = 1f;
        _fadeOverlayImg.color = wc;
        _fadeOverlayImg.enabled = !(_fadeWipeOpening && _fadeWipeProgress >= 0.999f);
    }

    private float ShowTelopBanner(string text, float holdDuration)
    {
        if (_telopRoot == null || string.IsNullOrEmpty(text)) return 0f;
        if (_telopTmpText != null) _telopTmpText.text = text;
        _telopShowDur = (_telopShowClip != null && _telopShowClip.length > 0.01f) ? _telopShowClip.length : (1f / 3f);
        _telopHideDur = (_telopHideClip != null && _telopHideClip.length > 0.01f) ? _telopHideClip.length : (1f / 3f);
        _telopHoldDur = Mathf.Max(0.4f, holdDuration);
        _telopDuration = _telopShowDur + _telopHoldDur + _telopHideDur;
        _telopTimer = _telopDuration;
        if (_telopGroup != null) _telopGroup.alpha = 1f;
        _telopRoot.SetActive(true);
        UpdateTelopVisual();
        return _telopDuration;
    }

    private void UpdateTelopVisual()
    {
        if (_telopRoot == null) return;
        if (_telopTimer <= 0.0005f)
        {
            if (_telopHideClip != null && _telopAnimRoot != null)
                _telopHideClip.SampleAnimation(_telopAnimRoot, _telopHideDur);
            if (_telopBaseGroup != null) _telopBaseGroup.alpha = 0f;
            if (_telopTextGroup != null) _telopTextGroup.alpha = 0f;
            if (_telopGroup != null) _telopGroup.alpha = 0f;
            _telopRoot.SetActive(false);
            return;
        }

        if (_telopGroup != null) _telopGroup.alpha = 1f;
        float elapsed = Mathf.Clamp(_telopDuration - _telopTimer, 0f, _telopDuration);
        float hideStart = _telopShowDur + _telopHoldDur;

        if (_telopShowClip != null && _telopHideClip != null && _telopAnimRoot != null)
        {
            if (elapsed < _telopShowDur)
                _telopShowClip.SampleAnimation(_telopAnimRoot, elapsed);
            else if (elapsed < hideStart)
                _telopShowClip.SampleAnimation(_telopAnimRoot, _telopShowDur);
            else
                _telopHideClip.SampleAnimation(_telopAnimRoot, Mathf.Clamp(elapsed - hideStart, 0f, _telopHideDur));
            return;
        }

        // Fallback procedural curve matching clip_scenario_telop_v2_01 / _02 if clips are unavailable
        if (elapsed < _telopShowDur)
        {
            float baseT = Mathf.Clamp01(elapsed / 0.25f);
            float baseScale = 1f - Mathf.Pow(1f - baseT, 3f);
            float baseAlpha = baseT * baseT * (3f - 2f * baseT);
            float txtT = Mathf.Clamp01((elapsed - 0.05f) / Mathf.Max(0.01f, _telopShowDur - 0.05f));
            float txtAlpha = Mathf.Clamp01((elapsed - 0.05f) / 0.14f);
            if (_telopBaseRect != null) _telopBaseRect.localScale = new Vector3(baseScale, 1f, 1f);
            if (_telopBaseGroup != null) _telopBaseGroup.alpha = baseAlpha;
            if (_telopTextRect != null) _telopTextRect.anchoredPosition = new Vector2(Mathf.Lerp(-30f, 0f, txtT), 0f);
            if (_telopTextGroup != null) _telopTextGroup.alpha = txtAlpha;
        }
        else if (elapsed < hideStart)
        {
            if (_telopBaseRect != null) _telopBaseRect.localScale = Vector3.one;
            if (_telopBaseGroup != null) _telopBaseGroup.alpha = 1f;
            if (_telopTextRect != null) _telopTextRect.anchoredPosition = Vector2.zero;
            if (_telopTextGroup != null) _telopTextGroup.alpha = 1f;
        }
        else
        {
            float ht = Mathf.Clamp01((elapsed - hideStart) / Mathf.Max(0.01f, _telopHideDur));
            float a = 1f - (ht * ht * (3f - 2f * ht));
            if (_telopBaseRect != null) _telopBaseRect.localScale = Vector3.one;
            if (_telopBaseGroup != null) _telopBaseGroup.alpha = a;
            if (_telopTextRect != null) _telopTextRect.anchoredPosition = Vector2.zero;
            if (_telopTextGroup != null) _telopTextGroup.alpha = a;
        }
    }

    private void UpdateWindowShakeVisual()
    {
        if (_dialogueRect == null) return;
        if (_windowShakeTimer <= 0.001f)
        {
            _dialogueRect.anchoredPosition = _dialogueBaseAnchoredPos;
            return;
        }
        float amp = 14f * Mathf.Clamp01(_windowShakeTimer * 3f);
        _dialogueRect.anchoredPosition = _dialogueBaseAnchoredPos + new Vector2(
            Mathf.Sin((float)_storyTimeSec * 60f) * amp,
            Mathf.Cos((float)_storyTimeSec * 52f) * amp * 0.5f
        );
    }

    private void UpdateNextPromptPulse(float dt)
    {
        if (_endSignGo == null) return;
        bool show = _waitingForTalkAdvance && _typewriterDone && !_renderMode;
        if (_endSignGo.activeSelf != show) _endSignGo.SetActive(show);
        if (show && _endSignRect != null)
        {
            _nextArrowPhase += dt * 5f;
            _endSignRect.anchoredPosition = _endSignBasePos + new Vector2(0f, Mathf.Sin(_nextArrowPhase) * 4f);
        }
    }

    private static void StyleMenuToggle(Image bg, TMP_Text txt, bool active)
    {
        if (bg != null)
            bg.color = active ? new Color(0.20f, 0.80f, 0.73f, 1f) : Color.white;
        if (txt != null)
            txt.color = active ? Color.white : new Color(0.2667f, 0.2667f, 0.40f, 1f);
    }

    private void UpdateHudLabels()
    {
        if (_autoSignalGo != null && !_renderMode)
            _autoSignalGo.SetActive(_cfg.autoAdvance || _skipping);
        if (_autoSignalTmp != null)
            _autoSignalTmp.text = _skipping ? "SKIP" : "AUTO";
        if (_skipSignalGo != null && !_renderMode)
            _skipSignalGo.SetActive(_skipping);

        StyleMenuToggle(_menuAutoBg, _menuAutoTxt, _cfg.autoAdvance);
        StyleMenuToggle(_menuFastBg, _menuFastTxt, _fastForward);
        StyleMenuToggle(_menuSkipBg, _menuSkipTxt, _skipping);

        if (_menuBtnRoot != null)
            _menuBtnRoot.SetActive(!_menuDrawerOpen && !_logOpen && !_uiHidden);
    }

    private void ToggleMenuDrawer()
    {
        _menuDrawerOpen = !_menuDrawerOpen;
        if (_menuBackdropGo != null) _menuBackdropGo.SetActive(_menuDrawerOpen);
        if (_menuDrawerGo != null) _menuDrawerGo.SetActive(_menuDrawerOpen);
        UpdateHudLabels();
    }

    private void CloseMenuDrawer()
    {
        _menuDrawerOpen = false;
        if (_menuBackdropGo != null) _menuBackdropGo.SetActive(false);
        if (_menuDrawerGo != null) _menuDrawerGo.SetActive(false);
        UpdateHudLabels();
    }

    private void HandleLiveInput()
    {
        if (Input.GetKeyDown(KeyCode.Escape))
        {
            if (_logOpen) { ToggleLogModal(); return; }
            if (_menuDrawerOpen) { CloseMenuDrawer(); return; }
            QuitWithCode(0);
            return;
        }
        if (Input.GetKeyDown(KeyCode.L))
        {
            if (_menuDrawerOpen) CloseMenuDrawer();
            ToggleLogModal();
            return;
        }
        if (_logOpen || _menuDrawerOpen) return;

        if (Input.GetKeyDown(KeyCode.A)) ToggleAuto();
        if (Input.GetKeyDown(KeyCode.F)) ToggleFastForward();
        if (Input.GetKeyDown(KeyCode.H)) ToggleHideUi();
        if (Input.GetKeyDown(KeyCode.M)) ToggleMute();
        if (Input.GetKeyDown(KeyCode.Tab)) ToggleSkip();

        bool advancePressed = Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.Return);
        if (!advancePressed && Input.GetMouseButtonDown(0))
        {
            if (EventSystem.current == null || !EventSystem.current.IsPointerOverGameObject())
                advancePressed = true;
        }

        if (advancePressed)
        {
            if (_uiHidden)
            {
                ToggleHideUi();
                return;
            }
            if (_waitingForTalkAdvance)
            {
                if (!_typewriterDone)
                {
                    _typewriterChars = _currentBodyFull.Length;
                    _typewriterDone = true;
                    UpdateDialogueTextDisplay(_currentBodyFull.Length);
                }
                else
                {
                    AdvanceFromTalk();
                }
            }
            else if (_activeSnippets.Count > 0)
            {
                SkipPendingNonTalkWaits();
            }
        }
    }

    private void ToggleAuto()
    {
        _cfg.autoAdvance = !_cfg.autoAdvance;
        if (_cfg.autoAdvance) { _skipping = false; }
        UpdateHudLabels();
    }

    private void ToggleFastForward()
    {
        _fastForward = !_fastForward;
        if (_fastForward) { _skipping = false; }
        UpdateHudLabels();
    }

    private void ToggleMute()
    {
        _muted = !_muted;
        UpdateHudLabels();
    }

    private void ToggleSkip()
    {
        _skipping = !_skipping;
        if (_skipping) { _fastForward = false; }
        UpdateHudLabels();
    }

    private void ToggleHideUi()
    {
        _uiHidden = !_uiHidden;
        if (_dialogueRoot != null)
            _dialogueRoot.SetActive(!_uiHidden && _waitingForTalkAdvance);
        if (_hudControlsRoot != null)
            _hudControlsRoot.SetActive(!_uiHidden);
    }

    private void ToggleLogModal()
    {
        _logOpen = !_logOpen;
        if (_logModalRoot == null) return;
        if (_logOpen)
            SyncOfficialTalkLogCells();
        _logModalRoot.SetActive(_logOpen);
        UpdateHudLabels();
    }
}
