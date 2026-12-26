// PhotoStudioInputGuard.cs —— 影棚面板防鼠标/滚轮与输入框打字穿透
// 全面覆盖 Unity 新 InputSystem (ButtonControl / InputAction) 与 Paralives 原生输入层
// (HybridPlayer.HasInputFieldFocused / UpdateKeyboardShortcuts / InputButton / InputVector2 / InputFloat / GraphicRaycaster)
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
        internal static float TypingHoldUntil = 0f;
        internal static bool BypassGuard = false;
        private static Vector2 _lastGuiPos = new Vector2(-9999f, -9999f);
        private static bool _hasGuiPos = false;
        private static bool _extraPatched = false;
        private static PropertyInfo _pDevice = null;
        private static PropertyInfo _pActionName = null;
        private static FieldInfo _fInputBaseName = null;
        private static FieldInfo _fHasInputFocused = null;
        private static bool _forcedInputFocus = false;

        private static readonly FieldInfo FiVal = typeof(InputFloat).GetField("<Value>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiSmooth = typeof(InputFloat).GetField("<SmoothValue>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiVec2Val = typeof(InputVector2).GetField("<Value>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiVec2Smooth = typeof(InputVector2).GetField("<SmoothValue>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);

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

        internal static bool ShouldBlockKeyboard()
        {
            return (PhotoStudioPlugin.InPhotoMode && PhotoStudioHotkeys.IsCapturing)
                || (PhotoStudioPlugin.PanelVisible && (TypingText || Time.unscaledTime < TypingHoldUntil));
        }

        internal static void ResetOnExit()
        {
            UiDrag = false;
            GizmoHover = false;
            GizmoDrag = false;
            TypingText = false;
            TypingHoldUntil = 0f;
            BypassGuard = false;
            if (_forcedInputFocus && _fHasInputFocused != null)
            {
                try
                {
                    PlayerManager pm = PlayerManager.Instance;
                    if (pm != null && pm.HybridPlayer1 != null)
                        _fHasInputFocused.SetValue(pm.HybridPlayer1, false);
                }
                catch { }
                _forcedInputFocus = false;
            }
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

        internal static void ZeroInputVec2(InputVector2 v)
        {
            if (v == null) return;
            try
            {
                if (FiVec2Val != null) FiVec2Val.SetValue(v, Vector2.zero);
                if (FiVec2Smooth != null) FiVec2Smooth.SetValue(v, Vector2.zero);
            }
            catch { }
        }

        internal static void InstallInputSystemPatches(Harmony h)
        {
            if (_extraPatched) return;
            _extraPatched = true;
            int count = 0;

            try
            {
                Type bc = Type.GetType("UnityEngine.InputSystem.Controls.ButtonControl, Unity.InputSystem");
                if (bc != null)
                {
                    _pDevice = bc.GetProperty("device", BindingFlags.Public | BindingFlags.Instance);
                    count += PatchProp(h, bc, "wasPressedThisFrame", "PrefixButton");
                    count += PatchProp(h, bc, "isPressed", "PrefixButton");
                }
            }
            catch { }

            try
            {
                Type ia = Type.GetType("UnityEngine.InputSystem.InputAction, Unity.InputSystem");
                if (ia != null)
                {
                    _pActionName = ia.GetProperty("name", BindingFlags.Public | BindingFlags.Instance);
                    count += PatchMethodNoArgs(h, ia, "WasPressedThisFrame", "PrefixAction");
                    count += PatchMethodNoArgs(h, ia, "WasPressedThisDynamicUpdate", "PrefixAction");
                    count += PatchMethodNoArgs(h, ia, "IsPressed", "PrefixAction");
                    count += PatchProp(h, ia, "triggered", "PrefixAction");
                    count += PatchReadValue(h, ia, typeof(Vector2), "PrefixReadVec2");
                    count += PatchReadValue(h, ia, typeof(float), "PrefixReadFloat");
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
                            count++;
                            break;
                        }
                    }
                }
            }
            catch { }

            count += PatchParalivesNativeInput(h);
            PhotoStudioPlugin.LogBoth("[InputGuard] Installed " + count + " mouse/keyboard hooks.");
        }

        private static int PatchParalivesNativeInput(Harmony h)
        {
            int c = 0;
            try
            {
                Assembly paraAsm = typeof(UIPhotoMode).Assembly;
                if (paraAsm == null) return 0;

                Type tBase = paraAsm.GetType("InputBase");
                if (tBase != null)
                    _fInputBaseName = tBase.GetField("InputName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                // 1) HybridPlayer.HasInputFieldFocused -> 官方原生「正在输入框打字」总开关（同时记录后备字段防 Mono 内联 getter！）
                Type tHp = paraAsm.GetType("HybridPlayer");
                if (tHp != null)
                {
                    _fHasInputFocused = tHp.GetField("<HasInputFieldFocused>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
                    PropertyInfo pFoc = tHp.GetProperty("HasInputFieldFocused", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo gFoc = pFoc != null ? pFoc.GetGetMethod(true) : null;
                    MethodInfo postFoc = typeof(PhotoStudioInputGuard).GetMethod("PostfixHasInputFocused", BindingFlags.NonPublic | BindingFlags.Static);
                    if (gFoc != null && postFoc != null)
                    {
                        h.Patch(gFoc, null, new HarmonyMethod(postFoc));
                        c++;
                    }
                }

                // 2) UpdateFreeCamera.UpdateForPlayer -> 设为 Priority.First 抢在 TABCamera.Plugin 与原版之前短路自由相机，100% 彻底杜绝 WASD/Q/E 与中文输入法晃屏！
                Type tFc = paraAsm.GetType("UpdateFreeCamera");
                if (tFc != null)
                {
                    MethodInfo mFc = tFc.GetMethod("UpdateForPlayer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
                    MethodInfo preFc = typeof(PhotoStudioInputGuard).GetMethod("PrefixFreeCamEnter", BindingFlags.NonPublic | BindingFlags.Static);
                    if (mFc != null && preFc != null)
                    {
                        HarmonyMethod hmFc = new HarmonyMethod(preFc);
                        hmFc.priority = Priority.First;
                        h.Patch(mFc, hmFc);
                        c++;
                    }
                }

                // 2b) UpdateCurrentLayer.UpdateForPlayer -> 打字时阻止 PageUp/PageDown 误切楼层
                Type tCl = paraAsm.GetType("UpdateCurrentLayer");
                if (tCl != null)
                {
                    MethodInfo mCl = tCl.GetMethod("UpdateForPlayer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
                    MethodInfo preCl = typeof(PhotoStudioInputGuard).GetMethod("PrefixSkipShortcuts", BindingFlags.NonPublic | BindingFlags.Static);
                    if (mCl != null && preCl != null)
                    {
                        HarmonyMethod hmCl = new HarmonyMethod(preCl);
                        hmCl.priority = Priority.First;
                        h.Patch(mCl, hmCl);
                        c++;
                    }
                }

                // 3) UpdateKeyboardShortcuts.UpdateForPlayer -> 彻底拦住拍照模式与主界面所有键盘快捷键
                Type tUks = paraAsm.GetType("UpdateKeyboardShortcuts");
                if (tUks != null)
                {
                    MethodInfo mUfp = tUks.GetMethod("UpdateForPlayer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
                    MethodInfo preUfp = typeof(PhotoStudioInputGuard).GetMethod("PrefixSkipShortcuts", BindingFlags.NonPublic | BindingFlags.Static);
                    if (mUfp != null && preUfp != null)
                    {
                        HarmonyMethod hmUfp = new HarmonyMethod(preUfp);
                        hmUfp.priority = Priority.First;
                        h.Patch(mUfp, hmUfp);
                        c++;
                    }
                }

                // 4) InputButton.SetValue(float) -> 拦住回调式写入的所有键盘热键 (Esc/H/Space/1-4 等)
                Type tBtn = paraAsm.GetType("InputButton");
                if (tBtn != null)
                {
                    MethodInfo mSv = tBtn.GetMethod("SetValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo preSv = typeof(PhotoStudioInputGuard).GetMethod("PrefixInputBtnSet", BindingFlags.NonPublic | BindingFlags.Static);
                    if (mSv != null && preSv != null)
                    {
                        h.Patch(mSv, new HarmonyMethod(preSv));
                        c++;
                    }
                }

                // 5) InputVector2.SetValue(Vector2) -> 拦住打字时的 WASD 相机平移
                Type tV2 = paraAsm.GetType("InputVector2");
                if (tV2 != null)
                {
                    MethodInfo mSv = tV2.GetMethod("SetValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo preSv = typeof(PhotoStudioInputGuard).GetMethod("PrefixInputVec2Set", BindingFlags.NonPublic | BindingFlags.Static);
                    if (mSv != null && preSv != null)
                    {
                        h.Patch(mSv, new HarmonyMethod(preSv));
                        c++;
                    }
                }
            }
            catch { }
            return c;
        }

        private static int PatchProp(Harmony h, Type t, string name, string prefixMethod)
        {
            try
            {
                PropertyInfo p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                MethodInfo get = p != null ? p.GetGetMethod() : null;
                if (get == null) return 0;
                MethodInfo prefix = typeof(PhotoStudioInputGuard).GetMethod(prefixMethod, BindingFlags.NonPublic | BindingFlags.Static);
                HarmonyMethod hm = new HarmonyMethod(prefix);
                hm.priority = Priority.First;
                h.Patch(get, hm);
                return 1;
            }
            catch { return 0; }
        }

        private static int PatchMethodNoArgs(Harmony h, Type t, string name, string prefixMethod)
        {
            try
            {
                MethodInfo m = t.GetMethod(name, Type.EmptyTypes);
                if (m == null) return 0;
                MethodInfo prefix = typeof(PhotoStudioInputGuard).GetMethod(prefixMethod, BindingFlags.NonPublic | BindingFlags.Static);
                h.Patch(m, new HarmonyMethod(prefix));
                return 1;
            }
            catch { return 0; }
        }

        private static int PatchReadValue(Harmony h, Type iaType, Type valType, string prefixName)
        {
            try
            {
                MethodInfo[] ms = iaType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
                MethodInfo gen = null;
                for (int i = 0; i < ms.Length; i++)
                {
                    if (ms[i].Name == "ReadValue" && ms[i].IsGenericMethodDefinition && ms[i].GetParameters().Length == 0)
                    {
                        gen = ms[i];
                        break;
                    }
                }
                if (gen == null) return 0;
                MethodInfo closed = gen.MakeGenericMethod(valType);
                MethodInfo prefix = typeof(PhotoStudioInputGuard).GetMethod(prefixName, BindingFlags.NonPublic | BindingFlags.Static);
                if (prefix == null) return 0;
                h.Patch(closed, new HarmonyMethod(prefix));
                return 1;
            }
            catch { return 0; }
        }

        internal static string GetParaInputName(object inst)
        {
            if (inst == null || _fInputBaseName == null) return "";
            try { return (_fInputBaseName.GetValue(inst) as string) ?? ""; } catch { return ""; }
        }

        private static string GetActionName(object act)
        {
            if (act == null || _pActionName == null) return "";
            try { return (_pActionName.GetValue(act, null) as string) ?? ""; } catch { return ""; }
        }

        private static bool IsMouseOrCameraDragAction(string nm)
        {
            if (string.IsNullOrEmpty(nm)) return false;
            return nm.IndexOf("Click", StringComparison.OrdinalIgnoreCase) >= 0
                || nm.IndexOf("Confirm", StringComparison.OrdinalIgnoreCase) >= 0
                || nm.IndexOf("Mouse", StringComparison.OrdinalIgnoreCase) >= 0
                || nm.IndexOf("Pointer", StringComparison.OrdinalIgnoreCase) >= 0
                || nm.IndexOf("Point", StringComparison.OrdinalIgnoreCase) >= 0
                || nm.IndexOf("View", StringComparison.OrdinalIgnoreCase) >= 0
                || nm.IndexOf("Look", StringComparison.OrdinalIgnoreCase) >= 0
                || nm.IndexOf("Scroll", StringComparison.OrdinalIgnoreCase) >= 0
                || nm.IndexOf("Zoom", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool PrefixFreeCamEnter(Player player)
        {
            try
            {
                HybridPlayer hp = (PlayerManager.Instance != null && player != null)
                    ? PlayerManager.Instance.GetHybridPlayer(player) : null;
                if (ShouldBlockKeyboard())
                {
                    if (hp != null)
                    {
                        ZeroInputVec2(hp.CameraMovement);
                        ZeroInputFloat(hp.Pivot);
                        if (_fHasInputFocused != null)
                        {
                            _fHasInputFocused.SetValue(hp, true);
                            _forcedInputFocus = true;
                        }
                    }
                    return false;
                }
                if (_forcedInputFocus && hp != null && _fHasInputFocused != null)
                {
                    _fHasInputFocused.SetValue(hp, false);
                    _forcedInputFocus = false;
                }
            }
            catch { }
            return true;
        }

        private static void PostfixHasInputFocused(ref bool __result)
        {
            if (ShouldBlockKeyboard()) __result = true;
        }

        private static bool PrefixSkipShortcuts()
        {
            return !ShouldBlockKeyboard() && !PhotoStudioHotkeys.IsAnyBindingDownThisFrame();
        }

        private static bool PrefixInputBtnSet(object __instance, ref float state)
        {
            try
            {
                if (!ShouldBlockKeyboard() || state <= 0f) return true;
                string nm = GetParaInputName(__instance);
                if (IsMouseOrCameraDragAction(nm))
                    return !ShouldBlockMouse();
                state = 0f;
                return false;
            }
            catch { return true; }
        }

        private static bool PrefixInputVec2Set(object __instance, ref Vector2 value)
        {
            try
            {
                if (!ShouldBlockKeyboard()) return true;
                string nm = GetParaInputName(__instance);
                if (nm.IndexOf("Mouse", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("Pointer", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("View", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                value = Vector2.zero;
                ZeroInputVec2(__instance as InputVector2);
                return true;
            }
            catch { return true; }
        }

        private static bool PrefixReadVec2(object __instance, ref Vector2 __result)
        {
            try
            {
                if (!ShouldBlockKeyboard()) return true;
                string nm = GetActionName(__instance);
                if (IsMouseOrCameraDragAction(nm)) return true;
                __result = Vector2.zero;
                return false;
            }
            catch { return true; }
        }

        private static bool PrefixReadFloat(object __instance, ref float __result)
        {
            try
            {
                if (!ShouldBlockKeyboard()) return true;
                string nm = GetActionName(__instance);
                if (nm.IndexOf("Zoom", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("Scroll", StringComparison.OrdinalIgnoreCase) >= 0)
                    return !ShouldBlockMouse();
                __result = 0f;
                return false;
            }
            catch { return true; }
        }

        private static bool PrefixAction(object __instance, ref bool __result)
        {
            try
            {
                bool blockMouse = ShouldBlockMouse();
                bool blockKey = ShouldBlockKeyboard();
                if (!blockMouse && !blockKey) return true;
                string nm = GetActionName(__instance);
                if (IsMouseOrCameraDragAction(nm))
                {
                    if (!blockMouse) return true;
                }
                else
                {
                    if (!blockKey) return true;
                }
                __result = false;
                return false;
            }
            catch { return true; }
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
                if (BypassGuard) return true;
                bool blockMouse = ShouldBlockMouse();
                bool blockKey = ShouldBlockKeyboard();
                if (!blockMouse && !blockKey) return true;
                if (__instance == null || _pDevice == null) return true;
                object dev = _pDevice.GetValue(__instance, null);
                if (dev == null) return true;
                string tn = dev.GetType().Name;
                if (blockMouse && (tn.IndexOf("Mouse", StringComparison.OrdinalIgnoreCase) >= 0 || tn.IndexOf("Pointer", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    __result = false;
                    return false;
                }
                if (blockKey && tn.IndexOf("Keyboard", StringComparison.OrdinalIgnoreCase) >= 0)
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
                    return;
                }
                if (PhotoStudioInputGuard.ShouldBlockKeyboard())
                {
                    string nm = PhotoStudioInputGuard.GetParaInputName(__instance);
                    if (nm.IndexOf("Zoom", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        value = 0f;
                        PhotoStudioInputGuard.ZeroInputFloat(__instance);
                    }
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
                if (PhotoStudioInputGuard.ShouldBlockKeyboard())
                {
                    string nm = PhotoStudioInputGuard.GetParaInputName(__instance);
                    if (nm.IndexOf("Zoom", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        PhotoStudioInputGuard.ZeroInputFloat(__instance);
                        return false;
                    }
                }
                return true;
            }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(InputVector2), "Update")]
    internal static class PpsInputVec2UpdatePatch
    {
        private static bool Prefix(InputVector2 __instance)
        {
            try
            {
                if (!PhotoStudioInputGuard.ShouldBlockKeyboard()) return true;
                string nm = PhotoStudioInputGuard.GetParaInputName(__instance);
                if (nm.IndexOf("Mouse", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("Pointer", StringComparison.OrdinalIgnoreCase) >= 0
                    || nm.IndexOf("View", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                PhotoStudioInputGuard.ZeroInputVec2(__instance);
                return false;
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
