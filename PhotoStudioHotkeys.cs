// PhotoStudioHotkeys.cs —— v1.2.0 全功能可自定义快捷键与组合键引擎（支持 Ctrl / Shift / Alt + 键盘/鼠标侧键/中键，持久化至 BepInEx 配置）
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;

namespace ParaPhotoStudio
{
    public enum HotkeyAction
    {
        TogglePanel = 0,
        LockCursorGaze = 1,
        TakePhoto = 2,
        TakeCutout = 3,
        ToggleOfficialUi = 4,
        CycleTarget = 5,
        MocapFreeze = 6,
        MocapCountdown = 7,
        PoseUndo = 8,
        PoseRedo = 9,
        CompareOriginal = 10
    }

    public struct HotkeyCombo
    {
        public KeyCode Key;
        public bool Ctrl;
        public bool Shift;
        public bool Alt;

        public bool IsEmpty { get { return Key == KeyCode.None; } }

        public HotkeyCombo(KeyCode key, bool ctrl, bool shift, bool alt)
        {
            Key = key;
            Ctrl = key != KeyCode.None && ctrl;
            Shift = key != KeyCode.None && shift;
            Alt = key != KeyCode.None && alt;
        }

        public bool SameAs(HotkeyCombo other)
        {
            return Key == other.Key && Ctrl == other.Ctrl && Shift == other.Shift && Alt == other.Alt;
        }

        public string Serialize()
        {
            if (Key == KeyCode.None) return "None";
            StringBuilder sb = new StringBuilder(32);
            if (Ctrl) sb.Append("Ctrl+");
            if (Shift) sb.Append("Shift+");
            if (Alt) sb.Append("Alt+");
            sb.Append(Key.ToString());
            return sb.ToString();
        }

        public string FormatDisplay()
        {
            if (Key == KeyCode.None) return PhotoStudioI18n.T("hk_unbound");
            StringBuilder sb = new StringBuilder(32);
            if (Ctrl) sb.Append("Ctrl + ");
            if (Shift) sb.Append("Shift + ");
            if (Alt) sb.Append("Alt + ");
            sb.Append(PhotoStudioHotkeys.FormatKeyName(Key));
            return sb.ToString();
        }

        public string FormatCompact()
        {
            if (Key == KeyCode.None) return "";
            StringBuilder sb = new StringBuilder(24);
            if (Ctrl) sb.Append("Ctrl+");
            if (Shift) sb.Append("Shift+");
            if (Alt) sb.Append("Alt+");
            sb.Append(PhotoStudioHotkeys.FormatKeyName(Key));
            return sb.ToString();
        }

        public static HotkeyCombo Parse(string raw, HotkeyCombo fallback)
        {
            if (string.IsNullOrEmpty(raw)) return fallback;
            string trimmed = raw.Trim();
            if (string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase))
                return new HotkeyCombo(KeyCode.None, false, false, false);

            bool ctrl = false, shift = false, alt = false;
            KeyCode key = KeyCode.None;
            string[] parts = trimmed.Split(new char[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string tok = parts[i].Trim();
                if (tok.Length == 0) continue;
                if (string.Equals(tok, "Ctrl", StringComparison.OrdinalIgnoreCase) || string.Equals(tok, "Control", StringComparison.OrdinalIgnoreCase))
                    ctrl = true;
                else if (string.Equals(tok, "Shift", StringComparison.OrdinalIgnoreCase))
                    shift = true;
                else if (string.Equals(tok, "Alt", StringComparison.OrdinalIgnoreCase))
                    alt = true;
                else if (tok == "~" || tok == "`")
                    key = KeyCode.BackQuote;
                else
                {
                    try
                    {
                        KeyCode parsed = (KeyCode)Enum.Parse(typeof(KeyCode), tok, true);
                        if (parsed != KeyCode.None && !PhotoStudioHotkeys.IsModifierKey(parsed))
                            key = parsed;
                    }
                    catch { }
                }
            }
            if (key == KeyCode.None) return fallback;
            return new HotkeyCombo(key, ctrl, shift, alt);
        }
    }

    public static class PhotoStudioHotkeys
    {
        public sealed class ActionDef
        {
            public HotkeyAction Action;
            public string ConfigKey;
            public string I18nKey;
            public string Desc;
            public HotkeyCombo DefaultCombo;
        }

