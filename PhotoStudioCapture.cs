// PhotoStudioCapture.cs —— v1.0.0 快门单帧超清离屏重渲染引擎（2x 4K / 3x 6K + 满血 HBAO / SMAA High / LOD）
// 仅在按下快门那一帧将画面以超分辨率重新走一遍 URP 完整管线与后期调色，预览期间依然零额外显卡负载。
using System;
using System.Collections;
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

            // 等待整帧 Update + LateUpdate（含骨骼精修、注视镜头、镜头倾斜与 Volume 更新）全部就绪
            yield return new WaitForEndOfFrame();

            RenderTexture rt = null;
            Texture2D tex = null;
            RenderTexture prevCamTarget = cam.targetTexture;
            RenderTexture prevActiveRt = RenderTexture.active;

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

                // 重新提交 3D 地形草丛与植被（主渲染结束时 DrawMeshInstanced 队列已清空，不补交会导致前景草全部消失！）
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

                // 单帧屏蔽选人/悬停白边，并按超清倍率等比放开 Bokeh 景深散景半径上限
                SuppressOutlines = true;
                ActiveCaptureScale = effScale;

                cam.targetTexture = rt;
                cam.Render();

                SuppressOutlines = false;
                ActiveCaptureScale = 1f;

                RenderTexture.active = rt;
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
                try { PhotoStudioPostFX.UpdatePostFX(true, cam, PhotoStudioPlugin.CurrentFocusVisual); } catch { }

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
    }
}
