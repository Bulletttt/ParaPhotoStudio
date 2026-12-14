// PhotoStudioInputGuard.cs —— 影棚面板防点击与滚轮穿透（复用已验证的 HybridPlayer.OnZoom / InputFloat / GraphicRaycaster 拦截）
using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ParaPhotoStudio
{
    internal static class PhotoStudioInputGuard
    {
        internal static bool UiDrag = false;
        internal static bool GizmoHover = false;
        internal static bool GizmoDrag = false;
        internal static bool TypingText = false;
        private static Vector2 _lastGuiPos = new Vector2(-9999f, -9999f);
        private static bool _hasGuiPos = false;
        private static bool _extraPatched = false;
        private static PropertyInfo _pDevice = null;

        private static readonly FieldInfo FiVal = typeof(InputFloat).GetField("<Value>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiSmooth = typeof(InputFloat).GetField("<SmoothValue>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);

        internal static void NoteGui(Vector2 p)
        {
            _lastGuiPos = p;
            _hasGuiPos = true;
        }

        internal static bool PointerOnPanel()
        {
            if (!PhotoStudioPlugin.PanelVisible) return false;
            Rect r = PhotoStudioPlugin.PanelRect;
            if (r.width <= 1f || r.height <= 1f) return false;
            const float P = 10f;
            Rect pad = new Rect(r.x - P, r.y - P, r.width + P * 2f, r.height + P * 2f);
            Vector2 g;
            if (_hasGuiPos) g = _lastGuiPos;
            else
            {
                Vector3 m = Input.mousePosition;
                g = new Vector2(m.x, Screen.height - m.y);
            }
            return pad.Contains(g);
        }

        internal static bool ShouldBlockMouse()
        {
            if (PhotoStudioPlugin.InPhotoMode && PhotoStudioPlugin.IsCaptureShieldActive) return true;
            return PhotoStudioPlugin.PanelVisible && (UiDrag || GizmoHover || GizmoDrag || PointerOnPanel());
        }

        internal static void ZeroInputFloat(InputFloat f)
        {
            if (f == null) return;
            try
            {
                if (FiVal != null) FiVal.SetValue(f, 0f);
                if (FiSmooth != null) FiSmooth.SetValue(f, 0f);
            }
            catch { }
        }

        internal static void InstallInputSystemPatches(Harmony h)
        {
            if (_extraPatched) return;
            _extraPatched = true;

            try
            {
                Type bc = Type.GetType("UnityEngine.InputSystem.Controls.ButtonControl, Unity.InputSystem");
                if (bc != null)
                {
                    _pDevice = bc.GetProperty("device", BindingFlags.Public | BindingFlags.Instance);
                    PatchProp(h, bc, "wasPressedThisFrame");
                    PatchProp(h, bc, "isPressed");
                }
            }
            catch { }

            try
            {
                Type gr = Type.GetType("UnityEngine.UI.GraphicRaycaster, UnityEngine.UI");
                if (gr != null)
                {
                    MethodInfo[] ms = gr.GetMethods(BindingFlags.Public | BindingFlags.Instance);
                    MethodInfo prefix = typeof(PhotoStudioInputGuard).GetMethod("PrefixGraphicRaycast", BindingFlags.NonPublic | BindingFlags.Static);
                    for (int i = 0; i < ms.Length; i++)
                    {
                        if (ms[i].Name == "Raycast" && ms[i].GetParameters().Length == 2)
                        {
                            h.Patch(ms[i], new HarmonyMethod(prefix));
                            break;
                        }
                    }
                }
            }
            catch { }
        }

        private static void PatchProp(Harmony h, Type t, string name)
        {
            try
            {
                PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                MethodInfo get = p != null ? p.GetGetMethod() : null;
                if (get == null) return;
                MethodInfo prefix = typeof(PhotoStudioInputGuard).GetMethod("PrefixButton", BindingFlags.NonPublic | BindingFlags.Static);
                h.Patch(get, new HarmonyMethod(prefix));
            }
            catch { }
        }

        private static bool PrefixGraphicRaycast()
        {
            try { return !ShouldBlockMouse(); }
            catch { return true; }
        }

        private static bool PrefixButton(object __instance, ref bool __result)
        {
            try
            {
                bool blockMouse = ShouldBlockMouse();
                bool blockKey = PhotoStudioPlugin.PanelVisible && TypingText;
                if (!blockMouse && !blockKey) return true;
                if (__instance == null || _pDevice == null) return true;
                object dev = _pDevice.GetValue(__instance, null);
                if (dev == null) return true;
                string tn = dev.GetType().Name;
                if (blockMouse && (tn == "Mouse" || tn == "Pointer"))
                {
                    __result = false;
                    return false;
                }
                if (blockKey && tn == "Keyboard")
                {
                    __result = false;
                    return false;
                }
                return true;
            }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(InputManager), "IsPointerOverUI")]
    internal static class PpsPointerOverUiPatch
    {
        private static void Postfix(ref bool __result)
        {
            try { if (PhotoStudioInputGuard.ShouldBlockMouse()) __result = true; }
            catch { }
        }
    }

    [HarmonyPatch(typeof(HybridPlayer), "OnZoom")]
    internal static class PpsOnZoomPatch
    {
        private static bool Prefix(HybridPlayer __instance)
        {
            try
            {
                if (PhotoStudioInputGuard.ShouldBlockMouse())
                {
                    if (__instance != null && __instance.Zoom != null)
                        PhotoStudioInputGuard.ZeroInputFloat(__instance.Zoom);
                    return false;
                }
                return true;
            }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(InputFloat), "SetValue", new Type[] { typeof(float) })]
    internal static class PpsInputFloatSetPatch
    {
        private static void Prefix(InputFloat __instance, ref float value)
        {
            try
            {
                if (PhotoStudioInputGuard.ShouldBlockMouse())
                {
                    value = 0f;
                    PhotoStudioInputGuard.ZeroInputFloat(__instance);
                }
            }
            catch { }
        }
    }

    [HarmonyPatch(typeof(InputFloat), "Update")]
    internal static class PpsInputFloatUpdatePatch
    {
        private static bool Prefix(InputFloat __instance)
        {
            try
            {
                if (PhotoStudioInputGuard.ShouldBlockMouse())
                {
                    PhotoStudioInputGuard.ZeroInputFloat(__instance);
                    return false;
                }
                return true;
            }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(Input), "get_mouseScrollDelta")]
    internal static class PpsMouseScrollDeltaPatch
    {
        private static bool Prefix(ref Vector2 __result)
        {
            try
            {
                if (PhotoStudioInputGuard.ShouldBlockMouse()) { __result = Vector2.zero; return false; }
                return true;
            }
            catch { return true; }
        }
    }
}
