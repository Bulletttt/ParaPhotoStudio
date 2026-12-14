// PhotoStudioPlugin.cs —— ParaPhotoStudio v0.2.0 入口、UIPhotoMode 直连钩子、智能角色锁定与暗房影棚面板
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace ParaPhotoStudio
{
    [BepInPlugin("paralives.photostudio", "ParaPhotoStudio", "1.0.1")]
    public class PhotoStudioPlugin : BaseUnityPlugin
    {
        public static PhotoStudioPlugin Instance;
        public static bool InPhotoMode = false;
        public static bool OfficialUiHidden = false;
        public static bool PanelVisible = false;
        public static Rect PanelRect = new Rect(0, 0, 0, 0);
        public static ulong CurrentPhotoCharGuid = 0UL;

        // 当前智能锁定的视野内目标角色（打光环绕 + 注视镜头共享同一目标，彻底杜绝打光到远处 NPC！）
        public static CharacterVisual CurrentFocusVisual = null;
        public static ulong CurrentFocusGuid = 0UL;
        public static string CurrentFocusName = "";
        public static float CurrentFocusDist = -1f;
        public static ulong PreviousFocusGuid = 0UL;
        private static ulong _manualPinnedGuid = 0UL;
        private static ulong _lastOfficialCharGuid = 0UL;

        private static UIPhotoMode _boundPhotoUi = null;
        private static readonly FieldInfo FiPhotoData = typeof(UIPhotoMode).GetField("_currentData", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        // 远距离拍照替身动态休眠池（降低风扇负载与显卡占用，退出或靠近自动唤醒）
        private static readonly HashSet<CharacterVisual> HibernatedVisuals = new HashSet<CharacterVisual>();
        private static float _nextHibernateTick = 0f;

        private Harmony _harmony;
        private ConfigEntry<KeyCode> _hotkeyCfg;
        private ConfigEntry<float> _uiScaleCfg;
        private ConfigEntry<string> _langCfg;
        private ConfigEntry<bool> _hideOfficialCfg;
        private ConfigEntry<int> _captureScaleCfg;
        private ConfigEntry<bool> _keepSceneryCfg;
        private static readonly float[] UiScaleSteps = new float[] { 0.90f, 1.00f, 1.15f, 1.30f, 1.45f };
        private float _uiScale = 1.15f;
        private bool _userHidden = false;
        private bool _hideOfficialPanel = false;
        private int _captureScale = 2; // 1 = 原画速拍, 2 = 2x 超清(4K), 3 = 3x 极致(6K)
        private bool _pendingTakePhoto = false;
        private static float _captureShieldUntil = -100f;
        private static CanvasGroup _officialContentCg = null;
        private static bool _officialCgModified = false;
        private static float _entryTimeOfDay = -1f;

        public static bool IsCaptureShieldActive
        {
            get
            {
                return PhotoStudioCapture.IsCapturing
                    || UIPhotoMode.TakingPicture
                    || (Instance != null && Instance._pendingTakePhoto)
                    || (Time.unscaledTime < _captureShieldUntil);
            }
        }

        internal static void ExtendCaptureShield(float seconds)
        {
            float target = Time.unscaledTime + seconds;
            if (target > _captureShieldUntil) _captureShieldUntil = target;
        }

        private static string T(string key) { return PhotoStudioI18n.T(key); }
        private int _tab = 0; // 0 = 布光, 1 = 镜头, 2 = 调色, 3 = 摆位, 4 = 动作, 5 = 注视, 6 = 预设
        private string _presetNameInput = "";
        private int _animApplyMode = 0;   // 0 = 选肢体, 1 = 选表情
        private int _animCategory = 0;
        private string _animSearch = "";
        private Vector2 _animListScroll;
        private int _animVisFirst = 0;
        private int _animVisLast = 12;

        private float _posX = 20f;
        private float _posY = 58f;
        private float _panelW = 344f;
        private float _panelH = 650f;
        private bool _draggingWin = false;
        private Vector2 _dragWinOffset;
        private Vector2 _scroll;
        private string _activeSliderId = null;

        private bool _uiReady = false;
        private Font _font;
        private Texture2D _tPanel, _tHeader, _tCard, _tBtn, _tBtnHover, _tAccent, _tAccentSoft, _tTrack, _tTrackFill, _tThumb, _tLine, _tWhite, _tGizmoDot;
        private GUIStyle _stPanel, _stHeader, _stCard, _stTrack, _stTrackFill;
        private GUIStyle _sTitle, _sSub, _sLabel, _sVal, _sBtn, _sBtnAccent, _sBtnSoft, _sTab, _sTabOn, _sStatus, _sField, _sListBtn, _sListBtnOn, _sSingleLine, _sGizmoBadge;

        public static void LogBoth(string msg)
        {
            string full = "[ParaPhotoStudio] " + msg;
            try { if (Instance != null) Instance.Logger.LogInfo(full); } catch { }
            try { Debug.Log(full); } catch { }
        }

        internal static void NotifyPhotoModeInit(UIPhotoMode ui)
        {
            _boundPhotoUi = ui;
            _manualPinnedGuid = 0UL;
            _lastOfficialCharGuid = ui != null ? ui.CurrentCharacterGUID : 0UL;
            PreviousFocusGuid = 0UL;
            _nextHibernateTick = 0f;
            _entryTimeOfDay = -1f;
            _officialContentCg = null;
            _officialCgModified = false;
            PhotoStudioCapture.ResetNotice();
            if (Instance != null) Instance._pendingTakePhoto = false;
            PhotoStudioCamera.CaptureNativeFov(GetActiveCamera());
            if (Instance != null && Instance._langCfg != null)
                PhotoStudioI18n.Current = PhotoStudioI18n.ParseCode(Instance._langCfg.Value);
            PhotoStudioPresets.RefreshList();
            if (Instance != null) Instance._presetNameInput = PhotoStudioPresets.SuggestNextName();
            PhotoStudioLights.ResetSessionDiag();
            PhotoStudioLights.ResetLightAnchor();
            PhotoStudioRimLight.ResetSessionDiag();
            PhotoStudioMaterials.ResetSessionDiag();
            PhotoStudioPostFX.ResetSessionDiag();
            PhotoStudioLookAt.ResetSessionDiag();
            PhotoStudioPlacement.ResetSessionDiag();
            PhotoStudioExpressions.ResetSessionDiag();
            PhotoStudioExpressions.EnsureCatalogLoaded();
            LogBoth("PhotoMode Init hooked! ui=" + (ui != null ? ui.name : "NULL"));
        }

        internal static void NotifyPhotoModeTick(UIPhotoMode ui)
        {
            if (ui != null) _boundPhotoUi = ui;
            if (InPhotoMode) PhotoStudioExpressions.UpdateAll(_boundPhotoUi);
        }

        internal static void NotifyPhotoModeExit()
        {
            InPhotoMode = false;
            OfficialUiHidden = false;
            PanelVisible = false;
            PanelRect = new Rect(0, 0, 0, 0);
            PhotoStudioInputGuard.UiDrag = false;
            PhotoStudioInputGuard.GizmoHover = false;
            PhotoStudioInputGuard.GizmoDrag = false;
            PhotoStudioInputGuard.TypingText = false;
            CurrentFocusVisual = null;
            CurrentFocusGuid = 0UL;
            PreviousFocusGuid = 0UL;
            _manualPinnedGuid = 0UL;
            _lastOfficialCharGuid = 0UL;
            _entryTimeOfDay = -1f;
            if (Instance != null) Instance._pendingTakePhoto = false;
            RestoreOfficialPanelVisibility();
            WakeAllHibernatedVisuals();
            PhotoStudioPlacement.RestoreAll();
            PhotoStudioExpressions.CleanupAll();
            PhotoStudioCamera.ResetToVanilla();
            PhotoStudioLights.DestroyAllLights();
            PhotoStudioRimLight.DestroyAll();
            PhotoStudioMaterials.RestoreAll();
            PhotoStudioPostFX.DestroyVolume();
            PhotoStudioLookAt.ClearAllCharacters();
            LogBoth("PhotoMode Exit cleaned up.");
        }

        public static Camera GetActiveCamera()
        {
            try
            {
                PlayerManager pm = PlayerManager.Instance;
                if (pm != null && pm.HybridPlayer1 != null && pm.HybridPlayer1.HybridCamera != null)
                {
                    Camera hc = pm.HybridPlayer1.HybridCamera.Camera;
                    if (hc != null && hc.isActiveAndEnabled) return hc;
                }
            }
            catch { }

            Camera mc = Camera.main;
            if (mc != null && mc.isActiveAndEnabled) return mc;

            Camera best = null;
            int bestArea = -1;
            Camera[] all = Camera.allCameras;
            for (int i = 0; i < all.Length; i++)
            {
                Camera c = all[i];
                if (c == null || !c.isActiveAndEnabled || c.targetTexture != null) continue;
                if (c.name != null && c.name.IndexOf("UI", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                int area = c.pixelWidth * c.pixelHeight;
                if (area > bestArea) { bestArea = area; best = c; }
            }
            return best;
        }

        private void Awake()
        {
            Instance = this;
            try
            {
                _hotkeyCfg = Config.Bind("General", "ToggleKey", KeyCode.BackQuote, "Toggle ParaPhotoStudio panel inside Photo Mode (default: ~ / BackQuote)");
                _uiScaleCfg = Config.Bind("General", "UiScale", 1.15f, "UI panel scale factor (0.90 / 1.00 / 1.15 / 1.30 / 1.45)");
                _langCfg = Config.Bind("General", "Language", "auto", "UI language: auto / zh / en");
                _hideOfficialCfg = Config.Bind("General", "HideOfficialPanel", false, "Hide the vanilla right-side Photo Mode panel while keeping ParaPhotoStudio open");
                _captureScaleCfg = Config.Bind("General", "CaptureScale", 2, "Shutter super-resolution multiplier: 1 (Native), 2 (2x / 4K), 3 (3x / 6K)");
                _keepSceneryCfg = Config.Bind("General", "KeepSceneryVisible", false, "Prevent buildings, fences, and trees from fading out when the camera moves close in Photo Mode");
                _uiScale = Mathf.Clamp(_uiScaleCfg.Value, 0.85f, 1.60f);
                _hideOfficialPanel = _hideOfficialCfg.Value;
                _captureScale = Mathf.Clamp(_captureScaleCfg.Value, 1, 3);
                PhotoStudioCamera.KeepSceneryVisible = _keepSceneryCfg.Value;
                PhotoStudioI18n.Current = PhotoStudioI18n.ParseCode(_langCfg.Value);
            }
            catch { }

            try
            {
                _harmony = new Harmony("paralives.photostudio");
                Type[] types = typeof(PhotoStudioPlugin).Assembly.GetTypes();
                for (int i = 0; i < types.Length; i++)
                {
                    Type t = types[i];
                    if (t == null) continue;
                    try { _harmony.CreateClassProcessor(t).Patch(); }
                    catch (Exception pe) { LogBoth("Patch skipped (" + t.Name + "): " + pe.Message); }
                }
                PhotoStudioInputGuard.InstallInputSystemPatches(_harmony);
                PhotoStudioCapture.InstallPatches(_harmony);
                LogBoth("v1.0.1 loaded (" + PhotoStudioI18n.CurrentCode + "). Auto-opens in Photo Mode (~ / BackQuote to hide/show).");
            }
            catch (Exception e)
            {
                Logger.LogError("[ParaPhotoStudio] Harmony init failed: " + e);
            }
        }

        private void OnDestroy()
        {
            RestoreOfficialPanelVisibility();
            WakeAllHibernatedVisuals();
            PhotoStudioPlacement.RestoreAll();
            PhotoStudioExpressions.CleanupAll();
            PhotoStudioCamera.ResetToVanilla();
            PhotoStudioLights.DestroyAllLights();
            PhotoStudioRimLight.DestroyAll();
            PhotoStudioMaterials.RestoreAll();
            PhotoStudioPostFX.DestroyVolume();
            PhotoStudioLookAt.ClearAllCharacters();
            try { if (_harmony != null) _harmony.UnpatchSelf(); } catch { }
        }

        private void Update()
        {
            if (_boundPhotoUi == null)
            {
                try { _boundPhotoUi = UI.GetOrNull<UIPhotoMode>(0, false); } catch { }
            }

            bool wasIn = InPhotoMode;
            InPhotoMode = (_boundPhotoUi != null && _boundPhotoUi.PhotoModeActive);

            if (!InPhotoMode)
            {
                OfficialUiHidden = false;
                PanelVisible = false;
                PanelRect = new Rect(0, 0, 0, 0);
                PhotoStudioInputGuard.UiDrag = false;
                PhotoStudioInputGuard.GizmoHover = false;
                PhotoStudioInputGuard.GizmoDrag = false;
                PhotoStudioInputGuard.TypingText = false;
                CurrentFocusVisual = null;
                if (wasIn)
                {
                    _userHidden = false;
                    _pendingTakePhoto = false;
                    _entryTimeOfDay = -1f;
                    _manualPinnedGuid = 0UL;
                    _lastOfficialCharGuid = 0UL;
                    PreviousFocusGuid = 0UL;
                    RestoreOfficialPanelVisibility();
                    WakeAllHibernatedVisuals();
                    PhotoStudioPlacement.RestoreAll();
                    PhotoStudioExpressions.CleanupAll();
                    PhotoStudioCamera.ResetToVanilla();
                    PhotoStudioLights.ResetSessionDiag();
                    PhotoStudioLights.DestroyAllLights();
                    PhotoStudioMaterials.RestoreAll();
                    PhotoStudioPostFX.DestroyVolume();
                    PhotoStudioLookAt.ClearAllCharacters();
                }
                return;
            }

            ulong officialGuid = _boundPhotoUi.CurrentCharacterGUID;
            if (officialGuid != 0UL && officialGuid != _lastOfficialCharGuid)
            {
                _lastOfficialCharGuid = officialGuid;
                if (_manualPinnedGuid != 0UL && _manualPinnedGuid != officialGuid)
                {
                    _manualPinnedGuid = 0UL;
                    PhotoStudioPlacement.CancelGizmoDrag();
                }
            }
            CurrentPhotoCharGuid = officialGuid;

            KeyCode hk = _hotkeyCfg != null ? _hotkeyCfg.Value : KeyCode.BackQuote;
            try
            {
                if (!PhotoStudioInputGuard.TypingText && Input.GetKeyDown(hk))
                    _userHidden = !_userHidden;
            }
            catch { }

            if (_entryTimeOfDay < 0f)
            {
                float curTod = GetPhotoTimeOfDay();
                if (curTod > 0.01f) _entryTimeOfDay = curTod;
            }

            if (PhotoStudioCapture.IsCapturing)
            {
                OfficialUiHidden = true;
                PanelVisible = false;
                PanelRect = new Rect(0, 0, 0, 0);
                PhotoStudioPlacement.ApplyAll();
                return;
            }

            if (_pendingTakePhoto)
            {
                _pendingTakePhoto = false;
                ExtendCaptureShield(0.60f);
                OfficialUiHidden = true;
                PanelVisible = false;
                PanelRect = new Rect(0, 0, 0, 0);
                PhotoStudioInputGuard.UiDrag = false;
                PhotoStudioInputGuard.TypingText = false;
                PhotoStudioPlacement.CancelGizmoDrag();
                PhotoStudioPlacement.ApplyAll();
                Camera capCam = GetActiveCamera();
                if (_captureScale > 1 && capCam != null)
                {
                    StartCoroutine(PhotoStudioCapture.CaptureUltraCoroutine(_boundPhotoUi, capCam, _captureScale));
                }
                else
                {
                    PhotoStudioLights.UpdateLights(true, CurrentFocusVisual);
                    try { _boundPhotoUi.TakePhoto(); }
                    catch (Exception ex) { LogBoth("TakePhoto failed: " + ex.Message); }
                }
                return;
            }

            bool officialUiHidden = UIPhotoMode.TakingPicture;
            if (!officialUiHidden)
            {
                try
                {
                    if (_boundPhotoUi.PlayerOwner != null && _boundPhotoUi.PlayerOwner.Player != null && !_boundPhotoUi.PlayerOwner.Player.ShowUI)
                        officialUiHidden = true;
                }
                catch { }
            }
            if (!officialUiHidden && _boundPhotoUi.MainContainer != null)
            {
                if (!_boundPhotoUi.MainContainer.gameObject.activeInHierarchy)
                    officialUiHidden = true;
            }
            OfficialUiHidden = officialUiHidden;

            ApplyOfficialPanelVisibility();

            PanelVisible = InPhotoMode && !_userHidden && !officialUiHidden;
            if (!PanelVisible)
            {
                PanelRect = new Rect(0, 0, 0, 0);
                PhotoStudioInputGuard.UiDrag = false;
                PhotoStudioInputGuard.TypingText = false;
                PhotoStudioPlacement.CancelGizmoDrag();
            }

            Camera cam = GetActiveCamera();
            UpdateBestFocusVisual(cam);
            PhotoStudioPlacement.ApplyAll();
            UpdateDistantVisualHibernation(cam);
            PhotoStudioLights.UpdateLights(true, CurrentFocusVisual);
            PhotoStudioMaterials.UpdateMaterials(true, cam);
            PhotoStudioPostFX.UpdatePostFX(true, cam, CurrentFocusVisual);
        }

        private void LateUpdate()
        {
            if (InPhotoMode && _hideOfficialPanel && !UIPhotoMode.TakingPicture)
                ApplyOfficialPanelVisibility();
        }

        private void ToggleHideOfficialPanel()
        {
            _hideOfficialPanel = !_hideOfficialPanel;
            try
            {
                if (_hideOfficialCfg != null) _hideOfficialCfg.Value = _hideOfficialPanel;
            }
            catch { }
            ApplyOfficialPanelVisibility();
        }

        private void CycleCaptureScale()
        {
            _captureScale = (_captureScale >= 3) ? 1 : (_captureScale + 1);
            try
            {
                if (_captureScaleCfg != null) _captureScaleCfg.Value = _captureScale;
            }
            catch { }
        }

        private void ApplyOfficialPanelVisibility()
        {
            if (!InPhotoMode || _boundPhotoUi == null)
            {
                RestoreOfficialPanelVisibility();
                return;
            }
            if (!_hideOfficialPanel)
            {
                RestoreOfficialPanelVisibility();
                return;
            }
            try
            {
                GameObject contentGo = _boundPhotoUi.Content;
                if (contentGo == null && _boundPhotoUi.transform.childCount > 0)
                    contentGo = _boundPhotoUi.transform.GetChild(0).gameObject;
                if (contentGo == null) return;

                CanvasGroup cg = contentGo.GetComponent<CanvasGroup>();
                if (cg == null) cg = contentGo.AddComponent<CanvasGroup>();
                cg.alpha = 0f;
                cg.blocksRaycasts = false;
                cg.interactable = false;
                _officialContentCg = cg;
                _officialCgModified = true;
            }
            catch { }
        }

        private static void RestoreOfficialPanelVisibility()
        {
            try
            {
                if (_officialContentCg != null && _officialCgModified)
                {
                    _officialContentCg.alpha = 1f;
                    _officialContentCg.blocksRaycasts = true;
                    _officialContentCg.interactable = true;
                }
            }
            catch { }
            _officialCgModified = false;
        }

        private static float GetPhotoTimeOfDay()
        {
            if (_boundPhotoUi == null) return -1f;
            try
            {
                if (FiPhotoData != null)
                {
                    UIPhotoModeData data = FiPhotoData.GetValue(_boundPhotoUi) as UIPhotoModeData;
                    if (data != null) return Mathf.Clamp(data.TimeOfDay, 0f, 1439f);
                }
                return Mathf.Clamp(_boundPhotoUi.OverrideTime, 0f, 1439f);
            }
            catch { return -1f; }
        }

        private static void SetPhotoTimeOfDay(float minutes)
        {
            if (_boundPhotoUi == null) return;
            try { _boundPhotoUi.SetTimeOfDay(Mathf.Clamp(minutes, 0f, 1439f)); }
            catch { }
        }

        // 动态休眠距离相机 20m 以外且未被锁定的远景拍照替身，靠近 17m 内或退出拍照时无感唤醒
        private static void UpdateDistantVisualHibernation(Camera cam)
        {
            if (cam == null) return;
            float now = Time.unscaledTime;
            if (now < _nextHibernateTick) return;
            _nextHibernateTick = now + 0.35f;

            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;

            Vector3 cPos = cam.transform.position;
            const float sleepSq = 20f * 20f;
            const float wakeSq = 17f * 17f;

            foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
            {
                CharacterVisual v = kv.Value;
                if (v == null) continue;
                ulong g = kv.Key != 0UL ? kv.Key : v.CharacterGUID;
                bool keepAwake = (v == CurrentFocusVisual) || (g == CurrentFocusGuid) || (g == CurrentPhotoCharGuid)
                    || (g == _manualPinnedGuid) || PhotoStudioPlacement.IsCharacterModified(g)
                    || PhotoStudioLookAt.IsCharacterEnabled(g) || PhotoStudioExpressions.IsCharacterPinned(g)
                    || (g == PhotoStudioPostFX.DofPinnedGuid);
                float dSq = (v.transform.position - cPos).sqrMagnitude;

                if (keepAwake || dSq <= wakeSq)
                {
                    if (HibernatedVisuals.Remove(v) && !v.gameObject.activeSelf)
                        v.gameObject.SetActive(true);
                }
                else if (dSq > sleepSq)
                {
                    if (v.gameObject.activeSelf)
                    {
                        v.gameObject.SetActive(false);
                        HibernatedVisuals.Add(v);
                    }
                }
            }
        }

        private static void WakeAllHibernatedVisuals()
        {
            if (HibernatedVisuals.Count == 0) return;
            foreach (CharacterVisual v in HibernatedVisuals)
            {
                if (v != null && !v.gameObject.activeSelf)
                {
                    try { v.gameObject.SetActive(true); } catch { }
                }
            }
            HibernatedVisuals.Clear();
        }

        // 智能选人：手动切换优先 -> 官方选中且在镜头 12m 内 -> 镜头视野中心最近角色！
        private static void UpdateBestFocusVisual(Camera cam)
        {
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null || cm.PhotoModeDuplicatedCharacterVisuals.Count == 0)
            {
                CurrentFocusVisual = null;
                CurrentFocusGuid = 0UL;
                CurrentFocusName = T("target_front");
                CurrentFocusDist = -1f;
                return;
            }

            var dict = cm.PhotoModeDuplicatedCharacterVisuals;
            CharacterVisual chosen = null;
            ulong chosenGuid = 0UL;

            // 1) 手动点「切换角色」锁定的角色
            if (_manualPinnedGuid != 0UL)
            {
                CharacterVisual pv;
                if (dict.TryGetValue(_manualPinnedGuid, out pv) && pv != null)
                {
                    chosen = pv;
                    chosenGuid = _manualPinnedGuid;
                }
            }

            // 2) 如果没有手动锁定，先看镜头正前方 12m 内是否有角色（优先官方选中角色）
            if (chosen == null && CurrentPhotoCharGuid != 0UL)
            {
                CharacterVisual cv;
                if (dict.TryGetValue(CurrentPhotoCharGuid, out cv) && cv != null)
                {
                    float d = cam != null ? Vector3.Distance(cam.transform.position, GetHeadApproxPos(cv)) : 0f;
                    if (cam == null || d < 12f)
                    {
                        chosen = cv;
                        chosenGuid = CurrentPhotoCharGuid;
                    }
                }
            }

            // 3) 否则从所有拍照替身里选「最贴近相机视轴、距离最近」的角色（绝不会选中 100m 外的路人！）
            if (chosen == null && cam != null)
            {
                Vector3 cPos = cam.transform.position;
                Vector3 cFwd = cam.transform.forward;
                float bestScore = float.MaxValue;
                foreach (var kv in dict)
                {
                    CharacterVisual v = kv.Value;
                    if (v == null) continue;
                    Vector3 hp = GetHeadApproxPos(v);
                    Vector3 delta = hp - cPos;
                    float dist = delta.magnitude;
                    if (dist < 0.05f) continue;
                    float dot = Vector3.Dot(delta / dist, cFwd);
                    // 在相机前方的角色分数远优于背后的角色
                    float penalty = dot > 0.2f ? (1.2f - dot) * 4.0f : 50.0f;
                    float score = dist + penalty;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        chosen = v;
                        chosenGuid = kv.Key != 0UL ? kv.Key : v.CharacterGUID;
                    }
                }
            }

            // 4) 最终兜底
            if (chosen == null)
            {
                foreach (var kv in dict)
                {
                    if (kv.Value != null)
                    {
                        chosen = kv.Value;
                        chosenGuid = kv.Key != 0UL ? kv.Key : kv.Value.CharacterGUID;
                        break;
                    }
                }
            }

            if (chosenGuid != 0UL && chosenGuid != CurrentFocusGuid && CurrentFocusGuid != 0UL)
                PreviousFocusGuid = CurrentFocusGuid;

            CurrentFocusVisual = chosen;
            CurrentFocusGuid = chosenGuid;
            CurrentFocusName = chosen != null ? GetCharName(chosenGuid) : T("target_front");
            CurrentFocusDist = (chosen != null && cam != null) ? Vector3.Distance(cam.transform.position, GetHeadApproxPos(chosen)) : -1f;
        }

        private static void CycleFocusCharacter()
        {
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null || cm.PhotoModeDuplicatedCharacterVisuals.Count == 0)
                return;

            Camera cam = GetActiveCamera();
            List<KeyValuePair<ulong, float>> list = new List<KeyValuePair<ulong, float>>();
            foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
            {
                if (kv.Value == null) continue;
                ulong g = kv.Key != 0UL ? kv.Key : kv.Value.CharacterGUID;
                float d = cam != null ? Vector3.Distance(cam.transform.position, GetHeadApproxPos(kv.Value)) : 0f;
                list.Add(new KeyValuePair<ulong, float>(g, d));
            }
            if (list.Count == 0) return;

            // 按距离相机从近到远排序，优先在镜头附近的几个人里轮换
            list.Sort(delegate (KeyValuePair<ulong, float> a, KeyValuePair<ulong, float> b) { return a.Value.CompareTo(b.Value); });
            int limit = Mathf.Min(list.Count, 12);
            int curIdx = -1;
            for (int i = 0; i < limit; i++)
            {
                if (list[i].Key == CurrentFocusGuid) { curIdx = i; break; }
            }
            int nextIdx = (curIdx + 1) % limit;
            PhotoStudioPlacement.CancelGizmoDrag();
            if (CurrentFocusGuid != 0UL && CurrentFocusGuid != list[nextIdx].Key)
                PreviousFocusGuid = CurrentFocusGuid;
            _manualPinnedGuid = list[nextIdx].Key;
            CharacterVisual nextVis;
            if (cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(_manualPinnedGuid, out nextVis) && nextVis != null && !nextVis.gameObject.activeSelf)
            {
                nextVis.gameObject.SetActive(true);
                HibernatedVisuals.Remove(nextVis);
            }
            _nextHibernateTick = 0f;
            LogBoth("Target switched to: " + GetCharName(_manualPinnedGuid) + " (" + list[nextIdx].Value.ToString("0.0") + "m)");
        }

        private static Vector3 GetHeadApproxPos(CharacterVisual vis)
        {
            if (vis == null) return Vector3.zero;
            if (vis.BoneTransformByName != null)
            {
                BoneTransform bt;
                if (vis.BoneTransformByName.TryGetValue("FaceMaster", out bt) && bt != null && bt.Transform != null)
                    return bt.Transform.position;
                if (vis.BoneTransformByName.TryGetValue("Head", out bt) && bt != null && bt.Transform != null)
                    return bt.Transform.position;
            }
            return vis.transform.position + Vector3.up * 1.45f;
        }

        internal static void DisableOfficialDoFIfNeeded()
        {
            DisableOfficialDoF();
        }

        private static void DisableOfficialDoF()
        {
            try
            {
                if (_boundPhotoUi == null || FiPhotoData == null) return;
                UIPhotoModeData data = FiPhotoData.GetValue(_boundPhotoUi) as UIPhotoModeData;
                if (data != null && data.DepthOfField)
                    data.DepthOfField = false;
            }
            catch { }
        }

        private static void ToggleSmartBackgroundBlur()
        {
            PhotoStudioPostFX.DofEnabled = !PhotoStudioPostFX.DofEnabled;
            if (PhotoStudioPostFX.DofEnabled)
            {
                PhotoStudioPostFX.DofAutoTrack = true;
                PhotoStudioPostFX.PinDofToCurrentTarget();
                DisableOfficialDoF();
                LogBoth("StudioDoF ON: mode=" + (PhotoStudioPostFX.DofMode == 0 ? "Gaussian-CharSharp" : "Bokeh-AutoTrack"));
            }
            else
            {
                LogBoth("StudioDoF OFF");
            }
        }

        private static string GetCharName(ulong guid)
        {
            if (guid == 0UL) return T("target_none");
            try
            {
                CharacterManager cm = CharacterManager.Instance;
                if (cm != null)
                {
                    AssetCharacter c = cm.GetCharacterByGUID(guid);
                    if (c != null && c.Data != null)
                    {
                        string full = c.Data.FullName;
                        if (!string.IsNullOrEmpty(full)) return full.Trim();
                        string sh = c.Data.ShortName;
                        if (!string.IsNullOrEmpty(sh)) return sh.Trim();
                        string fn = c.Data.FirstName ?? "";
                        string ln = c.Data.LastName ?? "";
                        string s = c.Data.InvertFirstAndLastName ? (ln + " " + fn).Trim() : (fn + " " + ln).Trim();
                        if (!string.IsNullOrEmpty(s)) return s;
                    }
                }
            }
            catch { }
            return "Para #" + (guid % 10000);
        }

        private void EnsureStyles()
        {
            if (_uiReady && _tPanel != null) return;
            _uiReady = true;

            try
            {
                _font = Font.CreateDynamicFontFromOSFont(
                    new string[] { "Microsoft YaHei UI", "Microsoft JhengHei UI", "Yu Gothic UI", "Malgun Gothic", "Segoe UI", "Arial" }, 14);
            }
            catch { _font = GUI.skin != null ? GUI.skin.font : null; }

            Color bg = new Color(0.11f, 0.14f, 0.19f, 0.94f);
            Color hdr = new Color(0.14f, 0.19f, 0.26f, 0.98f);
            Color card = new Color(0.15f, 0.20f, 0.27f, 0.92f);
            Color border = new Color(0.28f, 0.37f, 0.49f, 0.65f);
            Color btn = new Color(0.20f, 0.26f, 0.35f, 0.95f);
            Color btnHov = new Color(0.26f, 0.34f, 0.45f, 0.98f);
            Color accent = new Color(0.18f, 0.64f, 0.88f, 1.00f);
            Color accentSoft = new Color(0.16f, 0.40f, 0.56f, 0.95f);
            Color track = new Color(0.08f, 0.11f, 0.15f, 0.95f);
            Color text = new Color(0.95f, 0.97f, 1.00f, 1.00f);
            Color sub = new Color(0.70f, 0.78f, 0.88f, 1.00f);
            Color statusCol = new Color(0.56f, 0.86f, 0.72f, 1.00f);

            _tPanel = MakeRoundedTex(40, 12, bg, border, 1.2f);
            _tHeader = MakeRoundedTex(40, 12, hdr, Color.clear, 0f);
            _tCard = MakeRoundedTex(32, 9, card, border, 1.0f);
            _tBtn = MakeRoundedTex(28, 7, btn, Color.clear, 0f);
            _tBtnHover = MakeRoundedTex(28, 7, btnHov, Color.clear, 0f);
            _tAccent = MakeRoundedTex(28, 7, accent, Color.clear, 0f);
            _tAccentSoft = MakeRoundedTex(28, 7, accentSoft, Color.clear, 0f);
            _tTrack = MakeRoundedTex(16, 3, track, Color.clear, 0f);
            _tTrackFill = MakeRoundedTex(16, 3, accent, Color.clear, 0f);
            _tThumb = MakeThumbTex(24, accent, Color.white);
            _tLine = MakeSolid(border);
            _tWhite = MakeSolid(Color.white);
            _tGizmoDot = MakeCircleTex(24);

            _stPanel = MakeSlice(_tPanel, 12);
            _stHeader = MakeSlice(_tHeader, 12);
            _stCard = MakeSlice(_tCard, 9);
            _stTrack = MakeSlice(_tTrack, 3);
            _stTrackFill = MakeSlice(_tTrackFill, 3);

            _sTitle = MakeTextStyle(15, FontStyle.Bold, text, TextAnchor.MiddleLeft);
            _sSub = MakeTextStyle(12, FontStyle.Normal, sub, TextAnchor.MiddleLeft);
            _sStatus = MakeTextStyle(11, FontStyle.Normal, statusCol, TextAnchor.MiddleLeft);
            _sLabel = MakeTextStyle(13, FontStyle.Normal, text, TextAnchor.MiddleLeft);
            _sVal = MakeTextStyle(12, FontStyle.Normal, sub, TextAnchor.MiddleRight);

            _sBtn = MakeTextStyle(12, FontStyle.Normal, text, TextAnchor.MiddleCenter);
            _sBtn.normal.background = _tBtn;
            _sBtn.hover.background = _tBtnHover;
            _sBtn.active.background = _tAccentSoft;
            _sBtn.border = new RectOffset(7, 7, 7, 7);

            _sBtnAccent = MakeTextStyle(12, FontStyle.Bold, Color.white, TextAnchor.MiddleCenter);
            _sBtnAccent.normal.background = _tAccent;
            _sBtnAccent.hover.background = _tAccent;
            _sBtnAccent.border = new RectOffset(7, 7, 7, 7);

            _sBtnSoft = MakeTextStyle(12, FontStyle.Bold, text, TextAnchor.MiddleCenter);
            _sBtnSoft.normal.background = _tAccentSoft;
            _sBtnSoft.hover.background = _tAccentSoft;
            _sBtnSoft.border = new RectOffset(7, 7, 7, 7);

            _sTab = MakeTextStyle(12, FontStyle.Normal, sub, TextAnchor.MiddleCenter);
            _sTab.normal.background = _tBtn;
            _sTab.hover.background = _tBtnHover;
            _sTab.border = new RectOffset(7, 7, 7, 7);

            _sTabOn = MakeTextStyle(12, FontStyle.Bold, Color.white, TextAnchor.MiddleCenter);
            _sTabOn.normal.background = _tAccent;
            _sTabOn.border = new RectOffset(7, 7, 7, 7);

            _sListBtn = MakeTextStyle(11, FontStyle.Normal, text, TextAnchor.MiddleLeft);
            _sListBtn.wordWrap = false;
            _sListBtn.clipping = TextClipping.Clip;
            _sListBtn.padding = new RectOffset(8, 8, 2, 2);
            _sListBtn.normal.background = _tBtn;
            _sListBtn.hover.background = _tBtnHover;
            _sListBtn.active.background = _tAccentSoft;
            _sListBtn.border = new RectOffset(7, 7, 7, 7);

            _sListBtnOn = MakeTextStyle(11, FontStyle.Bold, Color.white, TextAnchor.MiddleLeft);
            _sListBtnOn.wordWrap = false;
            _sListBtnOn.clipping = TextClipping.Clip;
            _sListBtnOn.padding = new RectOffset(8, 8, 2, 2);
            _sListBtnOn.normal.background = _tAccent;
            _sListBtnOn.hover.background = _tAccent;
            _sListBtnOn.border = new RectOffset(7, 7, 7, 7);

            _sSingleLine = MakeTextStyle(12, FontStyle.Normal, text, TextAnchor.MiddleLeft);
            _sSingleLine.wordWrap = false;
            _sSingleLine.clipping = TextClipping.Clip;

            _sGizmoBadge = MakeTextStyle(11, FontStyle.Bold, Color.white, TextAnchor.MiddleCenter);
            _sGizmoBadge.wordWrap = false;

            _sField = new GUIStyle(GUI.skin.textField);
            _sField.font = _font;
            _sField.fontSize = 13;
            _sField.alignment = TextAnchor.MiddleLeft;
            _sField.normal.textColor = text;
            _sField.focused.textColor = Color.white;
            _sField.normal.background = _tTrack;
            _sField.focused.background = _tCard;
            _sField.border = new RectOffset(6, 6, 6, 6);
            _sField.padding = new RectOffset(8, 8, 4, 4);
        }

        private void OnGUI()
        {
            Event e = Event.current;
            if (e != null) PhotoStudioInputGuard.NoteGui(e.mousePosition);

            if (InPhotoMode && !OfficialUiHidden && !UIPhotoMode.TakingPicture && !_pendingTakePhoto && PhotoStudioCamera.GuideMode != 0)
            {
                EnsureStyles();
                PhotoStudioCamera.DrawCompositionGuides(_tWhite);
            }

            if (!PanelVisible || UIPhotoMode.TakingPicture || _pendingTakePhoto)
            {
                PhotoStudioInputGuard.TypingText = false;
                PhotoStudioPlacement.CancelGizmoDrag();
                return;
            }

            EnsureStyles();

            float s = Mathf.Clamp(_uiScale, 0.85f, 1.60f);
            float virtW = Screen.width / s;
            float virtH = Screen.height / s;
            _panelW = Mathf.Min(368f, virtW - 16f);
            _panelH = Mathf.Clamp(virtH - 64f, 420f, 720f);
            _posX = Mathf.Clamp(_posX, 8f, Mathf.Max(8f, virtW - _panelW - 8f));
            _posY = Mathf.Clamp(_posY, 8f, Mathf.Max(8f, virtH - _panelH - 8f));

            Rect win = new Rect(_posX, _posY, _panelW, _panelH);
            Rect screenWin = new Rect(_posX * s, _posY * s, _panelW * s, _panelH * s);
            PanelRect = screenWin;

            // 摆位页签激活时，在主面板下方绘制 3D 三色可拖拽坐标轴（原屏幕像素绘制，不遮挡面板，自动跳过面板区域点击）
            if (_tab == 3 && !OfficialUiHidden && !UIPhotoMode.TakingPicture && PhotoStudioPlacement.ShowGizmo)
            {
                PhotoStudioPlacement.DrawAndHandleGizmo(
                    GetActiveCamera(), CurrentFocusGuid, CurrentFocusVisual,
                    _tWhite, _tGizmoDot, _sGizmoBadge, screenWin);
            }
            else
            {
                PhotoStudioInputGuard.GizmoHover = false;
                PhotoStudioInputGuard.GizmoDrag = false;
            }

            if (e != null)
            {
                if (e.type == EventType.MouseDown && screenWin.Contains(e.mousePosition))
                    PhotoStudioInputGuard.UiDrag = true;
                else if (e.type == EventType.MouseUp)
                {
                    PhotoStudioInputGuard.UiDrag = false;
                    _activeSliderId = null;
                    // 严禁在此处清空 GUIUtility.hotControl = 0！否则会在 GUILayout.Button 收到 MouseUp 之前把它清空，导致所有按钮点不动！
                }
            }

            Matrix4x4 prevGuiMatrix = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(s, s, 1f));

            GUI.depth = -110;
            GUI.Box(win, GUIContent.none, _stPanel);

            Rect hdr = new Rect(win.x, win.y, win.width - 132f, 40f);
            HandleDrag(hdr);

            GUILayout.BeginArea(win);
            GUI.Box(new Rect(1f, 1f, _panelW - 2f, 40f), GUIContent.none, _stHeader);
            GUI.DrawTexture(new Rect(1f, 40f, _panelW - 2f, 1f), _tLine);
            GUI.Label(new Rect(14f, 0f, _panelW - 142f, 40f), "ParaPhotoStudio  v1.0.1", _sTitle);
            if (GUI.Button(new Rect(_panelW - 124f, 8f, 32f, 24f), PhotoStudioI18n.ToggleButtonLabel, _sBtn))
                ToggleLanguage();
            string scaleLbl = Mathf.RoundToInt(s * 100f).ToString(CultureInfo.InvariantCulture) + "%";
            if (GUI.Button(new Rect(_panelW - 88f, 8f, 46f, 24f), scaleLbl, _sBtn))
                CycleUiScale();
            if (GUI.Button(new Rect(_panelW - 36f, 7f, 26f, 26f), "×", _sBtn))
                _userHidden = true;

            GUILayout.Space(45f);

            // 顶部目标角色栏
            GUILayout.BeginHorizontal();
            GUILayout.Space(12f);
            string distTxt = CurrentFocusDist >= 0f ? (" (" + CurrentFocusDist.ToString("0.0", CultureInfo.InvariantCulture) + " m)") : "";
            string focusLbl = string.IsNullOrEmpty(CurrentFocusName) ? T("target_auto") : CurrentFocusName;
            GUILayout.Label(T("target_prefix") + focusLbl + distTxt, _sSub, GUILayout.Height(24f));
            if (GUILayout.Button(T("switch_target"), _sBtn, GUILayout.Width(68f), GUILayout.Height(24f)))
                CycleFocusCharacter();
            GUILayout.Space(12f);
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);

            int tabFontSz = PhotoStudioI18n.IsEn ? 11 : 12;
            _sTab.fontSize = tabFontSz;
            _sTabOn.fontSize = tabFontSz;

            // 主页签（布光 | 镜头 | 调色 | 摆位 | 动作 | 注视 | 预设）
            GUILayout.BeginHorizontal();
            GUILayout.Space(12f);
            if (GUILayout.Button(T("tab_light"), _tab == 0 ? _sTabOn : _sTab, GUILayout.Height(30f))) { _tab = 0; GUI.FocusControl(null); PhotoStudioPlacement.CancelGizmoDrag(); }
            GUILayout.Space(3f);
            if (GUILayout.Button(T("tab_lens"), _tab == 1 ? _sTabOn : _sTab, GUILayout.Height(30f))) { _tab = 1; GUI.FocusControl(null); PhotoStudioPlacement.CancelGizmoDrag(); }
            GUILayout.Space(3f);
            if (GUILayout.Button(T("tab_grade"), _tab == 2 ? _sTabOn : _sTab, GUILayout.Height(30f))) { _tab = 2; GUI.FocusControl(null); PhotoStudioPlacement.CancelGizmoDrag(); }
            GUILayout.Space(3f);
            if (GUILayout.Button(T("tab_move"), _tab == 3 ? _sTabOn : _sTab, GUILayout.Height(30f))) { _tab = 3; GUI.FocusControl(null); }
            GUILayout.Space(3f);
            if (GUILayout.Button(T("tab_pose"), _tab == 4 ? _sTabOn : _sTab, GUILayout.Height(30f)))
            {
                _tab = 4;
                GUI.FocusControl(null);
                PhotoStudioPlacement.CancelGizmoDrag();
                PhotoStudioExpressions.EnsureCatalogLoaded();
            }
            GUILayout.Space(3f);
            if (GUILayout.Button(T("tab_gaze"), _tab == 5 ? _sTabOn : _sTab, GUILayout.Height(30f))) { _tab = 5; GUI.FocusControl(null); PhotoStudioPlacement.CancelGizmoDrag(); }
            GUILayout.Space(3f);
            if (GUILayout.Button(T("tab_save"), _tab == 6 ? _sTabOn : _sTab, GUILayout.Height(30f)))
            {
                _tab = 6;
                GUI.FocusControl(null);
                PhotoStudioPlacement.CancelGizmoDrag();
                PhotoStudioPresets.EnsureLoaded();
                if (string.IsNullOrEmpty(_presetNameInput)) _presetNameInput = PhotoStudioPresets.SuggestNextName();
            }
            GUILayout.Space(12f);
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);

            _scroll = GUILayout.BeginScrollView(_scroll, GUIStyle.none, GUI.skin.verticalScrollbar, GUILayout.ExpandHeight(true));
            if (_tab == 0) DrawLightsTab();
            else if (_tab == 1) DrawCameraTab();
            else if (_tab == 2) DrawPostFxTab();
            else if (_tab == 3) DrawPlacementTab();
            else if (_tab == 4) DrawMotionTab();
            else if (_tab == 5) DrawLookAtTab();
            else DrawPresetsTab();
            GUILayout.EndScrollView();

            // 仅在异常时显示错误提示，正常态保持界面干净
            string errLine = BuildErrorLine();
            if (!string.IsNullOrEmpty(errLine))
            {
                GUILayout.Space(2f);
                GUILayout.BeginHorizontal();
                GUILayout.Space(12f);
                GUILayout.Label(errLine, _sStatus, GUILayout.Height(18f));
                GUILayout.Space(12f);
                GUILayout.EndHorizontal();
            }

            if (!string.IsNullOrEmpty(PhotoStudioCapture.LastNotice) && (Time.unscaledTime - PhotoStudioCapture.LastNoticeTime) < 5.0f)
            {
                GUILayout.Space(2f);
                GUILayout.BeginHorizontal();
                GUILayout.Space(12f);
                GUILayout.Label(PhotoStudioCapture.LastNotice, _sStatus, GUILayout.Height(18f));
                GUILayout.Space(12f);
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(4f);
            Rect sep = GUILayoutUtility.GetRect(_panelW - 24f, 1f);
            GUI.DrawTexture(new Rect(12f, sep.y, _panelW - 24f, 1f), _tLine);
            GUILayout.Space(6f);

            GUILayout.BeginHorizontal();
            GUILayout.Space(12f);
            string shutterLbl = _captureScale > 1
                ? (T("capture_hd") + " (" + _captureScale.ToString(CultureInfo.InvariantCulture) + "x)")
                : T("take_photo");
            if (GUILayout.Button(shutterLbl, _sBtnAccent, GUILayout.Height(28f)))
            {
                GUI.FocusControl(null);
                ExtendCaptureShield(0.60f);
                _pendingTakePhoto = true;
            }
            GUILayout.Space(5f);
            string resBtnLbl = _captureScale.ToString(CultureInfo.InvariantCulture) + "x";
            if (GUILayout.Button(resBtnLbl, _captureScale > 1 ? _sBtnSoft : _sBtn, GUILayout.Width(38f), GUILayout.Height(28f)))
            {
                GUI.FocusControl(null);
                CycleCaptureScale();
            }
            GUILayout.Space(5f);
            if (GUILayout.Button(_hideOfficialPanel ? T("show_official") : T("hide_official"),
                _hideOfficialPanel ? _sBtnSoft : _sBtn, GUILayout.Width(118f), GUILayout.Height(28f)))
            {
                GUI.FocusControl(null);
                ToggleHideOfficialPanel();
            }
            GUILayout.Space(12f);
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            GUILayout.Space(12f);
            GUILayout.Label(T("footer"), _sSub, GUILayout.Height(18f));
            GUILayout.EndHorizontal();
            GUILayout.Space(6f);

            GUILayout.EndArea();
            GUI.matrix = prevGuiMatrix;

            string focusedCtrl = GUI.GetNameOfFocusedControl();
            PhotoStudioInputGuard.TypingText =
                (_tab == 4 && focusedCtrl == "PPS_AnimSearch") ||
                (_tab == 6 && focusedCtrl == "PPS_PresetName");

            if (e != null && screenWin.Contains(e.mousePosition) && e.type == EventType.ScrollWheel)
                e.Use();
        }

        private void ToggleLanguage()
        {
            PhotoStudioI18n.Current = PhotoStudioI18n.IsEn ? PhotoLang.Zh : PhotoLang.En;
            try
            {
                if (_langCfg != null) _langCfg.Value = PhotoStudioI18n.CurrentCode;
            }
            catch { }
            if (string.IsNullOrEmpty(_presetNameInput) || _presetNameInput.StartsWith("预设 ") || _presetNameInput.StartsWith("Preset "))
                _presetNameInput = PhotoStudioPresets.SuggestNextName();
        }

        private void CycleUiScale()
        {
            int curIdx = 0;
            float bestDiff = float.MaxValue;
            for (int i = 0; i < UiScaleSteps.Length; i++)
            {
                float d = Mathf.Abs(UiScaleSteps[i] - _uiScale);
                if (d < bestDiff) { bestDiff = d; curIdx = i; }
            }
            int nextIdx = (curIdx + 1) % UiScaleSteps.Length;
            _uiScale = UiScaleSteps[nextIdx];
            try
            {
                if (_uiScaleCfg != null) _uiScaleCfg.Value = _uiScale;
            }
            catch { }
        }

        private string BuildErrorLine()
        {
            if (!string.IsNullOrEmpty(PhotoStudioCamera.LastError))
                return T("err_cam") + PhotoStudioCamera.LastError;
            if (!string.IsNullOrEmpty(PhotoStudioLights.LastError))
                return T("err_light") + PhotoStudioLights.LastError;
            if (!string.IsNullOrEmpty(PhotoStudioPostFX.LastError))
                return T("err_fx") + PhotoStudioPostFX.LastError;
            if (!string.IsNullOrEmpty(PhotoStudioPlacement.LastError))
                return T("err_place") + PhotoStudioPlacement.LastError;
            if (!string.IsNullOrEmpty(PhotoStudioExpressions.LastError))
                return T("err_motion") + PhotoStudioExpressions.LastError;
            if (!string.IsNullOrEmpty(PhotoStudioLookAt.LastError))
                return T("err_look") + PhotoStudioLookAt.LastError;
            return "";
        }

        private void DrawLightsTab()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(12f);
            GUILayout.BeginVertical();

            GUILayout.Label(T("light_presets"), _sSub);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("preset_rembrandt"), _sBtnSoft, GUILayout.Height(25f))) PhotoStudioLights.ApplyPreset(0);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("preset_sunset"), _sBtnSoft, GUILayout.Height(25f))) PhotoStudioLights.ApplyPreset(1);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("preset_tealgold"), _sBtnSoft, GUILayout.Height(25f))) PhotoStudioLights.ApplyPreset(2);
            GUILayout.EndHorizontal();
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("preset_coolback"), _sBtnSoft, GUILayout.Height(25f))) PhotoStudioLights.ApplyPreset(3);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("preset_cyber"), _sBtnSoft, GUILayout.Height(25f))) PhotoStudioLights.ApplyPreset(5);
            GUILayout.Space(4f);
            if (GUILayout.Button(PhotoStudioPostFX.DofEnabled ? T("dof_on") : T("dof_short"),
                PhotoStudioPostFX.DofEnabled ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                ToggleSmartBackgroundBlur();
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            float curTod = GetPhotoTimeOfDay();
            if (curTod >= 0f)
            {
                float newTod = curTod;
                float defTod = _entryTimeOfDay >= 0f ? _entryTimeOfDay : 720f;
                DrawSlider("L_tod", T("time_of_day"), ref newTod, 0f, 1439f, defTod, "HH:mm");
                if (Mathf.Abs(newTod - curTod) > 0.25f)
                    SetPhotoTimeOfDay(newTod);
            }
            DrawSlider("L_amb", T("ambient_bright"), ref PhotoStudioLights.AmbientMultiplier, 0.00f, 1.60f, 1.0f, "x");

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(PhotoStudioLights.LockLightAnchor ? T("lock_lights_on") : T("lock_lights_off"),
                PhotoStudioLights.LockLightAnchor ? _sBtnSoft : _sBtn, GUILayout.Height(25f)))
            {
                PhotoStudioLights.LockLightAnchor = !PhotoStudioLights.LockLightAnchor;
                if (PhotoStudioLights.LockLightAnchor)
                    PhotoStudioLights.ReanchorToCurrentTarget(CurrentFocusVisual, GetActiveCamera(), CurrentFocusName);
            }
            GUILayout.Space(5f);
            if (GUILayout.Button(T("align_lights"), _sBtn, GUILayout.Height(25f)))
                PhotoStudioLights.ReanchorToCurrentTarget(CurrentFocusVisual, GetActiveCamera(), CurrentFocusName);
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);

            // 3 盏物理影棚灯 + 永劫同款角色菲涅尔轮廓光（第 4 格）
            string[] slotKeys = new string[] { "slot_key", "slot_rim", "slot_fill" };
            GUILayout.BeginHorizontal();
            for (int i = 0; i < PhotoStudioLights.Slots.Length; i++)
            {
                StudioLightSlot sl = PhotoStudioLights.Slots[i];
                string slotName = i < slotKeys.Length ? T(slotKeys[i]) : sl.Name;
                string lbl = (sl.Enabled ? "● " : "○ ") + slotName;
                if (GUILayout.Button(lbl, PhotoStudioLights.SelectedSlot == i ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
                    PhotoStudioLights.SelectedSlot = i;
                GUILayout.Space(4f);
            }
            string rimTabLbl = (PhotoStudioRimLight.AnyEnabled ? "● " : "") + T("slot_rim_fresnel");
            if (GUILayout.Button(rimTabLbl, PhotoStudioLights.SelectedSlot == 3 ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
                PhotoStudioLights.SelectedSlot = 3;
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);

            if (PhotoStudioLights.SelectedSlot == 3)
            {
                DrawRimLightSection();
                GUILayout.EndVertical();
                GUILayout.Space(12f);
                GUILayout.EndHorizontal();
                return;
            }

            StudioLightSlot cur = PhotoStudioLights.Slots[Mathf.Clamp(PhotoStudioLights.SelectedSlot, 0, PhotoStudioLights.Slots.Length - 1)];

            // 单灯开关与模式
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(cur.Enabled ? T("light_on") : T("light_off"), cur.Enabled ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
            {
                cur.Enabled = !cur.Enabled;
                PhotoStudioLights.ResetSessionDiag();
                LogBoth("Slot " + cur.Name + " enabled=" + cur.Enabled + " mode=" + cur.LightMode);
            }
            GUILayout.Space(5f);
            string modeLbl = T("lmode_" + Mathf.Clamp(cur.LightMode, 0, 3));
            if (GUILayout.Button(modeLbl, _sBtn, GUILayout.Height(28f)))
                cur.LightMode = (cur.LightMode + 1) % 4;
            GUILayout.Space(5f);
            if (GUILayout.Button(cur.FollowCamera ? T("follow_cam") : T("orbit_char"), _sBtn, GUILayout.Height(28f)))
                cur.FollowCamera = !cur.FollowCamera;
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);
            if (cur.LightMode == 3)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(cur.CastShadows ? T("shadows_on") : T("shadows_off"),
                    cur.CastShadows ? _sBtnSoft : _sBtn, GUILayout.Height(25f)))
                    cur.CastShadows = !cur.CastShadows;
                GUILayout.Space(5f);
                if (GUILayout.Button(PhotoStudioLights.MainLightPassWalls ? T("pass_walls_on") : T("pass_walls_off"),
                    PhotoStudioLights.MainLightPassWalls ? _sBtnSoft : _sBtn, GUILayout.Height(25f)))
                    PhotoStudioLights.MainLightPassWalls = !PhotoStudioLights.MainLightPassWalls;
                GUILayout.EndHorizontal();
                GUILayout.Space(4f);
            }

            DrawSlider("L_ang", T("l_angle"), ref cur.AngleDeg, -180f, 180f, 48f, "°");
            DrawSlider("L_h", cur.LightMode == 3 ? T("l_elev") : T("l_height"), ref cur.HeightOffset, -1.2f, 2.0f, 0.85f, "m");
            if (cur.LightMode != 2 && cur.LightMode != 3)
            {
                DrawSlider("L_dist", T("l_dist"), ref cur.Distance, 0.3f, 8.0f, 1.35f, "m");
                DrawSlider("L_panx", T("l_panx"), ref cur.PanX, -4.0f, 4.0f, 0f, "m");
                DrawSlider("L_panz", T("l_panz"), ref cur.PanZ, -4.0f, 4.0f, 0f, "m");
            }
            float maxInt = (cur.LightMode == 3) ? 15f : 30f;
            DrawSlider("L_int", T("l_int"), ref cur.Intensity, 0f, maxInt, 3.0f, "");
            if (cur.LightMode != 2 && cur.LightMode != 3)
                DrawSlider("L_rng", T("l_range"), ref cur.Range, 1f, 16f, 4.5f, "m");
            if (cur.LightMode == 1)
            {
                DrawSlider("L_spot", T("l_spot"), ref cur.SpotAngle, 6f, 110f, 36f, "°");
                DrawSlider("L_crisp", T("l_crisp"), ref cur.SpotCrispness, 0.15f, 0.96f, 0.80f, "");
            }
            if (cur.LightMode == 3 && cur.CastShadows)
                DrawSlider("L_shd", T("l_shd"), ref cur.ShadowStrength, 0f, 1f, 0.92f, "");

            if (cur.LightMode == 3)
            {
                GUILayout.Space(4f);
                GUILayout.Label(T("gobo_sec"), _sSub);
                GUILayout.Space(3f);
                GUILayout.BeginHorizontal();
                for (int gm = 0; gm < 4; gm++)
                {
                    if (GUILayout.Button(T("gobo_" + gm), PhotoStudioLights.GoboMode == gm ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
                    {
                        PhotoStudioLights.GoboMode = gm;
                        if (gm != 0) cur.CastShadows = true;
                    }
                    if (gm < 3) GUILayout.Space(3f);
                }
                GUILayout.EndHorizontal();

                if (PhotoStudioLights.GoboMode != 0)
                {
                    GUILayout.Space(3f);
                    DrawSlider("L_gsize", T("gobo_size"), ref PhotoStudioLights.GoboSize, 0.30f, 4.00f, 1.35f, "m");
                    if (PhotoStudioLights.GoboMode == 2)
                        DrawSlider("L_gslats", T("gobo_slats"), ref PhotoStudioLights.GoboBlindsCount, 4f, 64f, 12f, "int");
                    DrawSlider("L_gpanx", T("l_panx"), ref cur.PanX, -4.0f, 4.0f, 0f, "m");
                    DrawSlider("L_gpany", T("gobo_y"), ref PhotoStudioLights.GoboOffsetY, -2.0f, 2.0f, 0f, "m");
                    if (PhotoStudioLights.GoboMode != 1)
                        DrawSlider("L_groll", T("gobo_roll"), ref PhotoStudioLights.GoboRollDeg, -90f, 90f, 0f, "°");
                }
            }

            GUILayout.Space(4f);
            GUILayout.Label(T("l_color_sec"), _sSub);
            GUILayout.Space(4f);

            for (int row = 0; row < 2; row++)
            {
                GUILayout.BeginHorizontal();
                for (int col = 0; col < 3; col++)
                {
                    int idx = row * 3 + col;
                    if (GUILayout.Button(T("cpre_" + idx), _sBtn, GUILayout.Height(24f)))
                        cur.Color = PhotoStudioLights.ColorPresets[idx];
                    if (col < 2) GUILayout.Space(4f);
                }
                GUILayout.EndHorizontal();
                if (row == 0) GUILayout.Space(4f);
            }

            GUILayout.Space(4f);
            Rect swRect = GUILayoutUtility.GetRect(_panelW - 44f, 14f);
            Color prevC = GUI.color;
            GUI.color = cur.Color;
            GUI.DrawTexture(swRect, _tWhite);
            GUI.color = prevC;

            float r = cur.Color.r, g = cur.Color.g, b = cur.Color.b;
            DrawSlider("L_r", T("col_r"), ref r, 0f, 1f, 1f, "");
            DrawSlider("L_g", T("col_g"), ref g, 0f, 1f, 0.92f, "");
            DrawSlider("L_b", T("col_b"), ref b, 0f, 1f, 0.82f, "");
            cur.Color = new Color(r, g, b, 1f);

            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(PhotoStudioLights.ShowGizmos ? T("gizmo_show") : T("gizmo_hide"),
                PhotoStudioLights.ShowGizmos ? _sBtnSoft : _sBtn, GUILayout.Height(26f)))
                PhotoStudioLights.ShowGizmos = !PhotoStudioLights.ShowGizmos;
            GUILayout.Space(5f);
            if (GUILayout.Button(T("reset_lights"), _sBtn, GUILayout.Height(26f)))
                PhotoStudioLights.ApplyPreset(4);
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
            GUILayout.Space(12f);
            GUILayout.EndHorizontal();
        }

        private void DrawRimLightSection()
        {
            // 轮廓灯 1 / 轮廓灯 2 切换（支持双色左右撞色轮廓光）
            GUILayout.BeginHorizontal();
            for (int i = 0; i < PhotoStudioRimLight.Slots.Length; i++)
            {
                RimLightSlot rs = PhotoStudioRimLight.Slots[i];
                string lbl = (rs.Enabled ? "● " : "○ ") + T(i == 0 ? "rim_1" : "rim_2");
                if (GUILayout.Button(lbl, PhotoStudioRimLight.SelectedRim == i ? _sBtnAccent : _sBtn, GUILayout.Height(26f)))
                    PhotoStudioRimLight.SelectedRim = i;
                if (i == 0) GUILayout.Space(5f);
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);
            RimLightSlot cur = PhotoStudioRimLight.Slots[Mathf.Clamp(PhotoStudioRimLight.SelectedRim, 0, PhotoStudioRimLight.Slots.Length - 1)];

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(cur.Enabled ? T("rim_on") : T("rim_off"),
                cur.Enabled ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
            {
                cur.Enabled = !cur.Enabled;
            }
            GUILayout.Space(5f);
            if (GUILayout.Button(PhotoStudioRimLight.ApplyToAllNearby ? T("rim_scope_all") : T("rim_scope_one"),
                PhotoStudioRimLight.ApplyToAllNearby ? _sBtnSoft : _sBtn, GUILayout.Height(28f)))
            {
                PhotoStudioRimLight.ApplyToAllNearby = !PhotoStudioRimLight.ApplyToAllNearby;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            float defAng = PhotoStudioRimLight.SelectedRim == 0 ? -75f : 82f;
            float defElev = PhotoStudioRimLight.SelectedRim == 0 ? 28f : 18f;
            DrawSlider("RIM_ang", T("l_angle"), ref cur.AngleDeg, -180f, 180f, defAng, "°");
            DrawSlider("RIM_elev", T("rim_elev"), ref cur.ElevationDeg, -75f, 75f, defElev, "°");
            DrawSlider("RIM_w", T("rim_width"), ref cur.Width, 0.05f, 1.00f, 0.46f, "");
            DrawSlider("RIM_sh", T("rim_sharp"), ref cur.Sharpness, 0.05f, 0.98f, 0.62f, "");
            DrawSlider("RIM_cov", T("rim_cov"), ref cur.Coverage, 0.05f, 1.00f, 0.56f, "");
            DrawSlider("RIM_int", T("rim_int"), ref cur.Intensity, 0f, 6.00f, 1.80f, "");

            GUILayout.Space(4f);
            GUILayout.Label(T("l_color_sec"), _sSub);
            GUILayout.Space(4f);

            for (int row = 0; row < 2; row++)
            {
                GUILayout.BeginHorizontal();
                for (int col = 0; col < 3; col++)
                {
                    int idx = row * 3 + col;
                    if (GUILayout.Button(T("cpre_" + idx), _sBtn, GUILayout.Height(24f)))
                        cur.Color = PhotoStudioLights.ColorPresets[idx];
                    if (col < 2) GUILayout.Space(4f);
                }
                GUILayout.EndHorizontal();
                if (row == 0) GUILayout.Space(4f);
            }

            GUILayout.Space(4f);
            Rect swRect = GUILayoutUtility.GetRect(_panelW - 44f, 14f);
            Color prevC = GUI.color;
            GUI.color = cur.Color;
            GUI.DrawTexture(swRect, _tWhite);
            GUI.color = prevC;

            float r = cur.Color.r, g = cur.Color.g, b = cur.Color.b;
            DrawSlider("RIM_r", T("col_r"), ref r, 0f, 1f, 1f, "");
            DrawSlider("RIM_g", T("col_g"), ref g, 0f, 1f, 0.78f, "");
            DrawSlider("RIM_b", T("col_b"), ref b, 0f, 1f, 0.42f, "");
            cur.Color = new Color(r, g, b, 1f);

            GUILayout.Space(6f);
            if (GUILayout.Button(T("rim_reset"), _sBtn, GUILayout.Height(26f)))
                PhotoStudioRimLight.ResetDefaults();
        }

        private void DrawCameraTab()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(12f);
            GUILayout.BeginVertical();

            GUILayout.Label(T("lens_optics"), _sSub);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("24 mm", PhotoStudioCamera.FovOverride && Mathf.Abs(PhotoStudioCamera.TargetFov - 53f) < 1.5f ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
            { PhotoStudioCamera.FovOverride = true; PhotoStudioCamera.TargetFov = 53f; }
            GUILayout.Space(4f);
            if (GUILayout.Button("35 mm", PhotoStudioCamera.FovOverride && Mathf.Abs(PhotoStudioCamera.TargetFov - 38f) < 1.5f ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
            { PhotoStudioCamera.FovOverride = true; PhotoStudioCamera.TargetFov = 38f; }
            GUILayout.Space(4f);
            if (GUILayout.Button("50 mm", PhotoStudioCamera.FovOverride && Mathf.Abs(PhotoStudioCamera.TargetFov - 27f) < 1.5f ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
            { PhotoStudioCamera.FovOverride = true; PhotoStudioCamera.TargetFov = 27f; }
            GUILayout.Space(4f);
            if (GUILayout.Button("85 mm", PhotoStudioCamera.FovOverride && Mathf.Abs(PhotoStudioCamera.TargetFov - 16f) < 1.5f ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
            { PhotoStudioCamera.FovOverride = true; PhotoStudioCamera.TargetFov = 16f; }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            float prevFov = PhotoStudioCamera.TargetFov;
            float defFov = PhotoStudioCamera.LastNativeFov > 5f ? PhotoStudioCamera.LastNativeFov : 45f;
            DrawSlider("CAM_fov", T("fov_lbl"), ref PhotoStudioCamera.TargetFov, 15f, 95f, defFov, "°");
            if (Mathf.Abs(PhotoStudioCamera.TargetFov - prevFov) > 0.01f)
                PhotoStudioCamera.FovOverride = Mathf.Abs(PhotoStudioCamera.TargetFov - defFov) > 0.2f;

            DrawSlider("CAM_roll", T("roll_lbl"), ref PhotoStudioCamera.RollDeg, -90f, 90f, 0f, "°");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("-15°", _sBtn, GUILayout.Height(24f))) PhotoStudioCamera.RollDeg = -15f;
            GUILayout.Space(4f);
            if (GUILayout.Button("0°", _sBtn, GUILayout.Height(24f))) PhotoStudioCamera.RollDeg = 0f;
            GUILayout.Space(4f);
            if (GUILayout.Button("+15°", _sBtn, GUILayout.Height(24f))) PhotoStudioCamera.RollDeg = 15f;
            GUILayout.Space(4f);
            if (GUILayout.Button("+90°", _sBtn, GUILayout.Height(24f))) PhotoStudioCamera.RollDeg = 90f;
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(PhotoStudioCamera.KeepSceneryVisible ? T("keep_scenery_on") : T("keep_scenery_off"),
                PhotoStudioCamera.KeepSceneryVisible ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
            {
                PhotoStudioCamera.KeepSceneryVisible = !PhotoStudioCamera.KeepSceneryVisible;
                try { if (_keepSceneryCfg != null) _keepSceneryCfg.Value = PhotoStudioCamera.KeepSceneryVisible; }
                catch { }
            }
            GUILayout.Space(5f);
            if (GUILayout.Button(T("reset_lens"), _sBtn, GUILayout.Width(96f), GUILayout.Height(25f)))
                PhotoStudioCamera.ResetToVanilla();
            GUILayout.EndHorizontal();

            GUILayout.Space(10f);
            GUILayout.Label(T("guides_sec"), _sSub);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("guide_off"), PhotoStudioCamera.GuideMode == 0 ? _sBtnAccent : _sBtn, GUILayout.Height(26f))) PhotoStudioCamera.GuideMode = 0;
            GUILayout.Space(4f);
            if (GUILayout.Button(T("guide_thirds"), PhotoStudioCamera.GuideMode == 1 ? _sBtnAccent : _sBtn, GUILayout.Height(26f))) PhotoStudioCamera.GuideMode = 1;
            GUILayout.Space(4f);
            if (GUILayout.Button("9:16", PhotoStudioCamera.GuideMode == 2 ? _sBtnAccent : _sBtn, GUILayout.Height(26f))) PhotoStudioCamera.GuideMode = 2;
            GUILayout.Space(4f);
            if (GUILayout.Button(T("guide_cross"), PhotoStudioCamera.GuideMode == 3 ? _sBtnAccent : _sBtn, GUILayout.Height(26f))) PhotoStudioCamera.GuideMode = 3;
            GUILayout.EndHorizontal();

            GUILayout.Space(10f);
            GUILayout.Label(T("dof_sec"), _sSub);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(PhotoStudioPostFX.DofEnabled ? T("dof_toggle_on") : T("dof_toggle_off"),
                PhotoStudioPostFX.DofEnabled ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
                ToggleSmartBackgroundBlur();
            GUILayout.Space(5f);
            if (GUILayout.Button(PhotoStudioPostFX.DofAutoTrack ? T("autofocus_on") : T("autofocus_off"),
                PhotoStudioPostFX.DofAutoTrack ? _sBtnSoft : _sBtn, GUILayout.Height(28f)))
                PhotoStudioPostFX.DofAutoTrack = !PhotoStudioPostFX.DofAutoTrack;
            GUILayout.EndHorizontal();

            if (PhotoStudioPostFX.DofEnabled)
            {
                GUILayout.Space(4f);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(T("dof_mode_bg"), PhotoStudioPostFX.DofMode == 0 ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                    PhotoStudioPostFX.DofMode = 0;
                GUILayout.Space(4f);
                if (GUILayout.Button(T("dof_mode_bokeh"), PhotoStudioPostFX.DofMode == 1 ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                    PhotoStudioPostFX.DofMode = 1;
                GUILayout.EndHorizontal();

                if (PhotoStudioPostFX.DofAutoTrack)
                {
                    GUILayout.Space(4f);
                    GUILayout.BeginHorizontal();
                    string dofPinName = string.IsNullOrEmpty(PhotoStudioPostFX.DofPinnedName) ? CurrentFocusName : PhotoStudioPostFX.DofPinnedName;
                    GUILayout.Label(T("dof_target") + dofPinName, _sSingleLine, GUILayout.Height(24f));
                    if (GUILayout.Button(T("dof_pin_btn"), _sBtnSoft, GUILayout.Width(94f), GUILayout.Height(24f)))
                        PhotoStudioPostFX.PinDofToCurrentTarget();
                    GUILayout.EndHorizontal();
                }

                if (PhotoStudioPostFX.LastDofStartZ > 0f)
                {
                    string dofInfo = PhotoStudioPostFX.DofMode == 0
                        ? (T("dof_info_depth") + PhotoStudioPostFX.LastFaceZ.ToString("0.00", CultureInfo.InvariantCulture)
                           + T("dof_info_sharp") + PhotoStudioPostFX.LastDofStartZ.ToString("0.00", CultureInfo.InvariantCulture) + " m")
                        : (T("dof_info_plane") + PhotoStudioPostFX.LastDofStartZ.ToString("0.00", CultureInfo.InvariantCulture)
                           + " m · f/" + PhotoStudioPostFX.DofAperture.ToString("0.0", CultureInfo.InvariantCulture)
                           + " · " + PhotoStudioPostFX.DofFocalLength.ToString("0", CultureInfo.InvariantCulture) + " mm");
                    GUILayout.Label(dofInfo, _sStatus);
                }

                if (!PhotoStudioPostFX.DofAutoTrack)
                    DrawSlider("DOF_man", T("dof_man"), ref PhotoStudioPostFX.DofManualFocus, 0.30f, 15.0f, 1.50f, "m");

                if (PhotoStudioPostFX.DofMode == 0)
                {
                    if (PhotoStudioPostFX.DofAutoTrack)
                        DrawSlider("DOF_mrg", T("dof_margin"), ref PhotoStudioPostFX.DofCharMargin, -0.40f, 2.50f, 0.20f, "m");
                    DrawSlider("DOF_fal", T("dof_falloff"), ref PhotoStudioPostFX.DofFalloff, 0.20f, 6.00f, 1.40f, "m");
                    DrawSlider("DOF_rad", T("dof_radius"), ref PhotoStudioPostFX.DofGaussianRadius, 0.50f, 1.50f, 1.35f, "");
                }
                else
                {
                    if (PhotoStudioPostFX.DofAutoTrack)
                        DrawSlider("DOF_boff", T("dof_boff"), ref PhotoStudioPostFX.DofBokehOffset, -0.50f, 0.50f, 0.00f, "m");
                    DrawSlider("DOF_ap", T("dof_ap"), ref PhotoStudioPostFX.DofAperture, 1.2f, 16.0f, 3.6f, "");
                    DrawSlider("DOF_fl", T("dof_fl"), ref PhotoStudioPostFX.DofFocalLength, 20f, 200f, 55f, "");
                }
            }

            GUILayout.EndVertical();
            GUILayout.Space(12f);
            GUILayout.EndHorizontal();
        }

        private void DrawPostFxTab()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(12f);
            GUILayout.BeginVertical();

            GUILayout.Label(T("grade_sec"), _sSub);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(PhotoStudioPostFX.Enabled ? T("grade_on") : T("grade_off"),
                PhotoStudioPostFX.Enabled ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
            {
                PhotoStudioPostFX.Enabled = !PhotoStudioPostFX.Enabled;
                if (!PhotoStudioPostFX.Enabled && !PhotoStudioPostFX.DofEnabled) PhotoStudioPostFX.DestroyVolume();
                else if (PhotoStudioPostFX.ActiveGradeName == "默认") PhotoStudioPostFX.ActiveGradeName = "自定义";
            }
            GUILayout.Space(5f);
            if (GUILayout.Button(PhotoStudioPostFX.UseAces ? T("aces_on") : T("aces_off"),
                PhotoStudioPostFX.UseAces ? _sBtnSoft : _sBtn, GUILayout.Height(28f)))
                PhotoStudioPostFX.UseAces = !PhotoStudioPostFX.UseAces;
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("preset_rembrandt"), _sBtnSoft, GUILayout.Height(24f))) PhotoStudioPostFX.ApplyGradePreset(0);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("preset_sunset"), _sBtnSoft, GUILayout.Height(24f))) PhotoStudioPostFX.ApplyGradePreset(1);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("preset_tealgold"), _sBtnSoft, GUILayout.Height(24f))) PhotoStudioPostFX.ApplyGradePreset(2);
            GUILayout.EndHorizontal();
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("preset_coolback"), _sBtnSoft, GUILayout.Height(24f))) PhotoStudioPostFX.ApplyGradePreset(3);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("preset_cyber"), _sBtnSoft, GUILayout.Height(24f))) PhotoStudioPostFX.ApplyGradePreset(5);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("reset_grade"), _sBtn, GUILayout.Height(24f))) PhotoStudioPostFX.ApplyGradePreset(4);
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);
            GUILayout.Label(T("ao_sec"), _sSub);
            DrawSlider("FX_hbao", T("ao_int"), ref PhotoStudioPostFX.HbaoIntensity, 0f, 2.5f, 0.80f, "");
            DrawSlider("FX_hrad", T("ao_rad"), ref PhotoStudioPostFX.HbaoRadius, 0.15f, 1.50f, 0.50f, "m");
            DrawSlider("FX_bleed", T("ao_bleed"), ref PhotoStudioPostFX.ColorBleedSat, 0f, 3.0f, 1.20f, "");
            DrawSlider("FX_sss", T("ao_skin"), ref PhotoStudioPostFX.SkinWarmGamma, 0f, 0.25f, 0.04f, "");

            GUILayout.Space(4f);
            GUILayout.Label(T("tone_sec"), _sSub);
            DrawSlider("FX_shd", T("shd_depth"), ref PhotoStudioPostFX.ShadowDepth, -0.75f, 0.40f, -0.22f, "");
            DrawSlider("FX_lift", T("shd_lift"), ref PhotoStudioPostFX.BlackCrush, -0.08f, 0.08f, 0.014f, "");
            DrawSlider("FX_con", T("contrast"), ref PhotoStudioPostFX.Contrast, -30f, 55f, 10f, "");
            DrawSlider("FX_exp", T("exposure"), ref PhotoStudioPostFX.PostExposure, -1.5f, 1.5f, 0.00f, "");
            DrawSlider("FX_sat", T("saturation"), ref PhotoStudioPostFX.Saturation, -60f, 60f, 2f, "");
            DrawSlider("FX_temp", T("temp"), ref PhotoStudioPostFX.Temperature, -60f, 60f, 0f, "");

            GUILayout.Space(4f);
            GUILayout.Label(T("bloom_sec"), _sSub);
            DrawSlider("FX_blm", T("bloom_int"), ref PhotoStudioPostFX.BloomIntensity, 0f, 4.0f, 0.65f, "");
            DrawSlider("FX_bth", T("bloom_thr"), ref PhotoStudioPostFX.BloomThreshold, 0.25f, 1.40f, 0.68f, "");
            DrawSlider("FX_bsc", T("bloom_sct"), ref PhotoStudioPostFX.BloomScatter, 0.35f, 0.95f, 0.80f, "");
            DrawSlider("FX_vig", T("vig_int"), ref PhotoStudioPostFX.VignetteIntensity, 0f, 0.80f, 0.30f, "");
            DrawSlider("FX_vsmo", T("vig_smo"), ref PhotoStudioPostFX.VignetteSmoothness, 0.20f, 0.95f, 0.62f, "");
            DrawSlider("FX_grn", T("grain"), ref PhotoStudioPostFX.FilmGrain, 0f, 0.50f, 0.08f, "");

            GUILayout.Space(4f);
            if (GUILayout.Button(PhotoStudioPostFX.UseSplitToning ? T("split_on") : T("split_off"),
                PhotoStudioPostFX.UseSplitToning ? _sBtnSoft : _sBtn, GUILayout.Height(25f)))
                PhotoStudioPostFX.UseSplitToning = !PhotoStudioPostFX.UseSplitToning;
            if (PhotoStudioPostFX.UseSplitToning)
                DrawSlider("FX_sbal", T("split_bal"), ref PhotoStudioPostFX.SplitBalance, -80f, 80f, 0f, "");

            GUILayout.EndVertical();
            GUILayout.Space(12f);
            GUILayout.EndHorizontal();
        }

        private void DrawPlacementTab()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(12f);
            GUILayout.BeginVertical();

            if (CurrentFocusVisual == null || CurrentFocusGuid == 0UL)
            {
                GUILayout.Space(8f);
                GUILayout.Label(T("no_char"), _sSub);
                GUILayout.EndVertical();
                GUILayout.Space(12f);
                GUILayout.EndHorizontal();
                return;
            }

            Camera cam = GetActiveCamera();
            ulong charGuid = CurrentFocusGuid;
            CharacterVisual charVis = CurrentFocusVisual;
            CharPlacementState st = PhotoStudioPlacement.GetOrCreateState(charGuid, charVis);

            // 1) 坐标系模式
            GUILayout.Label(T("coord_sec"), _sSub);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            for (int m = 0; m < 3; m++)
            {
                if (GUILayout.Button(T("coord_" + m),
                    PhotoStudioPlacement.CoordMode == m ? _sBtnAccent : _sBtn, GUILayout.Height(26f)))
                    PhotoStudioPlacement.CoordMode = m;
                if (m < 2) GUILayout.Space(4f);
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);

            // 2) 精度、3D 坐标轴与防原版误拖开关
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(PhotoStudioPlacement.FineMode ? T("prec_fine") : T("prec_std"),
                PhotoStudioPlacement.FineMode ? _sBtnAccent : _sBtnSoft, GUILayout.Height(26f)))
                PhotoStudioPlacement.SetFineMode(!PhotoStudioPlacement.FineMode, charGuid, charVis);
            GUILayout.Space(5f);
            if (GUILayout.Button(PhotoStudioPlacement.ShowGizmo ? T("axis_on") : T("axis_off"),
                PhotoStudioPlacement.ShowGizmo ? _sBtnSoft : _sBtn, GUILayout.Height(26f)))
            {
                PhotoStudioPlacement.ShowGizmo = !PhotoStudioPlacement.ShowGizmo;
                if (!PhotoStudioPlacement.ShowGizmo) PhotoStudioPlacement.CancelGizmoDrag();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            if (GUILayout.Button(PhotoStudioPlacement.LockVanillaDrag ? T("lock_drag_on") : T("lock_drag_off"),
                PhotoStudioPlacement.LockVanillaDrag ? _sBtnSoft : _sBtn, GUILayout.Height(25f)))
                PhotoStudioPlacement.LockVanillaDrag = !PhotoStudioPlacement.LockVanillaDrag;

            GUILayout.Space(8f);

            // 3) 多轴平移（红 X 左右 / 蓝 Z 前后 / 绿 Y 高度）
            GUILayout.Label(T("move_sec"), _sSub);
            Vector3 disp = PhotoStudioPlacement.GetDisplayOffset(cam, st);
            bool fine = PhotoStudioPlacement.FineMode;
            float rangeXZ = fine ? 0.30f : 3.50f;
            float minY = fine ? -0.30f : -1.50f;
            float maxY = fine ? 0.30f : 2.00f;
            float posStep = fine ? 0.005f : 0.05f;
            int posDec = fine ? 3 : 2;

            float xVal = Mathf.Clamp(disp.x, -rangeXZ, rangeXZ);
            float prevX = xVal;
            DrawNudgeSlider("PL_x", T("axis_x"), ref xVal, -rangeXZ, rangeXZ, 0f, " m", posDec, posStep);
            if (Mathf.Abs(xVal - prevX) > 0.00005f)
                PhotoStudioPlacement.ApplyDisplayAxisDelta(cam, st, 0, xVal - prevX);

            float zVal = Mathf.Clamp(disp.z, -rangeXZ, rangeXZ);
            float prevZ = zVal;
            DrawNudgeSlider("PL_z", T("axis_z"), ref zVal, -rangeXZ, rangeXZ, 0f, " m", posDec, posStep);
            if (Mathf.Abs(zVal - prevZ) > 0.00005f)
                PhotoStudioPlacement.ApplyDisplayAxisDelta(cam, st, 2, zVal - prevZ);

            float yVal = Mathf.Clamp(disp.y, minY, maxY);
            float prevY = yVal;
            DrawNudgeSlider("PL_y", T("axis_y"), ref yVal, minY, maxY, 0f, " m", posDec, posStep);
            if (Mathf.Abs(yVal - prevY) > 0.00005f)
                PhotoStudioPlacement.ApplyDisplayAxisDelta(cam, st, 1, yVal - prevY);

            if (fine)
            {
                GUILayout.Space(2f);
                if (GUILayout.Button(T("recenter_fine"), _sBtn, GUILayout.Height(24f)))
                    PhotoStudioPlacement.RecenterFineAnchor(charGuid, charVis);
            }

            GUILayout.Space(8f);

            // 4) 三轴旋转（水平 / 俯仰 / 倾斜）
            GUILayout.Label(T("rot_sec"), _sSub);
            float rotStep = fine ? 1f : 5f;

            float yaw = st.YawOffsetDeg;
            float prevYaw = yaw;
            DrawNudgeSlider("PL_yaw", T("rot_yaw"), ref yaw, -180f, 180f, 0f, "°", 0, rotStep);
            if (Mathf.Abs(yaw - prevYaw) > 0.01f)
            {
                st.YawOffsetDeg = yaw;
                st.Modified = true;
                PhotoStudioPlacement.ApplySingle(st);
            }

            float pitch = st.PitchOffsetDeg;
            float prevPitch = pitch;
            DrawNudgeSlider("PL_pit", T("rot_pitch"), ref pitch, -90f, 90f, 0f, "°", 0, rotStep);
            if (Mathf.Abs(pitch - prevPitch) > 0.01f)
            {
                st.PitchOffsetDeg = pitch;
                st.Modified = true;
                PhotoStudioPlacement.ApplySingle(st);
            }

            float roll = st.RollOffsetDeg;
            float prevRoll = roll;
            DrawNudgeSlider("PL_rol", T("rot_roll"), ref roll, -90f, 90f, 0f, "°", 0, rotStep);
            if (Mathf.Abs(roll - prevRoll) > 0.01f)
            {
                st.RollOffsetDeg = roll;
                st.Modified = true;
                PhotoStudioPlacement.ApplySingle(st);
            }

            GUILayout.Space(8f);

            // 5) 快捷摆位
            GUILayout.Label(T("quick_sec"), _sSub);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("face_cam"), _sBtnSoft, GUILayout.Height(26f)))
                PhotoStudioPlacement.FaceCamera(cam, charGuid, charVis, false);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("back_cam"), _sBtn, GUILayout.Height(26f)))
                PhotoStudioPlacement.FaceCamera(cam, charGuid, charVis, true);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("to_cam"), _sBtnSoft, GUILayout.Height(26f)))
                PhotoStudioPlacement.MoveInFrontOfCamera(cam, charGuid, charVis);
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            ulong companionGuid = ResolveCompanionGuid(charGuid);
            CharacterVisual companionVis = ResolveVisualByGuid(companionGuid);
            if (GUILayout.Button(T("to_comp"), companionVis != null ? _sBtnSoft : _sBtn, GUILayout.Height(26f)))
            {
                if (companionVis != null)
                    PhotoStudioPlacement.MoveBesidePrimary(charGuid, charVis, companionGuid, companionVis);
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("reset_cur"), _sBtn, GUILayout.Height(26f)))
                PhotoStudioPlacement.ResetCharacter(charGuid, charVis);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("reset_all"), _sBtn, GUILayout.Height(26f)))
                PhotoStudioPlacement.RestoreAll();
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
            GUILayout.Space(12f);
            GUILayout.EndHorizontal();
        }

        private static ulong ResolveCompanionGuid(ulong currentGuid)
        {
            if (PreviousFocusGuid != 0UL && PreviousFocusGuid != currentGuid)
                return PreviousFocusGuid;
            if (CurrentPhotoCharGuid != 0UL && CurrentPhotoCharGuid != currentGuid)
                return CurrentPhotoCharGuid;
            return 0UL;
        }

        private static CharacterVisual ResolveVisualByGuid(ulong guid)
        {
            if (guid == 0UL) return null;
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return null;
            CharacterVisual vis;
            return cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(guid, out vis) ? vis : null;
        }

        private void DrawMotionTab()
        {
            PhotoStudioExpressions.EnsureCatalogLoaded();

            GUILayout.BeginHorizontal();
            GUILayout.Space(12f);
            GUILayout.BeginVertical();

            if (CurrentFocusVisual == null || CurrentFocusGuid == 0UL)
            {
                GUILayout.Space(8f);
                GUILayout.Label(T("no_char"), _sSub);
                GUILayout.EndVertical();
                GUILayout.Space(12f);
                GUILayout.EndHorizontal();
                return;
            }

            ulong charGuid = CurrentFocusGuid;
            CharacterVisual charVis = CurrentFocusVisual;
            CharMotionState st = PhotoStudioExpressions.GetOrCreateState(charGuid);

            // 1) 肢体动作（Layer 0）
            ulong bodyGuid = PhotoStudioExpressions.GetCurrentBodyGuid(_boundPhotoUi, charVis, charGuid);
            float bodyTime = PhotoStudioExpressions.GetCurrentBodyTime(_boundPhotoUi, charVis, charGuid);
            float prevBodyTime = bodyTime;

            GUILayout.Label(T("body_sec"), _sSub);
            GUILayout.Space(2f);
            GUILayout.Label(PhotoStudioExpressions.GetFriendlyName(bodyGuid), _sSingleLine, GUILayout.Height(20f));
            DrawSlider("MOT_btime", T("body_prog"), ref bodyTime, 0f, 1f, 0f, "");
            if (Mathf.Abs(bodyTime - prevBodyTime) > 0.0005f)
                PhotoStudioExpressions.SetBodyTime(_boundPhotoUi, charVis, charGuid, bodyTime);

            GUILayout.Space(6f);

            // 2) 表情分离（Layer 2 - FaceMaster）
            GUILayout.Label(T("expr_sec"), _sSub);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(st.ExprEnabled ? T("expr_on") : T("expr_off"),
                st.ExprEnabled ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
            {
                PhotoStudioExpressions.SetExpressionEnabled(charGuid, charVis, !st.ExprEnabled);
            }
            GUILayout.Space(5f);
            if (GUILayout.Button(st.IncludeHead ? T("inc_head_on") : T("inc_head_off"),
                st.IncludeHead ? _sBtnSoft : _sBtn, GUILayout.Height(28f)))
            {
                PhotoStudioExpressions.SetExpressionIncludeHead(charGuid, !st.IncludeHead);
            }
            GUILayout.EndHorizontal();

            if (st.ExprEnabled || st.ExprGuid != 0UL)
            {
                GUILayout.Space(4f);
                GUILayout.BeginHorizontal();
                GUILayout.Label(T("expr_prefix") + PhotoStudioExpressions.GetFriendlyName(st.ExprGuid), _sSingleLine, GUILayout.Height(22f));
                if (GUILayout.Button(T("clear"), _sBtn, GUILayout.Width(48f), GUILayout.Height(22f)))
                    PhotoStudioExpressions.ResetCharacterExpression(charGuid, charVis);
                GUILayout.EndHorizontal();

                float eTime = st.ExprTime;
                float prevETime = eTime;
                DrawSlider("MOT_etime", T("expr_prog"), ref eTime, 0f, 1f, 0.50f, "");
                if (Mathf.Abs(eTime - prevETime) > 0.0005f)
                    PhotoStudioExpressions.SetExpressionTime(charGuid, eTime);

                float eWeight = st.ExprWeight;
                float prevEWeight = eWeight;
                DrawSlider("MOT_ewgt", T("expr_weight"), ref eWeight, 0f, 1f, 1.00f, "");
                if (Mathf.Abs(eWeight - prevEWeight) > 0.0005f)
                    PhotoStudioExpressions.SetExpressionWeight(charGuid, eWeight);
            }

            GUILayout.Space(8f);

            // 3) 动作分类库（肢体与表情共用检索与分类）
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("pick_body"), _animApplyMode == 0 ? _sBtnAccent : _sBtn, GUILayout.Height(26f)))
                _animApplyMode = 0;
            GUILayout.Space(5f);
            if (GUILayout.Button(T("pick_face"), _animApplyMode == 1 ? _sBtnAccent : _sBtn, GUILayout.Height(26f)))
                _animApplyMode = 1;
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);

            // 搜索栏
            GUILayout.BeginHorizontal();
            GUI.SetNextControlName("PPS_AnimSearch");
            string nextSearch = GUILayout.TextField(_animSearch ?? "", 40, _sField, GUILayout.Height(26f));
            Rect searchRect = GUILayoutUtility.GetLastRect();
            if (nextSearch != _animSearch)
            {
                _animSearch = nextSearch;
                _animListScroll.y = 0f;
            }
            if (string.IsNullOrEmpty(_animSearch) && GUI.GetNameOfFocusedControl() != "PPS_AnimSearch")
            {
                Color prevC = GUI.color;
                GUI.color = new Color(1f, 1f, 1f, 0.45f);
                GUI.Label(new Rect(searchRect.x + 8f, searchRect.y, searchRect.width - 12f, searchRect.height), T("search_ph"), _sSingleLine);
                GUI.color = prevC;
            }
            if (!string.IsNullOrEmpty(_animSearch))
            {
                GUILayout.Space(4f);
                if (GUILayout.Button(T("clear"), _sBtn, GUILayout.Width(48f), GUILayout.Height(26f)))
                {
                    _animSearch = "";
                    _animListScroll.y = 0f;
                    GUI.FocusControl(null);
                }
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("refresh"), _sBtn, GUILayout.Width(54f), GUILayout.Height(26f)))
            {
                GUI.FocusControl(null);
                PhotoStudioExpressions.RefreshCatalog();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);

            // 分类筛选（两行 9 分类）
            GUILayout.BeginHorizontal();
            for (int c = 0; c < 4; c++)
            {
                if (GUILayout.Button(PhotoStudioExpressions.GetCategoryName(c), _animCategory == c ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
                {
                    _animCategory = c;
                    _animListScroll.y = 0f;
                    GUI.FocusControl(null);
                }
                if (c < 3) GUILayout.Space(3f);
            }
            GUILayout.EndHorizontal();
            GUILayout.Space(3f);
            GUILayout.BeginHorizontal();
            for (int c = 4; c < 9; c++)
            {
                if (GUILayout.Button(PhotoStudioExpressions.GetCategoryName(c), _animCategory == c ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
                {
                    _animCategory = c;
                    _animListScroll.y = 0f;
                    GUI.FocusControl(null);
                }
                if (c < 8) GUILayout.Space(3f);
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);

            List<AnimCatalogEntry> filtered = PhotoStudioExpressions.GetFiltered(_animCategory, _animSearch);
            string catHeader = PhotoStudioExpressions.GetCategoryName(_animCategory) + T("count_pre") + filtered.Count + T("count_suf");
            GUILayout.Label(catHeader, _sSub, GUILayout.Height(18f));
            GUILayout.Space(2f);

            if (filtered.Count == 0)
            {
                GUILayout.Space(10f);
                GUILayout.Label(T("no_anim"), _sSub);
                if (_animCategory != 0 || !string.IsNullOrEmpty(_animSearch))
                {
                    GUILayout.Space(4f);
                    if (GUILayout.Button(T("show_all"), _sBtn, GUILayout.Height(25f)))
                    {
                        _animCategory = 0;
                        _animSearch = "";
                        _animListScroll.y = 0f;
                        GUI.FocusControl(null);
                    }
                }
            }
            else
            {
                const float rowH = 28f;
                const float viewH = 232f;
                ulong activeGuid = (_animApplyMode == 0) ? bodyGuid : st.ExprGuid;

                _animListScroll = GUILayout.BeginScrollView(_animListScroll, false, true, GUIStyle.none, GUI.skin.verticalScrollbar, _stCard, GUILayout.Height(viewH));
                int total = filtered.Count;
                if (Event.current != null && Event.current.type == EventType.Layout)
                {
                    _animVisFirst = Mathf.Clamp(Mathf.FloorToInt(_animListScroll.y / rowH) - 1, 0, Math.Max(0, total - 1));
                    _animVisLast = Mathf.Min(total - 1, _animVisFirst + 12);
                }
                int first = Mathf.Clamp(_animVisFirst, 0, Math.Max(0, total - 1));
                int last = Mathf.Clamp(_animVisLast, first, total - 1);

                GUILayout.Space(4f);
                if (first > 0) GUILayout.Space(first * rowH);
                for (int i = first; i <= last; i++)
                {
                    AnimCatalogEntry item = filtered[i];
                    bool isSel = (item.Guid == activeGuid);
                    if (GUILayout.Button(PhotoStudioExpressions.GetEntryDisplayText(item), isSel ? _sListBtnOn : _sListBtn, GUILayout.Height(24f)))
                    {
                        GUI.FocusControl(null);
                        if (_animApplyMode == 0)
                            PhotoStudioExpressions.SetBodyAnimation(_boundPhotoUi, charVis, charGuid, item.Guid);
                        else
                            PhotoStudioExpressions.SetExpressionAnimation(charGuid, item.Guid);
                    }
                    GUILayout.Space(4f);
                }
                int tail = total - 1 - last;
                if (tail > 0) GUILayout.Space(tail * rowH);
                GUILayout.EndScrollView();
            }

            GUILayout.EndVertical();
            GUILayout.Space(12f);
            GUILayout.EndHorizontal();
        }

        private void DrawLookAtTab()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(12f);
            GUILayout.BeginVertical();

            if (CurrentFocusVisual == null || CurrentFocusGuid == 0UL)
            {
                GUILayout.Space(8f);
                GUILayout.Label(T("no_char"), _sSub);
                GUILayout.EndVertical();
                GUILayout.Space(12f);
                GUILayout.EndHorizontal();
                return;
            }

            ulong charGuid = CurrentFocusGuid;
            CharacterVisual charVis = CurrentFocusVisual;
            CharLookAtState st = PhotoStudioLookAt.GetOrCreateState(charGuid);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(st.Enabled ? T("look_on") : T("look_off"),
                st.Enabled ? _sBtnAccent : _sBtn, GUILayout.Height(30f)))
            {
                st.Enabled = !st.Enabled;
                PhotoStudioLookAt.ResetSessionDiag();
                if (!st.Enabled) PhotoStudioLookAt.RestoreVisualImmediately(charVis.GetInstanceID());
                LogBoth("LookAt toggled=" + st.Enabled + " target=" + CurrentFocusName);
            }
            GUILayout.Space(6f);
            if (GUILayout.Button(T("look_all"), _sBtnSoft, GUILayout.Height(30f)))
                PhotoStudioLookAt.SetAllNearbyEnabled(true, GetActiveCamera());
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);
            GUILayout.Label(T("look_range"), _sSub);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("look_m0"), st.LookMode == 0 ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
            {
                if (st.LookMode != 0) { PhotoStudioLookAt.RestoreVisualImmediately(charVis.GetInstanceID()); st.LookMode = 0; }
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("look_m1"), st.LookMode == 1 ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
            {
                if (st.LookMode != 1) { PhotoStudioLookAt.RestoreVisualImmediately(charVis.GetInstanceID()); st.LookMode = 1; }
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("look_m2"), st.LookMode == 2 ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
            {
                if (st.LookMode != 2) { PhotoStudioLookAt.RestoreVisualImmediately(charVis.GetInstanceID()); st.LookMode = 2; }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);

            if (st.LookMode == 2)
                DrawSlider("LA_body", T("look_body"), ref st.BodyWeight, 0f, 1f, 0.40f, "");
            if (st.LookMode >= 1)
                DrawSlider("LA_head", T("look_head"), ref st.HeadWeight, 0f, 1f, 0.82f, "");
            DrawSlider("LA_eye", T("look_eye"), ref st.EyeWeight, 0f, 1f, 1.00f, "");
            DrawSlider("LA_yaw", T("look_yaw"), ref st.YawBiasDeg, -25f, 25f, 0f, "°");
            DrawSlider("LA_pit", T("look_pit"), ref st.PitchBiasDeg, -15f, 15f, 0f, "°");

            GUILayout.Space(10f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("reset_cur"), _sBtn, GUILayout.Height(28f)))
                PhotoStudioLookAt.ResetCharacter(charGuid, charVis);
            GUILayout.Space(5f);
            if (GUILayout.Button(T("close_all"), _sBtn, GUILayout.Height(28f)))
                PhotoStudioLookAt.ClearAllCharacters();
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
            GUILayout.Space(12f);
            GUILayout.EndHorizontal();
        }

        private void DrawPresetsTab()
        {
            PhotoStudioPresets.EnsureLoaded();

            GUILayout.BeginHorizontal();
            GUILayout.Space(12f);
            GUILayout.BeginVertical();

            GUILayout.Label(T("preset_desc"), _sSub);
            GUILayout.Space(4f);

            GUILayout.BeginHorizontal();
            GUI.SetNextControlName("PPS_PresetName");
            _presetNameInput = GUILayout.TextField(_presetNameInput ?? "", 32, _sField, GUILayout.Height(28f));
            GUILayout.Space(5f);
            if (GUILayout.Button(T("preset_save"), _sBtnAccent, GUILayout.Width(72f), GUILayout.Height(28f)))
            {
                GUI.FocusControl(null);
                if (PhotoStudioPresets.SaveCurrent(_presetNameInput))
                    _presetNameInput = PhotoStudioPresets.SuggestNextName();
            }
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(PhotoStudioPresets.LastNotice) && Time.unscaledTime < PhotoStudioPresets.NoticeUntil)
            {
                GUILayout.Space(4f);
                GUILayout.Label(PhotoStudioPresets.LastNotice, _sStatus);
            }

            GUILayout.Space(10f);
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("preset_saved_hdr"), _sSub, GUILayout.Height(22f));
            if (GUILayout.Button(T("refresh"), _sBtn, GUILayout.Width(54f), GUILayout.Height(22f)))
                PhotoStudioPresets.RefreshList();
            GUILayout.EndHorizontal();
            GUILayout.Space(4f);

            if (PhotoStudioPresets.Entries.Count == 0)
            {
                GUILayout.Space(6f);
                GUILayout.Label(T("preset_empty"), _sSub);
            }
            else
            {
                for (int i = 0; i < PhotoStudioPresets.Entries.Count; i++)
                {
                    PresetEntry ent = PhotoStudioPresets.Entries[i];
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(ent.DisplayName, _sBtnSoft, GUILayout.Height(28f)))
                    {
                        GUI.FocusControl(null);
                        PhotoStudioPresets.LoadFromEntry(ent);
                    }
                    GUILayout.Space(5f);
                    if (GUILayout.Button(T("delete"), _sBtn, GUILayout.Width(54f), GUILayout.Height(28f)))
                    {
                        GUI.FocusControl(null);
                        PhotoStudioPresets.DeleteEntry(ent);
                        break;
                    }
                    GUILayout.EndHorizontal();
                    GUILayout.Space(4f);
                }
            }

            GUILayout.EndVertical();
            GUILayout.Space(12f);
            GUILayout.EndHorizontal();
        }

        private void DrawNudgeSlider(string id, string label, ref float val, float min, float max, float defVal, string unit, int decimals, float step)
        {
            Rect box = GUILayoutUtility.GetRect(_panelW - 44f, 40f);
            const float btnW = 22f;
            const float btnGap = 3f;
            float rightControlsW = btnW * 2f + btnGap + 4f;
            float valW = 64f;

            GUI.Label(new Rect(box.x, box.y, box.width - valW - rightControlsW - 4f, 19f), label, _sLabel);

            string txt;
            if (unit == "°")
                txt = val.ToString("+0;-0;0", CultureInfo.InvariantCulture) + "°";
            else if (decimals == 3)
                txt = (val >= 0f ? "+" : "") + val.ToString("0.000", CultureInfo.InvariantCulture) + unit;
            else
                txt = (val >= 0f ? "+" : "") + val.ToString("0.00", CultureInfo.InvariantCulture) + unit;

            GUI.Label(new Rect(box.xMax - rightControlsW - valW, box.y, valW, 19f), txt, _sVal);

            Rect minusR = new Rect(box.xMax - rightControlsW + 4f, box.y, btnW, 18f);
            Rect plusR = new Rect(box.xMax - btnW, box.y, btnW, 18f);
            if (GUI.Button(minusR, "-", _sBtn))
                val = Mathf.Clamp(val - step, min, max);
            if (GUI.Button(plusR, "+", _sBtn))
                val = Mathf.Clamp(val + step, min, max);

            Rect track = new Rect(box.x + 2f, box.y + 26f, box.width - 4f, 6f);
            GUI.Box(track, GUIContent.none, _stTrack);

            float t = Mathf.Clamp01((val - min) / Mathf.Max(0.0001f, max - min));
            float fillW = t * track.width;
            if (fillW > 2f)
                GUI.Box(new Rect(track.x, track.y, fillW, track.height), GUIContent.none, _stTrackFill);

            Rect hit = new Rect(track.x - 6f, track.y - 8f, track.width + 12f, 22f);
            Event e = Event.current;
            bool dragging = (_activeSliderId == id);
            if (e != null)
            {
                if (e.type == EventType.MouseDown && e.button == 0 && hit.Contains(e.mousePosition))
                {
                    if (e.clickCount >= 2)
                    {
                        val = defVal;
                        _activeSliderId = null;
                        e.Use();
                    }
                    else
                    {
                        _activeSliderId = id;
                        float nt = Mathf.Clamp01((e.mousePosition.x - track.x) / Mathf.Max(1f, track.width));
                        val = Mathf.Lerp(min, max, nt);
                        e.Use();
                    }
                }
                else if (dragging && e.type == EventType.MouseDrag && e.button == 0)
                {
                    float nt = Mathf.Clamp01((e.mousePosition.x - track.x) / Mathf.Max(1f, track.width));
                    val = Mathf.Lerp(min, max, nt);
                    e.Use();
                }
            }

            float cx = track.x + Mathf.Clamp01((val - min) / Mathf.Max(0.0001f, max - min)) * track.width;
            GUI.DrawTexture(new Rect(cx - 8f, track.y - 5f, 16f, 16f), _tThumb);
        }

        private void DrawSlider(string id, string label, ref float val, float min, float max, float defVal, string unit)
        {
            Rect box = GUILayoutUtility.GetRect(_panelW - 44f, 38f);
            GUI.Label(new Rect(box.x, box.y, box.width - 58f, 18f), label, _sLabel);
            string txt;
            if (unit == "°")
                txt = val.ToString("+0;-0;0", CultureInfo.InvariantCulture) + "°";
            else if (unit == "HH:mm")
            {
                int totalMin = Mathf.Clamp(Mathf.RoundToInt(val), 0, 1439);
                txt = (totalMin / 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (totalMin % 60).ToString("00", CultureInfo.InvariantCulture);
            }
            else if (unit == "int")
                txt = Mathf.RoundToInt(val).ToString(CultureInfo.InvariantCulture);
            else
                txt = val.ToString("0.00", CultureInfo.InvariantCulture) + unit;
            GUI.Label(new Rect(box.xMax - 56f, box.y, 56f, 18f), txt, _sVal);

            Rect track = new Rect(box.x + 2f, box.y + 24f, box.width - 4f, 6f);
            GUI.Box(track, GUIContent.none, _stTrack);

            float t = Mathf.Clamp01((val - min) / Mathf.Max(0.0001f, max - min));
            float fillW = t * track.width;
            if (fillW > 2f)
                GUI.Box(new Rect(track.x, track.y, fillW, track.height), GUIContent.none, _stTrackFill);

            Rect hit = new Rect(track.x - 6f, track.y - 8f, track.width + 12f, 22f);
            Event e = Event.current;
            bool dragging = (_activeSliderId == id);
            if (e != null)
            {
                if (e.type == EventType.MouseDown && e.button == 0 && hit.Contains(e.mousePosition))
                {
                    if (e.clickCount >= 2)
                    {
                        val = defVal;
                        _activeSliderId = null;
                        e.Use();
                    }
                    else
                    {
                        _activeSliderId = id;
                        float nt = Mathf.Clamp01((e.mousePosition.x - track.x) / Mathf.Max(1f, track.width));
                        val = Mathf.Lerp(min, max, nt);
                        e.Use();
                    }
                }
                else if (dragging && e.type == EventType.MouseDrag && e.button == 0)
                {
                    float nt = Mathf.Clamp01((e.mousePosition.x - track.x) / Mathf.Max(1f, track.width));
                    val = Mathf.Lerp(min, max, nt);
                    e.Use();
                }
            }

            float cx = track.x + Mathf.Clamp01((val - min) / Mathf.Max(0.0001f, max - min)) * track.width;
            GUI.DrawTexture(new Rect(cx - 8f, track.y - 5f, 16f, 16f), _tThumb);
        }

        private void HandleDrag(Rect hdr)
        {
            Event e = Event.current;
            if (e == null) return;
            if (e.type == EventType.MouseDown && e.button == 0 && hdr.Contains(e.mousePosition))
            {
                _draggingWin = true;
                _dragWinOffset = e.mousePosition - new Vector2(_posX, _posY);
                e.Use();
            }
            else if (e.type == EventType.MouseDrag && _draggingWin)
            {
                Vector2 p = e.mousePosition - _dragWinOffset;
                _posX = p.x;
                _posY = p.y;
                e.Use();
            }
            else if (e.type == EventType.MouseUp && _draggingWin)
            {
                _draggingWin = false;
            }
        }

        private GUIStyle MakeTextStyle(int sz, FontStyle fs, Color col, TextAnchor anc)
        {
            var s = new GUIStyle();
            if (_font != null) s.font = _font;
            s.fontSize = sz;
            s.fontStyle = fs;
            s.alignment = anc;
            s.wordWrap = true;
            s.normal.textColor = col;
            s.hover.textColor = col;
            s.active.textColor = col;
            return s;
        }

        private static GUIStyle MakeSlice(Texture2D tex, int b)
        {
            var st = new GUIStyle();
            st.normal.background = tex;
            st.border = new RectOffset(b, b, b, b);
            return st;
        }

        private static Texture2D MakeSolid(Color c)
        {
            Texture2D t = new Texture2D(2, 2, TextureFormat.ARGB32, false);
            t.hideFlags = HideFlags.HideAndDontSave;
            t.SetPixels(new Color[] { c, c, c, c });
            t.Apply();
            return t;
        }

        private static Texture2D MakeRoundedTex(int sz, float r, Color fill, Color border, float bw)
        {
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.ARGB32, false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.wrapMode = TextureWrapMode.Clamp;
            Color[] px = new Color[sz * sz];
            float half = sz * 0.5f;
            float bx = half - r - 0.5f;
            for (int y = 0; y < sz; y++)
            {
                for (int x = 0; x < sz; x++)
                {
                    float dx = Mathf.Max(Mathf.Abs(x + 0.5f - half) - bx, 0f);
                    float dy = Mathf.Max(Mathf.Abs(y + 0.5f - half) - bx, 0f);
                    float d = Mathf.Sqrt(dx * dx + dy * dy) - r;
                    float a = Mathf.Clamp01(0.5f - d);
                    Color c = fill;
                    if (bw > 0f && border.a > 0f)
                    {
                        float ba = Mathf.Clamp01((d + bw) + 0.5f);
                        c = Color.Lerp(fill, border, ba);
                    }
                    c.a *= a;
                    px[y * sz + x] = c;
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            return tex;
        }

        private static Texture2D MakeCircleTex(int sz)
        {
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.ARGB32, false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            Color[] px = new Color[sz * sz];
            float half = sz * 0.5f;
            float r = half - 1.5f;
            for (int y = 0; y < sz; y++)
            {
                for (int x = 0; x < sz; x++)
                {
                    float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), new Vector2(half, half)) - r;
                    float a = Mathf.Clamp01(0.5f - d);
                    px[y * sz + x] = new Color(1f, 1f, 1f, a);
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            return tex;
        }

        private static Texture2D MakeThumbTex(int sz, Color fill, Color ring)
        {
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.ARGB32, false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            Color[] px = new Color[sz * sz];
            float half = sz * 0.5f;
            float r = half - 1.5f;
            for (int y = 0; y < sz; y++)
            {
                for (int x = 0; x < sz; x++)
                {
                    float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), new Vector2(half, half)) - r;
                    float a = Mathf.Clamp01(0.5f - d);
                    float ra = Mathf.Clamp01((d + 2.0f) + 0.5f);
                    Color c = Color.Lerp(fill, ring, ra);
                    c.a *= a;
                    px[y * sz + x] = c;
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            return tex;
        }
    }

    // 直连官方 UIPhotoMode 生命周期（仅在真正从非相机态进入时触发 Init，防止 Ctrl+H 恢复界面时误重置灯光锚点与目标锁定！）
    [HarmonyPatch(typeof(UIPhotoMode), "Init")]
    internal static class PpsPhotoModeInitPatch
    {
        private static void Prefix(UIPhotoMode __instance, out bool __state)
        {
            __state = (__instance != null && !__instance.PhotoModeActive);
        }

        private static void Postfix(UIPhotoMode __instance, bool __state)
        {
            if (!__state) return;
            try { PhotoStudioPlugin.NotifyPhotoModeInit(__instance); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(UIPhotoMode), "Update")]
    internal static class PpsPhotoModeUpdatePatch
    {
        private static void Postfix(UIPhotoMode __instance)
        {
            try { PhotoStudioPlugin.NotifyPhotoModeTick(__instance); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(UIPhotoMode), "ExitPhotoMode")]
    internal static class PpsPhotoModeExitPatch
    {
        private static void Prefix()
        {
            try { PhotoStudioPlugin.NotifyPhotoModeExit(); }
            catch { }
        }
    }
}