        public static readonly ActionDef[] AllDefs = new ActionDef[]
        {
            new ActionDef { Action = HotkeyAction.TogglePanel,      ConfigKey = "TogglePanel",      I18nKey = "hk_act_panel",   Desc = "Show/hide ParaPhotoStudio panel",              DefaultCombo = new HotkeyCombo(KeyCode.BackQuote, false, false, false) },
            new ActionDef { Action = HotkeyAction.LockCursorGaze,   ConfigKey = "LockCursorGaze",   I18nKey = "hk_act_gaze",    Desc = "Start Follow-Cursor gaze or lock/unlock gaze", DefaultCombo = new HotkeyCombo(KeyCode.F9,        false, false, false) },
            new ActionDef { Action = HotkeyAction.TakePhoto,        ConfigKey = "TakePhoto",        I18nKey = "hk_act_photo",   Desc = "Capture HD photo at current multiplier",       DefaultCombo = new HotkeyCombo(KeyCode.P,         false, false, true)  },
            new ActionDef { Action = HotkeyAction.TakeCutout,       ConfigKey = "TakeCutout",       I18nKey = "hk_act_cutout",  Desc = "Capture transparent PNG cutout",               DefaultCombo = new HotkeyCombo(KeyCode.P,         true,  false, true)  },
            new ActionDef { Action = HotkeyAction.CycleTarget,      ConfigKey = "CycleTarget",      I18nKey = "hk_act_target",  Desc = "Switch focused character",                     DefaultCombo = new HotkeyCombo(KeyCode.C,         false, false, true)  },
            new ActionDef { Action = HotkeyAction.ToggleOfficialUi, ConfigKey = "ToggleOfficialUi", I18nKey = "hk_act_offui",   Desc = "Hide/show vanilla right-side Photo Mode UI",   DefaultCombo = new HotkeyCombo(KeyCode.O,         false, false, true)  },
            new ActionDef { Action = HotkeyAction.MocapFreeze,      ConfigKey = "MocapFreeze",      I18nKey = "hk_act_freeze",  Desc = "Freeze/resume live webcam mocap",              DefaultCombo = new HotkeyCombo(KeyCode.F10,       false, false, false) },
            new ActionDef { Action = HotkeyAction.MocapCountdown,   ConfigKey = "MocapCountdown",   I18nKey = "hk_act_count",   Desc = "Start 3-second mocap freeze countdown",        DefaultCombo = new HotkeyCombo(KeyCode.F10,       false, true,  false) },
            new ActionDef { Action = HotkeyAction.PoseUndo,         ConfigKey = "PoseUndo",         I18nKey = "hk_act_undo",    Desc = "Undo 3D pose edit",                            DefaultCombo = new HotkeyCombo(KeyCode.Z,         true,  false, false) },
            new ActionDef { Action = HotkeyAction.PoseRedo,         ConfigKey = "PoseRedo",         I18nKey = "hk_act_redo",    Desc = "Redo 3D pose edit",                            DefaultCombo = new HotkeyCombo(KeyCode.Y,         true,  false, false) },
            new ActionDef { Action = HotkeyAction.CompareOriginal,  ConfigKey = "CompareOriginal",  I18nKey = "hk_act_compare", Desc = "Toggle Before/After original comparison",      DefaultCombo = new HotkeyCombo(KeyCode.B,         false, false, true)  }
        };

        private static readonly HotkeyCombo[] Bindings = new HotkeyCombo[11];
        private static readonly ConfigEntry<string>[] Entries = new ConfigEntry<string>[11];
        private static bool _initialized = false;

        private static bool _capturing = false;
        private static HotkeyAction _captureAction = HotkeyAction.TogglePanel;
        private static float _suppressTriggerUntil = 0f;

        // 反射缓存 Unity.InputSystem.Mouse（确保 Windows 下鼠标侧键 XBUTTON1/XBUTTON2 与中键在任何输入模式下 100% 灵敏响应）
        private static bool _mouseReflInit = false;
        private static PropertyInfo _pMouseCurrent = null;
        private static PropertyInfo _pMouseMid = null;
        private static PropertyInfo _pMouseBack = null;
        private static PropertyInfo _pMouseFwd = null;
        private static PropertyInfo _pBtnWasPressed = null;

        private static void EnsureMouseInputSystemRefl()
        {
            if (_mouseReflInit) return;
            _mouseReflInit = true;
            try
            {
                Type tMouse = Type.GetType("UnityEngine.InputSystem.Mouse, Unity.InputSystem");
                if (tMouse != null)
                {
                    _pMouseCurrent = tMouse.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
                    _pMouseMid = tMouse.GetProperty("middleButton", BindingFlags.Public | BindingFlags.Instance);
                    _pMouseBack = tMouse.GetProperty("backButton", BindingFlags.Public | BindingFlags.Instance);
                    _pMouseFwd = tMouse.GetProperty("forwardButton", BindingFlags.Public | BindingFlags.Instance);
                }
                Type tBtn = Type.GetType("UnityEngine.InputSystem.Controls.ButtonControl, Unity.InputSystem");
                if (tBtn != null)
                    _pBtnWasPressed = tBtn.GetProperty("wasPressedThisFrame", BindingFlags.Public | BindingFlags.Instance);
            }
            catch { }
        }

