// PhotoStudioLights.cs —— v0.3.2 2077 级真·4K 实时阴影影棚系统
// 核心突破（实测 Paralives 自定义 Shader Graphs/Skin 仅采样 _MAIN_LIGHT_SHADOWS，不支持 AdditionalLight 阴影）：
// 1) 主光默认采用「主天光」(引擎主方向光，100% 被皮肤/头发/衣服/墙面实时采样) + 4096 级高清软阴影 + 贴脸低 Bias；
// 2) 开启「室内真阴影（墙体/屋顶透光）」后，仅在拍照模式临时关闭建筑外壳（墙体/天花板/屋顶/踢脚线）的“投射阴影”，
//    保留建筑“接收阴影”且保留人物（鼻子/颧骨/下巴/发丝/身体）与家具（钢琴/吉他/床椅）的“投射阴影”！
//    => 即使在全封闭室内，主光也能 360° 穿过屋顶墙体，在角色脸上打出清晰的伦勃朗鼻影、发丝影、下巴影和墙面人影！
// 3) 轮廓光与补光采用紧凑低过曝聚光灯 (Spot) 做冷暖/霓虹撞色补边，退出拍照或关灯 100% 无痕还原所有建筑阴影与 URP 画质！
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace ParaPhotoStudio
{
    public sealed class StudioLightSlot
    {
        public string Name;
        public bool Enabled;
        public int LightMode;        // 0 = 点光源(Point), 1 = 聚光灯(Spot), 2 = 平行光(Directional), 3 = 主天光(4K真阴影核心!)
        public bool FollowCamera;    // false = 环绕角色(Orbit Para), true = 跟随镜头(Camera-mounted)
        public bool CastShadows;     // 是否投射实时软阴影
        public float ShadowStrength; // 阴影浓度 0 ~ 1
        public float AngleDeg;       // 水平环绕角 -180 ~ 180
        public float HeightOffset;   // 上下高度/仰角偏移 -1.2 ~ 2.0m
        public float Distance;       // 距离 0.3 ~ 5.0m
        public float Intensity;      // 影棚亮度 0 ~ 15
        public float Range;          // 照射范围 1 ~ 10m
        public float SpotAngle;      // 聚光张角 18 ~ 110°
        public Color Color;

        internal GameObject Go;
        internal Light LightComp;
        internal UniversalAdditionalLightData UrpData;
        internal GameObject GizmoGo;
        internal Material GizmoMat;
    }

    public static class PhotoStudioLights
    {
        public static float AmbientMultiplier = 1.0f;  // 0.04 ~ 1.60（压低环境光才能凸显阴影层次！）
        public static bool ShowGizmos = true;          // 2077 同款 3D 灯光道具球（Ctrl+H 与拍照自动隐身）
        public static bool MainLightPassWalls = true;  // 室内真阴影：临时让屋顶/墙体透光不遮挡主光，保留人物与家具真阴影！

        public static readonly StudioLightSlot[] Slots = new StudioLightSlot[]
        {
            new StudioLightSlot
            {
                Name = "主光",
                Enabled = false,
                LightMode = 3, // 默认「主天光」：唯一被 Paralives 皮肤/服装着色器 100% 采样的 4K 实时软阴影光源！
                FollowCamera = false,
                CastShadows = true,
                ShadowStrength = 0.92f,
                AngleDeg = 48f,
                HeightOffset = 0.85f,
                Distance = 1.50f,
                Intensity = 3.2f,
                Range = 4.5f,
                SpotAngle = 44f,
                Color = new Color(1.00f, 0.91f, 0.80f, 1f)
            },
            new StudioLightSlot
            {
                Name = "轮廓光",
                Enabled = false,
                LightMode = 1, // 后侧紧凑聚光灯：勾勒暗面边缘冷暖/霓虹色
                FollowCamera = false,
                CastShadows = false,
                ShadowStrength = 0.90f,
                AngleDeg = -135f,
                HeightOffset = 0.60f,
                Distance = 1.25f,
                Intensity = 3.6f,
                Range = 3.2f,
                SpotAngle = 38f,
                Color = new Color(0.38f, 0.76f, 1.00f, 1f)
            },
            new StudioLightSlot
            {
                Name = "补光",
                Enabled = false,
                LightMode = 1,
                FollowCamera = true,
                CastShadows = false,
                ShadowStrength = 0.70f,
                AngleDeg = -32f,
                HeightOffset = 0.15f,
                Distance = 1.45f,
                Intensity = 1.0f,
                Range = 3.6f,
                SpotAngle = 58f,
                Color = new Color(0.95f, 0.92f, 1.00f, 1f)
            }
        };

        public static readonly string[] LightModeNames = new string[] { "点光源", "聚光灯", "平行光", "主天光" };

        public static readonly string[] ColorPresetNames = new string[]
        {
            "自然白", "暖落日", "烛光金", "冷月光", "青色", "洋红"
        };

        public static readonly Color[] ColorPresets = new Color[]
        {
            new Color(1.00f, 0.97f, 0.92f, 1f),
            new Color(1.00f, 0.72f, 0.44f, 1f),
            new Color(1.00f, 0.82f, 0.54f, 1f),
            new Color(0.56f, 0.80f, 1.00f, 1f),
            new Color(0.28f, 0.88f, 1.00f, 1f),
            new Color(1.00f, 0.30f, 0.66f, 1f)
        };

        public static int SelectedSlot = 0;

        public static int ActivePointSpotCount = 0;
        public static bool MainSunOverrideActive = false;
        public static bool ShellBypassActive = false;
        public static int BypassedShellCount = 0;
        public static string LastError = "";

        // 固定影棚灯位：默认开启，换人摆位或旋转角色时灯光固定在房间空间内，绝不跟着新目标乱飞或乱转！
        public static bool LockLightAnchor = true;
        public static string LockedAnchorName = "";
        private static bool _hasLockedAnchor = false;
        private static Vector3 _lockedPos = Vector3.zero;
        private static Vector3 _lockedFwd = Vector3.forward;
        private static Vector3 _lockedRight = Vector3.right;

        private static bool _loggedDiagThisSession = false;
        private static Vector3 _cachedTargetPos = Vector3.zero;
        private static Vector3 _cachedFwd = Vector3.forward;
        private static Vector3 _cachedRight = Vector3.right;
        private static bool _hasCachedFrame = false;

        private static Light _savedSunLight = null;
        private static LightShadows _savedSunShadows = LightShadows.Soft;
        private static float _savedSunBias = 0.05f;
        private static float _savedSunNormalBias = 0.4f;
        private static bool _hasSavedSunState = false;

        // 建筑外壳（墙体/天花板/屋顶/踢脚线）原始阴影投射模式备份（退出拍照 100% 无痕还原！）
        private static readonly Dictionary<MeshRenderer, ShadowCastingMode> SavedShellShadows
            = new Dictionary<MeshRenderer, ShadowCastingMode>();
        private static readonly List<MeshRenderer> CachedShellRenderers = new List<MeshRenderer>();

        // URP 4K 主光软阴影与近景级联画质增强与还原
        private static UniversalRenderPipelineAsset _boostedUrp = null;
        private static int _origMainRes;
        private static float _origShadowDist;
        private static int _origCascadeCount;
        private static Vector3 _origCascade4Split;
        private static float _origCascadeBorder;
        private static float _origDepthBias;
        private static float _origNormalBias;
        private static object _origSoftShadows;
        private static object _origSoftQuality;
        private static bool _urpBoosted = false;

        private static readonly FieldInfo FiSoftShadows = typeof(UniversalRenderPipelineAsset).GetField("m_SoftShadowsSupported", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiSoftQuality = typeof(UniversalRenderPipelineAsset).GetField("m_SoftShadowQuality", BindingFlags.NonPublic | BindingFlags.Instance);

        private static UniversalAdditionalLightData _savedSunUld = null;
        private static SoftShadowQuality _origSunUldSoftQuality = SoftShadowQuality.UsePipelineSettings;
        private static bool _hasSavedSunUld = false;

        private static bool _hasSavedAmbient = false;
        private static AmbientMode _origAmbientMode;
        private static float _origAmbientIntensity = 1f;
        private static float _origReflectionIntensity = 1f;
        private static Color _origAmbientEquator;
        private static Color _origAmbientGround;

        public static void ResetSessionDiag()
        {
            _loggedDiagThisSession = false;
            LastError = "";
        }

        public static void ResetLightAnchor()
        {
            _hasLockedAnchor = false;
            LockedAnchorName = "";
        }

        public static void ReanchorToCurrentTarget(CharacterVisual focusVisual, Camera cam, string targetName)
        {
            Vector3 p, f, r;
            if (GetSubjectFrame(focusVisual, cam, out p, out f, out r))
            {
                _lockedPos = p;
                _lockedFwd = f;
                _lockedRight = r;
                _hasLockedAnchor = true;
                LockedAnchorName = targetName ?? "";
            }
        }

        private static void EnsureUrpMainShadowBoost()
        {
            if (_urpBoosted && _boostedUrp != null) return;
            try
            {
                UniversalRenderPipelineAsset urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
                if (urp == null) urp = QualitySettings.renderPipeline as UniversalRenderPipelineAsset;
                if (urp == null) return;

                _boostedUrp = urp;
                _origMainRes = urp.mainLightShadowmapResolution;
                _origShadowDist = urp.shadowDistance;
                _origCascadeCount = urp.shadowCascadeCount;
                _origCascade4Split = urp.cascade4Split;
                _origCascadeBorder = urp.cascadeBorder;
                _origDepthBias = urp.shadowDepthBias;
                _origNormalBias = urp.shadowNormalBias;
                _origSoftShadows = FiSoftShadows != null ? FiSoftShadows.GetValue(urp) : null;
                _origSoftQuality = FiSoftQuality != null ? FiSoftQuality.GetValue(urp) : null;

                // 影棚级近景阴影级联收紧：
                // dist=28m + 4级联 (Cascade 0 覆盖 0~6.16m，整个人物与前景独享同一张无缝 2048x2048 贴图，绝不出现级联分界横线！)
                // 同时按纹素尺寸缩放 shadowNormalBias=1.15f（≈3.2mm），消除低模腿部/手臂的三角面自阴影“接线感”！
                if (urp.mainLightShadowmapResolution < 4096) urp.mainLightShadowmapResolution = 4096;
                urp.shadowDistance = Mathf.Min(_origShadowDist > 1f ? _origShadowDist : 100f, 28f);
                urp.shadowCascadeCount = 4;
                urp.cascade4Split = new Vector3(0.22f, 0.45f, 0.72f);
                urp.cascadeBorder = 0.25f;
                urp.shadowDepthBias = 0.025f;
                urp.shadowNormalBias = 1.15f;
                if (FiSoftShadows != null) FiSoftShadows.SetValue(urp, true);
                if (FiSoftQuality != null) FiSoftQuality.SetValue(urp, SoftShadowQuality.High);

                _urpBoosted = true;
                PhotoStudioPlugin.LogBoth("[Lights] URP Studio Shadows boosted! res=" + _origMainRes + "->" + urp.mainLightShadowmapResolution
                    + " dist=" + _origShadowDist.ToString("0.0") + "->" + urp.shadowDistance.ToString("0.0")
                    + " cascades=" + _origCascadeCount + "->4 soft=" + _origSoftQuality + "->High");
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Lights] URP boost skipped: " + ex.Message);
            }
        }

        public static void RestoreUrpMainShadowBoost()
        {
            if (_hasSavedSunUld && _savedSunUld != null)
            {
                try { _savedSunUld.softShadowQuality = _origSunUldSoftQuality; } catch { }
            }
            _hasSavedSunUld = false;
            _savedSunUld = null;

            if (!_urpBoosted || _boostedUrp == null) return;
            try
            {
                _boostedUrp.mainLightShadowmapResolution = _origMainRes;
                _boostedUrp.shadowDistance = _origShadowDist;
                _boostedUrp.shadowCascadeCount = _origCascadeCount;
                _boostedUrp.cascade4Split = _origCascade4Split;
                _boostedUrp.cascadeBorder = _origCascadeBorder;
                _boostedUrp.shadowDepthBias = _origDepthBias;
                _boostedUrp.shadowNormalBias = _origNormalBias;
                if (FiSoftShadows != null && _origSoftShadows != null) FiSoftShadows.SetValue(_boostedUrp, _origSoftShadows);
                if (FiSoftQuality != null && _origSoftQuality != null) FiSoftQuality.SetValue(_boostedUrp, _origSoftQuality);
            }
            catch { }
            _urpBoosted = false;
            _boostedUrp = null;
        }

        private static void BoostSunLightSoftShadows(Light sunLight)
        {
            if (sunLight == null) return;
            try
            {
                UniversalAdditionalLightData uld = sunLight.GetComponent<UniversalAdditionalLightData>();
                if (uld != null)
                {
                    if (!_hasSavedSunUld || _savedSunUld != uld)
                    {
                        _savedSunUld = uld;
                        _origSunUldSoftQuality = uld.softShadowQuality;
                        _hasSavedSunUld = true;
                    }
                    uld.softShadowQuality = SoftShadowQuality.High;
                }
            }
            catch { }
        }

        // 选择性关闭「墙体/屋顶/天花板/踢脚线」的投射阴影（保留它们接收阴影，保留人物和家具投射阴影！）
        private static void UpdateBuildingShellShadowBypass(bool shouldBypass)
        {
            if (!shouldBypass)
            {
                if (ShellBypassActive) RestoreBuildingShellShadows();
                return;
            }

            try
            {
                if (!ShellBypassActive)
                {
                    SavedShellShadows.Clear();
                    CachedShellRenderers.Clear();

                    SegmentWallSectionRenderer[] walls = UnityEngine.Object.FindObjectsByType<SegmentWallSectionRenderer>(FindObjectsSortMode.None);
                    for (int i = 0; i < walls.Length; i++)
                        CollectShellRenderer(walls[i] != null ? walls[i].MeshRenderer : null);

                    ZoneWallPlatformRenderer[] zones = UnityEngine.Object.FindObjectsByType<ZoneWallPlatformRenderer>(FindObjectsSortMode.None);
                    for (int i = 0; i < zones.Length; i++)
                        CollectShellRenderer(zones[i] != null ? zones[i].MeshRenderer : null);

                    MoldingObjectRenderer[] moldings = UnityEngine.Object.FindObjectsByType<MoldingObjectRenderer>(FindObjectsSortMode.None);
                    for (int i = 0; i < moldings.Length; i++)
                        CollectShellRenderer(moldings[i] != null ? moldings[i].MeshRenderer : null);

                    ShellBypassActive = true;
                    BypassedShellCount = CachedShellRenderers.Count;
                    PhotoStudioPlugin.LogBoth("[Lights] Indoor Studio Shadow Bypass ON! walls/ceilings bypassed=" + BypassedShellCount + " (characters & furniture keep casting shadows!)");
                }

                // 每帧保持关闭，防止游戏切换墙体可见性时重新写回
                for (int i = 0; i < CachedShellRenderers.Count; i++)
                {
                    MeshRenderer mr = CachedShellRenderers[i];
                    if (mr != null && mr.shadowCastingMode != ShadowCastingMode.Off)
                        mr.shadowCastingMode = ShadowCastingMode.Off;
                }
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Lights] ShellShadowBypass err: " + ex.Message);
            }
        }

        private static void CollectShellRenderer(MeshRenderer mr)
        {
            if (mr == null) return;
            if (SavedShellShadows.ContainsKey(mr)) return;
            SavedShellShadows[mr] = mr.shadowCastingMode;
            CachedShellRenderers.Add(mr);
            mr.shadowCastingMode = ShadowCastingMode.Off;
        }

        public static void RestoreBuildingShellShadows()
        {
            if (SavedShellShadows.Count > 0)
            {
                foreach (var kv in SavedShellShadows)
                {
                    if (kv.Key != null)
                    {
                        try { kv.Key.shadowCastingMode = kv.Value; } catch { }
                    }
                }
                SavedShellShadows.Clear();
            }
            CachedShellRenderers.Clear();
            ShellBypassActive = false;
            BypassedShellCount = 0;
        }

        public static void ApplyPreset(int idx)
        {
            // 0 = 伦勃朗, 1 = 落日暖调, 2 = 暗调青金, 3 = 冷绿逆光, 4 = 重置还原, 5 = 赛博霓虹
            if (idx == 4)
            {
                for (int i = 0; i < Slots.Length; i++) Slots[i].Enabled = false;
                AmbientMultiplier = 1.0f;
                RestoreAmbientSettingsIfNeeded();
                RestoreSunStateIfNeeded();
                RestoreBuildingShellShadows();
                RestoreUrpMainShadowBoost();
                PhotoStudioPostFX.ApplyGradePreset(4);
                PhotoStudioPlugin.LogBoth("[Lights] All lights & PostFX reset.");
                return;
            }

            if (idx == 0)
            {
                // 伦勃朗：保留通透室内层次 0.78x + 42° 侧高暖白软阴影主光 + 后侧冷蓝轮廓高光
                AmbientMultiplier = 0.78f;
                SetSlot(0, true, 3, false, true, 0.85f, 42f, 0.88f, 1.50f, 3.2f, 4.5f, 44f, new Color(1.00f, 0.94f, 0.86f, 1f));
                SetSlot(1, true, 1, false, false, 0.80f, -135f, 0.65f, 1.25f, 2.4f, 3.2f, 44f, new Color(0.62f, 0.84f, 1.00f, 1f));
                SetSlot(2, false, 1, true, false, 0.70f, -32f, 0.15f, 1.50f, 0.8f, 3.6f, 58f, new Color(0.96f, 0.94f, 1.00f, 1f));
                PhotoStudioPostFX.ApplyGradePreset(0);
            }
            else if (idx == 1)
            {
                // 落日暖调：0.68x 保留暗部细节 + 58° 暖金夕阳主光 + 柔和暖金轮廓边
                AmbientMultiplier = 0.68f;
                SetSlot(0, true, 3, false, true, 0.88f, 58f, 0.52f, 1.55f, 3.6f, 4.8f, 46f, new Color(1.00f, 0.78f, 0.52f, 1f));
                SetSlot(1, true, 1, false, false, 0.80f, -140f, 0.55f, 1.35f, 2.2f, 3.5f, 44f, new Color(1.00f, 0.74f, 0.46f, 1f));
                SetSlot(2, false, 1, false, false, 0.70f, -60f, 0.10f, 1.50f, 0.7f, 3.5f, 55f, new Color(1.00f, 0.86f, 0.70f, 1f));
                PhotoStudioPostFX.ApplyGradePreset(1);
            }
            else if (idx == 2)
            {
                // 暗调青金：0.62x 暗调不闷 + 54° 琥珀侧主光 + 青绿高光轮廓边
                AmbientMultiplier = 0.62f;
                SetSlot(0, true, 3, false, true, 0.88f, 54f, 0.65f, 1.45f, 3.4f, 4.2f, 44f, new Color(1.00f, 0.86f, 0.64f, 1f));
                SetSlot(1, true, 1, false, false, 0.80f, -132f, 0.52f, 1.30f, 2.2f, 3.4f, 44f, new Color(0.38f, 0.76f, 0.78f, 1f));
                SetSlot(2, false, 1, true, false, 0.65f, 0f, 0.10f, 1.40f, 0.6f, 3.5f, 55f, new Color(1.00f, 0.88f, 0.78f, 1f));
                PhotoStudioPostFX.ApplyGradePreset(2);
            }
            else if (idx == 3)
            {
                // 冷绿逆光：0.58x 低调通透 + 125° 侧后暖金逆光主光 + 柔和青绿正面微补光（防脸全黑）
                AmbientMultiplier = 0.58f;
                SetSlot(0, true, 3, false, true, 0.90f, 125f, 0.86f, 1.45f, 3.8f, 4.5f, 46f, new Color(1.00f, 0.92f, 0.74f, 1f));
                SetSlot(1, true, 1, false, false, 0.80f, -45f, 0.45f, 1.35f, 2.0f, 3.6f, 52f, new Color(0.46f, 0.78f, 0.68f, 1f));
                SetSlot(2, false, 1, true, false, 0.65f, 0f, 0.15f, 1.45f, 0.6f, 3.5f, 55f, new Color(0.96f, 0.92f, 1.00f, 1f));
                PhotoStudioPostFX.ApplyGradePreset(3);
            }
            else if (idx == 5)
            {
                // 赛博霓虹：0.62x 暗调 + 左侧青蓝主光 + 右侧洋红轮廓光
                AmbientMultiplier = 0.62f;
                SetSlot(0, true, 3, false, true, 0.86f, -56f, 0.60f, 1.40f, 3.2f, 4.2f, 46f, new Color(0.40f, 0.90f, 1.00f, 1f));
                SetSlot(1, true, 1, false, false, 0.80f, 82f, 0.45f, 1.25f, 2.8f, 3.4f, 46f, new Color(1.00f, 0.40f, 0.74f, 1f));
                SetSlot(2, false, 1, true, false, 0.65f, 0f, 0.15f, 1.45f, 0.6f, 3.6f, 55f, new Color(0.96f, 0.90f, 1.00f, 1f));
                PhotoStudioPostFX.ApplyGradePreset(5);
            }

            _loggedDiagThisSession = false;
            PhotoStudioPlugin.LogBoth("[Lights] Applied preset #" + idx + " (Ambient=" + AmbientMultiplier.ToString("0.00") + ")");
        }

        private static void SetSlot(int i, bool on, int mode, bool followCam, bool castShadows, float shadowStr,
            float ang, float h, float dist, float inten, float range, float spotAng, Color col)
        {
            StudioLightSlot s = Slots[i];
            s.Enabled = on;
            s.LightMode = mode;
            s.FollowCamera = followCam;
            s.CastShadows = castShadows;
            s.ShadowStrength = shadowStr;
            s.AngleDeg = ang;
            s.HeightOffset = h;
            s.Distance = dist;
            s.Intensity = inten;
            s.Range = range;
            s.SpotAngle = spotAng;
            s.Color = col;
        }

        public static void UpdateLights(bool photoModeActive, CharacterVisual focusVisual)
        {
            if (!photoModeActive)
            {
                MainSunOverrideActive = false;
                ActivePointSpotCount = 0;
                DestroyAllLights();
                return;
            }

            try
            {
                EnsureUrpMainShadowBoost();

                Camera cam = PhotoStudioPlugin.GetActiveCamera();
                Vector3 targetPos;
                Vector3 refForward;
                Vector3 refRight;

                if (LockLightAnchor && _hasLockedAnchor)
                {
                    targetPos = _lockedPos;
                    refForward = _lockedFwd;
                    refRight = _lockedRight;
                }
                else
                {
                    if (!GetSubjectFrame(focusVisual, cam, out targetPos, out refForward, out refRight))
                    {
                        _hasCachedFrame = false;
                        ActivePointSpotCount = 0;
                        MainSunOverrideActive = false;
                        HideAllLights();
                        UpdateBuildingShellShadowBypass(false);
                        return;
                    }
                    if (LockLightAnchor && focusVisual != null)
                    {
                        _lockedPos = targetPos;
                        _lockedFwd = refForward;
                        _lockedRight = refRight;
                        _hasLockedAnchor = true;
                        LockedAnchorName = PhotoStudioPlugin.CurrentFocusName ?? "";
                    }
                }

                _cachedTargetPos = targetPos;
                _cachedFwd = refForward;
                _cachedRight = refRight;
                _hasCachedFrame = true;

                bool showGizmosNow = ShowGizmos && PhotoStudioPlugin.PanelVisible && !UIPhotoMode.TakingPicture;
                int extraActive = 0;
                bool anyEnabled = false;
                bool needShellBypass = false;

                for (int i = 0; i < Slots.Length; i++)
                {
                    StudioLightSlot s = Slots[i];
                    if (!s.Enabled || s.Intensity <= 0.001f)
                    {
                        if (s.Go != null && s.Go.activeSelf) s.Go.SetActive(false);
                        if (s.GizmoGo != null && s.GizmoGo.activeSelf) s.GizmoGo.SetActive(false);
                        continue;
                    }

                    anyEnabled = true;

                    Vector3 lightPos;
                    Vector3 aimPos;
                    ComputeSlotPose(s, cam, targetPos, refForward, refRight, out lightPos, out aimPos);

                    if (s.LightMode == 3)
                    {
                        if (s.Go != null && s.Go.activeSelf) s.Go.SetActive(false);
                        if (s.CastShadows && MainLightPassWalls) needShellBypass = true;
                        UpdateGizmo(s, i, showGizmosNow, lightPos);
                        continue;
                    }

                    extraActive++;
                    EnsureLightObject(s, i);
                    if (!s.Go.activeSelf) s.Go.SetActive(true);

                    s.Go.transform.position = lightPos;
                    Vector3 lookDir = aimPos - lightPos;
                    if (lookDir.sqrMagnitude > 0.0001f)
                        s.Go.transform.rotation = Quaternion.LookRotation(lookDir.normalized, Vector3.up);

                    Light l = s.LightComp;
                    if (s.LightMode == 2)
                    {
                        l.type = LightType.Directional;
                        l.intensity = Mathf.Clamp(s.Intensity * 0.35f, 0f, 6f);
                    }
                    else if (s.LightMode == 1)
                    {
                        l.type = LightType.Spot;
                        l.intensity = s.Intensity;
                        l.spotAngle = s.SpotAngle;
                        l.innerSpotAngle = s.SpotAngle * 0.22f;
                    }
                    else
                    {
                        l.type = LightType.Point;
                        l.intensity = s.Intensity;
                    }

                    l.color = s.Color;
                    l.range = s.Range;
                    l.shadows = LightShadows.None;
                    l.cullingMask = -1 & ~32768;

                    if (s.UrpData != null)
                        s.UrpData.renderingLayers = 0xFFFFFFFFu;

                    UpdateGizmo(s, i, showGizmosNow, lightPos);
                }

                UpdateBuildingShellShadowBypass(needShellBypass);
                ActivePointSpotCount = extraActive;
                ApplyMainSunOverride();

                if (anyEnabled && !_loggedDiagThisSession)
                {
                    _loggedDiagThisSession = true;
                    LogDiagnostics(cam, focusVisual, targetPos);
                }
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + ": " + ex.Message;
                PhotoStudioPlugin.LogBoth("[Lights][ERR] " + ex);
            }
        }

        private static void RestoreSunStateIfNeeded()
        {
            if (_hasSavedSunState && _savedSunLight != null)
            {
                try
                {
                    _savedSunLight.shadows = _savedSunShadows;
                    _savedSunLight.shadowBias = _savedSunBias;
                    _savedSunLight.shadowNormalBias = _savedSunNormalBias;
                }
                catch { }
            }
            _hasSavedSunState = false;
            _savedSunLight = null;
        }

        public static void ApplyMainSunOverride()
        {
            if (!PhotoStudioPlugin.InPhotoMode)
            {
                MainSunOverrideActive = false;
                RestoreSunStateIfNeeded();
                return;
            }

            StudioLightSlot sunSlot = null;
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].Enabled && Slots[i].LightMode == 3)
                {
                    sunSlot = Slots[i];
                    break;
                }
            }

            bool dimOnly = (sunSlot == null) && (Mathf.Abs(AmbientMultiplier - 1.0f) > 0.01f);

            try
            {
                AstronomyManager am = AstronomyManager.Instance;
                if (am == null || am.StarVisuals == null || am.StarVisuals.Count == 0)
                {
                    MainSunOverrideActive = false;
                    return;
                }

                StarVisual primary = null;
                for (int i = 0; i < am.StarVisuals.Count; i++)
                {
                    StarVisual sv = am.StarVisuals[i];
                    if (sv == null || sv.Light == null) continue;
                    if (sv.StarData != null && !sv.StarData.ProjectLightAtNightOnly)
                    {
                        primary = sv;
                        break;
                    }
                    if (primary == null) primary = sv;
                }

                if (primary == null || primary.Light == null)
                {
                    MainSunOverrideActive = false;
                    return;
                }

                if (sunSlot == null && !dimOnly)
                {
                    MainSunOverrideActive = false;
                    RestoreSunStateIfNeeded();
                    BoostSunLightSoftShadows(primary.Light);
                    return;
                }

                if (sunSlot != null)
                {
                    if (!_hasSavedSunState || _savedSunLight != primary.Light)
                    {
                        _savedSunLight = primary.Light;
                        _savedSunShadows = primary.Light.shadows;
                        _savedSunBias = primary.Light.shadowBias;
                        _savedSunNormalBias = primary.Light.shadowNormalBias;
                        _hasSavedSunState = true;
                    }

                    if (sunSlot.CastShadows)
                    {
                        EnsureUrpMainShadowBoost();
                        BoostSunLightSoftShadows(primary.Light);
                    }

                    Camera cam = PhotoStudioPlugin.GetActiveCamera();
                    Vector3 targetPos = _hasCachedFrame ? _cachedTargetPos : Vector3.zero;
                    Vector3 fwd = _hasCachedFrame ? _cachedFwd : Vector3.forward;
                    Vector3 right = _hasCachedFrame ? _cachedRight : Vector3.right;

                    Vector3 lightPos;
                    Vector3 aimPos;
                    ComputeSlotPose(sunSlot, cam, targetPos, fwd, right, out lightPos, out aimPos);
                    Vector3 dir = (aimPos - lightPos);
                    if (dir.sqrMagnitude < 0.0001f) dir = new Vector3(0.4f, -0.6f, 0.5f);
                    dir.Normalize();

                    Transform lt = primary.LightTransform != null ? primary.LightTransform : primary.Light.transform;
                    lt.rotation = Quaternion.LookRotation(dir, Vector3.up);

                    primary.Light.enabled = true;
                    primary.Light.color = sunSlot.Color;
                    // 0 ~ 15 滑块映射到 0 ~ 6.75 方向光（3.2 -> 1.44 精准不爆白！）
                    primary.Light.intensity = Mathf.Clamp(sunSlot.Intensity * 0.45f, 0f, 6.75f);
                    primary.Light.shadows = sunSlot.CastShadows ? LightShadows.Soft : LightShadows.None;
                    primary.Light.shadowStrength = sunSlot.CastShadows ? Mathf.Clamp01(sunSlot.ShadowStrength) : 0f;
                    primary.Light.shadowBias = 0.025f;
                    primary.Light.shadowNormalBias = 1.15f;
                    UpdateStarOrbit.MainLightDirection = lt.forward;

                    // 同步给游戏主光屏幕角度变量（兼容 Paralives 卡通材质高光）
                    try
                    {
                        if (cam != null)
                        {
                            Vector3 camSpaceDir = cam.transform.InverseTransformDirection(-lt.forward);
                            float sunAngle = Vector2.SignedAngle(Vector2.up, new Vector2(camSpaceDir.x, camSpaceDir.y).normalized);
                            Shader.SetGlobalFloat("_ScreenAngleOfSunInDegrees", sunAngle);
                        }
                    }
                    catch { }

                    for (int i = 0; i < am.StarVisuals.Count; i++)
                    {
                        StarVisual other = am.StarVisuals[i];
                        if (other != null && other != primary && other.Light != null)
                            other.Light.intensity = 0f;
                    }

                    MainSunOverrideActive = true;
                }
                else if (dimOnly)
                {
                    RestoreSunStateIfNeeded();
                    BoostSunLightSoftShadows(primary.Light);
                    float k = Mathf.Clamp(AmbientMultiplier, 0.04f, 1.6f);
                    float sunK = k < 1f ? (k * k * 0.5f) : k;
                    for (int i = 0; i < am.StarVisuals.Count; i++)
                    {
                        StarVisual sv = am.StarVisuals[i];
                        if (sv != null && sv.Light != null)
                            sv.Light.intensity *= sunK;
                    }
                    MainSunOverrideActive = false;
                }
            }
            catch (Exception ex)
            {
                LastError = "SunOverride: " + ex.Message;
            }
        }

        public static void RestoreAmbientSettingsIfNeeded()
        {
            if (!_hasSavedAmbient) return;
            try
            {
                RenderSettings.ambientMode = _origAmbientMode;
                RenderSettings.ambientIntensity = _origAmbientIntensity;
                RenderSettings.reflectionIntensity = _origReflectionIntensity;
                RenderSettings.ambientEquatorColor = _origAmbientEquator;
                RenderSettings.ambientGroundColor = _origAmbientGround;
            }
            catch { }
            _hasSavedAmbient = false;
        }

        public static void ApplyAmbientOverride()
        {
            if (!PhotoStudioPlugin.InPhotoMode || Mathf.Abs(AmbientMultiplier - 1.0f) <= 0.01f)
            {
                RestoreAmbientSettingsIfNeeded();
                return;
            }

            try
            {
                if (!_hasSavedAmbient)
                {
                    _origAmbientMode = RenderSettings.ambientMode;
                    _origAmbientIntensity = RenderSettings.ambientIntensity;
                    _origReflectionIntensity = RenderSettings.reflectionIntensity;
                    _origAmbientEquator = RenderSettings.ambientEquatorColor;
                    _origAmbientGround = RenderSettings.ambientGroundColor;
                    _hasSavedAmbient = true;
                }

                // 线性平滑压暗：只缩放环境漫反射颜色，保留原版环境反射 (reflectionIntensity >= 1.0) 让暗调依然通透有高光反光不发闷！
                float k = Mathf.Clamp(AmbientMultiplier, 0f, 1.60f);
                Color c = RenderSettings.ambientSkyColor;
                Color scaled = new Color(c.r * k, c.g * k, c.b * k, c.a);
                if (k < 0.25f)
                    RenderSettings.ambientMode = AmbientMode.Flat;
                else
                    RenderSettings.ambientMode = _origAmbientMode;
                RenderSettings.ambientSkyColor = scaled;
                RenderSettings.ambientEquatorColor = scaled;
                RenderSettings.ambientGroundColor = scaled;
                RenderSettings.ambientLight = scaled;
                RenderSettings.ambientIntensity = _origAmbientIntensity;
                RenderSettings.reflectionIntensity = Mathf.Max(_origReflectionIntensity, 1.05f);
            }
            catch { }
        }

        private static void ComputeSlotPose(StudioLightSlot s, Camera cam, Vector3 targetPos, Vector3 refFwd, Vector3 refRight,
            out Vector3 lightPos, out Vector3 aimPos)
        {
            if (s.FollowCamera && cam != null)
            {
                Transform ct = cam.transform;
                Vector3 cFwd = ct.forward;
                Vector3 cRight = ct.right;
                Vector3 cUp = ct.up;

                aimPos = ct.position + cFwd * Mathf.Max(1.2f, s.Distance);
                float rad = s.AngleDeg * Mathf.Deg2Rad;
                Vector3 offset = (-cFwd * (Mathf.Cos(rad) * 0.35f) + cRight * (Mathf.Sin(rad) * s.Distance * 0.75f) + cUp * s.HeightOffset);
                lightPos = ct.position + cFwd * 0.35f + offset;
                return;
            }

            aimPos = targetPos;
            float aRad = s.AngleDeg * Mathf.Deg2Rad;
            Vector3 horizDir = (refFwd * Mathf.Cos(aRad) + refRight * Mathf.Sin(aRad)).normalized;
            lightPos = targetPos + horizDir * s.Distance + Vector3.up * s.HeightOffset;
        }

        private static void UpdateGizmo(StudioLightSlot s, int idx, bool show, Vector3 pos)
        {
            if (!show)
            {
                if (s.GizmoGo != null && s.GizmoGo.activeSelf) s.GizmoGo.SetActive(false);
                return;
            }
            if (s.GizmoGo == null)
            {
                GameObject g = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                g.name = "__PPS_LightGizmo_" + idx;
                Component col = g.GetComponent("Collider");
                if (col != null) UnityEngine.Object.Destroy(col);
                g.transform.localScale = new Vector3(0.085f, 0.085f, 0.085f);
                Renderer r = g.GetComponent<Renderer>();
                if (r != null)
                {
                    Shader sh = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Shader Graphs/WhiteUnlit") ?? Shader.Find("Unlit/Color") ?? Shader.Find("Sprites/Default");
                    if (sh != null)
                    {
                        s.GizmoMat = new Material(sh);
                        r.sharedMaterial = s.GizmoMat;
                    }
                    r.shadowCastingMode = ShadowCastingMode.Off;
                    r.receiveShadows = false;
                }
                s.GizmoGo = g;
            }
            if (!s.GizmoGo.activeSelf) s.GizmoGo.SetActive(true);
            s.GizmoGo.transform.position = pos;
            if (s.GizmoMat != null)
            {
                s.GizmoMat.color = s.Color;
                if (s.GizmoMat.HasProperty("_BaseColor")) s.GizmoMat.SetColor("_BaseColor", s.Color);
            }
        }

        private static void LogDiagnostics(Camera cam, CharacterVisual vis, Vector3 targetPos)
        {
            try
            {
                PhotoStudioPlugin.LogBoth("[Diag] MainSun=" + MainSunOverrideActive + " ShellBypass=" + ShellBypassActive + "(" + BypassedShellCount + ") ExtraLights=" + ActivePointSpotCount);
            }
            catch { }
        }

        private static bool GetSubjectFrame(CharacterVisual vis, Camera cam, out Vector3 targetPos, out Vector3 fwd, out Vector3 right)
        {
            targetPos = Vector3.zero;
            fwd = Vector3.forward;
            right = Vector3.right;

            if (vis != null)
            {
                Transform headTr = null;
                if (vis.BoneTransformByName != null)
                {
                    BoneTransform bt;
                    if (vis.BoneTransformByName.TryGetValue("FaceMaster", out bt) && bt != null && bt.Transform != null)
                        headTr = bt.Transform;
                    else if (vis.BoneTransformByName.TryGetValue("Head", out bt) && bt != null && bt.Transform != null)
                        headTr = bt.Transform;
                }

                targetPos = headTr != null ? headTr.position : (vis.transform.position + Vector3.up * 1.45f);
                fwd = vis.transform.forward;
                fwd.y = 0f;
                if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
                else fwd.Normalize();
                right = Vector3.Cross(Vector3.up, fwd).normalized;
                return true;
            }

            if (cam != null)
            {
                targetPos = cam.transform.position + cam.transform.forward * 2.0f;
                fwd = -cam.transform.forward;
                fwd.y = 0f;
                if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
                else fwd.Normalize();
                right = Vector3.Cross(Vector3.up, fwd).normalized;
                return true;
            }

            return false;
        }

        private static void EnsureLightObject(StudioLightSlot s, int idx)
        {
            if (s.Go != null && s.LightComp != null) return;
            GameObject go = new GameObject("__PPS_StudioLight_" + idx);
            Light l = go.AddComponent<Light>();
            UniversalAdditionalLightData uald = go.GetComponent<UniversalAdditionalLightData>();
            if (uald == null) uald = go.AddComponent<UniversalAdditionalLightData>();
            uald.renderingLayers = 0xFFFFFFFFu;
            l.renderMode = LightRenderMode.ForcePixel;
            l.shadows = LightShadows.None;
            l.cullingMask = -1 & ~32768;
            s.Go = go;
            s.LightComp = l;
            s.UrpData = uald;
        }

        private static void HideAllLights()
        {
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].Go != null && Slots[i].Go.activeSelf) Slots[i].Go.SetActive(false);
                if (Slots[i].GizmoGo != null && Slots[i].GizmoGo.activeSelf) Slots[i].GizmoGo.SetActive(false);
            }
        }

        public static void DestroyAllLights()
        {
            _hasLockedAnchor = false;
            LockedAnchorName = "";
            RestoreAmbientSettingsIfNeeded();
            RestoreSunStateIfNeeded();
            RestoreBuildingShellShadows();
            RestoreUrpMainShadowBoost();
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].Go != null)
                {
                    try { UnityEngine.Object.Destroy(Slots[i].Go); } catch { }
                    Slots[i].Go = null;
                    Slots[i].LightComp = null;
                    Slots[i].UrpData = null;
                }
                if (Slots[i].GizmoGo != null)
                {
                    try { UnityEngine.Object.Destroy(Slots[i].GizmoGo); } catch { }
                    Slots[i].GizmoGo = null;
                }
                if (Slots[i].GizmoMat != null)
                {
                    try { UnityEngine.Object.Destroy(Slots[i].GizmoMat); } catch { }
                    Slots[i].GizmoMat = null;
                }
            }
        }
    }

    [HarmonyPatch(typeof(UpdateStarOrbit), "Update")]
    internal static class PpsStarOrbitOverridePatch
    {
        private static void Postfix()
        {
            try { PhotoStudioLights.ApplyMainSunOverride(); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(UpdateSkybox), "LateUpdate")]
    internal static class PpsSkyboxAmbientPatch
    {
        private static void Postfix()
        {
            try { PhotoStudioLights.ApplyAmbientOverride(); }
            catch { }
        }
    }
}
