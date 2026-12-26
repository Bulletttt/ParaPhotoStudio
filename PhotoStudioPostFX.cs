// PhotoStudioPostFX.cs —— v0.5.0 影棚后期调色、HBAO 与智能景深引擎
// 高优先级独立 URP Volume（退出相机模式自动销毁），并修复 Paralives 角色深度写入问题使景深准确锁定角色。
using System;
using System.Collections.Generic;
using System.Reflection;
using HorizonBasedAmbientOcclusion.Universal;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace ParaPhotoStudio
{
    public static class PhotoStudioPostFX
    {
        public static bool Enabled = false;

        // 1) 环境光遮蔽 (HBAO) 与肤色暖调
        public static float HbaoIntensity = 0.80f;       // 0 ~ 2.5
        public static float HbaoRadius = 0.50f;          // 0.15 ~ 1.5m
        public static float ColorBleedSat = 0.00f;       // 0 ~ 3.0（默认关，仅需发丝/暗部赛璐璐透气感时手调）
        public static bool HbaoMultiBounce = true;

        // 2) 基础调色（电影暗部曲线：用 ShadowsMidtonesHighlights 温和概括暗部，用微量正 Lift 托底保持暗部透气不死黑）
        public static bool UseAces = true;
        public static float ShadowDepth = -0.22f;        // ShadowsMidtonesHighlights.shadows: -0.75 ~ +0.40（概括压暗阴影，不剪裁成死黑）
        public static float BlackCrush = 0.014f;         // Lift 暗部托底: -0.08 ~ +0.08（微正值 = 胶片透气暗部，绝不糊成死黑一坨）
        public static float Contrast = 10f;              // -30 ~ +55
        public static float PostExposure = 0.00f;        // -1.5 ~ +1.5
        public static float Saturation = 2f;             // -60 ~ +60
        public static float Temperature = 0f;            // -60 ~ +60
        public static float SkinWarmGamma = 0.04f;       // 0 ~ 0.25

        // 3) 质感与暗角（升级可调泛光阈值与扩散，做出电影柔焦雾光感）
        public static float BloomIntensity = 0.65f;      // 0 ~ 4.0
        public static float BloomThreshold = 0.68f;      // 0.25 ~ 1.40（越低越多亮部产生柔光泛光）
        public static float BloomScatter = 0.80f;        // 0.35 ~ 0.95（越高光晕越柔和弥散）
        public static float VignetteIntensity = 0.30f;   // 0 ~ 0.80
        public static float VignetteSmoothness = 0.62f;  // 0.2 ~ 0.95
        public static float FilmGrain = 0.08f;           // 0 ~ 0.50

        // 4) 色调分离 (Split Toning)
        public static bool UseSplitToning = false;
        public static Color ShadowTint = new Color(0.36f, 0.42f, 0.52f, 1f);
        public static Color HighlightTint = new Color(0.96f, 0.82f, 0.64f, 1f);
        public static float SplitBalance = 0f;           // -80 ~ +80

        // 5) 影棚景深
        public static bool DofEnabled = false;
        public static int DofMode = 0;                   // 0 = 背景虚化 (Gaussian), 1 = 电影虚化 (Bokeh)
        public static bool DofAutoTrack = true;          // 每帧自动追踪锁定角色的真实相机 Z 深度
        public static ulong DofPinnedGuid = 0UL;         // 独立对焦目标：切目标摆位其他角色时不跑焦！
        public static string DofPinnedName = "";
        public static float DofCharMargin = 0.20f;       // Gaussian: 角色背部起虚余量 (-0.40 ~ +2.50m)
        public static float DofFalloff = 1.40f;          // Gaussian: 起虚到满虚过渡距离 (0.20 ~ 6.00m)
        public static float DofGaussianRadius = 1.35f;   // Gaussian: 虚化强度 (0.50 ~ 1.50)
        public static float DofManualFocus = 1.50f;      // 手动对焦距离 (0.30 ~ 15.0m)
        public static float DofBokehOffset = 0.00f;      // Bokeh: 焦面微调 (-0.50 ~ +0.50m)
        public static float DofFocalLength = 55f;        // Bokeh: 焦距 mm (20 ~ 200)
        public static float DofAperture = 3.6f;          // Bokeh: 光圈 f/ (1.2 ~ 16.0)

        public static float LastFaceZ = -1f;
        public static float LastDofStartZ = -1f;
        public static float LastDofEndZ = -1f;

        public static string ActiveGradeName = "默认";
        public static string LastError = "";
        public static int ShutterUltraScale = 1; // 快门单帧超清倍率（>1 时临时升至全分辨率最高档 HBAO，拍完瞬间还原）
        public static bool SuppressBackdropBleedEffects = false; // 透明抠图瞬间临时关闭 Bloom/暗角/颗粒/景深，保留调色与 HBAO

        private static GameObject _volGo = null;
        private static Volume _vol = null;
        private static VolumeProfile _profile = null;
        private static HBAO _hbao = null;
        private static Tonemapping _tonemap = null;
        private static ColorAdjustments _colorAdj = null;
        private static ShadowsMidtonesHighlights _smh = null;
        private static LiftGammaGain _lgg = null;
        private static WhiteBalance _wb = null;
        private static SplitToning _split = null;
        private static Bloom _bloom = null;
        private static Vignette _vignette = null;
        private static FilmGrain _grain = null;
        private static DepthOfField _dof = null;
        private static ChromaticAberration _chroma = null;
        private static LensDistortion _lensDist = null;
        private static ColorLookup _colorLookup = null;
        private static bool _loggedLutDiag = false;

        // 角色深度写入修复（解决 Paralives 角色未写入 _CameraDepthTexture 导致景深把角色连同背景一起糊掉的问题）
        private static readonly FieldInfo FiCopyDepthMode = typeof(UniversalRenderer).GetField("m_CopyDepthMode", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiDepthPriming = typeof(UniversalRenderer).GetField("m_DepthPrimingMode", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiPrepassMask = typeof(UniversalRenderer).GetField("<prepassLayerMask>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiOpaqueMask = typeof(UniversalRenderer).GetField("<opaqueLayerMask>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiTransMask = typeof(UniversalRenderer).GetField("<transparentLayerMask>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);

        private static bool _loggedDepthDiag = false;
        private static bool _urPatched = false;
        private static UniversalRenderer _patchedUr = null;
        private static object _origCopyDepthMode = null;
        private static object _origPrepassMask = null;
        private static readonly Dictionary<Material, bool> SavedMatDepthPass = new Dictionary<Material, bool>();
        private static readonly Dictionary<Material, int> SavedMatRenderQueue = new Dictionary<Material, int>();
        private static readonly Dictionary<int, GameObject> DepthProxies = new Dictionary<int, GameObject>();
        private static Material _depthOnlyProxyMat = null;

        public static void ResetSessionDiag()
        {
            _loggedDepthDiag = false;
            _loggedLutDiag = false;
            LastError = "";
        }

        public static void ResetToVanilla()
        {
            Enabled = false;
            ActiveGradeName = "默认";
            HbaoIntensity = 0.80f;
            HbaoRadius = 0.50f;
            ColorBleedSat = 0.00f;
            HbaoMultiBounce = true;
            UseAces = true;
            ShadowDepth = -0.22f;
            BlackCrush = 0.014f;
            Contrast = 10f;
            PostExposure = 0f;
            Saturation = 2f;
            Temperature = 0f;
            SkinWarmGamma = 0.04f;
            BloomIntensity = 0.65f;
            BloomThreshold = 0.68f;
            BloomScatter = 0.80f;
            VignetteIntensity = 0.30f;
            VignetteSmoothness = 0.62f;
            FilmGrain = 0.08f;
            UseSplitToning = false;
            SplitBalance = 0f;
            LastError = "";
            if (!DofEnabled) DestroyVolume();
        }

        public static void ResetDofDefaults()
        {
            DofMode = 0;
            DofAutoTrack = true;
            DofCharMargin = 0.20f;
            DofFalloff = 1.40f;
            DofGaussianRadius = 1.35f;
            DofManualFocus = 1.50f;
            DofBokehOffset = 0.00f;
            DofFocalLength = 55f;
            DofAperture = 3.6f;
        }

        // 0 = 伦勃朗, 1 = 落日暖调, 2 = 暗调青金, 3 = 冷绿逆光, 4 = 重置还原, 5 = 赛博霓虹
        public static void ApplyGradePreset(int idx)
        {
            if (idx == 4)
            {
                ResetToVanilla();
                PhotoStudioPlugin.LogBoth("[PostFX] Reset to vanilla.");
                return;
            }

            Enabled = true;
            UseAces = true;
            HbaoMultiBounce = true;

            if (idx == 0)
            {
                ActiveGradeName = "伦勃朗";
                HbaoIntensity = 0.65f;
                HbaoRadius = 0.48f;
                ColorBleedSat = 0.00f;
                ShadowDepth = -0.18f;
                BlackCrush = 0.012f;
                Contrast = 8f;
                PostExposure = 0.08f;
                Saturation = 2f;
                Temperature = 4f;
                SkinWarmGamma = 0.04f;
                BloomIntensity = 0.70f;
                BloomThreshold = 0.68f;
                BloomScatter = 0.80f;
                VignetteIntensity = 0.24f;
                VignetteSmoothness = 0.66f;
                FilmGrain = 0.06f;
                UseSplitToning = true;
                ShadowTint = new Color(0.44f, 0.48f, 0.56f, 1f);
                HighlightTint = new Color(0.96f, 0.90f, 0.82f, 1f);
                SplitBalance = -10f;
            }
            else if (idx == 1)
            {
                ActiveGradeName = "落日暖调";
                HbaoIntensity = 0.75f;
                HbaoRadius = 0.52f;
                ColorBleedSat = 0.00f;
                ShadowDepth = -0.28f;
                BlackCrush = 0.014f;
                Contrast = 12f;
                PostExposure = 0.06f;
                Saturation = 6f;
                Temperature = 14f;
                SkinWarmGamma = 0.05f;
                BloomIntensity = 1.10f;
                BloomThreshold = 0.62f;
                BloomScatter = 0.84f;
                VignetteIntensity = 0.30f;
                VignetteSmoothness = 0.68f;
                FilmGrain = 0.06f;
                UseSplitToning = true;
                ShadowTint = new Color(0.38f, 0.36f, 0.50f, 1f);
                HighlightTint = new Color(0.98f, 0.76f, 0.50f, 1f);
                SplitBalance = 6f;
            }
            else if (idx == 2)
            {
                ActiveGradeName = "暗调青金";
                HbaoIntensity = 0.80f;
                HbaoRadius = 0.54f;
                ColorBleedSat = 0.00f;
                ShadowDepth = -0.06f;
                BlackCrush = 0.012f;
                Contrast = 14f;
                PostExposure = -0.02f;
                Saturation = 2f;
                Temperature = 6f;
                SkinWarmGamma = 0.04f;
                BloomIntensity = 1.05f;
                BloomThreshold = 0.62f;
                BloomScatter = 0.84f;
                VignetteIntensity = 0.36f;
                VignetteSmoothness = 0.65f;
                FilmGrain = 0.08f;
                UseSplitToning = true;
                ShadowTint = new Color(0.32f, 0.46f, 0.48f, 1f);
                HighlightTint = new Color(0.96f, 0.82f, 0.60f, 1f);
                SplitBalance = -12f;
            }
            else if (idx == 3)
            {
                ActiveGradeName = "冷绿逆光";
                HbaoIntensity = 0.85f;
                HbaoRadius = 0.55f;
                ColorBleedSat = 0.00f;
                ShadowDepth = 0.24f;
                BlackCrush = 0.000f;
                Contrast = 15f;
                PostExposure = -0.15f;
                Saturation = 2.7f;
                Temperature = -6f;
                SkinWarmGamma = 0.03f;
                BloomIntensity = 1.35f;
                BloomThreshold = 0.58f;
                BloomScatter = 0.86f;
                VignetteIntensity = 0.38f;
                VignetteSmoothness = 0.59f;
                FilmGrain = 0.08f;
                UseSplitToning = true;
                ShadowTint = new Color(0.28f, 0.44f, 0.36f, 1f);
                HighlightTint = new Color(0.96f, 0.88f, 0.70f, 1f);
                SplitBalance = 1.55f;
            }
            else if (idx == 5)
            {
                ActiveGradeName = "赛博霓虹";
                HbaoIntensity = 0.80f;
                HbaoRadius = 0.54f;
                ColorBleedSat = 0.00f;
                ShadowDepth = -0.30f;
                BlackCrush = 0.016f;
                Contrast = 12f;
                PostExposure = 0.06f;
                Saturation = 8f;
                Temperature = -6f;
                SkinWarmGamma = 0.02f;
                BloomIntensity = 1.30f;
                BloomThreshold = 0.60f;
                BloomScatter = 0.85f;
                VignetteIntensity = 0.32f;
                VignetteSmoothness = 0.68f;
                FilmGrain = 0.08f;
                UseSplitToning = true;
                ShadowTint = new Color(0.28f, 0.38f, 0.54f, 1f);
                HighlightTint = new Color(0.96f, 0.56f, 0.78f, 1f);
                SplitBalance = 0f;
            }

            PhotoStudioPlugin.LogBoth("[PostFX] Applied grade: " + ActiveGradeName);
        }

        private static void EnsureCharacterDepthWrite(Camera cam)
        {
            if (cam == null) return;
            try
            {
                UniversalAdditionalCameraData uacd = cam.GetUniversalAdditionalCameraData();
                UniversalRenderer ur = uacd != null ? (uacd.scriptableRenderer as UniversalRenderer) : null;

                int charLayerBits = 0;
                List<SkinnedMeshRenderer> charSmrs = new List<SkinnedMeshRenderer>();

                CharacterManager cm = CharacterManager.Instance;
                if (cm != null && cm.PhotoModeDuplicatedCharacterVisuals != null)
                {
                    Vector3 cPos = cam.transform.position;
                    foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
                    {
                        CharacterVisual vis = kv.Value;
                        if (vis == null || !vis.gameObject.activeInHierarchy) continue;
                        if ((vis.transform.position - cPos).sqrMagnitude > 15f * 15f) continue;

                        SkinnedMeshRenderer[] smrs = vis.GetComponentsInChildren<SkinnedMeshRenderer>(false);
                        for (int i = 0; i < smrs.Length; i++)
                        {
                            SkinnedMeshRenderer smr = smrs[i];
                            if (smr == null || !smr.enabled || smr.sharedMesh == null) continue;
                            if (smr.gameObject.name == "__PPS_CharDepthProxy") continue;
                            charSmrs.Add(smr);
                            charLayerBits |= (1 << smr.gameObject.layer);
                        }
                    }
                }

                if (!_loggedDepthDiag)
                {
                    _loggedDepthDiag = true;
                    string urInfo = "UR=null";
                    if (ur != null)
                    {
                        object cdm = FiCopyDepthMode != null ? FiCopyDepthMode.GetValue(ur) : "?";
                        object dp = FiDepthPriming != null ? FiDepthPriming.GetValue(ur) : "?";
                        object pm = FiPrepassMask != null ? FiPrepassMask.GetValue(ur) : "?";
                        object om = FiOpaqueMask != null ? FiOpaqueMask.GetValue(ur) : "?";
                        object tm = FiTransMask != null ? FiTransMask.GetValue(ur) : "?";
                        urInfo = "copyDepth=" + cdm + " priming=" + dp
                            + " prepassMask=" + (pm is LayerMask ? ((LayerMask)pm).value.ToString() : pm.ToString())
                            + " opaqueMask=" + (om is LayerMask ? ((LayerMask)om).value.ToString() : om.ToString())
                            + " transMask=" + (tm is LayerMask ? ((LayerMask)tm).value.ToString() : tm.ToString());
                    }
                    PhotoStudioPlugin.LogBoth("[DepthDiag] " + urInfo + " smrs=" + charSmrs.Count);

                    int logMax = Mathf.Min(charSmrs.Count, 4);
                    for (int i = 0; i < logMax; i++)
                    {
                        SkinnedMeshRenderer smr = charSmrs[i];
                        Material mat = smr.sharedMaterial;
                        string shName = (mat != null && mat.shader != null) ? mat.shader.name : "null";
                        int rq = mat != null ? mat.renderQueue : -1;
                        int pDo = mat != null ? mat.FindPass("DepthOnly") : -1;
                        int pDn = mat != null ? mat.FindPass("DepthNormals") : -1;
                        bool doEn = mat != null && pDo >= 0 && mat.GetShaderPassEnabled("DepthOnly");
                        string rtag = mat != null ? mat.GetTag("RenderType", false, "") : "";
                        PhotoStudioPlugin.LogBoth("[DepthDiag] smr[" + i + "] name=" + smr.name
                            + " layer=" + smr.gameObject.layer + "(" + LayerMask.LayerToName(smr.gameObject.layer) + ")"
                            + " shader=" + shName + " rq=" + rq + " tag=" + rtag
                            + " DepthOnly=" + pDo + "(en=" + doEn + ") DepthNormals=" + pDn);
                    }
                }

                // 1) 修复 UniversalRenderer：将角色层纳入 prepassLayerMask，并将 AfterOpaques 提升为 AfterTransparents
                if (ur != null && !_urPatched)
                {
                    _patchedUr = ur;
                    if (FiCopyDepthMode != null)
                    {
                        _origCopyDepthMode = FiCopyDepthMode.GetValue(ur);
                        if (_origCopyDepthMode is CopyDepthMode && (CopyDepthMode)_origCopyDepthMode == CopyDepthMode.AfterOpaques)
                            FiCopyDepthMode.SetValue(ur, CopyDepthMode.AfterTransparents);
                    }
                    if (FiPrepassMask != null && charLayerBits != 0)
                    {
                        _origPrepassMask = FiPrepassMask.GetValue(ur);
                        if (_origPrepassMask is LayerMask)
                        {
                            LayerMask pm = (LayerMask)_origPrepassMask;
                            if ((pm.value & charLayerBits) != charLayerBits)
                            {
                                LayerMask updated = pm.value | charLayerBits;
                                FiPrepassMask.SetValue(ur, updated);
                            }
                        }
                    }
                    _urPatched = true;
                }

                // 2) 核心破局：Paralives 的 ToonLitWithOutline 默认 rq=3000（透明队列），绕过了 CopyDepthPass 与 HBAO！
                //    将角色不透明材质的 renderQueue 临时拉回 2450（AlphaTest，<=2500），即可同时打通景深锁焦 + HBAO + 色彩溢色！
                for (int i = 0; i < charSmrs.Count; i++)
                {
                    SkinnedMeshRenderer smr = charSmrs[i];
                    Material mat = smr.sharedMaterial;
                    if (mat != null)
                    {
                        string sn = mat.shader != null ? (mat.shader.name ?? "") : "";
                        string rtag = mat.GetTag("RenderType", false, "");
                        bool isCharOpaque = (sn.IndexOf("ToonLit", StringComparison.OrdinalIgnoreCase) >= 0)
                            || string.Equals(rtag, "Opaque", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(rtag, "TransparentCutout", StringComparison.OrdinalIgnoreCase);

                        if (isCharOpaque && mat.renderQueue > 2500)
                        {
                            if (!SavedMatRenderQueue.ContainsKey(mat))
                                SavedMatRenderQueue[mat] = mat.renderQueue;
                            mat.renderQueue = 2450;
                        }

                        int pDo = mat.FindPass("DepthOnly");
                        if (pDo >= 0)
                        {
                            if (!mat.GetShaderPassEnabled("DepthOnly"))
                            {
                                if (!SavedMatDepthPass.ContainsKey(mat))
                                    SavedMatDepthPass[mat] = false;
                                mat.SetShaderPassEnabled("DepthOnly", true);
                            }
                            continue;
                        }
                    }

                    // 着色器本身无 DepthOnly Pass：挂一层不可见深度代理（Layer 0，禁用全部颜色 Pass，仅写深度与法线）
                    int id = smr.GetInstanceID();
                    GameObject existing;
                    if (DepthProxies.TryGetValue(id, out existing) && existing != null) continue;

                    Material proxyMat = GetOrCreateDepthProxyMat();
                    if (proxyMat == null) continue;

                    GameObject pGo = new GameObject("__PPS_CharDepthProxy");
                    pGo.layer = 0;
                    pGo.transform.SetParent(smr.transform, false);
                    pGo.transform.localPosition = Vector3.zero;
                    pGo.transform.localRotation = Quaternion.identity;
                    pGo.transform.localScale = Vector3.one;

                    SkinnedMeshRenderer pSmr = pGo.AddComponent<SkinnedMeshRenderer>();
                    pSmr.sharedMesh = smr.sharedMesh;
                    pSmr.bones = smr.bones;
                    pSmr.rootBone = smr.rootBone;
                    pSmr.localBounds = smr.localBounds;
                    pSmr.updateWhenOffscreen = true;
                    pSmr.shadowCastingMode = ShadowCastingMode.Off;
                    pSmr.receiveShadows = false;
                    pSmr.sharedMaterial = proxyMat;

                    DepthProxies[id] = pGo;
                }
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[DepthDiag][ERR] " + ex.Message);
            }
        }

        private static Material GetOrCreateDepthProxyMat()
        {
            if (_depthOnlyProxyMat != null) return _depthOnlyProxyMat;
            Shader sh = Shader.Find("Universal Render Pipeline/Unlit");
            if (sh == null) sh = Shader.Find("Universal Render Pipeline/Lit");
            if (sh == null)
            {
                bool unused;
                sh = PhotoStudioMaterials.ResolveRealisticShader(out unused);
            }
            if (sh == null) return null;

            Material m = new Material(sh);
            m.renderQueue = 2000;
            m.SetShaderPassEnabled("UniversalForward", false);
            m.SetShaderPassEnabled("UniversalForwardOnly", false);
            m.SetShaderPassEnabled("SRPDefaultUnlit", false);
            m.SetShaderPassEnabled("GBuffer", false);
            m.SetShaderPassEnabled("ShadowCaster", false);
            m.SetShaderPassEnabled("DepthOnly", true);
            m.SetShaderPassEnabled("DepthNormals", true);
            _depthOnlyProxyMat = m;
            return _depthOnlyProxyMat;
        }

        public static void RestoreCharacterDepthWrite()
        {
            if (_urPatched && _patchedUr != null)
            {
                try
                {
                    if (FiCopyDepthMode != null && _origCopyDepthMode != null)
                        FiCopyDepthMode.SetValue(_patchedUr, _origCopyDepthMode);
                    if (FiPrepassMask != null && _origPrepassMask != null)
                        FiPrepassMask.SetValue(_patchedUr, _origPrepassMask);
                }
                catch { }
            }
            _urPatched = false;
            _patchedUr = null;
            _origCopyDepthMode = null;
            _origPrepassMask = null;

            if (SavedMatRenderQueue.Count > 0)
            {
                foreach (var kv in SavedMatRenderQueue)
                {
                    if (kv.Key != null)
                    {
                        try { kv.Key.renderQueue = kv.Value; } catch { }
                    }
                }
                SavedMatRenderQueue.Clear();
            }

            if (SavedMatDepthPass.Count > 0)
            {
                foreach (var kv in SavedMatDepthPass)
                {
                    if (kv.Key != null)
                    {
                        try { kv.Key.SetShaderPassEnabled("DepthOnly", kv.Value); } catch { }
                    }
                }
                SavedMatDepthPass.Clear();
            }

            if (DepthProxies.Count > 0)
            {
                foreach (var kv in DepthProxies)
                {
                    if (kv.Value != null)
                    {
                        try { UnityEngine.Object.Destroy(kv.Value); } catch { }
                    }
                }
                DepthProxies.Clear();
            }

            if (_depthOnlyProxyMat != null)
            {
                try { UnityEngine.Object.Destroy(_depthOnlyProxyMat); } catch { }
                _depthOnlyProxyMat = null;
            }
        }

        public static void PinDofToCurrentTarget()
        {
            DofPinnedGuid = PhotoStudioPlugin.CurrentFocusGuid;
            DofPinnedName = PhotoStudioPlugin.CurrentFocusName ?? "";
        }

        private static CharacterVisual ResolveDofTarget(CharacterVisual fallback)
        {
            if (DofPinnedGuid == 0UL && PhotoStudioPlugin.CurrentFocusGuid != 0UL)
                PinDofToCurrentTarget();
            if (DofPinnedGuid != 0UL)
            {
                CharacterManager cm = CharacterManager.Instance;
                if (cm != null && cm.PhotoModeDuplicatedCharacterVisuals != null)
                {
                    CharacterVisual v;
                    if (cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(DofPinnedGuid, out v) && v != null && v.gameObject.activeInHierarchy)
                        return v;
                }
            }
            return fallback;
        }

        private static void ComputeCharacterDepth(Camera cam, CharacterVisual target, out float faceZ, out float backZ)
        {
            faceZ = DofManualFocus;
            backZ = DofManualFocus + 0.25f;
            if (cam == null || target == null) return;

            Vector3 cPos = cam.transform.position;
            Vector3 cFwd = cam.transform.forward;

            Vector3 facePos = target.transform.position + Vector3.up * 1.45f;
            if (target.BoneTransformByName != null)
            {
                BoneTransform bt;
                if (target.BoneTransformByName.TryGetValue("FaceMaster", out bt) && bt != null && bt.Transform != null)
                    facePos = bt.Transform.position;
                else if (target.BoneTransformByName.TryGetValue("Head", out bt) && bt != null && bt.Transform != null)
                    facePos = bt.Transform.position;
            }

            float fz = Vector3.Dot(facePos - cPos, cFwd);
            if (fz < 0.15f) fz = Mathf.Max(0.20f, Vector3.Distance(cPos, facePos));
            faceZ = fz;

            float maxZ = fz + 0.16f;
            if (target.BoneTransformByName != null)
            {
                foreach (var kv in target.BoneTransformByName)
                {
                    BoneTransform bt = kv.Value;
                    if (bt == null || bt.Transform == null) continue;
                    Vector3 bp = bt.Transform.position;
                    if ((bp - facePos).sqrMagnitude > 1.55f * 1.55f) continue;
                    float bz = Vector3.Dot(bp - cPos, cFwd);
                    if (bz > maxZ && bz <= fz + 0.65f)
                        maxZ = bz;
                }
            }
            backZ = maxZ + 0.10f;
        }

        public static void UpdatePostFX(bool photoModeActive, Camera cam, CharacterVisual target)
        {
            bool fxStyleOn = PhotoStudioFxFilters.StyleMode != 0
                && PhotoStudioFxFilters.StyleIntensity > 0.01f;

            if (!photoModeActive || (!Enabled && !DofEnabled && !fxStyleOn))
            {
                if (_volGo != null) DestroyVolume();
                else RestoreCharacterDepthWrite();
                LastFaceZ = -1f;
                LastDofStartZ = -1f;
                LastDofEndZ = -1f;
                return;
            }

            try
            {
                EnsureVolume();
                if (_vol == null || _profile == null) return;

                bool needDepthFix = DofEnabled || (Enabled && HbaoIntensity > 0.01f);
                if (needDepthFix) EnsureCharacterDepthWrite(cam);
                else RestoreCharacterDepthWrite();

                if (PhotoStudioPlugin.CompareOriginalActive)
                {
                    _vol.weight = 0f;
                    return;
                }

                _vol.weight = 1f;
                _vol.priority = 9999f;

                // 当玩家启用官方或第三方滤镜 MOD 时，按其实际使用的组件位掩码智能让位，
                // 确保滤镜 MOD 100% 原味生效，同时继续保留我们的 HBAO、影棚景深与灯光！
                int yieldMask = PhotoStudioFxFilters.ActiveOfficialYieldMask;

                if (Enabled)
                {
                    if (_hbao != null)
                    {
                        bool aoOn = HbaoIntensity > 0.01f;
                        _hbao.active = aoOn;
                        _hbao.EnableHBAO(aoOn);
                        if (aoOn)
                        {
                            bool ultraShutter = ShutterUltraScale > 1;
                            _hbao.preset.Override(HBAO.Preset.Custom);
                            _hbao.mode.Override(HBAO.Mode.Normal);
                            _hbao.quality.Override(ultraShutter ? HBAO.Quality.Highest : HBAO.Quality.Medium);
                            _hbao.resolution.Override(ultraShutter ? HBAO.Resolution.Full : HBAO.Resolution.Half);
                            _hbao.blurType.Override(ultraShutter ? HBAO.BlurType.Narrow : HBAO.BlurType.Medium);
                            _hbao.temporalFilterEnabled.Override(false);
                            _hbao.intensity.Override(Mathf.Clamp(HbaoIntensity, 0f, 3.0f));
                            _hbao.radius.Override(Mathf.Clamp(HbaoRadius, 0.1f, 2f));
                            _hbao.bias.Override(0.10f);
                            _hbao.maxRadiusPixels.Override(ultraShutter ? Mathf.Min(256f, 64f * ShutterUltraScale) : 64f);
                            _hbao.baseColor.Override(new Color(0.04f, 0.035f, 0.045f, 1f));
                            _hbao.EnableMultiBounce(HbaoMultiBounce);
                            _hbao.multiBounceInfluence.Override(0.85f);
                            bool bleedOn = ColorBleedSat > 0.02f;
                            _hbao.EnableColorBleeding(bleedOn);
                            _hbao.saturation.Override(Mathf.Clamp(ColorBleedSat, 0f, 3.0f));
                            // 保持较高 brightnessMask，让溢色主要作用于发丝/深暗部带来赛璐璐透气感，绝不把亮部皮肤和衣服染脏！
                            float bMask = bleedOn ? Mathf.Lerp(0.94f, 0.56f, Mathf.Clamp01(ColorBleedSat / 3.0f)) : 1.0f;
                            _hbao.brightnessMask.Override(bMask);
                            _hbao.brightnessMaskRange.Override(new Vector2(0f, bleedOn ? 0.88f : 0.5f));
                        }
                    }

                    if (_tonemap != null)
                    {
                        bool allow = (yieldMask & 1024) == 0;
                        _tonemap.active = allow && UseAces;
                        if (_tonemap.active) _tonemap.mode.Override(TonemappingMode.ACES);
                    }

                    if (_colorAdj != null)
                    {
                        bool allow = (yieldMask & 2) == 0;
                        _colorAdj.active = allow;
                        if (allow)
                        {
                            _colorAdj.postExposure.Override(PostExposure);
                            _colorAdj.contrast.Override(Contrast);
                            _colorAdj.saturation.Override(Saturation);
                        }
                    }

                    if (_smh != null)
                    {
                        bool smhOn = (yieldMask & 16384) == 0 && Mathf.Abs(ShadowDepth) > 0.005f;
                        _smh.active = smhOn;
                        if (smhOn)
                        {
                            float sd = Mathf.Clamp(ShadowDepth, -0.75f, 0.45f);
                            _smh.shadows.Override(new Vector4(1f, 1f, 1f, sd));
                            _smh.midtones.Override(new Vector4(1f, 1f, 1f, 0f));
                            _smh.highlights.Override(new Vector4(1f, 1f, 1f, 0.06f));
                            _smh.shadowsStart.Override(0f);
                            _smh.shadowsEnd.Override(0.34f);
                            _smh.highlightsStart.Override(0.55f);
                            _smh.highlightsEnd.Override(1.0f);
                        }
                    }

                    if (_lgg != null)
                    {
                        bool allow = (yieldMask & 32768) == 0;
                        _lgg.active = allow;
                        if (allow)
                        {
                            float l = Mathf.Clamp(BlackCrush, -0.08f, 0.08f);
                            _lgg.lift.Override(new Vector4(1f, 1f, 1f, l));
                            float sw = Mathf.Clamp(SkinWarmGamma, 0f, 0.30f);
                            _lgg.gamma.Override(new Vector4(1f + sw * 0.45f, 1f + sw * 0.12f, 1f - sw * 0.12f, 0f));
                            _lgg.gain.Override(new Vector4(1f, 1f, 1f, 0f));
                        }
                    }

                    if (_wb != null)
                    {
                        bool allow = (yieldMask & 2048) == 0;
                        _wb.active = allow && Mathf.Abs(Temperature) > 0.5f;
                        if (_wb.active)
                        {
                            _wb.temperature.Override(Temperature);
                            _wb.tint.Override(0f);
                        }
                    }

                    if (_split != null)
                    {
                        bool allow = (yieldMask & 512) == 0;
                        _split.active = allow && UseSplitToning;
                        if (_split.active)
                        {
                            _split.shadows.Override(ShadowTint);
                            _split.highlights.Override(HighlightTint);
                            _split.balance.Override(SplitBalance);
                        }
                    }

                    if (_bloom != null)
                    {
                        bool allow = (yieldMask & 4) == 0;
                        _bloom.active = allow && !SuppressBackdropBleedEffects && BloomIntensity > 0.01f;
                        if (_bloom.active)
                        {
                            _bloom.intensity.Override(Mathf.Clamp(BloomIntensity, 0f, 5f));
                            _bloom.threshold.Override(Mathf.Clamp(BloomThreshold, 0.15f, 2f));
                            _bloom.scatter.Override(Mathf.Clamp(BloomScatter, 0.25f, 0.98f));
                            _bloom.tint.Override(Color.white);
                            _bloom.highQualityFiltering.Override(true);
                        }
                    }

                    if (_vignette != null)
                    {
                        bool allow = (yieldMask & 1) == 0;
                        _vignette.active = allow && !SuppressBackdropBleedEffects && VignetteIntensity > 0.01f;
                        if (_vignette.active)
                        {
                            _vignette.intensity.Override(Mathf.Clamp(VignetteIntensity, 0f, 0.85f));
                            _vignette.smoothness.Override(Mathf.Clamp(VignetteSmoothness, 0.15f, 1f));
                            _vignette.color.Override(Color.black);
                        }
                    }

                    if (_grain != null)
                    {
                        bool allow = (yieldMask & 128) == 0;
                        _grain.active = allow && !SuppressBackdropBleedEffects && FilmGrain > 0.01f;
                        if (_grain.active)
                        {
                            _grain.intensity.Override(FilmGrain);
                            _grain.response.Override(0.85f);
                            _grain.type.Override(FilmGrainLookup.Medium1);
                        }
                    }
                }
                else
                {
                    if (_hbao != null) { _hbao.active = false; _hbao.EnableHBAO(false); }
                    if (_tonemap != null) _tonemap.active = false;
                    if (_colorAdj != null) _colorAdj.active = false;
                    if (_smh != null) _smh.active = false;
                    if (_lgg != null) _lgg.active = false;
                    if (_wb != null) _wb.active = false;
                    if (_split != null) _split.active = false;
                    if (_bloom != null) _bloom.active = false;
                    if (_vignette != null) _vignette.active = false;
                    if (_grain != null) _grain.active = false;
                }

                // 叠加「风格滤镜」的原生 GPU 3D LUT 与物理光学漫射（关闭滤镜即刻 100% 无痕还原，绝不污染用户原有调色参数！）
                if (_colorLookup != null) _colorLookup.active = false;
                if (_chroma != null) _chroma.active = false;
                if (_lensDist != null) _lensDist.active = false;
                if (fxStyleOn)
                {
                    ApplyFxFilterPostLayer(
                        PhotoStudioFxFilters.StyleMode,
                        Mathf.Clamp01(PhotoStudioFxFilters.StyleIntensity),
                        Mathf.Clamp(PhotoStudioFxFilters.BloomGlow, 0f, 2f),
                        SuppressBackdropBleedEffects);
                }

                if (_dof != null)
                {
                    bool dofNow = DofEnabled && !SuppressBackdropBleedEffects;
                    _dof.active = dofNow;
                    if (dofNow)
                    {
                        CharacterVisual dofTarget = ResolveDofTarget(target);
                        float faceZ, backZ;
                        ComputeCharacterDepth(cam, dofTarget, out faceZ, out backZ);
                        LastFaceZ = faceZ;

                        if (DofMode == 0)
                        {
                            float startZ = (DofAutoTrack && dofTarget != null) ? (backZ + DofCharMargin) : DofManualFocus;
                            startZ = Mathf.Max(0.15f, startZ);
                            float endZ = startZ + Mathf.Max(0.15f, DofFalloff);

                            _dof.mode.Override(DepthOfFieldMode.Gaussian);
                            _dof.gaussianStart.Override(startZ);
                            _dof.gaussianEnd.Override(endZ);
                            _dof.gaussianMaxRadius.Override(Mathf.Clamp(DofGaussianRadius, 0.5f, 1.5f));
                            _dof.highQualitySampling.Override(true);

                            LastDofStartZ = startZ;
                            LastDofEndZ = endZ;
                        }
                        else
                        {
                            float focusZ = (DofAutoTrack && dofTarget != null) ? (faceZ + DofBokehOffset) : DofManualFocus;
                            focusZ = Mathf.Max(0.15f, focusZ);

                            _dof.mode.Override(DepthOfFieldMode.Bokeh);
                            _dof.focusDistance.Override(focusZ);
                            _dof.focalLength.Override(Mathf.Clamp(DofFocalLength, 10f, 300f));
                            _dof.aperture.Override(Mathf.Clamp(DofAperture, 1.0f, 32f));
                            _dof.bladeCount.Override(7);
                            _dof.bladeCurvature.Override(1f);
                            _dof.bladeRotation.Override(0f);

                            LastDofStartZ = focusZ;
                            LastDofEndZ = -1f;
                        }
                    }
                    else
                    {
                        LastFaceZ = -1f;
                        LastDofStartZ = -1f;
                        LastDofEndZ = -1f;
                    }
                }

                LastError = "";
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + ": " + ex.Message;
                PhotoStudioPlugin.LogBoth("[PostFX][ERR] " + ex);
            }
        }

        private static void EnsureVolume()
        {
            if (_volGo != null && _vol != null && _profile != null) return;

            _volGo = new GameObject("__PPS_CinemaVolume");
            _vol = _volGo.AddComponent<Volume>();
            _vol.isGlobal = true;
            _vol.priority = 9999f;
            _vol.weight = 1f;

            _profile = ScriptableObject.CreateInstance<VolumeProfile>();
            _vol.sharedProfile = _profile;

            _hbao = _profile.Add<HBAO>(true);
            _tonemap = _profile.Add<Tonemapping>(true);
            _colorAdj = _profile.Add<ColorAdjustments>(true);
            _smh = _profile.Add<ShadowsMidtonesHighlights>(true);
            _lgg = _profile.Add<LiftGammaGain>(true);
            _wb = _profile.Add<WhiteBalance>(true);
            _split = _profile.Add<SplitToning>(true);
            _bloom = _profile.Add<Bloom>(true);
            _vignette = _profile.Add<Vignette>(true);
            _grain = _profile.Add<FilmGrain>(true);
            _dof = _profile.Add<DepthOfField>(true);
            _dof.active = false;
            _chroma = _profile.Add<ChromaticAberration>(true);
            _chroma.active = false;
            _lensDist = _profile.Add<LensDistortion>(true);
            _lensDist.active = false;
            _colorLookup = _profile.Add<ColorLookup>(true);
            _colorLookup.active = false;
        }

        private static void ApplyFxFilterPostLayer(int mode, float s, float bloomGlow, bool suppressBleed)
        {
            // 1) 绑定 URP 原生 3D LUT（纯 GPU UberPost 逐像素查找，零贴纸、零抠图溢边）
            if (_colorLookup != null)
            {
                Texture2D lutTex = PhotoStudioFxFilters.GetOrBuildLutTexture(mode);
                if (lutTex != null)
                {
                    _colorLookup.texture.Override(lutTex);
                    _colorLookup.contribution.Override(s);
                    bool valid = _colorLookup.ValidateLUT();
                    _colorLookup.active = valid;
                    if (!_loggedLutDiag)
                    {
                        _loggedLutDiag = true;
                        PhotoStudioPlugin.LogBoth("[FxFilter] GPU 3D LUT mode=" + mode
                            + " tex=" + lutTex.width + "x" + lutTex.height + " valid=" + valid);
                    }
                }
            }

            // 透明抠图瞬间保留 3D LUT 色彩一致，跳过会向透明边缘溢出的 Bloom / 色散 / 暗角 / 颗粒
            // 1..6 为「日常调色（纯改色）」滤镜：只做干净 3D LUT 色彩映射，绝不强行叠加泛光或颗粒
            if (suppressBleed || mode <= PhotoStudioFxFilters.EverydayCount) return;

            float baseExp = Enabled ? PostExposure : 0f;
            float baseCon = Enabled ? Contrast : 0f;
            float baseSat = Enabled ? Saturation : 0f;
            float baseBloomI = Enabled ? Mathf.Clamp(BloomIntensity, 0f, 5f) : 0f;
            float baseBloomT = Enabled ? Mathf.Clamp(BloomThreshold, 0.15f, 2f) : 1.0f;
            float baseBloomS = Enabled ? Mathf.Clamp(BloomScatter, 0.25f, 0.98f) : 0.65f;
            float baseGrain = Enabled ? FilmGrain : 0f;
            float baseVig = Enabled ? VignetteIntensity : 0f;

            // 保证电影高光柔顺滚降，避免高强泛光把肤色或白衣烧成刺眼死白
            if (_tonemap != null && !Enabled && (mode == 7 || mode == 10 || mode == 12))
            {
                _tonemap.active = true;
                _tonemap.mode.Override(TonemappingMode.ACES);
            }

            if (mode == 7) // 流金暖光（真实物理高光暖金宽幅漫射 + 微抬通透曝光）
            {
                if (_colorAdj != null)
                {
                    _colorAdj.active = true;
                    _colorAdj.postExposure.Override(Mathf.Clamp(baseExp + 0.14f * s, -2f, 2f));
                    _colorAdj.contrast.Override(baseCon);
                    _colorAdj.saturation.Override(baseSat);
                }
                if (_bloom != null && bloomGlow > 0.01f)
                {
                    float thr = Mathf.Clamp(0.46f - (bloomGlow - 1f) * 0.12f, 0.24f, 0.72f);
                    _bloom.active = true;
                    _bloom.intensity.Override(Mathf.Clamp(baseBloomI + 1.45f * s * bloomGlow, 0f, 5f));
                    _bloom.threshold.Override(Mathf.Min(baseBloomT, Mathf.Lerp(0.92f, thr, s)));
                    _bloom.scatter.Override(Mathf.Max(baseBloomS, Mathf.Lerp(0.70f, 0.90f, s)));
                    _bloom.tint.Override(Color.Lerp(Color.white, new Color(1.00f, 0.79f, 0.36f, 1f), s));
                    _bloom.highQualityFiltering.Override(true);
                }
            }
            else if (mode == 8) // 绯影留色（清冽银白高光微晕，突出纯红留色层次）
            {
                if (_bloom != null && bloomGlow > 0.01f)
                {
                    float thr = Mathf.Clamp(0.64f - (bloomGlow - 1f) * 0.10f, 0.38f, 0.85f);
                    _bloom.active = true;
                    _bloom.intensity.Override(Mathf.Clamp(baseBloomI + 0.42f * s * bloomGlow, 0f, 5f));
                    _bloom.threshold.Override(Mathf.Min(baseBloomT, Mathf.Lerp(0.95f, thr, s)));
                    _bloom.scatter.Override(Mathf.Max(baseBloomS, Mathf.Lerp(0.66f, 0.78f, s)));
                    _bloom.tint.Override(Color.Lerp(Color.white, new Color(0.98f, 0.97f, 1.00f, 1f), s));
                    _bloom.highQualityFiltering.Override(true);
                }
            }
            else if (mode == 9) // 银盐黑白（银盐高光透亮漫射 + 极细胶片银盐颗粒）
            {
                if (_bloom != null && bloomGlow > 0.01f)
                {
                    float thr = Mathf.Clamp(0.58f - (bloomGlow - 1f) * 0.10f, 0.34f, 0.82f);
                    _bloom.active = true;
                    _bloom.intensity.Override(Mathf.Clamp(baseBloomI + 0.58f * s * bloomGlow, 0f, 5f));
                    _bloom.threshold.Override(Mathf.Min(baseBloomT, Mathf.Lerp(0.95f, thr, s)));
                    _bloom.scatter.Override(Mathf.Max(baseBloomS, Mathf.Lerp(0.68f, 0.84f, s)));
                    _bloom.tint.Override(Color.Lerp(Color.white, new Color(0.96f, 0.98f, 1.00f, 1f), s));
                    _bloom.highQualityFiltering.Override(true);
                }
                if (_grain != null)
                {
                    _grain.active = true;
                    _grain.intensity.Override(Mathf.Clamp01(Mathf.Max(baseGrain, 0.14f * s)));
                    _grain.response.Override(0.85f);
                    _grain.type.Override(FilmGrainLookup.Thin1);
                }
            }
            else if (mode == 10) // 白瓷柔光（Black Pro-Mist 1/4 物理级柔焦高光漫射）
            {
                if (_bloom != null && bloomGlow > 0.01f)
                {
                    float thr = Mathf.Clamp(0.48f - (bloomGlow - 1f) * 0.12f, 0.26f, 0.74f);
                    _bloom.active = true;
                    _bloom.intensity.Override(Mathf.Clamp(baseBloomI + 1.15f * s * bloomGlow, 0f, 5f));
                    _bloom.threshold.Override(Mathf.Min(baseBloomT, Mathf.Lerp(0.92f, thr, s)));
                    _bloom.scatter.Override(Mathf.Max(baseBloomS, Mathf.Lerp(0.74f, 0.92f, s)));
                    _bloom.tint.Override(Color.Lerp(Color.white, new Color(1.00f, 0.92f, 0.90f, 1f), s));
                    _bloom.highQualityFiltering.Override(true);
                }
            }
            else if (mode == 11) // 暮紫丝绒（丝绒暗角 + 冷兰微光）
            {
                if (_bloom != null && bloomGlow > 0.01f)
                {
                    float thr = Mathf.Clamp(0.60f - (bloomGlow - 1f) * 0.10f, 0.36f, 0.82f);
                    _bloom.active = true;
                    _bloom.intensity.Override(Mathf.Clamp(baseBloomI + 0.52f * s * bloomGlow, 0f, 5f));
                    _bloom.threshold.Override(Mathf.Min(baseBloomT, Mathf.Lerp(0.94f, thr, s)));
                    _bloom.scatter.Override(Mathf.Max(baseBloomS, Mathf.Lerp(0.68f, 0.82f, s)));
                    _bloom.tint.Override(Color.Lerp(Color.white, new Color(0.96f, 0.88f, 1.00f, 1f), s));
                    _bloom.highQualityFiltering.Override(true);
                }
                if (_vignette != null)
                {
                    _vignette.active = true;
                    _vignette.intensity.Override(Mathf.Max(baseVig, 0.24f * s));
                    _vignette.smoothness.Override(0.70f);
                    _vignette.color.Override(new Color(0.04f, 0.015f, 0.055f, 1f));
                }
            }
            else if (mode == 12) // 夜色霓虹（真光学边缘 RGB 色散 + 轻微广角畸变 + 霓虹泛光 + 数码噪点）
            {
                if (_chroma != null)
                {
                    _chroma.active = true;
                    _chroma.intensity.Override(Mathf.Clamp01(0.42f * s));
                }
                if (_lensDist != null)
                {
                    _lensDist.active = true;
                    _lensDist.intensity.Override(-0.08f * s);
                    _lensDist.scale.Override(1f + 0.025f * s);
                }
                if (_bloom != null && bloomGlow > 0.01f)
                {
                    float thr = Mathf.Clamp(0.54f - (bloomGlow - 1f) * 0.10f, 0.30f, 0.78f);
                    _bloom.active = true;
                    _bloom.intensity.Override(Mathf.Clamp(baseBloomI + 0.95f * s * bloomGlow, 0f, 5f));
                    _bloom.threshold.Override(Mathf.Min(baseBloomT, Mathf.Lerp(0.92f, thr, s)));
                    _bloom.scatter.Override(Mathf.Max(baseBloomS, Mathf.Lerp(0.68f, 0.84f, s)));
                    _bloom.tint.Override(Color.Lerp(Color.white, new Color(0.92f, 0.90f, 1.00f, 1f), s));
                    _bloom.highQualityFiltering.Override(true);
                }
                if (_grain != null)
                {
                    _grain.active = true;
                    _grain.intensity.Override(Mathf.Clamp01(Mathf.Max(baseGrain, 0.22f * s)));
                    _grain.response.Override(0.82f);
                    _grain.type.Override(FilmGrainLookup.Medium2);
                }
            }
        }

        public static void DestroyVolume()
        {
            DofPinnedGuid = 0UL;
            DofPinnedName = "";
            RestoreCharacterDepthWrite();
            if (_profile != null)
            {
                try
                {
                    if (_profile.components != null)
                    {
                        for (int i = 0; i < _profile.components.Count; i++)
                        {
                            if (_profile.components[i] != null)
                                UnityEngine.Object.Destroy(_profile.components[i]);
                        }
                    }
                }
                catch { }
                try { UnityEngine.Object.Destroy(_profile); } catch { }
                _profile = null;
            }
            if (_volGo != null)
            {
                try { UnityEngine.Object.Destroy(_volGo); } catch { }
                _volGo = null;
            }
            _vol = null;
            _hbao = null;
            _tonemap = null;
            _colorAdj = null;
            _smh = null;
            _lgg = null;
            _wb = null;
            _split = null;
            _bloom = null;
            _vignette = null;
            _grain = null;
            _dof = null;
            _chroma = null;
            _lensDist = null;
            _colorLookup = null;
        }
    }
}
