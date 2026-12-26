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
        public int TargetMode = 0;          // 0 = 看镜头 Camera, 1 = 看同伴 Partner, 2 = 看鼠标 Cursor
        public ulong PartnerGuid = 0UL;     // TargetMode == 1 时注视的同伴 GUID（0 则自动选最近可见同伴）
        public bool CursorLocked = false;   // TargetMode == 2 时是否锁定当前鼠标注视点
        public bool HasCursorPoint = false;
        public Vector3 CursorWorldPoint = Vector3.zero;
        public float BodyWeight = 0.40f;    // 0 ~ 1
        public float HeadWeight = 0.82f;    // 0 ~ 1
        public float EyeWeight = 1.00f;     // 0 ~ 1
        public float YawBiasDeg = 0f;       // 水平偏移 -25 ~ +25°
        public float PitchBiasDeg = 0f;     // 垂直偏移 -15 ~ +15°
        public bool AutoOpenEyes = true;    // 开启注视时自动睁开躺卧/小憩/眨眼闭合的眼睑（完整保留捏脸）
    }

    public static class PhotoStudioLookAt
    {
        private const float EyeOpticalPitchCalibDeg = 0.0f;

        public static int LastAppliedCount = 0;
        public static string LastError = "";

        private sealed class RigEyeAxes
        {
            public Vector3 HeadLocalFwd = Vector3.forward;
            public Vector3 HeadLocalUp = Vector3.up;
            public Vector3 NeckLocalFwd = Vector3.forward;
            public Vector3 NeckLocalUp = Vector3.up;
            public Vector3 ChestLocalFwd = Vector3.forward;
            public Vector3 ChestLocalUp = Vector3.up;
            public Vector3 SpineLocalFwd = Vector3.forward;
            public Vector3 SpineLocalUp = Vector3.up;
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

        private sealed class LidBackup
        {
            public Transform Tr;
            public Vector3 Pos;
            public Quaternion Rot;
        }

        private static readonly string[] EyelidBoneNames = new string[]
        {
            "UpperLid.L", "UpperLid.R", "LowerLid.L", "LowerLid.R"
        };

        private static readonly Dictionary<ulong, CharLookAtState> StatesByChar
            = new Dictionary<ulong, CharLookAtState>();
        private static readonly Dictionary<ulong, RigEyeAxes> CalibratedAxesByRig
            = new Dictionary<ulong, RigEyeAxes>();
        private static readonly Dictionary<int, Dictionary<string, RotRec>> SavedRots
            = new Dictionary<int, Dictionary<string, RotRec>>();
        private static readonly Dictionary<int, List<LidBackup>> PreLidBackups
            = new Dictionary<int, List<LidBackup>>();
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

        public static bool IsMutualGaze(ulong guidA, ulong guidB)
        {
            if (guidA == 0UL || guidB == 0UL || guidA == guidB) return false;
            CharLookAtState stA, stB;
            if (!StatesByChar.TryGetValue(guidA, out stA) || stA == null || !stA.Enabled || stA.TargetMode != 1) return false;
            if (!StatesByChar.TryGetValue(guidB, out stB) || stB == null || !stB.Enabled || stB.TargetMode != 1) return false;
            return (stA.PartnerGuid == 0UL || stA.PartnerGuid == guidB) && (stB.PartnerGuid == 0UL || stB.PartnerGuid == guidA);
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
                    st.TargetMode = 0;
                    st.PartnerGuid = 0UL;
                    st.CursorLocked = false;
                    st.HasCursorPoint = false;
                    st.CursorWorldPoint = Vector3.zero;
                    st.BodyWeight = 0.40f;
                    st.HeadWeight = 0.82f;
                    st.EyeWeight = 1.00f;
                    st.YawBiasDeg = 0f;
                    st.PitchBiasDeg = 0f;
                    st.AutoOpenEyes = true;
                }
            }
            if (vis != null) RestoreVisualImmediately(vis.GetInstanceID());
        }

        public static ulong ResolvePartnerFor(ulong charGuid, CharacterVisual vis)
        {
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null || charGuid == 0UL) return 0UL;
            var dict = cm.PhotoModeDuplicatedCharacterVisuals;

            CharLookAtState st;
            if (StatesByChar.TryGetValue(charGuid, out st) && st != null && st.PartnerGuid != 0UL && st.PartnerGuid != charGuid)
            {
                CharacterVisual pv;
                if (dict.TryGetValue(st.PartnerGuid, out pv) && pv != null && pv.gameObject.activeInHierarchy && !PhotoStudioBackdrop.IsCharHidden(st.PartnerGuid))
                    return st.PartnerGuid;
            }
            return PhotoStudioDuoPose.ResolvePartnerGuid(charGuid, vis);
        }

        public static void CyclePartnerFor(ulong charGuid, CharacterVisual vis)
        {
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null || charGuid == 0UL) return;

            Vector3 posA = vis != null ? vis.transform.position : Vector3.zero;
            List<KeyValuePair<ulong, float>> cands = new List<KeyValuePair<ulong, float>>();
            foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
            {
                if (kv.Key == charGuid || kv.Value == null || !kv.Value.gameObject.activeInHierarchy) continue;
                if (PhotoStudioBackdrop.IsCharHidden(kv.Key)) continue;
                cands.Add(new KeyValuePair<ulong, float>(kv.Key, (kv.Value.transform.position - posA).sqrMagnitude));
            }
            if (cands.Count == 0) return;
            cands.Sort(delegate(KeyValuePair<ulong, float> x, KeyValuePair<ulong, float> y) { return x.Value.CompareTo(y.Value); });

            int limit = Mathf.Min(cands.Count, 8);
            ulong cur = ResolvePartnerFor(charGuid, vis);
            int curIdx = -1;
            for (int i = 0; i < limit; i++)
            {
                if (cands[i].Key == cur) { curIdx = i; break; }
            }
            CharLookAtState st = GetOrCreateState(charGuid);
            st.PartnerGuid = cands[(curIdx + 1) % limit].Key;
            _loggedOnce = false;
        }

        public static bool EnableMutualGaze(ulong guidA, CharacterVisual visA)
        {
            if (guidA == 0UL || visA == null) return false;
            ulong guidB = ResolvePartnerFor(guidA, visA);
            if (guidB == 0UL || guidB == guidA) return false;

            CharLookAtState stA = GetOrCreateState(guidA);
            stA.Enabled = true;
            stA.TargetMode = 1;
            stA.PartnerGuid = guidB;
            stA.YawBiasDeg = 0f;
            stA.PitchBiasDeg = 0f;

            CharLookAtState stB = GetOrCreateState(guidB);
            stB.Enabled = true;
            stB.TargetMode = 1;
            stB.PartnerGuid = guidA;
            stB.YawBiasDeg = 0f;
            stB.PitchBiasDeg = 0f;

            _loggedOnce = false;
            return true;
        }

        private static Vector3 GetVisualEyeMidpoint(CharacterVisual vis)
        {
            if (vis == null) return Vector3.zero;
            Dictionary<string, BoneTransform> map = vis.BoneTransformByName;
            if (map != null)
            {
                Transform eyeL = GetBone(map, "Eye.L");
                Transform eyeR = GetBone(map, "Eye.R");
                if (eyeL != null && eyeR != null) return (eyeL.position + eyeR.position) * 0.5f;
                if (eyeL != null) return eyeL.position;
                if (eyeR != null) return eyeR.position;
                Transform head = GetBone(map, "Head");
                if (head != null) return head.position + vis.transform.up * 0.06f;
            }
            return vis.transform.position + vis.transform.up * 1.55f;
        }

        private static Vector3 ResolveTargetWorldPos(ulong charGuid, CharacterVisual vis, CharLookAtState st,
            Camera cam, Dictionary<ulong, CharacterVisual> visuals, Dictionary<ulong, Vector3> preEyeMids)
        {
            Vector3 camPos = cam.transform.position;
            if (st.TargetMode == 1)
            {
                ulong partnerGuid = ResolvePartnerFor(charGuid, vis);
                if (partnerGuid != 0UL && partnerGuid != charGuid)
                {
                    Vector3 pMid;
                    if (preEyeMids.TryGetValue(partnerGuid, out pMid)) return pMid;
                    CharacterVisual pVis;
                    if (visuals.TryGetValue(partnerGuid, out pVis) && pVis != null && pVis.gameObject.activeInHierarchy)
                        return GetVisualEyeMidpoint(pVis);
                }
                return camPos;
            }

            if (st.TargetMode == 2)
            {
                Vector3 eyeMid = preEyeMids.ContainsKey(charGuid) ? preEyeMids[charGuid] : GetVisualEyeMidpoint(vis);
                bool canSampleMouse = !st.CursorLocked
                    && !PhotoStudioInputGuard.PointerOnPanel()
                    && !PhotoStudioInputGuard.UiDrag
                    && !PhotoStudioInputGuard.GizmoDrag
                    && !PhotoStudioPlugin.IsCaptureShieldActive;
                if (canSampleMouse)
                {
                    Vector3 m = Input.mousePosition;
                    if (m.x >= 0f && m.x <= Screen.width && m.y >= 0f && m.y <= Screen.height)
                    {
                        Vector3 camFwd = cam.transform.forward;
                        float eyeDepth = Vector3.Dot(eyeMid - camPos, camFwd);
                        if (eyeDepth > 0.12f)
                        {
                            // 在镜头与人脸之间构建平行于屏幕的虚拟注视平面（距离随焦距自适应，各景别眼球摆幅均匀自然）
                            float planeDepth = Mathf.Max(0.16f, eyeDepth * 0.50f);
                            Vector3 planePt = camPos + camFwd * planeDepth;
                            Plane gazePlane = new Plane(-camFwd, planePt);
                            Ray ray = cam.ScreenPointToRay(m);
                            float enter;
                            if (gazePlane.Raycast(ray, out enter) && enter > 0.02f && enter < 30f)
                            {
                                Vector3 hitPt = ray.GetPoint(enter);
                                if (!st.HasCursorPoint)
                                {
                                    st.CursorWorldPoint = hitPt;
                                    st.HasCursorPoint = true;
                                }
                                else
                                {
                                    float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.001f, 0.08f);
                                    float k = 1f - Mathf.Exp(-18f * dt);
                                    st.CursorWorldPoint = Vector3.Lerp(st.CursorWorldPoint, hitPt, k);
                                }
                            }
                        }
                    }
                }
                return st.HasCursorPoint ? st.CursorWorldPoint : camPos;
            }

            return camPos;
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
            RestorePostRotsOnly();
            RestoreAllPreLidBackups();
        }

        public static void RestorePostRotsOnly()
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

        private static void RestorePreLidBackupsFor(int visId)
        {
            List<LidBackup> list;
            if (!PreLidBackups.TryGetValue(visId, out list) || list == null) return;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                LidBackup b = list[i];
                if (b != null && b.Tr != null)
                {
                    b.Tr.localPosition = b.Pos;
                    b.Tr.localRotation = b.Rot;
                }
            }
            list.Clear();
            PreLidBackups.Remove(visId);
        }

        private static void RestoreAllPreLidBackups()
        {
            if (PreLidBackups.Count == 0) return;
            foreach (var kv in PreLidBackups)
            {
                List<LidBackup> list = kv.Value;
                if (list == null) continue;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    LidBackup b = list[i];
                    if (b != null && b.Tr != null)
                    {
                        b.Tr.localPosition = b.Pos;
                        b.Tr.localRotation = b.Rot;
                    }
                }
                list.Clear();
            }
            PreLidBackups.Clear();
        }

        // 在 UpdateCharacterBoneDeformations.LateUpdate Prefix 运行（晚于 FaceRig 清零、早于官方捏脸与 ParaFaceLab）：
        // 仅复位 4 根眼睑骨骼，让躺椅/小憩/眨眼闭目的角色在「注视镜头」时自然睁眼，完整保留捏脸眼型与其他微表情！
        internal static void OpenEyelidsBeforeDeformation()
        {
            if (!PhotoStudioPlugin.InPhotoMode || StatesByChar.Count == 0) return;
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;

            foreach (var kv in StatesByChar)
            {
                CharLookAtState st = kv.Value;
                if (st == null || !st.Enabled || !st.AutoOpenEyes) continue;

                // 若 FaceRig 已为该角色执行全脸复位，或用户手动拉了闭眼/慵懒垂眸滑块，尊重 FaceRig
                if (PhotoStudioFaceRig.Enabled)
                {
                    CharFaceExprState fst = PhotoStudioFaceRig.TryGetState(kv.Key);
                    if (fst != null && (fst.UseNeutralBase || fst.BlinkL > 0.05f || fst.BlinkR > 0.05f || fst.RelaxUpperLid > 0.25f))
                        continue;
                }

                CharacterVisual vis;
                if (!cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(kv.Key, out vis) || vis == null) continue;
                if (!vis.gameObject.activeInHierarchy || vis.BoneTransformByName == null) continue;

                try
                {
                    int visId = vis.GetInstanceID();
                    List<LidBackup> list;
                    if (!PreLidBackups.TryGetValue(visId, out list) || list == null)
                    {
                        list = new List<LidBackup>(EyelidBoneNames.Length);
                        PreLidBackups[visId] = list;
                    }
                    list.Clear();

                    Dictionary<string, BoneTransform> map = vis.BoneTransformByName;
                    for (int i = 0; i < EyelidBoneNames.Length; i++)
                    {
                        BoneTransform bt;
                        if (!map.TryGetValue(EyelidBoneNames[i], out bt) || bt == null || bt.Transform == null) continue;
                        Transform tr = bt.Transform;
                        list.Add(new LidBackup
                        {
                            Tr = tr,
                            Pos = tr.localPosition,
                            Rot = tr.localRotation
                        });
                        tr.localPosition = bt.DefaultLocalPosition;
                        tr.localRotation = Quaternion.Euler(bt.DefaultLocalEulerAngle);
                    }
                }
                catch { }
            }
        }

        public static void RestoreVisualImmediately(int visId)
        {
            Dictionary<string, RotRec> recs;
            if (SavedRots.TryGetValue(visId, out recs) && recs != null)
            {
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
            RestorePreLidBackupsFor(visId);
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
            RestoreAllPreLidBackups();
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

                // 预先快照所有可见角色的眼部中心坐标，确保「双人互看 (A↔B)」完全对称且零顺序抖动
                Dictionary<ulong, Vector3> preEyeMids = new Dictionary<ulong, Vector3>(visuals.Count);
                foreach (var vkv in visuals)
                {
                    if (vkv.Value != null && vkv.Value.gameObject.activeInHierarchy)
                        preEyeMids[vkv.Key] = GetVisualEyeMidpoint(vkv.Value);
                }

                foreach (var kv in StatesByChar)
                {
                    CharLookAtState st = kv.Value;
                    if (st == null || !st.Enabled) continue;

                    CharacterVisual vis;
                    if (!visuals.TryGetValue(kv.Key, out vis) || vis == null || !vis.gameObject.activeInHierarchy || vis.BoneTransformByName == null)
                        continue;

                    if ((vis.transform.position - camPos).sqrMagnitude > 18f * 18f) continue;

                    Vector3 targetPos = ResolveTargetWorldPos(kv.Key, vis, st, cam, visuals, preEyeMids);
                    bool logThis = !_loggedOnce && (kv.Key == PhotoStudioPlugin.CurrentFocusGuid);
                    ApplyToVisual(kv.Key, vis, st, targetPos, logThis);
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

        private static void ApplyToVisual(ulong charGuid, CharacterVisual vis, CharLookAtState st, Vector3 camPos, bool logDetail)
        {
            Dictionary<string, BoneTransform> map = vis.BoneTransformByName;
            if (map == null) return;

            Transform spine = GetBone(map, "Spine");
            Transform chest = GetBone(map, "Chest");
            Transform neck = GetBone(map, "Neck");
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

            // 基于实际骨骼构建当前躯干参考系（彻底修复躺椅/床榻/侧坐/3D摆姿下 vis.transform.forward 偏90°导致扭头看别处与仰卧万向锁！）
            Vector3 bodyUp = worldUp;
            Vector3 bodyFwd = visFwd;
            if (spine != null)
            {
                bodyUp = spine.TransformDirection(axes.SpineLocalUp).normalized;
                bodyFwd = spine.TransformDirection(axes.SpineLocalFwd).normalized;
            }
            else if (chest != null)
            {
                bodyUp = chest.TransformDirection(axes.ChestLocalUp).normalized;
                bodyFwd = chest.TransformDirection(axes.ChestLocalFwd).normalized;
            }
            bodyFwd = bodyFwd - bodyUp * Vector3.Dot(bodyFwd, bodyUp);
            if (bodyFwd.sqrMagnitude < 0.001f) bodyFwd = visFwd;
            else bodyFwd.Normalize();

            Vector3 beforeHeadFwd = head != null ? head.TransformDirection(axes.HeadLocalFwd).normalized : bodyFwd;
            Vector3 beforeEyeIris = eyeL != null ? eyeL.TransformDirection(axes.EyeLLocalIris).normalized
                : (eyeR != null ? eyeR.TransformDirection(axes.EyeRLocalIris).normalized : beforeHeadFwd);

            // 1) 模式 2（身体 + 头 + 眼）：沿角色真实脊柱竖轴 (bodyUp) 柔和转腰胸，坐躺均自然
            if (st.LookMode == 2 && st.BodyWeight > 0.001f && (spine != null || chest != null))
            {
                Transform bodyRef = chest ?? spine;
                Vector3 toCam = camPos - bodyRef.position;
                Vector3 flatToCam = toCam - bodyUp * Vector3.Dot(toCam, bodyUp);
                if (flatToCam.sqrMagnitude > 0.0004f)
                {
                    flatToCam.Normalize();
                    Vector3 bRight = Vector3.Cross(bodyUp, bodyFwd).normalized;
                    float yaw = Mathf.Atan2(Vector3.Dot(flatToCam, bRight), Vector3.Dot(flatToCam, bodyFwd)) * Mathf.Rad2Deg + st.YawBiasDeg;
                    float totalYaw = Mathf.Clamp(yaw, -36f, 36f) * Mathf.Clamp01(st.BodyWeight);
                    if (Mathf.Abs(totalYaw) > 0.05f)
                    {
                        if (spine != null) ApplyQuatDelta(visId, "Spine", spine, Quaternion.AngleAxis(totalYaw * 0.42f, bodyUp));
                        if (chest != null) ApplyQuatDelta(visId, "Chest", chest, Quaternion.AngleAxis(totalYaw * 0.58f, bodyUp));
                    }
                }
            }

            // 2) 模式 1/2（头部转向）：以实际颈部/胸腔骨骼 (Neck / Chest) 为解剖基准系，躺卧/侧坐也能精准直视镜头
            Vector3 neckRefUp = bodyUp;
            Vector3 neckRefFwd = bodyFwd;
            if (neck != null)
            {
                neckRefUp = neck.TransformDirection(axes.NeckLocalUp).normalized;
                neckRefFwd = neck.TransformDirection(axes.NeckLocalFwd).normalized;
            }
            else if (chest != null)
            {
                neckRefUp = chest.TransformDirection(axes.ChestLocalUp).normalized;
                neckRefFwd = chest.TransformDirection(axes.ChestLocalFwd).normalized;
            }
            neckRefFwd = neckRefFwd - neckRefUp * Vector3.Dot(neckRefFwd, neckRefUp);
            if (neckRefFwd.sqrMagnitude < 0.001f) neckRefFwd = beforeHeadFwd;
            else neckRefFwd.Normalize();

            float effHeadW = (st.LookMode == 0) ? 0f : Mathf.Clamp01(st.HeadWeight);
            if (effHeadW > 0.001f && head != null)
            {
                Vector3 pivotPos = faceRef != null ? faceRef.position : head.position;
                Vector3 toCam = camPos - pivotPos;
                if (toCam.sqrMagnitude > 0.0004f)
                {
                    Vector3 curFwd = head.TransformDirection(axes.HeadLocalFwd).normalized;
                    if (Vector3.Dot(curFwd, neckRefFwd) < -0.5f) curFwd = neckRefFwd;

                    Vector3 targetDir = BuildClampedDir(toCam.normalized, neckRefFwd, neckRefUp,
                        -68f, 68f, -32f, 34f, st.YawBiasDeg, st.PitchBiasDeg);

                    Quaternion fullDelta = Quaternion.FromToRotation(curFwd, targetDir);
                    Quaternion smoothDelta = Quaternion.Slerp(Quaternion.identity, fullDelta, effHeadW);
                    if (Quaternion.Angle(Quaternion.identity, smoothDelta) > 0.05f)
                        ApplyQuatDelta(visId, "Head", head, smoothDelta);
                }
            }

            // 3) 眼球追焦：真实虹膜轴 + 头部局部上轴 (refHeadUp，彻底免疫平躺仰视万向锁)
            if (st.EyeWeight > 0.001f && (eyeL != null || eyeR != null))
            {
                Vector3 eyeMid = (eyeL != null && eyeR != null)
                    ? ((eyeL.position + eyeR.position) * 0.5f)
                    : (eyeL != null ? eyeL.position : eyeR.position);

                Vector3 toCam = camPos - eyeMid;
                if (toCam.sqrMagnitude > 0.0004f)
                {
                    Vector3 refHeadFwd = head != null ? head.TransformDirection(axes.HeadLocalFwd).normalized : neckRefFwd;
                    if (refHeadFwd.sqrMagnitude < 0.001f) refHeadFwd = neckRefFwd;
                    Vector3 refHeadUp = head != null ? head.TransformDirection(axes.HeadLocalUp).normalized : neckRefUp;
                    if (refHeadUp.sqrMagnitude < 0.001f) refHeadUp = neckRefUp;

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
                    float faceEyeYawL = 0f;
                    float faceEyeYawR = 0f;
                    float faceEyePitch = 0f;
                    if (PhotoStudioFaceRig.Enabled)
                    {
                        CharFaceExprState fst = PhotoStudioFaceRig.TryGetState(charGuid);
                        if (fst != null && (Mathf.Abs(fst.EyeXL) > 0.008f || Mathf.Abs(fst.EyeXR) > 0.008f || Mathf.Abs(fst.EyeY) > 0.008f))
                        {
                            float eg = Mathf.Clamp(PhotoStudioFaceRig.Strength, 0.5f, 1.35f);
                            faceEyeYawL = Mathf.Clamp(fst.EyeXL, -1f, 1f) * 20.0f * eg;
                            faceEyeYawR = Mathf.Clamp(fst.EyeXR, -1f, 1f) * 20.0f * eg;
                            faceEyePitch = Mathf.Clamp(fst.EyeY, -1f, 1f) * 14.5f * eg;
                        }
                    }
                    bool hasFaceEyeL = (Mathf.Abs(faceEyeYawL) > 0.1f || Mathf.Abs(faceEyePitch) > 0.1f);
                    bool hasFaceEyeR = (Mathf.Abs(faceEyeYawR) > 0.1f || Mathf.Abs(faceEyePitch) > 0.1f);
                    bool wideTarget = (st.TargetMode != 0);
                    float eyeW = Mathf.Clamp01(st.EyeWeight);
                    if (eyeL != null)
                    {
                        Vector3 curL = eyeL.TransformDirection(axes.EyeLLocalIris).normalized;
                        if (Vector3.Dot(curL, refHeadFwd) < 0.25f) curL = curEyesAvg;
                        float yawLimL = hasFaceEyeL ? 26f : (wideTarget ? 24f : 16f);
                        float pMinL = hasFaceEyeL ? -18f : (wideTarget ? -16f : -10f);
                        float pMaxL = hasFaceEyeL ? 18f : (wideTarget ? 15f : 8f);
                        Vector3 targetDirL = BuildClampedDir(toCam.normalized, refHeadFwd, refHeadUp,
                            -yawLimL, yawLimL, pMinL, pMaxL,
                            st.YawBiasDeg * biasScale + faceEyeYawL,
                            st.PitchBiasDeg * biasScale - EyeOpticalPitchCalibDeg + faceEyePitch);
                        Quaternion smoothL = Quaternion.Slerp(Quaternion.identity, Quaternion.FromToRotation(curL, targetDirL), eyeW);
                        if (Quaternion.Angle(Quaternion.identity, smoothL) > 0.05f)
                            ApplyQuatDelta(visId, "Eye.L", eyeL, smoothL);
                    }
                    if (eyeR != null)
                    {
                        Vector3 curR = eyeR.TransformDirection(axes.EyeRLocalIris).normalized;
                        if (Vector3.Dot(curR, refHeadFwd) < 0.25f) curR = curEyesAvg;
                        float yawLimR = hasFaceEyeR ? 26f : (wideTarget ? 24f : 16f);
                        float pMinR = hasFaceEyeR ? -18f : (wideTarget ? -16f : -10f);
                        float pMaxR = hasFaceEyeR ? 18f : (wideTarget ? 15f : 8f);
                        Vector3 targetDirR = BuildClampedDir(toCam.normalized, refHeadFwd, refHeadUp,
                            -yawLimR, yawLimR, pMinR, pMaxR,
                            st.YawBiasDeg * biasScale + faceEyeYawR,
                            st.PitchBiasDeg * biasScale - EyeOpticalPitchCalibDeg + faceEyePitch);
                        Quaternion smoothR = Quaternion.Slerp(Quaternion.identity, Quaternion.FromToRotation(curR, targetDirR), eyeW);
                        if (Quaternion.Angle(Quaternion.identity, smoothR) > 0.05f)
                            ApplyQuatDelta(visId, "Eye.R", eyeR, smoothR);
                    }
                }
            }

            if (logDetail)
            {
                _loggedOnce = true;
                Vector3 afterHeadFwd = head != null ? head.TransformDirection(axes.HeadLocalFwd).normalized : neckRefFwd;
                Vector3 afterEyeIris = eyeL != null ? eyeL.TransformDirection(axes.EyeLLocalIris).normalized
                    : (eyeR != null ? eyeR.TransformDirection(axes.EyeRLocalIris).normalized : afterHeadFwd);
                Vector3 ep = eyeL != null ? eyeL.position : (head != null ? head.position : vis.transform.position);
                PhotoStudioPlugin.LogBoth("[Diag] LookAt v1.2.1 cal=" + axes.Calibrated + " mode=" + st.LookMode + " openEyes=" + st.AutoOpenEyes
                    + " toCam=" + (camPos - ep).normalized + " neckRef=" + neckRefFwd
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
                    Transform rNeck = FindChildRecursive(rigTf, "Neck");
                    Transform rChest = FindChildRecursive(rigTf, "Chest");
                    Transform rSpine = FindChildRecursive(rigTf, "Spine");
                    Transform rEyeL = FindChildRecursive(rigTf, "Eye.L");
                    Transform rEyeR = FindChildRecursive(rigTf, "Eye.R");

                    if (rHead != null)
                    {
                        Vector3 rigUp = rigTf.up.sqrMagnitude > 0.001f ? rigTf.up.normalized : Vector3.up;
                        Vector3 restFaceHoriz = rHead.forward - rigUp * Vector3.Dot(rHead.forward, rigUp);
                        if (restFaceHoriz.sqrMagnitude < 0.001f) restFaceHoriz = rigTf.forward;
                        restFaceHoriz.Normalize();

                        axes.HeadLocalFwd = rHead.InverseTransformDirection(restFaceHoriz).normalized;
                        axes.HeadLocalUp = rHead.InverseTransformDirection(rigUp).normalized;
                        if (rNeck != null)
                        {
                            axes.NeckLocalFwd = rNeck.InverseTransformDirection(restFaceHoriz).normalized;
                            axes.NeckLocalUp = rNeck.InverseTransformDirection(rigUp).normalized;
                        }
                        if (rChest != null)
                        {
                            axes.ChestLocalFwd = rChest.InverseTransformDirection(restFaceHoriz).normalized;
                            axes.ChestLocalUp = rChest.InverseTransformDirection(rigUp).normalized;
                        }
                        if (rSpine != null)
                        {
                            axes.SpineLocalFwd = rSpine.InverseTransformDirection(restFaceHoriz).normalized;
                            axes.SpineLocalUp = rSpine.InverseTransformDirection(rigUp).normalized;
                        }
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
        // LIFO 逆序还原：LookAt (700) -> FaceRig (650) -> PoseRig (600)，严格反向对应 LateUpdate 顺序 (PoseRig 350 -> FaceRig 310 -> LookAt 200)
        [HarmonyPriority(700)]
        private static void Prefix()
        {
            try { PhotoStudioLookAt.BeginFrameRestore(); }
            catch (Exception ex) { PhotoStudioLookAt.LastError = "PreUpd:" + ex.Message; }
        }
    }

    [HarmonyPatch(typeof(UpdateCharacterBoneDeformations), "LateUpdate")]
    internal static class PhotoStudioLookAtPreDeformPatch
    {
        // 运行在 FaceRig PreDeform (600) 之后、官方捏脸与 ParaFaceLab 之前：注视开启时自动睁开躺卧/小憩闭合的眼睑
        [HarmonyPriority(550)]
        private static void Prefix()
        {
            try { PhotoStudioLookAt.OpenEyelidsBeforeDeformation(); }
            catch { }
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
                PhotoStudioLookAt.RestorePostRotsOnly();
                PhotoStudioLookAt.ApplyAllInPhotoMode();
            }
            catch (Exception ex) { PhotoStudioLookAt.LastError = "Post:" + ex.Message; }
        }
    }
}
