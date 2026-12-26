// PhotoStudioCapture.cs —— v1.0.0 快门单帧超清离屏重渲染引擎（2x 4K / 3x 6K + 满血 HBAO / SMAA High / LOD）
// 仅在按下快门那一帧将画面以超分辨率重新走一遍 URP 完整管线与后期调色，预览期间依然零额外显卡负载。
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Paralives.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace ParaPhotoStudio
{
    public static class PhotoStudioCapture
    {
        public static bool IsCapturing = false;
        public static bool SuppressOutlines = false;
        public static float ActiveCaptureScale = 1f;
        public static string LastNotice = "";
        public static float LastNoticeTime = -100f;
        public static string LastError = "";
        private static bool _capturePatchesInstalled = false;

        internal static void InstallPatches(Harmony h)
        {
            if (_capturePatchesInstalled || h == null) return;
            _capturePatchesInstalled = true;

            try
            {
                MethodInfo addPasses = typeof(ScreenSpaceOutlineFeature).GetMethod("AddRenderPasses", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo pre = typeof(PhotoStudioCapture).GetMethod("PrefixSuppressOutlines", BindingFlags.NonPublic | BindingFlags.Static);
                if (addPasses != null && pre != null)
                    h.Patch(addPasses, new HarmonyMethod(pre));
            }
            catch (Exception ex) { PhotoStudioPlugin.LogBoth("[Capture] Outline patch skipped: " + ex.Message); }

            try
            {
                Type uo = typeof(UpdateOutline);
                MethodInfo ufp = uo.GetMethod("UpdateForPlayer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo pre = typeof(PhotoStudioCapture).GetMethod("PrefixSkipOutlineUpdate", BindingFlags.NonPublic | BindingFlags.Static);
                if (ufp != null && pre != null)
                    h.Patch(ufp, new HarmonyMethod(pre));
            }
            catch (Exception ex) { PhotoStudioPlugin.LogBoth("[Capture] UpdateOutline patch skipped: " + ex.Message); }

            try
            {
                Type pprg = typeof(UniversalRenderPipeline).Assembly.GetType("UnityEngine.Rendering.Universal.PostProcessPassRenderGraph");
                if (pprg != null)
                {
                    MethodInfo gm = pprg.GetMethod("GetMaxBokehRadiusInPixels", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
                    MethodInfo post = typeof(PhotoStudioCapture).GetMethod("PostfixBokehRadius", BindingFlags.NonPublic | BindingFlags.Static);
                    if (gm != null && post != null)
                        h.Patch(gm, null, new HarmonyMethod(post));
                }
            }
            catch (Exception ex) { PhotoStudioPlugin.LogBoth("[Capture] Bokeh scale patch skipped: " + ex.Message); }
        }

        private static bool PrefixSuppressOutlines()
        {
            return !(SuppressOutlines || UIPhotoMode.TakingPicture);
        }

        private static bool PrefixSkipOutlineUpdate()
        {
            return !(IsCapturing || PhotoStudioPlugin.IsCaptureShieldActive);
        }

        private static void PostfixBokehRadius(float viewportHeight, ref float __result)
        {
            if (ActiveCaptureScale > 1.01f && viewportHeight > 1f)
            {
                __result = Mathf.Min(0.05f, (14f * ActiveCaptureScale) / viewportHeight);
            }
        }

        public static void ResetNotice()
        {
            LastNotice = "";
            LastNoticeTime = -100f;
            LastError = "";
        }

        public static IEnumerator CaptureUltraCoroutine(UIPhotoMode ui, Camera cam, int scale)
        {
            if (IsCapturing) yield break;
            if (ui == null || cam == null || scale <= 1)
            {
                if (ui != null)
                {
                    try { ui.TakePhoto(); } catch { }
                }
                yield break;
            }

            IsCapturing = true;
            LastError = "";
            UIPhotoMode.TakingPicture = true;
            PhotoStudioPlugin.OfficialUiHidden = true;
            PhotoStudioPlugin.PanelVisible = false;
            PhotoStudioPlugin.PanelRect = new Rect(0, 0, 0, 0);
            PhotoStudioInputGuard.UiDrag = false;
            PhotoStudioInputGuard.TypingText = false;
            PhotoStudioPlacement.CancelGizmoDrag();

            int playerIdx = 0;
            CanvasGroup uiManagerCg = null;
            float origUiAlpha = 1f;
            bool widgetsHidden = false;

            try
            {
                playerIdx = ui.PlayerOwnerIndex;
                if (WidgetManager.Instance != null)
                {
                    WidgetManager.Instance.ChangeWidgetVisibility(playerIdx, false);
                    widgetsHidden = true;
                }
            }
            catch { }

            try
            {
                if (ui.PlayerOwner != null && ui.PlayerOwner.UIManager != null)
                {
                    uiManagerCg = ui.PlayerOwner.UIManager.GetComponent<CanvasGroup>();
                    if (uiManagerCg != null)
                    {
                        origUiAlpha = uiManagerCg.alpha;
                        uiManagerCg.alpha = 0f;
                    }
                }
            }
            catch { }

            // 在 WaitForEndOfFrame 之前开启快门单帧满血画质（全分辨率最高档 HBAO）并隐藏 3D 灯位标记
            PhotoStudioPostFX.ShutterUltraScale = scale;
            try { PhotoStudioLights.UpdateLights(true, PhotoStudioPlugin.CurrentFocusVisual); } catch { }
            try { PhotoStudioPostFX.UpdatePostFX(true, cam, PhotoStudioPlugin.CurrentFocusVisual); } catch { }
            try { PhotoStudioFxFilters.UpdateInPhotoMode(true, cam, PhotoStudioPlugin.CurrentFocusVisual); } catch { }

            // 等待整帧 Update + LateUpdate（含骨骼精修、注视镜头、镜头倾斜与 Volume 更新）全部就绪
            RenderTexture rt = null;
            Texture2D tex = null;
            RenderTexture prevCamTarget = null;
            RenderTexture prevActiveRt = null;

            float origLodBias = QualitySettings.lodBias;
            int origMaxLod = QualitySettings.maximumLODLevel;
            AnisotropicFiltering origAniso = QualitySettings.anisotropicFiltering;

            UniversalRenderPipelineAsset urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            float origRenderScale = urp != null ? urp.renderScale : 1f;

            UniversalAdditionalCameraData uacd = null;
            AntialiasingMode origAa = AntialiasingMode.None;
            AntialiasingQuality origAaQ = AntialiasingQuality.High;
            bool hasUacd = false;

            bool savedOk = false;
            int outW = 0;
            int outH = 0;
            long outBytes = 0L;

            try
            {
                yield return new WaitForEndOfFrame();
                if (cam == null || !PhotoStudioPlugin.InPhotoMode) yield break;

                try
                {
                prevCamTarget = cam.targetTexture;
                prevActiveRt = RenderTexture.active;

                int srcW = Mathf.Max(64, Screen.width);
                int srcH = Mathf.Max(64, Screen.height);
                int maxAllowed = Mathf.Min(SystemInfo.maxTextureSize > 0 ? SystemInfo.maxTextureSize : 8192, 7680);

                float effScale = (float)scale;
                if (srcW * effScale > maxAllowed) effScale = (float)maxAllowed / srcW;
                if (srcH * effScale > maxAllowed) effScale = Mathf.Min(effScale, (float)maxAllowed / srcH);

                outW = Mathf.Max(64, (Mathf.RoundToInt(srcW * effScale) / 2) * 2);
                outH = Mathf.Max(64, (Mathf.RoundToInt(srcH * effScale) / 2) * 2);

                // 单帧临时拉满渲染质量（LOD + 各向异性过滤 + 原生 1.0 渲染缩放 + 单帧 SMAA High 避免 TAA 鬼影）
                QualitySettings.lodBias = Mathf.Max(origLodBias, 4.0f);
                QualitySettings.maximumLODLevel = 0;
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;
                if (urp != null) urp.renderScale = 1.0f;

                uacd = cam.GetUniversalAdditionalCameraData();
                if (uacd != null)
                {
                    hasUacd = true;
                    origAa = uacd.antialiasing;
                    origAaQ = uacd.antialiasingQuality;
                    uacd.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
                    uacd.antialiasingQuality = AntialiasingQuality.High;
                }

                RenderTextureDescriptor desc = new RenderTextureDescriptor(outW, outH, RenderTextureFormat.ARGB32, 24);
                desc.sRGB = (QualitySettings.activeColorSpace == UnityEngine.ColorSpace.Linear);
                desc.msaaSamples = 1;
                desc.useMipMap = false;
                desc.autoGenerateMips = false;

                rt = RenderTexture.GetTemporary(desc);
                if (rt == null) throw new InvalidOperationException("Failed to allocate RenderTexture " + outW + "x" + outH);

                // 重新提交 3D 地形草丛与植被（纯色影棚模式下跳过，常规场景必须补交否则前景草消失！）
                if (!PhotoStudioBackdrop.BackdropEnabled)
                {
                    try
                    {
                        Terrain3dMeshesManager tm = Terrain3dMeshesManager.Instance;
                        if (tm != null && !tm.IsTerrain3dMeshesHidden)
                        {
                            Vector3 lookTarget = cam.transform.position;
                            PlayerManager pm = PlayerManager.Instance;
                            if (pm != null && pm.HybridPlayer1 != null && pm.HybridPlayer1.HybridCamera != null
                                && pm.HybridPlayer1.HybridCamera.FreeCamera != null
                                && pm.HybridPlayer1.HybridCamera.FreeCamera.LookTarget != null)
                            {
                                lookTarget = pm.HybridPlayer1.HybridCamera.FreeCamera.LookTarget.position;
                            }
                            tm.Render3dMeshes(cam, lookTarget);
                        }
                    }
                    catch { }
                }

                // 单帧屏蔽选人/悬停白边，并按超清倍率等比放开 Bokeh 景深散景半径上限
                SuppressOutlines = true;
                ActiveCaptureScale = effScale;

                cam.targetTexture = rt;
                cam.Render();

                SuppressOutlines = false;
                ActiveCaptureScale = 1f;

                RenderTexture.active = rt;
                try { PhotoStudioFxFilters.CompositeScreenFxToActiveRT(outW, outH); } catch { }
                tex = new Texture2D(outW, outH, TextureFormat.RGB24, false, false);
                tex.ReadPixels(new Rect(0f, 0f, outW, outH), 0, 0, false);
                tex.Apply(false, false);

                cam.targetTexture = prevCamTarget;
                RenderTexture.active = prevActiveRt;

                byte[] pngBytes = ImageConversion.EncodeToPNG(tex);
                if (pngBytes == null || pngBytes.Length == 0)
                    throw new InvalidOperationException("PNG encoding returned empty buffer");

                string dir = UIPhotoMode.PhotoModeSaveDirectory;
                if (string.IsNullOrEmpty(dir))
                    dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ParalivesPhotoMode");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                string fileName = DateTime.Now.ToString("yyyyMMddHHmmssf", CultureInfo.InvariantCulture)
                    + "_" + outW.ToString(CultureInfo.InvariantCulture) + "x" + outH.ToString(CultureInfo.InvariantCulture) + ".png";
                string fullPath = Path.Combine(dir, fileName);
                File.WriteAllBytes(fullPath, pngBytes);

                outBytes = pngBytes.Length;
                savedOk = true;
                PhotoStudioPlugin.LogBoth("[Capture] Ultra photo saved: " + fullPath + " (" + outW + "x" + outH + ", " + (outBytes / (1024f * 1024f)).ToString("0.0", CultureInfo.InvariantCulture) + " MB)");
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    PhotoStudioPlugin.LogBoth("[Capture][ERR] Ultra capture failed, fallback skipped: " + ex);
                }
            }
            finally
            {
                SuppressOutlines = false;
                ActiveCaptureScale = 1f;
                try { cam.targetTexture = prevCamTarget; } catch { }
                try { RenderTexture.active = prevActiveRt; } catch { }
                if (tex != null)
                {
                    try { UnityEngine.Object.Destroy(tex); } catch { }
                }
                if (rt != null)
                {
                    try { RenderTexture.ReleaseTemporary(rt); } catch { }
                }

                try
                {
                    QualitySettings.lodBias = origLodBias;
                    QualitySettings.maximumLODLevel = origMaxLod;
                    QualitySettings.anisotropicFiltering = origAniso;
                }
                catch { }

                try { if (urp != null) urp.renderScale = origRenderScale; } catch { }

                if (hasUacd && uacd != null)
                {
                    try
                    {
                        uacd.antialiasing = origAa;
                        uacd.antialiasingQuality = origAaQ;
                    }
                    catch { }
                }

                PhotoStudioPostFX.ShutterUltraScale = 1;
                try { if (PhotoStudioPlugin.InPhotoMode && cam != null) PhotoStudioPostFX.UpdatePostFX(true, cam, PhotoStudioPlugin.CurrentFocusVisual); } catch { }

                try
                {
                    if (uiManagerCg != null) uiManagerCg.alpha = origUiAlpha;
                }
                catch { }
                try
                {
                    if (widgetsHidden && WidgetManager.Instance != null)
                        WidgetManager.Instance.ChangeWidgetVisibility(playerIdx, true);
                }
                catch { }

                UIPhotoMode.TakingPicture = false;
                IsCapturing = false;
                PhotoStudioPlugin.ExtendCaptureShield(0.35f);
            }

            if (savedOk)
            {
                string mbStr = (outBytes / (1024f * 1024f)).ToString("0.0", CultureInfo.InvariantCulture);
                string resStr = outW.ToString(CultureInfo.InvariantCulture) + "×" + outH.ToString(CultureInfo.InvariantCulture) + " · " + mbStr + " MB";
                LastNotice = PhotoStudioI18n.T("capture_saved_prefix") + resStr;
                LastNoticeTime = Time.unscaledTime;

                try
                {
                    UIFloatingText ft = UI.Get<UIFloatingText>(-1);
                    if (ft != null)
                    {
                        string toast = TranslationManager.Get("UIPrompt_ScreenshotSaved", Array.Empty<string>());
                        if (string.IsNullOrEmpty(toast)) toast = PhotoStudioI18n.T("capture_saved_prefix");
                        ft.ShowAtCenterOfScreen(Settings.Get<Setting.FloatingText>().ProfileScreenshotTaken, toast + " (" + outW + "×" + outH + ")");
                    }
                }
                catch { }
            }
            else if (!string.IsNullOrEmpty(LastError))
            {
                LastNotice = PhotoStudioI18n.T("capture_err_prefix") + LastError;
                LastNoticeTime = Time.unscaledTime;
            }
        }

        // 电影级双通道差异抠图（Black/White Difference Matting）：
        // 完整保留灯光、色彩校正、HBAO 与 SMAA 发丝抗锯齿，直出 Alpha=0 无白边无黑边的透明背景立绘 PNG！
        public static IEnumerator CaptureCutoutCoroutine(UIPhotoMode ui, Camera cam, int scale)
        {
            if (IsCapturing) yield break;
            if (ui == null || cam == null) yield break;
            if (scale < 1) scale = 1;

            IsCapturing = true;
            LastError = "";
            UIPhotoMode.TakingPicture = true;
            PhotoStudioPlugin.OfficialUiHidden = true;
            PhotoStudioPlugin.PanelVisible = false;
            PhotoStudioPlugin.PanelRect = new Rect(0, 0, 0, 0);
            PhotoStudioInputGuard.UiDrag = false;
            PhotoStudioInputGuard.TypingText = false;
            PhotoStudioPlacement.CancelGizmoDrag();
            PhotoStudioPoseRig.CancelDrag();

            int playerIdx = 0;
            CanvasGroup uiManagerCg = null;
            float origUiAlpha = 1f;
            bool widgetsHidden = false;

            try
            {
                playerIdx = ui.PlayerOwnerIndex;
                if (WidgetManager.Instance != null)
                {
                    WidgetManager.Instance.ChangeWidgetVisibility(playerIdx, false);
                    widgetsHidden = true;
                }
            }
            catch { }

            try
            {
                if (ui.PlayerOwner != null && ui.PlayerOwner.UIManager != null)
                {
                    uiManagerCg = ui.PlayerOwner.UIManager.GetComponent<CanvasGroup>();
                    if (uiManagerCg != null)
                    {
                        origUiAlpha = uiManagerCg.alpha;
                        uiManagerCg.alpha = 0f;
                    }
                }
            }
            catch { }

            PhotoStudioPostFX.ShutterUltraScale = scale;
            PhotoStudioPostFX.SuppressBackdropBleedEffects = true;
            PhotoStudioBackdrop.TempCutoutIsolationActive = true;
            PhotoStudioBackdrop.TempCutoutBgColor = Color.black;
            try { PhotoStudioLights.UpdateLights(true, PhotoStudioPlugin.CurrentFocusVisual); } catch { }
            try { PhotoStudioPostFX.UpdatePostFX(true, cam, PhotoStudioPlugin.CurrentFocusVisual); } catch { }
            try { PhotoStudioBackdrop.UpdateBackdrop(true, cam); } catch { }

            RenderTexture rtBlack = null;
            RenderTexture rtWhite = null;
            Texture2D texB = null;
            Texture2D texW = null;
            Texture2D texOut = null;
            RenderTexture prevCamTarget = null;
            RenderTexture prevActiveRt = null;

            float origLodBias = QualitySettings.lodBias;
            int origMaxLod = QualitySettings.maximumLODLevel;
            AnisotropicFiltering origAniso = QualitySettings.anisotropicFiltering;
            UniversalRenderPipelineAsset urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            float origRenderScale = urp != null ? urp.renderScale : 1f;

            UniversalAdditionalCameraData uacd = null;
            AntialiasingMode origAa = AntialiasingMode.None;
            AntialiasingQuality origAaQ = AntialiasingQuality.High;
            bool hasUacd = false;

            bool savedOk = false;
            int outW = 0;
            int outH = 0;
            long outBytes = 0L;

            try
            {
                yield return new WaitForEndOfFrame();
                if (cam == null || !PhotoStudioPlugin.InPhotoMode) yield break;

                try
                {
                prevCamTarget = cam.targetTexture;
                prevActiveRt = RenderTexture.active;

                int srcW = Mathf.Max(64, Screen.width);
                int srcH = Mathf.Max(64, Screen.height);
                // 双 RT 抠图保守限制最大边 5120px，防止显存暴涨
                int maxAllowed = Mathf.Min(SystemInfo.maxTextureSize > 0 ? SystemInfo.maxTextureSize : 8192, 5120);

                float effScale = (float)scale;
                if (srcW * effScale > maxAllowed) effScale = (float)maxAllowed / srcW;
                if (srcH * effScale > maxAllowed) effScale = Mathf.Min(effScale, (float)maxAllowed / srcH);

                outW = Mathf.Max(64, (Mathf.RoundToInt(srcW * effScale) / 2) * 2);
                outH = Mathf.Max(64, (Mathf.RoundToInt(srcH * effScale) / 2) * 2);

                QualitySettings.lodBias = Mathf.Max(origLodBias, 4.0f);
                QualitySettings.maximumLODLevel = 0;
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;
                if (urp != null) urp.renderScale = 1.0f;

                uacd = cam.GetUniversalAdditionalCameraData();
                if (uacd != null)
                {
                    hasUacd = true;
                    origAa = uacd.antialiasing;
                    origAaQ = uacd.antialiasingQuality;
                    uacd.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
                    uacd.antialiasingQuality = AntialiasingQuality.High;
                }

                RenderTextureDescriptor desc = new RenderTextureDescriptor(outW, outH, RenderTextureFormat.ARGB32, 24);
                desc.sRGB = (QualitySettings.activeColorSpace == UnityEngine.ColorSpace.Linear);
                desc.msaaSamples = 1;
                desc.useMipMap = false;
                desc.autoGenerateMips = false;

                rtBlack = RenderTexture.GetTemporary(desc);
                rtWhite = RenderTexture.GetTemporary(desc);
                if (rtBlack == null || rtWhite == null)
                    throw new InvalidOperationException("Failed to allocate cutout RenderTextures");

                SuppressOutlines = true;
                ActiveCaptureScale = effScale;

                // Pass 1：纯黑底角色渲染
                PhotoStudioBackdrop.TempCutoutBgColor = Color.black;
                PhotoStudioBackdrop.UpdateBackdrop(true, cam);
                cam.backgroundColor = Color.black;
                cam.targetTexture = rtBlack;
                cam.Render();

                // Pass 2：纯白底角色渲染
                PhotoStudioBackdrop.TempCutoutBgColor = Color.white;
                PhotoStudioBackdrop.UpdateBackdrop(true, cam);
                cam.backgroundColor = Color.white;
                cam.targetTexture = rtWhite;
                cam.Render();

                SuppressOutlines = false;
                ActiveCaptureScale = 1f;

                texB = new Texture2D(outW, outH, TextureFormat.RGBA32, false, false);
                RenderTexture.active = rtBlack;
                texB.ReadPixels(new Rect(0f, 0f, outW, outH), 0, 0, false);

                texW = new Texture2D(outW, outH, TextureFormat.RGBA32, false, false);
                RenderTexture.active = rtWhite;
                texW.ReadPixels(new Rect(0f, 0f, outW, outH), 0, 0, false);

                cam.targetTexture = prevCamTarget;
                RenderTexture.active = prevActiveRt;

                Color32[] pxB = texB.GetPixels32();
                Color32[] pxW = texW.GetPixels32();
                int total = pxB.Length;

                // 采样画面 8 个边界点找出纯背景在当前调色/ACES 下的真实黑白差值（自动适应任意调色预设）
                int[] sampleIdx = new int[]
                {
                    0,
                    outW - 1,
                    (outH - 1) * outW,
                    (outH - 1) * outW + (outW - 1),
                    outW / 2,
                    (outH - 1) * outW + (outW / 2),
                    (outH / 2) * outW,
                    (outH / 2) * outW + (outW - 1)
                };
                int bestDiffSum = -1;
                Color32 bgB = new Color32(0, 0, 0, 255);
                Color32 bgW = new Color32(255, 255, 255, 255);
                for (int s = 0; s < sampleIdx.Length; s++)
                {
                    int si = sampleIdx[s];
                    if (si < 0 || si >= total) continue;
                    int d = (pxW[si].r - pxB[si].r) + (pxW[si].g - pxB[si].g) + (pxW[si].b - pxB[si].b);
                    if (d > bestDiffSum)
                    {
                        bestDiffSum = d;
                        bgB = pxB[si];
                        bgW = pxW[si];
                    }
                }

                float invDiffR = 1f / Mathf.Max(20f, (float)(bgW.r - bgB.r));
                float invDiffG = 1f / Mathf.Max(20f, (float)(bgW.g - bgB.g));
                float invDiffB = 1f / Mathf.Max(20f, (float)(bgW.b - bgB.b));
                float bBr = bgB.r;
                float bBg = bgB.g;
                float bBb = bgB.b;

                Color32[] pxOut = new Color32[total];
                for (int i = 0; i < total; i++)
                {
                    Color32 cb = pxB[i];
                    Color32 cw = pxW[i];
                    float dr = (cw.r - cb.r) * invDiffR;
                    float dg = (cw.g - cb.g) * invDiffG;
                    float db = (cw.b - cb.b) * invDiffB;
                    float bgRatio = (dr + dg + db) * 0.33333334f;
                    if (bgRatio < 0f) bgRatio = 0f;
                    else if (bgRatio > 1f) bgRatio = 1f;

                    float a = 1f - bgRatio;
                    if (a <= 0.015f)
                    {
                        pxOut[i] = new Color32(0, 0, 0, 0);
                    }
                    else if (a >= 0.985f)
                    {
                        pxOut[i] = new Color32(cb.r, cb.g, cb.b, 255);
                    }
                    else
                    {
                        float invA = 1f / a;
                        float rr = (cb.r - bBr * bgRatio) * invA;
                        float rg = (cb.g - bBg * bgRatio) * invA;
                        float rb = (cb.b - bBb * bgRatio) * invA;
                        byte br = (byte)(rr < 0f ? 0 : (rr > 255f ? 255 : Mathf.RoundToInt(rr)));
                        byte bg2 = (byte)(rg < 0f ? 0 : (rg > 255f ? 255 : Mathf.RoundToInt(rg)));
                        byte bb = (byte)(rb < 0f ? 0 : (rb > 255f ? 255 : Mathf.RoundToInt(rb)));
                        byte ba = (byte)Mathf.Clamp(Mathf.RoundToInt(a * 255f), 1, 254);
                        pxOut[i] = new Color32(br, bg2, bb, ba);
                    }
                }

                texOut = new Texture2D(outW, outH, TextureFormat.RGBA32, false, false);
                texOut.SetPixels32(pxOut);
                texOut.Apply(false, false);

                byte[] pngBytes = ImageConversion.EncodeToPNG(texOut);
                if (pngBytes == null || pngBytes.Length == 0)
                    throw new InvalidOperationException("Cutout PNG encoding returned empty buffer");

                string dir = UIPhotoMode.PhotoModeSaveDirectory;
                if (string.IsNullOrEmpty(dir))
                    dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ParalivesPhotoMode");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                string fileName = DateTime.Now.ToString("yyyyMMddHHmmssf", CultureInfo.InvariantCulture)
                    + "_cutout_" + outW.ToString(CultureInfo.InvariantCulture) + "x" + outH.ToString(CultureInfo.InvariantCulture) + ".png";
                string fullPath = Path.Combine(dir, fileName);
                File.WriteAllBytes(fullPath, pngBytes);

                outBytes = pngBytes.Length;
                savedOk = true;
                PhotoStudioPlugin.LogBoth("[Capture] Transparent cutout saved: " + fullPath + " (" + outW + "x" + outH + ", " + (outBytes / (1024f * 1024f)).ToString("0.0", CultureInfo.InvariantCulture) + " MB)");
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    PhotoStudioPlugin.LogBoth("[Capture][ERR] Cutout capture failed: " + ex);
                }
            }
            finally
            {
                SuppressOutlines = false;
                ActiveCaptureScale = 1f;
                PhotoStudioBackdrop.TempCutoutIsolationActive = false;
                PhotoStudioPostFX.SuppressBackdropBleedEffects = false;
                PhotoStudioPostFX.ShutterUltraScale = 1;

                try { cam.targetTexture = prevCamTarget; } catch { }
                try { RenderTexture.active = prevActiveRt; } catch { }
                if (texB != null) { try { UnityEngine.Object.Destroy(texB); } catch { } }
                if (texW != null) { try { UnityEngine.Object.Destroy(texW); } catch { } }
                if (texOut != null) { try { UnityEngine.Object.Destroy(texOut); } catch { } }
                if (rtBlack != null) { try { RenderTexture.ReleaseTemporary(rtBlack); } catch { } }
                if (rtWhite != null) { try { RenderTexture.ReleaseTemporary(rtWhite); } catch { } }

                try
                {
                    QualitySettings.lodBias = origLodBias;
                    QualitySettings.maximumLODLevel = origMaxLod;
                    QualitySettings.anisotropicFiltering = origAniso;
                }
                catch { }
                try { if (urp != null) urp.renderScale = origRenderScale; } catch { }
                if (hasUacd && uacd != null)
                {
                    try
                    {
                        uacd.antialiasing = origAa;
                        uacd.antialiasingQuality = origAaQ;
                    }
                    catch { }
                }

                try { if (PhotoStudioPlugin.InPhotoMode && cam != null) PhotoStudioBackdrop.UpdateBackdrop(true, cam); } catch { }
                try { if (PhotoStudioPlugin.InPhotoMode && cam != null) PhotoStudioPostFX.UpdatePostFX(true, cam, PhotoStudioPlugin.CurrentFocusVisual); } catch { }

                try { if (uiManagerCg != null) uiManagerCg.alpha = origUiAlpha; } catch { }
                try
                {
                    if (widgetsHidden && WidgetManager.Instance != null)
                        WidgetManager.Instance.ChangeWidgetVisibility(playerIdx, true);
                }
                catch { }

                UIPhotoMode.TakingPicture = false;
                IsCapturing = false;
                PhotoStudioPlugin.ExtendCaptureShield(0.35f);
            }

            if (savedOk)
            {
                string mbStr = (outBytes / (1024f * 1024f)).ToString("0.0", CultureInfo.InvariantCulture);
                string resStr = outW.ToString(CultureInfo.InvariantCulture) + "×" + outH.ToString(CultureInfo.InvariantCulture) + " · " + mbStr + " MB";
                LastNotice = PhotoStudioI18n.T("cutout_saved_prefix") + resStr;
                LastNoticeTime = Time.unscaledTime;

                try
                {
                    UIFloatingText ft = UI.Get<UIFloatingText>(-1);
                    if (ft != null)
                    {
                        ft.ShowAtCenterOfScreen(Settings.Get<Setting.FloatingText>().ProfileScreenshotTaken,
                            PhotoStudioI18n.T("cutout_saved_prefix") + outW + "×" + outH);
                    }
                }
                catch { }
            }
            else if (!string.IsNullOrEmpty(LastError))
            {
                LastNotice = PhotoStudioI18n.T("capture_err_prefix") + LastError;
                LastNoticeTime = Time.unscaledTime;
            }
        }

        // 同机位 + 当前姿势/布光一键全套装连拍：轮流切换选中角色的全部已配置套装，等官方网格与贴图就绪后自动输出高清 PNG！
        public static IEnumerator CaptureWardrobeBatchCoroutine(UIPhotoMode ui, Camera cam, ulong charGuid, string charName, int scale)
        {
            if (IsCapturing) yield break;
            if (ui == null || cam == null || charGuid == 0UL) yield break;
            if (scale < 1) scale = 1;

            ulong origOutfitGuid;
            List<PhotoOutfitItem> outfits = PhotoStudioOutfits.GetOutfitsForCharacter(charGuid, out origOutfitGuid);
            if (outfits == null || outfits.Count == 0)
            {
                LastNotice = PhotoStudioI18n.T("outfit_empty");
                LastNoticeTime = Time.unscaledTime;
                yield break;
            }

            IsCapturing = true;
            LastError = "";
            UIPhotoMode.TakingPicture = true;
            PhotoStudioPlugin.OfficialUiHidden = true;
            PhotoStudioPlugin.PanelVisible = false;
            PhotoStudioPlugin.PanelRect = new Rect(0, 0, 0, 0);
            PhotoStudioInputGuard.UiDrag = false;
            PhotoStudioInputGuard.TypingText = false;
            PhotoStudioPlacement.CancelGizmoDrag();
            PhotoStudioPoseRig.CancelDrag();

            int playerIdx = 0;
            CanvasGroup uiManagerCg = null;
            float origUiAlpha = 1f;
            bool widgetsHidden = false;

            try
            {
                playerIdx = ui.PlayerOwnerIndex;
                if (WidgetManager.Instance != null)
                {
                    WidgetManager.Instance.ChangeWidgetVisibility(playerIdx, false);
                    widgetsHidden = true;
                }
            }
            catch { }

            try
            {
                if (ui.PlayerOwner != null && ui.PlayerOwner.UIManager != null)
                {
                    uiManagerCg = ui.PlayerOwner.UIManager.GetComponent<CanvasGroup>();
                    if (uiManagerCg != null)
                    {
                        origUiAlpha = uiManagerCg.alpha;
                        uiManagerCg.alpha = 0f;
                    }
                }
            }
            catch { }

            float origLodBias = QualitySettings.lodBias;
            int origMaxLod = QualitySettings.maximumLODLevel;
            AnisotropicFiltering origAniso = QualitySettings.anisotropicFiltering;
            UniversalRenderPipelineAsset urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            float origRenderScale = urp != null ? urp.renderScale : 1f;
            UniversalAdditionalCameraData uacd = cam.GetUniversalAdditionalCameraData();
            AntialiasingMode origAa = uacd != null ? uacd.antialiasing : AntialiasingMode.None;
            AntialiasingQuality origAaQ = uacd != null ? uacd.antialiasingQuality : AntialiasingQuality.High;

            string baseDir = UIPhotoMode.PhotoModeSaveDirectory;
            if (string.IsNullOrEmpty(baseDir))
                baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ParalivesPhotoMode");
            string safeChar = SanitizeFileSegment(string.IsNullOrEmpty(charName) ? "Para" : charName);
            string batchDir = Path.Combine(baseDir, "Wardrobe_" + safeChar + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
            try { if (!Directory.Exists(batchDir)) Directory.CreateDirectory(batchDir); } catch { }

            int srcW = Mathf.Max(64, Screen.width);
            int srcH = Mathf.Max(64, Screen.height);
            int maxAllowed = Mathf.Min(SystemInfo.maxTextureSize > 0 ? SystemInfo.maxTextureSize : 8192, 5120);
            float effScale = (float)scale;
            if (srcW * effScale > maxAllowed) effScale = (float)maxAllowed / srcW;
            if (srcH * effScale > maxAllowed) effScale = Mathf.Min(effScale, (float)maxAllowed / srcH);
            int outW = Mathf.Max(64, (Mathf.RoundToInt(srcW * effScale) / 2) * 2);
            int outH = Mathf.Max(64, (Mathf.RoundToInt(srcH * effScale) / 2) * 2);

            int savedCount = 0;
            AssetCharacter ch = PhotoStudioOutfits.ResolveCharacter(charGuid);

            try
            {
                QualitySettings.lodBias = Mathf.Max(origLodBias, 4.0f);
                QualitySettings.maximumLODLevel = 0;
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;
                if (urp != null) urp.renderScale = 1.0f;
                if (uacd != null)
                {
                    uacd.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
                    uacd.antialiasingQuality = AntialiasingQuality.High;
                }
                PhotoStudioPostFX.ShutterUltraScale = scale;

                for (int i = 0; i < outfits.Count; i++)
                {
                    if (!PhotoStudioPlugin.InPhotoMode || cam == null) break;
                    PhotoOutfitItem item = outfits[i];
                    if (item == null || item.OutfitGuid == 0UL) continue;

                    PhotoStudioOutfits.ApplyOutfit(charGuid, item.OutfitGuid, item.Label);

                    // 等待官方异步合并网格与皮肤贴图完成（至少 0.35s 稳定，最多等 3.2s）
                    float startT = Time.unscaledTime;
                    yield return null;
                    yield return null;
                    while ((Time.unscaledTime - startT) < 3.2f)
                    {
                        if (!PhotoStudioPlugin.InPhotoMode || cam == null) break;
                        bool elapsedMin = (Time.unscaledTime - startT) >= 0.38f;
                        bool busy = false;
                        try
                        {
                            if (ch != null && ch.Visual != null && ch.Visual.Data != null)
                            {
                                AssetCharacterVisualData vd = ch.Visual.Data;
                                busy = vd.IsMeshCompositionDirty || vd.IsTextureDirty || vd.IsStandaloneItemsDirty
                                    || vd.MeshStatus != CharacterVisualComponentUpdateStatus.Idle
                                    || vd.TextureStatus != CharacterVisualComponentUpdateStatus.Idle;
                            }
                        }
                        catch { }
                        if (elapsedMin && !busy) break;
                        yield return null;
                    }

                    if (!PhotoStudioPlugin.InPhotoMode || cam == null) break;

                    try { PhotoStudioLights.UpdateLights(true, PhotoStudioPlugin.CurrentFocusVisual); } catch { }
                    try { PhotoStudioBackdrop.UpdateBackdrop(true, cam); } catch { }
                    try { PhotoStudioPostFX.UpdatePostFX(true, cam, PhotoStudioPlugin.CurrentFocusVisual); } catch { }
                    try { PhotoStudioFxFilters.UpdateInPhotoMode(true, cam, PhotoStudioPlugin.CurrentFocusVisual); } catch { }

                    yield return new WaitForEndOfFrame();
                    if (!PhotoStudioPlugin.InPhotoMode || cam == null) break;

                    RenderTexture rt = null;
                    Texture2D tex = null;
                    RenderTexture prevTarget = cam.targetTexture;
                    RenderTexture prevActive = RenderTexture.active;
                    try
                    {
                        RenderTextureDescriptor desc = new RenderTextureDescriptor(outW, outH, RenderTextureFormat.ARGB32, 24);
                        desc.sRGB = (QualitySettings.activeColorSpace == UnityEngine.ColorSpace.Linear);
                        desc.msaaSamples = 1;
                        desc.useMipMap = false;
                        desc.autoGenerateMips = false;
                        rt = RenderTexture.GetTemporary(desc);
                        if (rt != null)
                        {
                            if (!PhotoStudioBackdrop.BackdropEnabled)
                            {
                                try
                                {
                                    Terrain3dMeshesManager tm = Terrain3dMeshesManager.Instance;
                                    if (tm != null && !tm.IsTerrain3dMeshesHidden)
                                    {
                                        Vector3 lookTarget = cam.transform.position;
                                        PlayerManager pm = PlayerManager.Instance;
                                        if (pm != null && pm.HybridPlayer1 != null && pm.HybridPlayer1.HybridCamera != null
                                            && pm.HybridPlayer1.HybridCamera.FreeCamera != null
                                            && pm.HybridPlayer1.HybridCamera.FreeCamera.LookTarget != null)
                                            lookTarget = pm.HybridPlayer1.HybridCamera.FreeCamera.LookTarget.position;
                                        tm.Render3dMeshes(cam, lookTarget);
                                    }
                                }
                                catch { }
                            }

                            SuppressOutlines = true;
                            ActiveCaptureScale = effScale;
                            cam.targetTexture = rt;
                            cam.Render();
                            SuppressOutlines = false;
                            ActiveCaptureScale = 1f;

                            RenderTexture.active = rt;
                            try { PhotoStudioFxFilters.CompositeScreenFxToActiveRT(outW, outH); } catch { }
                            tex = new Texture2D(outW, outH, TextureFormat.RGB24, false, false);
                            tex.ReadPixels(new Rect(0f, 0f, outW, outH), 0, 0, false);
                            tex.Apply(false, false);
                            cam.targetTexture = prevTarget;
                            RenderTexture.active = prevActive;

                            byte[] png = ImageConversion.EncodeToPNG(tex);
                            if (png != null && png.Length > 0)
                            {
                                string idxStr = (i + 1).ToString("00", CultureInfo.InvariantCulture);
                                string safeLbl = SanitizeFileSegment(string.IsNullOrEmpty(item.Label) ? ("Outfit" + idxStr) : item.Label);
                                string fp = Path.Combine(batchDir, idxStr + "_" + safeLbl + "_" + outW + "x" + outH + ".png");
                                File.WriteAllBytes(fp, png);
                                savedCount++;
                            }
                        }
                    }
                    finally
                    {
                        SuppressOutlines = false;
                        ActiveCaptureScale = 1f;
                        try { cam.targetTexture = prevTarget; } catch { }
                        try { RenderTexture.active = prevActive; } catch { }
                        if (tex != null) { try { UnityEngine.Object.Destroy(tex); } catch { } }
                        if (rt != null) { try { RenderTexture.ReleaseTemporary(rt); } catch { } }
                    }
                }

                // 连拍完毕后无痕切回连拍前穿着的那一套
                if (PhotoStudioPlugin.InPhotoMode && origOutfitGuid != 0UL)
                    PhotoStudioOutfits.ApplyOutfit(charGuid, origOutfitGuid, null);
            }
            finally
            {
                SuppressOutlines = false;
                ActiveCaptureScale = 1f;
                PhotoStudioPostFX.ShutterUltraScale = 1;
                try
                {
                    QualitySettings.lodBias = origLodBias;
                    QualitySettings.maximumLODLevel = origMaxLod;
                    QualitySettings.anisotropicFiltering = origAniso;
                }
                catch { }
                try { if (urp != null) urp.renderScale = origRenderScale; } catch { }
                if (uacd != null)
                {
                    try
                    {
                        uacd.antialiasing = origAa;
                        uacd.antialiasingQuality = origAaQ;
                    }
                    catch { }
                }
                try { if (PhotoStudioPlugin.InPhotoMode && cam != null) PhotoStudioPostFX.UpdatePostFX(true, cam, PhotoStudioPlugin.CurrentFocusVisual); } catch { }
                try { if (uiManagerCg != null) uiManagerCg.alpha = origUiAlpha; } catch { }
                try
                {
                    if (widgetsHidden && WidgetManager.Instance != null)
                        WidgetManager.Instance.ChangeWidgetVisibility(playerIdx, true);
                }
                catch { }

                UIPhotoMode.TakingPicture = false;
                IsCapturing = false;
                PhotoStudioPlugin.ExtendCaptureShield(0.45f);
            }

            if (savedCount > 0)
            {
                LastNotice = PhotoStudioI18n.T("batch_saved_pre") + savedCount.ToString(CultureInfo.InvariantCulture) + PhotoStudioI18n.T("batch_saved_suf");
                LastNoticeTime = Time.unscaledTime;
                PhotoStudioPlugin.LogBoth("[Capture] Wardrobe batch complete: " + savedCount + " shots -> " + batchDir);
                try
                {
                    UIFloatingText ft = UI.Get<UIFloatingText>(-1);
                    if (ft != null)
                        ft.ShowAtCenterOfScreen(Settings.Get<Setting.FloatingText>().ProfileScreenshotTaken, LastNotice);
                }
                catch { }
            }
        }

        // 快速截取 200x200 方形缩略图（供单人/双人姿势库自动存预览图，耗时 < 8ms，不触发任何 UI 闪烁）
        internal static bool CapturePoseThumbnailPng(Camera cam, string pngPath, int size)
        {
            if (cam == null || string.IsNullOrEmpty(pngPath)) return false;
            if (size < 64) size = 192;
            RenderTexture rt = null;
            Texture2D tex = null;
            RenderTexture prevTarget = cam.targetTexture;
            RenderTexture prevActive = RenderTexture.active;
            bool prevSup = SuppressOutlines;
            try
            {
                int srcW = Mathf.Max(64, Screen.width);
                int srcH = Mathf.Max(64, Screen.height);
                int rtW, rtH;
                if (srcW >= srcH)
                {
                    rtH = size;
                    rtW = Mathf.Max(size, Mathf.RoundToInt(size * ((float)srcW / srcH)));
                }
                else
                {
                    rtW = size;
                    rtH = Mathf.Max(size, Mathf.RoundToInt(size * ((float)srcH / srcW)));
                }

                RenderTextureDescriptor desc = new RenderTextureDescriptor(rtW, rtH, RenderTextureFormat.ARGB32, 16);
                desc.sRGB = (QualitySettings.activeColorSpace == UnityEngine.ColorSpace.Linear);
                desc.msaaSamples = 1;
                rt = RenderTexture.GetTemporary(desc);
                if (rt == null) return false;

                SuppressOutlines = true;
                cam.targetTexture = rt;
                cam.Render();
                SuppressOutlines = prevSup;

                int x0 = (rtW - size) / 2;
                int y0 = (rtH - size) / 2;
                RenderTexture.active = rt;
                tex = new Texture2D(size, size, TextureFormat.RGB24, false, false);
                tex.ReadPixels(new Rect(x0, y0, size, size), 0, 0, false);
                tex.Apply(false, false);

                cam.targetTexture = prevTarget;
                RenderTexture.active = prevActive;

                byte[] png = ImageConversion.EncodeToPNG(tex);
                if (png == null || png.Length == 0) return false;
                string dir = Path.GetDirectoryName(pngPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(pngPath, png);
                return true;
            }
            catch { return false; }
            finally
            {
                SuppressOutlines = prevSup;
                try { cam.targetTexture = prevTarget; } catch { }
                try { RenderTexture.active = prevActive; } catch { }
                if (tex != null) { try { UnityEngine.Object.Destroy(tex); } catch { } }
                if (rt != null) { try { RenderTexture.ReleaseTemporary(rt); } catch { } }
            }
        }

        private static string SanitizeFileSegment(string raw)
        {
            string s = (raw ?? "Item").Trim();
            char[] bad = Path.GetInvalidFileNameChars();
            for (int i = 0; i < bad.Length; i++) s = s.Replace(bad[i], '_');
            s = s.Replace(' ', '_');
            if (s.Length > 28) s = s.Substring(0, 28);
            return string.IsNullOrEmpty(s) ? "Item" : s;
        }
    }
}