        private static bool IsNewInputMouseBtnDown(KeyCode k)
        {
            EnsureMouseInputSystemRefl();
            if (_pMouseCurrent == null || _pBtnWasPressed == null) return false;
            PropertyInfo pBtn = null;
            if (k == KeyCode.Mouse2) pBtn = _pMouseMid;
            else if (k == KeyCode.Mouse3) pBtn = _pMouseBack;
            else if (k == KeyCode.Mouse4) pBtn = _pMouseFwd;
            if (pBtn == null) return false;

            PhotoStudioInputGuard.BypassGuard = true;
            try
            {
                object mouse = _pMouseCurrent.GetValue(null, null);
                if (mouse == null) return false;
                object btn = pBtn.GetValue(mouse, null);
                if (btn == null) return false;
                object v = _pBtnWasPressed.GetValue(btn, null);
                return (v is bool) && (bool)v;
            }
            catch { return false; }
            finally { PhotoStudioInputGuard.BypassGuard = false; }
        }

        public static bool IsBindableMouseKey(KeyCode k)
        {
            return k >= KeyCode.Mouse2 && k <= KeyCode.Mouse6;
        }

        private static bool IsKeyOrMouseDown(KeyCode k)
        {
            if (k == KeyCode.None) return false;
            if (IsBindableMouseKey(k))
            {
                int btnIdx = (int)(k - KeyCode.Mouse0);
                if (Input.GetKeyDown(k) || Input.GetMouseButtonDown(btnIdx)) return true;
                return IsNewInputMouseBtnDown(k);
            }
            return Input.GetKeyDown(k);
        }

        public static bool IsCapturing { get { return _capturing; } }
        public static HotkeyAction CapturingAction { get { return _captureAction; } }

        public static void Init(ConfigFile cfg, KeyCode legacyToggleKey, KeyCode legacyFreezeKey)
        {
            if (_initialized) return;
            _initialized = true;

            for (int i = 0; i < AllDefs.Length; i++)
            {
                ActionDef def = AllDefs[i];
                int slot = (int)def.Action;
                if (slot < 0 || slot >= Bindings.Length) continue;
                HotkeyCombo defCombo = def.DefaultCombo;

                // 向下兼容旧版单键配置（仅当用户改过旧配置且新版 Hotkeys 尚未写入时自动继承）
                if (def.Action == HotkeyAction.TogglePanel && legacyToggleKey != KeyCode.BackQuote && legacyToggleKey != KeyCode.None)
                    defCombo = new HotkeyCombo(legacyToggleKey, false, false, false);
                else if (def.Action == HotkeyAction.MocapFreeze && legacyFreezeKey != KeyCode.F10 && legacyFreezeKey != KeyCode.None)
                    defCombo = new HotkeyCombo(legacyFreezeKey, false, false, false);

                Bindings[slot] = defCombo;
                if (cfg != null)
                {
                    try
                    {
                        ConfigEntry<string> entry = cfg.Bind("Hotkeys", def.ConfigKey, defCombo.Serialize(),
                            def.Desc + " (supports Ctrl/Shift/Alt combos, e.g. Alt+P, Ctrl+Shift+Z, F9, or None)");
                        Entries[slot] = entry;
                        Bindings[slot] = HotkeyCombo.Parse(entry.Value, defCombo);
                    }
                    catch { }
                }
            }
        }

        public static HotkeyCombo Get(HotkeyAction act)
        {
            int idx = (int)act;
            if (idx < 0 || idx >= Bindings.Length) return new HotkeyCombo(KeyCode.None, false, false, false);
            return Bindings[idx];
        }

        public static string Format(HotkeyAction act)
        {
            return Get(act).FormatDisplay();
        }

        public static string FormatCompact(HotkeyAction act)
        {
            return Get(act).FormatCompact();
        }

        public static void Set(HotkeyAction act, HotkeyCombo combo)
        {
            int idx = (int)act;
            if (idx < 0 || idx >= Bindings.Length) return;
            Bindings[idx] = combo;
            if (Entries[idx] != null)
            {
                try { Entries[idx].Value = combo.Serialize(); }
                catch { }
            }
        }

