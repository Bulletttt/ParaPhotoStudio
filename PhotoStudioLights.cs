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
        public float Distance;       // 距离 0.3 ~ 8.0m
        public float PanX;           // 左右平移偏移 -4.0 ~ +4.0m（让光斑自由滑到双人中间或墙面）
        public float PanZ;           // 前后平移偏移 -4.0 ~ +4.0m
        public float Intensity;      // 影棚亮度 0 ~ 30 (主天光 0 ~ 15)
        public float Range;          // 照射范围 1 ~ 16m
        public float SpotAngle;      // 聚光张角 6 ~ 110°
        public float SpotCrispness;  // 聚光光斑边缘锐度 0.15 ~ 0.96（越高越接近手电筒清晰硬边光圈）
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
        public static float ToonShadowSoftness = 0.0f; // 0.0 ~ 1.0（独立柔化角色卡通硬边明暗与颈部/鼻翼折面截断线！）

        // 角色描边自由定制（支持 0% 无描边柔和 CG 感，或最高 500% 漫画粗线稿与彩色线稿，退出 100% 还原）
        public static float OutlineWidthScale = 1.0f;    // 0.0 ~ 5.0（1.0 = 当前原样, 0.0 = 彻底关闭描边）
        public static int OutlineColorMode = 0;          // 0=原版, 1=纯黑, 2=暖棕, 3=暗红棕, 4=冷灰蓝, 5=柔粉棕, 6=象牙白
        public static float OutlineColorStrength = 0.85f;// 0.0 ~ 1.0
        public static readonly Color[] OutlinePresetColors = new Color[]
        {
            new Color(0.08f, 0.08f, 0.09f, 1f), // 0 占位(原版)
            new Color(0.03f, 0.03f, 0.04f, 1f), // 1 纯黑
            new Color(0.32f, 0.21f, 0.16f, 1f), // 2 暖棕（日系插画彩线感）
            new Color(0.36f, 0.14f, 0.16f, 1f), // 3 暗红棕（唯美红茶线稿）
            new Color(0.22f, 0.29f, 0.38f, 1f), // 4 冷灰蓝（清冷氛围线）
            new Color(0.46f, 0.28f, 0.30f, 1f), // 5 柔粉棕（蜜桃柔光人像）
            new Color(0.86f, 0.84f, 0.82f, 1f)  // 6 象牙白（轻盈反白线）
        };

        // 真 3D 远景氛围雾（保留引擎原生指数雾模式并挂钩 UpdateSkybox + UpdateFreeCamera，纯色/图片幕布时自动避让）
        public static bool FogEnabled = false;
        public static int FogPresetIdx = 0;              // 0=晨雾白, 1=落日金雾, 2=森系青雾, 3=暗夜蓝雾, 4=霓虹紫雾
        public static Color FogColor = new Color(0.86f, 0.90f, 0.94f, 1f);
        public static float FogDensityPct = 28.0f;       // 0 ~ 100%（非线性平滑映射到引擎原生指数雾密度，前景清晰、远景自然柔化）
        public static float FogStart = 4.0f;             // 兼容旧预设保留字段
        public static float FogEnd = 28.0f;              // 兼容旧预设保留字段
        public static float FogBrightness = 1.00f;       // 0.20 ~ 1.60
        public static readonly Color[] FogPresetColors = new Color[]
        {
            new Color(0.86f, 0.90f, 0.94f, 1f), // 0 晨雾白
            new Color(0.98f, 0.78f, 0.52f, 1f), // 1 落日金雾
            new Color(0.62f, 0.78f, 0.74f, 1f), // 2 森系青雾
            new Color(0.14f, 0.22f, 0.36f, 1f), // 3 暗夜蓝雾
            new Color(0.42f, 0.24f, 0.56f, 1f)  // 4 霓虹紫雾
        };

        public static bool OutlineAnyCustom
        {
            get { return Mathf.Abs(OutlineWidthScale - 1.0f) > 0.01f || (OutlineColorMode != 0 && OutlineColorStrength > 0.01f); }
        }

        public static void ApplyFogPreset(int idx)
        {
            if (idx < 0 || idx >= FogPresetColors.Length) return;
            FogPresetIdx = idx;
            FogColor = FogPresetColors[idx];
            FogEnabled = true;
        }

        public static void ResetOutline()
        {
            OutlineWidthScale = 1.0f;
            OutlineColorMode = 0;
            OutlineColorStrength = 0.85f;
        }

        public static void ResetFog()
        {
            FogEnabled = false;
            FogPresetIdx = 0;
            FogColor = FogPresetColors[0];
            FogDensityPct = 28.0f;
            FogStart = 4.0f;
            FogEnd = 28.0f;
            FogBrightness = 1.00f;
            RestoreFogIfNeeded();
        }
        public static bool ShowGizmos = true;          // 2077 同款 3D 灯光道具球（Ctrl+H 与拍照自动隐身）
        public static bool MainLightPassWalls = true;  // 室内真阴影：临时让屋顶/墙体透光不遮挡主光，保留人物与家具真阴影！

        // 电影片场隐形遮光片 / 束光筒 (ShadowsOnly Gobo)：给拥有 4K 真阴影的「主天光」切出圆形聚光灯 / 百叶窗 / 窗格，且保留清晰墙面人影！
        public static int GoboMode = 0;                // 0 = 关闭, 1 = 圆形束光, 2 = 百叶窗, 3 = 窗格
        public static float GoboSize = 1.35f;          // 0.30 ~ 4.00 m（光圈半径 / 窗框尺度）
        public static float GoboBlindsCount = 12f;     // 4 ~ 64（百叶窗条纹密度，高密度可在脸部切出多道细密电影条纹）
        public static float GoboOffsetY = 0.0f;        // -2.0 ~ +2.0 m（上下平移光圈）
        public static float GoboRollDeg = 0.0f;        // -90° ~ +90°（百叶窗/窗格倾斜角度）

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
                PanX = 0f,
                PanZ = 0f,
                Intensity = 3.2f,
                Range = 6.0f,
                SpotAngle = 36f,
                SpotCrispness = 0.80f,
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
                PanX = 0f,
                PanZ = 0f,
                Intensity = 3.6f,
                Range = 4.5f,
                SpotAngle = 38f,
                SpotCrispness = 0.72f,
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
                PanX = 0f,
                PanZ = 0f,
                Intensity = 1.0f,
                Range = 4.5f,
                SpotAngle = 58f,
                SpotCrispness = 0.55f,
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

        private static GameObject _goboGo = null;
        private static Mesh _goboMesh = null;
        private static Material _goboMat = null;
        private static int _builtGoboMode = -1;
        private static float _builtGoboSize = -1f;
        private static int _builtGoboSlats = -1;

        // 角色原版着色器 (ToonLitWithOutline) 自发光/暗部底色/阴影接收同步：
        // Paralives 原版角色材质自带 _UseEmission=1 (_EmissionColor≈0.354)、_IndirectLightMinColor≈0.1、
        // _ReceiveShadowMappingAmount≈0.505，导致压暗环境光只暗场景不暗人、且百叶窗/强阴影在人物身上偏淡。
        // 拍照模式内按「环境光亮度」与「阴影浓度」同步驱动这些属性，退出/重置 100% 原样恢复！
        private sealed class ToonCharMatBackup
        {
            public Material Mat;
            public bool HasEmissionColor;
            public Color OrigEmissionColor;
            public bool HasIndirectMin;
            public Color OrigIndirectMin;
            public bool HasIndirectMult;
            public float OrigIndirectMult;
            public bool HasDirectMult;
            public float OrigDirectMult;
            public bool HasCelMid;
            public float OrigCelMid;
            public bool HasCelSoft;
            public float OrigCelSoft;
            public bool HasReceiveShadow;
            public float OrigReceiveShadow;
            public bool HasShadowPosOffset;
            public float OrigShadowPosOffset;
            public bool HasShadowColor;
            public Color OrigShadowColor;
            public bool HasOutlineColor;
            public Color OrigOutlineColor;
            public bool HasOutlineWidth;
            public float OrigOutlineWidth;
        }

        private static bool _hasSavedFog = false;
        private static bool _origFogEnabled = false;
        private static FogMode _origFogMode = FogMode.Linear;
        private static Color _origFogColor = Color.gray;
        private static float _origFogStart = 0f;
        private static float _origFogEnd = 300f;
        private static float _origFogDensity = 0.01f;

        private static readonly Dictionary<int, ToonCharMatBackup> _toonMatBackups = new Dictionary<int, ToonCharMatBackup>();
        private static bool _loggedToonSync = false;

        public static void ResetSessionDiag()
        {
            _loggedDiagThisSession = false;
            _loggedToonSync = false;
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
                // 同时按纹素尺寸温和设置 shadowNormalBias=0.60f（兼顾去低模自阴影条纹，又不把纤细手臂/腰部影子削成火柴棍）
                if (urp.mainLightShadowmapResolution < 4096) urp.mainLightShadowmapResolution = 4096;
                urp.shadowDistance = Mathf.Min(_origShadowDist > 1f ? _origShadowDist : 100f, 28f);
                urp.shadowCascadeCount = 4;
                urp.cascade4Split = new Vector3(0.22f, 0.45f, 0.72f);
                urp.cascadeBorder = 0.25f;
                urp.shadowDepthBias = 0.03f;
                urp.shadowNormalBias = 0.60f;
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

                // 每帧保持关闭，防止游戏切换墙体可见性时重新写回（严禁覆盖 ShadowsOnly，否则会把隐藏天花板变成悬空黑板！）
                for (int i = 0; i < CachedShellRenderers.Count; i++)
                {
                    MeshRenderer mr = CachedShellRenderers[i];
                    if (mr != null && mr.shadowCastingMode != ShadowCastingMode.Off
                        && mr.shadowCastingMode != ShadowCastingMode.ShadowsOnly)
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
            if (mr.shadowCastingMode == ShadowCastingMode.ShadowsOnly) return;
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
                for (int i = 0; i < Slots.Length; i++)
                {
                    Slots[i].Enabled = false;
                    Slots[i].PanX = 0f;
                    Slots[i].PanZ = 0f;
                }
                AmbientMultiplier = 1.0f;
                ToonShadowSoftness = 0.0f;
                GoboMode = 0;
                GoboSize = 1.35f;
                GoboBlindsCount = 12f;
                GoboOffsetY = 0f;
                GoboRollDeg = 0f;
                HideGobo();
                RestoreCharacterLightingSync();
                RestoreAmbientSettingsIfNeeded();
                RestoreSunStateIfNeeded();
                RestoreBuildingShellShadows();
                RestoreUrpMainShadowBoost();
                PhotoStudioRimLight.ResetDefaults();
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

            // 内置布光预设不再强行开启角色菲涅尔轮廓光，避免与场景色调违和（保留给用户在「✦ 轮廓」中按需手动开启）
            PhotoStudioRimLight.ResetDefaults();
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
            s.PanX = 0f;
            s.PanZ = 0f;
            s.Intensity = inten;
            s.Range = range;
            s.SpotAngle = spotAng;
            s.SpotCrispness = 0.72f;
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

            if (PhotoStudioPlugin.CompareOriginalActive)
            {
                MainSunOverrideActive = false;
                ActivePointSpotCount = 0;
                HideAllLights();
                UpdateBuildingShellShadowBypass(false);
                RestoreSunStateIfNeeded();
                RestoreCharacterLightingSync();
                RestoreAmbientSettingsIfNeeded();
                RestoreFogIfNeeded();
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
                        float sa = Mathf.Clamp(s.SpotAngle, 6f, 110f);
                        l.spotAngle = sa;
                        float crisp = Mathf.Clamp(s.SpotCrispness > 0.01f ? s.SpotCrispness : 0.78f, 0.15f, 0.96f);
                        l.innerSpotAngle = Mathf.Clamp(sa * crisp, 1f, sa - 0.4f);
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
                ApplyMainSunOverride(false);
                ApplyCharacterLightingSync();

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

        internal static void RestoreSunStateIfNeeded()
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
            ApplyMainSunOverride(true);
        }

        public static void ApplyMainSunOverride(bool allowDimOnlyScale)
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
                    HideGobo();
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

                    UpdateMainSunGobo(sunSlot, targetPos, fwd, right, dir);

                    primary.Light.enabled = true;
                    primary.Light.color = sunSlot.Color;
                    // 0 ~ 15 滑块映射到 0 ~ 6.75 方向光（3.2 -> 1.44 精准不爆白！）
                    primary.Light.intensity = Mathf.Clamp(sunSlot.Intensity * 0.45f, 0f, 6.75f);
                    primary.Light.shadows = sunSlot.CastShadows ? LightShadows.Soft : LightShadows.None;
                    primary.Light.shadowStrength = sunSlot.CastShadows ? Mathf.Clamp01(sunSlot.ShadowStrength) : 0f;
                    primary.Light.shadowBias = 0.03f;
                    primary.Light.shadowNormalBias = 0.60f;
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
                    HideGobo();
                    RestoreSunStateIfNeeded();
                    BoostSunLightSoftShadows(primary.Light);
                    if (allowDimOnlyScale)
                    {
                        float k = Mathf.Clamp(AmbientMultiplier, 0.04f, 1.6f);
                        float sunK = k < 1f ? (k * k * 0.5f) : k;
                        for (int i = 0; i < am.StarVisuals.Count; i++)
                        {
                            StarVisual sv = am.StarVisuals[i];
                            if (sv != null && sv.Light != null)
                                sv.Light.intensity *= sunK;
                        }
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
            if (!PhotoStudioPlugin.InPhotoMode || PhotoStudioPlugin.CompareOriginalActive || Mathf.Abs(AmbientMultiplier - 1.0f) <= 0.01f)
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

        public static void RestoreFogIfNeeded()
        {
            if (!_hasSavedFog) return;
            try
            {
                RenderSettings.fog = _origFogEnabled;
                RenderSettings.fogMode = _origFogMode;
                RenderSettings.fogColor = _origFogColor;
                RenderSettings.fogStartDistance = _origFogStart;
                RenderSettings.fogEndDistance = _origFogEnd;
                RenderSettings.fogDensity = _origFogDensity;
            }
            catch { }
            _hasSavedFog = false;
        }

        public static void ApplyFogOverride()
        {
            bool wantFog = PhotoStudioPlugin.InPhotoMode
                && FogEnabled
                && !PhotoStudioPlugin.CompareOriginalActive
                && !PhotoStudioBackdrop.BackdropEnabled
                && !PhotoStudioBackdrop.TempCutoutIsolationActive;

            if (!wantFog)
            {
                RestoreFogIfNeeded();
                return;
            }

            try
            {
                if (!_hasSavedFog)
                {
                    _origFogEnabled = RenderSettings.fog;
                    _origFogMode = RenderSettings.fogMode;
                    _origFogColor = RenderSettings.fogColor;
                    _origFogStart = RenderSettings.fogStartDistance;
                    _origFogEnd = RenderSettings.fogEndDistance;
                    _origFogDensity = RenderSettings.fogDensity;
                    _hasSavedFog = true;
                }

                float br = Mathf.Clamp(FogBrightness, 0.20f, 1.60f);
                Color fc = new Color(
                    Mathf.Clamp01(FogColor.r * br),
                    Mathf.Clamp01(FogColor.g * br),
                    Mathf.Clamp01(FogColor.b * br),
                    1f);

                // Paralives 全场景着色器均以指数雾模式编译，必须保持原版 FogMode 仅调 fogDensity 与 fogColor，切勿强改 FogMode.Linear！
                FogMode mode = _origFogMode == FogMode.Linear ? FogMode.ExponentialSquared : _origFogMode;
                float t = Mathf.Clamp01(FogDensityPct / 100f);
                float maxDens = (mode == FogMode.Exponential) ? 0.065f : 0.048f;
                float dens = t <= 0.001f ? 0.0002f : (0.0015f + t * t * maxDens);

                RenderSettings.fog = true;
                RenderSettings.fogMode = mode;
                RenderSettings.fogColor = fc;
                RenderSettings.fogDensity = dens;
            }
            catch { }
        }

        public static void RestoreCharacterLightingSync()
        {
            if (_toonMatBackups.Count == 0) return;
            foreach (var kv in _toonMatBackups)
            {
                ToonCharMatBackup bak = kv.Value;
                if (bak == null || bak.Mat == null) continue;
                try
                {
                    if (bak.HasEmissionColor) bak.Mat.SetColor("_EmissionColor", bak.OrigEmissionColor);
                    if (bak.HasIndirectMin) bak.Mat.SetColor("_IndirectLightMinColor", bak.OrigIndirectMin);
                    if (bak.HasIndirectMult) bak.Mat.SetFloat("_IndirectLightMultiplier", bak.OrigIndirectMult);
                    if (bak.HasDirectMult) bak.Mat.SetFloat("_DirectLightMultiplier", bak.OrigDirectMult);
                    if (bak.HasCelMid) bak.Mat.SetFloat("_CelShadeMidPoint", bak.OrigCelMid);
                    if (bak.HasCelSoft) bak.Mat.SetFloat("_CelShadeSoftness", bak.OrigCelSoft);
                    if (bak.HasReceiveShadow) bak.Mat.SetFloat("_ReceiveShadowMappingAmount", bak.OrigReceiveShadow);
                    if (bak.HasShadowPosOffset) bak.Mat.SetFloat("_ReceiveShadowMappingPosOffset", bak.OrigShadowPosOffset);
                    if (bak.HasShadowColor) bak.Mat.SetColor("_ShadowMapColor", bak.OrigShadowColor);
                    if (bak.HasOutlineColor) bak.Mat.SetColor("_OutlineColor", bak.OrigOutlineColor);
                    if (bak.HasOutlineWidth) bak.Mat.SetFloat("_OutlineWidth", bak.OrigOutlineWidth);
                }
                catch { }
            }
            _toonMatBackups.Clear();
            _loggedToonSync = false;
        }

        private static void ApplyCharacterLightingSync()
        {
            if (!PhotoStudioPlugin.InPhotoMode || PhotoStudioPlugin.CompareOriginalActive)
            {
                RestoreCharacterLightingSync();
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

            float k = Mathf.Clamp(AmbientMultiplier, 0f, 1.60f);
            float softUser = Mathf.Clamp01(ToonShadowSoftness);
            bool needAmbient = Mathf.Abs(k - 1.0f) > 0.005f;
            bool needShadow = (sunSlot != null && sunSlot.CastShadows);
            bool needToonSoft = softUser > 0.005f;
            bool needOutline = OutlineAnyCustom;

            if (!needAmbient && !needShadow && !needToonSoft && !needOutline)
            {
                if (_toonMatBackups.Count > 0) RestoreCharacterLightingSync();
                return;
            }

            try
            {
                CharacterManager cm = CharacterManager.Instance;
                if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;

                float dimFactor = Mathf.Clamp01(1.0f - k);
                bool goboActive = (GoboMode != 0 && needShadow);
                float emScale = k <= 1.0f ? k : Mathf.Lerp(1.0f, k, 0.65f);
                float indMultScale = k <= 1.0f ? k : Mathf.Lerp(1.0f, k, 0.50f);
                // 压低自发光后同步补偿直射光亮度（最高 +52%），让受光面与亮条纹保持通透暖金而不发灰闷！
                float directBoost = 1.0f + dimFactor * 0.52f;
                // 柔化低模脸部/颈部法线卡通硬边，消掉脖子根/眼窝/鼻翼的生硬截断线，同时完整保留 4K 百叶窗/束光筒真阴影
                float cleanFaceStrength = Mathf.Max(Mathf.Max(dimFactor, softUser), goboActive ? 0.92f : (needShadow ? 0.55f : 0f));
                float shadowColScale = Mathf.Clamp01(k);
                float outlineScale = k < 1.0f ? Mathf.Lerp(0.18f, 1.0f, k) : 1.0f;

                int touchedCount = 0;
                ToonCharMatBackup firstBak = null;

                foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
                {
                    CharacterVisual vis = kv.Value;
                    if (vis == null || !vis.gameObject.activeInHierarchy) continue;

                    Renderer[] rends = vis.GetComponentsInChildren<Renderer>(false);
                    for (int ri = 0; ri < rends.Length; ri++)
                    {
                        Renderer r = rends[ri];
                        if (r == null || !r.enabled) continue;
                        string rname = r.gameObject.name ?? "";
                        if (rname == "__PPS_CharDepthProxy" || rname.StartsWith("__PPS_RimShell_")) continue;

                        Material[] mats = r.sharedMaterials;
                        if (mats == null) continue;
                        for (int mi = 0; mi < mats.Length; mi++)
                        {
                            Material m = mats[mi];
                            if (m == null || m.shader == null) continue;
                            bool hasIndMin = m.HasProperty("_IndirectLightMinColor");
                            bool hasRecv = m.HasProperty("_ReceiveShadowMappingAmount");
                            bool hasOutW = m.HasProperty("_OutlineWidth");
                            bool hasOutC = m.HasProperty("_OutlineColor");
                            if (!hasIndMin && !hasRecv && !hasOutW && !hasOutC) continue;

                            int id = m.GetInstanceID();
                            ToonCharMatBackup bak;
                            if (!_toonMatBackups.TryGetValue(id, out bak) || bak == null || bak.Mat == null)
                            {
                                bak = new ToonCharMatBackup
                                {
                                    Mat = m,
                                    HasEmissionColor = m.HasProperty("_EmissionColor"),
                                    OrigEmissionColor = m.HasProperty("_EmissionColor") ? m.GetColor("_EmissionColor") : Color.black,
                                    HasIndirectMin = hasIndMin,
                                    OrigIndirectMin = hasIndMin ? m.GetColor("_IndirectLightMinColor") : Color.black,
                                    HasIndirectMult = m.HasProperty("_IndirectLightMultiplier"),
                                    OrigIndirectMult = m.HasProperty("_IndirectLightMultiplier") ? m.GetFloat("_IndirectLightMultiplier") : 0.5f,
                                    HasDirectMult = m.HasProperty("_DirectLightMultiplier"),
                                    OrigDirectMult = m.HasProperty("_DirectLightMultiplier") ? m.GetFloat("_DirectLightMultiplier") : 1.0f,
                                    HasCelMid = m.HasProperty("_CelShadeMidPoint"),
                                    OrigCelMid = m.HasProperty("_CelShadeMidPoint") ? m.GetFloat("_CelShadeMidPoint") : -0.027f,
                                    HasCelSoft = m.HasProperty("_CelShadeSoftness"),
                                    OrigCelSoft = m.HasProperty("_CelShadeSoftness") ? m.GetFloat("_CelShadeSoftness") : 0.205f,
                                    HasReceiveShadow = hasRecv,
                                    OrigReceiveShadow = hasRecv ? m.GetFloat("_ReceiveShadowMappingAmount") : 0.5f,
                                    HasShadowPosOffset = m.HasProperty("_ReceiveShadowMappingPosOffset"),
                                    OrigShadowPosOffset = m.HasProperty("_ReceiveShadowMappingPosOffset") ? m.GetFloat("_ReceiveShadowMappingPosOffset") : 0.0f,
                                    HasShadowColor = m.HasProperty("_ShadowMapColor"),
                                    OrigShadowColor = m.HasProperty("_ShadowMapColor") ? m.GetColor("_ShadowMapColor") : Color.white,
                                    HasOutlineColor = m.HasProperty("_OutlineColor"),
                                    OrigOutlineColor = m.HasProperty("_OutlineColor") ? m.GetColor("_OutlineColor") : Color.gray,
                                    HasOutlineWidth = m.HasProperty("_OutlineWidth"),
                                    OrigOutlineWidth = m.HasProperty("_OutlineWidth") ? m.GetFloat("_OutlineWidth") : 0f
                                };
                                _toonMatBackups[id] = bak;
                            }

                            if (bak.HasEmissionColor)
                            {
                                Color oe = bak.OrigEmissionColor;
                                m.SetColor("_EmissionColor", new Color(oe.r * emScale, oe.g * emScale, oe.b * emScale, oe.a));
                            }
                            if (bak.HasIndirectMin)
                            {
                                Color oi = bak.OrigIndirectMin;
                                m.SetColor("_IndirectLightMinColor", new Color(oi.r * k, oi.g * k, oi.b * k, oi.a));
                            }
                            if (bak.HasIndirectMult)
                                m.SetFloat("_IndirectLightMultiplier", bak.OrigIndirectMult * indMultScale);
                            if (bak.HasDirectMult)
                                m.SetFloat("_DirectLightMultiplier", bak.OrigDirectMult * directBoost);

                            if (bak.HasCelMid)
                            {
                                float baseMid = Mathf.Lerp(bak.OrigCelMid, -0.48f, cleanFaceStrength);
                                float userMid = Mathf.Lerp(bak.OrigCelMid, -0.58f, softUser);
                                m.SetFloat("_CelShadeMidPoint", Mathf.Min(baseMid, userMid));
                            }
                            if (bak.HasCelSoft)
                            {
                                float baseSoft = Mathf.Lerp(bak.OrigCelSoft, 0.52f, cleanFaceStrength);
                                float userSoft = Mathf.Lerp(bak.OrigCelSoft, 0.90f, softUser);
                                m.SetFloat("_CelShadeSoftness", Mathf.Max(baseSoft, userSoft));
                            }

                            if (bak.HasReceiveShadow)
                            {
                                float targetRecv = needShadow
                                    ? Mathf.Clamp01(sunSlot.ShadowStrength)
                                    : (k < 1.0f ? Mathf.Lerp(0.90f, bak.OrigReceiveShadow, k) : bak.OrigReceiveShadow);
                                if (!needShadow && softUser > 0.005f)
                                    targetRecv = Mathf.Lerp(targetRecv, targetRecv * 0.55f, softUser);
                                m.SetFloat("_ReceiveShadowMappingAmount", targetRecv);
                            }
                            if (bak.HasShadowPosOffset)
                            {
                                // 适度前推阴影采样点跳过贴脸刘海/下巴/颈部折面自阴影硬边，同时 5m 外的百叶窗与束光筒依然 100% 锐利！
                                float addOff = goboActive ? 0.065f : Mathf.Max(needShadow ? 0.035f * cleanFaceStrength : 0.0f, 0.042f * softUser);
                                m.SetFloat("_ReceiveShadowMappingPosOffset", bak.OrigShadowPosOffset + addOff);
                            }
                            if (bak.HasShadowColor)
                            {
                                Color os = bak.OrigShadowColor;
                                float warmG = k < 1.0f ? 0.94f : 1.0f;
                                float warmB = k < 1.0f ? 0.90f : 1.0f;
                                m.SetColor("_ShadowMapColor", new Color(os.r * shadowColScale, os.g * shadowColScale * warmG, os.b * shadowColScale * warmB, os.a));
                            }
                            if (bak.HasOutlineColor)
                            {
                                Color oo = bak.OrigOutlineColor;
                                Color baseOut = new Color(oo.r * outlineScale, oo.g * outlineScale, oo.b * outlineScale, oo.a);
                                if (OutlineColorMode > 0 && OutlineColorMode < OutlinePresetColors.Length && OutlineColorStrength > 0.01f)
                                {
                                    Color tgt = OutlinePresetColors[OutlineColorMode];
                                    tgt.a = oo.a;
                                    baseOut = Color.Lerp(baseOut, tgt, Mathf.Clamp01(OutlineColorStrength));
                                }
                                m.SetColor("_OutlineColor", baseOut);
                            }
                            if (bak.HasOutlineWidth)
                            {
                                float ws = Mathf.Clamp(OutlineWidthScale, 0f, 5.0f);
                                float outW;
                                if (ws <= 0.005f)
                                {
                                    outW = 0f;
                                }
                                else if (ws <= 1.0f)
                                {
                                    outW = bak.OrigOutlineWidth * ws;
                                }
                                else
                                {
                                    // 兼容细描边/去描边 MOD：超过 100% 时以原版基准宽度(0.50)保底平滑加粗，绝不因底值太细拉不动
                                    float refW = Mathf.Max(bak.OrigOutlineWidth, 0.50f);
                                    outW = bak.OrigOutlineWidth + (ws - 1.0f) * refW;
                                }
                                m.SetFloat("_OutlineWidth", outW);
                            }

                            if (firstBak == null) firstBak = bak;
                            touchedCount++;
                        }
                    }
                }

                if (!_loggedToonSync && touchedCount > 0 && firstBak != null)
                {
                    _loggedToonSync = true;
                    PhotoStudioPlugin.LogBoth("[Lights] Character ToonSync ON! mats=" + touchedCount
                        + " origEm=" + firstBak.OrigEmissionColor.r.ToString("0.00")
                        + " origDir=" + firstBak.OrigDirectMult.ToString("0.00")
                        + " origOutW=" + firstBak.OrigOutlineWidth.ToString("0.000")
                        + " origCel=(" + firstBak.OrigCelMid.ToString("0.00") + "," + firstBak.OrigCelSoft.ToString("0.00") + ")"
                        + " origRecvShd=" + firstBak.OrigReceiveShadow.ToString("0.00")
                        + " origPosOff=" + firstBak.OrigShadowPosOffset.ToString("0.00"));
                }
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

                Vector3 pan = cRight * s.PanX + cFwd * s.PanZ;
                aimPos = ct.position + cFwd * Mathf.Max(1.2f, s.Distance) + pan;
                float rad = s.AngleDeg * Mathf.Deg2Rad;
                Vector3 offset = (-cFwd * (Mathf.Cos(rad) * 0.35f) + cRight * (Mathf.Sin(rad) * s.Distance * 0.75f) + cUp * s.HeightOffset);
                lightPos = ct.position + cFwd * 0.35f + offset + pan;
                return;
            }

            // 环绕角色/固定灯架模式下，左右偏移 (+X = 正面视角的右侧) 与前后偏移 (+Z = 朝背景方向) 同时平移灯位与光斑落点
            Vector3 panWorld = (-refRight) * s.PanX + (-refFwd) * s.PanZ;
            Vector3 center = targetPos + panWorld;
            aimPos = center;
            float aRad = s.AngleDeg * Mathf.Deg2Rad;
            Vector3 horizDir = (refFwd * Mathf.Cos(aRad) + refRight * Mathf.Sin(aRad)).normalized;
            lightPos = center + horizDir * s.Distance + Vector3.up * s.HeightOffset;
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

        private static void HideGobo()
        {
            if (_goboGo != null && _goboGo.activeSelf)
                _goboGo.SetActive(false);
        }

        private static void DestroyGobo()
        {
            if (_goboGo != null)
            {
                try { UnityEngine.Object.Destroy(_goboGo); } catch { }
                _goboGo = null;
            }
            if (_goboMesh != null)
            {
                try { UnityEngine.Object.Destroy(_goboMesh); } catch { }
                _goboMesh = null;
            }
            if (_goboMat != null)
            {
                try { UnityEngine.Object.Destroy(_goboMat); } catch { }
                _goboMat = null;
            }
            _builtGoboMode = -1;
            _builtGoboSize = -1f;
            _builtGoboSlats = -1;
        }

        private static void UpdateMainSunGobo(StudioLightSlot sunSlot, Vector3 targetPos, Vector3 refFwd, Vector3 refRight, Vector3 lightDir)
        {
            if (GoboMode == 0 || sunSlot == null || !sunSlot.Enabled || !sunSlot.CastShadows)
            {
                HideGobo();
                return;
            }

            try
            {
                if (_goboGo == null)
                {
                    Shader sh = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Shader Graphs/White") ?? Shader.Find("Standard");
                    if (sh == null) return;

                    _goboMat = new Material(sh);
                    _goboMat.name = "__PPS_GoboShadowMat";
                    if (_goboMat.HasProperty("_BaseColor")) _goboMat.SetColor("_BaseColor", Color.black);
                    if (_goboMat.HasProperty("_Color")) _goboMat.SetColor("_Color", Color.black);
                    if (_goboMat.HasProperty("_Cull")) _goboMat.SetFloat("_Cull", (float)CullMode.Off);

                    _goboMesh = new Mesh();
                    _goboMesh.name = "__PPS_GoboMesh";

                    _goboGo = new GameObject("__PPS_StudioGobo");
                    _goboGo.layer = 0;
                    MeshFilter mf = _goboGo.AddComponent<MeshFilter>();
                    mf.sharedMesh = _goboMesh;
                    MeshRenderer mr = _goboGo.AddComponent<MeshRenderer>();
                    mr.sharedMaterial = _goboMat;
                    mr.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
                    mr.receiveShadows = false;
                    mr.lightProbeUsage = LightProbeUsage.Off;
                    mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
                }

                float size = Mathf.Clamp(GoboSize, 0.30f, 4.00f);
                int slats = Mathf.Clamp(Mathf.RoundToInt(GoboBlindsCount), 4, 64);
                if (_builtGoboMode != GoboMode || Mathf.Abs(_builtGoboSize - size) > 0.005f || (GoboMode == 2 && _builtGoboSlats != slats))
                {
                    RebuildGoboMesh(_goboMesh, GoboMode, size, slats);
                    _builtGoboMode = GoboMode;
                    _builtGoboSize = size;
                    _builtGoboSlats = slats;
                }

                if (!_goboGo.activeSelf) _goboGo.SetActive(true);

                // 光斑落点中心 = 目标中心 + 左右偏移 + 前后偏移 + 上下偏移；将隐形遮光片架在来光上游 5m 处，绝不挡住角色与墙面之间
                Vector3 beamCenter = targetPos + (-refRight) * sunSlot.PanX + (-refFwd) * sunSlot.PanZ + Vector3.up * GoboOffsetY;
                Vector3 upRef = Mathf.Abs(lightDir.y) > 0.96f ? refFwd : Vector3.up;
                Quaternion rot = Quaternion.LookRotation(lightDir, upRef);
                if (GoboMode != 1 && Mathf.Abs(GoboRollDeg) > 0.05f)
                    rot = rot * Quaternion.AngleAxis(Mathf.Clamp(GoboRollDeg, -90f, 90f), Vector3.forward);

                _goboGo.transform.position = beamCenter - lightDir * 5.0f;
                _goboGo.transform.rotation = rot;
                _goboGo.transform.localScale = Vector3.one;
            }
            catch (Exception ex)
            {
                LastError = "Gobo: " + ex.Message;
            }
        }

        private static void RebuildGoboMesh(Mesh mesh, int mode, float size, int blindsCount)
        {
            List<Vector3> verts = new List<Vector3>(256);
            List<int> tris = new List<int>(512);
            const float outer = 36f; // 超过 28m 阴影距离，彻底封死四周杂散阳光

            if (mode == 1)
            {
                // 圆形束光筒：外半径 36m、内圆洞半径 size，64 段平滑圆环（双面三角形防剔除）
                const int segs = 64;
                float rIn = Mathf.Clamp(size, 0.25f, 6.0f);
                for (int i = 0; i < segs; i++)
                {
                    float a = (i / (float)segs) * Mathf.PI * 2f;
                    float ca = Mathf.Cos(a);
                    float sa = Mathf.Sin(a);
                    verts.Add(new Vector3(ca * rIn, sa * rIn, 0f));
                    verts.Add(new Vector3(ca * outer, sa * outer, 0f));
                }
                for (int i = 0; i < segs; i++)
                {
                    int next = (i + 1) % segs;
                    int i0 = i * 2;
                    int o0 = i * 2 + 1;
                    int i1 = next * 2;
                    int o1 = next * 2 + 1;
                    AddDoubleSidedQuad(tris, i0, o0, o1, i1);
                }
            }
            else if (mode == 2)
            {
                // 电影百叶窗：矩形外框封死四周 + 中间可调密度横条光栅（默认 12 道，支持 4~64 道自由调节）
                float hw = Mathf.Clamp(size * 1.45f, 0.45f, 8.0f);
                float hh = Mathf.Clamp(size * 1.35f, 0.45f, 8.0f);
                AddFrameRects(verts, tris, outer, hw, hh);

                int slatCount = Mathf.Clamp(blindsCount, 4, 64);
                float totalH = hh * 2f;
                float pitch = totalH / slatCount;
                float slatHalfH = pitch * 0.28f; // ~56% 遮光片 + 44% 透光缝，高密度细条纹在软阴影下依然清晰锐利
                for (int i = 0; i < slatCount; i++)
                {
                    float cy = -hh + (i + 0.5f) * pitch;
                    AddBoxQuad(verts, tris, -hw, hw, cy - slatHalfH, cy + slatHalfH);
                }
            }
            else
            {
                // 落日窗格：外框封死四周 + 经典 2x2 十字窗棂
                float hw = Mathf.Clamp(size * 1.05f, 0.35f, 6.5f);
                float hh = Mathf.Clamp(size * 1.40f, 0.45f, 8.0f);
                AddFrameRects(verts, tris, outer, hw, hh);

                float barHalf = Mathf.Max(0.035f, size * 0.055f);
                AddBoxQuad(verts, tris, -barHalf, barHalf, -hh, hh);
                AddBoxQuad(verts, tris, -hw, hw, -barHalf, barHalf);
            }

            mesh.Clear();
            mesh.SetVertices(verts);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
        }

        private static void AddFrameRects(List<Vector3> verts, List<int> tris, float outer, float hw, float hh)
        {
            // 上、下、左、右 4 块超大矩形围出中间 (2*hw x 2*hh) 透光窗口
            AddBoxQuad(verts, tris, -outer, outer, hh, outer);
            AddBoxQuad(verts, tris, -outer, outer, -outer, -hh);
            AddBoxQuad(verts, tris, -outer, -hw, -hh, hh);
            AddBoxQuad(verts, tris, hw, outer, -hh, hh);
        }

        private static void AddBoxQuad(List<Vector3> verts, List<int> tris, float x0, float x1, float y0, float y1)
        {
            int b = verts.Count;
            verts.Add(new Vector3(x0, y0, 0f));
            verts.Add(new Vector3(x1, y0, 0f));
            verts.Add(new Vector3(x1, y1, 0f));
            verts.Add(new Vector3(x0, y1, 0f));
            AddDoubleSidedQuad(tris, b, b + 1, b + 2, b + 3);
        }

        private static void AddDoubleSidedQuad(List<int> tris, int a, int b, int c, int d)
        {
            tris.Add(a); tris.Add(b); tris.Add(c);
            tris.Add(a); tris.Add(c); tris.Add(d);
            tris.Add(a); tris.Add(c); tris.Add(b);
            tris.Add(a); tris.Add(d); tris.Add(c);
        }

        private static void HideAllLights()
        {
            HideGobo();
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
            ToonShadowSoftness = 0.0f;
            OutlineWidthScale = 1.0f;
            OutlineColorMode = 0;
            OutlineColorStrength = 0.85f;
            FogEnabled = false;
            RestoreCharacterLightingSync();
            RestoreAmbientSettingsIfNeeded();
            RestoreFogIfNeeded();
            RestoreSunStateIfNeeded();
            RestoreBuildingShellShadows();
            RestoreUrpMainShadowBoost();
            DestroyGobo();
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
            if (PhotoStudioPlugin.CompareOriginalActive)
            {
                try { PhotoStudioLights.RestoreSunStateIfNeeded(); } catch { }
                return;
            }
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
            try { PhotoStudioLights.ApplyFogOverride(); }
            catch { }
        }
    }

    // UpdateFreeCamera 每帧都会覆写 RenderSettings.fogDensity，在此 Postfix 稳稳保持影棚 3D 氛围雾浓度
    [HarmonyPatch(typeof(UpdateFreeCamera), "UpdateForPlayer")]
    internal static class PpsFreeCameraFogPatch
    {
        private static void Postfix()
        {
            if (!PhotoStudioPlugin.InPhotoMode) return;
            try { PhotoStudioLights.ApplyFogOverride(); }
            catch { }
        }
    }
}
