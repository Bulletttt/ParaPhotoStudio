// PhotoStudioPlacement.cs —— v0.9.0 赛博朋克 2077 级多轴角色精细摆位与 3D 屏幕坐标轴拖拽
// 核心特性：
// 1) 选中场景中任意角色（点击小人或点顶部「切换目标」），独立保存并实时应用三轴平移（左右/前后/高度）与三轴旋转（水平/俯仰/倾斜）。
// 2) 支持「相对镜头 / 相对角色 / 世界坐标」三种坐标系切换，位置以世界偏移保存，切换坐标系或转镜头绝不瞬移。
// 3) 支持「标准 (±3.5m / 5cm步进)」与「微调 (±0.30m / 5mm步进)」双精度，俯仰与倾斜围绕腰心旋转不甩出取景框。
// 4) 屏幕 3D 三色坐标轴（红 X / 绿 Y / 蓝 Z）可直接鼠标按住箭头拖拽移动，拍照与隐藏界面自动隐身，退出相机 100% 复原。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace ParaPhotoStudio
{
    public sealed class CharPlacementState
    {
        public CharacterVisual BoundVisual;
        public Vector3 BasePosition;
        public Quaternion BaseRotation;
        public bool HasBase;

        public Vector3 WorldPosOffset;
        public float YawOffsetDeg;
        public float PitchOffsetDeg;
        public float RollOffsetDeg;

        public Vector3 FineAnchorPos;
        public bool HasFineAnchor;
        public bool Modified;
    }

    public static class PhotoStudioPlacement
    {
        // 0 = 相对镜头, 1 = 相对角色, 2 = 世界坐标
        public static int CoordMode = 0;
        public static bool FineMode = false;
        public static bool ShowGizmo = true;
        public static bool LockVanillaDrag = true; // 默认禁用原版「点人粘鼠标当家具乱拖」，仅保留点击选人
        public static string LastError = "";

        private static readonly FieldInfo FiMovedChar = typeof(Player).GetField("MovedCharacterInPhotoMode", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiRotatedChar = typeof(Player).GetField("RotatedCharacterInPhotoMode", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        public static readonly string[] CoordModeNames = new string[] { "相对镜头", "相对角色", "世界坐标" };

        private static readonly Dictionary<ulong, CharPlacementState> StatesByChar
            = new Dictionary<ulong, CharPlacementState>();

        // 双人联动绑定（绑定后挪动 X/Y/Z 或水平转身时，另一位同伴刚体同步移动与绕点旋转，保持双人合拍姿势丝毫不散！）
        public static ulong BoundGuidA = 0UL;
        public static ulong BoundGuidB = 0UL;

        public static bool HasBoundPair
        {
            get { return BoundGuidA != 0UL && BoundGuidB != 0UL && BoundGuidA != BoundGuidB; }
        }

        public static bool IsBound(ulong charGuid)
        {
            return HasBoundPair && charGuid != 0UL && (charGuid == BoundGuidA || charGuid == BoundGuidB);
        }

        public static bool IsPairBound(ulong guidA, ulong guidB)
        {
            if (!HasBoundPair || guidA == 0UL || guidB == 0UL || guidA == guidB) return false;
            return (BoundGuidA == guidA && BoundGuidB == guidB) || (BoundGuidA == guidB && BoundGuidB == guidA);
        }

        public static ulong GetBoundPartner(ulong charGuid)
        {
            if (!HasBoundPair || charGuid == 0UL) return 0UL;
            if (charGuid == BoundGuidA) return BoundGuidB;
            if (charGuid == BoundGuidB) return BoundGuidA;
            return 0UL;
        }

        public static void BindPair(ulong guidA, ulong guidB)
        {
            if (guidA == 0UL || guidB == 0UL || guidA == guidB) return;
            BoundGuidA = guidA;
            BoundGuidB = guidB;
            try
            {
                CharacterManager cm = CharacterManager.Instance;
                if (cm != null && cm.PhotoModeDuplicatedCharacterVisuals != null)
                {
                    CharacterVisual visA;
                    if (cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(guidA, out visA) && visA != null)
                        GetOrCreateState(guidA, visA);
                    CharacterVisual visB;
                    if (cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(guidB, out visB) && visB != null)
                        GetOrCreateState(guidB, visB);
                }
            }
            catch { }
        }

        public static void UnbindPair()
        {
            BoundGuidA = 0UL;
            BoundGuidB = 0UL;
        }

        private static ulong FindGuidForState(CharPlacementState st)
        {
            if (st == null) return 0UL;
            foreach (var kv in StatesByChar)
            {
                if (kv.Value == st) return kv.Key;
            }
            return 0UL;
        }

        // 将主动移动/旋转角色的刚体变换同步传递给已绑定同伴（支持三轴平移 + 绕主动角色锚点水平公转与自转！）
        private static void PropagatePairDelta(ulong moverGuid, Vector3 oldAnchorM, Vector3 newAnchorM, float deltaYawDeg)
        {
            ulong partnerGuid = GetBoundPartner(moverGuid);
            if (partnerGuid == 0UL) return;

            CharPlacementState stP;
            if (!StatesByChar.TryGetValue(partnerGuid, out stP) || stP == null || !stP.HasBase || stP.BoundVisual == null)
            {
                try
                {
                    CharacterManager cm = CharacterManager.Instance;
                    CharacterVisual visP;
                    if (cm != null && cm.PhotoModeDuplicatedCharacterVisuals != null
                        && cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(partnerGuid, out visP) && visP != null)
                    {
                        stP = GetOrCreateState(partnerGuid, visP);
                    }
                }
                catch { }
            }
            if (stP == null || !stP.HasBase || stP.BoundVisual == null) return;

            Vector3 deltaPos = newAnchorM - oldAnchorM;
            bool hasYaw = Mathf.Abs(deltaYawDeg) > 0.0001f;
            if (!hasYaw)
            {
                if (deltaPos.sqrMagnitude < 1e-10f) return;
                stP.WorldPosOffset += deltaPos;
                stP.FineAnchorPos += deltaPos;
            }
            else
            {
                Vector3 oldAnchorP = stP.BasePosition + stP.WorldPosOffset;
                Vector3 rel = oldAnchorP - oldAnchorM;
                Quaternion qYaw = Quaternion.AngleAxis(deltaYawDeg, Vector3.up);
                Vector3 newAnchorP = newAnchorM + (qYaw * rel);
                stP.WorldPosOffset = newAnchorP - stP.BasePosition;
                stP.YawOffsetDeg = Wrap180(stP.YawOffsetDeg + deltaYawDeg);
                stP.FineAnchorPos = stP.WorldPosOffset;
            }
            stP.HasFineAnchor = true;
            stP.Modified = true;
            ApplySingle(stP);
        }

        // 3D 屏幕坐标轴拖拽状态
        private static int _dragAxis = -1; // 0 = X(红), 1 = Y(绿), 2 = Z(蓝)
        private static ulong _dragCharGuid = 0UL;
        private static Vector2 _dragStartMouse;
        private static Vector3 _dragStartOffset;
        private static Vector3 _dragWorldDir;
        private static Vector2 _dragScreenDir;
        private static float _dragPxPerMeter = 120f;
        private static float _dragDeltaMeters = 0f;

        private const float PivotHeight = 0.90f;

        public static void ResetSessionDiag()
        {
            LastError = "";
            CancelGizmoDrag();
            UnbindPair();
        }

        public static void CancelGizmoDrag()
        {
            _dragAxis = -1;
            _dragCharGuid = 0UL;
            PhotoStudioInputGuard.GizmoHover = false;
            PhotoStudioInputGuard.GizmoDrag = false;
        }

        public static bool IsCharacterModified(ulong charGuid)
        {
            if (charGuid == 0UL) return false;
            CharPlacementState st;
            return StatesByChar.TryGetValue(charGuid, out st) && st != null && st.Modified;
        }

        public static int ModifiedCount
        {
            get
            {
                int n = 0;
                foreach (var kv in StatesByChar)
                {
                    if (kv.Value != null && kv.Value.Modified) n++;
                }
                return n;
            }
        }

        public static CharPlacementState GetOrCreateState(ulong charGuid, CharacterVisual vis)
        {
            if (charGuid == 0UL || vis == null) return null;
            CharPlacementState st;
            if (!StatesByChar.TryGetValue(charGuid, out st) || st == null)
            {
                st = new CharPlacementState();
                StatesByChar[charGuid] = st;
            }
            if (!st.HasBase || st.BoundVisual != vis)
            {
                st.BoundVisual = vis;
                st.BasePosition = vis.transform.position;
                st.BaseRotation = vis.transform.rotation;
                st.HasBase = true;
                if (!st.Modified)
                {
                    st.WorldPosOffset = Vector3.zero;
                    st.YawOffsetDeg = 0f;
                    st.PitchOffsetDeg = 0f;
                    st.RollOffsetDeg = 0f;
                }
                st.FineAnchorPos = st.WorldPosOffset;
                st.HasFineAnchor = true;
            }
            return st;
        }

        public static void SetFineMode(bool fine, ulong curGuid, CharacterVisual curVis)
        {
            FineMode = fine;
            if (curGuid != 0UL && curVis != null)
            {
                CharPlacementState st = GetOrCreateState(curGuid, curVis);
                if (st != null)
                {
                    st.FineAnchorPos = st.WorldPosOffset;
                    st.HasFineAnchor = true;
                }
            }
        }

        public static void RecenterFineAnchor(ulong curGuid, CharacterVisual curVis)
        {
            if (curGuid == 0UL || curVis == null) return;
            CharPlacementState st = GetOrCreateState(curGuid, curVis);
            if (st != null)
            {
                st.FineAnchorPos = st.WorldPosOffset;
                st.HasFineAnchor = true;
            }
        }

        public static void ComputeBasis(Camera cam, CharPlacementState st, out Vector3 basisRight, out Vector3 basisUp, out Vector3 basisFwd)
        {
            basisUp = Vector3.up;
            if (CoordMode == 2)
            {
                basisRight = Vector3.right;
                basisFwd = Vector3.forward;
                return;
            }

            if (CoordMode == 1 && st != null && st.HasBase)
            {
                Quaternion yawOnly = Quaternion.AngleAxis(st.YawOffsetDeg, Vector3.up) * st.BaseRotation;
                Vector3 cf = yawOnly * Vector3.forward;
                cf.y = 0f;
                if (cf.sqrMagnitude < 0.0001f) cf = Vector3.forward;
                basisFwd = cf.normalized;
                basisRight = Vector3.Cross(basisUp, basisFwd).normalized;
                return;
            }

            // Mode 0: 相对镜头（投影到水平面，左右与屏幕一致，前后为远离/靠近镜头）
            if (cam != null)
            {
                Vector3 cf = cam.transform.forward;
                cf.y = 0f;
                if (cf.sqrMagnitude < 0.0001f)
                {
                    cf = cam.transform.up;
                    cf.y = 0f;
                }
                if (cf.sqrMagnitude < 0.0001f) cf = Vector3.forward;
                basisFwd = cf.normalized;
                basisRight = Vector3.Cross(basisUp, basisFwd).normalized;
                return;
            }

            basisRight = Vector3.right;
            basisFwd = Vector3.forward;
        }

        public static Vector3 GetDisplayOffset(Camera cam, CharPlacementState st)
        {
            if (st == null) return Vector3.zero;
            Vector3 br, bu, bf;
            ComputeBasis(cam, st, out br, out bu, out bf);
            Vector3 vec = st.HasFineAnchor ? (st.WorldPosOffset - st.FineAnchorPos) : st.WorldPosOffset;
            return new Vector3(
                Vector3.Dot(vec, br),
                Vector3.Dot(vec, bu),
                Vector3.Dot(vec, bf)
            );
        }

        public static void ApplyDisplayAxisDelta(Camera cam, CharPlacementState st, int axis, float delta)
        {
            if (st == null || Mathf.Abs(delta) < 0.00001f) return;
            Vector3 oldAnchor = st.BasePosition + st.WorldPosOffset;
            Vector3 br, bu, bf;
            ComputeBasis(cam, st, out br, out bu, out bf);
            Vector3 dir = (axis == 0) ? br : (axis == 1 ? bu : bf);
            st.WorldPosOffset += dir * delta;
            st.Modified = true;
            ApplySingle(st);
            ulong moverGuid = FindGuidForState(st);
            if (moverGuid != 0UL)
                PropagatePairDelta(moverGuid, oldAnchor, st.BasePosition + st.WorldPosOffset, 0f);
        }

        public static void SetYaw(ulong charGuid, CharacterVisual vis, float newYawDeg)
        {
            CharPlacementState st = GetOrCreateState(charGuid, vis);
            if (st == null) return;
            float oldYaw = st.YawOffsetDeg;
            float wrapped = Wrap180(newYawDeg);
            float dYaw = Wrap180(wrapped - oldYaw);
            st.YawOffsetDeg = wrapped;
            st.Modified = true;
            ApplySingle(st);
            if (Mathf.Abs(dYaw) > 0.0001f)
            {
                Vector3 anchor = st.BasePosition + st.WorldPosOffset;
                PropagatePairDelta(charGuid, anchor, anchor, dYaw);
            }
        }

        public static void NudgeAxis(Camera cam, ulong charGuid, CharacterVisual vis, int axis, float meters)
        {
            CharPlacementState st = GetOrCreateState(charGuid, vis);
            if (st == null) return;
            ApplyDisplayAxisDelta(cam, st, axis, meters);
        }

        public static void NudgeRotation(ulong charGuid, CharacterVisual vis, int rotAxis, float deltaDeg)
        {
            CharPlacementState st = GetOrCreateState(charGuid, vis);
            if (st == null) return;
            float oldYaw = st.YawOffsetDeg;
            if (rotAxis == 0) st.YawOffsetDeg = Wrap180(st.YawOffsetDeg + deltaDeg);
            else if (rotAxis == 1) st.PitchOffsetDeg = Mathf.Clamp(st.PitchOffsetDeg + deltaDeg, -90f, 90f);
            else st.RollOffsetDeg = Mathf.Clamp(st.RollOffsetDeg + deltaDeg, -90f, 90f);
            st.Modified = true;
            ApplySingle(st);
            if (rotAxis == 0)
            {
                float dYaw = Wrap180(st.YawOffsetDeg - oldYaw);
                if (Mathf.Abs(dYaw) > 0.0001f)
                {
                    Vector3 anchor = st.BasePosition + st.WorldPosOffset;
                    PropagatePairDelta(charGuid, anchor, anchor, dYaw);
                }
            }
        }

        public static void FaceCamera(Camera cam, ulong charGuid, CharacterVisual vis, bool backToCamera)
        {
            if (cam == null || vis == null || charGuid == 0UL) return;
            CharPlacementState st = GetOrCreateState(charGuid, vis);
            if (st == null) return;

            Vector3 charPos = st.BasePosition + st.WorldPosOffset;
            Vector3 toCam = cam.transform.position - charPos;
            toCam.y = 0f;
            if (toCam.sqrMagnitude < 0.0001f) return;
            Vector3 targetFwd = backToCamera ? -toCam.normalized : toCam.normalized;

            Vector3 baseFwd = st.BaseRotation * Vector3.forward;
            baseFwd.y = 0f;
            if (baseFwd.sqrMagnitude < 0.0001f) baseFwd = Vector3.forward;
            baseFwd.Normalize();

            float oldYaw = st.YawOffsetDeg;
            float angle = Vector3.SignedAngle(baseFwd, targetFwd, Vector3.up);
            st.YawOffsetDeg = Wrap180(angle);
            st.Modified = true;
            ApplySingle(st);
            float dYaw = Wrap180(st.YawOffsetDeg - oldYaw);
            if (Mathf.Abs(dYaw) > 0.0001f)
                PropagatePairDelta(charGuid, charPos, charPos, dYaw);
        }

        public static void MoveInFrontOfCamera(Camera cam, ulong charGuid, CharacterVisual vis)
        {
            if (cam == null || vis == null || charGuid == 0UL) return;
            CharPlacementState st = GetOrCreateState(charGuid, vis);
            if (st == null) return;

            Vector3 oldAnchor = st.BasePosition + st.WorldPosOffset;
            Vector3 cf = cam.transform.forward;
            cf.y = 0f;
            if (cf.sqrMagnitude < 0.0001f) cf = Vector3.forward;
            cf.Normalize();

            // 落在镜头正前方 1.75 m，优先对齐同层基准地面高度（保持角色原地面高度，不悬空）
            Vector3 targetPos = cam.transform.position + cf * 1.75f;
            targetPos.y = st.BasePosition.y;

            st.WorldPosOffset = targetPos - st.BasePosition;
            st.FineAnchorPos = st.WorldPosOffset;
            st.HasFineAnchor = true;
            st.Modified = true;
            ApplySingle(st);
            PropagatePairDelta(charGuid, oldAnchor, st.BasePosition + st.WorldPosOffset, 0f);
            FaceCamera(cam, charGuid, vis, false);
        }

        public static void MoveBesidePrimary(ulong charGuid, CharacterVisual vis, ulong refGuid, CharacterVisual refVis)
        {
            if (vis == null || refVis == null || charGuid == 0UL || refGuid == 0UL || charGuid == refGuid) return;
            CharPlacementState st = GetOrCreateState(charGuid, vis);
            if (st == null) return;

            Vector3 refPos = refVis.transform.position;
            Vector3 refRight = refVis.transform.right;
            refRight.y = 0f;
            if (refRight.sqrMagnitude < 0.0001f) refRight = Vector3.right;
            refRight.Normalize();

            Vector3 targetPos = refPos + refRight * 0.58f;
            targetPos.y = refPos.y;

            st.WorldPosOffset = targetPos - st.BasePosition;
            st.FineAnchorPos = st.WorldPosOffset;
            st.HasFineAnchor = true;

            // 同时对齐到与参考角色相同的水平朝向
            Vector3 refFwd = refVis.transform.forward;
            refFwd.y = 0f;
            Vector3 baseFwd = st.BaseRotation * Vector3.forward;
            baseFwd.y = 0f;
            if (refFwd.sqrMagnitude > 0.0001f && baseFwd.sqrMagnitude > 0.0001f)
                st.YawOffsetDeg = Wrap180(Vector3.SignedAngle(baseFwd.normalized, refFwd.normalized, Vector3.up));

            st.Modified = true;
            ApplySingle(st);
        }

        public static void ResetCharacter(ulong charGuid, CharacterVisual vis)
        {
            if (charGuid == 0UL) return;
            CharPlacementState st;
            if (!StatesByChar.TryGetValue(charGuid, out st) || st == null) return;

            st.WorldPosOffset = Vector3.zero;
            st.YawOffsetDeg = 0f;
            st.PitchOffsetDeg = 0f;
            st.RollOffsetDeg = 0f;
            st.FineAnchorPos = Vector3.zero;
            st.HasFineAnchor = true;
            st.Modified = false;

            CharacterVisual target = vis != null ? vis : st.BoundVisual;
            if (target != null && st.HasBase)
            {
                target.transform.position = st.BasePosition;
                target.transform.rotation = st.BaseRotation;
            }
            if (_dragCharGuid == charGuid) CancelGizmoDrag();
            if (IsBound(charGuid)) UnbindPair();
        }

        public static void ApplyAll()
        {
            if (!PhotoStudioPlugin.InPhotoMode || StatesByChar.Count == 0) return;
            try
            {
                Transform vanillaActiveTr = GetVanillaDraggingTransform();
                ulong draggedGuid = 0UL;
                Vector3 draggedOldAnchor = Vector3.zero;
                Vector3 draggedNewAnchor = Vector3.zero;
                foreach (var kv in StatesByChar)
                {
                    CharPlacementState st = kv.Value;
                    if (st == null || !st.HasBase || st.BoundVisual == null) continue;
                    // 若用户主动关闭了「防误拖」并正在用原版拖人，则顺从原版位置并同步吸收，避免拉扯打架
                    if (vanillaActiveTr != null && st.BoundVisual.transform == vanillaActiveTr)
                    {
                        draggedGuid = kv.Key;
                        draggedOldAnchor = st.BasePosition + st.WorldPosOffset;
                        st.WorldPosOffset = st.BoundVisual.transform.position - st.BasePosition;
                        st.FineAnchorPos = st.WorldPosOffset;
                        st.HasFineAnchor = true;
                        st.Modified = true;
                        draggedNewAnchor = st.BasePosition + st.WorldPosOffset;
                        continue;
                    }
                    if (!st.Modified) continue;
                    ApplySingle(st);
                }
                if (draggedGuid != 0UL)
                    PropagatePairDelta(draggedGuid, draggedOldAnchor, draggedNewAnchor, 0f);
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }

        internal static void ClearVanillaDrag(Player player)
        {
            if (player == null) return;
            try
            {
                if (FiMovedChar != null) FiMovedChar.SetValue(player, null);
                if (FiRotatedChar != null) FiRotatedChar.SetValue(player, null);
            }
            catch { }
        }

        private static Transform GetVanillaDraggingTransform()
        {
            if (LockVanillaDrag) return null;
            try
            {
                PlayerManager pm = PlayerManager.Instance;
                if (pm == null || pm.Players == null) return null;
                for (int i = 0; i < pm.Players.Count; i++)
                {
                    Player p = pm.Players[i];
                    if (p == null) continue;
                    Transform mt = FiMovedChar != null ? (FiMovedChar.GetValue(p) as Transform) : null;
                    if (mt != null) return mt;
                    Transform rt = FiRotatedChar != null ? (FiRotatedChar.GetValue(p) as Transform) : null;
                    if (rt != null) return rt;
                }
            }
            catch { }
            return null;
        }

        public static void ApplySingle(CharPlacementState st)
        {
            if (st == null || !st.HasBase || st.BoundVisual == null) return;

            Quaternion yawRot = Quaternion.AngleAxis(st.YawOffsetDeg, Vector3.up) * st.BaseRotation;
            Quaternion tiltRot = Quaternion.Euler(st.PitchOffsetDeg, 0f, st.RollOffsetDeg);
            Quaternion finalRot = yawRot * tiltRot;

            Vector3 pivotLocal = new Vector3(0f, PivotHeight, 0f);
            Vector3 baseCenter = st.BasePosition + st.WorldPosOffset + (yawRot * pivotLocal);
            Vector3 finalPos = baseCenter - (finalRot * pivotLocal);

            Transform tr = st.BoundVisual.transform;
            tr.position = finalPos;
            tr.rotation = finalRot;
        }

        public static void RestoreAll()
        {
            CancelGizmoDrag();
            UnbindPair();
            try
            {
                foreach (var kv in StatesByChar)
                {
                    CharPlacementState st = kv.Value;
                    if (st == null || !st.HasBase || st.BoundVisual == null) continue;
                    st.BoundVisual.transform.position = st.BasePosition;
                    st.BoundVisual.transform.rotation = st.BaseRotation;
                }
            }
            catch { }
            StatesByChar.Clear();
            LastError = "";
        }

        // ==================== 3D 屏幕三轴 Gizmo 绘制与鼠标直接拖拽 ====================

        public static void DrawAndHandleGizmo(Camera cam, ulong charGuid, CharacterVisual vis, Texture2D whiteTex, Texture2D dotTex, GUIStyle badgeStyle, Rect panelRect)
        {
            if (!ShowGizmo || cam == null || vis == null || charGuid == 0UL || whiteTex == null)
            {
                PhotoStudioInputGuard.GizmoHover = false;
                if (_dragAxis >= 0) CancelGizmoDrag();
                return;
            }

            CharPlacementState st = GetOrCreateState(charGuid, vis);
            if (st == null) return;

            Event e = Event.current;
            if (e == null) return;

            if (_dragAxis >= 0 && _dragCharGuid != charGuid)
                CancelGizmoDrag();

            // 正在拖拽某条轴
            if (_dragAxis >= 0 && _dragCharGuid == charGuid)
            {
                if (e.type == EventType.MouseDrag && e.button == 0)
                {
                    Vector3 oldAnchor = st.BasePosition + st.WorldPosOffset;
                    float deltaPx = Vector2.Dot(e.mousePosition - _dragStartMouse, _dragScreenDir);
                    float scale = FineMode ? 0.25f : 1.0f;
                    _dragDeltaMeters = (deltaPx / Mathf.Max(25f, _dragPxPerMeter)) * scale;
                    st.WorldPosOffset = _dragStartOffset + _dragWorldDir * _dragDeltaMeters;
                    st.Modified = true;
                    ApplySingle(st);
                    PropagatePairDelta(charGuid, oldAnchor, st.BasePosition + st.WorldPosOffset, 0f);
                    e.Use();
                }
                else if (e.type == EventType.MouseUp || !Input.GetMouseButton(0))
                {
                    st.FineAnchorPos = st.WorldPosOffset;
                    st.HasFineAnchor = true;
                    CancelGizmoDrag();
                    if (e.type == EventType.MouseUp) e.Use();
                }
            }

            Vector3 originWorld = vis.transform.position + Vector3.up * PivotHeight;
            if (vis.BoneTransformByName != null)
            {
                BoneTransform hipsBt;
                if (vis.BoneTransformByName.TryGetValue("Hips", out hipsBt) && hipsBt != null && hipsBt.Transform != null)
                    originWorld = hipsBt.Transform.position;
            }
            Vector3 spO = cam.WorldToScreenPoint(originWorld);
            if (spO.z <= 0.1f)
            {
                PhotoStudioInputGuard.GizmoHover = false;
                return;
            }

            Vector2 guiO = new Vector2(spO.x, Screen.height - spO.y);
            float camDist = Vector3.Distance(cam.transform.position, originWorld);
            float axisWorldLen = Mathf.Clamp(camDist * 0.17f, 0.22f, 0.80f);

            Vector3 br, bu, bf;
            ComputeBasis(cam, st, out br, out bu, out bf);
            Vector3[] worldDirs = new Vector3[] { br, bu, bf };
            Color[] colors = new Color[]
            {
                new Color(0.95f, 0.34f, 0.32f, 0.95f), // 红 X (左右)
                new Color(0.30f, 0.86f, 0.45f, 0.95f), // 绿 Y (高度)
                new Color(0.24f, 0.66f, 1.00f, 0.95f)  // 蓝 Z (前后)
            };
            string[] labels = new string[] { "X", "Y", "Z" };

            bool pointerInPanel = panelRect.Contains(e.mousePosition);
            int hoveredAxis = -1;
            Vector2[] tips = new Vector2[3];
            bool[] valid = new bool[3];

            for (int a = 0; a < 3; a++)
            {
                Vector3 spT = cam.WorldToScreenPoint(originWorld + worldDirs[a] * axisWorldLen);
                if (spT.z <= 0.1f) continue;
                Vector2 guiT = new Vector2(spT.x, Screen.height - spT.y);
                Vector2 diff = guiT - guiO;
                float lenPx = diff.magnitude;
                if (lenPx < 16f) continue;

                // 限制单条轴在屏幕上的最长绘制像素，避免极端广角拉伸过长
                if (lenPx > 140f)
                {
                    guiT = guiO + (diff / lenPx) * 140f;
                    lenPx = 140f;
                }

                tips[a] = guiT;
                valid[a] = true;

                if (!pointerInPanel)
                {
                    float distTip = Vector2.Distance(e.mousePosition, guiT);
                    float distSeg = DistPointToSegment(e.mousePosition, guiO, guiT);
                    if (distTip <= 16f || distSeg <= 8f)
                        hoveredAxis = a;
                }
            }

            PhotoStudioInputGuard.GizmoHover = (hoveredAxis >= 0);
            PhotoStudioInputGuard.GizmoDrag = (_dragAxis >= 0);

            // 鼠标按下开始沿选定轴拖拽
            if (_dragAxis < 0 && hoveredAxis >= 0 && !pointerInPanel && e.type == EventType.MouseDown && e.button == 0)
            {
                _dragAxis = hoveredAxis;
                _dragCharGuid = charGuid;
                _dragStartMouse = e.mousePosition;
                _dragStartOffset = st.WorldPosOffset;
                _dragWorldDir = worldDirs[hoveredAxis];
                Vector2 rawVec = tips[hoveredAxis] - guiO;
                _dragScreenDir = rawVec.normalized;
                // 计算真实的像素/米比例（用未裁剪前的屏幕投影长度）
                Vector3 spRaw = cam.WorldToScreenPoint(originWorld + _dragWorldDir * axisWorldLen);
                Vector2 rawGui = new Vector2(spRaw.x, Screen.height - spRaw.y);
                _dragPxPerMeter = Mathf.Max(25f, Vector2.Distance(rawGui, guiO) / Mathf.Max(0.05f, axisWorldLen));
                _dragDeltaMeters = 0f;
                PhotoStudioInputGuard.GizmoDrag = true;
                e.Use();
            }

            if (e.type != EventType.Repaint) return;

            // 绘制中心参考点
            Color prevCol = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, 0.85f);
            if (dotTex != null)
                GUI.DrawTexture(new Rect(guiO.x - 5f, guiO.y - 5f, 10f, 10f), dotTex);
            else
                GUI.DrawTexture(new Rect(guiO.x - 4f, guiO.y - 4f, 8f, 8f), whiteTex);

            // 绘制三条轴与手柄
            for (int a = 0; a < 3; a++)
            {
                if (!valid[a]) continue;
                bool active = (_dragAxis == a) || (_dragAxis < 0 && hoveredAxis == a);
                Color col = active ? Color.Lerp(colors[a], Color.white, 0.35f) : colors[a];
                if (_dragAxis >= 0 && _dragAxis != a) col.a = 0.35f;

                DrawScreenLine(guiO, tips[a], active ? 3.5f : 2.2f, col, whiteTex);

                float r = active ? 12f : 10f;
                Rect handleRect = new Rect(tips[a].x - r, tips[a].y - r, r * 2f, r * 2f);
                GUI.color = col;
                GUI.DrawTexture(handleRect, dotTex != null ? dotTex : whiteTex);

                GUI.color = Color.white;
                if (badgeStyle != null)
                    GUI.Label(handleRect, labels[a], badgeStyle);

                if (_dragAxis == a && badgeStyle != null)
                {
                    string num = (_dragDeltaMeters >= 0f ? "+" : "")
                        + _dragDeltaMeters.ToString(FineMode ? "0.000" : "0.00", CultureInfo.InvariantCulture) + " m";
                    Rect tipLbl = new Rect(tips[a].x + 14f, tips[a].y - 10f, 76f, 20f);
                    GUI.color = new Color(0.08f, 0.10f, 0.14f, 0.82f);
                    GUI.DrawTexture(tipLbl, whiteTex);
                    GUI.color = Color.white;
                    GUI.Label(tipLbl, num, badgeStyle);
                }
            }

            GUI.color = prevCol;
        }

        private static void DrawScreenLine(Vector2 a, Vector2 b, float width, Color color, Texture2D whiteTex)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 1f) return;
            float angle = Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg;

            Matrix4x4 prevMat = GUI.matrix;
            Color prevCol = GUI.color;
            GUI.color = color;
            GUIUtility.RotateAroundPivot(angle, a);
            GUI.DrawTexture(new Rect(a.x, a.y - width * 0.5f, len, width), whiteTex);
            GUI.matrix = prevMat;
            GUI.color = prevCol;
        }

        private static float DistPointToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float sq = ab.sqrMagnitude;
            if (sq < 0.0001f) return Vector2.Distance(p, a);
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / sq);
            Vector2 proj = a + ab * t;
            return Vector2.Distance(p, proj);
        }

        private static float Wrap180(float deg)
        {
            while (deg > 180f) deg -= 360f;
            while (deg < -180f) deg += 360f;
            return deg;
        }
    }

    // 拦截官方拍照模式「点击已选角色后变成家具黏在鼠标上乱飞」的 UpdateMoveRotateCharacterInPhotoMode（保留正常点击切换选人！）
    [HarmonyPatch(typeof(UpdateMoveRotateCharacterInPhotoMode), "UpdateForPlayer")]
    internal static class PhotoStudioBlockVanillaDragPatch
    {
        private static bool Prefix(Player player)
        {
            try
            {
                if (PhotoStudioPlugin.InPhotoMode && PhotoStudioPlacement.LockVanillaDrag)
                {
                    PhotoStudioPlacement.ClearVanillaDrag(player);
                    return false;
                }
            }
            catch { }
            return true;
        }
    }
}