        public static void ResetOne(HotkeyAction act)
        {
            for (int i = 0; i < AllDefs.Length; i++)
            {
                if (AllDefs[i].Action == act)
                {
                    Set(act, AllDefs[i].DefaultCombo);
                    return;
                }
            }
        }

        public static void ResetAll()
        {
            CancelCapture();
            for (int i = 0; i < AllDefs.Length; i++)
                Set(AllDefs[i].Action, AllDefs[i].DefaultCombo);
        }

        public static bool HasConflict(HotkeyAction act)
        {
            HotkeyCombo cur = Get(act);
            if (cur.IsEmpty) return false;
            int self = (int)act;
            for (int i = 0; i < Bindings.Length; i++)
            {
                if (i == self) continue;
                if (!Bindings[i].IsEmpty && Bindings[i].SameAs(cur)) return true;
            }
            return false;
        }

        public static void BeginCapture(HotkeyAction act)
        {
            _capturing = true;
            _captureAction = act;
            GUI.FocusControl(null);
            GUIUtility.keyboardControl = 0;
        }

        public static void CancelCapture()
        {
            if (!_capturing) return;
            _capturing = false;
            _suppressTriggerUntil = Time.unscaledTime + 0.25f;
            PhotoStudioInputGuard.TypingHoldUntil = Time.unscaledTime + 0.25f;
        }

        public static bool IsModifierKey(KeyCode k)
        {
            return k == KeyCode.LeftControl || k == KeyCode.RightControl
                || k == KeyCode.LeftShift || k == KeyCode.RightShift
                || k == KeyCode.LeftAlt || k == KeyCode.RightAlt
                || k == KeyCode.AltGr
                || k == KeyCode.LeftCommand || k == KeyCode.RightCommand
                || k == KeyCode.LeftWindows || k == KeyCode.RightWindows;
        }

        private static bool IsCtrlHeld()
        {
            return Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        }

        private static bool IsShiftHeld()
        {
            return Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
        }

        private static bool IsAltHeld()
        {
            return Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt) || Input.GetKey(KeyCode.AltGr);
        }

        public static string GetLiveCaptureLabel()
        {
            bool c = IsCtrlHeld();
            bool s = IsShiftHeld();
            bool a = IsAltHeld();
            if (!c && !s && !a) return PhotoStudioI18n.T("hk_press_any");
            StringBuilder sb = new StringBuilder(32);
            if (c) sb.Append("Ctrl + ");
            if (s) sb.Append("Shift + ");
            if (a) sb.Append("Alt + ");
            sb.Append("...");
            return sb.ToString();
        }

        // 在 Update() 顶部调用：可靠捕获鼠标侧键 (Mouse3/Mouse4/Mouse5/Mouse6) 与中键 (Mouse2)（IMGUI 在部分 Windows 环境下不会转发侧键事件）
        public static bool PollCaptureInUpdate()
        {
            if (!_capturing) return false;
            KeyCode[] mouseKeys = new KeyCode[] { KeyCode.Mouse3, KeyCode.Mouse4, KeyCode.Mouse2, KeyCode.Mouse5, KeyCode.Mouse6 };
            for (int i = 0; i < mouseKeys.Length; i++)
            {
                KeyCode mk = mouseKeys[i];
                if (IsKeyOrMouseDown(mk))
                {
                    Set(_captureAction, new HotkeyCombo(mk, IsCtrlHeld(), IsShiftHeld(), IsAltHeld()));
                    _capturing = false;
                    _suppressTriggerUntil = Time.unscaledTime + 0.25f;
                    PhotoStudioInputGuard.TypingHoldUntil = Time.unscaledTime + 0.25f;
                    return true;
                }
            }
            return false;
        }

