// PhotoStudioCamera.cs —— v0.7.0 相机光学增强（自由 FOV、镜头倾斜 / 荷兰角、构图辅助线）
// 通过 Harmony Postfix 接管 HybridCamera.Update，不干扰游戏原生 FreeCamera 移动与旋转；退出相机模式立即无痕复原。
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ParaPhotoStudio
{
    public sealed class CameraBookmarkSlot
    {
        public bool Saved;
        public Vector3 LookTargetPos;
        public Quaternion LookTargetRot;
        public Vector3 ContainerPos;
        public Quaternion ContainerRot;
        public Vector3 CamLocalPos;
        public Quaternion CamLocalRot;
        public float Distance;
        public float TargetDistance;
        public float XAngleRatio;
        public float ExtraLookUpRatio;
        public bool FovOverride;
        public float TargetFov;
        public float RollDeg;
        public bool DofEnabled;
        public bool DofAutoTrack;
        public float DofManualFocus;
    }

    public static class PhotoStudioCamera
    {
        public static readonly CameraBookmarkSlot[] Bookmarks = new CameraBookmarkSlot[]
        {
            new CameraBookmarkSlot(),
            new CameraBookmarkSlot(),
            new CameraBookmarkSlot(),
            new CameraBookmarkSlot(),
            new CameraBookmarkSlot(),
            new CameraBookmarkSlot()
        };
        public static int ActiveBookmarkIdx = -1;

        public static bool FovOverride = false;
        public static float TargetFov = 45f;     // 15° ~ 95°（Unity 垂直视野角）
        public static float LastNativeFov = 45f; // 进入相机时的原版 FOV，用于滑块初始值与复位

        public static float RollDeg = 0f;        // -90° ~ +90°（镜头倾斜 / 荷兰角）
        public static int GuideMode = 0;         // 0 = 关闭, 1 = 三分线, 2 = 9:16 竖屏, 3 = 中心十字
        public static bool KeepSceneryVisible = false; // 相机模式内禁止建筑、围墙、树木等因镜头拉近而自动淡出消失

        public static string LastError = "";

        // 拍照模式内「房屋墙体与完整屋顶」控制（自动备份原始状态，退出相机 100% 无痕还原！）
        private static bool _hasSavedBuildingState = false;
        private static WallVisibilityState _origWallVis = WallVisibilityState.Camera;
        private static readonly Dictionary<ulong, int> _origLotLayers = new Dictionary<ulong, int>();
        private static readonly HashSet<MeshRenderer> _hiddenUndersides = new HashSet<MeshRenderer>();
        internal static bool NeedUndersideSync = false;
        public static bool FullRoofActive = false;

        private static Player GetPrimaryPlayer()
        {
            PlayerManager pm = PlayerManager.Instance;
            if (pm == null || pm.HybridPlayer1 == null) return null;
            return pm.HybridPlayer1.Player;
        }

        private static void EnsureBuildingStateSaved()
        {
            if (_hasSavedBuildingState) return;
            try
            {
                _origWallVis = PlayerManager.WallVisibility;
                _origLotLayers.Clear();
                Player player = GetPrimaryPlayer();
                LotManager lm = LotManager.Instance;
                if (player != null && lm != null && lm.Lots != null)
                {
                    for (int i = 0; i < lm.Lots.Count; i++)
                    {
                        AssetLot lot = lm.Lots[i];
                        if (lot == null || lot.LoadingFromImpostor || lot.ImpostorObject != null) continue;
                        _origLotLayers[lot.GUID] = player.GetLotLayer(lot.GUID);
                    }
                }
                _hasSavedBuildingState = true;
            }
            catch { }
        }

        public static int GetWallMode()
        {
            try { return (int)PlayerManager.WallVisibility; }
            catch { return 1; }
        }

        public static void SetWallMode(int mode)
        {
            try
            {
                EnsureBuildingStateSaved();
                int clamped = Mathf.Clamp(mode, 0, 2);
                bool wasFullRoof = FullRoofActive;
                PlayerManager.WallVisibility = (WallVisibilityState)clamped;
                BuildModeRefreshManager.IsWallVisibilityModeRefreshed = false;
                if (clamped < 2)
                {
                    FullRoofActive = false;
                    // 若之前处于「完整屋顶」层，点「收起墙/半切墙」顺手降一层离屋顶层，避免只留悬空屋顶
                    if (wasFullRoof) StepBuildingFloor(-1);
                }
                BuildModeRefreshManager.IsFloorLayerVisibilityRefreshed = false;
                NeedUndersideSync = true;
            }
            catch (Exception ex) { LastError = ex.Message; }
        }

        public static void StepBuildingFloor(int delta)
        {
            try
            {
                EnsureBuildingStateSaved();
                PlayerManager pm = PlayerManager.Instance;
                Player player = GetPrimaryPlayer();
                LotManager lm = LotManager.Instance;
                SegmentManager sm = SegmentManager.Instance;
                if (pm == null || player == null || lm == null || lm.Lots == null) return;

                player.CameraCurrentCharacterFollowTarget = 0UL;
                for (int i = 0; i < lm.Lots.Count; i++)
                {
                    AssetLot lot = lm.Lots[i];
                    if (lot == null || lot.LoadingFromImpostor || lot.ImpostorObject != null) continue;
                    if (sm != null)
                    {
                        List<SegmentObject> segs = sm.GetLotSegments(lot.GUID);
                        if (segs == null || segs.Count == 0) continue;
                    }
                    int cur = player.GetLotLayer(lot.GUID);
                    pm.SetPlayerCameraLayer(player, cur + delta, lot.GUID);
                }
                if (delta < 0) FullRoofActive = false;
                NeedUndersideSync = true;
                if (TerrainManager.Instance != null) TerrainManager.Instance.SetAllTerrain3DMeshesDirty();
            }
            catch (Exception ex) { LastError = ex.Message; }
        }

        public static void SetFullHouseWithRoof()
        {
            try
            {
                EnsureBuildingStateSaved();
                PlayerManager pm = PlayerManager.Instance;
                Player player = GetPrimaryPlayer();
                LotManager lm = LotManager.Instance;
                SegmentManager sm = SegmentManager.Instance;
                if (pm == null || player == null || lm == null || lm.Lots == null) return;

                PlayerManager.WallVisibility = WallVisibilityState.Full;
                BuildModeRefreshManager.IsWallVisibilityModeRefreshed = false;
                player.CameraCurrentCharacterFollowTarget = 0UL;
                for (int i = 0; i < lm.Lots.Count; i++)
                {
                    AssetLot lot = lm.Lots[i];
                    if (lot == null || lot.LoadingFromImpostor || lot.ImpostorObject != null) continue;
                    if (sm != null)
                    {
                        List<SegmentObject> segs = sm.GetLotSegments(lot.GUID);
                        if (segs == null || segs.Count == 0) continue;
                    }
                    // SetPlayerCameraLayer 内部会自动把 99 夹紧到该地块最高层+1（完整多楼层 + 屋顶！）
                    pm.SetPlayerCameraLayer(player, 99, lot.GUID);
                }
                FullRoofActive = true;
                NeedUndersideSync = true;
                if (TerrainManager.Instance != null) TerrainManager.Instance.SetAllTerrain3DMeshesDirty();
            }
            catch (Exception ex) { LastError = ex.Message; }
        }

        // 修复原版低机位仰拍时隐藏楼层天花板 UndersideRenderer 未禁用导致空中残留黑块的问题
        internal static void SyncHiddenCeilingUndersides()
        {
            if (!PhotoStudioPlugin.InPhotoMode) return;
            try
            {
                ZoneManager zm = ZoneManager.Instance;
                if (zm == null || zm.AllZones == null) return;
                int floorInvLayer = -1;
                if (UnityLayersManager.Instance != null)
                    floorInvLayer = UnityLayersManager.Instance.GameObjects.FloorInvisible;

                for (int i = 0; i < zm.AllZones.Count; i++)
                {
                    ZoneWallObject zw = zm.AllZones[i] as ZoneWallObject;
                    if (zw == null || zw.Platforms == null) continue;
                    for (int j = 0; j < zw.Platforms.Count; j++)
                    {
                        ZoneWallPlatformObject plat = zw.Platforms[j];
                        if (plat == null || plat.UndersideRenderer == null) continue;
                        MeshRenderer uMr = plat.UndersideRenderer.MeshRenderer;
                        if (uMr == null) continue;

                        bool topHidden = (plat.TopRenderer != null && plat.TopRenderer.MeshRenderer != null && !plat.TopRenderer.MeshRenderer.enabled);
                        bool layerHidden = (floorInvLayer >= 0 && uMr.gameObject.layer == floorInvLayer);
                        if (topHidden || layerHidden)
                        {
                            if (uMr.enabled)
                            {
                                uMr.enabled = false;
                                _hiddenUndersides.Add(uMr);
                            }
                        }
                        else if (_hiddenUndersides.Contains(uMr))
                        {
                            uMr.enabled = true;
                            _hiddenUndersides.Remove(uMr);
                        }
                    }
                }
            }
            catch { }
        }

        public static void RestoreBuildingVisibility()
        {
            FullRoofActive = false;
            if (_hiddenUndersides.Count > 0)
            {
                foreach (MeshRenderer mr in _hiddenUndersides)
                {
                    if (mr != null) { try { mr.enabled = true; } catch { } }
                }
                _hiddenUndersides.Clear();
            }
            if (!_hasSavedBuildingState) return;
            _hasSavedBuildingState = false;
            try
            {
                PlayerManager.WallVisibility = _origWallVis;
                BuildModeRefreshManager.IsWallVisibilityModeRefreshed = false;
                PlayerManager pm = PlayerManager.Instance;
                Player player = GetPrimaryPlayer();
                if (pm != null && player != null)
                {
                    foreach (var kv in _origLotLayers)
                        pm.SetPlayerCameraLayer(player, kv.Value, kv.Key);
                }
                _origLotLayers.Clear();
                if (TerrainManager.Instance != null) TerrainManager.Instance.SetAllTerrain3DMeshesDirty();
            }
            catch { _origLotLayers.Clear(); }
        }

        private static Camera _overriddenCam = null;

        public static void ResetToVanilla()
        {
            FovOverride = false;
            TargetFov = LastNativeFov > 5f ? LastNativeFov : 45f;
            try
            {
                Camera cam = _overriddenCam != null ? _overriddenCam : PhotoStudioPlugin.GetActiveCamera();
                if (cam != null && LastNativeFov > 5f)
                    cam.fieldOfView = LastNativeFov;
            }
            catch { }
            _overriddenCam = null;
            RollDeg = 0f;
            GuideMode = 0;
            LastError = "";
        }

        public static void ClearAllBookmarks()
        {
            for (int i = 0; i < Bookmarks.Length; i++)
                Bookmarks[i].Saved = false;
            ActiveBookmarkIdx = -1;
        }

        public static void ClearBookmark(int idx)
        {
            if (idx < 0 || idx >= Bookmarks.Length) return;
            Bookmarks[idx].Saved = false;
            if (ActiveBookmarkIdx == idx) ActiveBookmarkIdx = -1;
        }

        public static bool SaveBookmark(int idx)
        {
            if (idx < 0 || idx >= Bookmarks.Length) return false;
            try
            {
                PlayerManager pm = PlayerManager.Instance;
                HybridCameraFree fc = (pm != null && pm.HybridPlayer1 != null && pm.HybridPlayer1.HybridCamera != null)
                    ? pm.HybridPlayer1.HybridCamera.FreeCamera : null;
                if (fc == null || fc.LookTarget == null || fc.CameraContainer == null) return false;

                CameraBookmarkSlot slot = Bookmarks[idx];
                slot.LookTargetPos = fc.LookTarget.position;
                slot.LookTargetRot = fc.LookTarget.rotation;
                slot.ContainerPos = fc.CameraContainer.position;
                slot.ContainerRot = fc.CameraContainer.rotation;
                if (fc.CameraTransform != null)
                {
                    slot.CamLocalPos = fc.CameraTransform.localPosition;
                    slot.CamLocalRot = fc.CameraTransform.localRotation;
                }
                slot.Distance = fc.Distance;
                slot.TargetDistance = fc.TargetDistance;
                slot.XAngleRatio = fc.XAngleRatio;
                slot.ExtraLookUpRatio = fc.CurrentExtraLookUpRatio;
                slot.FovOverride = FovOverride;
                slot.TargetFov = TargetFov;
                slot.RollDeg = RollDeg;
                slot.DofEnabled = PhotoStudioPostFX.DofEnabled;
                slot.DofAutoTrack = PhotoStudioPostFX.DofAutoTrack;
                slot.DofManualFocus = PhotoStudioPostFX.DofManualFocus;
                slot.Saved = true;
                ActiveBookmarkIdx = idx;
                return true;
            }
            catch (Exception ex)
            {
                LastError = "SaveCam: " + ex.Message;
                return false;
            }
        }

        public static bool LoadBookmark(int idx)
        {
            if (idx < 0 || idx >= Bookmarks.Length || !Bookmarks[idx].Saved) return false;
            try
            {
                PlayerManager pm = PlayerManager.Instance;
                HybridPlayer hp = (pm != null) ? pm.HybridPlayer1 : null;
                HybridCameraFree fc = (hp != null && hp.HybridCamera != null) ? hp.HybridCamera.FreeCamera : null;
                if (fc == null || fc.LookTarget == null || fc.CameraContainer == null) return false;

                CameraBookmarkSlot slot = Bookmarks[idx];
                if (hp.Player != null)
                {
                    hp.Player.CameraCurrentCharacterFollowTarget = 0UL;
                    hp.Player.CameraDistance = slot.Distance;
                }
                fc.LookTarget.position = slot.LookTargetPos;
                fc.LookTarget.rotation = slot.LookTargetRot;
                fc.CameraContainer.position = slot.ContainerPos;
                fc.CameraContainer.rotation = slot.ContainerRot;
                if (fc.CameraTransform != null)
                {
                    fc.CameraTransform.localPosition = slot.CamLocalPos;
                    fc.CameraTransform.localRotation = slot.CamLocalRot;
                }
                fc.Distance = slot.Distance;
                fc.TargetDistance = slot.TargetDistance;
                fc.TargetDistanceSpeed = 0f;
                fc.XAngleRatio = slot.XAngleRatio;
                fc.CurrentExtraLookUpRatio = slot.ExtraLookUpRatio;

                FovOverride = slot.FovOverride;
                TargetFov = slot.TargetFov;
                RollDeg = slot.RollDeg;
                PhotoStudioPostFX.DofEnabled = slot.DofEnabled;
                PhotoStudioPostFX.DofAutoTrack = slot.DofAutoTrack;
                PhotoStudioPostFX.DofManualFocus = slot.DofManualFocus;
                ActiveBookmarkIdx = idx;
                return true;
            }
            catch (Exception ex)
            {
                LastError = "LoadCam: " + ex.Message;
                return false;
            }
        }

        public static void CaptureNativeFov(Camera cam)
        {
            NeedUndersideSync = true;
            if (cam != null && cam.fieldOfView > 5f && cam.fieldOfView < 140f)
            {
                LastNativeFov = cam.fieldOfView;
                if (!FovOverride) TargetFov = LastNativeFov;
            }
        }

        public static void ApplyToCamera(HybridCamera hc)
        {
            if (!PhotoStudioPlugin.InPhotoMode) return;
            if (hc == null || hc.Camera == null) return;

            try
            {
                Camera cam = hc.Camera;
                if (!FovOverride)
                {
                    if (_overriddenCam == cam && LastNativeFov > 5f)
                    {
                        cam.fieldOfView = LastNativeFov;
                        _overriddenCam = null;
                    }
                    LastNativeFov = cam.fieldOfView;
                    TargetFov = LastNativeFov;
                }
                else
                {
                    _overriddenCam = cam;
                    cam.fieldOfView = Mathf.Clamp(TargetFov, 15f, 95f);
                }

                if (Mathf.Abs(RollDeg) > 0.01f)
                {
                    Transform ct = cam.transform;
                    ct.rotation = ct.rotation * Quaternion.AngleAxis(Mathf.Clamp(RollDeg, -90f, 90f), Vector3.forward);
                }

                PhotoStudioBackdrop.UpdateBackdrop(true, cam);

                LastError = "";
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + ": " + ex.Message;
            }
        }

        public static void DrawCompositionGuides(Texture2D whiteTex)
        {
            if (GuideMode == 0 || whiteTex == null) return;
            if (!PhotoStudioPlugin.InPhotoMode) return;
            if (UIPhotoMode.TakingPicture) return;
            if (PhotoStudioPlugin.OfficialUiHidden) return;

            float w = Screen.width;
            float h = Screen.height;
            if (w <= 10f || h <= 10f) return;

            int prevDepth = GUI.depth;
            Color prevCol = GUI.color;
            GUI.depth = 50;

            Color lineCol = new Color(1f, 1f, 1f, 0.42f);
            Color shadeCol = new Color(0f, 0f, 0f, 0.48f);

            if (GuideMode == 1)
            {
                // 三分线（3x3 网格）
                GUI.color = lineCol;
                float x1 = Mathf.Round(w / 3f);
                float x2 = Mathf.Round(w * 2f / 3f);
                float y1 = Mathf.Round(h / 3f);
                float y2 = Mathf.Round(h * 2f / 3f);
                GUI.DrawTexture(new Rect(x1, 0f, 1f, h), whiteTex);
                GUI.DrawTexture(new Rect(x2, 0f, 1f, h), whiteTex);
                GUI.DrawTexture(new Rect(0f, y1, w, 1f), whiteTex);
                GUI.DrawTexture(new Rect(0f, y2, w, 1f), whiteTex);
            }
            else if (GuideMode == 2)
            {
                // 9:16 竖屏裁切参考框（两侧柔暗遮罩 + 居中细线框）
                float frameW = Mathf.Min(w, h * (9f / 16f));
                float sideW = Mathf.Max(0f, (w - frameW) * 0.5f);
                if (sideW > 1f)
                {
                    GUI.color = shadeCol;
                    GUI.DrawTexture(new Rect(0f, 0f, sideW, h), whiteTex);
                    GUI.DrawTexture(new Rect(w - sideW, 0f, sideW, h), whiteTex);
                }
                GUI.color = new Color(1f, 1f, 1f, 0.65f);
                GUI.DrawTexture(new Rect(Mathf.Round(sideW), 0f, 1f, h), whiteTex);
                GUI.DrawTexture(new Rect(Mathf.Round(w - sideW), 0f, 1f, h), whiteTex);
                // 竖屏内部淡淡三分线
                GUI.color = new Color(1f, 1f, 1f, 0.22f);
                GUI.DrawTexture(new Rect(Mathf.Round(sideW + frameW / 3f), 0f, 1f, h), whiteTex);
                GUI.DrawTexture(new Rect(Mathf.Round(sideW + frameW * 2f / 3f), 0f, 1f, h), whiteTex);
                GUI.DrawTexture(new Rect(sideW, Mathf.Round(h / 3f), frameW, 1f), whiteTex);
                GUI.DrawTexture(new Rect(sideW, Mathf.Round(h * 2f / 3f), frameW, 1f), whiteTex);
            }
            else if (GuideMode == 3)
            {
                // 中心对称十字
                GUI.color = lineCol;
                float cx = Mathf.Round(w * 0.5f);
                float cy = Mathf.Round(h * 0.5f);
                GUI.DrawTexture(new Rect(cx, 0f, 1f, h), whiteTex);
                GUI.DrawTexture(new Rect(0f, cy, w, 1f), whiteTex);
            }

            GUI.color = prevCol;
            GUI.depth = prevDepth;
        }
    }

    [HarmonyPatch(typeof(HybridCamera), "Update")]
    internal static class PpsHybridCameraPatch
    {
        private static void Postfix(HybridCamera __instance)
        {
            try { PhotoStudioCamera.ApplyToCamera(__instance); }
            catch { }
        }
    }

    // 相机模式内开启「防景物消失」时，阻止游戏镜头近距 BoxCast 把路边建筑、围墙、大树淡出隐身；
    // 退出相机模式或关闭开关后原版淡出系统立即无痕恢复。
    [HarmonyPatch(typeof(UpdateFreeCameraRaycast), "UpdateCameraObjectHiding")]
    internal static class PpsKeepSceneryVisiblePatch
    {
        private static bool Prefix()
        {
            return !(PhotoStudioPlugin.InPhotoMode && PhotoStudioCamera.KeepSceneryVisible);
        }
    }

    // 拍照模式内同步隐去被楼层/墙体模式藏起的天花板底面，彻底杜绝仰拍天空中悬空黑板！（仅在脏列表非空或刚切墙/楼层时执行，零每帧开销）
    [HarmonyPatch(typeof(UpdateDirtyPlatformVisibilities), "Update")]
    internal static class PpsHideHiddenCeilingUndersidePatch
    {
        private static void Prefix(out bool __state)
        {
            __state = PhotoStudioCamera.NeedUndersideSync;
            if (!__state && PhotoStudioPlugin.InPhotoMode)
            {
                try
                {
                    ZoneManager zm = ZoneManager.Instance;
                    if (zm != null && zm.DirtyVisibilities != null && zm.DirtyVisibilities.Count > 0)
                        __state = true;
                }
                catch { }
            }
        }

        private static void Postfix(bool __state)
        {
            if (!__state) return;
            PhotoStudioCamera.NeedUndersideSync = false;
            try { PhotoStudioCamera.SyncHiddenCeilingUndersides(); }
            catch { }
        }
    }
}
