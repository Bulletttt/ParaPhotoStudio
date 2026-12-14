// PhotoStudioLookAt.cs —— v0.9.5 独立多角色自然「注视镜头」系统
// 核心原则：
// 1) 每个角色独立保存自己的注视开关、模式、权重与偏移，切换目标摆位/调动作时绝不影响其他角色已调好的眼神！
// 2) 通过 AssetRig.Rig 官方静息骨架自动标定 Head / Eye.L / Eye.R 的真实水平虹膜轴，彻底根治 Blender 骨架偏角引起的翻白眼。
// 3) 仅旋转 Head、Eye.L、Eye.R（及模式 2 的 Spine/Chest），不旋转 Neck；以眼眶正中 (HeadLocalFwd) 限位拉回斜视动作，
//    并取双眼平均真实虹膜方向计算单一共享旋转量同时施加于左右眼，完整保留原生镜像虹膜角、彻底杜绝斗鸡眼。
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ParaPhotoStudio
{
    public sealed class CharLookAtState
    {
        public bool Enabled = false;
        public int LookMode = 1;            // 0 = 仅眼球, 1 = 头部 + 眼球, 2 = 身体 + 头 + 眼
        public float BodyWeight = 0.40f;    // 0 ~ 1
        public float HeadWeight = 0.82f;    // 0 ~ 1
        public float EyeWeight = 1.00f;     // 0 ~ 1
        public float YawBiasDeg = 0f;       // 水平偏移 -25 ~ +25°
        public float PitchBiasDeg = 0f;     // 垂直偏移 -15 ~ +15°
    }

    public static class PhotoStudioLookAt
    {
        private const float EyeOpticalPitchCalibDeg = 0.0f;

        public static int LastAppliedCount = 0;
        public static string LastError = "";

        private sealed class RigEyeAxes
        {
            public Vector3 HeadLocalFwd = Vector3.forward;
            public Vector3 EyeLLocalIris = Vector3.up;
            public Vector3 EyeRLocalIris = Vector3.up;
            public bool Calibrated;
        }

        private sealed class RotRec
        {
            public Transform Tr;
            public Quaternion BaseRot;
            public Quaternion FinalRot;
            public bool Active;
        }

        private static readonly Dictionary<ulong, CharLookAtState> StatesByChar
            = new Dictionary<ulong, CharLookAtState>();
        private static readonly Dictionary<ulong, RigEyeAxes> CalibratedAxesByRig
            = new Dictionary<ulong, RigEyeAxes>();
        private static readonly Dictionary<int, Dictionary<string, RotRec>> SavedRots
            = new Dictionary<int, Dictionary<string, RotRec>>();
        private static bool _loggedOnce = false;

        public static CharLookAtState GetOrCreateState(ulong charGuid)
        {
            if (charGuid == 0UL) return new CharLookAtState();
            CharLookAtState st;
            if (!StatesByChar.TryGetValue(charGuid, out st) || st == null)
            {
                st = new CharLookAtState();
                StatesByChar[charGuid] = st;
            }
            return st;
        }

        public static bool IsCharacterEnabled(ulong charGuid)
        {
            if (charGuid == 0UL) return false;
            CharLookAtState st;
            return StatesByChar.TryGetValue(charGuid, out st) && st != null && st.Enabled;
        }

        public static void SetAllNearbyEnabled(bool enabled, Camera cam)
        {
            if (!enabled)
            {
                foreach (var kv in StatesByChar)
                {
                    if (kv.Value != null) kv.Value.Enabled = false;
                }
                RestoreAllImmediately();
                return;
            }

            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;
            Vector3 cPos = cam != null ? cam.transform.position : Vector3.zero;
            foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
            {
                CharacterVisual vis = kv.Value;
                if (vis == null || !vis.gameObject.activeInHierarchy) continue;
                if (cam != null && (vis.transform.position - cPos).sqrMagnitude > 14f * 14f) continue;
                ulong g = kv.Key != 0UL ? kv.Key : vis.CharacterGUID;
                if (g == 0UL) continue;
                CharLookAtState st = GetOrCreateState(g);
                st.Enabled = true;
            }
            _loggedOnce = false;
        }

        public static void ResetCharacter(ulong charGuid, CharacterVisual vis)
        {
            if (charGuid != 0UL)
            {
                CharLookAtState st;
                if (StatesByChar.TryGetValue(charGuid, out st) && st != null)
                {
                    st.Enabled = false;
                    st.LookMode = 1;
                    st.BodyWeight = 0.40f;
                    st.HeadWeight = 0.82f;
                    st.EyeWeight = 1.00f;
                    st.YawBiasDeg = 0f;
                    st.PitchBiasDeg = 0f;
                }
            }
            if (vis != null) RestoreVisualImmediately(vis.GetInstanceID());
        }

        public static void ClearAllCharacters()
        {
            StatesByChar.Clear();
            _loggedOnce = false;
            LastAppliedCount = 0;
            LastError = "";
            RestoreAllImmediately();
        }

        public static void ResetSessionDiag()
        {
            _loggedOnce = false;
            LastAppliedCount = 0;
            LastError = "";
        }

        public static void BeginFrameRestore()
        {
            if (SavedRots.Count == 0) return;
            foreach (var vkv in SavedRots)
            {
                Dictionary<string, RotRec> recs = vkv.Value;
                if (recs == null) continue;
                foreach (var bkv in recs)
                {
                    RotRec rec = bkv.Value;
                    if (rec == null || !rec.Active || rec.Tr == null) continue;
                    if (Quaternion.Angle(rec.Tr.localRotation, rec.FinalRot) < 2.0f)
                        rec.Tr.localRotation = rec.BaseRot;
                    rec.Active = false;
                }
            }
        }

        public static void RestoreVisualImmediately(int visId)
        {
            Dictionary<string, RotRec> recs;
            if (!SavedRots.TryGetValue(visId, out recs) || recs == null) return;
            foreach (var bkv in recs)
            {
                RotRec rec = bkv.Value;
                if (rec == null || !rec.Active || rec.Tr == null) continue;
                if (Quaternion.Angle(rec.Tr.localRotation, rec.FinalRot) < 5.0f)
                    rec.Tr.localRotation = rec.BaseRot;
                rec.Active = false;
            }
            SavedRots.Remove(visId);
        }

        public static void RestoreAllImmediately()
        {
            if (SavedRots.Count > 0)
            {
                foreach (var vkv in SavedRots)
                {
                    Dictionary<string, RotRec> recs = vkv.Value;
                    if (recs == null) continue;
                    foreach (var bkv in recs)
                    {
                        RotRec rec = bkv.Value;
                        if (rec == null || !rec.Active || rec.Tr == null) continue;
                        if (Quaternion.Angle(rec.Tr.localRotation, rec.FinalRot) < 5.0f)
                            rec.Tr.localRotation = rec.BaseRot;
                        rec.Active = false;
                    }
                }
            }
            SavedRots.Clear();
            LastAppliedCount = 0;
        }

        public static void ApplyAllInPhotoMode()
        {
            if (!PhotoStudioPlugin.InPhotoMode || StatesByChar.Count == 0)
            {
                if (SavedRots.Count > 0) RestoreAllImmediately();
                LastAppliedCount = 0;
                return;
            }

            try
            {
                Camera cam = PhotoStudioPlugin.GetActiveCamera();
                if (cam == null)
                {
                    LastAppliedCount = 0;
                    return;
                }

                CharacterManager cm = CharacterManager.Instance;
                if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null)
                {
                    LastAppliedCount = 0;
                    return;
                }

                Vector3 camPos = cam.transform.position;
                int appliedCount = 0;
                var visuals = cm.PhotoModeDuplicatedCharacterVisuals;

                foreach (var kv in StatesByChar)
                {
                    CharLookAtState st = kv.Value;
                    if (st == null || !st.Enabled) continue;

                    CharacterVisual vis;
                    if (!visuals.TryGetValue(kv.Key, out vis) || vis == null || !vis.gameObject.activeInHierarchy || vis.BoneTransformByName == null)
                        continue;

                    if ((vis.transform.position - camPos).sqrMagnitude > 18f * 18f) continue;

                    bool logThis = !_loggedOnce && (kv.Key == PhotoStudioPlugin.CurrentFocusGuid);
                    ApplyToVisual(vis, st, camPos, logThis);
                    appliedCount++;
                }

                LastAppliedCount = appliedCount;
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + ": " + ex.Message;
                PhotoStudioPlugin.LogBoth("[LookAt][ERR] " + ex);
            }
        }

        // 将目标方向约束在以 refFwd 为中心的舒适锥角内（返回干净的单位方向向量）
        private static Vector3 BuildClampedDir(Vector3 desiredDir, Vector3 refFwd, Vector3 refUp,
            float minYawDeg, float maxYawDeg, float minPitchDeg, float maxPitchDeg,
            float extraYawDeg, float extraPitchDeg)
        {
            Vector3 up = refUp.sqrMagnitude > 0.001f ? refUp.normalized : Vector3.up;
            Vector3 fwd = refFwd.sqrMagnitude > 0.001f ? refFwd.normalized : Vector3.forward;
            Vector3 right = Vector3.Cross(up, fwd);
            if (right.sqrMagnitude < 0.0001f) right = Vector3.right;
            else right.Normalize();
            up = Vector3.Cross(fwd, right).normalized;

            float x = Vector3.Dot(desiredDir, right);
            float y = Vector3.Dot(desiredDir, up);
            float z = Vector3.Dot(desiredDir, fwd);

            float yaw = Mathf.Atan2(x, z) * Mathf.Rad2Deg + extraYawDeg;
            float horiz = Mathf.Sqrt(x * x + z * z);
            float pitch = Mathf.Atan2(y, Mathf.Max(0.0001f, horiz)) * Mathf.Rad2Deg + extraPitchDeg;

            yaw = Mathf.Clamp(yaw, minYawDeg, maxYawDeg);
            pitch = Mathf.Clamp(pitch, minPitchDeg, maxPitchDeg);

            float yr = yaw * Mathf.Deg2Rad;
            float pr = pitch * Mathf.Deg2Rad;
            float cp = Mathf.Cos(pr);
            Vector3 outDir = right * (Mathf.Sin(yr) * cp) + up * Mathf.Sin(pr) + fwd * (Mathf.Cos(yr) * cp);
            return outDir.sqrMagnitude > 0.0001f ? outDir.normalized : fwd;
        }

        private static void ApplyToVisual(CharacterVisual vis, CharLookAtState st, Vector3 camPos, bool logDetail)
        {
            Dictionary<string, BoneTransform> map = vis.BoneTransformByName;
            if (map == null) return;

            Transform spine = GetBone(map, "Spine");
            Transform chest = GetBone(map, "Chest");
            Transform head = GetBone(map, "Head");
            Transform faceRef = GetBone(map, "FaceMaster") ?? head;
            Transform eyeL = GetBone(map, "Eye.L");
            Transform eyeR = GetBone(map, "Eye.R");

            if (head == null && faceRef == null) return;

            RigEyeAxes axes = GetOrCalibrateRigAxes(vis);

            int visId = vis.GetInstanceID();
            Vector3 worldUp = vis.transform.up.sqrMagnitude > 0.001f ? vis.transform.up.normalized : Vector3.up;
            Vector3 visFwd = vis.transform.forward;
            visFwd = (visFwd - worldUp * Vector3.Dot(visFwd, worldUp));
            if (visFwd.sqrMagnitude < 0.001f) visFwd = Vector3.forward;
            else visFwd.Normalize();

            Vector3 beforeHeadFwd = head != null ? head.TransformDirection(axes.HeadLocalFwd).normalized : visFwd;
            Vector3 beforeEyeIris = eyeL != null ? eyeL.TransformDirection(axes.EyeLLocalIris).normalized
                : (eyeR != null ? eyeR.TransformDirection(axes.EyeRLocalIris).normalized : beforeHeadFwd);

            // 1) 模式 2（身体 + 头 + 眼）：仅沿水平竖轴柔和转腰胸，绝不引入侧倾滚转
            if (st.LookMode == 2 && st.BodyWeight > 0.001f && (spine != null || chest != null))
            {
                Transform bodyRef = chest ?? spine;
                Vector3 toCam = camPos - bodyRef.position;
                Vector3 flatToCam = toCam - worldUp * Vector3.Dot(toCam, worldUp);
                if (flatToCam.sqrMagnitude > 0.01f)
                {
                    flatToCam.Normalize();
                    Vector3 bRight = Vector3.Cross(worldUp, visFwd).normalized;
                    float yaw = Mathf.Atan2(Vector3.Dot(flatToCam, bRight), Vector3.Dot(flatToCam, visFwd)) * Mathf.Rad2Deg + st.YawBiasDeg;
                    float totalYaw = Mathf.Clamp(yaw, -36f, 36f) * Mathf.Clamp01(st.BodyWeight);
                    if (Mathf.Abs(totalYaw) > 0.05f)
                    {
                        if (spine != null) ApplyQuatDelta(visId, "Spine", spine, Quaternion.AngleAxis(totalYaw * 0.42f, worldUp));
                        if (chest != null) ApplyQuatDelta(visId, "Chest", chest, Quaternion.AngleAxis(totalYaw * 0.58f, worldUp));
                    }
                }
            }

            // 2) 模式 1/2（头部转向）：基于静息骨架标定的真实面部水平正前向 (HeadLocalFwd)
            float effHeadW = (st.LookMode == 0) ? 0f : Mathf.Clamp01(st.HeadWeight);
            if (effHeadW > 0.001f && head != null)
            {
                Vector3 pivotPos = faceRef != null ? faceRef.position : head.position;
                Vector3 toCam = camPos - pivotPos;
                if (toCam.sqrMagnitude > 0.01f)
                {
                    Vector3 curFwd = head.TransformDirection(axes.HeadLocalFwd).normalized;
                    if (Vector3.Dot(curFwd, visFwd) < -0.5f) curFwd = visFwd;

                    Vector3 targetDir = BuildClampedDir(toCam.normalized, visFwd, worldUp,
                        -68f, 68f, -28f, 26f, st.YawBiasDeg, st.PitchBiasDeg);

                    Quaternion fullDelta = Quaternion.FromToRotation(curFwd, targetDir);
                    Quaternion smoothDelta = Quaternion.Slerp(Quaternion.identity, fullDelta, effHeadW);
                    if (Quaternion.Angle(Quaternion.identity, smoothDelta) > 0.05f)
                        ApplyQuatDelta(visId, "Head", head, smoothDelta);
                }
            }

            // 3) 眼球追焦：真实虹膜轴 + 眼眶正中限位 + 双眼共享旋转量（零斗鸡眼、零翻白眼）
            if (st.EyeWeight > 0.001f && (eyeL != null || eyeR != null))
            {
                Vector3 eyeMid = (eyeL != null && eyeR != null)
                    ? ((eyeL.position + eyeR.position) * 0.5f)
                    : (eyeL != null ? eyeL.position : eyeR.position);

                Vector3 toCam = camPos - eyeMid;
                if (toCam.sqrMagnitude > 0.01f)
                {
                    Vector3 refHeadFwd = head != null ? head.TransformDirection(axes.HeadLocalFwd).normalized : visFwd;
                    if (refHeadFwd.sqrMagnitude < 0.001f) refHeadFwd = visFwd;

                    Vector3 curEyesAvg;
                    if (eyeL != null && eyeR != null)
                    {
                        Vector3 irisL = eyeL.TransformDirection(axes.EyeLLocalIris);
                        Vector3 irisR = eyeR.TransformDirection(axes.EyeRLocalIris);
                        curEyesAvg = irisL + irisR;
                        curEyesAvg = curEyesAvg.sqrMagnitude > 0.001f ? curEyesAvg.normalized : refHeadFwd;
                    }
                    else
                    {
                        curEyesAvg = (eyeL != null
                            ? eyeL.TransformDirection(axes.EyeLLocalIris)
                            : eyeR.TransformDirection(axes.EyeRLocalIris)).normalized;
                    }
                    if (Vector3.Dot(curEyesAvg, refHeadFwd) < 0.25f)
                        curEyesAvg = refHeadFwd;

                    float biasScale = (st.LookMode == 0) ? 1f : (1f - effHeadW);
                    Vector3 targetEyeDir = BuildClampedDir(toCam.normalized, refHeadFwd, worldUp,
                        -16f, 16f, -10f, 6f,
                        st.YawBiasDeg * biasScale,
                        st.PitchBiasDeg * biasScale - EyeOpticalPitchCalibDeg);

                    Quaternion fullEyeDelta = Quaternion.FromToRotation(curEyesAvg, targetEyeDir);
                    Quaternion smoothEyeDelta = Quaternion.Slerp(Quaternion.identity, fullEyeDelta, Mathf.Clamp01(st.EyeWeight));
                    if (Quaternion.Angle(Quaternion.identity, smoothEyeDelta) > 0.05f)
                    {
                        if (eyeL != null) ApplyQuatDelta(visId, "Eye.L", eyeL, smoothEyeDelta);
                        if (eyeR != null) ApplyQuatDelta(visId, "Eye.R", eyeR, smoothEyeDelta);
                    }
                }
            }

            if (logDetail)
            {
                _loggedOnce = true;
                Vector3 afterHeadFwd = head != null ? head.TransformDirection(axes.HeadLocalFwd).normalized : visFwd;
                Vector3 afterEyeIris = eyeL != null ? eyeL.TransformDirection(axes.EyeLLocalIris).normalized
                    : (eyeR != null ? eyeR.TransformDirection(axes.EyeRLocalIris).normalized : afterHeadFwd);
                Vector3 ep = eyeL != null ? eyeL.position : (head != null ? head.position : vis.transform.position);
                PhotoStudioPlugin.LogBoth("[Diag] LookAt v0.9.5 cal=" + axes.Calibrated + " mode=" + st.LookMode + " target=" + PhotoStudioPlugin.CurrentFocusName
                    + " toCam=" + (camPos - ep).normalized
                    + " headBefore=" + beforeHeadFwd + " headAfter=" + afterHeadFwd
                    + " irisBefore=" + beforeEyeIris + " irisAfter=" + afterEyeIris);
            }
        }

        private static RigEyeAxes GetOrCalibrateRigAxes(CharacterVisual vis)
        {
            ulong rigGuid = 0UL;
            GameObject rigPrefab = null;
            if (vis != null && vis.CharacterAnimator != null && vis.CharacterAnimator.AssetRig != null)
            {
                rigGuid = vis.CharacterAnimator.AssetRig.GUID;
                rigPrefab = vis.CharacterAnimator.AssetRig.Rig;
            }

            RigEyeAxes cached;
            if (CalibratedAxesByRig.TryGetValue(rigGuid, out cached) && cached != null)
                return cached;

            RigEyeAxes axes = new RigEyeAxes();
            try
            {
                if (rigPrefab != null)
                {
                    Transform rigTf = rigPrefab.transform;
                    Transform rHead = FindChildRecursive(rigTf, "Head");
                    Transform rEyeL = FindChildRecursive(rigTf, "Eye.L");
                    Transform rEyeR = FindChildRecursive(rigTf, "Eye.R");

                    if (rHead != null)
                    {
                        Vector3 rigUp = rigTf.up.sqrMagnitude > 0.001f ? rigTf.up.normalized : Vector3.up;
                        Vector3 restFaceHoriz = rHead.forward - rigUp * Vector3.Dot(rHead.forward, rigUp);
                        if (restFaceHoriz.sqrMagnitude < 0.001f) restFaceHoriz = rigTf.forward;
                        restFaceHoriz.Normalize();

                        axes.HeadLocalFwd = rHead.InverseTransformDirection(restFaceHoriz).normalized;
                        if (rEyeL != null)
                            axes.EyeLLocalIris = rEyeL.InverseTransformDirection(restFaceHoriz).normalized;
                        if (rEyeR != null)
                            axes.EyeRLocalIris = rEyeR.InverseTransformDirection(restFaceHoriz).normalized;
                        axes.Calibrated = (rEyeL != null || rEyeR != null);

                        float headOff = Vector3.Angle(rHead.forward, restFaceHoriz);
                        float eyeLOff = rEyeL != null ? Vector3.Angle(rEyeL.up, restFaceHoriz) : 0f;
                        float eyeROff = rEyeR != null ? Vector3.Angle(rEyeR.up, restFaceHoriz) : 0f;
                        PhotoStudioPlugin.LogBoth("[LookAt] Rig axes calibrated (rig=" + rigGuid
                            + "): headOff=" + headOff.ToString("0.0") + "deg eyeLOff=" + eyeLOff.ToString("0.0")
                            + "deg eyeROff=" + eyeROff.ToString("0.0") + "deg headLocal=" + axes.HeadLocalFwd
                            + " eyeLLocal=" + axes.EyeLLocalIris + " eyeRLocal=" + axes.EyeRLocalIris);
                    }
                }
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[LookAt] Rig calibration fallback: " + ex.Message);
            }

            CalibratedAxesByRig[rigGuid] = axes;
            return axes;
        }

        private static Transform FindChildRecursive(Transform root, string targetName)
        {
            if (root == null) return null;
            if (string.Equals(root.name, targetName, StringComparison.Ordinal)) return root;
            int cc = root.childCount;
            for (int i = 0; i < cc; i++)
            {
                Transform hit = FindChildRecursive(root.GetChild(i), targetName);
                if (hit != null) return hit;
            }
            return null;
        }

        private static void ApplyQuatDelta(int visId, string name, Transform tr, Quaternion worldDelta)
        {
            Dictionary<string, RotRec> recs;
            if (!SavedRots.TryGetValue(visId, out recs) || recs == null)
            {
                recs = new Dictionary<string, RotRec>();
                SavedRots[visId] = recs;
            }
            RotRec rec;
            if (!recs.TryGetValue(name, out rec) || rec == null || rec.Tr != tr)
            {
                rec = new RotRec { Tr = tr };
                recs[name] = rec;
            }

            Quaternion baseRot = tr.localRotation;
            tr.rotation = worldDelta * tr.rotation;

            rec.BaseRot = baseRot;
            rec.FinalRot = tr.localRotation;
            rec.Active = true;
        }

        private static Transform GetBone(Dictionary<string, BoneTransform> map, string name)
        {
            BoneTransform bt;
            if (map.TryGetValue(name, out bt) && bt != null) return bt.Transform;
            return null;
        }
    }

    [HarmonyPatch(typeof(UpdateCharacterBoneDeformations), "Update")]
    internal static class PhotoStudioLookAtPreUpdatePatch
    {
        [HarmonyPriority(Priority.High)]
        private static void Prefix()
        {
            try { PhotoStudioLookAt.BeginFrameRestore(); }
            catch (Exception ex) { PhotoStudioLookAt.LastError = "PreUpd:" + ex.Message; }
        }
    }

    [HarmonyPatch(typeof(UpdateCharacterBoneDeformations), "LateUpdate")]
    internal static class PhotoStudioLookAtPatch
    {
        [HarmonyPriority(Priority.Low)]
        private static void Postfix()
        {
            try
            {
                PhotoStudioLookAt.BeginFrameRestore();
                PhotoStudioLookAt.ApplyAllInPhotoMode();
            }
            catch (Exception ex) { PhotoStudioLookAt.LastError = "Post:" + ex.Message; }
        }
    }
}