        // 在 OnGUI 顶部调用：拦截用户按下的完整修饰键+主键组合（含鼠标侧键/中键）并持久化
        public static bool ProcessCaptureEvent(Event e)
        {
            if (!_capturing || e == null) return false;

            if (e.type == EventType.MouseDown && e.button >= 2 && e.button <= 6)
            {
                KeyCode mk = KeyCode.Mouse0 + e.button;
                bool mCtrl = e.control || IsCtrlHeld();
                bool mShift = e.shift || IsShiftHeld();
                bool mAlt = e.alt || IsAltHeld();
                Set(_captureAction, new HotkeyCombo(mk, mCtrl, mShift, mAlt));
                _capturing = false;
                _suppressTriggerUntil = Time.unscaledTime + 0.25f;
                PhotoStudioInputGuard.TypingHoldUntil = Time.unscaledTime + 0.25f;
                e.Use();
                return true;
            }

            if (e.type != EventType.KeyDown) return false;
            KeyCode kc = e.keyCode;
            if (kc == KeyCode.None) { e.Use(); return true; }

            if (kc == KeyCode.Escape)
            {
                CancelCapture();
                e.Use();
                return true;
            }

            if (IsModifierKey(kc))
            {
                e.Use();
                return true;
            }

            bool ctrl = e.control || IsCtrlHeld();
            bool shift = e.shift || IsShiftHeld();
            bool alt = e.alt || IsAltHeld();

            // 单独按 Backspace / Delete 时清空该快捷键绑定
            if ((kc == KeyCode.Backspace || kc == KeyCode.Delete) && !ctrl && !shift && !alt)
            {
                Set(_captureAction, new HotkeyCombo(KeyCode.None, false, false, false));
                _capturing = false;
                _suppressTriggerUntil = Time.unscaledTime + 0.25f;
                PhotoStudioInputGuard.TypingHoldUntil = Time.unscaledTime + 0.25f;
                e.Use();
                return true;
            }

            // 仅屏蔽左右键防止误录，允许鼠标中键与侧键 (Mouse2~Mouse6)
            if (kc == KeyCode.Mouse0 || kc == KeyCode.Mouse1)
                return false;

            Set(_captureAction, new HotkeyCombo(kc, ctrl, shift, alt));
            _capturing = false;
            _suppressTriggerUntil = Time.unscaledTime + 0.25f;
            PhotoStudioInputGuard.TypingHoldUntil = Time.unscaledTime + 0.25f;
            e.Use();
            return true;
        }

        public static bool IsActionDown(HotkeyAction act)
        {
            if (_capturing || Time.unscaledTime < _suppressTriggerUntil) return false;
            if (PhotoStudioInputGuard.TypingText) return false;
            HotkeyCombo b = Get(act);
            if (b.IsEmpty) return false;
            if (!IsKeyOrMouseDown(b.Key)) return false;
            return IsCtrlHeld() == b.Ctrl && IsShiftHeld() == b.Shift && IsAltHeld() == b.Alt;
        }

        // 供 PhotoStudioInputGuard.PrefixSkipShortcuts 调用：当本帧按下了我们已绑定的任意快捷键时阻止游戏原生快捷键误触发
        public static bool IsAnyBindingDownThisFrame()
        {
            if (!PhotoStudioPlugin.InPhotoMode) return false;
            if (_capturing || Time.unscaledTime < _suppressTriggerUntil) return true;
            if (PhotoStudioInputGuard.TypingText) return false;

            bool c = IsCtrlHeld();
            bool s = IsShiftHeld();
            bool a = IsAltHeld();
            for (int i = 0; i < Bindings.Length; i++)
            {
                HotkeyCombo b = Bindings[i];
                if (b.IsEmpty) continue;
                if (b.Ctrl == c && b.Shift == s && b.Alt == a && IsKeyOrMouseDown(b.Key))
                    return true;
            }
            return false;
        }

        public static string FormatKeyName(KeyCode k)
        {
            if (k == KeyCode.None) return "";
            bool en = PhotoStudioI18n.IsEn;
            if (k == KeyCode.Mouse2) return en ? "Mid" : "中键";
            if (k == KeyCode.Mouse3) return en ? "Side1" : "侧键1";
            if (k == KeyCode.Mouse4) return en ? "Side2" : "侧键2";
            if (k == KeyCode.Mouse5) return en ? "Side3" : "侧键3";
            if (k == KeyCode.Mouse6) return en ? "Side4" : "侧键4";
            if (k == KeyCode.BackQuote) return "~";
            if (k == KeyCode.Minus) return "-";
            if (k == KeyCode.Equals) return "=";
            if (k == KeyCode.LeftBracket) return "[";
            if (k == KeyCode.RightBracket) return "]";
            if (k == KeyCode.Backslash) return "\\";
            if (k == KeyCode.Semicolon) return ";";
            if (k == KeyCode.Quote) return "'";
            if (k == KeyCode.Comma) return ",";
            if (k == KeyCode.Period) return ".";
            if (k == KeyCode.Slash) return "/";
            if (k == KeyCode.Space) return "Space";
            if (k == KeyCode.Return || k == KeyCode.KeypadEnter) return "Enter";
            if (k >= KeyCode.Alpha0 && k <= KeyCode.Alpha9)
                return ((int)(k - KeyCode.Alpha0)).ToString();
            if (k >= KeyCode.Keypad0 && k <= KeyCode.Keypad9)
                return "Num" + ((int)(k - KeyCode.Keypad0)).ToString();
            return k.ToString();
        }
    }
}
