// PhotoStudioFxFilters.cs —— v1.2.0 影棚纯 GPU 3D LUT 滤镜 + 官方/第三方滤镜 MOD 桥接 + 电影画幅引擎
// 架构特点：
// 1) 12 款纯 GPU 原生 3D LUT 滤镜：6 款专为 Paralives 手绘风调校的「日常调色」（纯改色无泛光糊面）
//    + 6 款「风格光学」（3D LUT + 真实物理高光漫射 / 色散 / 颗粒）；
// 2) 直接接入 Paralives 官方 Setting.PostProcessingPresets 与 UIPhotoMode 接口，自动发现并一键启用
//    官方自带滤镜及全部第三方 / 创意工坊滤镜 MOD，且通过组件位掩码智能避让不冲突，与影棚灯光/HBAO/景深无缝共存；
// 3) 纯净哑光黑电影画幅遮幅（2.39:1 / 1.85:1 / 1:1），预览与 1x/2x/3x 超清快门像素级一致。
using System;
using System.Collections.Generic;
using System.Reflection;
using Setting;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace ParaPhotoStudio
{
    public sealed class OfficialFilterEntry
    {
        public ulong Guid;
        public string DisplayName;
        public int ComponentsMask;
        public bool IsDefault;
    }

    public static class PhotoStudioFxFilters
    {
        // ==================== 内置纯 GPU 3D LUT 滤镜 ====================
        // 0 = 无
        // [日常调色 · 纯改色] 1 = 清透日系, 2 = 暖阳奶油, 3 = 富士清新, 4 = 莫兰迪灰, 5 = 森系复古, 6 = 港风暖影
        // [风格光学 · LUT+光学] 7 = 流金暖光, 8 = 绯影留色, 9 = 银盐黑白, 10 = 白瓷柔光, 11 = 暮紫丝绒, 12 = 夜色霓虹
        public const int EverydayCount = 6;
        public const int MaxStyleMode = 12;

        public static int StyleMode = 0;
        public static float StyleIntensity = 0.90f; // 0 ~ 1
        public static float BloomGlow = 1.00f;      // 0 ~ 2（仅作用于 7..12 风格光学滤镜）
        public static float RedRange = 0.60f;       // 0 ~ 1（仅作用于 8=绯影留色，控制全画面红系留色宽容度）

        // ==================== 官方与第三方滤镜 MOD 桥接 ====================
        public static readonly List<OfficialFilterEntry> OfficialEntries = new List<OfficialFilterEntry>();
        public static ulong DefaultOfficialGuid = 0UL;
        public static ulong ActiveOfficialFilterGuid = 0UL;
        public static float ActiveOfficialFilterIntensity = 1.0f;
        public static int ActiveOfficialYieldMask = 0;

        public static bool IsNonDefaultOfficialActive
        {
            get { return ActiveOfficialFilterGuid != 0UL && ActiveOfficialFilterGuid != DefaultOfficialGuid; }
        }

        private static bool _officialLoaded = false;
        private static readonly FieldInfo FiPhotoCurrentData =
            typeof(UIPhotoMode).GetField("_currentData", BindingFlags.NonPublic | BindingFlags.Instance);

        // ==================== 纯净电影画幅遮幅 ====================
        // 0 = 无, 1 = 2.39:1 宽银幕, 2 = 1.85:1 标准电影, 3 = 1:1 方形画幅
        public const int MaxFrameMode = 3;
        public static int FrameMode = 0;

        public static bool AnyActive
        {
            get { return StyleMode != 0 || FrameMode != 0 || IsNonDefaultOfficialActive; }
        }

        public static bool HasScreenFrame
        {
            get { return FrameMode != 0; }
        }

        public static bool IsOpticalStyle(int mode)
        {
            return mode > EverydayCount && mode <= MaxStyleMode;
        }

        // 3D LUT 纹理缓存（按模式惰性烘焙，动态适配当前 URP colorGradingLutSize，销毁时 100% 释放）
        private static readonly Texture2D[] _lutCache = new Texture2D[MaxStyleMode + 1];
        private static int _cachedLutSize = 0;
        private static float _cachedRedRange = -1f;

        // 纯净电影遮幅材质与 2x2 白纹理
        private static Material _matAlpha;
        private static Texture2D _texWhite;

        public static void ResetAll()
        {
            ResetAll(null);
        }

        public static void ResetAll(UIPhotoMode ui)
        {
            StyleMode = 0;
            StyleIntensity = 0.90f;
            BloomGlow = 1.00f;
            RedRange = 0.60f;
            FrameMode = 0;
            if (ui != null) SetOfficialFilter(ui, DefaultOfficialGuid, 1.0f);
            ActiveOfficialFilterGuid = DefaultOfficialGuid;
            ActiveOfficialYieldMask = 0;
        }

        public static void OnPhotoModeEnter()
        {
            RefreshOfficialFilters();
        }

        public static void OnPhotoModeExit()
        {
            ActiveOfficialFilterGuid = 0UL;
            ActiveOfficialYieldMask = 0;
        }

        public static void DisposeAll()
        {
            ClearLutCache();
            SafeDestroy(ref _matAlpha);
            SafeDestroy(ref _texWhite);
            OfficialEntries.Clear();
            _officialLoaded = false;
            ActiveOfficialFilterGuid = 0UL;
            ActiveOfficialYieldMask = 0;
        }

        private static void ClearLutCache()
        {
            for (int i = 0; i < _lutCache.Length; i++)
                SafeDestroy(ref _lutCache[i]);
            _cachedLutSize = 0;
            _cachedRedRange = -1f;
        }

        private static void SafeDestroy<T>(ref T obj) where T : UnityEngine.Object
        {
            if (obj != null)
            {
                try { UnityEngine.Object.Destroy(obj); } catch { }
                obj = null;
            }
        }

        // ==================== 官方与第三方滤镜 MOD 发现与同步 ====================

        public static void EnsureOfficialFiltersLoaded()
        {
            if (!_officialLoaded) RefreshOfficialFilters();
        }

        public static void RefreshOfficialFilters()
        {
            OfficialEntries.Clear();
            _officialLoaded = true;
            try
            {
                PostProcessingPresets pp = Settings.Get<PostProcessingPresets>();
                if (pp == null || pp.AllPostProcessingPresets == null) return;

                ulong defGuid = 0UL;
                try
                {
                    Accessibility acc = Settings.Get<Accessibility>();
                    if (acc != null) defGuid = acc.DefaultPostProcessingPreset;
                }
                catch { }
                DefaultOfficialGuid = defGuid;

                HashSet<ulong> seen = new HashSet<ulong>();
                PostProcessingPreset[] arr = pp.AllPostProcessingPresets;
                for (int i = 0; i < arr.Length; i++)
                {
                    PostProcessingPreset p = arr[i];
                    if (p == null || p.GUID == 0UL || seen.Contains(p.GUID)) continue;
                    seen.Add(p.GUID);

                    string rawName = p.DisplayName ?? "";
                    // 跳过游戏默认底色与无障碍色盲滤镜，保留真正用于摄影创作的官方与第三方 MOD 滤镜
                    if (p.GUID == defGuid
                        || string.Equals(rawName, "Default", StringComparison.OrdinalIgnoreCase)
                        || rawName.StartsWith("ColorBlindness", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string label = ResolveOfficialFilterName(p);
                    OfficialEntries.Add(new OfficialFilterEntry
                    {
                        Guid = p.GUID,
                        DisplayName = label,
                        ComponentsMask = (int)p.Components,
                        IsDefault = false
                    });
                }
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[FxFilter] RefreshOfficialFilters err: " + ex.Message);
            }
        }

        private static string ResolveOfficialFilterName(PostProcessingPreset p)
        {
            string raw = p.DisplayName ?? "";
            if (!string.IsNullOrEmpty(raw))
            {
                try
                {
                    if (TranslationManager.GetTranslationItem(raw) != null)
                    {
                        string tr = TranslationManager.Get(raw);
                        if (!string.IsNullOrEmpty(tr)) return tr;
                    }
                }
                catch { }
                return raw;
            }
            return "Filter " + p.GUID;
        }

        private static UIPhotoModeData GetPhotoModeData(UIPhotoMode ui)
        {
            if (ui == null || FiPhotoCurrentData == null) return null;
            try { return FiPhotoCurrentData.GetValue(ui) as UIPhotoModeData; }
            catch { return null; }
        }

        public static void SelectBuiltInStyle(UIPhotoMode ui, int mode)
        {
            int next = (StyleMode == mode) ? 0 : Mathf.Clamp(mode, 0, MaxStyleMode);
            StyleMode = next;
            if (next != 0 && ui != null)
            {
                // 选中内置滤镜时自动关闭官方/MOD 滤镜，避免两套色彩叠成脏色
                SetOfficialFilter(ui, DefaultOfficialGuid, 1.0f);
            }
        }

        public static void SetOfficialFilter(UIPhotoMode ui, ulong guid, float intensity)
        {
            float w = Mathf.Clamp01(intensity);
            if (guid != 0UL && guid != DefaultOfficialGuid)
            {
                // 选中官方或第三方滤镜 MOD 时自动关闭内置 LUT，完全交还给官方/MOD 滤镜
                StyleMode = 0;
            }

            UIPhotoModeData data = GetPhotoModeData(ui);
            if (data != null)
            {
                data.Filter = guid;
                data.FilterIntensity = w;
            }

            try
            {
                PostProcessingManager ppm = PostProcessingManager.Instance;
                if (ppm != null)
                {
                    ppm.AddFilter(guid, true);
                    if (guid != 0UL) ppm.SetFilterWeight(guid, w);
                }
            }
            catch { }

            SyncOfficialFilterState(ui);
        }

        public static void SetOfficialFilterIntensity(UIPhotoMode ui, float intensity)
        {
            float w = Mathf.Clamp01(intensity);
            UIPhotoModeData data = GetPhotoModeData(ui);
            ulong guid = 0UL;
            if (data != null)
            {
                data.FilterIntensity = w;
                guid = data.Filter;
            }
            if (guid != 0UL)
            {
                try
                {
                    PostProcessingManager ppm = PostProcessingManager.Instance;
                    if (ppm != null) ppm.SetFilterWeight(guid, w);
                }
                catch { }
            }
            ActiveOfficialFilterIntensity = w;
        }

        public static void SyncOfficialFilterState(UIPhotoMode ui)
        {
            UIPhotoModeData data = GetPhotoModeData(ui);
            if (data == null || data.Filter == 0UL)
            {
                ActiveOfficialFilterGuid = 0UL;
                ActiveOfficialFilterIntensity = 1.0f;
                ActiveOfficialYieldMask = 0;
                return;
            }

            ulong guid = data.Filter;
            float w = Mathf.Clamp01(data.FilterIntensity);
            ActiveOfficialFilterGuid = guid;
            ActiveOfficialFilterIntensity = w;

            if (PhotoStudioPlugin.CompareOriginalActive)
            {
                try
                {
                    PostProcessingManager ppm = PostProcessingManager.Instance;
                    if (ppm != null && guid != DefaultOfficialGuid)
                        ppm.SetFilterWeight(guid, 0f);
                }
                catch { }
                ActiveOfficialYieldMask = 0;
                return;
            }
            else if (guid != DefaultOfficialGuid)
            {
                try
                {
                    PostProcessingManager ppm = PostProcessingManager.Instance;
                    if (ppm != null) ppm.SetFilterWeight(guid, w);
                }
                catch { }
            }

            if (StyleMode != 0 || guid == DefaultOfficialGuid || w <= 0.01f)
            {
                ActiveOfficialYieldMask = 0;
                return;
            }

            int mask = 0;
            for (int i = 0; i < OfficialEntries.Count; i++)
            {
                if (OfficialEntries[i].Guid == guid)
                {
                    mask = OfficialEntries[i].ComponentsMask;
                    break;
                }
            }
            if (mask == 0)
            {
                try
                {
                    PostProcessingPresets pp = Settings.Get<PostProcessingPresets>();
                    if (pp != null)
                    {
                        PostProcessingPreset p = pp.GetFilterByGUID(guid);
                        if (p != null) mask = (int)p.Components;
                    }
                }
                catch { }
            }
            ActiveOfficialYieldMask = mask;
        }

        public static void UpdateInPhotoMode(bool photoModeActive, Camera cam, CharacterVisual focus)
        {
            // 保留兼容入口（同步官方/MOD 滤镜状态由带 UIPhotoMode 参数的重载驱动）
        }

        public static void UpdateInPhotoMode(bool photoModeActive, Camera cam, CharacterVisual focus, UIPhotoMode ui)
        {
            if (!photoModeActive)
            {
                ActiveOfficialFilterGuid = 0UL;
                ActiveOfficialYieldMask = 0;
                return;
            }
            EnsureOfficialFiltersLoaded();
            SyncOfficialFilterState(ui);
        }

        // ==================== URP 原生 3D LUT 实时烘焙引擎 ====================

        public static string GetOfficialFilterName(ulong guid)
        {
            if (guid == 0UL) return "";
            for (int i = 0; i < OfficialEntries.Count; i++)
            {
                if (OfficialEntries[i].Guid == guid) return OfficialEntries[i].DisplayName;
            }
            return "";
        }

        public static Texture2D GetOrBuildLutTexture(int mode)
        {
            if (mode < 1 || mode > MaxStyleMode) return null;

            int lutSize = 32;
            try
            {
                UniversalRenderPipelineAsset asset = UniversalRenderPipeline.asset;
                if (asset != null && asset.colorGradingLutSize >= 16)
                    lutSize = asset.colorGradingLutSize;
            }
            catch { }

            if (_cachedLutSize != lutSize)
            {
                ClearLutCache();
                _cachedLutSize = lutSize;
            }

            if (mode == 8 && _lutCache[8] != null && Mathf.Abs(_cachedRedRange - RedRange) > 0.008f)
            {
                SafeDestroy(ref _lutCache[8]);
            }

            if (_lutCache[mode] != null)
                return _lutCache[mode];

            if (mode == 8) _cachedRedRange = RedRange;
            Texture2D tex = BuildStripLut3D(mode, lutSize);
            _lutCache[mode] = tex;
            return tex;
        }

        private static Texture2D BuildStripLut3D(int mode, int n)
        {
            int w = n * n;
            int h = n;
            Color[] px = new Color[w * h];
            float inv = 1f / (n - 1f);

            for (int b = 0; b < n; b++)
            {
                float bf = b * inv;
                int xBase = b * n;
                for (int g = 0; g < n; g++)
                {
                    float gf = g * inv;
                    int rowOffset = g * w + xBase;
                    for (int r = 0; r < n; r++)
                    {
                        float rf = r * inv;
                        float oR, oG, oB;
                        EvalLutPixel(mode, rf, gf, bf, out oR, out oG, out oB);
                        px[rowOffset + r] = new Color(
                            Mathf.Clamp01(oR),
                            Mathf.Clamp01(oG),
                            Mathf.Clamp01(oB),
                            1f);
                    }
                }
            }

            // linear = true：匹配 URP ColorLookup.ValidateLUT() 的 !IsSRGBFormat 校验
            Texture2D tex = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            tex.name = "__PPS_FilterLUT_" + mode + "_" + n;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.anisoLevel = 0;
            tex.SetPixels(px);
            tex.Apply(false, true);
            return tex;
        }

        private static void EvalLutPixel(int mode, float r, float g, float b, out float oR, out float oG, out float oB)
        {
            float lum = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            float sh = 1f - Smoothstep(0.00f, 0.34f, lum);
            float hi = Smoothstep(0.50f, 0.98f, lum);
            float mid = Smoothstep(0.12f, 0.72f, lum);

            float h, s, v;
            RgbToHsv(r, g, b, out h, out s, out v);

            // -------------------- 日常调色（1..6，纯改色，专为手绘赛璐璐优化） --------------------

            if (mode == 1)
            {
                // 1) 清透日系：空气感淡青阴影、通透冷白高光、柔和减饱和，显白清爽
                float r1 = SCurve(Mathf.Clamp01(r * (0.98f + 0.04f * hi) + 0.022f * sh + 0.020f * hi), -0.14f);
                float g1 = SCurve(Mathf.Clamp01(g * (1.01f + 0.03f * hi) + 0.030f * sh + 0.024f * hi), -0.14f);
                float b1 = SCurve(Mathf.Clamp01(b * (1.04f + 0.02f * hi) + 0.044f * sh + 0.026f * hi), -0.14f);
                ScaleSat(r1, g1, b1, 0.86f, out oR, out oG, out oB);
                return;
            }
            if (mode == 2)
            {
                // 2) 暖阳奶油：柔润蜜桃奶油色温、轻盈暖调暗部、百搭室内外人像
                float r1 = SCurve(Mathf.Clamp01(r * (1.04f + 0.05f * hi) + 0.032f * sh + 0.028f * hi), -0.10f);
                float g1 = SCurve(Mathf.Clamp01(g * (1.01f + 0.03f * hi) + 0.024f * sh + 0.020f * hi), -0.10f);
                float b1 = SCurve(Mathf.Clamp01(b * (0.94f + 0.02f * hi) + 0.014f * sh + 0.008f * hi), -0.10f);
                ScaleSat(r1, g1, b1, 0.92f, out oR, out oG, out oB);
                return;
            }
            if (mode == 3)
            {
                // 3) 富士清新：青黛暗部 + 干净白平衡 + 绿叶微青偏移，通透胶片人像
                float fol = Smoothstep(0.16f, 0.25f, h) * (1f - Smoothstep(0.45f, 0.56f, h)) * Smoothstep(0.12f, 0.30f, s);
                HsvToRgb(Wrap01(h + fol * 0.050f), Mathf.Clamp01(s * (0.94f - 0.14f * fol)), v, out r, out g, out b);
                oR = SCurve(Mathf.Clamp01(r * (1.02f + 0.03f * hi) + 0.006f * sh + 0.012f * hi), 0.18f);
                oG = SCurve(Mathf.Clamp01(g * (1.00f + 0.02f * hi) + 0.020f * sh + 0.010f * hi), 0.18f);
                oB = SCurve(Mathf.Clamp01(b * (0.98f + 0.02f * hi) + 0.024f * sh + 0.004f * hi), 0.18f);
                return;
            }
            if (mode == 4)
            {
                // 4) 莫兰迪灰：低饱和高级暖灰与雾蓝统一画面色彩，极简画报风
                float r1 = SCurve(Mathf.Clamp01(r * 0.99f + 0.028f * sh + 0.010f * hi), -0.06f);
                float g1 = SCurve(Mathf.Clamp01(g * 0.98f + 0.026f * sh + 0.008f * hi), -0.06f);
                float b1 = SCurve(Mathf.Clamp01(b * 0.97f + 0.030f * sh + 0.006f * hi), -0.06f);
                ScaleSat(r1, g1, b1, 0.64f, out oR, out oG, out oB);
                return;
            }
            if (mode == 5)
            {
                // 5) 森系复古：浓郁祖母绿植被 + 琥珀暖光高光，绘本街景感
                float fol = Smoothstep(0.15f, 0.24f, h) * (1f - Smoothstep(0.44f, 0.54f, h)) * Smoothstep(0.10f, 0.28f, s);
                HsvToRgb(Wrap01(h + fol * 0.040f), Mathf.Clamp01(s * (0.92f + 0.06f * fol)), v * (1f - 0.08f * fol), out r, out g, out b);
                oR = SCurve(Mathf.Clamp01(r * (0.98f + 0.09f * hi) - 0.008f * sh + 0.018f * hi), 0.22f);
                oG = SCurve(Mathf.Clamp01(g * (1.01f + 0.03f * hi) + 0.010f * sh + 0.008f * hi), 0.22f);
                oB = SCurve(Mathf.Clamp01(b * (0.91f - 0.02f * hi) + 0.006f * sh - 0.014f * hi), 0.22f);
                return;
            }
            if (mode == 6)
            {
                // 6) 港风暖影：复古翡翠绿阴影 + 暖金琥珀肤色与灯光，电影叙事氛围
                float r1 = SCurve(Mathf.Clamp01(r * (1.02f + 0.10f * mid) - 0.014f * sh + 0.022f * hi), 0.26f);
                float g1 = SCurve(Mathf.Clamp01(g * (1.01f + 0.04f * mid) + 0.022f * sh + 0.010f * hi), 0.26f);
                float b1 = SCurve(Mathf.Clamp01(b * (0.86f + 0.02f * sh) + 0.010f * sh - 0.020f * hi), 0.26f);
                ScaleSat(r1, g1, b1, 0.96f, out oR, out oG, out oB);
                return;
            }

            // -------------------- 风格光学（7..12，3D LUT + 物理高光漫射 / 色散 / 颗粒） --------------------

            if (mode == 7)
            {
                // 7) 流金暖光（日光香槟金 + 物理暖金漫射，搭配轮廓灯/落日灯极佳）
                float fol = Smoothstep(0.13f, 0.22f, h) * (1f - Smoothstep(0.42f, 0.52f, h)) * Smoothstep(0.10f, 0.30f, s);
                HsvToRgb(Wrap01(h - fol * 0.060f), Mathf.Clamp01(s + fol * 0.14f), v, out r, out g, out b);
                float skin = Smoothstep(0.010f, 0.040f, h) * (1f - Smoothstep(0.095f, 0.140f, h))
                    * Smoothstep(0.06f, 0.20f, s) * (1f - Smoothstep(0.42f, 0.62f, s));
                oR = (r * (1.00f + 0.17f * mid - 0.05f * skin) + 0.042f * hi) * 1.03f - 0.010f * sh;
                oG = (g * (1.00f + 0.09f * mid - 0.02f * skin) + 0.024f * hi) * 1.03f - 0.010f * sh;
                oB = (b * (1.00f - 0.14f * mid * (1f - 0.55f * hi) + 0.08f * skin) - 0.008f * sh) * 1.03f - 0.010f * sh;
                return;
            }
            if (mode == 8)
            {
                // 8) 绯影留色（全画面红系抽色：完整保留暗红发/红眉/红瞳/红唇/红衣与场景内所有红景，其余化作冷冽银墨黑白）
                float rr = Mathf.Clamp01(RedRange);
                float bw = Mathf.Clamp01(0.32f * r + 0.56f * g + 0.12f * b);
                float bwC = SCurve(bw, 0.34f);

                // 宽红系色相带：正向覆盖珊瑚红/朱砂/砖红/橘红，负向覆盖酒红/暗红/莓果红/玫瑰红
                float posHi = 0.036f + 0.062f * rr; // 默认 0.60 -> 0.073
                float posLo = posHi * 0.48f;
                float negLo = 0.935f - 0.075f * rr; // 默认 0.60 -> 0.890
                float negHi = negLo + 0.042f;

                float inPos = (1f - Smoothstep(posLo, posHi, h)) * (1f - Smoothstep(0.45f, 0.55f, h));
                float inNeg = Smoothstep(negLo, negHi, h);
                float hueMask = Mathf.Max(inPos, inNeg);

                // 精准区分「暗红发/红眉/红瞳/暗红布景」与「明亮浅肤色」：
                // 暗红发与红眉红瞳明度低（v 往往在 0.03~0.38），放行低明度红系；仅在明亮低饱和橘粉肤色区适度提高门槛防肤色发红
                float brightSkinZone = Smoothstep(0.018f, 0.055f, h)
                    * (1f - Smoothstep(0.45f, 0.55f, h))
                    * Smoothstep(0.34f, 0.54f, v);
                float sMin = (0.34f - 0.18f * rr) + brightSkinZone * (0.20f - 0.08f * rr);
                float sMax = sMin + 0.14f;

                float satMask = Smoothstep(sMin, sMax, s);
                // 仅裁掉纯死黑噪点（v < 0.02），完整保住暗酒红头发、暗红眉毛与红瞳层次！
                float valMask = Smoothstep(0.018f, 0.055f, v);
                float redMask = Mathf.Clamp01(hueMask * satMask * valMask);

                // 保留原本红系的明暗与色相层次（酒红发保持深邃酒红，正红唇/红景明艳通透，不刷成塑料单色红）
                float signedH = h > 0.5f ? (h - 1f) : h;
                float targetH = Wrap01(signedH * 0.45f - 0.008f);
                float crimV = Mathf.Clamp01(v * 0.98f + 0.015f * Smoothstep(0.03f, 0.25f, v));
                float crimS = Mathf.Clamp(s * 1.18f + 0.16f, 0f, 0.96f);
                float crimR, crimG, crimB;
                HsvToRgb(targetH, crimS, crimV, out crimR, out crimG, out crimB);

                float invM = 1f - redMask;
                oR = bwC * invM + crimR * redMask;
                oG = bwC * invM + crimG * redMask;
                oB = (bwC * 1.01f) * invM + crimB * redMask;
                return;
            }
            if (mode == 9)
            {
                // 9) 银盐黑白：高反差银盐单色 + 通透肤色亮阶
                float bw = Mathf.Clamp01(0.35f * r + 0.53f * g + 0.12f * b);
                float bwC = Mathf.Clamp01(SCurve(bw, 0.45f) * 1.03f - 0.015f * sh);
                oR = bwC * (0.980f + 0.020f * hi);
                oG = bwC * 0.995f;
                oB = bwC * (1.010f - 0.010f * hi);
                return;
            }
            if (mode == 10)
            {
                // 10) 白瓷柔光：Black Pro-Mist 人像柔焦奶油粉瓷质感
                float r1 = SCurve(Mathf.Clamp01(r * (1.00f + 0.06f * mid) + 0.022f * sh + 0.028f * hi), -0.18f);
                float g1 = SCurve(Mathf.Clamp01(g * (1.00f + 0.03f * mid) + 0.018f * sh + 0.018f * hi), -0.18f);
                float b1 = SCurve(Mathf.Clamp01(b * (1.00f + 0.02f * mid) + 0.022f * sh + 0.015f * hi), -0.18f);
                ScaleSat(r1, g1, b1, 0.88f, out oR, out oG, out oB);
                return;
            }
            if (mode == 11)
            {
                // 11) 暮紫丝绒：深邃丝绒梅紫暗部 + 冷瓷银粉高光
                float r1 = SCurve(Mathf.Clamp01(r * (0.98f + 0.06f * hi) + 0.026f * sh), 0.28f);
                float g1 = SCurve(Mathf.Clamp01(g * (0.90f + 0.08f * hi) - 0.012f * sh), 0.28f);
                float b1 = SCurve(Mathf.Clamp01(b * (1.00f + 0.04f * hi) + 0.032f * sh), 0.28f);
                ScaleSat(r1, g1, b1, 0.84f, out oR, out oG, out oB);
                return;
            }
            if (mode == 12)
            {
                // 12) 夜色霓虹：电光青蓝阴影 + 霓虹品红高光 + 真 RGB 色散与微畸变
                float r1 = SCurve(Mathf.Clamp01(r * (0.92f + 0.18f * hi) - 0.020f * sh + 0.024f * hi), 0.34f);
                float g1 = SCurve(Mathf.Clamp01(g * (0.98f - 0.02f * hi) + 0.018f * sh), 0.34f);
                float b1 = SCurve(Mathf.Clamp01(b * (1.06f + 0.06f * sh) + 0.032f * sh + 0.018f * hi), 0.34f);
                ScaleSat(r1, g1, b1, 1.14f, out oR, out oG, out oB);
                return;
            }

            oR = r;
            oG = g;
            oB = b;
        }

        private static void ScaleSat(float r, float g, float b, float k, out float oR, out float oG, out float oB)
        {
            float l = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            oR = l + (r - l) * k;
            oG = l + (g - l) * k;
            oB = l + (b - l) * k;
        }

        private static float Smoothstep(float e0, float e1, float x)
        {
            float t = Mathf.Clamp01((x - e0) / (e1 - e0));
            return t * t * (3f - 2f * t);
        }

        private static float SCurve(float x, float amount)
        {
            float t = x * x * (3f - 2f * x);
            return Mathf.Clamp01(x + (t - x) * amount);
        }

        private static float Wrap01(float x)
        {
            x = x - Mathf.Floor(x);
            return x < 0f ? x + 1f : x;
        }

        private static void RgbToHsv(float r, float g, float b, out float h, out float s, out float v)
        {
            float mx = Mathf.Max(r, Mathf.Max(g, b));
            float mn = Mathf.Min(r, Mathf.Min(g, b));
            float df = mx - mn;
            v = mx;
            s = mx > 1e-5f ? (df / mx) : 0f;
            if (df <= 1e-5f)
            {
                h = 0f;
                return;
            }
            float hh;
            if (mx == r) hh = (g - b) / df + (g < b ? 6f : 0f);
            else if (mx == g) hh = (b - r) / df + 2f;
            else hh = (r - g) / df + 4f;
            h = Wrap01(hh / 6f);
        }

        private static void HsvToRgb(float h, float s, float v, out float r, out float g, out float b)
        {
            float h6 = Wrap01(h) * 6f;
            int i = Mathf.FloorToInt(h6) % 6;
            float f = h6 - Mathf.Floor(h6);
            float p = v * (1f - s);
            float q = v * (1f - f * s);
            float t = v * (1f - (1f - f) * s);
            switch (i)
            {
                case 0: r = v; g = t; b = p; break;
                case 1: r = q; g = v; b = p; break;
                case 2: r = p; g = v; b = t; break;
                case 3: r = p; g = q; b = v; break;
                case 4: r = t; g = p; b = v; break;
                default: r = v; g = p; b = q; break;
            }
        }

        // ==================== 纯净电影画幅遮幅（实时预览 + 超清快门共用） ====================

        private static bool EnsureFrameAssets()
        {
            if (_matAlpha == null)
            {
                Shader sh = Shader.Find("Universal Render Pipeline/Particles/Unlit");
                if (sh == null) sh = Shader.Find("Sprites/Default");
                if (sh == null) sh = Shader.Find("Universal Render Pipeline/Unlit");
                if (sh == null) return false;

                Material m = new Material(sh);
                m.name = "__PPS_CinemaFrameMat";
                m.SetColor("_BaseColor", Color.white);
                if (m.HasProperty("_Color")) m.SetColor("_Color", Color.white);
                if (m.HasProperty("_Surface")) m.SetFloat("_Surface", 1f);
                if (m.HasProperty("_Blend")) m.SetFloat("_Blend", 0f);
                if (m.HasProperty("_ColorMode")) m.SetFloat("_ColorMode", 0f);
                if (m.HasProperty("_SrcBlend")) m.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                if (m.HasProperty("_DstBlend")) m.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                if (m.HasProperty("_SrcBlendAlpha")) m.SetFloat("_SrcBlendAlpha", (float)BlendMode.Zero);
                if (m.HasProperty("_DstBlendAlpha")) m.SetFloat("_DstBlendAlpha", (float)BlendMode.One);
                if (m.HasProperty("_ZWrite")) m.SetFloat("_ZWrite", 0f);
                if (m.HasProperty("_Cull")) m.SetFloat("_Cull", (float)CullMode.Off);
                if (m.HasProperty("_ZTest")) m.SetFloat("_ZTest", (float)CompareFunction.Always);
                m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                m.SetOverrideTag("RenderType", "Transparent");
                m.renderQueue = 4000;
                _matAlpha = m;
            }
            if (_texWhite == null)
            {
                _texWhite = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                _texWhite.SetPixels(new Color[] { Color.white, Color.white, Color.white, Color.white });
                _texWhite.Apply(false, true);
            }
            return _matAlpha != null && _texWhite != null;
        }

        public static void DrawLiveScreenOverlay()
        {
            if (FrameMode == 0 || PhotoStudioBackdrop.TempCutoutIsolationActive || PhotoStudioPlugin.CompareOriginalActive) return;
            Event e = Event.current;
            if (e == null || e.type != EventType.Repaint) return;
            if (!EnsureFrameAssets()) return;

            GL.PushMatrix();
            GL.LoadPixelMatrix(0f, Screen.width, Screen.height, 0f);
            DrawCinemaBars(Screen.width, Screen.height);
            GL.PopMatrix();
        }

        public static void CompositeScreenFxToActiveRT(int outW, int outH)
        {
            if (FrameMode == 0 || PhotoStudioBackdrop.TempCutoutIsolationActive) return;
            if (!EnsureFrameAssets()) return;

            GL.PushMatrix();
            GL.LoadPixelMatrix(0f, outW, outH, 0f);
            DrawCinemaBars(outW, outH);
            GL.PopMatrix();
        }

        private static void DrawSolidRect(float x, float y, float w, float h, Color tint)
        {
            if (_matAlpha == null || _texWhite == null || w <= 0.5f || h <= 0.5f) return;
            _matAlpha.SetTexture("_BaseMap", _texWhite);
            if (_matAlpha.HasProperty("_MainTex")) _matAlpha.SetTexture("_MainTex", _texWhite);
            _matAlpha.SetColor("_BaseColor", tint);
            if (_matAlpha.HasProperty("_Color")) _matAlpha.SetColor("_Color", tint);
            if (!_matAlpha.SetPass(0)) return;

            GL.Begin(GL.QUADS);
            GL.Color(Color.white);
            GL.TexCoord2(0f, 1f); GL.Vertex3(x, y, 0f);
            GL.TexCoord2(1f, 1f); GL.Vertex3(x + w, y, 0f);
            GL.TexCoord2(1f, 0f); GL.Vertex3(x + w, y + h, 0f);
            GL.TexCoord2(0f, 0f); GL.Vertex3(x, y + h, 0f);
            GL.End();
        }

        private static void DrawCinemaBars(float w, float h)
        {
            Color matte = new Color(0.01f, 0.01f, 0.012f, 1f);
            if (FrameMode == 1) // 2.39:1 宽银幕电影黑边
            {
                float targetH = w / 2.39f;
                float barH = Mathf.Max(h * 0.08f, (h - targetH) * 0.5f);
                DrawSolidRect(0f, 0f, w, barH, matte);
                DrawSolidRect(0f, h - barH, w, barH, matte);
            }
            else if (FrameMode == 2) // 1.85:1 标准电影宽幅
            {
                float targetH = w / 1.85f;
                float barH = Mathf.Max(h * 0.04f, (h - targetH) * 0.5f);
                DrawSolidRect(0f, 0f, w, barH, matte);
                DrawSolidRect(0f, h - barH, w, barH, matte);
            }
            else if (FrameMode == 3) // 1:1 方形杂志画幅
            {
                if (w > h + 2f)
                {
                    float barW = (w - h) * 0.5f;
                    DrawSolidRect(0f, 0f, barW, h, matte);
                    DrawSolidRect(w - barW, 0f, barW, h, matte);
                }
                else if (h > w + 2f)
                {
                    float barH = (h - w) * 0.5f;
                    DrawSolidRect(0f, 0f, w, barH, matte);
                    DrawSolidRect(0f, h - barH, w, barH, matte);
                }
            }
        }
    }
}
