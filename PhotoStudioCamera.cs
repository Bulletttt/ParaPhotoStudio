// PhotoStudioCamera.cs —— v0.7.0 相机光学增强（自由 FOV、镜头倾斜 / 荷兰角、构图辅助线）
// 通过 Harmony Postfix 接管 HybridCamera.Update，不干扰游戏原生 FreeCamera 移动与旋转；退出相机模式立即无痕复原。
using System;
using HarmonyLib;
using UnityEngine;

namespace ParaPhotoStudio
{
    public static class PhotoStudioCamera
    {
        public static bool FovOverride = false;
        public static float TargetFov = 45f;     // 15° ~ 95°（Unity 垂直视野角）
        public static float LastNativeFov = 45f; // 进入相机时的原版 FOV，用于滑块初始值与复位

        public static float RollDeg = 0f;        // -90° ~ +90°（镜头倾斜 / 荷兰角）
        public static int GuideMode = 0;         // 0 = 关闭, 1 = 三分线, 2 = 9:16 竖屏, 3 = 中心十字
        public static bool KeepSceneryVisible = false; // 相机模式内禁止建筑、围墙、树木等因镜头拉近而自动淡出消失

        public static string LastError = "";

        public static void ResetToVanilla()
        {
            FovOverride = false;
            TargetFov = LastNativeFov > 5f ? LastNativeFov : 45f;
            RollDeg = 0f;
            GuideMode = 0;
            LastError = "";
        }

        public static void CaptureNativeFov(Camera cam)
        {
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
                    LastNativeFov = cam.fieldOfView;
                    TargetFov = LastNativeFov;
                }
                else
                {
                    cam.fieldOfView = Mathf.Clamp(TargetFov, 15f, 95f);
                }

                if (Mathf.Abs(RollDeg) > 0.01f)
                {
                    Transform ct = cam.transform;
                    ct.rotation = ct.rotation * Quaternion.AngleAxis(Mathf.Clamp(RollDeg, -90f, 90f), Vector3.forward);
                }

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
}
