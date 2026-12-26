// PhotoStudioPlugin.cs —— ParaPhotoStudio v1.2.0 入口、UIPhotoMode 直连钩子、智能角色锁定与双栏图标工作区面板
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
    [BepInPlugin("paralives.photostudio", "ParaPhotoStudio", "1.2.0")]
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
        private ConfigEntry<KeyCode> _freezeKeyCfg;
        private ConfigEntry<float> _uiScaleCfg;
        private ConfigEntry<string> _langCfg;
        private ConfigEntry<bool> _hideOfficialCfg;
        private ConfigEntry<int> _captureScaleCfg;
        private ConfigEntry<bool> _keepSceneryCfg;
        private ConfigEntry<bool> _syncBodyPartsCfg;
        private static readonly float[] UiScaleSteps = new float[] { 0.90f, 1.00f, 1.15f, 1.30f, 1.45f };
        private float _uiScale = 1.15f;
        private bool _userHidden = false;
        private bool _hideOfficialPanel = false;
        private int _captureScale = 2; // 1 = 原画速拍, 2 = 2x 超清(4K), 3 = 3x 极致(6K)
        private bool _pendingTakePhoto = false;
        private bool _pendingTakeCutout = false;
        private bool _pendingBatchWardrobe = false;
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
                    || (Instance != null && (Instance._pendingTakePhoto || Instance._pendingTakeCutout || Instance._pendingBatchWardrobe))
                    || (Time.unscaledTime < _captureShieldUntil);
            }
        }

        internal static void DrainPoseBridgeInLateUpdate()
        {
            if (!InPhotoMode) return;
            PhotoStudioPoseBridge.TickMainThread(CurrentFocusGuid, CurrentFocusVisual, _boundPhotoUi);
        }

        internal static void ExtendCaptureShield(float seconds)
        {
            float target = Time.unscaledTime + seconds;
            if (target > _captureShieldUntil) _captureShieldUntil = target;
        }

        private static string T(string key) { return PhotoStudioI18n.T(key); }
        private int _rail = 0; // 0 = 舞台, 1 = 人物, 2 = 姿势, 3 = 光色, 4 = 注视, 5 = 设置
        private readonly int[] _railSub = new int[6]; // 各主栏独立记忆二级页签
        private string _toastMsg = "";
        private float _toastUntil = 0f;
        private string _presetNameInput = "";
        private string _poseNameInput = "";
        private string _duoNameInput = "";
        public static bool CompareOriginalActive
        {
            get
            {
                return Instance != null
                    && (Instance._compareHold || Instance._compareToggle)
                    && !PhotoStudioCapture.IsCapturing
                    && !UIPhotoMode.TakingPicture;
            }
        }

        private bool _compareHold = false;
        private bool _compareToggle = false;
        private bool _outlineDrawerOpen = false;
        private bool _fogDrawerOpen = false;
        private int _propCat = 0; // 0 = 手持动画道具, 1 = 原版建造分类家具
        private string _propSearch = "";
        private int _propSpawnSlot = 0; // 0 = 右手/官方挂点, 1 = 左手, 2 = 头部, 3 = 自由空间
        private Vector2 _propListScroll;
        private readonly List<PropCategoryNode> _propCatPath = new List<PropCategoryNode>();

        private string _exprNameInput = "";
        private bool _exprPresetDrawerOpen = false;
        private bool _fxModDrawerOpen = false;
        private int _poseLibMode = 0; // 0 = 单人姿势, 1 = 双人合拍
        private bool _duoSwapAB = false;
        private string _confirmKey = null;
        private float _confirmUntil = 0f;
        private string _rigSliderUndoKey = null;
        private int _animApplyMode = 0;   // 0 = 选肢体, 1 = 选表情
        private int _animCategory = 0;
        private string _animSearch = "";
        private Vector2 _animListScroll;
        private int _animVisFirst = 0;
        private int _animVisLast = 12;
        private ulong _outfitCacheGuid = 0UL;
        private int _outfitCacheLang = -1;
        private float _outfitCacheUntil = 0f;
        private List<PhotoOutfitItem> _outfitCache = null;

        private float _posX = 20f;
        private float _posY = 58f;
        private float _panelW = 408f;
        private float _contentW = 354f;
        private float _panelH = 650f;
        private bool _draggingWin = false;
        private Vector2 _dragWinOffset;
        private Vector2 _scroll;
        private string _activeSliderId = null;

        private bool _uiReady = false;
        private Font _font;
        private GUISkin _studioSkin;
        private Texture2D _tPanel, _tHeader, _tRail, _tLogoBadge, _tRailActive, _tRailHover, _tPillBg, _tCard, _tBtn, _tBtnHover, _tAccent, _tAccentSoft, _tTrack, _tTrackFill, _tThumb, _tScrollTrack, _tScrollThumb, _tScrollThumbHov, _tScrollThumbAct, _tLine, _tWhite, _tGizmoDot, _tHandTri, _tHandPalm, _tLockIcon;
        private Texture2D[] _tHandFingers;
        private Texture2D _tColorWheelRing, _tColorWheelSv;
        private float _colorWheelBuiltHue = -1f;
        private int _bgWheelDragMode = 0; // 0 = 无, 1 = 外色相环, 2 = 内明度饱和度方块
        private string _bgRInput = "245";
        private string _bgGInput = "246";
        private string _bgBInput = "249";
        private string _bgHexInput = "F5F6F9";
        private GUIStyle _stPanel, _stHeader, _stRail, _stLogoBadge, _stCard, _sCardBox, _stTrack, _stTrackFill;
        private GUIStyle _sTitle, _sTitleCompact, _sSub, _sFooter, _sLabel, _sVal, _sBtn, _sBtnAccent, _sBtnSoft, _sTab, _sTabOn, _sRailBtn, _sRailBtnOn, _sRailLbl, _sRailLblOn, _sPill, _sPillOn, _sStatus, _sField, _sNumField, _sListBtn, _sListBtnOn, _sSingleLine, _sGizmoBadge, _sPropTileLabel, _sPropTileFallback;
        private string _propHoverFullName = "";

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
            if (Instance != null)
            {
                Instance._pendingTakePhoto = false;
                Instance._pendingTakeCutout = false;
                Instance._pendingBatchWardrobe = false;
                Instance._toastUntil = 0f;
            }
            PhotoStudioHotkeys.CancelCapture();
            PhotoStudioCamera.CaptureNativeFov(GetActiveCamera());
            PhotoStudioCamera.ClearAllBookmarks();
            if (Instance != null && Instance._langCfg != null)
                PhotoStudioI18n.Current = PhotoStudioI18n.ParseCode(Instance._langCfg.Value);
            PhotoStudioPresets.RefreshList();
            PhotoStudioExprPresets.RefreshList();
            if (Instance != null)
            {
                Instance._presetNameInput = PhotoStudioPresets.SuggestNextName();
                Instance._exprNameInput = PhotoStudioExprPresets.SuggestNextName();
            }
            PhotoStudioLights.ResetSessionDiag();
            PhotoStudioLights.ResetLightAnchor();
            PhotoStudioRimLight.ResetSessionDiag();
            PhotoStudioMaterials.ResetSessionDiag();
            PhotoStudioPostFX.ResetSessionDiag();
            PhotoStudioLookAt.ResetSessionDiag();
            PhotoStudioPlacement.ResetSessionDiag();
            PhotoStudioOutfits.ResetSession();
            PhotoStudioBackdrop.ResetSession();
            PhotoStudioFaceRig.ClearAllCharacters();
            PhotoStudioDuoPose.ResetSession();
            if (Instance != null)
            {
                Instance._outfitCacheUntil = 0f;
                Instance._duoNameInput = PhotoStudioDuoPose.SuggestNextName();
                Instance._propCatPath.Clear();
            }
            PhotoStudioExpressions.ResetSessionDiag();
            PhotoStudioExpressions.EnsureCatalogLoaded();
            PhotoStudioFxFilters.OnPhotoModeEnter();
            PhotoStudioProps.OnPhotoModeEnter();
            PhotoStudioBodyParts.OnPhotoModeEnter();
            PhotoStudioPoseBridge.ResetSessionState();
            PhotoStudioPoseBridge.EnsureStarted();
            LogBoth("PhotoMode Init hooked! ui=" + (ui != null ? ui.name : "NULL"));
        }

        internal static UIPhotoMode BoundPhotoUi { get { return _boundPhotoUi; } }

        internal static void NotifyPhotoModeTick(UIPhotoMode ui)
        {
            if (ui != null) _boundPhotoUi = ui;
            if (InPhotoMode) PhotoStudioExpressions.UpdateAll(_boundPhotoUi);
        }

        private static void CleanupPhotoModeSession()
        {
            InPhotoMode = false;
            OfficialUiHidden = false;
            PanelVisible = false;
            PanelRect = new Rect(0, 0, 0, 0);
            PhotoStudioInputGuard.ResetOnExit();
            PhotoStudioHotkeys.CancelCapture();
            PhotoStudioPoseBridge.ResetSessionState();
            CurrentFocusVisual = null;
            CurrentFocusGuid = 0UL;
            PreviousFocusGuid = 0UL;
            _manualPinnedGuid = 0UL;
            _lastOfficialCharGuid = 0UL;
            _entryTimeOfDay = -1f;
            if (Instance != null)
            {
                Instance._userHidden = false;
                Instance._compareHold = false;
                Instance._compareToggle = false;
                Instance._pendingTakePhoto = false;
                Instance._pendingTakeCutout = false;
                Instance._pendingBatchWardrobe = false;
                Instance._toastUntil = 0f;
                Instance._outfitCacheUntil = 0f;
            }
            RestoreOfficialPanelVisibility();
            WakeAllHibernatedVisuals();
            PhotoStudioPlacement.RestoreAll();
            PhotoStudioOutfits.RestoreOnExit();
            PhotoStudioBackdrop.RestoreAll();
            PhotoStudioFaceRig.ClearAllCharacters();
            PhotoStudioCamera.ClearAllBookmarks();
            PhotoStudioPoseRig.DisposePoseThumbnails();
            PhotoStudioDuoPose.DisposeThumbnails();
            PhotoStudioDuoPose.ResetSession();
            PhotoStudioPoseRig.ClearAllCharacters();
            PhotoStudioExpressions.CleanupAll();
            PhotoStudioCamera.ResetToVanilla();
            PhotoStudioCamera.RestoreBuildingVisibility();
            PhotoStudioLights.ResetSessionDiag();
            PhotoStudioLights.DestroyAllLights();
            PhotoStudioRimLight.DestroyAll();
            PhotoStudioMaterials.RestoreAll();
            PhotoStudioBodyParts.OnPhotoModeExit();
            PhotoStudioPostFX.DestroyVolume();
            PhotoStudioFxFilters.OnPhotoModeExit();
            PhotoStudioProps.OnPhotoModeExit();
            PhotoStudioLookAt.ClearAllCharacters();
        }

        internal static void NotifyPhotoModeExit()
        {
            CleanupPhotoModeSession();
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
                _freezeKeyCfg = Config.Bind("General", "MocapFreezeKey", KeyCode.F10, "Freeze/resume live webcam mocap inside Photo Mode (Shift + key = 3s timer, default: F10)");
                _uiScaleCfg = Config.Bind("General", "UiScale", 1.15f, "UI panel scale factor (0.90 / 1.00 / 1.15 / 1.30 / 1.45)");
                _langCfg = Config.Bind("General", "Language", "auto", "UI language: auto / zh / en");
                _hideOfficialCfg = Config.Bind("General", "HideOfficialPanel", false, "Hide the vanilla right-side Photo Mode panel while keeping ParaPhotoStudio open");
                _captureScaleCfg = Config.Bind("General", "CaptureScale", 2, "Shutter super-resolution multiplier: 1 (Native), 2 (2x / 4K), 3 (3x / 6K)");
                _keepSceneryCfg = Config.Bind("General", "KeepSceneryVisible", false, "Prevent buildings, fences, and trees from fading out when the camera moves close in Photo Mode");
                _syncBodyPartsCfg = Config.Bind("General", "SyncBodyParts", true, "Automatically sync custom modular body parts (e.g. ParaBody tails, wings, ears, attachments) from live characters into Photo Mode");
                _uiScale = Mathf.Clamp(_uiScaleCfg.Value, 0.85f, 1.60f);
                _hideOfficialPanel = _hideOfficialCfg.Value;
                _captureScale = Mathf.Clamp(_captureScaleCfg.Value, 1, 3);
                PhotoStudioCamera.KeepSceneryVisible = _keepSceneryCfg.Value;
                PhotoStudioBodyParts.Enabled = _syncBodyPartsCfg.Value;
                PhotoStudioI18n.Current = PhotoStudioI18n.ParseCode(_langCfg.Value);
                PhotoStudioHotkeys.Init(Config, _hotkeyCfg.Value, _freezeKeyCfg.Value);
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
                LogBoth("v1.2.0 loaded (" + PhotoStudioI18n.CurrentCode + "). Auto-opens in Photo Mode (~ / BackQuote to hide/show).");
            }
            catch (Exception e)
            {
                Logger.LogError("[ParaPhotoStudio] Harmony init failed: " + e);
            }
        }

        private static void SafeDestroyObj(UnityEngine.Object obj)
        {
            if (obj != null)
            {
                try { UnityEngine.Object.Destroy(obj); } catch { }
            }
        }

        private void OnDestroy()
        {
            try { StopAllCoroutines(); } catch { }
            CleanupPhotoModeSession();
            PhotoStudioPoseBridge.Stop();
            PhotoStudioBackdrop.DisposeAll();
            PhotoStudioFxFilters.DisposeAll();
            PhotoStudioIcons.Dispose();
            SafeDestroyObj(_tPanel); _tPanel = null;
            SafeDestroyObj(_tHeader); _tHeader = null;
            SafeDestroyObj(_tRail); _tRail = null;
            SafeDestroyObj(_tLogoBadge); _tLogoBadge = null;
            SafeDestroyObj(_tRailActive); _tRailActive = null;
            SafeDestroyObj(_tRailHover); _tRailHover = null;
            SafeDestroyObj(_tPillBg); _tPillBg = null;
            SafeDestroyObj(_tCard); _tCard = null;
            SafeDestroyObj(_tBtn); _tBtn = null;
            SafeDestroyObj(_tBtnHover); _tBtnHover = null;
            SafeDestroyObj(_tAccent); _tAccent = null;
            SafeDestroyObj(_tAccentSoft); _tAccentSoft = null;
            SafeDestroyObj(_tTrack); _tTrack = null;
            SafeDestroyObj(_tTrackFill); _tTrackFill = null;
            SafeDestroyObj(_tThumb); _tThumb = null;
            SafeDestroyObj(_tScrollTrack); _tScrollTrack = null;
            SafeDestroyObj(_tScrollThumb); _tScrollThumb = null;
            SafeDestroyObj(_tScrollThumbHov); _tScrollThumbHov = null;
            SafeDestroyObj(_tScrollThumbAct); _tScrollThumbAct = null;
            SafeDestroyObj(_tLine); _tLine = null;
            SafeDestroyObj(_tWhite); _tWhite = null;
            SafeDestroyObj(_tGizmoDot); _tGizmoDot = null;
            SafeDestroyObj(_tHandTri); _tHandTri = null;
            SafeDestroyObj(_tHandPalm); _tHandPalm = null;
            SafeDestroyObj(_tLockIcon); _tLockIcon = null;
            if (_tHandFingers != null)
            {
                for (int i = 0; i < _tHandFingers.Length; i++) SafeDestroyObj(_tHandFingers[i]);
                _tHandFingers = null;
            }
            SafeDestroyObj(_tColorWheelRing); _tColorWheelRing = null;
            SafeDestroyObj(_tColorWheelSv); _tColorWheelSv = null;
            SafeDestroyObj(_studioSkin); _studioSkin = null;
            SafeDestroyObj(_font); _font = null;
            _uiReady = false;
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
                PhotoStudioPoseBridge.UpdateStatusSnapshot(false, "", PhotoStudioI18n.CurrentCode);
                if (wasIn)
                {
                    CleanupPhotoModeSession();
                }
                else
                {
                    OfficialUiHidden = false;
                    PanelVisible = false;
                    PanelRect = new Rect(0, 0, 0, 0);
                    PhotoStudioInputGuard.UiDrag = false;
                    PhotoStudioInputGuard.GizmoHover = false;
                    PhotoStudioInputGuard.GizmoDrag = false;
                    PhotoStudioInputGuard.TypingText = false;
                    CurrentFocusVisual = null;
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
                    PhotoStudioProps.CancelGizmoDrag();
                    PhotoStudioPoseRig.CancelDrag();
                }
            }
            CurrentPhotoCharGuid = officialGuid;

            try
            {
                PhotoStudioHotkeys.PollCaptureInUpdate();

                if (PhotoStudioHotkeys.IsActionDown(HotkeyAction.TogglePanel))
                    _userHidden = !_userHidden;

                if (PhotoStudioHotkeys.IsActionDown(HotkeyAction.LockCursorGaze)
                    && CurrentFocusGuid != 0UL && CurrentFocusVisual != null)
                {
                    CharLookAtState la = PhotoStudioLookAt.GetOrCreateState(CurrentFocusGuid);
                    string gk = PhotoStudioHotkeys.FormatCompact(HotkeyAction.LockCursorGaze);
                    if (!la.Enabled || la.TargetMode != 2)
                    {
                        la.Enabled = true;
                        la.TargetMode = 2;
                        la.CursorLocked = false;
                        la.HasCursorPoint = false;
                        PhotoStudioLookAt.ResetSessionDiag();
                        ShowFloatingToast(T("toast_gaze_follow_pre") + gk + T("toast_gaze_follow_suf"), 2.0f);
                    }
                    else
                    {
                        la.CursorLocked = !la.CursorLocked;
                        if (la.CursorLocked)
                            ShowFloatingToast(T("toast_gaze_locked_pre") + gk + T("toast_gaze_locked_suf"), 2.0f);
                        else
                            ShowFloatingToast(T("toast_gaze_follow_pre") + gk + T("toast_gaze_follow_suf"), 2.0f);
                    }
                }

                if (PhotoStudioHotkeys.IsActionDown(HotkeyAction.TakePhoto))
                {
                    GUI.FocusControl(null);
                    ExtendCaptureShield(0.60f);
                    _pendingTakePhoto = true;
                }

                if (PhotoStudioHotkeys.IsActionDown(HotkeyAction.TakeCutout))
                {
                    GUI.FocusControl(null);
                    ExtendCaptureShield(0.60f);
                    _pendingTakeCutout = true;
                }

                if (PhotoStudioHotkeys.IsActionDown(HotkeyAction.CycleTarget))
                {
                    CycleFocusCharacter();
                    if (!string.IsNullOrEmpty(CurrentFocusName))
                        ShowFloatingToast(T("toast_target_pre") + CurrentFocusName, 1.6f);
                }

                if (PhotoStudioHotkeys.IsActionDown(HotkeyAction.ToggleOfficialUi))
                    ToggleHideOfficialPanel();

                if (PhotoStudioHotkeys.IsActionDown(HotkeyAction.CompareOriginal))
                {
                    _compareToggle = !_compareToggle;
                    _compareHold = false;
                }

                if (_compareHold && !Input.GetMouseButton(0))
                    _compareHold = false;

                if (CurrentFocusGuid != 0UL && CurrentFocusVisual != null)
                {
                    if (PhotoStudioHotkeys.IsActionDown(HotkeyAction.PoseUndo)
                        && (_rail == 2 || PhotoStudioPoseRig.CanUndo(CurrentFocusGuid)))
                        PhotoStudioPoseRig.Undo(CurrentFocusGuid, CurrentFocusVisual);
                    else if (PhotoStudioHotkeys.IsActionDown(HotkeyAction.PoseRedo)
                        && (_rail == 2 || PhotoStudioPoseRig.CanRedo(CurrentFocusGuid)))
                        PhotoStudioPoseRig.Redo(CurrentFocusGuid, CurrentFocusVisual);
                }

                if (PhotoStudioPoseBridge.IsRunning)
                {
                    PhotoStudioPoseBridge.UpdateLiveCountdown();
                    if (PhotoStudioHotkeys.IsActionDown(HotkeyAction.MocapCountdown))
                    {
                        PhotoStudioPoseBridge.StartLiveFreezeCountdown(3.0f);
                    }
                    else if (PhotoStudioHotkeys.IsActionDown(HotkeyAction.MocapFreeze))
                    {
                        PhotoStudioPoseBridge.ToggleLivePause();
                        ShowFloatingToast(PhotoStudioPoseBridge.LivePaused ? T("toast_mocap_paused") : T("toast_mocap_resumed"), 1.6f);
                    }
                }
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

            if (_pendingTakePhoto || _pendingTakeCutout || _pendingBatchWardrobe)
            {
                bool wantCutout = _pendingTakeCutout;
                bool wantBatch = _pendingBatchWardrobe;
                _pendingTakePhoto = false;
                _pendingTakeCutout = false;
                _pendingBatchWardrobe = false;
                ExtendCaptureShield(0.60f);
                OfficialUiHidden = true;
                PanelVisible = false;
                PanelRect = new Rect(0, 0, 0, 0);
                PhotoStudioInputGuard.UiDrag = false;
                PhotoStudioInputGuard.TypingText = false;
                PhotoStudioPlacement.CancelGizmoDrag();
                PhotoStudioProps.CancelGizmoDrag();
                PhotoStudioPoseRig.CancelDrag();
                PhotoStudioPlacement.ApplyAll();
                Camera capCam = GetActiveCamera();
                if (wantBatch && capCam != null)
                {
                    StartCoroutine(PhotoStudioCapture.CaptureWardrobeBatchCoroutine(_boundPhotoUi, capCam, CurrentFocusGuid, CurrentFocusName, _captureScale));
                }
                else if (wantCutout && capCam != null)
                {
                    StartCoroutine(PhotoStudioCapture.CaptureCutoutCoroutine(_boundPhotoUi, capCam, _captureScale));
                }
                else if ((_captureScale > 1 || PhotoStudioFxFilters.HasScreenFrame) && capCam != null)
                {
                    StartCoroutine(PhotoStudioCapture.CaptureUltraCoroutine(_boundPhotoUi, capCam, _captureScale));
                }
                else
                {
                    PhotoStudioLights.UpdateLights(true, CurrentFocusVisual);
                    PhotoStudioBackdrop.UpdateBackdrop(true, capCam);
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
                PhotoStudioProps.CancelGizmoDrag();
                PhotoStudioPoseRig.CancelDrag();
            }

            Camera cam = GetActiveCamera();
            UpdateBestFocusVisual(cam);
            PhotoStudioPoseBridge.UpdateStatusSnapshot(true, CurrentFocusName, PhotoStudioI18n.CurrentCode);
            PhotoStudioPlacement.ApplyAll();
            UpdateDistantVisualHibernation(cam);
            PhotoStudioBodyParts.TickInPhotoMode(true);
            PhotoStudioLights.UpdateLights(true, CurrentFocusVisual);
            PhotoStudioMaterials.UpdateMaterials(true, cam);
            PhotoStudioBackdrop.UpdateBackdrop(true, cam);
            PhotoStudioProps.TickInPhotoMode(true, CurrentFocusGuid, CurrentFocusVisual, _boundPhotoUi);
            PhotoStudioFxFilters.UpdateInPhotoMode(true, cam, CurrentFocusVisual, _boundPhotoUi);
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
                    || PhotoStudioPoseRig.IsCharacterModified(g)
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
                    ulong candGuid = kv.Key != 0UL ? kv.Key : v.CharacterGUID;
                    if (PhotoStudioBackdrop.IsCharHidden(candGuid)) continue;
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
                if (PhotoStudioBackdrop.IsCharHidden(g)) continue;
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
            PhotoStudioProps.CancelGizmoDrag();
            PhotoStudioPoseRig.CancelDrag();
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

        internal static string ResolveCharacterDisplayName(ulong guid)
        {
            return GetCharName(guid);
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

            PhotoStudioIcons.EnsureInitialized();

            try
            {
                _font = Font.CreateDynamicFontFromOSFont(
                    new string[] { "Microsoft YaHei UI", "Microsoft JhengHei UI", "Yu Gothic UI", "Malgun Gothic", "Segoe UI", "Arial" }, 14);
            }
            catch { _font = GUI.skin != null ? GUI.skin.font : null; }

            Color bg = new Color(0.105f, 0.135f, 0.185f, 0.95f);
            Color hdr = new Color(0.130f, 0.175f, 0.240f, 0.98f);
            Color railBg = new Color(0.075f, 0.100f, 0.145f, 0.98f);
            Color logoBg = new Color(0.12f, 0.21f, 0.31f, 0.96f);
            Color logoBorder = new Color(0.24f, 0.68f, 0.92f, 0.55f);
            Color railAct = new Color(0.15f, 0.34f, 0.49f, 0.95f);
            Color railHov = new Color(0.15f, 0.21f, 0.29f, 0.85f);
            Color pillBg = new Color(0.14f, 0.19f, 0.26f, 0.95f);
            Color card = new Color(0.140f, 0.185f, 0.255f, 0.88f);
            Color border = new Color(0.28f, 0.37f, 0.49f, 0.58f);
            Color cardBorder = new Color(0.30f, 0.40f, 0.53f, 0.38f);
            Color btn = new Color(0.195f, 0.255f, 0.345f, 0.95f);
            Color btnHov = new Color(0.255f, 0.335f, 0.445f, 0.98f);
            Color accent = new Color(0.18f, 0.64f, 0.88f, 1.00f);
            Color accentSoft = new Color(0.16f, 0.40f, 0.56f, 0.95f);
            Color track = new Color(0.08f, 0.11f, 0.15f, 0.95f);
            Color text = new Color(0.95f, 0.97f, 1.00f, 1.00f);
            Color sub = new Color(0.70f, 0.78f, 0.88f, 1.00f);
            Color footerCol = new Color(0.56f, 0.65f, 0.76f, 0.95f);
            Color statusCol = new Color(0.56f, 0.86f, 0.72f, 1.00f);

            _tPanel = MakeRoundedTex(40, 12, bg, border, 1.2f);
            _tHeader = MakeCornerRoundedTex(32, 0f, 10.5f, 0f, 0f, hdr);
            _tRail = MakeCornerRoundedTex(32, 10.5f, 0f, 10.5f, 0f, railBg);
            _tLogoBadge = MakeRoundedTex(32, 9, logoBg, logoBorder, 1.0f);
            _tRailActive = MakeRoundedTex(28, 8, railAct, Color.clear, 0f);
            _tRailHover = MakeRoundedTex(28, 8, railHov, Color.clear, 0f);
            _tPillBg = MakeRoundedTex(24, 6, pillBg, Color.clear, 0f);
            _tCard = MakeRoundedTex(32, 9, card, cardBorder, 1.0f);
            _tBtn = MakeRoundedTex(28, 7, btn, Color.clear, 0f);
            _tBtnHover = MakeRoundedTex(28, 7, btnHov, Color.clear, 0f);
            _tAccent = MakeRoundedTex(28, 7, accent, Color.clear, 0f);
            _tAccentSoft = MakeRoundedTex(28, 7, accentSoft, Color.clear, 0f);
            _tTrack = MakeRoundedTex(16, 3, track, Color.clear, 0f);
            _tTrackFill = MakeRoundedTex(16, 3, accent, Color.clear, 0f);
            _tThumb = MakeThumbTex(24, accent, Color.white);
            _tScrollTrack = MakeRoundedTex(14, 3, new Color(0.06f, 0.09f, 0.13f, 0.32f), Color.clear, 0f);
            _tScrollThumb = MakeRoundedTex(14, 3, new Color(0.46f, 0.58f, 0.72f, 0.46f), Color.clear, 0f);
            _tScrollThumbHov = MakeRoundedTex(14, 3, new Color(0.32f, 0.74f, 0.96f, 0.80f), Color.clear, 0f);
            _tScrollThumbAct = MakeRoundedTex(14, 3, new Color(0.22f, 0.76f, 0.98f, 0.98f), Color.clear, 0f);
            _tLine = MakeSolid(border);
            _tWhite = MakeSolid(Color.white);
            _tGizmoDot = MakeCircleTex(24);
            _tHandTri = MakeHandTriangleTex(320, 134);
            InitHandLockTextures();

            _stPanel = MakeSlice(_tPanel, 12);
            _stHeader = MakeSlice(_tHeader, 12);
            _stRail = MakeSlice(_tRail, 12);
            _stLogoBadge = MakeSlice(_tLogoBadge, 9);
            _stCard = MakeSlice(_tCard, 9);
            _sCardBox = MakeSlice(_tCard, 9);
            _sCardBox.padding = new RectOffset(8, 8, 8, 8);
            _sCardBox.margin = new RectOffset(0, 0, 0, 0);
            _stTrack = MakeSlice(_tTrack, 3);
            _stTrackFill = MakeSlice(_tTrackFill, 3);

            _sTitle = MakeTextStyle(15, FontStyle.Bold, text, TextAnchor.MiddleLeft);
            _sTitleCompact = MakeTextStyle(13, FontStyle.Bold, text, TextAnchor.MiddleLeft);
            _sTitleCompact.wordWrap = false;
            _sTitleCompact.clipping = TextClipping.Clip;
            _sSub = MakeTextStyle(12, FontStyle.Normal, sub, TextAnchor.MiddleLeft);
            _sFooter = MakeTextStyle(10, FontStyle.Normal, footerCol, TextAnchor.MiddleLeft);
            _sFooter.wordWrap = false;
            _sFooter.clipping = TextClipping.Clip;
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

            _sRailBtn = new GUIStyle();
            _sRailBtn.normal.background = null;
            _sRailBtn.hover.background = _tRailHover;
            _sRailBtn.active.background = _tRailActive;
            _sRailBtn.border = new RectOffset(8, 8, 8, 8);

            _sRailBtnOn = new GUIStyle();
            _sRailBtnOn.normal.background = _tRailActive;
            _sRailBtnOn.hover.background = _tRailActive;
            _sRailBtnOn.border = new RectOffset(8, 8, 8, 8);

            _sRailLbl = MakeTextStyle(10, FontStyle.Normal, sub, TextAnchor.MiddleCenter);
            _sRailLbl.wordWrap = false;
            _sRailLblOn = MakeTextStyle(10, FontStyle.Bold, Color.white, TextAnchor.MiddleCenter);
            _sRailLblOn.wordWrap = false;

            _sPill = MakeTextStyle(11, FontStyle.Normal, sub, TextAnchor.MiddleCenter);
            _sPill.wordWrap = false;
            _sPill.clipping = TextClipping.Clip;
            _sPill.padding = new RectOffset(4, 4, 2, 2);
            _sPill.normal.background = _tPillBg;
            _sPill.hover.background = _tBtnHover;
            _sPill.active.background = _tAccentSoft;
            _sPill.border = new RectOffset(6, 6, 6, 6);

            _sPillOn = MakeTextStyle(11, FontStyle.Bold, Color.white, TextAnchor.MiddleCenter);
            _sPillOn.wordWrap = false;
            _sPillOn.clipping = TextClipping.Clip;
            _sPillOn.padding = new RectOffset(4, 4, 2, 2);
            _sPillOn.normal.background = _tAccent;
            _sPillOn.hover.background = _tAccent;
            _sPillOn.border = new RectOffset(6, 6, 6, 6);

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

            _sPropTileLabel = MakeTextStyle(10, FontStyle.Normal, new Color(0.90f, 0.94f, 0.99f, 1f), TextAnchor.MiddleCenter);
            _sPropTileLabel.wordWrap = false;
            _sPropTileLabel.clipping = TextClipping.Clip;

            _sPropTileFallback = MakeTextStyle(10, FontStyle.Normal, new Color(0.84f, 0.90f, 0.96f, 1f), TextAnchor.MiddleCenter);
            _sPropTileFallback.wordWrap = true;
            _sPropTileFallback.clipping = TextClipping.Clip;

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

            _sNumField = new GUIStyle(_sField);
            _sNumField.fontSize = 12;
            _sNumField.alignment = TextAnchor.MiddleCenter;
            _sNumField.padding = new RectOffset(3, 3, 2, 2);

            // 自定义极简细胶囊滚动条皮肤（彻底告别 Unity 默认老旧灰色立体滚动条）
            try
            {
                if (GUI.skin != null)
                {
                    _studioSkin = UnityEngine.Object.Instantiate(GUI.skin);
                    _studioSkin.hideFlags = HideFlags.HideAndDontSave;

                    GUIStyle vsb = new GUIStyle();
                    vsb.name = "verticalscrollbar";
                    vsb.fixedWidth = 6f;
                    vsb.stretchHeight = true;
                    vsb.border = new RectOffset(3, 3, 3, 3);
                    vsb.margin = new RectOffset(2, 5, 3, 3);
                    vsb.padding = new RectOffset(0, 0, 0, 0);
                    vsb.normal.background = _tScrollTrack;
                    vsb.hover.background = _tScrollTrack;
                    vsb.active.background = _tScrollTrack;
                    _studioSkin.verticalScrollbar = vsb;

                    GUIStyle vth = new GUIStyle();
                    vth.name = "verticalscrollbarthumb";
                    vth.fixedWidth = 6f;
                    vth.border = new RectOffset(3, 3, 3, 3);
                    vth.margin = new RectOffset(0, 0, 0, 0);
                    vth.padding = new RectOffset(0, 0, 0, 0);
                    vth.normal.background = _tScrollThumb;
                    vth.hover.background = _tScrollThumbHov;
                    vth.active.background = _tScrollThumbAct;
                    _studioSkin.verticalScrollbarThumb = vth;

                    GUIStyle emptyBtn = new GUIStyle();
                    emptyBtn.fixedWidth = 0f;
                    emptyBtn.fixedHeight = 0f;
                    _studioSkin.verticalScrollbarUpButton = emptyBtn;
                    _studioSkin.verticalScrollbarDownButton = emptyBtn;
                    _studioSkin.horizontalScrollbar = emptyBtn;
                    _studioSkin.horizontalScrollbarThumb = emptyBtn;
                    _studioSkin.horizontalScrollbarLeftButton = emptyBtn;
                    _studioSkin.horizontalScrollbarRightButton = emptyBtn;
                }
            }
            catch { }
        }

        private void OnGUI()
        {
            Event e = Event.current;
            if (e != null) PhotoStudioInputGuard.NoteGui(e.mousePosition);

            // 纯净电影画幅遮幅（位于面板下方，Ctrl+H 纯净预览仍保留，截图瞬间由离屏 RT 全分辨率直出）
            if (InPhotoMode && !UIPhotoMode.TakingPicture && !_pendingTakePhoto && !_pendingTakeCutout && !_pendingBatchWardrobe && PhotoStudioFxFilters.HasScreenFrame)
            {
                GUI.depth = 45;
                PhotoStudioFxFilters.DrawLiveScreenOverlay();
            }

            if (InPhotoMode && !OfficialUiHidden && !UIPhotoMode.TakingPicture && !_pendingTakePhoto && !_pendingTakeCutout && !_pendingBatchWardrobe && PhotoStudioCamera.GuideMode != 0)
            {
                EnsureStyles();
                PhotoStudioCamera.DrawCompositionGuides(_tWhite);
            }

            if (InPhotoMode && !UIPhotoMode.TakingPicture && !_pendingTakePhoto && !_pendingTakeCutout && !_pendingBatchWardrobe && PhotoStudioPoseBridge.LiveCountdownRemain > 0f)
            {
                EnsureStyles();
                DrawLiveFreezeCountdownBadge();
            }

            if (InPhotoMode && !UIPhotoMode.TakingPicture && !_pendingTakePhoto && !_pendingTakeCutout && !_pendingBatchWardrobe && !IsCaptureShieldActive)
            {
                if (CompareOriginalActive)
                {
                    EnsureStyles();
                    DrawFloatingToastBadgeText(T("compare_active"));
                }
                else if (!string.IsNullOrEmpty(_toastMsg) && Time.unscaledTime < _toastUntil)
                {
                    EnsureStyles();
                    DrawFloatingToastBadgeText(_toastMsg);
                }
            }

            if (!PanelVisible || UIPhotoMode.TakingPicture || _pendingTakePhoto || _pendingTakeCutout || _pendingBatchWardrobe)
            {
                PhotoStudioInputGuard.TypingText = false;
                PhotoStudioHotkeys.CancelCapture();
                PhotoStudioPlacement.CancelGizmoDrag();
                PhotoStudioProps.CancelGizmoDrag();
                PhotoStudioPoseRig.CancelDrag();
                return;
            }

            if (PhotoStudioHotkeys.IsCapturing && PhotoStudioHotkeys.ProcessCaptureEvent(e))
                return;

            EnsureStyles();

            float s = Mathf.Clamp(_uiScale, 0.85f, 1.60f);
            float virtW = Screen.width / s;
            float virtH = Screen.height / s;
            const float RailW = 54f;
            _panelW = Mathf.Min(408f, virtW - 16f);
            _contentW = Mathf.Max(260f, _panelW - RailW);
            _panelH = Mathf.Clamp(virtH - 56f, 440f, 730f);
            _posX = Mathf.Clamp(_posX, 8f, Mathf.Max(8f, virtW - _panelW - 8f));
            _posY = Mathf.Clamp(_posY, 8f, Mathf.Max(8f, virtH - _panelH - 8f));

            Rect win = new Rect(_posX, _posY, _panelW, _panelH);
            Rect screenWin = new Rect(_posX * s, _posY * s, _panelW * s, _panelH * s);
            PanelRect = screenWin;

            // 摆位 / 道具 / 姿势工作区激活时，在主面板下方绘制 3D 坐标轴或 CSP 风格骨架节点与三色旋转环
            if (_rail == 1 && _railSub[1] == 0 && !OfficialUiHidden && !UIPhotoMode.TakingPicture && PhotoStudioPlacement.ShowGizmo)
            {
                PhotoStudioPoseRig.CancelDrag();
                PhotoStudioProps.CancelGizmoDrag();
                PhotoStudioPlacement.DrawAndHandleGizmo(
                    GetActiveCamera(), CurrentFocusGuid, CurrentFocusVisual,
                    _tWhite, _tGizmoDot, _sGizmoBadge, screenWin);
            }
            else if (_rail == 1 && _railSub[1] == 2 && !OfficialUiHidden && !UIPhotoMode.TakingPicture && PhotoStudioProps.ShowPropGizmo)
            {
                PhotoStudioPlacement.CancelGizmoDrag();
                PhotoStudioPoseRig.CancelDrag();
                PhotoStudioProps.DrawAndHandlePropGizmo(
                    GetActiveCamera(), _tWhite, _tGizmoDot, _sGizmoBadge, screenWin);
            }
            else if (_rail == 2 && _railSub[2] != 3 && !OfficialUiHidden && !UIPhotoMode.TakingPicture && PhotoStudioPoseRig.ShowRigOverlay)
            {
                PhotoStudioPlacement.CancelGizmoDrag();
                PhotoStudioProps.CancelGizmoDrag();
                PhotoStudioPoseRig.DrawAndHandle3DRig(
                    GetActiveCamera(), CurrentFocusGuid, CurrentFocusVisual,
                    _tWhite, _tGizmoDot, _sGizmoBadge, screenWin);
            }
            else
            {
                PhotoStudioPlacement.CancelGizmoDrag();
                PhotoStudioProps.CancelGizmoDrag();
                PhotoStudioInputGuard.GizmoHover = false;
                PhotoStudioInputGuard.GizmoDrag = false;
            }

            if (e != null)
            {
                if (e.type == EventType.MouseDown)
                {
                    if (screenWin.Contains(e.mousePosition))
                        PhotoStudioInputGuard.UiDrag = true;
                    else
                    {
                        GUI.FocusControl(null);
                        GUIUtility.keyboardControl = 0;
                        PhotoStudioHotkeys.CancelCapture();
                        ClearConfirm();
                    }
                }
                else if (e.type == EventType.MouseUp)
                {
                    PhotoStudioInputGuard.UiDrag = false;
                    _activeSliderId = null;
                    _rigSliderUndoKey = null;
                    _bgWheelDragMode = 0;
                    // 严禁在此处清空 GUIUtility.hotControl = 0！否则会在 GUILayout.Button 收到 MouseUp 之前把它清空，导致所有按钮点不动！
                }
                else if (PhotoStudioInputGuard.TypingText && e.type == EventType.KeyDown
                    && (e.keyCode == KeyCode.Escape || e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter))
                {
                    GUI.FocusControl(null);
                    GUIUtility.keyboardControl = 0;
                    e.Use();
                }
            }

            Matrix4x4 prevGuiMatrix = GUI.matrix;
            GUISkin prevSkin = GUI.skin;
            if (_studioSkin != null) GUI.skin = _studioSkin;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(s, s, 1f));

            GUI.depth = -110;
            GUI.Box(win, GUIContent.none, _stPanel);

            // 顶部（含左上光圈徽标与右侧目标栏左侧空白）支持整窗拖拽，避开最右侧原图对比、切换目标与关闭按钮
            Rect dragHdr = new Rect(win.x, win.y, _panelW - 158f, 40f);
            HandleDrag(dragHdr);

            // ==================== 左侧主导航图标栏（54px） ====================
            GUI.BeginGroup(new Rect(win.x, win.y, RailW, _panelH));
            GUI.Box(new Rect(1.5f, 1.5f, RailW - 1.5f, _panelH - 3f), GUIContent.none, _stRail);

            // 顶部极简取景框品牌徽标（纯浮空，零冗余外框）
            if (PhotoStudioIcons.LogoAperture != null)
                GUI.DrawTexture(new Rect(11f, 9f, 32f, 32f), PhotoStudioIcons.LogoAperture, ScaleMode.ScaleToFit, true);

            GUI.DrawTexture(new Rect(11f, 49f, RailW - 22f, 1f), _tLine);

            // 5 个一级功能栏（舞台 / 人物 / 姿势 / 光色 / 注视）
            bool stageDot = PhotoStudioBackdrop.BackdropEnabled || PhotoStudioPostFX.DofEnabled;
            bool castDot = PhotoStudioBackdrop.HiddenCount > 0 || PhotoStudioOutfits.HasChangedOutfit(CurrentFocusGuid) || PhotoStudioProps.ActivePropCount > 0;
            bool poseDot = PhotoStudioFaceRig.HasEdits(CurrentFocusGuid) || PhotoStudioPoseBridge.IsLiveStreamActive;
            bool lightDot = PhotoStudioPostFX.Enabled || PhotoStudioRimLight.AnyEnabled || PhotoStudioLights.ToonShadowSoftness > 0.005f || PhotoStudioLights.OutlineAnyCustom || PhotoStudioLights.FogEnabled || PhotoStudioFxFilters.AnyActive;
            bool gazeDot = PhotoStudioLookAt.IsCharacterEnabled(CurrentFocusGuid);

            DrawRailButton(0, 58f, RailW, PhotoStudioIcons.RailStage, T("rail_0"), stageDot);
            DrawRailButton(1, 110f, RailW, PhotoStudioIcons.RailChar, T("rail_1"), castDot);
            DrawRailButton(2, 162f, RailW, PhotoStudioIcons.RailPose, T("rail_2"), poseDot);
            DrawRailButton(3, 214f, RailW, PhotoStudioIcons.RailLight, T("rail_3"), lightDot);
            DrawRailButton(4, 266f, RailW, PhotoStudioIcons.RailGaze, T("rail_4"), gazeDot);
            DrawRailButton(5, Mathf.Max(318f, _panelH - 120f), RailW, PhotoStudioIcons.RailSettings, T("rail_5"), PhotoStudioHotkeys.IsCapturing);

            // 底部工具（语言切换 + 界面缩放）
            GUI.DrawTexture(new Rect(8f, _panelH - 68f, RailW - 16f, 1f), _tLine);
            if (GUI.Button(new Rect(6f, _panelH - 60f, RailW - 12f, 24f), PhotoStudioI18n.ToggleButtonLabel, _sBtn))
                ToggleLanguage();
            string scaleLbl = Mathf.RoundToInt(s * 100f).ToString(CultureInfo.InvariantCulture) + "%";
            int prevBtnFs = _sBtn.fontSize;
            _sBtn.fontSize = 10;
            if (GUI.Button(new Rect(6f, _panelH - 32f, RailW - 12f, 24f), scaleLbl, _sBtn))
                CycleUiScale();
            _sBtn.fontSize = prevBtnFs;
            GUI.EndGroup();

            // 左右分栏竖向细线
            GUI.DrawTexture(new Rect(win.x + RailW, win.y + 1.5f, 1f, _panelH - 3f), _tLine);

            // ==================== 右侧工作区（顶部目标栏 + 二级胶囊 + 滚动内容 + 快门底栏） ====================
            float wsW = _contentW - 1f;
            GUILayout.BeginArea(new Rect(win.x + RailW + 1f, win.y, wsW, _panelH));

            // 顶部紧凑目标栏（38px）
            GUI.Box(new Rect(0f, 1.5f, wsW - 1.5f, 37.5f), GUIContent.none, _stHeader);
            GUI.DrawTexture(new Rect(0f, 39f, wsW - 1.5f, 1f), _tLine);

            Color prevTopCol = GUI.color;
            GUI.color = CurrentFocusGuid != 0UL ? new Color(0.28f, 0.84f, 0.64f, 1f) : new Color(0.55f, 0.62f, 0.72f, 0.7f);
            GUI.DrawTexture(new Rect(10f, 16f, 7f, 7f), _tGizmoDot ?? _tWhite);
            GUI.color = prevTopCol;

            string distTxt = CurrentFocusDist >= 0f ? (" · " + CurrentFocusDist.ToString("0.0", CultureInfo.InvariantCulture) + "m") : "";
            string focusLbl = string.IsNullOrEmpty(CurrentFocusName) ? T("target_auto") : CurrentFocusName;
            GUI.Label(new Rect(22f, 1f, wsW - 180f, 38f), focusLbl + distTxt, _sTitleCompact);

            Rect cmpRect = new Rect(wsW - 154f, 7f, 52f, 24f);
            Event cmpEv = Event.current;
            if (cmpEv != null && cmpEv.type == EventType.MouseDown && cmpEv.button == 0 && cmpRect.Contains(cmpEv.mousePosition))
            {
                _compareHold = true;
                _compareToggle = false;
                cmpEv.Use();
            }
            if (cmpEv != null && (cmpEv.type == EventType.MouseUp || cmpEv.rawType == EventType.MouseUp) && _compareHold)
                _compareHold = false;
            int prevCmpFs = _sBtn.fontSize;
            int prevCmpAccFs = _sBtnAccent.fontSize;
            _sBtn.fontSize = 11;
            _sBtnAccent.fontSize = 11;
            GUI.Box(cmpRect, T("compare_btn"), CompareOriginalActive ? _sBtnAccent : _sBtn);
            _sBtn.fontSize = prevCmpFs;
            _sBtnAccent.fontSize = prevCmpAccFs;

            if (GUI.Button(new Rect(wsW - 98f, 7f, 62f, 24f), T("switch_target"), _sBtn))
                CycleFocusCharacter();
            if (DrawFixedIconButton(new Rect(wsW - 32f, 7f, 24f, 24f), PhotoStudioIcons.IconClose, new Color(0.84f, 0.90f, 0.98f, 0.95f), _sBtn, 12f))
                _userHidden = true;

            GUILayout.Space(44f);

            // 二级胶囊导航条（仅在当前主栏拥有多个子模块时显示）
            DrawSubTabBar();

            // 滚动内容区
            _scroll = GUILayout.BeginScrollView(_scroll, GUIStyle.none, GUI.skin.verticalScrollbar, GUILayout.ExpandHeight(true));
            DrawActiveWorkspaceBody();
            GUILayout.Space(6f);
            GUILayout.EndScrollView();

            // 异常或操作结果轻量提示条
            string errLine = BuildErrorLine();
            if (!string.IsNullOrEmpty(errLine))
            {
                GUILayout.Space(2f);
                GUILayout.BeginHorizontal();
                GUILayout.Space(10f);
                GUILayout.Label(errLine, _sStatus, GUILayout.Height(18f));
                GUILayout.Space(10f);
                GUILayout.EndHorizontal();
            }

            string noticeLine = GetActiveNoticeLine();
            if (!string.IsNullOrEmpty(noticeLine))
            {
                GUILayout.Space(2f);
                GUILayout.BeginHorizontal();
                GUILayout.Space(10f);
                GUILayout.Label(noticeLine, _sStatus, GUILayout.Height(18f));
                GUILayout.Space(10f);
                GUILayout.EndHorizontal();
            }

            // 底部快门与官方 UI 控制区
            GUILayout.Space(4f);
            Rect sep = GUILayoutUtility.GetRect(120f, 1f, GUILayout.ExpandWidth(true));
            GUI.DrawTexture(new Rect(sep.x + 8f, sep.y, Mathf.Max(10f, sep.width - 16f), 1f), _tLine);
            GUILayout.Space(6f);

            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            string shutterLbl = _captureScale > 1
                ? (T("capture_hd") + " (" + _captureScale.ToString(CultureInfo.InvariantCulture) + "x)")
                : T("take_photo");
            int prevAccFs = _sBtnAccent.fontSize;
            int prevSoftFs = _sBtnSoft.fontSize;
            int prevNorFs = _sBtn.fontSize;
            if (PhotoStudioI18n.IsEn) { _sBtnAccent.fontSize = 11; _sBtnSoft.fontSize = 11; _sBtn.fontSize = 11; }

            if (GUILayout.Button(shutterLbl, _sBtnAccent, GUILayout.Height(28f)))
            {
                GUI.FocusControl(null);
                ExtendCaptureShield(0.60f);
                _pendingTakePhoto = true;
            }
            GUILayout.Space(4f);
            string resBtnLbl = _captureScale.ToString(CultureInfo.InvariantCulture) + "x";
            if (GUILayout.Button(resBtnLbl, _captureScale > 1 ? _sBtnSoft : _sBtn, GUILayout.Width(34f), GUILayout.Height(28f)))
            {
                GUI.FocusControl(null);
                CycleCaptureScale();
            }
            GUILayout.Space(4f);
            float cutW = PhotoStudioI18n.IsEn ? 70f : 64f;
            if (DrawIconTextButton(PhotoStudioIcons.IconCutout, T("shutter_cutout"), Color.white, _sBtnSoft, cutW, 28f, 14f))
            {
                GUI.FocusControl(null);
                ExtendCaptureShield(0.60f);
                _pendingTakeCutout = true;
            }
            GUILayout.Space(4f);
            float hideW = PhotoStudioI18n.IsEn ? 94f : 94f;
            if (GUILayout.Button(_hideOfficialPanel ? T("show_official") : T("hide_official"),
                _hideOfficialPanel ? _sBtnSoft : _sBtn, GUILayout.Width(hideW), GUILayout.Height(28f)))
            {
                GUI.FocusControl(null);
                ToggleHideOfficialPanel();
            }

            _sBtnAccent.fontSize = prevAccFs;
            _sBtnSoft.fontSize = prevSoftFs;
            _sBtn.fontSize = prevNorFs;
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();

            GUILayout.Space(3f);
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            string hkPanel = PhotoStudioHotkeys.FormatCompact(HotkeyAction.TogglePanel);
            string hkGaze = PhotoStudioHotkeys.FormatCompact(HotkeyAction.LockCursorGaze);
            string footerTxt = (!string.IsNullOrEmpty(hkPanel) || !string.IsNullOrEmpty(hkGaze))
                ? (PhotoStudioI18n.IsEn
                    ? ((string.IsNullOrEmpty(hkPanel) ? "" : (hkPanel + " Hide · ")) + (string.IsNullOrEmpty(hkGaze) ? "" : (hkGaze + " Gaze · ")) + "Dbl-click reset")
                    : ((string.IsNullOrEmpty(hkPanel) ? "" : (hkPanel + " 隐面板 · ")) + (string.IsNullOrEmpty(hkGaze) ? "" : (hkGaze + " 锁视线 · ")) + "双击滑块复位"))
                : T("footer");
            GUILayout.Label(footerTxt, _sFooter, GUILayout.Height(16f));
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
            GUILayout.Space(5f);

            GUILayout.EndArea();
            GUI.matrix = prevGuiMatrix;
            GUI.skin = prevSkin;

            string focusedCtrl = GUI.GetNameOfFocusedControl();
            bool typingNow =
                focusedCtrl == "PPS_AnimSearch" ||
                focusedCtrl == "PPS_PropSearch" ||
                focusedCtrl == "PPS_PresetName" ||
                focusedCtrl == "PPS_PoseName" ||
                focusedCtrl == "PPS_DuoName" ||
                focusedCtrl == "PPS_ExprName" ||
                focusedCtrl == "PPS_BgR" ||
                focusedCtrl == "PPS_BgG" ||
                focusedCtrl == "PPS_BgB" ||
                focusedCtrl == "PPS_BgHex" ||
                GUIUtility.keyboardControl != 0;
            PhotoStudioInputGuard.TypingText = typingNow;
            if (typingNow) PhotoStudioInputGuard.TypingHoldUntil = Time.unscaledTime + 0.22f;

            if (e != null && screenWin.Contains(e.mousePosition) && e.type == EventType.ScrollWheel)
                e.Use();
        }

        private void DrawRailButton(int idx, float y, float railW, Texture2D icon, string label, bool activeDot)
        {
            bool selected = (_rail == idx);
            Rect r = new Rect(5f, y, railW - 10f, 46f);

            if (GUI.Button(r, GUIContent.none, selected ? _sRailBtnOn : _sRailBtn))
            {
                SwitchRail(idx, _railSub[idx]);
            }

            if (Event.current != null && Event.current.type == EventType.Repaint)
            {
                Color prev = GUI.color;
                if (selected)
                {
                    GUI.color = new Color(0.24f, 0.78f, 1.00f, 1f);
                    GUI.DrawTexture(new Rect(1f, y + 10f, 3f, 26f), _tWhite);
                }
                if (icon != null)
                {
                    GUI.color = selected ? Color.white : new Color(0.72f, 0.80f, 0.90f, 0.92f);
                    GUI.DrawTexture(new Rect(r.x + (r.width - 20f) * 0.5f, r.y + 5f, 20f, 20f), icon, ScaleMode.ScaleToFit, true);
                }
                if (activeDot)
                {
                    GUI.color = new Color(0.28f, 0.84f, 0.98f, 0.95f);
                    GUI.DrawTexture(new Rect(r.xMax - 9f, r.y + 5f, 5f, 5f), _tGizmoDot ?? _tWhite);
                }
                GUI.color = prev;
            }

            GUI.Label(new Rect(r.x, r.y + 26f, r.width, 16f), label, selected ? _sRailLblOn : _sRailLbl);
        }

        private void SwitchRail(int railIdx, int subIdx)
        {
            _rail = Mathf.Clamp(railIdx, 0, 5);
            _railSub[_rail] = subIdx;
            GUI.FocusControl(null);
            PhotoStudioHotkeys.CancelCapture();
            ClearConfirm();
            PhotoStudioPlacement.CancelGizmoDrag();
            PhotoStudioProps.CancelGizmoDrag();
            PhotoStudioPoseRig.CancelDrag();
            if (_rail == 1 && subIdx == 2)
                PhotoStudioProps.EnsureCatalogLoaded();
            else if (_rail == 2)
            {
                if (subIdx == 3) PhotoStudioExpressions.EnsureCatalogLoaded();
                if (subIdx == 4)
                {
                    PhotoStudioPoseRig.EnsurePosesLoaded();
                    PhotoStudioDuoPose.EnsureLoaded();
                    if (string.IsNullOrEmpty(_poseNameInput)) _poseNameInput = PhotoStudioPoseRig.SuggestNextPoseName();
                    if (string.IsNullOrEmpty(_duoNameInput)) _duoNameInput = PhotoStudioDuoPose.SuggestNextName();
                }
            }
            else if (_rail == 3 && subIdx == 3)
            {
                PhotoStudioPresets.EnsureLoaded();
                if (string.IsNullOrEmpty(_presetNameInput)) _presetNameInput = PhotoStudioPresets.SuggestNextName();
            }
        }

        private void DrawSubTabBar()
        {
            string[] labels = null;
            bool[] dots = null;
            if (_rail == 0)
            {
                labels = new string[] { T("sub_lens"), T("sub_bg"), T("sub_bm") };
                dots = new bool[] { PhotoStudioPostFX.DofEnabled, PhotoStudioBackdrop.BackdropEnabled, HasAnySavedBookmark() };
            }
            else if (_rail == 1)
            {
                labels = new string[] { T("sub_move"), T("sub_outfit"), T("sub_props"), T("sub_cast") };
                dots = new bool[] { false, PhotoStudioOutfits.HasChangedOutfit(CurrentFocusGuid), PhotoStudioProps.ActivePropCount > 0, PhotoStudioBackdrop.HiddenCount > 0 };
            }
            else if (_rail == 2)
            {
                labels = new string[] { T("sub_rig"), T("sub_hand"), T("sub_face"), T("sub_anim"), T("sub_lib") };
                dots = new bool[] { false, false, PhotoStudioFaceRig.HasEdits(CurrentFocusGuid), false, false };
            }
            else if (_rail == 3)
            {
                labels = new string[] { T("sub_lights"), T("sub_grade"), T("sub_fx"), T("sub_preset") };
                dots = new bool[] { PhotoStudioRimLight.AnyEnabled || PhotoStudioLights.ToonShadowSoftness > 0.005f, PhotoStudioPostFX.Enabled, PhotoStudioFxFilters.AnyActive || PhotoStudioLights.OutlineAnyCustom || PhotoStudioLights.FogEnabled, false };
            }

            if (labels == null) return;

            int curSub = Mathf.Clamp(_railSub[_rail], 0, labels.Length - 1);
            _railSub[_rail] = curSub;

            int pillFs = (labels.Length >= 5 && PhotoStudioI18n.IsEn) ? 10 : (PhotoStudioI18n.IsEn ? 11 : 11);
            _sPill.fontSize = pillFs;
            _sPillOn.fontSize = pillFs;

            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            for (int i = 0; i < labels.Length; i++)
            {
                if (i > 0) GUILayout.Space(4f);
                string txt = (dots != null && i < dots.Length && dots[i]) ? ("● " + labels[i]) : labels[i];
                if (GUILayout.Button(txt, curSub == i ? _sPillOn : _sPill, GUILayout.Height(24f)))
                    SwitchRail(_rail, i);
            }
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
            GUILayout.Space(6f);
        }

        private void DrawActiveWorkspaceBody()
        {
            if (_rail == 0)
            {
                int sub = _railSub[0];
                if (sub == 0) DrawCameraLensSubView();
                else if (sub == 1) DrawBackdropSubView();
                else DrawCameraBookmarksSubView();
            }
            else if (_rail == 1)
            {
                int sub = _railSub[1];
                if (sub == 0) DrawPlacementTab();
                else if (sub == 1) DrawOutfitsSubView();
                else if (sub == 2) DrawPropsSubView();
                else DrawCastVisibilitySubView();
            }
            else if (_rail == 2)
            {
                int sub = _railSub[2];
                if (sub == 0) DrawPoseRigJointsSubView();
                else if (sub == 1) DrawPoseRigHandsSubView();
                else if (sub == 2) DrawPoseRigFaceSubView();
                else if (sub == 3) DrawMotionTab();
                else DrawPoseLibrarySubView();
            }
            else if (_rail == 3)
            {
                int sub = _railSub[3];
                if (sub == 0) DrawLightsTab();
                else if (sub == 1) DrawPostFxTab();
                else if (sub == 2) DrawFxFiltersSubView();
                else DrawPresetsTab();
            }
            else if (_rail == 4)
            {
                DrawLookAtTab();
            }
            else
            {
                DrawSettingsTab();
            }
        }

        private string GetActiveNoticeLine()
        {
            if (!string.IsNullOrEmpty(PhotoStudioCapture.LastNotice) && (Time.unscaledTime - PhotoStudioCapture.LastNoticeTime) < 5.0f)
                return PhotoStudioCapture.LastNotice;
            if (_rail == 2 && !string.IsNullOrEmpty(PhotoStudioDuoPose.LastNotice) && (Time.unscaledTime - PhotoStudioDuoPose.LastNoticeTime) < 4.5f)
                return PhotoStudioDuoPose.LastNotice;
            if (_rail == 2 && !string.IsNullOrEmpty(PhotoStudioPoseRig.LastNotice) && (Time.unscaledTime - PhotoStudioPoseRig.LastNoticeTime) < 4.5f)
                return PhotoStudioPoseRig.LastNotice;
            if (_rail == 1 && !string.IsNullOrEmpty(PhotoStudioOutfits.LastNotice) && Time.unscaledTime < PhotoStudioOutfits.LastNoticeUntil)
                return PhotoStudioOutfits.LastNotice;
            return "";
        }

        private static bool HasAnySavedBookmark()
        {
            for (int i = 0; i < PhotoStudioCamera.Bookmarks.Length; i++)
                if (PhotoStudioCamera.Bookmarks[i].Saved) return true;
            return false;
        }

        private void BeginCard()
        {
            GUILayout.BeginVertical(_sCardBox);
        }

        private void EndCard()
        {
            GUILayout.EndVertical();
        }

        private static bool DrawFixedIconButton(Rect r, Texture2D icon, Color iconTint, GUIStyle style, float iconSz)
        {
            bool clicked = GUI.Button(r, GUIContent.none, style);
            if (Event.current != null && Event.current.type == EventType.Repaint && icon != null)
            {
                Color prev = GUI.color;
                GUI.color = iconTint;
                GUI.DrawTexture(new Rect(r.x + (r.width - iconSz) * 0.5f, r.y + (r.height - iconSz) * 0.5f, iconSz, iconSz), icon, ScaleMode.ScaleToFit, true);
                GUI.color = prev;
            }
            return clicked;
        }

        private static bool DrawIconButton(Texture2D icon, Color iconTint, GUIStyle style, float w, float h, float iconSz)
        {
            bool clicked = GUILayout.Button(GUIContent.none, style, GUILayout.Width(w), GUILayout.Height(h));
            Rect r = GUILayoutUtility.GetLastRect();
            if (Event.current != null && Event.current.type == EventType.Repaint && icon != null)
            {
                Color prev = GUI.color;
                GUI.color = iconTint;
                GUI.DrawTexture(new Rect(r.x + (r.width - iconSz) * 0.5f, r.y + (r.height - iconSz) * 0.5f, iconSz, iconSz), icon, ScaleMode.ScaleToFit, true);
                GUI.color = prev;
            }
            return clicked;
        }

        private static bool DrawIconTextButton(Texture2D icon, string text, Color iconTint, GUIStyle style, float w, float h, float iconSz)
        {
            bool clicked = w > 0f
                ? GUILayout.Button("    " + text, style, GUILayout.Width(w), GUILayout.Height(h))
                : GUILayout.Button("    " + text, style, GUILayout.Height(h));
            Rect r = GUILayoutUtility.GetLastRect();
            if (Event.current != null && Event.current.type == EventType.Repaint && icon != null)
            {
                Color prev = GUI.color;
                GUI.color = iconTint;
                GUI.DrawTexture(new Rect(r.x + 8f, r.y + (r.height - iconSz) * 0.5f, iconSz, iconSz), icon, ScaleMode.ScaleToFit, true);
                GUI.color = prev;
            }
            return clicked;
        }

        private void ShowFloatingToast(string msg, float seconds)
        {
            _toastMsg = msg ?? "";
            _toastUntil = Time.unscaledTime + Mathf.Max(0.5f, seconds);
        }

        private void DrawFloatingToastBadgeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            float topY = PhotoStudioPoseBridge.LiveCountdownRemain > 0f ? 116f : 32f;
            GUIStyle st = new GUIStyle(_sStatus);
            st.alignment = TextAnchor.MiddleCenter;
            st.fontSize = 13;
            st.wordWrap = false;
            Vector2 sz = st.CalcSize(new GUIContent(text));
            float bw = Mathf.Clamp(sz.x + 34f, 180f, Screen.width - 40f);
            float bh = 34f;
            Rect r = new Rect((Screen.width - bw) * 0.5f, topY, bw, bh);
            GUI.depth = -155;
            GUI.Box(r, GUIContent.none, _stPanel);
            GUI.Label(r, text, st);
        }

        private void DrawLiveFreezeCountdownBadge()
        {
            int sec = Mathf.Max(1, Mathf.CeilToInt(PhotoStudioPoseBridge.LiveCountdownRemain));
            float bw = 240f;
            float bh = 74f;
            Rect r = new Rect((Screen.width - bw) * 0.5f, 34f, bw, bh);
            GUI.depth = -150;
            GUI.Box(r, GUIContent.none, _stPanel);
            GUIStyle big = new GUIStyle(_sTitle);
            big.alignment = TextAnchor.MiddleCenter;
            big.fontSize = 30;
            GUI.Label(new Rect(r.x, r.y + 4f, r.width, 40f), sec.ToString(CultureInfo.InvariantCulture), big);
            GUIStyle sub = new GUIStyle(_sStatus);
            sub.alignment = TextAnchor.MiddleCenter;
            sub.fontSize = 13;
            GUI.Label(new Rect(r.x, r.y + 42f, r.width, 24f), T("rig_live_counting") + sec.ToString(CultureInfo.InvariantCulture) + "s", sub);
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
            if (string.IsNullOrEmpty(_poseNameInput) || _poseNameInput.StartsWith("姿势 ") || _poseNameInput.StartsWith("Pose "))
                _poseNameInput = PhotoStudioPoseRig.SuggestNextPoseName();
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
            if (!string.IsNullOrEmpty(PhotoStudioPoseRig.LastError))
                return T("err_rig") + PhotoStudioPoseRig.LastError;
            if (!string.IsNullOrEmpty(PhotoStudioPoseBridge.LastError))
                return T("err_bridge") + PhotoStudioPoseBridge.LastError;
            return "";
        }

        private void DrawLightsTab()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            BeginCard();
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
            float toonSoftPct = PhotoStudioLights.ToonShadowSoftness * 100f;
            DrawSlider("L_tsoft", T("toon_soft"), ref toonSoftPct, 0f, 100f, 0f, "%");
            PhotoStudioLights.ToonShadowSoftness = toonSoftPct / 100f;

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
            EndCard();

            GUILayout.Space(8f);
            BeginCard();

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
                EndCard();
                GUILayout.EndVertical();
                GUILayout.Space(10f);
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
            Rect swRect = GUILayoutUtility.GetRect(120f, 14f, GUILayout.ExpandWidth(true));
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
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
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
            Rect swRect = GUILayoutUtility.GetRect(120f, 14f, GUILayout.ExpandWidth(true));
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

        private void DrawCameraLensSubView()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            // 卡片 1：焦段、FOV、倾斜与防穿模
            BeginCard();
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
            if (GUILayout.Button(T("reset_lens"), _sBtn, GUILayout.Width(86f), GUILayout.Height(25f)))
                PhotoStudioCamera.ResetToVanilla();
            GUILayout.EndHorizontal();

            // 房屋墙体与完整屋顶控制（拍外景街拍一键补全二楼与屋顶，退出相机自动还原！）
            GUILayout.Space(7f);
            GUILayout.Label(T("wall_sec"), _sSub);
            int curWall = PhotoStudioCamera.GetWallMode();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("wall_down"), curWall == 0 ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
                PhotoStudioCamera.SetWallMode(0);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("wall_half"), curWall == 1 ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
                PhotoStudioCamera.SetWallMode(1);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("wall_full"), curWall == 2 ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
                PhotoStudioCamera.SetWallMode(2);
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("floor_down"), _sBtn, GUILayout.Height(24f)))
                PhotoStudioCamera.StepBuildingFloor(-1);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("floor_up"), _sBtn, GUILayout.Height(24f)))
                PhotoStudioCamera.StepBuildingFloor(1);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("wall_roof"), PhotoStudioCamera.FullRoofActive ? _sBtnAccent : _sBtnSoft, GUILayout.Height(24f)))
                PhotoStudioCamera.SetFullHouseWithRoof();
            GUILayout.EndHorizontal();
            EndCard();

            GUILayout.Space(8f);

            // 卡片 2：构图参考线
            BeginCard();
            GUILayout.Label(T("guides_sec"), _sSub);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("guide_off"), PhotoStudioCamera.GuideMode == 0 ? _sBtnAccent : _sBtn, GUILayout.Height(25f))) PhotoStudioCamera.GuideMode = 0;
            GUILayout.Space(4f);
            if (GUILayout.Button(T("guide_thirds"), PhotoStudioCamera.GuideMode == 1 ? _sBtnAccent : _sBtn, GUILayout.Height(25f))) PhotoStudioCamera.GuideMode = 1;
            GUILayout.Space(4f);
            if (GUILayout.Button("9:16", PhotoStudioCamera.GuideMode == 2 ? _sBtnAccent : _sBtn, GUILayout.Height(25f))) PhotoStudioCamera.GuideMode = 2;
            GUILayout.Space(4f);
            if (GUILayout.Button(T("guide_cross"), PhotoStudioCamera.GuideMode == 3 ? _sBtnAccent : _sBtn, GUILayout.Height(25f))) PhotoStudioCamera.GuideMode = 3;
            GUILayout.EndHorizontal();
            EndCard();

            GUILayout.Space(8f);

            // 卡片 3：智能景深与自动追焦
            BeginCard();
            GUILayout.Label(T("dof_sec"), _sSub);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(PhotoStudioPostFX.DofEnabled ? T("dof_toggle_on") : T("dof_toggle_off"),
                PhotoStudioPostFX.DofEnabled ? _sBtnAccent : _sBtn, GUILayout.Height(27f)))
                ToggleSmartBackgroundBlur();
            GUILayout.Space(5f);
            if (GUILayout.Button(PhotoStudioPostFX.DofAutoTrack ? T("autofocus_on") : T("autofocus_off"),
                PhotoStudioPostFX.DofAutoTrack ? _sBtnSoft : _sBtn, GUILayout.Height(27f)))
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
                    if (GUILayout.Button(T("dof_pin_btn"), _sBtnSoft, GUILayout.Width(90f), GUILayout.Height(24f)))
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
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawCameraBookmarksSubView()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            BeginCard();
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("cam_bm_sec"), _sSub, GUILayout.Height(22f));
            GUILayout.FlexibleSpace();
            if (HasAnySavedBookmark() && GUILayout.Button(T("cam_clear_all"), _sBtn, GUILayout.Width(54f), GUILayout.Height(22f)))
                PhotoStudioCamera.ClearAllBookmarks();
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);
            for (int row = 0; row < 3; row++)
            {
                if (row > 0) GUILayout.Space(5f);
                GUILayout.BeginHorizontal();
                for (int col = 0; col < 2; col++)
                {
                    if (col > 0) GUILayout.Space(6f);
                    int idx = row * 2 + col;
                    CameraBookmarkSlot slot = PhotoStudioCamera.Bookmarks[idx];
                    bool active = slot.Saved && PhotoStudioCamera.ActiveBookmarkIdx == idx;
                    string lbl = T("cam_slot") + (idx + 1).ToString(CultureInfo.InvariantCulture);

                    if (GUILayout.Button(slot.Saved ? ("● " + lbl) : lbl,
                        active ? _sBtnAccent : (slot.Saved ? _sBtnSoft : _sBtn), GUILayout.Height(28f)))
                    {
                        if (slot.Saved) PhotoStudioCamera.LoadBookmark(idx);
                        else PhotoStudioCamera.SaveBookmark(idx);
                    }
                    GUILayout.Space(3f);
                    Color saveTint = slot.Saved ? new Color(0.76f, 0.92f, 1.00f, 0.98f) : new Color(0.74f, 0.82f, 0.90f, 0.90f);
                    if (DrawIconButton(PhotoStudioIcons.IconSave, saveTint, _sBtn, 26f, 28f, 14f))
                        PhotoStudioCamera.SaveBookmark(idx);
                    if (slot.Saved)
                    {
                        GUILayout.Space(2f);
                        if (DrawIconButton(PhotoStudioIcons.IconClose, new Color(0.84f, 0.88f, 0.94f, 0.90f), _sBtn, 22f, 28f, 11f))
                            PhotoStudioCamera.ClearBookmark(idx);
                    }
                }
                GUILayout.EndHorizontal();
            }
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawBackdropSubView()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            // 卡片 1：背景模式 + 一键透明立绘抠图
            BeginCard();
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("studio_bg_sec"), _sSub, GUILayout.Height(24f));
            GUILayout.FlexibleSpace();
            if (DrawIconTextButton(PhotoStudioIcons.IconCutout, T("bg_cutout"), Color.white, _sBtnSoft, PhotoStudioI18n.IsEn ? 132f : 122f, 24f, 13f))
            {
                GUI.FocusControl(null);
                ExtendCaptureShield(0.60f);
                _pendingTakeCutout = true;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);
            int prevBgBtnFs = _sBtn.fontSize;
            int prevBgAccFs = _sBtnAccent.fontSize;
            _sBtn.fontSize = 11;
            _sBtnAccent.fontSize = 11;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("bg_scene"), PhotoStudioBackdrop.BackdropMode == 0 ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
                PhotoStudioBackdrop.SetBackdropMode(0);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("bg_solid"), PhotoStudioBackdrop.BackdropMode == 1 ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
                PhotoStudioBackdrop.SetBackdropMode(1);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("bg_image"), PhotoStudioBackdrop.BackdropMode == 2 ? _sBtnAccent : _sBtn, GUILayout.Height(28f)))
                PhotoStudioBackdrop.SetBackdropMode(2);
            GUILayout.EndHorizontal();
            _sBtn.fontSize = prevBgBtnFs;
            _sBtnAccent.fontSize = prevBgAccFs;
            EndCard();

            if (PhotoStudioBackdrop.BackdropMode == 1)
            {
                PhotoStudioBackdrop.EnsureCustomColorsLoaded();
                GUILayout.Space(8f);
                BeginCard();

                // 1) 9 款内置纯色大色块视觉色卡（圆角色片 + 选中高亮描边）
                GUILayout.BeginHorizontal();
                for (int pIdx = 0; pIdx < PhotoStudioBackdrop.PresetColors.Length; pIdx++)
                {
                    if (pIdx > 0) GUILayout.Space(4f);
                    bool act = (PhotoStudioBackdrop.ActivePresetIdx == pIdx);
                    Rect sr = GUILayoutUtility.GetRect(22f, 24f, GUILayout.ExpandWidth(true), GUILayout.Height(24f));
                    if (GUI.Button(sr, GUIContent.none, GUIStyle.none))
                    {
                        GUI.FocusControl(null);
                        PhotoStudioBackdrop.ApplyPreset(pIdx);
                    }
                    if (Event.current != null && Event.current.type == EventType.Repaint)
                    {
                        Color prev = GUI.color;
                        GUI.color = new Color(0.05f, 0.08f, 0.12f, 0.72f);
                        GUI.DrawTexture(new Rect(sr.x - 1f, sr.y - 1f, sr.width + 2f, sr.height + 2f), PhotoStudioIcons.SwatchFill ?? _tWhite);
                        GUI.color = PhotoStudioBackdrop.PresetColors[pIdx];
                        GUI.DrawTexture(sr, PhotoStudioIcons.SwatchFill ?? _tWhite);
                        if (act && PhotoStudioIcons.SwatchRing != null)
                        {
                            GUI.color = new Color(0.24f, 0.82f, 1.00f, 1.00f);
                            GUI.DrawTexture(new Rect(sr.x - 1.5f, sr.y - 1.5f, sr.width + 3f, sr.height + 3f), PhotoStudioIcons.SwatchRing);
                        }
                        GUI.color = prev;
                    }
                }
                GUILayout.EndHorizontal();

                // 2) 自定义收藏色板（支持一键收藏当前色，左键套用，右键删除，持久化保存）
                GUILayout.Space(6f);
                GUILayout.BeginHorizontal();
                GUILayout.Label(T("bg_custom_sec"), _sSub, GUILayout.Height(22f));
                GUILayout.FlexibleSpace();
                float addW = PhotoStudioI18n.IsEn ? 92f : 96f;
                if (GUILayout.Button(T("bg_custom_add"), _sBtnSoft, GUILayout.Width(addW), GUILayout.Height(22f)))
                {
                    GUI.FocusControl(null);
                    PhotoStudioBackdrop.AddCurrentToCustomColors();
                }
                GUILayout.EndHorizontal();

                int customCount = PhotoStudioBackdrop.CustomColors.Count;
                if (customCount > 0)
                {
                    GUILayout.Space(4f);
                    int pendingRemoveIdx = -1;
                    int rows = (customCount + 8) / 9;
                    Event ce = Event.current;
                    for (int row = 0; row < rows; row++)
                    {
                        if (row > 0) GUILayout.Space(4f);
                        GUILayout.BeginHorizontal();
                        for (int col = 0; col < 9; col++)
                        {
                            if (col > 0) GUILayout.Space(4f);
                            int cIdx = row * 9 + col;
                            Rect sr = GUILayoutUtility.GetRect(22f, 22f, GUILayout.ExpandWidth(true), GUILayout.Height(22f));
                            if (cIdx < customCount)
                            {
                                bool act = (PhotoStudioBackdrop.ActiveCustomIdx == cIdx);
                                if (ce != null && ce.type == EventType.MouseDown && sr.Contains(ce.mousePosition))
                                {
                                    GUI.FocusControl(null);
                                    if (ce.button == 0)
                                    {
                                        PhotoStudioBackdrop.ApplyCustomColor(cIdx);
                                        ce.Use();
                                    }
                                    else if (ce.button == 1)
                                    {
                                        pendingRemoveIdx = cIdx;
                                        ce.Use();
                                    }
                                }
                                if (ce != null && ce.type == EventType.Repaint)
                                {
                                    Color prev = GUI.color;
                                    GUI.color = new Color(0.05f, 0.08f, 0.12f, 0.72f);
                                    GUI.DrawTexture(new Rect(sr.x - 1f, sr.y - 1f, sr.width + 2f, sr.height + 2f), PhotoStudioIcons.SwatchFill ?? _tWhite);
                                    GUI.color = PhotoStudioBackdrop.CustomColors[cIdx];
                                    GUI.DrawTexture(sr, PhotoStudioIcons.SwatchFill ?? _tWhite);
                                    if (act && PhotoStudioIcons.SwatchRing != null)
                                    {
                                        GUI.color = new Color(0.24f, 0.82f, 1.00f, 1.00f);
                                        GUI.DrawTexture(new Rect(sr.x - 1.5f, sr.y - 1.5f, sr.width + 3f, sr.height + 3f), PhotoStudioIcons.SwatchRing);
                                    }
                                    GUI.color = prev;
                                }
                            }
                        }
                        GUILayout.EndHorizontal();
                    }
                    if (pendingRemoveIdx >= 0)
                        PhotoStudioBackdrop.RemoveCustomColor(pendingRemoveIdx);

                    GUILayout.Space(2f);
                    GUILayout.Label(T("bg_custom_hint"), _sFooter, GUILayout.Height(15f));
                }

                // 细分割线
                GUILayout.Space(5f);
                Rect divR = GUILayoutUtility.GetRect(10f, 1f, GUILayout.ExpandWidth(true), GUILayout.Height(1f));
                if (Event.current != null && Event.current.type == EventType.Repaint)
                    GUI.DrawTexture(divR, _tLine);

                // 3) CSP / PS 同款色轮（外圈 360° 色相环 + 内接明度/饱和度方块）
                GUILayout.Space(6f);
                DrawBackdropColorWheel();

                // 4) 当前色预览 + RGB (0-255) + #HEX 直接数值输入条（带键盘防穿透）
                GUILayout.Space(6f);
                DrawBackdropRgbHexBar();

                // 5) H / S / V 精细微调滑块（与色轮及 RGB/HEX 双向实时同步）
                GUILayout.Space(4f);
                float h = PhotoStudioBackdrop.Hue * 360f;
                float s = PhotoStudioBackdrop.Sat * 100f;
                float v = PhotoStudioBackdrop.Val * 100f;
                float prevH = h, prevS = s, prevV = v;
                DrawHueSlider("BG_h", T("bg_hue"), ref h, 216f);
                DrawSlider("BG_s", T("bg_sat"), ref s, 0f, 100f, 2f, "%");
                DrawSlider("BG_v", T("bg_val"), ref v, 0f, 100f, 97f, "%");
                if (Mathf.Abs(h - prevH) > 0.2f || Mathf.Abs(s - prevS) > 0.2f || Mathf.Abs(v - prevV) > 0.2f)
                {
                    GUI.FocusControl(null);
                    PhotoStudioBackdrop.SetColorFromHsv(h / 360f, s / 100f, v / 100f);
                }

                EndCard();
            }
            else if (PhotoStudioBackdrop.BackdropMode == 2)
            {
                DrawImageBackdropCard();
            }

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawImageBackdropCard()
        {
            PhotoStudioBackdrop.EnsureImageLibraryLoaded();
            GUILayout.Space(8f);

            int prevBtnFs = _sBtn.fontSize;
            int prevSoftFs = _sBtnSoft.fontSize;
            int prevAccFs = _sBtnAccent.fontSize;
            _sBtn.fontSize = 11;
            _sBtnSoft.fontSize = 11;
            _sBtnAccent.fontSize = 11;

            // 卡片 A：导入图片 + 图库缩略图墙
            BeginCard();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("bg_img_pick"), _sBtnAccent, GUILayout.Height(27f)))
            {
                GUI.FocusControl(null);
                PhotoStudioBackdrop.PickAndImportBackdropImage();
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("bg_img_folder"), _sBtnSoft, GUILayout.Width(72f), GUILayout.Height(27f)))
            {
                try
                {
                    string d = PhotoStudioBackdrop.BackdropsDirectory;
                    if (!System.IO.Directory.Exists(d)) System.IO.Directory.CreateDirectory(d);
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + d + "\"");
                }
                catch { }
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("refresh"), _sBtn, GUILayout.Width(48f), GUILayout.Height(27f)))
            {
                GUI.FocusControl(null);
                PhotoStudioBackdrop.RefreshImageLibrary();
            }
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(PhotoStudioBackdrop.ImageNotice) && Time.unscaledTime < PhotoStudioBackdrop.ImageNoticeUntil)
            {
                GUILayout.Space(4f);
                GUILayout.Label(PhotoStudioBackdrop.ImageNotice, _sStatus);
            }

            List<BackdropImageEntry> lib = PhotoStudioBackdrop.ImageLibrary;
            GUILayout.Space(6f);
            if (lib.Count == 0)
            {
                GUILayout.Label(T("bg_img_empty"), _sStatus);
            }
            else
            {
                int pendingDeleteIdx = -1;
                int rows = (lib.Count + 2) / 3;
                Event e = Event.current;
                for (int r = 0; r < rows; r++)
                {
                    if (r > 0) GUILayout.Space(5f);
                    GUILayout.BeginHorizontal();
                    for (int c = 0; c < 3; c++)
                    {
                        if (c > 0) GUILayout.Space(5f);
                        int idx = r * 3 + c;
                        Rect tr = GUILayoutUtility.GetRect(60f, 54f, GUILayout.ExpandWidth(true), GUILayout.Height(54f));
                        if (idx < lib.Count)
                        {
                            BackdropImageEntry ent = lib[idx];
                            bool active = string.Equals(PhotoStudioBackdrop.ActiveImagePath, ent.FilePath, StringComparison.OrdinalIgnoreCase);

                            if (e != null && e.type == EventType.MouseDown && tr.Contains(e.mousePosition))
                            {
                                GUI.FocusControl(null);
                                if (e.button == 0)
                                {
                                    PhotoStudioBackdrop.SelectBackdropImage(ent.FilePath);
                                    e.Use();
                                }
                                else if (e.button == 1)
                                {
                                    pendingDeleteIdx = idx;
                                    e.Use();
                                }
                            }

                            if (e != null && e.type == EventType.Repaint)
                            {
                                Color prevCol = GUI.color;
                                // 外框（选中亮蓝，未选中微暗框）
                                GUI.color = active ? new Color(0.24f, 0.82f, 1.00f, 1.00f) : new Color(0.16f, 0.22f, 0.30f, 0.85f);
                                GUI.DrawTexture(new Rect(tr.x - 1.5f, tr.y - 1.5f, tr.width + 3f, tr.height + 3f), _tWhite);
                                GUI.color = Color.white;
                                if (ent.Thumb != null)
                                    GUI.DrawTexture(tr, ent.Thumb, ScaleMode.ScaleAndCrop);
                                else
                                {
                                    GUI.color = new Color(0.10f, 0.13f, 0.18f, 1f);
                                    GUI.DrawTexture(tr, _tWhite);
                                }
                                GUI.color = prevCol;
                            }
                        }
                    }
                    GUILayout.EndHorizontal();
                }

                if (pendingDeleteIdx >= 0)
                    PhotoStudioBackdrop.DeleteLibraryImage(pendingDeleteIdx);

                GUILayout.Space(3f);
                GUILayout.Label(T("bg_custom_hint"), _sFooter, GUILayout.Height(15f));
            }
            EndCard();

            // 卡片 B：空间模式、景深快捷联动与构图微调
            if (PhotoStudioBackdrop.HasLoadedImage)
            {
                GUILayout.Space(8f);
                BeginCard();

                GUILayout.BeginHorizontal();
                GUILayout.Label(T("bg_img_adjust_sec"), _sSub, GUILayout.Height(22f));
                GUILayout.FlexibleSpace();
                if (GUILayout.Button(T("fx_reset_all"), _sBtn, GUILayout.Width(52f), GUILayout.Height(22f)))
                    PhotoStudioBackdrop.ResetImageTransform();
                GUILayout.EndHorizontal();

                GUILayout.Space(5f);
                // 跟随镜头 vs 固定在 3D 空间（真视差）
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(T("bg_img_follow"), PhotoStudioBackdrop.ImageFollowCamera ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                    PhotoStudioBackdrop.SetImageFollowCamera(true, GetActiveCamera());
                GUILayout.Space(4f);
                if (GUILayout.Button(T("bg_img_locked"), !PhotoStudioBackdrop.ImageFollowCamera ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                    PhotoStudioBackdrop.SetImageFollowCamera(false, GetActiveCamera());
                GUILayout.EndHorizontal();

                if (!PhotoStudioBackdrop.ImageFollowCamera)
                {
                    GUILayout.Space(4f);
                    if (GUILayout.Button(T("bg_img_snap_cam"), _sBtnSoft, GUILayout.Height(24f)))
                        PhotoStudioBackdrop.SnapWorldAnchorToCamera(GetActiveCamera());
                }

                // 快捷开关：真景深虚化 + 水平翻转
                GUILayout.Space(5f);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(PhotoStudioPostFX.DofEnabled ? T("dof_toggle_on") : T("dof_toggle_off"),
                    PhotoStudioPostFX.DofEnabled ? _sBtnAccent : _sBtnSoft, GUILayout.Height(25f)))
                {
                    PhotoStudioPostFX.DofEnabled = !PhotoStudioPostFX.DofEnabled;
                    if (PhotoStudioPostFX.DofEnabled) DisableOfficialDoFIfNeeded();
                }
                GUILayout.Space(4f);
                if (GUILayout.Button(PhotoStudioBackdrop.ImageFlipX ? T("bg_img_flip_on") : T("bg_img_flip_off"),
                    PhotoStudioBackdrop.ImageFlipX ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                    PhotoStudioBackdrop.ImageFlipX = !PhotoStudioBackdrop.ImageFlipX;
                GUILayout.EndHorizontal();

                GUILayout.Space(6f);
                DrawSlider("BGI_dist", T("bg_img_depth"), ref PhotoStudioBackdrop.ImageDepthDistance, 0.5f, 25.0f, 5.0f, "m");

                float zoomPct = PhotoStudioBackdrop.ImageZoom * 100f;
                DrawSlider("BGI_zoom", T("bg_img_zoom"), ref zoomPct, 50f, 250f, 100f, "%");
                PhotoStudioBackdrop.ImageZoom = zoomPct / 100f;

                float panXPct = PhotoStudioBackdrop.ImagePanX * 100f;
                DrawSlider("BGI_px", T("bg_img_pan_x"), ref panXPct, -60f, 60f, 0f, "%");
                PhotoStudioBackdrop.ImagePanX = panXPct / 100f;

                float panYPct = PhotoStudioBackdrop.ImagePanY * 100f;
                DrawSlider("BGI_py", T("bg_img_pan_y"), ref panYPct, -60f, 60f, 0f, "%");
                PhotoStudioBackdrop.ImagePanY = panYPct / 100f;

                float brPct = PhotoStudioBackdrop.ImageBrightness * 100f;
                DrawSlider("BGI_br", T("bg_img_bright"), ref brPct, 20f, 180f, 100f, "%");
                PhotoStudioBackdrop.ImageBrightness = brPct / 100f;

                EndCard();
            }

            _sBtn.fontSize = prevBtnFs;
            _sBtnSoft.fontSize = prevSoftFs;
            _sBtnAccent.fontSize = prevAccFs;
        }

        private void EnsureBackdropWheelTextures()
        {
            const float rOuter = 0.98f;
            const float rInner = 0.78f;
            if (_tColorWheelRing == null)
            {
                const int sz = 256;
                Texture2D tex = new Texture2D(sz, sz, TextureFormat.ARGB32, false);
                tex.hideFlags = HideFlags.HideAndDontSave;
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Bilinear;
                Color[] px = new Color[sz * sz];
                float aa = 2.2f / sz;
                float borderW = 2.4f / sz;
                for (int y = 0; y < sz; y++)
                {
                    // Texture2D y=0 为底边，转成 GUI 顶边向上为负 (ny=-1 在顶，+1 在底)
                    float ny = 1f - ((y + 0.5f) / sz) * 2f;
                    for (int x = 0; x < sz; x++)
                    {
                        float nx = ((x + 0.5f) / sz) * 2f - 1f;
                        float r = Mathf.Sqrt(nx * nx + ny * ny);
                        float dOut = r - rOuter;
                        float dIn = rInner - r;
                        float d = Mathf.Max(dOut, dIn);
                        float alpha = Mathf.Clamp01(0.5f - d / aa);
                        if (alpha <= 0.001f)
                        {
                            px[y * sz + x] = new Color(0f, 0f, 0f, 0f);
                            continue;
                        }
                        float ang = Mathf.Atan2(nx, -ny);
                        if (ang < 0f) ang += Mathf.PI * 2f;
                        float hue = ang / (Mathf.PI * 2f);
                        Color col = Color.HSVToRGB(hue, 1f, 1f);
                        // 内外缘极细暗边抗锯齿，让色环在深色卡片上更立体利落
                        float edgeDark = Mathf.Clamp01((d + borderW) / aa);
                        col = Color.Lerp(col, new Color(0.06f, 0.09f, 0.14f, 1f), edgeDark * 0.55f);
                        col.a = alpha;
                        px[y * sz + x] = col;
                    }
                }
                tex.SetPixels(px);
                tex.Apply();
                _tColorWheelRing = tex;
            }

            float curHue = Mathf.Repeat(PhotoStudioBackdrop.Hue, 1f);
            if (_tColorWheelSv == null || Mathf.Abs(_colorWheelBuiltHue - curHue) > 0.001f)
            {
                const int m = 128;
                if (_tColorWheelSv == null)
                {
                    _tColorWheelSv = new Texture2D(m, m, TextureFormat.RGB24, false);
                    _tColorWheelSv.hideFlags = HideFlags.HideAndDontSave;
                    _tColorWheelSv.wrapMode = TextureWrapMode.Clamp;
                    _tColorWheelSv.filterMode = FilterMode.Bilinear;
                }
                Color[] px = new Color[m * m];
                Color pureHue = Color.HSVToRGB(curHue, 1f, 1f);
                float inv = 1f / (m - 1);
                for (int y = 0; y < m; y++)
                {
                    // Texture2D y=0 为底边(V=0黑)，y=m-1 为顶边(V=1亮)
                    float v = y * inv;
                    for (int x = 0; x < m; x++)
                    {
                        float s = x * inv;
                        px[y * m + x] = new Color(
                            (1f - s + s * pureHue.r) * v,
                            (1f - s + s * pureHue.g) * v,
                            (1f - s + s * pureHue.b) * v,
                            1f);
                    }
                }
                _tColorWheelSv.SetPixels(px);
                _tColorWheelSv.Apply();
                _colorWheelBuiltHue = curHue;
            }
        }

        private void DrawBackdropColorWheel()
        {
            EnsureBackdropWheelTextures();

            const float wheelSz = 188f;
            const float rOuter = 0.98f;
            const float rInner = 0.78f;

            Rect rowR = GUILayoutUtility.GetRect(wheelSz, wheelSz, GUILayout.ExpandWidth(true), GUILayout.Height(wheelSz));
            Rect wheelR = new Rect(Mathf.Round(rowR.center.x - wheelSz * 0.5f), rowR.y, wheelSz, wheelSz);
            Vector2 center = wheelR.center;
            float radius = wheelSz * 0.5f;
            float rInPx = rInner * radius;
            float rOutPx = rOuter * radius;
            float rMidPx = (rInPx + rOutPx) * 0.5f;

            float svHalf = Mathf.Floor((rInPx - 4.5f) * 0.70710678f);
            Rect svR = new Rect(center.x - svHalf, center.y - svHalf, svHalf * 2f, svHalf * 2f);

            Event e = Event.current;
            if (e != null)
            {
                if (e.type == EventType.MouseDown && e.button == 0 && wheelR.Contains(e.mousePosition))
                {
                    Vector2 m = e.mousePosition;
                    if (svR.Contains(m))
                    {
                        _bgWheelDragMode = 2;
                        GUI.FocusControl(null);
                        float ns = Mathf.Clamp01((m.x - svR.x) / Mathf.Max(1f, svR.width));
                        float nv = Mathf.Clamp01(1f - (m.y - svR.y) / Mathf.Max(1f, svR.height));
                        PhotoStudioBackdrop.SetColorFromHsv(PhotoStudioBackdrop.Hue, ns, nv);
                        e.Use();
                    }
                    else
                    {
                        Vector2 dv = m - center;
                        float dist = dv.magnitude;
                        if (dist >= rInPx - 4f && dist <= rOutPx + 5f)
                        {
                            _bgWheelDragMode = 1;
                            GUI.FocusControl(null);
                            float ang = Mathf.Atan2(dv.x, -dv.y);
                            if (ang < 0f) ang += Mathf.PI * 2f;
                            float nh = ang / (Mathf.PI * 2f);
                            PhotoStudioBackdrop.SetColorFromHsv(nh, PhotoStudioBackdrop.Sat, PhotoStudioBackdrop.Val);
                            e.Use();
                        }
                    }
                }
                else if (e.type == EventType.MouseDrag && e.button == 0 && _bgWheelDragMode != 0)
                {
                    Vector2 m = e.mousePosition;
                    if (_bgWheelDragMode == 1)
                    {
                        Vector2 dv = m - center;
                        float ang = Mathf.Atan2(dv.x, -dv.y);
                        if (ang < 0f) ang += Mathf.PI * 2f;
                        float nh = ang / (Mathf.PI * 2f);
                        PhotoStudioBackdrop.SetColorFromHsv(nh, PhotoStudioBackdrop.Sat, PhotoStudioBackdrop.Val);
                        e.Use();
                    }
                    else if (_bgWheelDragMode == 2)
                    {
                        float ns = Mathf.Clamp01((m.x - svR.x) / Mathf.Max(1f, svR.width));
                        float nv = Mathf.Clamp01(1f - (m.y - svR.y) / Mathf.Max(1f, svR.height));
                        PhotoStudioBackdrop.SetColorFromHsv(PhotoStudioBackdrop.Hue, ns, nv);
                        e.Use();
                    }
                }
            }

            if (e != null && e.type == EventType.Repaint)
            {
                Color prev = GUI.color;
                // 1) 外圈色相环
                if (_tColorWheelRing != null)
                {
                    GUI.color = Color.white;
                    GUI.DrawTexture(wheelR, _tColorWheelRing, ScaleMode.StretchToFill, true);
                }

                // 2) 内接明度/饱和度方块（含 1px 暗边框）
                GUI.color = new Color(0.05f, 0.08f, 0.12f, 0.90f);
                GUI.DrawTexture(new Rect(svR.x - 1f, svR.y - 1f, svR.width + 2f, svR.height + 2f), _tWhite);
                if (_tColorWheelSv != null)
                {
                    GUI.color = Color.white;
                    GUI.DrawTexture(svR, _tColorWheelSv, ScaleMode.StretchToFill, false);
                }

                // 3) 色相环指示圆点（双层反差环，任何色相下都清晰）
                float hueAng = Mathf.Repeat(PhotoStudioBackdrop.Hue, 1f) * Mathf.PI * 2f;
                float hx = center.x + Mathf.Sin(hueAng) * rMidPx;
                float hy = center.y - Mathf.Cos(hueAng) * rMidPx;
                Texture2D dot = _tGizmoDot ?? _tWhite;
                GUI.color = new Color(0.05f, 0.08f, 0.12f, 0.92f);
                GUI.DrawTexture(new Rect(hx - 7.5f, hy - 7.5f, 15f, 15f), dot);
                GUI.color = Color.white;
                GUI.DrawTexture(new Rect(hx - 6f, hy - 6f, 12f, 12f), dot);
                GUI.color = Color.HSVToRGB(Mathf.Repeat(PhotoStudioBackdrop.Hue, 1f), 1f, 1f);
                GUI.DrawTexture(new Rect(hx - 3.8f, hy - 3.8f, 7.6f, 7.6f), dot);

                // 4) SV 方块指示圆点（深外圈 + 白中圈 + 实色芯，纯白/纯黑底全可见）
                float sx = svR.x + Mathf.Clamp01(PhotoStudioBackdrop.Sat) * svR.width;
                float sy = svR.y + (1f - Mathf.Clamp01(PhotoStudioBackdrop.Val)) * svR.height;
                GUI.color = new Color(0.05f, 0.08f, 0.12f, 0.92f);
                GUI.DrawTexture(new Rect(sx - 7f, sy - 7f, 14f, 14f), dot);
                GUI.color = Color.white;
                GUI.DrawTexture(new Rect(sx - 5.5f, sy - 5.5f, 11f, 11f), dot);
                GUI.color = PhotoStudioBackdrop.BackdropColor;
                GUI.DrawTexture(new Rect(sx - 3.5f, sy - 3.5f, 7f, 7f), dot);

                GUI.color = prev;
            }
        }

        private void DrawBackdropRgbHexBar()
        {
            Color32 c32 = (Color32)PhotoStudioBackdrop.BackdropColor;
            string focused = GUI.GetNameOfFocusedControl();

            if (focused != "PPS_BgR") _bgRInput = c32.r.ToString(CultureInfo.InvariantCulture);
            if (focused != "PPS_BgG") _bgGInput = c32.g.ToString(CultureInfo.InvariantCulture);
            if (focused != "PPS_BgB") _bgBInput = c32.b.ToString(CultureInfo.InvariantCulture);
            if (focused != "PPS_BgHex")
            {
                _bgHexInput = c32.r.ToString("X2", CultureInfo.InvariantCulture)
                    + c32.g.ToString("X2", CultureInfo.InvariantCulture)
                    + c32.b.ToString("X2", CultureInfo.InvariantCulture);
            }

            GUILayout.BeginHorizontal();
            // 左侧当前实色预览块
            Rect curChip = GUILayoutUtility.GetRect(22f, 22f, GUILayout.Width(22f), GUILayout.Height(22f));
            if (Event.current != null && Event.current.type == EventType.Repaint)
            {
                Color prev = GUI.color;
                GUI.color = new Color(1f, 1f, 1f, 0.35f);
                GUI.DrawTexture(new Rect(curChip.x - 1f, curChip.y - 1f, curChip.width + 2f, curChip.height + 2f), PhotoStudioIcons.SwatchFill ?? _tWhite);
                GUI.color = PhotoStudioBackdrop.BackdropColor;
                GUI.DrawTexture(curChip, PhotoStudioIcons.SwatchFill ?? _tWhite);
                GUI.color = prev;
            }
            GUILayout.Space(5f);

            GUILayout.Label("R", _sSub, GUILayout.Width(11f), GUILayout.Height(22f));
            GUI.SetNextControlName("PPS_BgR");
            string nextR = FilterDigits(GUILayout.TextField(_bgRInput ?? "", 3, _sNumField, GUILayout.Width(38f), GUILayout.Height(22f)));
            if (nextR != _bgRInput)
            {
                _bgRInput = nextR;
                int rv;
                if (int.TryParse(nextR, NumberStyles.Integer, CultureInfo.InvariantCulture, out rv))
                    PhotoStudioBackdrop.SetColorFromRgb(rv, c32.g, c32.b);
            }
            GUILayout.Space(4f);

            GUILayout.Label("G", _sSub, GUILayout.Width(11f), GUILayout.Height(22f));
            GUI.SetNextControlName("PPS_BgG");
            string nextG = FilterDigits(GUILayout.TextField(_bgGInput ?? "", 3, _sNumField, GUILayout.Width(38f), GUILayout.Height(22f)));
            if (nextG != _bgGInput)
            {
                _bgGInput = nextG;
                int gv;
                if (int.TryParse(nextG, NumberStyles.Integer, CultureInfo.InvariantCulture, out gv))
                    PhotoStudioBackdrop.SetColorFromRgb(c32.r, gv, c32.b);
            }
            GUILayout.Space(4f);

            GUILayout.Label("B", _sSub, GUILayout.Width(11f), GUILayout.Height(22f));
            GUI.SetNextControlName("PPS_BgB");
            string nextB = FilterDigits(GUILayout.TextField(_bgBInput ?? "", 3, _sNumField, GUILayout.Width(38f), GUILayout.Height(22f)));
            if (nextB != _bgBInput)
            {
                _bgBInput = nextB;
                int bv;
                if (int.TryParse(nextB, NumberStyles.Integer, CultureInfo.InvariantCulture, out bv))
                    PhotoStudioBackdrop.SetColorFromRgb(c32.r, c32.g, bv);
            }
            GUILayout.Space(6f);

            GUILayout.Label("#", _sSub, GUILayout.Width(10f), GUILayout.Height(22f));
            GUI.SetNextControlName("PPS_BgHex");
            string nextHex = FilterHexChars(GUILayout.TextField(_bgHexInput ?? "", 7, _sNumField, GUILayout.ExpandWidth(true), GUILayout.MinWidth(60f), GUILayout.Height(22f)));
            if (nextHex != _bgHexInput)
            {
                _bgHexInput = nextHex;
                PhotoStudioBackdrop.TrySetColorFromHex(nextHex);
            }
            GUILayout.EndHorizontal();
        }

        private static string FilterDigits(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            System.Text.StringBuilder sb = null;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch >= '0' && ch <= '9')
                {
                    if (sb != null) sb.Append(ch);
                }
                else if (sb == null)
                {
                    sb = new System.Text.StringBuilder(s.Length);
                    if (i > 0) sb.Append(s, 0, i);
                }
            }
            return sb != null ? sb.ToString() : s;
        }

        private static string FilterHexChars(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            System.Text.StringBuilder sb = null;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                bool ok = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F') || ch == '#';
                if (ok)
                {
                    if (sb != null) sb.Append(ch);
                }
                else if (sb == null)
                {
                    sb = new System.Text.StringBuilder(s.Length);
                    if (i > 0) sb.Append(s, 0, i);
                }
            }
            return sb != null ? sb.ToString() : s;
        }

        private void DrawPropsSubView()
        {
            PhotoStudioProps.EnsureCatalogLoaded();
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            int prevBtnFs = _sBtn.fontSize;
            int prevSoftFs = _sBtnSoft.fontSize;
            int prevAccFs = _sBtnAccent.fontSize;
            _sBtn.fontSize = 11;
            _sBtnSoft.fontSize = 11;
            _sBtnAccent.fontSize = 11;

            // 卡片 1：自动补全官方手持道具（手机/杯子/书本等）+ 一键同步
            BeginCard();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(PhotoStudioProps.AutoSyncAnimProps ? T("prop_auto_on") : T("prop_auto_off"),
                PhotoStudioProps.AutoSyncAnimProps ? _sBtnAccent : _sBtn, GUILayout.Height(26f)))
                PhotoStudioProps.AutoSyncAnimProps = !PhotoStudioProps.AutoSyncAnimProps;
            GUILayout.Space(4f);
            if (GUILayout.Button(T("prop_sync_now"), _sBtnSoft, GUILayout.Width(96f), GUILayout.Height(26f)))
                PhotoStudioProps.SyncPropsForCurrentAnimation(CurrentFocusGuid, CurrentFocusVisual, _boundPhotoUi);
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(PhotoStudioProps.LastNotice) && Time.unscaledTime < PhotoStudioProps.LastNoticeUntil)
            {
                GUILayout.Space(4f);
                GUILayout.Label(PhotoStudioProps.LastNotice, _sStatus);
            }
            EndCard();

            // 卡片 2：已添加道具列表 + 挂点与 XYZ/旋转/缩放微调
            if (PhotoStudioProps.Spawned.Count > 0)
            {
                GUILayout.Space(8f);
                BeginCard();
                GUILayout.BeginHorizontal();
                GUILayout.Label(T("prop_active_sec") + " (" + PhotoStudioProps.Spawned.Count + ")", _sSub, GUILayout.Height(22f));
                GUILayout.FlexibleSpace();
                if (GUILayout.Button(T("prop_clear_all"), _sBtn, GUILayout.Width(52f), GUILayout.Height(22f)))
                    PhotoStudioProps.DestroyAllProps();
                GUILayout.EndHorizontal();

                GUILayout.Space(4f);
                int pendingDelId = -1;
                for (int i = 0; i < PhotoStudioProps.Spawned.Count; i++)
                {
                    SpawnedPropEntry sp = PhotoStudioProps.Spawned[i];
                    bool sel = (sp.Id == PhotoStudioProps.SelectedPropId);
                    if (i > 0) GUILayout.Space(3f);
                    GUILayout.BeginHorizontal();
                    string tag = "[" + T("prop_slot_" + sp.AttachSlot) + "] " + sp.DisplayName;
                    if (GUILayout.Button(tag, sel ? _sBtnAccent : _sBtnSoft, GUILayout.Height(24f)))
                        PhotoStudioProps.SelectedPropId = sp.Id;
                    GUILayout.Space(4f);
                    if (GUILayout.Button(T("prop_del"), _sBtn, GUILayout.Width(36f), GUILayout.Height(24f)))
                        pendingDelId = sp.Id;
                    GUILayout.EndHorizontal();
                }
                if (pendingDelId > 0) PhotoStudioProps.RemovePropById(pendingDelId);

                SpawnedPropEntry cur = PhotoStudioProps.GetSelectedProp();
                if (cur != null)
                {
                    GUILayout.Space(6f);
                    GUILayout.BeginHorizontal();
                    for (int sl = 0; sl <= 3; sl++)
                    {
                        if (sl > 0) GUILayout.Space(3f);
                        if (GUILayout.Button(T("prop_slot_" + sl), cur.AttachSlot == sl ? _sBtnAccent : _sBtn, GUILayout.Height(23f)))
                            PhotoStudioProps.ChangePropSlot(cur, sl);
                    }
                    GUILayout.Space(4f);
                    if (GUILayout.Button(T("fx_reset_all"), _sBtn, GUILayout.Width(42f), GUILayout.Height(23f)))
                        PhotoStudioProps.ResetPropOffsets(cur);
                    GUILayout.EndHorizontal();

                    GUILayout.Space(5f);
                    // 3D 屏幕坐标轴控制栏（显示开关 + 移动轴/旋转轴切换 + 精调 0.25x）
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(PhotoStudioProps.ShowPropGizmo ? T("prop_gizmo_on") : T("prop_gizmo_off"),
                        PhotoStudioProps.ShowPropGizmo ? _sBtnAccent : _sBtn, GUILayout.Height(23f)))
                    {
                        PhotoStudioProps.ShowPropGizmo = !PhotoStudioProps.ShowPropGizmo;
                        if (!PhotoStudioProps.ShowPropGizmo) PhotoStudioProps.CancelGizmoDrag();
                    }
                    if (PhotoStudioProps.ShowPropGizmo)
                    {
                        GUILayout.Space(3f);
                        if (GUILayout.Button(T("prop_gizmo_move"), PhotoStudioProps.GizmoMode == 0 ? _sBtnSoft : _sBtn, GUILayout.Height(23f)))
                        {
                            PhotoStudioProps.GizmoMode = 0;
                            PhotoStudioProps.CancelGizmoDrag();
                        }
                        GUILayout.Space(3f);
                        if (GUILayout.Button(T("prop_gizmo_rot"), PhotoStudioProps.GizmoMode == 1 ? _sBtnSoft : _sBtn, GUILayout.Height(23f)))
                        {
                            PhotoStudioProps.GizmoMode = 1;
                            PhotoStudioProps.CancelGizmoDrag();
                        }
                        GUILayout.Space(3f);
                        if (GUILayout.Button(T("prop_gizmo_fine"), PhotoStudioProps.GizmoFineMode ? _sBtnAccent : _sBtn, GUILayout.Width(42f), GUILayout.Height(23f)))
                            PhotoStudioProps.GizmoFineMode = !PhotoStudioProps.GizmoFineMode;
                    }
                    GUILayout.EndHorizontal();

                    GUILayout.Space(5f);
                    float posRange = cur.AttachSlot == 3 ? 4.0f : 1.20f;
                    float px = cur.UserPosOffset.x, py = cur.UserPosOffset.y, pz = cur.UserPosOffset.z;
                    DrawSlider("PR_px", T("prop_px"), ref px, -posRange, posRange, 0f, "m");
                    DrawSlider("PR_py", T("prop_py"), ref py, -posRange, posRange, 0f, "m");
                    DrawSlider("PR_pz", T("prop_pz"), ref pz, -posRange, posRange, 0f, "m");
                    cur.UserPosOffset = new Vector3(px, py, pz);

                    float rx = cur.UserRotOffset.x, ry = cur.UserRotOffset.y, rz = cur.UserRotOffset.z;
                    DrawSlider("PR_rx", T("prop_rx"), ref rx, -180f, 180f, 0f, "°");
                    DrawSlider("PR_ry", T("prop_ry"), ref ry, -180f, 180f, 0f, "°");
                    DrawSlider("PR_rz", T("prop_rz"), ref rz, -180f, 180f, 0f, "°");
                    cur.UserRotOffset = new Vector3(rx, ry, rz);

                    float scPct = cur.Scale * 100f;
                    DrawSlider("PR_sc", T("prop_scale"), ref scPct, 20f, 250f, 100f, "%");
                    cur.Scale = scPct / 100f;
                }
                EndCard();
            }

            GUILayout.Space(8f);

            // 卡片 3：游戏内全量 3D 道具库（手持道具 + 原版建造多级分类树 + 官方缩略图卡片网格 + 标签搜索）
            BeginCard();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("prop_cat_hand") + " (" + PhotoStudioProps.HandheldEntries.Count + ")",
                _propCat == 0 ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
            {
                _propCat = 0;
                _propListScroll = Vector2.zero;
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("prop_cat_all") + " (" + PhotoStudioProps.AllItemEntries.Count + ")",
                _propCat == 1 ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
            {
                _propCat = 1;
                _propListScroll = Vector2.zero;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("prop_slot_lbl"), _sLabel, GUILayout.Width(58f), GUILayout.Height(22f));
            for (int sl = 0; sl <= 3; sl++)
            {
                if (sl > 0) GUILayout.Space(3f);
                if (GUILayout.Button(T("prop_slot_" + sl), _propSpawnSlot == sl ? _sBtnSoft : _sBtn, GUILayout.Height(22f)))
                    _propSpawnSlot = sl;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("prop_search_lbl"), _sLabel, GUILayout.Width(38f), GUILayout.Height(24f));
            GUI.SetNextControlName("PPS_PropSearch");
            string nextSearch = GUILayout.TextField(_propSearch ?? "", 40, _sField, GUILayout.Height(24f));
            if (nextSearch != _propSearch)
            {
                _propSearch = nextSearch;
                _propListScroll = Vector2.zero;
            }
            if (!string.IsNullOrEmpty(_propSearch))
            {
                GUILayout.Space(4f);
                if (GUILayout.Button("×", _sBtn, GUILayout.Width(24f), GUILayout.Height(24f)))
                {
                    _propSearch = "";
                    _propListScroll = Vector2.zero;
                    GUI.FocusControl(null);
                }
            }
            GUILayout.EndHorizontal();

            string q = (_propSearch ?? "").Trim().ToLowerInvariant();
            PropCategoryNode curCatNode = _propCatPath.Count > 0 ? _propCatPath[_propCatPath.Count - 1] : null;

            // 原版建造多级分类导航（无搜索词时展示原版一级/二级分类标签与面包屑）
            if (_propCat == 1 && q.Length == 0 && PhotoStudioProps.RootCategories.Count > 0)
            {
                GUILayout.Space(5f);
                if (_propCatPath.Count > 0)
                {
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(T("prop_cat_root"), _sBtn, GUILayout.Width(44f), GUILayout.Height(22f)))
                    {
                        _propCatPath.Clear();
                        _propListScroll = Vector2.zero;
                        curCatNode = null;
                    }
                    if (_propCatPath.Count > 1)
                    {
                        GUILayout.Space(3f);
                        if (GUILayout.Button("‹ " + T("prop_cat_back"), _sBtn, GUILayout.Width(52f), GUILayout.Height(22f)))
                        {
                            _propCatPath.RemoveAt(_propCatPath.Count - 1);
                            _propListScroll = Vector2.zero;
                            curCatNode = _propCatPath.Count > 0 ? _propCatPath[_propCatPath.Count - 1] : null;
                        }
                    }
                    GUILayout.Space(4f);
                    string crumb = "";
                    for (int ci = 0; ci < _propCatPath.Count; ci++)
                        crumb += (ci > 0 ? " › " : "") + _propCatPath[ci].DisplayName;
                    GUILayout.Label(crumb, _sSingleLine, GUILayout.Height(22f));
                    GUILayout.EndHorizontal();
                }

                List<PropCategoryNode> catButtons = (curCatNode == null) ? PhotoStudioProps.RootCategories : curCatNode.Children;
                if (catButtons != null && catButtons.Count > 0)
                {
                    GUILayout.Space(4f);
                    const int catCols = 3;
                    int catRows = (catButtons.Count + catCols - 1) / catCols;
                    for (int cr = 0; cr < catRows; cr++)
                    {
                        if (cr > 0) GUILayout.Space(3f);
                        GUILayout.BeginHorizontal();
                        for (int cc = 0; cc < catCols; cc++)
                        {
                            if (cc > 0) GUILayout.Space(3f);
                            int cIdx = cr * catCols + cc;
                            if (cIdx < catButtons.Count)
                            {
                                PropCategoryNode cn = catButtons[cIdx];
                                string cLbl = cn.DisplayName + " (" + cn.ItemCount + ")";
                                if (GUILayout.Button(cLbl, _sBtnSoft, GUILayout.Height(23f)))
                                {
                                    _propCatPath.Add(cn);
                                    _propListScroll = Vector2.zero;
                                    curCatNode = cn;
                                }
                            }
                            else
                            {
                                GUILayout.Label("", GUIStyle.none, GUILayout.Height(23f));
                            }
                        }
                        GUILayout.EndHorizontal();
                    }
                }
            }

            GUILayout.Space(5f);
            List<PropCatalogEntry> src;
            if (_propCat == 0)
                src = PhotoStudioProps.HandheldEntries;
            else if (q.Length > 0 || curCatNode == null)
                src = PhotoStudioProps.AllItemEntries;
            else
                src = PhotoStudioProps.GetItemsForCategory(curCatNode);

            List<PropCatalogEntry> filtered = new List<PropCatalogEntry>(96);
            for (int i = 0; i < src.Count; i++)
            {
                PropCatalogEntry ent = src[i];
                if (q.Length == 0 || ent.SearchText.IndexOf(q, StringComparison.Ordinal) >= 0)
                    filtered.Add(ent);
            }

            if (filtered.Count == 0)
            {
                GUILayout.Label(T("prop_empty_list"), _sStatus);
            }
            else
            {
                // 3 列官方缩略图卡片网格（带可见行虚拟化裁剪，千件家具流畅 60 FPS！）
                const int cols = 3;
                const float tileH = 78f;
                const float rowGap = 4f;
                const float rowPitch = tileH + rowGap;
                int totalRows = (filtered.Count + cols - 1) / cols;
                float viewH = Mathf.Clamp(totalRows * rowPitch + 8f, 110f, 252f);

                _propListScroll = GUILayout.BeginScrollView(_propListScroll, GUILayout.Height(viewH));
                int firstVisRow = Mathf.Max(0, Mathf.FloorToInt(_propListScroll.y / rowPitch) - 1);
                int lastVisRow = Mathf.Min(totalRows - 1, Mathf.CeilToInt((_propListScroll.y + viewH) / rowPitch) + 1);

                if (firstVisRow > 0)
                    GUILayout.Space(firstVisRow * rowPitch);

                Event ev = Event.current;
                if (ev != null && ev.type == EventType.Repaint)
                    _propHoverFullName = "";
                for (int r = firstVisRow; r <= lastVisRow; r++)
                {
                    if (r > firstVisRow) GUILayout.Space(rowGap);
                    GUILayout.BeginHorizontal();
                    for (int c = 0; c < cols; c++)
                    {
                        if (c > 0) GUILayout.Space(4f);
                        int idx = r * cols + c;
                        if (idx < filtered.Count)
                        {
                            PropCatalogEntry pe = filtered[idx];
                            Rect tileRect = GUILayoutUtility.GetRect(60f, tileH, GUILayout.ExpandWidth(true));
                            bool hovered = ev != null && tileRect.Contains(ev.mousePosition);
                            if (hovered && ev.type == EventType.Repaint)
                                _propHoverFullName = pe.DisplayName;

                            if (ev != null && ev.type == EventType.MouseDown && ev.button == 0 && hovered)
                            {
                                GUI.FocusControl(null);
                                PhotoStudioProps.SpawnPropForUser(pe, CurrentFocusGuid, CurrentFocusVisual, _propSpawnSlot);
                                ev.Use();
                            }

                            if (ev != null && ev.type == EventType.Repaint)
                            {
                                Color prevC = GUI.color;
                                GUI.color = hovered ? new Color(0.22f, 0.44f, 0.64f, 0.96f) : new Color(0.11f, 0.16f, 0.23f, 0.92f);
                                GUI.DrawTexture(tileRect, _tWhite);
                                GUI.color = hovered ? new Color(0.38f, 0.78f, 1.00f, 0.85f) : new Color(0.20f, 0.28f, 0.38f, 0.70f);
                                GUI.DrawTexture(new Rect(tileRect.x, tileRect.y, tileRect.width, 1f), _tWhite);
                                GUI.DrawTexture(new Rect(tileRect.x, tileRect.yMax - 1f, tileRect.width, 1f), _tWhite);
                                GUI.DrawTexture(new Rect(tileRect.x, tileRect.y, 1f, tileRect.height), _tWhite);
                                GUI.DrawTexture(new Rect(tileRect.xMax - 1f, tileRect.y, 1f, tileRect.height), _tWhite);

                                Texture2D thumb = PhotoStudioProps.GetItemThumbnail(pe.Guid);
                                if (thumb != null)
                                {
                                    GUI.color = Color.white;
                                    Rect imgRect = new Rect(tileRect.x + 6f, tileRect.y + 4f, tileRect.width - 12f, tileH - 24f);
                                    GUI.DrawTexture(imgRect, thumb, ScaleMode.ScaleToFit, true);
                                    Rect lblRect = new Rect(tileRect.x + 4f, tileRect.yMax - 19f, tileRect.width - 8f, 17f);
                                    string shortName = TruncateForWidth(pe.DisplayName, _sPropTileLabel, lblRect.width);
                                    GUI.Label(lblRect, shortName, _sPropTileLabel);
                                }
                                else
                                {
                                    GUI.color = Color.white;
                                    Rect lblRect = new Rect(tileRect.x + 5f, tileRect.y + 5f, tileRect.width - 10f, tileH - 10f);
                                    GUI.Label(lblRect, pe.DisplayName, _sPropTileFallback);
                                }
                                GUI.color = prevC;
                            }
                        }
                        else
                        {
                            GUILayoutUtility.GetRect(60f, tileH, GUILayout.ExpandWidth(true));
                        }
                    }
                    GUILayout.EndHorizontal();
                }

                int remainRows = totalRows - 1 - lastVisRow;
                if (remainRows > 0)
                    GUILayout.Space(remainRows * rowPitch);

                GUILayout.EndScrollView();
                GUILayout.Space(3f);
                GUILayout.Label(_propHoverFullName, _sSingleLine, GUILayout.Height(16f));
            }
            EndCard();

            _sBtn.fontSize = prevBtnFs;
            _sBtnSoft.fontSize = prevSoftFs;
            _sBtnAccent.fontSize = prevAccFs;

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private static string TruncateForWidth(string text, GUIStyle style, float maxWidth)
        {
            if (string.IsNullOrEmpty(text) || style == null || maxWidth <= 12f) return text ?? "";
            if (style.CalcSize(new GUIContent(text)).x <= maxWidth) return text;
            const string ell = "…";
            float ellW = style.CalcSize(new GUIContent(ell)).x;
            float budget = maxWidth - ellW;
            if (budget <= 4f) return ell;
            int lo = 1;
            int hi = text.Length - 1;
            int best = 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (style.CalcSize(new GUIContent(text.Substring(0, mid))).x <= budget)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return text.Substring(0, best).TrimEnd() + ell;
        }

        private void DrawCastVisibilitySubView()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            BeginCard();
            GUILayout.Label(T("cast_sec"), _sSub);
            GUILayout.Space(5f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("cast_only_cur"), _sBtnSoft, GUILayout.Height(26f)))
                PhotoStudioBackdrop.KeepOnlyCharacter(CurrentFocusGuid);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("cast_hide_far"), _sBtnSoft, GUILayout.Height(26f)))
                PhotoStudioBackdrop.HidePassersby(CurrentFocusGuid, 2.5f);
            GUILayout.Space(4f);
            string showAllLbl = PhotoStudioBackdrop.HiddenCount > 0
                ? (T("cast_show_all") + " (" + PhotoStudioBackdrop.HiddenCount.ToString(CultureInfo.InvariantCulture) + ")")
                : T("cast_show_all");
            if (GUILayout.Button(showAllLbl, PhotoStudioBackdrop.HiddenCount > 0 ? _sBtnAccent : _sBtn, GUILayout.Height(26f)))
                PhotoStudioBackdrop.ShowAllCharacters();
            GUILayout.EndHorizontal();
            EndCard();

            Camera cam = GetActiveCamera();
            List<CastMemberInfo> cast = PhotoStudioBackdrop.GetNearbyCastList(cam, CurrentFocusGuid, 12);
            if (cast.Count > 0)
            {
                GUILayout.Space(8f);
                BeginCard();
                for (int i = 0; i < cast.Count; i++)
                {
                    if (i > 0) GUILayout.Space(4f);
                    CastMemberInfo m = cast[i];
                    GUILayout.BeginHorizontal();
                    string distStr = m.Distance < 99f ? (" · " + m.Distance.ToString("0.0", CultureInfo.InvariantCulture) + "m") : "";
                    Color prevCol = GUI.color;
                    if (m.Hidden) GUI.color = new Color(0.65f, 0.72f, 0.80f, 0.70f);
                    GUILayout.Label(m.Name + distStr, _sSingleLine, GUILayout.Height(24f));
                    GUI.color = prevCol;

                    Texture2D eyeIcon = m.Hidden ? PhotoStudioIcons.IconEyeOff : PhotoStudioIcons.IconEyeOn;
                    Color eyeTint = m.Hidden ? new Color(0.65f, 0.72f, 0.82f, 0.85f) : new Color(0.42f, 0.88f, 1.00f, 1.00f);
                    if (DrawIconButton(eyeIcon, eyeTint, m.Hidden ? _sBtn : _sBtnSoft, 34f, 24f, 16f))
                        PhotoStudioBackdrop.ToggleCharHidden(m.Guid);
                    GUILayout.EndHorizontal();
                }
                EndCard();
            }

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawPostFxTab()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            BeginCard();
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
            EndCard();

            GUILayout.Space(8f);
            BeginCard();
            GUILayout.Label(T("ao_sec"), _sSub);
            DrawSlider("FX_hbao", T("ao_int"), ref PhotoStudioPostFX.HbaoIntensity, 0f, 2.5f, 0.80f, "");
            DrawSlider("FX_hrad", T("ao_rad"), ref PhotoStudioPostFX.HbaoRadius, 0.15f, 1.50f, 0.50f, "m");
            DrawSlider("FX_bleed", T("ao_bleed"), ref PhotoStudioPostFX.ColorBleedSat, 0f, 3.0f, 0.00f, "");
            DrawSlider("FX_sss", T("ao_skin"), ref PhotoStudioPostFX.SkinWarmGamma, 0f, 0.25f, 0.04f, "");
            EndCard();

            GUILayout.Space(8f);
            BeginCard();
            GUILayout.Label(T("tone_sec"), _sSub);
            DrawSlider("FX_shd", T("shd_depth"), ref PhotoStudioPostFX.ShadowDepth, -0.75f, 0.40f, -0.22f, "");
            DrawSlider("FX_lift", T("shd_lift"), ref PhotoStudioPostFX.BlackCrush, -0.08f, 0.08f, 0.014f, "");
            DrawSlider("FX_con", T("contrast"), ref PhotoStudioPostFX.Contrast, -30f, 55f, 10f, "");
            DrawSlider("FX_exp", T("exposure"), ref PhotoStudioPostFX.PostExposure, -1.5f, 1.5f, 0.00f, "");
            DrawSlider("FX_sat", T("saturation"), ref PhotoStudioPostFX.Saturation, -60f, 60f, 2f, "");
            DrawSlider("FX_temp", T("temp"), ref PhotoStudioPostFX.Temperature, -60f, 60f, 0f, "");
            EndCard();

            GUILayout.Space(8f);
            BeginCard();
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
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawPlacementTab()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            if (CurrentFocusVisual == null || CurrentFocusGuid == 0UL)
            {
                GUILayout.Space(8f);
                GUILayout.Label(T("no_char"), _sSub);
                GUILayout.EndVertical();
                GUILayout.Space(10f);
                GUILayout.EndHorizontal();
                return;
            }

            Camera cam = GetActiveCamera();
            ulong charGuid = CurrentFocusGuid;
            CharacterVisual charVis = CurrentFocusVisual;
            CharPlacementState st = PhotoStudioPlacement.GetOrCreateState(charGuid, charVis);

            // 1) 坐标系模式与 3D 坐标轴控制
            BeginCard();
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
            EndCard();

            GUILayout.Space(8f);

            // 2.5) 双人联动绑定卡片（绑定后拖坐标轴/滑块/水平转身时两人同步刚体移动，随时可解绑单调！）
            BeginCard();
            GUILayout.Label(T("pair_sec"), _sSub);
            GUILayout.Space(4f);
            if (PhotoStudioPlacement.IsBound(charGuid))
            {
                ulong partnerGuid = PhotoStudioPlacement.GetBoundPartner(charGuid);
                string pairLabel = "● " + T("pair_bound_pre") + GetCharName(charGuid) + " ↔ " + GetCharName(partnerGuid);
                GUILayout.BeginHorizontal();
                GUILayout.Label(pairLabel, _sSingleLine, GUILayout.Height(25f));
                if (GUILayout.Button(T("pair_unbind"), _sBtnAccent, GUILayout.Width(76f), GUILayout.Height(25f)))
                    PhotoStudioPlacement.UnbindPair();
                GUILayout.EndHorizontal();
                GUILayout.Space(2f);
                GUILayout.Label(T("pair_bound_hint"), _sFooter);
            }
            else
            {
                ulong candGuid = PhotoStudioDuoPose.ResolvePartnerGuid(charGuid, charVis);
                if (candGuid != 0UL && candGuid != charGuid)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(T("pair_unbound_lbl") + GetCharName(candGuid), _sSingleLine, GUILayout.Height(25f));
                    if (GUILayout.Button(T("duo_cycle"), _sBtn, GUILayout.Width(58f), GUILayout.Height(25f)))
                        PhotoStudioDuoPose.CyclePartner(charGuid, charVis);
                    GUILayout.Space(4f);
                    if (GUILayout.Button(T("pair_bind"), _sBtnSoft, GUILayout.Width(76f), GUILayout.Height(25f)))
                        PhotoStudioPlacement.BindPair(charGuid, candGuid);
                    GUILayout.EndHorizontal();
                }
                else
                {
                    GUILayout.Label(T("pair_no_partner"), _sFooter);
                }
            }
            EndCard();

            GUILayout.Space(8f);

            // 3) 多轴平移（红 X 左右 / 蓝 Z 前后 / 绿 Y 高度）
            BeginCard();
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
            EndCard();

            GUILayout.Space(8f);

            // 4) 三轴旋转（水平 / 俯仰 / 倾斜）
            BeginCard();
            GUILayout.Label(T("rot_sec"), _sSub);
            float rotStep = fine ? 1f : 5f;

            float yaw = st.YawOffsetDeg;
            float prevYaw = yaw;
            DrawNudgeSlider("PL_yaw", T("rot_yaw"), ref yaw, -180f, 180f, 0f, "°", 0, rotStep);
            if (Mathf.Abs(yaw - prevYaw) > 0.01f)
                PhotoStudioPlacement.SetYaw(charGuid, charVis, yaw);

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
            EndCard();

            GUILayout.Space(8f);

            // 5) 快捷摆位
            BeginCard();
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
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawOutfitsSubView()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            if (CurrentFocusVisual == null || CurrentFocusGuid == 0UL)
            {
                GUILayout.Space(8f);
                GUILayout.Label(T("no_char"), _sSub);
                GUILayout.EndVertical();
                GUILayout.Space(10f);
                GUILayout.EndHorizontal();
                return;
            }

            BeginCard();
            DrawOutfitSection(CurrentFocusGuid);
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawOutfitSection(ulong charGuid)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("outfit_sec"), _sSub, GUILayout.Height(22f));
            GUILayout.FlexibleSpace();
            if (PhotoStudioOutfits.HasChangedOutfit(charGuid))
            {
                if (GUILayout.Button(T("outfit_restore"), _sBtn, GUILayout.Width(64f), GUILayout.Height(22f)))
                {
                    PhotoStudioOutfits.RestoreCharacterOutfit(charGuid);
                    _outfitCacheUntil = 0f;
                }
                GUILayout.Space(4f);
            }
            if (GUILayout.Button(PhotoStudioOutfits.KeepOutfitOnExit ? T("outfit_keep_on") : T("outfit_keep_off"),
                PhotoStudioOutfits.KeepOutfitOnExit ? _sBtnSoft : _sBtn, GUILayout.Width(114f), GUILayout.Height(22f)))
                PhotoStudioOutfits.KeepOutfitOnExit = !PhotoStudioOutfits.KeepOutfitOnExit;
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);

            int curLang = (int)PhotoStudioI18n.Current;
            ulong curOutfitGuid = 0UL;
            if (_outfitCache == null || _outfitCacheGuid != charGuid || _outfitCacheLang != curLang || Time.unscaledTime >= _outfitCacheUntil)
            {
                _outfitCache = PhotoStudioOutfits.GetOutfitsForCharacter(charGuid, out curOutfitGuid);
                _outfitCacheGuid = charGuid;
                _outfitCacheLang = curLang;
                _outfitCacheUntil = Time.unscaledTime + 0.6f;
            }
            else
            {
                curOutfitGuid = PhotoStudioOutfits.GetCurrentOutfitGuid(charGuid);
            }

            if (_outfitCache == null || _outfitCache.Count == 0)
            {
                GUILayout.Label(T("outfit_empty"), _sSub);
            }
            else
            {
                const int cols = 3;
                int count = _outfitCache.Count;
                for (int i = 0; i < count; i += cols)
                {
                    if (i > 0) GUILayout.Space(4f);
                    GUILayout.BeginHorizontal();
                    for (int c = 0; c < cols; c++)
                    {
                        int idx = i + c;
                        if (c > 0) GUILayout.Space(4f);
                        if (idx < count)
                        {
                            PhotoOutfitItem item = _outfitCache[idx];
                            bool active = (curOutfitGuid != 0UL && item.OutfitGuid == curOutfitGuid);
                            if (GUILayout.Button(item.Label, active ? _sBtnAccent : _sBtnSoft, GUILayout.Height(26f)))
                            {
                                PhotoStudioOutfits.ApplyOutfit(charGuid, item.OutfitGuid, item.Label);
                                _outfitCacheUntil = 0f;
                            }
                        }
                        else
                        {
                            GUILayout.Label("", GUIStyle.none, GUILayout.Height(26f));
                        }
                    }
                    GUILayout.EndHorizontal();
                }

                GUILayout.Space(5f);
                if (GUILayout.Button(T("outfit_batch") + " (" + count.ToString(CultureInfo.InvariantCulture) + " · " + _captureScale.ToString(CultureInfo.InvariantCulture) + "x)",
                    _sBtnSoft, GUILayout.Height(25f)))
                {
                    GUI.FocusControl(null);
                    ExtendCaptureShield(0.80f);
                    _pendingBatchWardrobe = true;
                }
            }

            if (Time.unscaledTime < PhotoStudioOutfits.LastNoticeUntil && !string.IsNullOrEmpty(PhotoStudioOutfits.LastNotice))
            {
                GUILayout.Space(4f);
                GUILayout.Label(PhotoStudioOutfits.LastNotice, _sStatus);
            }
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
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            if (CurrentFocusVisual == null || CurrentFocusGuid == 0UL)
            {
                GUILayout.Space(8f);
                GUILayout.Label(T("no_char"), _sSub);
                GUILayout.EndVertical();
                GUILayout.Space(10f);
                GUILayout.EndHorizontal();
                return;
            }

            ulong charGuid = CurrentFocusGuid;
            CharacterVisual charVis = CurrentFocusVisual;
            CharMotionState st = PhotoStudioExpressions.GetOrCreateState(charGuid);

            // 1) 肢体动作（Layer 0）
            BeginCard();
            ulong bodyGuid = PhotoStudioExpressions.GetCurrentBodyGuid(_boundPhotoUi, charVis, charGuid);
            float bodyTime = PhotoStudioExpressions.GetCurrentBodyTime(_boundPhotoUi, charVis, charGuid);
            float prevBodyTime = bodyTime;

            GUILayout.Label(T("body_sec"), _sSub);
            GUILayout.Space(2f);
            GUILayout.Label(PhotoStudioExpressions.GetFriendlyName(bodyGuid), _sSingleLine, GUILayout.Height(20f));
            DrawSlider("MOT_btime", T("body_prog"), ref bodyTime, 0f, 1f, 0f, "");
            if (Mathf.Abs(bodyTime - prevBodyTime) > 0.0005f)
                PhotoStudioExpressions.SetBodyTime(_boundPhotoUi, charVis, charGuid, bodyTime);
            EndCard();

            GUILayout.Space(8f);

            // 2) 表情分离（Layer 2 - FaceMaster）
            BeginCard();
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("expr_sec"), _sSub, GUILayout.Height(22f));
            GUILayout.FlexibleSpace();
            bool hasFaceMod = PhotoStudioFaceRig.HasEdits(charGuid);
            if (GUILayout.Button((hasFaceMod ? "● " : "") + T("face_jump"),
                hasFaceMod ? _sBtnSoft : _sBtn, GUILayout.Width(104f), GUILayout.Height(22f)))
            {
                SwitchRail(2, 2);
            }
            GUILayout.EndHorizontal();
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
            EndCard();

            GUILayout.Space(8f);

            // 3) 动作分类库（肢体与表情共用检索与分类）
            BeginCard();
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
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawLookAtTab()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            if (CurrentFocusVisual == null || CurrentFocusGuid == 0UL)
            {
                GUILayout.Space(8f);
                GUILayout.Label(T("no_char"), _sSub);
                GUILayout.EndVertical();
                GUILayout.Space(10f);
                GUILayout.EndHorizontal();
                return;
            }

            ulong charGuid = CurrentFocusGuid;
            CharacterVisual charVis = CurrentFocusVisual;
            CharLookAtState st = PhotoStudioLookAt.GetOrCreateState(charGuid);

            BeginCard();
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

            GUILayout.Space(5f);
            if (GUILayout.Button(st.AutoOpenEyes ? T("look_open_eyes_on") : T("look_open_eyes_off"),
                st.AutoOpenEyes ? _sBtnSoft : _sBtn, GUILayout.Height(24f)))
            {
                st.AutoOpenEyes = !st.AutoOpenEyes;
                if (!st.AutoOpenEyes) PhotoStudioLookAt.RestoreVisualImmediately(charVis.GetInstanceID());
            }

            GUILayout.Space(8f);
            GUILayout.Label(T("look_tgt_sec"), _sSub);
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("look_t0"), st.TargetMode == 0 ? _sBtnAccent : _sBtn, GUILayout.Height(26f)))
            {
                st.TargetMode = 0;
                st.CursorLocked = false;
                st.Enabled = true;
                PhotoStudioLookAt.ResetSessionDiag();
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("look_t1"), st.TargetMode == 1 ? _sBtnAccent : _sBtn, GUILayout.Height(26f)))
            {
                st.TargetMode = 1;
                st.CursorLocked = false;
                st.Enabled = true;
                PhotoStudioLookAt.ResetSessionDiag();
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("look_t2"), st.TargetMode == 2 ? _sBtnAccent : _sBtn, GUILayout.Height(26f)))
            {
                if (st.TargetMode != 2)
                {
                    st.CursorLocked = false;
                    st.HasCursorPoint = false;
                }
                st.TargetMode = 2;
                st.Enabled = true;
                PhotoStudioLookAt.ResetSessionDiag();
            }
            GUILayout.EndHorizontal();

            if (st.TargetMode == 1)
            {
                GUILayout.Space(6f);
                ulong pGuid = PhotoStudioLookAt.ResolvePartnerFor(charGuid, charVis);
                string pName = pGuid != 0UL ? GetCharName(pGuid) : T("duo_no_partner");
                GUILayout.BeginHorizontal();
                GUILayout.Label(T("look_partner_lbl") + pName, _sSingleLine, GUILayout.Height(24f));
                if (GUILayout.Button(T("duo_cycle"), _sBtnSoft, GUILayout.Width(68f), GUILayout.Height(24f)))
                    PhotoStudioLookAt.CyclePartnerFor(charGuid, charVis);
                GUILayout.EndHorizontal();

                if (pGuid != 0UL && pGuid != charGuid)
                {
                    GUILayout.Space(4f);
                    bool isMutual = PhotoStudioLookAt.IsMutualGaze(charGuid, pGuid);
                    if (GUILayout.Button(isMutual ? T("look_mutual_on") : T("look_mutual"),
                        isMutual ? _sBtnAccent : _sBtnSoft, GUILayout.Height(26f)))
                    {
                        PhotoStudioLookAt.EnableMutualGaze(charGuid, charVis);
                    }
                }
            }
            else if (st.TargetMode == 2)
            {
                GUILayout.Space(6f);
                string gk = PhotoStudioHotkeys.FormatCompact(HotkeyAction.LockCursorGaze);
                string lockLbl = (st.CursorLocked ? T("look_cur_locked") : T("look_cur_lock"))
                    + (string.IsNullOrEmpty(gk) ? "" : (" (" + gk + ")"));
                if (GUILayout.Button(lockLbl,
                    st.CursorLocked ? _sBtnAccent : _sBtnSoft, GUILayout.Height(26f)))
                {
                    st.CursorLocked = !st.CursorLocked;
                }
                GUILayout.Space(3f);
                GUILayout.BeginHorizontal();
                GUILayout.Label(T("look_cur_hint"), _sSub);
                if (GUILayout.Button(T("set_goto_hk"), _sBtn, GUILayout.Width(102f), GUILayout.Height(22f)))
                    SwitchRail(5, 0);
                GUILayout.EndHorizontal();
            }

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
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawSettingsTab()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            // 卡片 1：通用与界面设置
            BeginCard();
            GUILayout.Label(T("set_general_sec"), _sSub);
            GUILayout.Space(5f);

            // 语言切换
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("set_lang"), _sSingleLine, GUILayout.Width(86f), GUILayout.Height(24f));
            if (GUILayout.Button("中文", !PhotoStudioI18n.IsEn ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
            {
                if (PhotoStudioI18n.IsEn) ToggleLanguage();
            }
            GUILayout.Space(4f);
            if (GUILayout.Button("English", PhotoStudioI18n.IsEn ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
            {
                if (!PhotoStudioI18n.IsEn) ToggleLanguage();
            }
            GUILayout.EndHorizontal();

            // 界面缩放
            GUILayout.Space(5f);
            GUILayout.Label(T("set_scale"), _sSub);
            GUILayout.Space(3f);
            GUILayout.BeginHorizontal();
            int prevFs = _sBtn.fontSize;
            int prevAccFs = _sBtnAccent.fontSize;
            _sBtn.fontSize = 11;
            _sBtnAccent.fontSize = 11;
            for (int i = 0; i < UiScaleSteps.Length; i++)
            {
                if (i > 0) GUILayout.Space(3f);
                float stVal = UiScaleSteps[i];
                bool cur = Mathf.Abs(_uiScale - stVal) < 0.03f;
                string lbl = Mathf.RoundToInt(stVal * 100f).ToString(CultureInfo.InvariantCulture) + "%";
                if (GUILayout.Button(lbl, cur ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
                {
                    _uiScale = stVal;
                    try { if (_uiScaleCfg != null) _uiScaleCfg.Value = _uiScale; } catch { }
                }
            }
            GUILayout.EndHorizontal();

            // 快门倍率
            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("set_res"), _sSingleLine, GUILayout.Width(86f), GUILayout.Height(24f));
            for (int sc = 1; sc <= 3; sc++)
            {
                if (sc > 1) GUILayout.Space(4f);
                string rLbl = sc == 1 ? "1x" : (sc == 2 ? "2x (4K)" : "3x (6K)");
                if (GUILayout.Button(rLbl, _captureScale == sc ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
                {
                    _captureScale = sc;
                    try { if (_captureScaleCfg != null) _captureScaleCfg.Value = _captureScale; } catch { }
                }
            }
            GUILayout.EndHorizontal();

            // 隐藏官方右侧栏 & 建筑不虚化
            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(_hideOfficialPanel ? T("show_official") : T("hide_official"),
                _hideOfficialPanel ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                ToggleHideOfficialPanel();
            GUILayout.Space(4f);
            bool keepSc = PhotoStudioCamera.KeepSceneryVisible;
            if (GUILayout.Button(T("set_scenery"), keepSc ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
            {
                PhotoStudioCamera.KeepSceneryVisible = !keepSc;
                try { if (_keepSceneryCfg != null) _keepSceneryCfg.Value = PhotoStudioCamera.KeepSceneryVisible; } catch { }
            }
            GUILayout.EndHorizontal();

            // 自定义身体部件（ParaBody 等社区扩展）同步开关与手动刷新
            GUILayout.Space(5f);
            GUILayout.BeginHorizontal();
            bool bpOn = PhotoStudioBodyParts.Enabled;
            string bpLbl = bpOn ? T("set_bodyparts_on") : T("set_bodyparts_off");
            if (bpOn && PhotoStudioBodyParts.SyncedPartCount > 0)
                bpLbl += " (" + PhotoStudioBodyParts.SyncedPartCount.ToString(CultureInfo.InvariantCulture) + ")";
            if (GUILayout.Button(bpLbl, bpOn ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
            {
                PhotoStudioBodyParts.Enabled = !bpOn;
                try { if (_syncBodyPartsCfg != null) _syncBodyPartsCfg.Value = PhotoStudioBodyParts.Enabled; } catch { }
                if (PhotoStudioBodyParts.Enabled) PhotoStudioBodyParts.ForceResync();
                else PhotoStudioBodyParts.ClearAllSynced();
            }
            if (bpOn)
            {
                GUILayout.Space(4f);
                if (GUILayout.Button(T("set_bodyparts_sync"), _sBtnSoft, GUILayout.Width(58f), GUILayout.Height(25f)))
                    PhotoStudioBodyParts.ForceResync();
            }
            GUILayout.EndHorizontal();
            _sBtn.fontSize = prevFs;
            _sBtnAccent.fontSize = prevAccFs;
            EndCard();

            GUILayout.Space(8f);

            // 卡片 2：全功能快捷键自定义（支持 Ctrl / Shift / Alt 任意组合键 + 冲突提示 + 持久化）
            BeginCard();
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("set_hk_sec"), _sSub, GUILayout.Height(22f));
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(T("set_hk_reset_all"), _sBtn, GUILayout.Width(72f), GUILayout.Height(22f)))
                PhotoStudioHotkeys.ResetAll();
            GUILayout.EndHorizontal();

            GUILayout.Space(3f);
            GUILayout.Label(T("set_hk_hint"), _sSub);
            GUILayout.Space(6f);

            int prevHkBtnFs = _sBtn.fontSize;
            int prevHkSoftFs = _sBtnSoft.fontSize;
            int prevHkAccFs = _sBtnAccent.fontSize;
            _sBtn.fontSize = 11;
            _sBtnSoft.fontSize = 11;
            _sBtnAccent.fontSize = 11;

            PhotoStudioHotkeys.ActionDef[] defs = PhotoStudioHotkeys.AllDefs;
            for (int i = 0; i < defs.Length; i++)
            {
                PhotoStudioHotkeys.ActionDef def = defs[i];
                bool isCap = PhotoStudioHotkeys.IsCapturing && PhotoStudioHotkeys.CapturingAction == def.Action;
                bool hasDup = !isCap && PhotoStudioHotkeys.HasConflict(def.Action);
                HotkeyCombo curCombo = PhotoStudioHotkeys.Get(def.Action);

                if (i > 0) GUILayout.Space(4f);
                GUILayout.BeginHorizontal();
                GUILayout.Label(T(def.I18nKey), _sSingleLine, GUILayout.Height(25f));

                string keyText = isCap
                    ? PhotoStudioHotkeys.GetLiveCaptureLabel()
                    : (hasDup ? ("! " + curCombo.FormatDisplay() + " [" + T("hk_conflict") + "]") : curCombo.FormatDisplay());
                GUIStyle keyStyle = isCap ? _sBtnAccent : (curCombo.IsEmpty ? _sBtn : _sBtnSoft);
                if (GUILayout.Button(keyText, keyStyle, GUILayout.Width(122f), GUILayout.Height(25f)))
                {
                    if (isCap) PhotoStudioHotkeys.CancelCapture();
                    else PhotoStudioHotkeys.BeginCapture(def.Action);
                }

                GUILayout.Space(4f);
                bool isDef = curCombo.SameAs(def.DefaultCombo);
                if (GUILayout.Button(T("set_hk_reset_one"), isDef ? _sBtn : _sBtnSoft, GUILayout.Width(42f), GUILayout.Height(25f)))
                {
                    PhotoStudioHotkeys.CancelCapture();
                    PhotoStudioHotkeys.ResetOne(def.Action);
                }
                GUILayout.EndHorizontal();
            }

            _sBtn.fontSize = prevHkBtnFs;
            _sBtnSoft.fontSize = prevHkSoftFs;
            _sBtnAccent.fontSize = prevHkAccFs;
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private bool IsConfirmActive(string key)
        {
            return !string.IsNullOrEmpty(_confirmKey) && _confirmKey == key && Time.unscaledTime < _confirmUntil;
        }

        private void ArmConfirm(string key)
        {
            _confirmKey = key;
            _confirmUntil = Time.unscaledTime + 5.0f;
        }

        private void ClearConfirm()
        {
            _confirmKey = null;
            _confirmUntil = 0f;
        }

        private void DrawFxFiltersSubView()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            int prevBtnFs = _sBtn.fontSize;
            int prevSoftFs = _sBtnSoft.fontSize;
            int prevAccFs = _sBtnAccent.fontSize;
            _sBtn.fontSize = 11;
            _sBtnSoft.fontSize = 11;
            _sBtnAccent.fontSize = 11;

            // 卡片 1：影棚内置滤镜（日常纯改色 + 风格光学）
            PhotoStudioFxFilters.EnsureOfficialFiltersLoaded();
            bool noneActive = PhotoStudioFxFilters.StyleMode == 0 && !PhotoStudioFxFilters.IsNonDefaultOfficialActive;

            BeginCard();
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("fx_style_sec"), _sSub, GUILayout.Height(22f));
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(T("fx_reset_all"), _sBtn, GUILayout.Width(58f), GUILayout.Height(22f)))
                PhotoStudioFxFilters.ResetAll(_boundPhotoUi);
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);
            if (GUILayout.Button(T("fx_off"), noneActive ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
            {
                PhotoStudioFxFilters.StyleMode = 0;
                PhotoStudioFxFilters.SetOfficialFilter(_boundPhotoUi, PhotoStudioFxFilters.DefaultOfficialGuid, 1.0f);
            }

            GUILayout.Space(6f);
            GUILayout.Label(T("fx_grp_daily"), _sStatus);
            GUILayout.Space(3f);
            for (int row = 0; row < 3; row++)
            {
                if (row > 0) GUILayout.Space(4f);
                GUILayout.BeginHorizontal();
                for (int col = 0; col < 2; col++)
                {
                    int m = row * 2 + col + 1;
                    if (col > 0) GUILayout.Space(5f);
                    if (GUILayout.Button(T("fx_s" + m), PhotoStudioFxFilters.StyleMode == m ? _sBtnAccent : _sBtnSoft, GUILayout.Height(26f)))
                        PhotoStudioFxFilters.SelectBuiltInStyle(_boundPhotoUi, m);
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(7f);
            GUILayout.Label(T("fx_grp_optical"), _sStatus);
            GUILayout.Space(3f);
            for (int row = 0; row < 3; row++)
            {
                if (row > 0) GUILayout.Space(4f);
                GUILayout.BeginHorizontal();
                for (int col = 0; col < 2; col++)
                {
                    int m = PhotoStudioFxFilters.EverydayCount + row * 2 + col + 1;
                    if (col > 0) GUILayout.Space(5f);
                    if (GUILayout.Button(T("fx_s" + m), PhotoStudioFxFilters.StyleMode == m ? _sBtnAccent : _sBtnSoft, GUILayout.Height(26f)))
                        PhotoStudioFxFilters.SelectBuiltInStyle(_boundPhotoUi, m);
                }
                GUILayout.EndHorizontal();
            }

            if (PhotoStudioFxFilters.StyleMode != 0)
            {
                GUILayout.Space(6f);
                float strPct = PhotoStudioFxFilters.StyleIntensity * 100f;
                DrawSlider("FX_str", T("fx_strength"), ref strPct, 0f, 100f, 90f, "%");
                PhotoStudioFxFilters.StyleIntensity = strPct / 100f;

                if (PhotoStudioFxFilters.StyleMode == 8)
                {
                    float rrPct = PhotoStudioFxFilters.RedRange * 100f;
                    DrawSlider("FX_rr", T("fx_red_range"), ref rrPct, 0f, 100f, 60f, "%");
                    PhotoStudioFxFilters.RedRange = rrPct / 100f;
                }

                if (PhotoStudioFxFilters.IsOpticalStyle(PhotoStudioFxFilters.StyleMode))
                {
                    float glowPct = PhotoStudioFxFilters.BloomGlow * 100f;
                    DrawSlider("FX_glow", T("fx_bloom_glow"), ref glowPct, 0f, 200f, 100f, "%");
                    PhotoStudioFxFilters.BloomGlow = glowPct / 100f;
                }
            }
            EndCard();

            GUILayout.Space(8f);

            // 卡片 2：官方与第三方滤镜 MOD（可折叠抽屉，默认收起保持面板清爽）
            List<OfficialFilterEntry> offList = PhotoStudioFxFilters.OfficialEntries;
            bool offActive = PhotoStudioFxFilters.StyleMode == 0 && PhotoStudioFxFilters.IsNonDefaultOfficialActive;
            string offActiveName = offActive ? PhotoStudioFxFilters.GetOfficialFilterName(PhotoStudioFxFilters.ActiveOfficialFilterGuid) : "";
            string modHeader = (_fxModDrawerOpen ? "▾ " : "▸ ") + T("fx_mod_sec") + " (" + offList.Count + ")";
            if (!_fxModDrawerOpen && !string.IsNullOrEmpty(offActiveName))
                modHeader += " · " + offActiveName;

            BeginCard();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(modHeader, offActive ? _sBtnSoft : _sBtn, GUILayout.Height(25f)))
                _fxModDrawerOpen = !_fxModDrawerOpen;
            if (_fxModDrawerOpen)
            {
                GUILayout.Space(5f);
                if (GUILayout.Button(T("fx_mod_refresh"), _sBtn, GUILayout.Width(52f), GUILayout.Height(25f)))
                    PhotoStudioFxFilters.RefreshOfficialFilters();
            }
            GUILayout.EndHorizontal();

            if (_fxModDrawerOpen)
            {
                GUILayout.Space(5f);
                if (offList.Count == 0)
                {
                    GUILayout.Label(T("fx_mod_empty"), _sStatus);
                }
                else
                {
                    ulong curOff = PhotoStudioFxFilters.ActiveOfficialFilterGuid;
                    int rows = (offList.Count + 1) / 2;
                    for (int r = 0; r < rows; r++)
                    {
                        if (r > 0) GUILayout.Space(4f);
                        GUILayout.BeginHorizontal();
                        for (int c = 0; c < 2; c++)
                        {
                            int idx = r * 2 + c;
                            if (c > 0) GUILayout.Space(5f);
                            if (idx < offList.Count)
                            {
                                OfficialFilterEntry ent = offList[idx];
                                bool active = (PhotoStudioFxFilters.StyleMode == 0 && curOff == ent.Guid);
                                if (GUILayout.Button(ent.DisplayName, active ? _sBtnAccent : _sBtnSoft, GUILayout.Height(26f)))
                                {
                                    if (active)
                                        PhotoStudioFxFilters.SetOfficialFilter(_boundPhotoUi, PhotoStudioFxFilters.DefaultOfficialGuid, 1.0f);
                                    else
                                        PhotoStudioFxFilters.SetOfficialFilter(_boundPhotoUi, ent.Guid,
                                            PhotoStudioFxFilters.ActiveOfficialFilterIntensity > 0.05f ? PhotoStudioFxFilters.ActiveOfficialFilterIntensity : 1.0f);
                                }
                            }
                            else
                            {
                                GUILayout.FlexibleSpace();
                            }
                        }
                        GUILayout.EndHorizontal();
                    }
                }
            }

            if (offActive)
            {
                GUILayout.Space(6f);
                float offPct = PhotoStudioFxFilters.ActiveOfficialFilterIntensity * 100f;
                float prevOffPct = offPct;
                DrawSlider("FX_offInt", T("fx_strength"), ref offPct, 0f, 100f, 100f, "%");
                if (Mathf.Abs(offPct - prevOffPct) > 0.05f)
                    PhotoStudioFxFilters.SetOfficialFilterIntensity(_boundPhotoUi, offPct / 100f);
            }
            EndCard();

            GUILayout.Space(8f);

            // 卡片 3：角色描边自由定制（可折叠抽屉：支持 0% 无描边柔和 CG 感与彩色线稿）
            bool outCustom = PhotoStudioLights.OutlineAnyCustom;
            string outHdr = (_outlineDrawerOpen ? "▾ " : "▸ ") + T("out_sec");
            if (!_outlineDrawerOpen && outCustom)
                outHdr += " · " + Mathf.RoundToInt(PhotoStudioLights.OutlineWidthScale * 100f) + "%";

            BeginCard();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(outHdr, outCustom ? _sBtnSoft : _sBtn, GUILayout.Height(25f)))
                _outlineDrawerOpen = !_outlineDrawerOpen;
            if (_outlineDrawerOpen)
            {
                GUILayout.Space(5f);
                if (GUILayout.Button(T("fx_reset_all"), _sBtn, GUILayout.Width(52f), GUILayout.Height(25f)))
                    PhotoStudioLights.ResetOutline();
            }
            GUILayout.EndHorizontal();

            if (_outlineDrawerOpen)
            {
                GUILayout.Space(6f);
                float owPct = PhotoStudioLights.OutlineWidthScale * 100f;
                DrawSlider("OUT_w", T("out_width"), ref owPct, 0f, 500f, 100f, "%");
                PhotoStudioLights.OutlineWidthScale = owPct / 100f;

                GUILayout.Space(4f);
                GUILayout.BeginHorizontal();
                for (int oc = 0; oc <= 3; oc++)
                {
                    if (oc > 0) GUILayout.Space(4f);
                    if (GUILayout.Button(T("out_c" + oc), PhotoStudioLights.OutlineColorMode == oc ? _sBtnAccent : _sBtnSoft, GUILayout.Height(24f)))
                        PhotoStudioLights.OutlineColorMode = oc;
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(4f);
                GUILayout.BeginHorizontal();
                for (int oc = 4; oc <= 6; oc++)
                {
                    if (oc > 4) GUILayout.Space(4f);
                    if (GUILayout.Button(T("out_c" + oc), PhotoStudioLights.OutlineColorMode == oc ? _sBtnAccent : _sBtnSoft, GUILayout.Height(24f)))
                        PhotoStudioLights.OutlineColorMode = oc;
                }
                GUILayout.EndHorizontal();

                if (PhotoStudioLights.OutlineColorMode != 0)
                {
                    GUILayout.Space(4f);
                    float omPct = PhotoStudioLights.OutlineColorStrength * 100f;
                    DrawSlider("OUT_m", T("out_mix"), ref omPct, 0f, 100f, 85f, "%");
                    PhotoStudioLights.OutlineColorStrength = omPct / 100f;
                }
            }
            EndCard();

            GUILayout.Space(8f);

            // 卡片 4：真 3D 远景氛围雾（可折叠抽屉：按真实 3D 深度渐隐远景，自动避让纯色/图片幕布）
            bool fogOn = PhotoStudioLights.FogEnabled;
            string fogHdr = (_fogDrawerOpen ? "▾ " : "▸ ") + T("fog_sec");
            if (!_fogDrawerOpen && fogOn)
                fogHdr += " · " + T("fog_p" + Mathf.Clamp(PhotoStudioLights.FogPresetIdx, 0, 4));

            BeginCard();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(fogHdr, fogOn ? _sBtnSoft : _sBtn, GUILayout.Height(25f)))
                _fogDrawerOpen = !_fogDrawerOpen;
            if (_fogDrawerOpen)
            {
                GUILayout.Space(5f);
                if (GUILayout.Button(T("fx_reset_all"), _sBtn, GUILayout.Width(52f), GUILayout.Height(25f)))
                    PhotoStudioLights.ResetFog();
            }
            GUILayout.EndHorizontal();

            if (_fogDrawerOpen)
            {
                GUILayout.Space(5f);
                if (GUILayout.Button(fogOn ? T("fog_on") : T("fog_off"), fogOn ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                    PhotoStudioLights.FogEnabled = !PhotoStudioLights.FogEnabled;

                GUILayout.Space(4f);
                GUILayout.BeginHorizontal();
                for (int fp = 0; fp <= 2; fp++)
                {
                    if (fp > 0) GUILayout.Space(4f);
                    if (GUILayout.Button(T("fog_p" + fp), (fogOn && PhotoStudioLights.FogPresetIdx == fp) ? _sBtnAccent : _sBtnSoft, GUILayout.Height(24f)))
                        PhotoStudioLights.ApplyFogPreset(fp);
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(4f);
                GUILayout.BeginHorizontal();
                for (int fp = 3; fp <= 4; fp++)
                {
                    if (fp > 3) GUILayout.Space(4f);
                    if (GUILayout.Button(T("fog_p" + fp), (fogOn && PhotoStudioLights.FogPresetIdx == fp) ? _sBtnAccent : _sBtnSoft, GUILayout.Height(24f)))
                        PhotoStudioLights.ApplyFogPreset(fp);
                }
                GUILayout.EndHorizontal();

                if (PhotoStudioLights.FogEnabled)
                {
                    GUILayout.Space(5f);
                    DrawSlider("FOG_d", T("fog_density"), ref PhotoStudioLights.FogDensityPct, 0f, 100f, 28f, "%");
                    float fbPct = PhotoStudioLights.FogBrightness * 100f;
                    DrawSlider("FOG_b", T("fog_bright"), ref fbPct, 20f, 160f, 100f, "%");
                    PhotoStudioLights.FogBrightness = fbPct / 100f;
                }
            }
            EndCard();

            GUILayout.Space(8f);

            // 卡片 5：纯净电影画幅遮幅
            BeginCard();
            GUILayout.Label(T("fx_frame_sec"), _sSub);
            GUILayout.Space(5f);
            GUILayout.BeginHorizontal();
            for (int f = 0; f <= 3; f++)
            {
                if (f > 0) GUILayout.Space(4f);
                if (GUILayout.Button(T("fx_f" + f), PhotoStudioFxFilters.FrameMode == f ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                    PhotoStudioFxFilters.FrameMode = f;
            }
            GUILayout.EndHorizontal();
            EndCard();

            _sBtn.fontSize = prevBtnFs;
            _sBtnSoft.fontSize = prevSoftFs;
            _sBtnAccent.fontSize = prevAccFs;

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawPresetsTab()
        {
            PhotoStudioPresets.EnsureLoaded();

            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            BeginCard();
            GUILayout.Label(T("preset_desc"), _sSub);
            GUILayout.Space(4f);

            PresetEntry dupSave = PhotoStudioPresets.FindExistingByName(_presetNameInput);
            string saveOwKey = dupSave != null ? ("preset_save_ow:" + dupSave.FilePath) : "";
            bool saveOwArmed = !string.IsNullOrEmpty(saveOwKey) && IsConfirmActive(saveOwKey);

            GUILayout.BeginHorizontal();
            GUI.SetNextControlName("PPS_PresetName");
            _presetNameInput = GUILayout.TextField(_presetNameInput ?? "", 32, _sField, GUILayout.Height(28f));
            GUILayout.Space(5f);
            if (GUILayout.Button(saveOwArmed ? T("confirm_overwrite") : T("preset_save"), _sBtnAccent, GUILayout.Width(72f), GUILayout.Height(28f)))
            {
                GUI.FocusControl(null);
                if (dupSave != null && !saveOwArmed)
                {
                    ArmConfirm(saveOwKey);
                    PhotoStudioPresets.SetNotice(T("preset_msg_confirm_ow"));
                }
                else
                {
                    ClearConfirm();
                    bool ok = dupSave != null
                        ? PhotoStudioPresets.OverwriteEntry(dupSave)
                        : PhotoStudioPresets.SaveCurrent(_presetNameInput);
                    if (ok) _presetNameInput = PhotoStudioPresets.SuggestNextName();
                }
            }
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(PhotoStudioPresets.LastNotice) && Time.unscaledTime < PhotoStudioPresets.NoticeUntil)
            {
                GUILayout.Space(4f);
                GUILayout.Label(PhotoStudioPresets.LastNotice, _sStatus);
            }
            EndCard();

            GUILayout.Space(8f);
            BeginCard();
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("preset_saved_hdr"), _sSub, GUILayout.Height(22f));
            if (GUILayout.Button(T("refresh"), _sBtn, GUILayout.Width(54f), GUILayout.Height(22f)))
            {
                ClearConfirm();
                PhotoStudioPresets.RefreshList();
            }
            GUILayout.EndHorizontal();
            GUILayout.Space(4f);

            if (PhotoStudioPresets.Entries.Count == 0)
            {
                GUILayout.Space(6f);
                GUILayout.Label(T("preset_empty"), _sSub);
            }
            else
            {
                float owW = PhotoStudioI18n.IsEn ? 62f : 44f;
                float delW = PhotoStudioI18n.IsEn ? 50f : 44f;
                float cfmW = PhotoStudioI18n.IsEn ? 62f : 64f;
                float cnlW = PhotoStudioI18n.IsEn ? 48f : 42f;

                for (int i = 0; i < PhotoStudioPresets.Entries.Count; i++)
                {
                    PresetEntry ent = PhotoStudioPresets.Entries[i];
                    string owKey = "preset_ow:" + ent.FilePath;
                    string delKey = "preset_del:" + ent.FilePath;
                    bool owArmed = IsConfirmActive(owKey);
                    bool delArmed = IsConfirmActive(delKey);

                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(ent.DisplayName, _sBtnSoft, GUILayout.Height(28f)))
                    {
                        GUI.FocusControl(null);
                        ClearConfirm();
                        PhotoStudioPresets.LoadFromEntry(ent);
                    }
                    GUILayout.Space(4f);

                    if (owArmed)
                    {
                        if (GUILayout.Button(T("confirm_overwrite"), _sBtnAccent, GUILayout.Width(cfmW), GUILayout.Height(28f)))
                        {
                            GUI.FocusControl(null);
                            ClearConfirm();
                            PhotoStudioPresets.OverwriteEntry(ent);
                            break;
                        }
                        GUILayout.Space(3f);
                        if (GUILayout.Button(T("cancel"), _sBtn, GUILayout.Width(cnlW), GUILayout.Height(28f)))
                            ClearConfirm();
                    }
                    else if (delArmed)
                    {
                        if (GUILayout.Button(T("confirm_delete"), _sBtnAccent, GUILayout.Width(cfmW), GUILayout.Height(28f)))
                        {
                            GUI.FocusControl(null);
                            ClearConfirm();
                            PhotoStudioPresets.DeleteEntry(ent);
                            break;
                        }
                        GUILayout.Space(3f);
                        if (GUILayout.Button(T("cancel"), _sBtn, GUILayout.Width(cnlW), GUILayout.Height(28f)))
                            ClearConfirm();
                    }
                    else
                    {
                        if (GUILayout.Button(T("overwrite"), _sBtn, GUILayout.Width(owW), GUILayout.Height(28f)))
                        {
                            GUI.FocusControl(null);
                            ArmConfirm(owKey);
                        }
                        GUILayout.Space(3f);
                        if (GUILayout.Button(T("delete"), _sBtn, GUILayout.Width(delW), GUILayout.Height(28f)))
                        {
                            GUI.FocusControl(null);
                            ArmConfirm(delKey);
                        }
                    }
                    GUILayout.EndHorizontal();
                    GUILayout.Space(4f);
                }
            }
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void EnsureRigSliderUndoOnce(string sliderKey, ulong charGuid)
        {
            if (_rigSliderUndoKey != sliderKey)
            {
                _rigSliderUndoKey = sliderKey;
                PhotoStudioPoseRig.PushUndoSnapshot(charGuid);
            }
        }

        private static void SelectRigGroup(int gIdx)
        {
            PhotoStudioPoseRig.SelectedGroup = gIdx;
            if (gIdx < 5)
            {
                JointDef curDef = PhotoStudioPoseRig.GetJointDef(PhotoStudioPoseRig.SelectedBone);
                if (curDef == null || curDef.Group != gIdx)
                {
                    for (int ji = 0; ji < PhotoStudioPoseRig.Joints.Length; ji++)
                    {
                        if (PhotoStudioPoseRig.Joints[ji].Group == gIdx)
                        {
                            PhotoStudioPoseRig.SelectedBone = PhotoStudioPoseRig.Joints[ji].Bone;
                            break;
                        }
                    }
                }
            }
        }

        private void DrawLiveMocapControlStrip()
        {
            if (!PhotoStudioPoseBridge.IsLiveStreamActive && !PhotoStudioPoseBridge.LivePaused && PhotoStudioPoseBridge.LiveCountdownRemain <= 0f)
                return;

            GUILayout.Space(5f);
            GUILayout.BeginHorizontal();
            bool paused = PhotoStudioPoseBridge.LivePaused;
            string fk = PhotoStudioHotkeys.FormatCompact(HotkeyAction.MocapFreeze);
            string pauseLbl = (paused ? T("rig_live_resume") : T("rig_live_pause")).Replace(" (F10)", string.IsNullOrEmpty(fk) ? "" : (" (" + fk + ")"));
            if (GUILayout.Button(pauseLbl,
                paused ? _sBtnAccent : _sBtnSoft, GUILayout.Height(25f)))
            {
                GUI.FocusControl(null);
                PhotoStudioPoseBridge.ToggleLivePause();
            }
            GUILayout.Space(4f);
            bool counting = PhotoStudioPoseBridge.LiveCountdownRemain > 0f;
            string timerLbl = counting
                ? (T("rig_live_counting") + Mathf.CeilToInt(PhotoStudioPoseBridge.LiveCountdownRemain).ToString(CultureInfo.InvariantCulture) + "s")
                : T("rig_live_timer");
            if (GUILayout.Button(timerLbl, counting ? _sBtnAccent : _sBtn, GUILayout.Width(96f), GUILayout.Height(25f)))
            {
                GUI.FocusControl(null);
                PhotoStudioPoseBridge.StartLiveFreezeCountdown(3.0f);
            }
            GUILayout.EndHorizontal();
        }

        private void DrawPoseRigFaceSubView()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            ulong guid = CurrentFocusGuid;
            CharacterVisual vis = CurrentFocusVisual;
            if (guid == 0UL || vis == null)
            {
                GUILayout.Space(8f);
                GUILayout.Label(T("no_char"), _sSub);
                GUILayout.EndVertical();
                GUILayout.Space(10f);
                GUILayout.EndHorizontal();
                return;
            }

            CharFaceExprState fst = PhotoStudioFaceRig.GetOrCreateState(guid);
            if (fst == null)
            {
                GUILayout.EndVertical();
                GUILayout.Space(10f);
                GUILayout.EndHorizontal();
                return;
            }

            // 卡片 1：总开关、清零原表情底姿、动捕快捷入口与 6 款快捷微表情
            BeginCard();
            int prevFaceBtnFs = _sBtn.fontSize;
            int prevFaceSoftFs = _sBtnSoft.fontSize;
            int prevFaceAccFs = _sBtnAccent.fontSize;
            _sBtn.fontSize = 11;
            _sBtnSoft.fontSize = 11;
            _sBtnAccent.fontSize = 11;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(PhotoStudioFaceRig.Enabled ? T("face_on") : T("face_off"),
                PhotoStudioFaceRig.Enabled ? _sBtnAccent : _sBtn, GUILayout.Height(26f)))
                PhotoStudioFaceRig.Enabled = !PhotoStudioFaceRig.Enabled;
            GUILayout.Space(4f);
            if (GUILayout.Button(fst.UseNeutralBase ? T("face_neutral_on") : T("face_neutral_off"),
                fst.UseNeutralBase ? _sBtnSoft : _sBtn, GUILayout.Height(26f)))
            {
                fst.UseNeutralBase = !fst.UseNeutralBase;
                if (fst.UseNeutralBase)
                {
                    PhotoStudioFaceRig.Enabled = true;
                    PhotoStudioExpressions.ResetCharacterExpression(guid, vis);
                }
            }
            GUILayout.EndHorizontal();
            _sBtn.fontSize = prevFaceBtnFs;
            _sBtnSoft.fontSize = prevFaceSoftFs;
            _sBtnAccent.fontSize = prevFaceAccFs;

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(PhotoStudioFaceRig.IncludeHead ? T("face_head_on") : T("face_head_off"),
                PhotoStudioFaceRig.IncludeHead ? _sBtnSoft : _sBtn, GUILayout.Height(25f)))
                PhotoStudioFaceRig.IncludeHead = !PhotoStudioFaceRig.IncludeHead;
            GUILayout.Space(4f);
            if (GUILayout.Button(T("face_reset"), _sBtn, GUILayout.Height(25f)))
                PhotoStudioFaceRig.ResetCharacter(guid);
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_photo_scan"), _sBtnSoft, GUILayout.Height(26f)))
            {
                GUI.FocusControl(null);
                PhotoStudioPoseBridge.OpenScannerInBrowser();
            }

            DrawLiveMocapControlStrip();

            GUILayout.Space(4f);
            float strPct = PhotoStudioFaceRig.Strength * 100f;
            DrawSlider("FACE_str", T("face_str"), ref strPct, 0f, 200f, 100f, "%");
            PhotoStudioFaceRig.Strength = strPct / 100f;

            GUILayout.Space(4f);
            for (int row = 0; row < 3; row++)
            {
                if (row > 0) GUILayout.Space(4f);
                GUILayout.BeginHorizontal();
                for (int col = 0; col < 3; col++)
                {
                    int pi = row * 3 + col;
                    if (col > 0) GUILayout.Space(4f);
                    if (GUILayout.Button(T("face_p" + pi), pi == 0 ? _sBtn : _sBtnSoft, GUILayout.Height(24f)))
                        PhotoStudioFaceRig.ApplyPreset(guid, pi);
                }
                GUILayout.EndHorizontal();
            }
            EndCard();

            GUILayout.Space(8f);
            // 卡片 1.5：我的表情预设库（可跨角色、跨动作一键套用，完整保存 21 通道微表情 + 独立左右眼球 + 官方表情分离）
            DrawExprPresetLibraryCard(guid, vis);

            GUILayout.Space(8f);
            // 卡片 2：眼部与眉毛（含 Humanoit 风格二维视线靶盘 + 慵懒垂眸 / 独立卧蚕 / 苹果肌氛围三件套）
            BeginCard();
            GUILayout.Label(T("face_sec_eye"), _sSub);
            GUILayout.Space(4f);
            DrawEyeGazePad(fst);
            GUILayout.Space(6f);
            DrawFaceChannelSlider("F_bl", T("face_blink_l"), ref fst.BlinkL, 0f, 100f);
            DrawFaceChannelSlider("F_br", T("face_blink_r"), ref fst.BlinkR, 0f, 100f);
            DrawFaceChannelSlider("F_rlx", T("face_relax_lid"), ref fst.RelaxUpperLid, 0f, 100f);
            DrawFaceChannelSlider("F_lld", T("face_lower_lid"), ref fst.LowerLidLift, 0f, 100f);
            DrawFaceChannelSlider("F_chk", T("face_cheek_raise"), ref fst.CheekRaise, 0f, 100f);
            DrawFaceChannelSlider("F_sq", T("face_squint"), ref fst.Squint, -60f, 100f);
            DrawFaceChannelSlider("F_exl", T("face_eye_xl"), ref fst.EyeXL, -100f, 100f);
            DrawFaceChannelSlider("F_exr", T("face_eye_xr"), ref fst.EyeXR, -100f, 100f);
            DrawFaceChannelSlider("F_ey", T("face_eye_y"), ref fst.EyeY, -100f, 100f);
            DrawFaceChannelSlider("F_brl", T("face_brow_l"), ref fst.BrowL, -100f, 100f);
            DrawFaceChannelSlider("F_brr", T("face_brow_r"), ref fst.BrowR, -100f, 100f);
            DrawFaceChannelSlider("F_fur", T("face_furrow"), ref fst.Furrow, -100f, 100f);
            EndCard();

            GUILayout.Space(8f);
            // 卡片 3：唇部与脸颊
            BeginCard();
            GUILayout.Label(T("face_sec_mouth"), _sSub);
            DrawFaceChannelSlider("F_sml", T("face_smile_l"), ref fst.SmileL, -100f, 100f);
            DrawFaceChannelSlider("F_smr", T("face_smile_r"), ref fst.SmileR, -100f, 100f);
            DrawFaceChannelSlider("F_jaw", T("face_jaw"), ref fst.JawOpen, -100f, 100f);
            DrawFaceChannelSlider("F_pck", T("face_pucker"), ref fst.Pucker, 0f, 100f);
            DrawFaceChannelSlider("F_prs", T("face_purse"), ref fst.Purse, 0f, 100f);
            DrawFaceChannelSlider("F_puf", T("face_puff"), ref fst.CheekPuff, 0f, 100f);
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawExprPresetLibraryCard(ulong guid, CharacterVisual vis)
        {
            PhotoStudioExprPresets.EnsureLoaded();

            int count = PhotoStudioExprPresets.SavedPresets.Count;
            string hdr = (_exprPresetDrawerOpen ? "▾ " : "▸ ") + T("expr_lib_sec") + " (" + count + ")";

            BeginCard();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(hdr, _exprPresetDrawerOpen ? _sBtnSoft : _sBtn, GUILayout.Height(25f)))
                _exprPresetDrawerOpen = !_exprPresetDrawerOpen;
            if (_exprPresetDrawerOpen)
            {
                GUILayout.Space(5f);
                if (GUILayout.Button(T("refresh"), _sBtn, GUILayout.Width(50f), GUILayout.Height(25f)))
                {
                    GUI.FocusControl(null);
                    PhotoStudioExprPresets.RefreshList();
                }
            }
            GUILayout.EndHorizontal();

            if (!_exprPresetDrawerOpen)
            {
                if (!string.IsNullOrEmpty(PhotoStudioExprPresets.Notice) && Time.unscaledTime < PhotoStudioExprPresets.NoticeUntil)
                {
                    GUILayout.Space(3f);
                    GUILayout.Label(PhotoStudioExprPresets.Notice, _sStatus);
                }
                EndCard();
                return;
            }

            GUILayout.Space(5f);
            ExprPresetEntry dupExpr = PhotoStudioExprPresets.FindExistingByName(_exprNameInput);
            string exprSaveOwKey = dupExpr != null ? ("expr_save_ow:" + dupExpr.FilePath) : "";
            bool exprSaveOwArmed = !string.IsNullOrEmpty(exprSaveOwKey) && IsConfirmActive(exprSaveOwKey);

            GUILayout.BeginHorizontal();
            GUI.SetNextControlName("PPS_ExprName");
            _exprNameInput = GUILayout.TextField(_exprNameInput ?? "", 40, _sField, GUILayout.Height(26f));
            GUILayout.Space(5f);
            if (GUILayout.Button(exprSaveOwArmed ? T("confirm_overwrite") : T("expr_save"), _sBtnAccent, GUILayout.Width(72f), GUILayout.Height(26f)))
            {
                GUI.FocusControl(null);
                if (dupExpr != null && !exprSaveOwArmed)
                {
                    ArmConfirm(exprSaveOwKey);
                    PhotoStudioExprPresets.SetNotice(T("rig_msg_confirm_ow"));
                }
                else
                {
                    ClearConfirm();
                    bool ok = dupExpr != null
                        ? PhotoStudioExprPresets.OverwritePreset(guid, vis, _boundPhotoUi, dupExpr)
                        : PhotoStudioExprPresets.SavePreset(guid, vis, _boundPhotoUi, _exprNameInput);
                    if (ok) _exprNameInput = PhotoStudioExprPresets.SuggestNextName();
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("expr_copy_code"), _sBtnSoft, GUILayout.Height(24f)))
            {
                GUI.FocusControl(null);
                PhotoStudioExprPresets.CopyCodeToClipboard(guid, vis, _boundPhotoUi, _exprNameInput);
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("expr_import_code"), _sBtnSoft, GUILayout.Height(24f)))
            {
                GUI.FocusControl(null);
                PhotoStudioExprPresets.ImportCodeFromClipboard(guid, vis);
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_open_dir"), _sBtn, GUILayout.Width(58f), GUILayout.Height(24f)))
            {
                try
                {
                    string d = PhotoStudioExprPresets.ExprDirectory;
                    if (!System.IO.Directory.Exists(d)) System.IO.Directory.CreateDirectory(d);
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + d + "\"");
                }
                catch { }
            }
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(PhotoStudioExprPresets.Notice) && Time.unscaledTime < PhotoStudioExprPresets.NoticeUntil)
            {
                GUILayout.Space(3f);
                GUILayout.Label(PhotoStudioExprPresets.Notice, _sStatus);
            }

            if (PhotoStudioExprPresets.SavedPresets.Count > 0)
            {
                GUILayout.Space(5f);
                for (int i = 0; i < PhotoStudioExprPresets.SavedPresets.Count; i++)
                {
                    ExprPresetEntry ent = PhotoStudioExprPresets.SavedPresets[i];
                    int act = DrawThumbPoseRow(ent.DisplayName, null, "expr_ow:" + ent.FilePath, "expr_del:" + ent.FilePath);
                    if (act == 1)
                    {
                        PhotoStudioExprPresets.LoadPreset(guid, vis, ent);
                    }
                    else if (act == 2)
                    {
                        PhotoStudioExprPresets.OverwritePreset(guid, vis, _boundPhotoUi, ent);
                        break;
                    }
                    else if (act == 3)
                    {
                        PhotoStudioExprPresets.DeletePreset(ent);
                        break;
                    }
                }
            }
            EndCard();
        }

        private void DrawEyeGazePad(CharFaceExprState fst)
        {
            if (fst == null) return;

            float padX = Mathf.Clamp(-((fst.EyeXL + fst.EyeXR) * 0.5f), -1f, 1f);
            float padY = Mathf.Clamp(fst.EyeY, -1f, 1f);
            int dispX = Mathf.RoundToInt(padX * 100f);
            int dispY = Mathf.RoundToInt(padY * 100f);

            GUILayout.BeginHorizontal();
            GUILayout.Label(T("face_gaze_pad"), _sLabel, GUILayout.Height(22f));
            GUILayout.Space(6f);
            GUILayout.Label(dispX.ToString(CultureInfo.InvariantCulture) + " / " + dispY.ToString(CultureInfo.InvariantCulture), _sVal, GUILayout.Height(22f));
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(T("face_gaze_center"), _sBtn, GUILayout.Width(54f), GUILayout.Height(21f)))
            {
                fst.EyeXL = 0f;
                fst.EyeXR = 0f;
                fst.EyeY = 0f;
                fst.LiveSmoothActive = false;
                PhotoStudioFaceRig.Enabled = true;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(3f);
            Rect pad = GUILayoutUtility.GetRect(120f, 78f, GUILayout.ExpandWidth(true));
            GUI.Box(pad, GUIContent.none, _stCard);

            const float insetX = 12f;
            const float insetY = 10f;
            Rect inner = new Rect(pad.x + insetX, pad.y + insetY, Mathf.Max(20f, pad.width - insetX * 2f), Mathf.Max(20f, pad.height - insetY * 2f));

            Event e = Event.current;
            bool dragging = (_activeSliderId == "FACE_gazePad");
            if (e != null)
            {
                if (e.type == EventType.MouseDown && e.button == 0 && pad.Contains(e.mousePosition))
                {
                    _activeSliderId = "FACE_gazePad";
                    GUI.FocusControl(null);
                    if (e.clickCount >= 2)
                    {
                        fst.EyeXL = 0f;
                        fst.EyeXR = 0f;
                        fst.EyeY = 0f;
                    }
                    else
                    {
                        float nx = Mathf.Clamp(((e.mousePosition.x - inner.x) / inner.width) * 2f - 1f, -1f, 1f);
                        float ny = Mathf.Clamp(1f - ((e.mousePosition.y - inner.y) / inner.height) * 2f, -1f, 1f);
                        fst.EyeXL = -nx;
                        fst.EyeXR = -nx;
                        fst.EyeY = ny;
                    }
                    fst.LiveSmoothActive = false;
                    PhotoStudioFaceRig.Enabled = true;
                    e.Use();
                }
                else if (dragging && e.type == EventType.MouseDrag && e.button == 0)
                {
                    float nx = Mathf.Clamp(((e.mousePosition.x - inner.x) / inner.width) * 2f - 1f, -1f, 1f);
                    float ny = Mathf.Clamp(1f - ((e.mousePosition.y - inner.y) / inner.height) * 2f, -1f, 1f);
                    fst.EyeXL = -nx;
                    fst.EyeXR = -nx;
                    fst.EyeY = ny;
                    fst.LiveSmoothActive = false;
                    PhotoStudioFaceRig.Enabled = true;
                    e.Use();
                }
            }

            if (e != null && e.type == EventType.Repaint)
            {
                Color prevC = GUI.color;
                float cx = inner.center.x;
                float cy = inner.center.y;

                // 柔和 1/4 辅助网格线
                GUI.color = new Color(0.68f, 0.80f, 0.94f, 0.08f);
                GUI.DrawTexture(new Rect(inner.x + inner.width * 0.25f, inner.y, 1f, inner.height), _tWhite);
                GUI.DrawTexture(new Rect(inner.x + inner.width * 0.75f, inner.y, 1f, inner.height), _tWhite);
                GUI.DrawTexture(new Rect(inner.x, inner.y + inner.height * 0.25f, inner.width, 1f), _tWhite);
                GUI.DrawTexture(new Rect(inner.x, inner.y + inner.height * 0.75f, inner.width, 1f), _tWhite);

                // 中心十字准星线
                GUI.color = new Color(0.62f, 0.78f, 0.96f, 0.24f);
                GUI.DrawTexture(new Rect(inner.x, cy - 0.5f, inner.width, 1f), _tWhite);
                GUI.DrawTexture(new Rect(cx - 0.5f, inner.y, 1f, inner.height), _tWhite);

                // 原点中心微刻度
                Texture2D dot = _tGizmoDot ?? _tWhite;
                GUI.color = new Color(0.75f, 0.86f, 0.98f, 0.35f);
                GUI.DrawTexture(new Rect(cx - 2.5f, cy - 2.5f, 5f, 5f), dot);

                // 当前视线点位置
                float curPadX = Mathf.Clamp(-((fst.EyeXL + fst.EyeXR) * 0.5f), -1f, 1f);
                float curPadY = Mathf.Clamp(fst.EyeY, -1f, 1f);
                float px = inner.x + (curPadX * 0.5f + 0.5f) * inner.width;
                float py = inner.y + (0.5f - curPadY * 0.5f) * inner.height;

                // 发光靶点：外晕 + 暗边环 + 亮青核心
                bool isCentered = Mathf.Abs(curPadX) < 0.015f && Mathf.Abs(curPadY) < 0.015f;
                GUI.color = isCentered ? new Color(0.28f, 0.78f, 1.00f, 0.26f) : new Color(0.18f, 0.78f, 1.00f, 0.42f);
                GUI.DrawTexture(new Rect(px - 9f, py - 9f, 18f, 18f), dot);
                GUI.color = new Color(0.05f, 0.09f, 0.14f, 0.95f);
                GUI.DrawTexture(new Rect(px - 5.5f, py - 5.5f, 11f, 11f), dot);
                GUI.color = isCentered ? new Color(0.86f, 0.95f, 1.00f, 0.98f) : new Color(0.32f, 0.86f, 1.00f, 1.00f);
                GUI.DrawTexture(new Rect(px - 4f, py - 4f, 8f, 8f), dot);

                GUI.color = prevC;
            }
        }

        private void DrawFaceChannelSlider(string id, string label, ref float normVal, float minPct, float maxPct)
        {
            float pct = normVal * 100f;
            float prev = pct;
            DrawNudgeSlider(id, label, ref pct, minPct, maxPct, 0f, "%", 0, 5f);
            if (Mathf.Abs(pct - prev) > 0.05f)
            {
                normVal = pct / 100f;
                CharFaceExprState fst = PhotoStudioFaceRig.TryGetState(CurrentFocusGuid);
                if (fst != null) fst.LiveSmoothActive = false;
                PhotoStudioFaceRig.Enabled = true;
            }
        }

        private void DrawHandTrianglePad(ulong charGuid, CharacterVisual vis, HandFingerState viewHand)
        {
            Rect pad = GUILayoutUtility.GetRect(120f, 134f, GUILayout.ExpandWidth(true));
            GUI.Box(pad, GUIContent.none, _stCard);

            // 归一化顶角坐标与 _tHandTri 纹理严格一一对应，免疫任意 UI 缩放 (85%~150%) 与 ScrollView 矩阵偏移！
            Vector2 vA = new Vector2(pad.x + pad.width * 0.14f, pad.y + pad.height * 0.18f);  // 左上：并掌
            Vector2 vB = new Vector2(pad.x + pad.width * 0.86f, pad.y + pad.height * 0.18f);  // 右上：张掌
            Vector2 vC = new Vector2(pad.x + pad.width * 0.50f, pad.y + pad.height * 0.80f);  // 下尖：握拳

            Event e = Event.current;
            bool dragging = (_activeSliderId == "RIG_handTri");
            if (e != null)
            {
                if (e.type == EventType.MouseDown && e.button == 0 && pad.Contains(e.mousePosition))
                {
                    _activeSliderId = "RIG_handTri";
                    EnsureRigSliderUndoOnce("hand_tri", charGuid);
                    ApplyTriPoint(charGuid, vis, viewHand.GripStyle, e.mousePosition, vA, vB, vC);
                    e.Use();
                }
                else if (dragging && e.type == EventType.MouseDrag && e.button == 0)
                {
                    ApplyTriPoint(charGuid, vis, viewHand.GripStyle, e.mousePosition, vA, vB, vC);
                    e.Use();
                }
            }

            if (e != null && e.type == EventType.Repaint)
            {
                Color prevC = GUI.color;
                // 直接绘制预生成的抗锯齿像素倒三角纹理，彻底告别 RotateAroundPivot 在缩放滚动框内飞线的问题
                GUI.color = Color.white;
                if (_tHandTri != null)
                    GUI.DrawTexture(pad, _tHandTri, ScaleMode.StretchToFill, true);

                // 三角顶角微圆点
                GUI.color = new Color(0.56f, 0.80f, 1.00f, 0.95f);
                GUI.DrawTexture(new Rect(vA.x - 3f, vA.y - 3f, 6f, 6f), _tGizmoDot ?? _tWhite);
                GUI.DrawTexture(new Rect(vB.x - 3f, vB.y - 3f, 6f, 6f), _tGizmoDot ?? _tWhite);
                GUI.DrawTexture(new Rect(vC.x - 3f, vC.y - 3f, 6f, 6f), _tGizmoDot ?? _tWhite);

                // 当前十字游标 '+'
                float tv = Mathf.Clamp01(viewHand.TriV);
                float tu = Mathf.Clamp01(viewHand.TriU);
                float wA = (1f - tv) * (1f - tu);
                float wB = (1f - tv) * tu;
                float wC = tv;
                Vector2 cur = vA * wA + vB * wB + vC * wC;

                GUI.color = new Color(0.18f, 0.76f, 1.00f, 0.38f);
                GUI.DrawTexture(new Rect(cur.x - 10f, cur.y - 10f, 20f, 20f), _tGizmoDot ?? _tWhite);
                GUI.color = Color.white;
                GUI.DrawTexture(new Rect(cur.x - 7f, cur.y - 1.2f, 14f, 2.4f), _tWhite);
                GUI.DrawTexture(new Rect(cur.x - 1.2f, cur.y - 7f, 2.4f, 14f), _tWhite);

                GUI.color = prevC;
            }

            // 三角顶点语义文字
            GUI.Label(new Rect(pad.x + 6f, pad.y + 4f, 80f, 18f), T("rig_tri_closed"), _sSub);
            GUI.Label(new Rect(pad.xMax - 86f, pad.y + 4f, 80f, 18f), T("rig_tri_open"), _sVal);
            GUI.Label(new Rect(pad.center.x - 45f, pad.yMax - 20f, 90f, 18f), T("rig_tri_fist"), _sGizmoBadge);
        }

        private void ApplyTriPoint(ulong charGuid, CharacterVisual vis, int gripStyle, Vector2 m, Vector2 vA, Vector2 vB, Vector2 vC)
        {
            float tv = Mathf.Clamp01((m.y - vA.y) / Mathf.Max(1f, vC.y - vA.y));
            float xL = Mathf.Lerp(vA.x, vC.x, tv);
            float xR = Mathf.Lerp(vB.x, vC.x, tv);
            float tu = (xR - xL > 1f) ? Mathf.Clamp01((m.x - xL) / (xR - xL)) : 0.5f;
            float wClosed = (1f - tv) * (1f - tu);
            float wOpen = (1f - tv) * tu;
            float wFist = tv;
            PhotoStudioPoseRig.ApplyHandTriangle(charGuid, vis, PhotoStudioPoseRig.HandEditSide, wClosed, wOpen, wFist, tu, tv, gripStyle);
        }

        private void DrawPoseRigJointsSubView()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            ulong guid = CurrentFocusGuid;
            CharacterVisual vis = CurrentFocusVisual;
            if (guid == 0UL || vis == null)
            {
                GUILayout.Space(8f);
                GUILayout.Label(T("no_char"), _sSub);
                GUILayout.EndVertical();
                GUILayout.Space(10f);
                GUILayout.EndHorizontal();
                return;
            }

            // 卡片 1：3D 骨架、坐标环、撤销与动捕入口
            BeginCard();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(PhotoStudioPoseRig.ShowRigOverlay ? T("rig_vis_on") : T("rig_vis_off"),
                PhotoStudioPoseRig.ShowRigOverlay ? _sBtnSoft : _sBtn, GUILayout.Height(25f)))
                PhotoStudioPoseRig.ShowRigOverlay = !PhotoStudioPoseRig.ShowRigOverlay;
            GUILayout.Space(4f);
            if (GUILayout.Button(PhotoStudioPoseRig.ShowFingerNodes ? T("rig_fnode_on") : T("rig_fnode_off"),
                PhotoStudioPoseRig.ShowFingerNodes ? _sBtnSoft : _sBtn, GUILayout.Height(25f)))
            {
                PhotoStudioPoseRig.ShowFingerNodes = !PhotoStudioPoseRig.ShowFingerNodes;
                if (!PhotoStudioPoseRig.ShowFingerNodes && PhotoStudioPoseRig.IsFingerBone(PhotoStudioPoseRig.SelectedBone))
                    PhotoStudioPoseRig.SelectedBone = PhotoStudioPoseRig.SelectedBone.EndsWith(".R", StringComparison.Ordinal) ? "Hand.R" : "Hand.L";
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(PhotoStudioPoseRig.RingSpaceMode == 0 ? T("rig_sp_local") : T("rig_sp_char"),
                _sBtn, GUILayout.Height(25f)))
                PhotoStudioPoseRig.RingSpaceMode = (PhotoStudioPoseRig.RingSpaceMode + 1) % 2;
            GUILayout.Space(4f);
            if (GUILayout.Button(PhotoStudioPoseRig.SymmetryMode ? T("rig_sym_on") : T("rig_sym_off"),
                PhotoStudioPoseRig.SymmetryMode ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                PhotoStudioPoseRig.SymmetryMode = !PhotoStudioPoseRig.SymmetryMode;
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            bool canU = PhotoStudioPoseRig.CanUndo(guid);
            bool canR = PhotoStudioPoseRig.CanRedo(guid);
            if (GUILayout.Button(T("rig_undo"), canU ? _sBtnSoft : _sBtn, GUILayout.Height(24f)) && canU)
                PhotoStudioPoseRig.Undo(guid, vis);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_redo"), canR ? _sBtnSoft : _sBtn, GUILayout.Height(24f)) && canR)
                PhotoStudioPoseRig.Redo(guid, vis);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_reset_bone"), _sBtn, GUILayout.Height(24f)))
                PhotoStudioPoseRig.ResetSingleBone(guid, vis, PhotoStudioPoseRig.SelectedBone);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_reset_all"), _sBtn, GUILayout.Height(24f)))
                PhotoStudioPoseRig.ResetCharacterPose(guid, vis);
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("rig_photo_scan"), _sBtnSoft, GUILayout.Height(26f)))
            {
                GUI.FocusControl(null);
                PhotoStudioPoseBridge.OpenScannerInBrowser();
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_tpose"), _sBtn, GUILayout.Width(86f), GUILayout.Height(26f)))
            {
                GUI.FocusControl(null);
                PhotoStudioPoseRig.ApplyCleanRestPose(guid, vis);
            }
            GUILayout.EndHorizontal();

            DrawLiveMocapControlStrip();
            EndCard();

            GUILayout.Space(8f);

            // 卡片 2：5 大身体部位 + 关节芯片 + 三轴旋转与镜像
            BeginCard();
            int bodyGroup = (PhotoStudioPoseRig.SelectedGroup >= 0 && PhotoStudioPoseRig.SelectedGroup < 5)
                ? PhotoStudioPoseRig.SelectedGroup
                : 0;

            int prevFs = _sBtn.fontSize;
            int prevAccFs = _sBtnAccent.fontSize;
            if (PhotoStudioI18n.IsEn) { _sBtn.fontSize = 11; _sBtnAccent.fontSize = 11; }
            GUILayout.BeginHorizontal();
            for (int gIdx = 0; gIdx < 5; gIdx++)
            {
                if (gIdx > 0) GUILayout.Space(3f);
                if (GUILayout.Button(T("rig_g" + gIdx), bodyGroup == gIdx ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                    SelectRigGroup(gIdx);
            }
            GUILayout.EndHorizontal();
            _sBtn.fontSize = prevFs;
            _sBtnAccent.fontSize = prevAccFs;

            GUILayout.Space(6f);

            List<JointDef> groupJoints = new List<JointDef>(6);
            for (int ji = 0; ji < PhotoStudioPoseRig.Joints.Length; ji++)
            {
                if (PhotoStudioPoseRig.Joints[ji].Group == bodyGroup)
                    groupJoints.Add(PhotoStudioPoseRig.Joints[ji]);
            }

            for (int i = 0; i < groupJoints.Count; i += 3)
            {
                GUILayout.BeginHorizontal();
                for (int k = 0; k < 3 && (i + k) < groupJoints.Count; k++)
                {
                    JointDef jd = groupJoints[i + k];
                    BonePoseDelta bd = PhotoStudioPoseRig.TryGetBone(guid, jd.Bone);
                    bool mod = (bd != null && !bd.IsIdentity());
                    bool sel = (PhotoStudioPoseRig.SelectedBone == jd.Bone);
                    string lbl = (mod ? "● " : "") + T(jd.NameKey);
                    if (GUILayout.Button(lbl, sel ? _sBtnAccent : (mod ? _sBtnSoft : _sBtn), GUILayout.Height(25f)))
                        PhotoStudioPoseRig.SelectedBone = jd.Bone;
                    if (k < 2 && (i + k + 1) < groupJoints.Count) GUILayout.Space(4f);
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(3f);
            }

            GUILayout.Space(4f);
            JointDef activeDef = PhotoStudioPoseRig.GetJointDef(PhotoStudioPoseRig.SelectedBone);
            string activeTitle = activeDef != null ? T(activeDef.NameKey) : PhotoStudioPoseRig.GetBoneDisplayName(PhotoStudioPoseRig.SelectedBone);
            GUILayout.Label(T("rig_rot_sec") + " · " + activeTitle, _sSub);

            BonePoseDelta curBd = PhotoStudioPoseRig.TryGetBone(guid, PhotoStudioPoseRig.SelectedBone);
            Vector3 eu = curBd != null ? curBd.DisplayEuler : Vector3.zero;
            float rx = eu.x, ry = eu.y, rz = eu.z;
            float stepDeg = (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) ? 1f : 5f;

            DrawNudgeSlider("RIG_rx", T("rig_rx"), ref rx, -180f, 180f, 0f, "°", 0, stepDeg);
            DrawNudgeSlider("RIG_ry", T("rig_ry"), ref ry, -180f, 180f, 0f, "°", 0, stepDeg);
            DrawNudgeSlider("RIG_rz", T("rig_rz"), ref rz, -180f, 180f, 0f, "°", 0, stepDeg);

            if (Mathf.Abs(rx - eu.x) > 0.01f || Mathf.Abs(ry - eu.y) > 0.01f || Mathf.Abs(rz - eu.z) > 0.01f)
            {
                EnsureRigSliderUndoOnce("rot_" + PhotoStudioPoseRig.SelectedBone, guid);
                PhotoStudioPoseRig.SetBoneEuler(guid, vis, PhotoStudioPoseRig.SelectedBone, new Vector3(rx, ry, rz), true);
            }

            if (activeDef != null && activeDef.AllowPos)
            {
                GUILayout.Space(4f);
                GUILayout.Label(T("rig_hips_pos"), _sSub);
                Vector3 hp = curBd != null ? curBd.LocalPosOffset : Vector3.zero;
                float px = hp.x, py = hp.y, pz = hp.z;
                DrawNudgeSlider("RIG_hx", T("axis_x"), ref px, -0.80f, 0.80f, 0f, " m", 2, 0.02f);
                DrawNudgeSlider("RIG_hy", T("axis_y"), ref py, -0.80f, 0.80f, 0f, " m", 2, 0.02f);
                DrawNudgeSlider("RIG_hz", T("axis_z"), ref pz, -0.80f, 0.80f, 0f, " m", 2, 0.02f);
                if (Mathf.Abs(px - hp.x) > 0.0002f || Mathf.Abs(py - hp.y) > 0.0002f || Mathf.Abs(pz - hp.z) > 0.0002f)
                {
                    EnsureRigSliderUndoOnce("hips_pos", guid);
                    PhotoStudioPoseRig.SetHipsPosOffset(guid, new Vector3(px, py, pz));
                }
            }

            GUILayout.Space(5f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("rig_copy_lr"), _sBtn, GUILayout.Height(25f)))
                PhotoStudioPoseRig.CopySide(guid, vis, true);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_copy_rl"), _sBtn, GUILayout.Height(25f)))
                PhotoStudioPoseRig.CopySide(guid, vis, false);
            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_flip"), _sBtn, GUILayout.Height(25f)))
                PhotoStudioPoseRig.FlipPoseLeftRight(guid, vis);
            GUILayout.EndHorizontal();
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawPoseRigHandsSubView()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            ulong guid = CurrentFocusGuid;
            CharacterVisual vis = CurrentFocusVisual;
            if (guid == 0UL || vis == null)
            {
                GUILayout.Space(8f);
                GUILayout.Label(T("no_char"), _sSub);
                GUILayout.EndVertical();
                GUILayout.Space(10f);
                GUILayout.EndHorizontal();
                return;
            }

            // 卡片 1：左右手切换 + 锁指手掌 + CSP 倒三角互动手势盘 + 4 种握持风格
            BeginCard();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("rig_hand_l"), PhotoStudioPoseRig.HandEditSide == 0 ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                PhotoStudioPoseRig.HandEditSide = 0;
            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_hand_r"), PhotoStudioPoseRig.HandEditSide == 1 ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                PhotoStudioPoseRig.HandEditSide = 1;
            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_hand_b"), PhotoStudioPoseRig.HandEditSide == 2 ? _sBtnAccent : _sBtn, GUILayout.Height(25f)))
                PhotoStudioPoseRig.HandEditSide = 2;
            GUILayout.Space(4f);
            if (GUILayout.Button(PhotoStudioPoseRig.ShowFingerNodes ? T("rig_fnode_on") : T("rig_fnode_off"),
                PhotoStudioPoseRig.ShowFingerNodes ? _sBtnSoft : _sBtn, GUILayout.Width(PhotoStudioI18n.IsEn ? 78f : 86f), GUILayout.Height(25f)))
                PhotoStudioPoseRig.ShowFingerNodes = !PhotoStudioPoseRig.ShowFingerNodes;
            GUILayout.EndHorizontal();

            DrawLiveMocapControlStrip();

            CharPoseRigState rigSt = PhotoStudioPoseRig.GetOrCreateState(guid);
            HandFingerState viewHand = PhotoStudioPoseRig.HandEditSide == 1 ? rigSt.RightHand : rigSt.LeftHand;

            GUILayout.Space(6f);
            DrawHandLockVisual(rigSt, viewHand);

            GUILayout.Space(5f);
            DrawHandTrianglePad(guid, vis, viewHand);

            GUILayout.Space(5f);
            GUILayout.BeginHorizontal();
            for (int gs = 0; gs < 4; gs++)
            {
                if (GUILayout.Button(T("rig_grip_" + gs), viewHand.GripStyle == gs ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
                {
                    PhotoStudioPoseRig.PushUndoSnapshot(guid);
                    float tv = viewHand.TriV;
                    float tu = viewHand.TriU;
                    PhotoStudioPoseRig.ApplyHandTriangle(guid, vis, PhotoStudioPoseRig.HandEditSide,
                        (1f - tv) * (1f - tu), (1f - tv) * tu, tv, tu, tv, gs);
                }
                if (gs < 3) GUILayout.Space(3f);
            }
            GUILayout.EndHorizontal();
            EndCard();

            GUILayout.Space(8f);

            // 卡片 2：快捷手势预设 + 五指弯曲张合滑块
            BeginCard();
            GUILayout.Label(T("rig_gest_sec"), _sSub);
            GUILayout.Space(4f);
            for (int r = 0; r < 2; r++)
            {
                GUILayout.BeginHorizontal();
                for (int c = 0; c < 3; c++)
                {
                    int g = r * 3 + c;
                    if (GUILayout.Button(T("rig_gest_" + g), g == 0 ? _sBtn : _sBtnSoft, GUILayout.Height(24f)))
                        PhotoStudioPoseRig.ApplyHandGesture(guid, vis, PhotoStudioPoseRig.HandEditSide, g);
                    if (c < 2) GUILayout.Space(4f);
                }
                GUILayout.EndHorizontal();
                if (r == 0) GUILayout.Space(4f);
            }

            GUILayout.Space(6f);
            GUILayout.Label(T("rig_fingers_sec"), _sSub);
            bool handChanged = false;
            for (int f = 0; f < 5; f++)
            {
                float oldV = viewHand.Curls[f];
                float newV = oldV;
                DrawNudgeSlider("RIG_f" + f, T("rig_f" + f), ref newV, -30f, 100f, 0f, "°", 0, 5f);
                if (Mathf.Abs(newV - oldV) > 0.05f)
                {
                    EnsureRigSliderUndoOnce("finger_" + f, guid);
                    if (PhotoStudioPoseRig.HandEditSide == 0 || PhotoStudioPoseRig.HandEditSide == 2)
                        rigSt.LeftHand.Curls[f] = newV;
                    if (PhotoStudioPoseRig.HandEditSide == 1 || PhotoStudioPoseRig.HandEditSide == 2)
                        rigSt.RightHand.Curls[f] = newV;
                    handChanged = true;
                }
            }
            float oldSp = viewHand.Spread;
            float newSp = oldSp;
            DrawNudgeSlider("RIG_fsp", T("rig_fspread"), ref newSp, -20f, 30f, 0f, "°", 0, 2f);
            if (Mathf.Abs(newSp - oldSp) > 0.05f)
            {
                EnsureRigSliderUndoOnce("finger_sp", guid);
                if (PhotoStudioPoseRig.HandEditSide == 0 || PhotoStudioPoseRig.HandEditSide == 2)
                    rigSt.LeftHand.Spread = newSp;
                if (PhotoStudioPoseRig.HandEditSide == 1 || PhotoStudioPoseRig.HandEditSide == 2)
                    rigSt.RightHand.Spread = newSp;
                handChanged = true;
            }
            if (handChanged)
            {
                if (PhotoStudioPoseRig.HandEditSide == 0 || PhotoStudioPoseRig.HandEditSide == 2)
                    PhotoStudioPoseRig.RebuildHandFingerDeltas(guid, vis, true);
                if (PhotoStudioPoseRig.HandEditSide == 1 || PhotoStudioPoseRig.HandEditSide == 2)
                    PhotoStudioPoseRig.RebuildHandFingerDeltas(guid, vis, false);
            }

            if (PhotoStudioPoseRig.ShowFingerNodes && PhotoStudioPoseRig.IsFingerBone(PhotoStudioPoseRig.SelectedBone))
            {
                GUILayout.Space(5f);
                GUILayout.Label(T("rig_single_finger") + " · " + PhotoStudioPoseRig.GetBoneDisplayName(PhotoStudioPoseRig.SelectedBone), _sSub);
                BonePoseDelta fbd = PhotoStudioPoseRig.TryGetBone(guid, PhotoStudioPoseRig.SelectedBone);
                Vector3 feu = fbd != null ? fbd.DisplayEuler : Vector3.zero;
                float frx = feu.x, fry = feu.y, frz = feu.z;
                float fStep = (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) ? 1f : 5f;
                DrawNudgeSlider("RIG_frx", T("rig_rx"), ref frx, -120f, 120f, 0f, "°", 0, fStep);
                DrawNudgeSlider("RIG_fry", T("rig_ry"), ref fry, -120f, 120f, 0f, "°", 0, fStep);
                DrawNudgeSlider("RIG_frz", T("rig_rz"), ref frz, -120f, 120f, 0f, "°", 0, fStep);
                if (Mathf.Abs(frx - feu.x) > 0.01f || Mathf.Abs(fry - feu.y) > 0.01f || Mathf.Abs(frz - feu.z) > 0.01f)
                {
                    EnsureRigSliderUndoOnce("frot_" + PhotoStudioPoseRig.SelectedBone, guid);
                    PhotoStudioPoseRig.SetBoneEuler(guid, vis, PhotoStudioPoseRig.SelectedBone, new Vector3(frx, fry, frz), true);
                }
            }
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawPoseLibrarySubView()
        {
            GUILayout.BeginHorizontal();
            GUILayout.Space(10f);
            GUILayout.BeginVertical();

            ulong guid = CurrentFocusGuid;
            CharacterVisual vis = CurrentFocusVisual;
            if (guid == 0UL || vis == null)
            {
                GUILayout.Space(8f);
                GUILayout.Label(T("no_char"), _sSub);
                GUILayout.EndVertical();
                GUILayout.Space(10f);
                GUILayout.EndHorizontal();
                return;
            }

            BeginCard();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("pose_lib_solo"), _poseLibMode == 0 ? _sBtnAccent : _sBtn, GUILayout.Height(26f)))
                _poseLibMode = 0;
            GUILayout.Space(4f);
            if (GUILayout.Button(T("pose_lib_duo"), _poseLibMode == 1 ? _sBtnAccent : _sBtn, GUILayout.Height(26f)))
                _poseLibMode = 1;
            GUILayout.Space(4f);
            if (GUILayout.Button(T("refresh"), _sBtn, GUILayout.Width(54f), GUILayout.Height(26f)))
            {
                if (_poseLibMode == 0) PhotoStudioPoseRig.RefreshPoseList();
                else PhotoStudioDuoPose.RefreshList();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);
            if (_poseLibMode == 0)
                DrawSoloPoseLibrary(guid, vis);
            else
                DrawDuoPoseLibrary(guid, vis);
            EndCard();

            GUILayout.EndVertical();
            GUILayout.Space(10f);
            GUILayout.EndHorizontal();
        }

        private void DrawSoloPoseLibrary(ulong guid, CharacterVisual vis)
        {
            PhotoStudioPoseRig.EnsurePosesLoaded();
            PosePresetEntry dupPose = PhotoStudioPoseRig.FindExistingPoseByName(_poseNameInput);
            string poseSaveOwKey = dupPose != null ? ("pose_save_ow:" + dupPose.FilePath) : "";
            bool poseSaveOwArmed = !string.IsNullOrEmpty(poseSaveOwKey) && IsConfirmActive(poseSaveOwKey);

            GUILayout.BeginHorizontal();
            GUI.SetNextControlName("PPS_PoseName");
            _poseNameInput = GUILayout.TextField(_poseNameInput ?? "", 40, _sField, GUILayout.Height(27f));
            GUILayout.Space(5f);
            if (GUILayout.Button(poseSaveOwArmed ? T("confirm_overwrite") : T("rig_save_pose"), _sBtnAccent, GUILayout.Width(72f), GUILayout.Height(27f)))
            {
                GUI.FocusControl(null);
                if (dupPose != null && !poseSaveOwArmed)
                {
                    ArmConfirm(poseSaveOwKey);
                    PhotoStudioPoseRig.SetNotice(T("rig_msg_confirm_ow"));
                }
                else
                {
                    ClearConfirm();
                    bool ok = dupPose != null
                        ? PhotoStudioPoseRig.OverwritePosePreset(guid, vis, _boundPhotoUi, dupPose)
                        : PhotoStudioPoseRig.SavePosePreset(guid, vis, _boundPhotoUi, _poseNameInput);
                    if (ok) _poseNameInput = PhotoStudioPoseRig.SuggestNextPoseName();
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("rig_copy_code"), _sBtnSoft, GUILayout.Height(25f)))
            {
                GUI.FocusControl(null);
                PhotoStudioPoseRig.CopyPoseToClipboard(guid, vis, _boundPhotoUi, _poseNameInput);
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_import_code"), _sBtnSoft, GUILayout.Height(25f)))
            {
                GUI.FocusControl(null);
                PhotoStudioPoseRig.ImportPoseFromClipboard(guid, vis, _boundPhotoUi, PhotoStudioPoseRig.ApplyPresetWithBaseAnim);
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_open_dir"), _sBtn, GUILayout.Width(58f), GUILayout.Height(25f)))
                PhotoStudioPoseRig.OpenPosesFolder();
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            if (GUILayout.Button(PhotoStudioPoseRig.ApplyPresetWithBaseAnim ? T("rig_load_full") : T("rig_load_joints"),
                PhotoStudioPoseRig.ApplyPresetWithBaseAnim ? _sBtnSoft : _sBtn, GUILayout.Height(24f)))
                PhotoStudioPoseRig.ApplyPresetWithBaseAnim = !PhotoStudioPoseRig.ApplyPresetWithBaseAnim;

            GUILayout.Space(5f);
            if (PhotoStudioPoseRig.SavedPoses.Count == 0)
            {
                GUILayout.Label(T("rig_poses_empty"), _sSub);
                return;
            }

            for (int i = 0; i < PhotoStudioPoseRig.SavedPoses.Count; i++)
            {
                PosePresetEntry ent = PhotoStudioPoseRig.SavedPoses[i];
                int act = DrawThumbPoseRow(ent.DisplayName, ent.ThumbTex, "pose_ow:" + ent.FilePath, "pose_del:" + ent.FilePath);
                if (act == 1)
                {
                    PhotoStudioPoseRig.LoadPosePreset(guid, vis, _boundPhotoUi, ent, PhotoStudioPoseRig.ApplyPresetWithBaseAnim);
                }
                else if (act == 2)
                {
                    PhotoStudioPoseRig.OverwritePosePreset(guid, vis, _boundPhotoUi, ent);
                    break;
                }
                else if (act == 3)
                {
                    PhotoStudioPoseRig.DeletePosePreset(ent);
                    break;
                }
            }
        }

        private void DrawDuoPoseLibrary(ulong guidA, CharacterVisual visA)
        {
            PhotoStudioDuoPose.EnsureLoaded();
            ulong guidB = PhotoStudioDuoPose.ResolvePartnerGuid(guidA, visA);
            CharacterVisual visB = ResolveVisualByGuid(guidB);
            string partnerName = guidB != 0UL ? GetCharName(guidB) : T("duo_no_partner");

            // 同伴 B 配对与互换控制条
            GUILayout.BeginHorizontal();
            GUILayout.Label(T("duo_partner") + partnerName, _sSingleLine, GUILayout.Height(24f));
            if (GUILayout.Button(T("duo_cycle"), _sBtnSoft, GUILayout.Width(68f), GUILayout.Height(24f)))
                PhotoStudioDuoPose.CyclePartner(guidA, visA);
            GUILayout.Space(4f);
            if (GUILayout.Button(_duoSwapAB ? T("duo_swap_on") : T("duo_swap_off"),
                _duoSwapAB ? _sBtnAccent : _sBtn, GUILayout.Width(96f), GUILayout.Height(24f)))
                _duoSwapAB = !_duoSwapAB;
            GUILayout.EndHorizontal();

            // 双人绑定同步摆位开关 + 一键直达摆位页
            if (guidB != 0UL && guidB != guidA)
            {
                GUILayout.Space(4f);
                bool pairLinked = PhotoStudioPlacement.IsPairBound(guidA, guidB);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(pairLinked ? T("pair_duo_on") : T("pair_duo_off"),
                    pairLinked ? _sBtnAccent : _sBtn, GUILayout.Height(24f)))
                {
                    if (pairLinked) PhotoStudioPlacement.UnbindPair();
                    else PhotoStudioPlacement.BindPair(guidA, guidB);
                }
                GUILayout.Space(4f);
                if (GUILayout.Button(T("pair_goto_place"), _sBtnSoft, GUILayout.Width(72f), GUILayout.Height(24f)))
                {
                    if (!PhotoStudioPlacement.IsPairBound(guidA, guidB))
                        PhotoStudioPlacement.BindPair(guidA, guidB);
                    SwitchRail(1, 0);
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(4f);
            DuoPoseEntry dupDuo = PhotoStudioDuoPose.FindExistingByName(_duoNameInput);
            string duoSaveOwKey = dupDuo != null ? ("duo_save_ow:" + dupDuo.FilePath) : "";
            bool duoSaveOwArmed = !string.IsNullOrEmpty(duoSaveOwKey) && IsConfirmActive(duoSaveOwKey);

            GUILayout.BeginHorizontal();
            GUI.SetNextControlName("PPS_DuoName");
            _duoNameInput = GUILayout.TextField(_duoNameInput ?? "", 40, _sField, GUILayout.Height(27f));
            GUILayout.Space(5f);
            if (GUILayout.Button(duoSaveOwArmed ? T("confirm_overwrite") : T("duo_save"), _sBtnAccent, GUILayout.Width(72f), GUILayout.Height(27f)))
            {
                GUI.FocusControl(null);
                if (dupDuo != null && !duoSaveOwArmed)
                {
                    ArmConfirm(duoSaveOwKey);
                    PhotoStudioPoseRig.SetNotice(T("rig_msg_confirm_ow"));
                }
                else
                {
                    ClearConfirm();
                    bool ok = dupDuo != null
                        ? PhotoStudioDuoPose.OverwriteDuoPose(guidA, visA, guidB, visB, _boundPhotoUi, dupDuo)
                        : PhotoStudioDuoPose.SaveDuoPose(guidA, visA, guidB, visB, _boundPhotoUi, _duoNameInput);
                    if (ok) _duoNameInput = PhotoStudioDuoPose.SuggestNextName();
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(T("duo_copy_code"), _sBtnSoft, GUILayout.Height(25f)))
            {
                GUI.FocusControl(null);
                PhotoStudioDuoPose.CopyDuoToClipboard(guidA, visA, guidB, visB, _boundPhotoUi, _duoNameInput);
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("duo_import_code"), _sBtnSoft, GUILayout.Height(25f)))
            {
                GUI.FocusControl(null);
                PhotoStudioDuoPose.ImportDuoFromClipboard(guidA, visA, guidB, visB, _boundPhotoUi, PhotoStudioPoseRig.ApplyPresetWithBaseAnim);
            }
            GUILayout.Space(4f);
            if (GUILayout.Button(T("rig_open_dir"), _sBtn, GUILayout.Width(58f), GUILayout.Height(25f)))
            {
                try
                {
                    string d = PhotoStudioDuoPose.DuoDirectory;
                    if (!System.IO.Directory.Exists(d)) System.IO.Directory.CreateDirectory(d);
                    System.Diagnostics.Process.Start("explorer.exe", d);
                }
                catch { }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(5f);
            if (PhotoStudioDuoPose.SavedDuoPoses.Count == 0)
            {
                GUILayout.Label(T("duo_empty"), _sSub);
                return;
            }

            for (int i = 0; i < PhotoStudioDuoPose.SavedDuoPoses.Count; i++)
            {
                DuoPoseEntry ent = PhotoStudioDuoPose.SavedDuoPoses[i];
                int act = DrawThumbPoseRow(ent.DisplayName, ent.ThumbTex, "duo_ow:" + ent.FilePath, "duo_del:" + ent.FilePath);
                if (act == 1)
                {
                    PhotoStudioDuoPose.LoadDuoPose(guidA, visA, guidB, visB, _boundPhotoUi, ent, PhotoStudioPoseRig.ApplyPresetWithBaseAnim, _duoSwapAB);
                }
                else if (act == 2)
                {
                    PhotoStudioDuoPose.OverwriteDuoPose(guidA, visA, guidB, visB, _boundPhotoUi, ent);
                    break;
                }
                else if (act == 3)
                {
                    PhotoStudioDuoPose.DeleteDuoPose(ent);
                    break;
                }
            }
        }

        // 返回值：0=无操作, 1=套用, 2=确认覆盖, 3=确认删除（有缩略图时自动升级为 52x52 预览卡片行！）
        private int DrawThumbPoseRow(string title, Texture2D thumb, string owKey, string delKey)
        {
            float owW = PhotoStudioI18n.IsEn ? 62f : 44f;
            float delW = PhotoStudioI18n.IsEn ? 50f : 44f;
            float cfmW = PhotoStudioI18n.IsEn ? 62f : 64f;
            float cnlW = PhotoStudioI18n.IsEn ? 48f : 42f;
            bool owArmed = IsConfirmActive(owKey);
            bool delArmed = IsConfirmActive(delKey);
            bool hasThumb = (thumb != null);
            float rowH = hasThumb ? 52f : 26f;

            int result = 0;
            GUILayout.BeginHorizontal();
            if (hasThumb)
            {
                Rect tr = GUILayoutUtility.GetRect(52f, 52f, GUILayout.Width(52f), GUILayout.Height(52f));
                if (GUI.Button(tr, GUIContent.none, _stCard))
                {
                    GUI.FocusControl(null);
                    ClearConfirm();
                    result = 1;
                }
                if (Event.current != null && Event.current.type == EventType.Repaint)
                {
                    Color prev = GUI.color;
                    GUI.color = Color.white;
                    GUI.DrawTexture(new Rect(tr.x + 2f, tr.y + 2f, tr.width - 4f, tr.height - 4f), thumb, ScaleMode.ScaleAndCrop, false);
                    GUI.color = prev;
                }
                GUILayout.Space(5f);
            }

            if (GUILayout.Button(title, _sBtnSoft, GUILayout.Height(rowH)))
            {
                GUI.FocusControl(null);
                ClearConfirm();
                result = 1;
            }
            GUILayout.Space(4f);
            if (owArmed)
            {
                if (GUILayout.Button(T("confirm_overwrite"), _sBtnAccent, GUILayout.Width(cfmW), GUILayout.Height(rowH)))
                {
                    GUI.FocusControl(null);
                    ClearConfirm();
                    result = 2;
                }
                GUILayout.Space(3f);
                if (GUILayout.Button(T("cancel"), _sBtn, GUILayout.Width(cnlW), GUILayout.Height(rowH)))
                    ClearConfirm();
            }
            else if (delArmed)
            {
                if (GUILayout.Button(T("confirm_delete"), _sBtnAccent, GUILayout.Width(cfmW), GUILayout.Height(rowH)))
                {
                    GUI.FocusControl(null);
                    ClearConfirm();
                    result = 3;
                }
                GUILayout.Space(3f);
                if (GUILayout.Button(T("cancel"), _sBtn, GUILayout.Width(cnlW), GUILayout.Height(rowH)))
                    ClearConfirm();
            }
            else
            {
                if (GUILayout.Button(T("overwrite"), _sBtn, GUILayout.Width(owW), GUILayout.Height(rowH)))
                {
                    GUI.FocusControl(null);
                    ArmConfirm(owKey);
                }
                GUILayout.Space(3f);
                if (GUILayout.Button(T("delete"), _sBtn, GUILayout.Width(delW), GUILayout.Height(rowH)))
                {
                    GUI.FocusControl(null);
                    ArmConfirm(delKey);
                }
            }
            GUILayout.EndHorizontal();
            GUILayout.Space(4f);
            return result;
        }

        private void DrawNudgeSlider(string id, string label, ref float val, float min, float max, float defVal, string unit, int decimals, float step)
        {
            Rect box = GUILayoutUtility.GetRect(120f, 40f, GUILayout.ExpandWidth(true));
            const float btnW = 22f;
            const float btnGap = 3f;
            float rightControlsW = btnW * 2f + btnGap + 4f;
            float valW = 64f;

            GUI.Label(new Rect(box.x, box.y, box.width - valW - rightControlsW - 4f, 19f), label, _sLabel);

            string txt;
            if (unit == "°")
                txt = val.ToString("+0;-0;0", CultureInfo.InvariantCulture) + "°";
            else if (decimals == 0)
                txt = val.ToString("+0;-0;0", CultureInfo.InvariantCulture) + unit;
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

        private void DrawHueSlider(string id, string label, ref float hueDeg, float defHueDeg)
        {
            Rect box = GUILayoutUtility.GetRect(120f, 40f, GUILayout.ExpandWidth(true));
            GUI.Label(new Rect(box.x, box.y, box.width - 58f, 18f), label, _sLabel);
            string txt = Mathf.RoundToInt(hueDeg).ToString(CultureInfo.InvariantCulture) + "°";
            GUI.Label(new Rect(box.xMax - 56f, box.y, 56f, 18f), txt, _sVal);

            Rect track = new Rect(box.x + 2f, box.y + 23f, box.width - 4f, 9f);
            if (Event.current != null && Event.current.type == EventType.Repaint)
            {
                Color prev = GUI.color;
                GUI.color = new Color(0.05f, 0.08f, 0.12f, 0.85f);
                GUI.DrawTexture(new Rect(track.x - 1f, track.y - 1f, track.width + 2f, track.height + 2f), _tWhite);
                GUI.color = Color.white;
                if (PhotoStudioIcons.HueBar != null)
                    GUI.DrawTexture(track, PhotoStudioIcons.HueBar, ScaleMode.StretchToFill, false);
                GUI.color = prev;
            }

            Rect hit = new Rect(track.x - 6f, track.y - 7f, track.width + 12f, 23f);
            Event e = Event.current;
            bool dragging = (_activeSliderId == id);
            if (e != null)
            {
                if (e.type == EventType.MouseDown && e.button == 0 && hit.Contains(e.mousePosition))
                {
                    if (e.clickCount >= 2)
                    {
                        hueDeg = defHueDeg;
                        _activeSliderId = null;
                        e.Use();
                    }
                    else
                    {
                        _activeSliderId = id;
                        float nt = Mathf.Clamp01((e.mousePosition.x - track.x) / Mathf.Max(1f, track.width));
                        hueDeg = nt * 360f;
                        e.Use();
                    }
                }
                else if (dragging && e.type == EventType.MouseDrag && e.button == 0)
                {
                    float nt = Mathf.Clamp01((e.mousePosition.x - track.x) / Mathf.Max(1f, track.width));
                    hueDeg = nt * 360f;
                    e.Use();
                }
            }

            float cx = track.x + Mathf.Clamp01(hueDeg / 360f) * track.width;
            if (Event.current != null && Event.current.type == EventType.Repaint)
            {
                Color prev = GUI.color;
                GUI.color = Color.white;
                GUI.DrawTexture(new Rect(cx - 8f, track.y - 3.5f, 16f, 16f), _tGizmoDot ?? _tWhite);
                GUI.color = Color.HSVToRGB(Mathf.Repeat(hueDeg / 360f, 1f), 0.90f, 0.96f);
                GUI.DrawTexture(new Rect(cx - 5.5f, track.y - 1f, 11f, 11f), _tGizmoDot ?? _tWhite);
                GUI.color = prev;
            }
        }

        private void DrawSlider(string id, string label, ref float val, float min, float max, float defVal, string unit)
        {
            Rect box = GUILayoutUtility.GetRect(120f, 38f, GUILayout.ExpandWidth(true));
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
            else if (unit == "%")
                txt = Mathf.RoundToInt(val).ToString(CultureInfo.InvariantCulture) + "%";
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

        private static Texture2D MakeCornerRoundedTex(int sz, float rTL, float rTR, float rBL, float rBR, Color fill)
        {
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.ARGB32, false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.wrapMode = TextureWrapMode.Clamp;
            Color[] px = new Color[sz * sz];
            float half = sz * 0.5f;
            for (int y = 0; y < sz; y++)
            {
                float py = y + 0.5f;
                bool isTop = (py >= half);
                for (int x = 0; x < sz; x++)
                {
                    float pxC = x + 0.5f;
                    bool isLeft = (pxC < half);
                    float r = isTop ? (isLeft ? rTL : rTR) : (isLeft ? rBL : rBR);
                    float a = 1f;
                    if (r > 0.01f)
                    {
                        float cx = isLeft ? r : (sz - r);
                        float cy = isTop ? (sz - r) : r;
                        bool inCorner = (isLeft ? (pxC < r) : (pxC > sz - r))
                            && (isTop ? (py > sz - r) : (py < r));
                        if (inCorner)
                        {
                            float d = Vector2.Distance(new Vector2(pxC, py), new Vector2(cx, cy)) - r;
                            a = Mathf.Clamp01(0.5f - d);
                        }
                    }
                    Color c = fill;
                    c.a *= a;
                    px[y * sz + x] = c;
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            return tex;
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

        private static float DistPointToSeg2D(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float lenSq = ab.sqrMagnitude;
            if (lenSq < 0.0001f) return Vector2.Distance(p, a);
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / lenSq);
            return Vector2.Distance(p, a + ab * t);
        }

        private static bool PointInTriangle2D(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float d1 = (p.x - b.x) * (a.y - b.y) - (a.x - b.x) * (p.y - b.y);
            float d2 = (p.x - c.x) * (b.y - c.y) - (b.x - c.x) * (p.y - c.y);
            float d3 = (p.x - a.x) * (c.y - a.y) - (c.x - a.x) * (p.y - a.y);
            bool hasNeg = (d1 < 0f) || (d2 < 0f) || (d3 < 0f);
            bool hasPos = (d1 > 0f) || (d2 > 0f) || (d3 > 0f);
            return !(hasNeg && hasPos);
        }

        // 纤细矢量手掌锁指几何参数（逻辑坐标 220x108，内部 2x 440x216 超采样绘制，媲美 CSP 原生矢量图标）
        private static readonly Vector2[] HandFingerBase = new Vector2[]
        {
            new Vector2(87.5f, 74.0f), // 0 拇指
            new Vector2(92.5f, 51.0f), // 1 食指
            new Vector2(104.5f, 48.5f),// 2 中指
            new Vector2(116.0f, 50.5f),// 3 无名指
            new Vector2(126.5f, 56.0f) // 4 小指
        };
        private static readonly Vector2[] HandFingerTip = new Vector2[]
        {
            new Vector2(64.5f, 49.5f), // 0 拇指
            new Vector2(89.0f, 16.0f), // 1 食指
            new Vector2(104.5f, 9.5f), // 2 中指
            new Vector2(119.0f, 15.0f),// 3 无名指
            new Vector2(132.5f, 28.5f) // 4 小指
        };
        private static readonly float[] HandFingerRad = new float[] { 4.8f, 3.6f, 3.8f, 3.5f, 3.1f };

        private void InitHandLockTextures()
        {
            const int w = 440;
            const int h = 216;
            BuildSleekHandTextures(w, h, out _tHandPalm, out _tHandFingers);
            _tLockIcon = MakePadlockTex(26);
        }

        private void DrawHandLockVisual(CharPoseRigState rigSt, HandFingerState viewHand)
        {
            Rect card = GUILayoutUtility.GetRect(120f, 112f, GUILayout.ExpandWidth(true));
            GUI.Box(card, GUIContent.none, _stCard);

            const float texW = 220f;
            const float texH = 108f;
            Rect handRect = new Rect(card.center.x - texW * 0.5f, card.y + 3f, texW, texH);

            int lockedCount = 0;
            for (int f = 0; f < 5; f++) if (viewHand.Locked[f]) lockedCount++;

            // 鼠标悬停与点击命中检测（按细长指骨段距离判定，点击任意手指直接锁定/解锁！）
            Event e = Event.current;
            int hoveredFinger = -1;
            if (e != null && handRect.Contains(e.mousePosition))
            {
                Vector2 localM = e.mousePosition - new Vector2(handRect.x, handRect.y);
                float bestD = 9.5f;
                for (int f = 0; f < 5; f++)
                {
                    float d = DistPointToSeg2D(localM, HandFingerBase[f], HandFingerTip[f]) - HandFingerRad[f];
                    if (d < bestD)
                    {
                        bestD = d;
                        hoveredFinger = f;
                    }
                }
                if (e.type == EventType.MouseDown && e.button == 0 && hoveredFinger >= 0)
                {
                    bool next = !viewHand.Locked[hoveredFinger];
                    if (PhotoStudioPoseRig.HandEditSide == 0 || PhotoStudioPoseRig.HandEditSide == 2)
                        rigSt.LeftHand.Locked[hoveredFinger] = next;
                    if (PhotoStudioPoseRig.HandEditSide == 1 || PhotoStudioPoseRig.HandEditSide == 2)
                        rigSt.RightHand.Locked[hoveredFinger] = next;
                    e.Use();
                }
            }

            if (e != null && e.type == EventType.Repaint)
            {
                Color prevC = GUI.color;

                // 1) 超采样高清纤细手掌线条剪影底图
                if (_tHandPalm != null)
                {
                    GUI.color = Color.white;
                    GUI.DrawTexture(handRect, _tHandPalm, ScaleMode.StretchToFill, true);
                }

                // 2) 仅对悬停/锁定的独立手指叠亮柔和荧光填充与轮廓（零邻指串色！）
                if (_tHandFingers != null)
                {
                    for (int f = 0; f < 5; f++)
                    {
                        if (_tHandFingers[f] == null) continue;
                        bool locked = viewHand.Locked[f];
                        bool hov = (f == hoveredFinger);
                        if (!locked && !hov) continue;
                        if (locked)
                            GUI.color = hov ? new Color(1.00f, 0.86f, 0.44f, 1f) : new Color(0.98f, 0.78f, 0.30f, 0.98f);
                        else
                            GUI.color = new Color(0.42f, 0.82f, 1.00f, 0.92f);
                        GUI.DrawTexture(handRect, _tHandFingers[f], ScaleMode.StretchToFill, true);
                    }
                }

                // 3) 锁定指头上的精致迷你小挂锁徽标
                for (int f = 0; f < 5; f++)
                {
                    if (!viewHand.Locked[f] || _tLockIcon == null) continue;
                    Vector2 bPt = new Vector2(handRect.x + HandFingerBase[f].x, handRect.y + HandFingerBase[f].y);
                    Vector2 tPt = new Vector2(handRect.x + HandFingerTip[f].x, handRect.y + HandFingerTip[f].y);
                    Vector2 pos = Vector2.Lerp(bPt, tPt, 0.56f);
                    GUI.color = new Color(0.07f, 0.10f, 0.15f, 0.90f);
                    GUI.DrawTexture(new Rect(pos.x - 7.5f, pos.y - 7.5f, 15f, 15f), _tGizmoDot ?? _tWhite);
                    GUI.color = new Color(1.00f, 0.86f, 0.44f, 1f);
                    GUI.DrawTexture(new Rect(pos.x - 5.5f, pos.y - 5.5f, 11f, 11f), _tLockIcon);
                }

                GUI.color = prevC;
            }

            // 左上角极简标签 / 悬停时直接提示当前指名
            string cornerTxt = hoveredFinger >= 0 ? T("rig_f" + hoveredFinger) : T("rig_lock_sec");
            GUI.Label(new Rect(card.x + 8f, card.y + 4f, 88f, 18f), cornerTxt, hoveredFinger >= 0 ? _sLabel : _sSub);

            // 右上角：有锁定时出现一键「全部解锁」，无锁定时极简灰字提示
            if (lockedCount > 0)
            {
                if (GUI.Button(new Rect(card.xMax - 68f, card.y + 4f, 62f, 20f), T("rig_unlock_all"), _sBtn))
                {
                    for (int f = 0; f < 5; f++)
                    {
                        if (PhotoStudioPoseRig.HandEditSide == 0 || PhotoStudioPoseRig.HandEditSide == 2)
                            rigSt.LeftHand.Locked[f] = false;
                        if (PhotoStudioPoseRig.HandEditSide == 1 || PhotoStudioPoseRig.HandEditSide == 2)
                            rigSt.RightHand.Locked[f] = false;
                    }
                }
            }
            else
            {
                GUI.Label(new Rect(card.xMax - 108f, card.y + 4f, 100f, 18f), T("rig_lock_hint"), _sVal);
            }
        }

        private static float SMin2D(float a, float b, float k)
        {
            float h = Mathf.Clamp01(0.5f + 0.5f * (b - a) / k);
            return (b * (1f - h) + a * h) - k * h * (1f - h);
        }

        private static float SmoothStep01(float e0, float e1, float x)
        {
            float t = Mathf.Clamp01((x - e0) / (e1 - e0));
            return t * t * (3f - 2f * t);
        }

        private static float TaperCap2D(float px, float py, float ax, float ay, float bx, float by, float ra, float rb)
        {
            float abx = bx - ax, aby = by - ay;
            float len2 = abx * abx + aby * aby;
            float t = len2 > 1e-6f ? Mathf.Clamp01(((px - ax) * abx + (py - ay) * aby) / len2) : 0f;
            float cx = ax + abx * t, cy = ay + aby * t;
            float r = ra + (rb - ra) * t;
            return Mathf.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy)) - r;
        }

        private static float BezierTaper2D(float px, float py, float x0, float y0, float x1, float y1, float x2, float y2, float r0, float r2)
        {
            float best = 9999f;
            float prevX = x0, prevY = y0, prevR = r0;
            for (int i = 1; i <= 10; i++)
            {
                float t = i * 0.1f;
                float u = 1f - t;
                float nx = u * u * x0 + 2f * u * t * x1 + t * t * x2;
                float ny = u * u * y0 + 2f * u * t * y1 + t * t * y2;
                float nr = r0 + (r2 - r0) * t;
                float d = TaperCap2D(px, py, prevX, prevY, nx, ny, prevR, nr);
                if (d < best) best = d;
                prevX = nx; prevY = ny; prevR = nr;
            }
            return best;
        }

        private static float SdRoundedPoly2D(float px, float py, float[] vx, float[] vy, float rad)
        {
            int n = vx.Length;
            float d2 = 1e9f;
            float s = 1f;
            for (int i = 0, j = n - 1; i < n; j = i, i++)
            {
                float ex = vx[j] - vx[i], ey = vy[j] - vy[i];
                float wx = px - vx[i], wy = py - vy[i];
                float t = Mathf.Clamp01((wx * ex + wy * ey) / (ex * ex + ey * ey));
                float bx = wx - ex * t, by = wy - ey * t;
                float cand = bx * bx + by * by;
                if (cand < d2) d2 = cand;
                bool c1 = py >= vy[i];
                bool c2 = py < vy[j];
                bool c3 = ex * wy > ey * wx;
                if ((c1 && c2 && c3) || (!c1 && !c2 && !c3)) s = -s;
            }
            return s * Mathf.Sqrt(d2) - rad;
        }

        private static void BuildSleekHandTextures(int w, int h, out Texture2D baseTex, out Texture2D[] fingerTexes)
        {
            // 小指侧外缘流畅柔和贴合小指根，消除生硬骨节凸起
            float[] palmX = new float[] { 184f, 211f, 235f, 249f, 246f, 235f, 192f, 174f };
            float[] palmY = new float[] { 104f,  99f, 103f, 118f, 147f, 166f, 166f, 144f };

            Color[] basePx = new Color[w * h];
            Color[][] fPx = new Color[5][];
            for (int f = 0; f < 5; f++) fPx[f] = new Color[w * h];

            Color baseFill = new Color(0.28f, 0.42f, 0.56f, 0.22f);
            Color baseStroke = new Color(0.60f, 0.76f, 0.90f, 0.88f);

            for (int y = 0; y < h; y++)
            {
                float py = h - (y + 0.5f);
                float fade = py > 180f ? Mathf.Clamp01((212f - py) / 32f) : 1f;
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    float px = x + 0.5f;
                    float dPalmCore = SdRoundedPoly2D(px, py, palmX, palmY, 9f);
                    float dWrist = TaperCap2D(px, py, 214f, 164f, 214f, 224f, 23f, 21f);
                    float dPalm = SMin2D(dPalmCore, dWrist, 14f);

                    float d0 = BezierTaper2D(px, py, 175f, 148f, 146f, 128f, 129f, 99f, 11.2f, 6.2f);
                    float d1 = TaperCap2D(px, py, 185f, 102f, 178f, 32f, 7.6f, 5.4f);
                    float d2 = TaperCap2D(px, py, 209f,  97f, 209f, 19f, 7.8f, 5.6f);
                    float d3 = TaperCap2D(px, py, 232f, 101f, 238f, 30f, 7.5f, 5.3f);
                    float d4 = TaperCap2D(px, py, 253f, 112f, 265f, 57f, 6.6f, 4.7f);

                    float dF = Mathf.Min(d0, Mathf.Min(d1, Mathf.Min(d2, Mathf.Min(d3, d4))));
                    float dHand = SMin2D(dPalm, dF, 5.0f);

                    float inFill = Mathf.Clamp01(0.65f - dHand) * fade;
                    float onStroke = Mathf.Clamp01(1.55f - Mathf.Abs(dHand)) * fade;

                    if (inFill > 0.001f || onStroke > 0.001f)
                    {
                        float fa = baseFill.a * inFill;
                        float sa = baseStroke.a * onStroke;
                        float outA = sa + fa * (1f - sa);
                        if (outA > 0.001f)
                        {
                            float rr = (baseStroke.r * sa + baseFill.r * fa * (1f - sa)) / outA;
                            float gg = (baseStroke.g * sa + baseFill.g * fa * (1f - sa)) / outA;
                            float bb = (baseStroke.b * sa + baseFill.b * fa * (1f - sa)) / outA;
                            basePx[row + x] = new Color(rr, gg, bb, outA);
                        }

                        // 每根手指独立叠加遮罩（严格限定在自身 SDF 内，绝不串色到邻指！）
                        float df0 = d0, df1 = d1, df2 = d2, df3 = d3, df4 = d4;
                        for (int f = 0; f < 5; f++)
                        {
                            float df = (f == 0) ? df0 : (f == 1 ? df1 : (f == 2 ? df2 : (f == 3 ? df3 : df4)));
                            if (df > 2.6f) continue;
                            float own = Mathf.Clamp01(2.2f - df);
                            float abovePalm = SmoothStep01(-3.5f, 5.5f, dPalm - df);
                            float mask = own * abovePalm;
                            if (mask <= 0.001f) continue;
                            float hFill = 0.34f * inFill * mask;
                            float hStroke = 0.96f * onStroke * mask;
                            float ha = Mathf.Clamp01(hStroke + hFill * (1f - hStroke));
                            fPx[f][row + x] = new Color(1f, 1f, 1f, ha);
                        }
                    }
                }
            }

            baseTex = new Texture2D(w, h, TextureFormat.ARGB32, false);
            baseTex.hideFlags = HideFlags.HideAndDontSave;
            baseTex.wrapMode = TextureWrapMode.Clamp;
            baseTex.filterMode = FilterMode.Bilinear;
            baseTex.SetPixels(basePx);
            baseTex.Apply();

            fingerTexes = new Texture2D[5];
            for (int f = 0; f < 5; f++)
            {
                Texture2D ft = new Texture2D(w, h, TextureFormat.ARGB32, false);
                ft.hideFlags = HideFlags.HideAndDontSave;
                ft.wrapMode = TextureWrapMode.Clamp;
                ft.filterMode = FilterMode.Bilinear;
                ft.SetPixels(fPx[f]);
                ft.Apply();
                fingerTexes[f] = ft;
            }
        }

        private static Texture2D MakePadlockTex(int sz)
        {
            Texture2D tex = new Texture2D(sz, sz, TextureFormat.ARGB32, false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            Color[] px = new Color[sz * sz];
            float cx = sz * 0.5f;
            for (int y = 0; y < sz; y++)
            {
                float py = sz - (y + 0.5f);
                for (int x = 0; x < sz; x++)
                {
                    float pxX = x + 0.5f;
                    // 锁体：下部圆角矩形
                    float bx = Mathf.Abs(pxX - cx) - 4.2f;
                    float by = Mathf.Abs(py - 14.2f) - 3.6f;
                    float dBody = Mathf.Sqrt(Mathf.Max(bx, 0f) * Mathf.Max(bx, 0f) + Mathf.Max(by, 0f) * Mathf.Max(by, 0f)) - 1.2f;
                    // 锁环：上部 U 形半环
                    float shDx = pxX - cx;
                    float shDy = py - 8.2f;
                    float dRing = (py <= 9.6f)
                        ? (Mathf.Abs(Mathf.Sqrt(shDx * shDx + shDy * shDy) - 3.4f) - 1.05f)
                        : 99f;
                    float d = Mathf.Min(dBody, dRing);
                    float a = Mathf.Clamp01(0.65f - d);
                    // 锁芯小孔
                    float dHole = Vector2.Distance(new Vector2(pxX, py), new Vector2(cx, 14.3f)) - 1.15f;
                    if (dHole < 0.4f) a *= Mathf.Clamp01((dHole + 0.4f));
                    px[y * sz + x] = new Color(1f, 1f, 1f, a);
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            return tex;
        }

        private static Texture2D MakeHandTriangleTex(int w, int h)
        {
            Texture2D tex = new Texture2D(w, h, TextureFormat.ARGB32, false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            Color[] px = new Color[w * h];

            Vector2 vA = new Vector2(w * 0.14f, h * 0.18f);
            Vector2 vB = new Vector2(w * 0.86f, h * 0.18f);
            Vector2 vC = new Vector2(w * 0.50f, h * 0.80f);
            Vector2 mAB = (vA + vB) * 0.5f;
            Vector2 mAC = (vA + vC) * 0.5f;
            Vector2 mBC = (vB + vC) * 0.5f;

            Color fillCol = new Color(0.18f, 0.64f, 0.88f, 0.11f);
            Color gridCol = new Color(0.55f, 0.72f, 0.90f, 0.34f);
            Color edgeCol = new Color(0.68f, 0.84f, 0.98f, 0.88f);

            for (int y = 0; y < h; y++)
            {
                // Unity Texture2D y=0 为底边，翻转到 GUI 顶边坐标系 (py=0 在顶部)
                float py = h - (y + 0.5f);
                for (int x = 0; x < w; x++)
                {
                    float pxX = x + 0.5f;
                    Vector2 p = new Vector2(pxX, py);
                    Color outC = new Color(0f, 0f, 0f, 0f);

                    if (PointInTriangle2D(p, vA, vB, vC))
                        outC = fillCol;

                    float dGrid = Mathf.Min(DistPointToSeg2D(p, mAB, vC), DistPointToSeg2D(p, mAC, mBC));
                    float gA = Mathf.Clamp01(0.95f - dGrid);
                    if (gA > 0f)
                    {
                        float a = gridCol.a * gA;
                        outC = new Color(
                            Mathf.Lerp(outC.r, gridCol.r, a),
                            Mathf.Lerp(outC.g, gridCol.g, a),
                            Mathf.Lerp(outC.b, gridCol.b, a),
                            Mathf.Max(outC.a, a));
                    }

                    float dEdge = Mathf.Min(
                        DistPointToSeg2D(p, vA, vB),
                        Mathf.Min(DistPointToSeg2D(p, vB, vC), DistPointToSeg2D(p, vC, vA)));
                    float eA = Mathf.Clamp01(1.35f - dEdge);
                    if (eA > 0f)
                    {
                        float a = edgeCol.a * eA;
                        outC = new Color(
                            Mathf.Lerp(outC.r, edgeCol.r, eA),
                            Mathf.Lerp(outC.g, edgeCol.g, eA),
                            Mathf.Lerp(outC.b, edgeCol.b, eA),
                            Mathf.Max(outC.a, a));
                    }

                    px[y * w + x] = outC;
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
