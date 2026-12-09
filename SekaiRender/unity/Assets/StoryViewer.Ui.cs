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

    // Real Project SEKAI ScenarioTelop prefab
    private GameObject _telopRoot;
    private CanvasGroup _telopGroup;
    private TMP_Text _telopTmpText;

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

    // Real Project SEKAI AutoSignal + Top-Right circular ••• MenuButton
    private GameObject _autoSignalGo;
    private TMP_Text _autoSignalTmp;
    private GameObject _skipSignalGo;
    private GameObject _hudControlsRoot;
    private GameObject _menuDrawerGo;
    private bool _menuDrawerOpen;
    private Text _hudMuteLabel;
    private Text _hudProgressLabel;

    private GameObject _logModalRoot;
    private Text _logContentText;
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
            var fa = TMP_FontAsset.CreateFontAsset(osFont);
            if (fa != null)
                fa.atlasPopulationMode = AtlasPopulationMode.Dynamic;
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
                    // Exact Project SEKAI NameOutline / WordsOutline two-pass outer stroke (#444466)
                    // Back layer dilates outward so the crisp white front layer sits cleanly on top
                    var strokeCol = new Color(0.22f, 0.22f, 0.35f, 0.88f);
                    mat.SetColor(ShaderUtilities.ID_FaceColor, strokeCol);
                    mat.SetColor(ShaderUtilities.ID_OutlineColor, strokeCol);
                    mat.SetFloat(ShaderUtilities.ID_FaceDilate, bold ? 0.34f : 0.30f);
                    mat.SetFloat(ShaderUtilities.ID_OutlineWidth, bold ? 0.28f : 0.24f);
                    mat.SetFloat(ShaderUtilities.ID_OutlineSoftness, 0.04f);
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
        _telopGroup.alpha = 0f;
        _telopGroup.blocksRaycasts = false;

        var rt = inst.GetComponent<RectTransform>();
        if (rt != null) StretchFull(rt);

        // scenariotelop.prefab ships with anim_root.localScale=(0,1,1) and child CanvasGroup.alpha=0
        // expecting ac_scenario_telop_v2_01 Animator to animate them in; reset them so root _telopGroup drives fade.
        foreach (var childTr in inst.GetComponentsInChildren<Transform>(true))
        {
            if (childTr != inst.transform)
                childTr.localScale = Vector3.one;
        }
        foreach (var cg in inst.GetComponentsInChildren<CanvasGroup>(true))
        {
            if (cg != _telopGroup)
                cg.alpha = 1f;
        }

        Transform tap = FindDeepChild(inst.transform, "TapArea");
        if (tap != null) tap.gameObject.SetActive(false);

        Transform txtTr = FindDeepChild(inst.transform, "Text");
        _telopTmpText = txtTr != null ? txtTr.GetComponent<TMP_Text>() : inst.GetComponentInChildren<TMP_Text>(true);
        ApplyJapaneseTmpFont(_telopTmpText, bold: false, isOutline: false);
        if (_telopTmpText != null) _telopTmpText.text = "";

        // Ensure all telop base images are non-raycast and visible
        foreach (var img in inst.GetComponentsInChildren<Graphic>(true))
            img.raycastTarget = false;

        _telopRoot.SetActive(false);
        Debug.Log($"[StoryViewer] Instantiated official ScenarioTelop prefab (text={_telopTmpText != null})");
    }

    private void SetupOfficialMenuHud(Transform canvasParent)
    {
        var hudGo = new GameObject("LiveHudControls");
        hudGo.transform.SetParent(canvasParent, false);
        _hudControlsRoot = hudGo;
        var hudRt = hudGo.AddComponent<RectTransform>();
        StretchFull(hudRt);

        // Clone the official top-right circular white ••• MenuButton from screenlayerscenario.prefab
        bool clonedOfficialBtn = false;
        var screenPrefab = Resources.Load<GameObject>("screen/prefabs/screenlayerscenario");
        if (screenPrefab != null)
        {
            Transform rightTop = FindDeepChild(screenPrefab.transform, "RightTop");
            if (rightTop != null)
            {
                GameObject rtClone = InstantiateStripped(rightTop.gameObject, hudGo.transform, "OfficialRightTopMenu");
                rtClone.SetActive(true);
                // Find the menu circle graphic and wire standard Unity Button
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
                Debug.Log("[StoryViewer] Cloned official RightTop MenuButton from screenlayerscenario.prefab");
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

        // Collapsible sleek menu drawer left of the official ••• button
        var drawerGo = new GameObject("MenuDrawer");
        drawerGo.transform.SetParent(hudGo.transform, false);
        _menuDrawerGo = drawerGo;
        var drRt = drawerGo.AddComponent<RectTransform>();
        drRt.anchorMin = new Vector2(1f, 1f);
        drRt.anchorMax = new Vector2(1f, 1f);
        drRt.pivot = new Vector2(1f, 1f);
        drRt.anchoredPosition = new Vector2(-120f, -32f);
        drRt.sizeDelta = new Vector2(540f, 52f);
        var hl = drawerGo.AddComponent<HorizontalLayoutGroup>();
        hl.spacing = 10f;
        hl.childAlignment = TextAnchor.MiddleRight;
        hl.childControlWidth = false;
        hl.childControlHeight = true;

        _hudProgressLabel = CreateDrawerPill(drawerGo.transform, "0 / 0", 104f, null);
        CreateDrawerPill(drawerGo.transform, "LOG", 94f, ToggleLogModal);
        CreateDrawerPill(drawerGo.transform, "HIDE", 96f, ToggleHideUi);
        _hudMuteLabel = CreateDrawerPill(drawerGo.transform, _muted ? "MUTED" : "AUDIO", 108f, ToggleMute);
        CreateDrawerPill(drawerGo.transform, "SKIP", 92f, ToggleSkip);
        _menuDrawerGo.SetActive(false);
    }

    private void SetupTalkLogModal(Transform canvasParent)
    {
        var logBg = CreateUiPanel("TalkLogModal", canvasParent, new Color(0.06f, 0.08f, 0.14f, 0.94f));
        _logModalRoot = logBg.gameObject;
        StretchFull(logBg.rectTransform, 160f, 160f, 100f, 100f);
        var logTitle = CreateUiText("LogTitle", _logModalRoot.transform, "STORY LOG  (L / Esc to close)", _fontBold, 28, TextAnchor.MiddleLeft, new Color(0.32f, 0.88f, 0.82f, 1f));
        var ltRt = logTitle.rectTransform;
        ltRt.anchorMin = new Vector2(0f, 1f);
        ltRt.anchorMax = new Vector2(1f, 1f);
        ltRt.pivot = new Vector2(0.5f, 1f);
        ltRt.anchoredPosition = new Vector2(0f, -14f);
        ltRt.sizeDelta = new Vector2(-64f, 46f);

        _logContentText = CreateUiText("LogBody", _logModalRoot.transform, "", _fontBody, 24, TextAnchor.UpperLeft, Color.white);
        _logContentText.lineSpacing = 1.32f;
        _logContentText.horizontalOverflow = HorizontalWrapMode.Wrap;
        _logContentText.verticalOverflow = VerticalWrapMode.Truncate;
        StretchFull(_logContentText.rectTransform, 36f, 36f, 74f, 28f);
        _logModalRoot.SetActive(false);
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

    private Text CreateDrawerPill(Transform parent, string label, float width, Action onClick)
    {
        var img = CreateUiPanel("Pill_" + label, parent, new Color(0.266f, 0.266f, 0.40f, 0.86f));
        img.rectTransform.sizeDelta = new Vector2(width, 48f);
        if (onClick != null)
        {
            var btn = img.gameObject.AddComponent<Button>();
            btn.targetGraphic = img;
            btn.onClick.AddListener(() => onClick());
        }
        var txt = CreateUiText("Label", img.transform, label, _fontBold, 20, TextAnchor.MiddleCenter, Color.white);
        StretchFull(txt.rectTransform);
        return txt;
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

    private void UpdateFadeVisual()
    {
        if (_fadeOverlayImg == null) return;
        Color c = _fadeColor;
        c.a = Mathf.Clamp01(_fadeAlpha);
        _fadeOverlayImg.color = c;
        _fadeOverlayImg.enabled = c.a > 0.002f;
    }

    private void ShowTelopBanner(string text, float duration)
    {
        if (_telopRoot == null || string.IsNullOrEmpty(text)) return;
        if (_telopTmpText != null) _telopTmpText.text = text;
        _telopDuration = Mathf.Max(1.0f, duration);
        _telopTimer = _telopDuration;
        _telopRoot.SetActive(true);
        UpdateTelopVisual();
    }

    private void UpdateTelopVisual()
    {
        if (_telopRoot == null || _telopGroup == null) return;
        if (_telopTimer <= 0.001f)
        {
            _telopGroup.alpha = 0f;
            _telopRoot.SetActive(false);
            return;
        }
        float elapsed = _telopDuration - _telopTimer;
        float alpha = 1f;
        if (elapsed < 0.25f) alpha = elapsed / 0.25f;
        else if (_telopTimer < 0.35f) alpha = _telopTimer / 0.35f;
        _telopGroup.alpha = Mathf.Clamp01(alpha);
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

    private void UpdateHudLabels()
    {
        if (_hudProgressLabel != null)
            _hudProgressLabel.text = $"{_talkIndexCounter} / {_totalTalkCount}";
        if (_autoSignalGo != null && !_renderMode)
            _autoSignalGo.SetActive(_cfg.autoAdvance);
        if (_autoSignalTmp != null)
            _autoSignalTmp.text = "AUTO";
        if (_hudMuteLabel != null)
            _hudMuteLabel.text = _muted ? "MUTED" : "AUDIO";
    }

    private void ToggleMenuDrawer()
    {
        _menuDrawerOpen = !_menuDrawerOpen;
        if (_menuDrawerGo != null)
            _menuDrawerGo.SetActive(_menuDrawerOpen);
    }

    private void HandleLiveInput()
    {
        if (Input.GetKeyDown(KeyCode.Escape))
        {
            if (_logOpen) { ToggleLogModal(); return; }
            if (_menuDrawerOpen) { ToggleMenuDrawer(); return; }
            QuitWithCode(0);
            return;
        }
        if (Input.GetKeyDown(KeyCode.L)) { ToggleLogModal(); return; }
        if (_logOpen) return;

        if (Input.GetKeyDown(KeyCode.A)) ToggleAuto();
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
            else if (_waitingForTimer)
            {
                _waitingForTimer = false;
            }
        }
    }

    private void ToggleAuto()
    {
        _cfg.autoAdvance = !_cfg.autoAdvance;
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
        if (_skipSignalGo != null && !_renderMode)
            _skipSignalGo.SetActive(_skipping);
    }

    private void ToggleHideUi()
    {
        _uiHidden = !_uiHidden;
        if (_dialogueRoot != null)
            _dialogueRoot.SetActive(!_uiHidden && _waitingForTalkAdvance);
    }

    private void ToggleLogModal()
    {
        _logOpen = !_logOpen;
        if (_logModalRoot == null) return;
        if (_logOpen && _logContentText != null)
        {
            int start = Math.Max(0, _talkLogEntries.Count - 14);
            _logContentText.text = string.Join("\n\n", _talkLogEntries.GetRange(start, _talkLogEntries.Count - start));
        }
        _logModalRoot.SetActive(_logOpen);
    }
}
