// PhotoStudioFaceRig.cs —— v1.2.0 拍照模式面部微表情精修台 + 面部动捕骨骼驱动引擎
// 核心机制：
// 1) 零累乘骨骼管线：在 UpdateCharacterBoneDeformations.Update Prefix (High) 还原上帧偏移，
//    在 LateUpdate Postfix (Priority=310，位于 ParaFaceLab 捏脸与 3D 骨架之后、LookAt 之前) 叠加微表情；
//    100% 兼容 ParaFaceLab 捏脸精修、官方 Layer 2 表情分离与注视镜头！
// 2) 自动由 Eye.L / Eye.R / Head / Neck / NoseTip 构建正交世界系 (charRight / charUp / charFwd) 并按眼距自适应缩放，
//    全部位移通过 parent.InverseTransformVector 转换，彻底免疫左右镜像负缩放与不同头型比例。
// 3) 支持 12 个精细微表情通道（单眼 Wink / 眯眼 / 单侧挑眉 / 皱眉与委屈八字眉 / 单侧嘴角微笑 / 张嘴 / 嘟嘴 / 抿嘴 / 鼓腮），
//    既可手动滑块精调，也可直连网页端 MediaPipe FaceLandmarker 进行照片与摄像头实时表情动捕，并随姿势库保存与分享！
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace ParaPhotoStudio
{
    public sealed class CharFaceExprState
    {
        public float BlinkL;     // 0 ~ 1（左眼闭合）
        public float BlinkR;     // 0 ~ 1（右眼闭合）
        public float Squint;     // -0.6 ~ 1.0（负=瞪大，正=笑眯眼）
        public float BrowL;      // -1 ~ 1（左眉压低 / 挑眉）
        public float BrowR;      // -1 ~ 1（右眉压低 / 挑眉）
        public float Furrow;     // -1 ~ 1（负=委屈八字眉，正=紧锁皱眉）
        public float SmileL;     // -1 ~ 1（左嘴角下撇 / 上扬）
        public float SmileR;     // -1 ~ 1（右嘴角下撇 / 上扬）
        public float JawOpen;    // -1 ~ 1（负=主动闭紧嘴唇防露齿，正=张嘴幅度）
        public float Pucker;     // 0 ~ 1（嘟嘴 / 亲亲）
        public float Purse;      // 0 ~ 1（抿嘴）
        public float CheekPuff;  // 0 ~ 1（鼓腮）
        // 扩展通道（照片/摄像头动捕自动驱动 + 支持左右眼独立微调，100% 向下兼容 12/20 通道预设）
        public float EyeXL;      // -1 ~ 1（左眼球左右转视）
        public float EyeXR;      // -1 ~ 1（右眼球左右转视）
        public float EyeY;       // -1 ~ 1（眼球上下转视）
        public float SneerL;     // 0 ~ 1（左皱鼻 / 掀上唇）
        public float SneerR;     // 0 ~ 1（右皱鼻 / 掀上唇）
        public float MouthX;     // -1 ~ 1（嘴部左右歪移）
        public float Funnel;     // 0 ~ 1（O型圆嘴）
        public float MouthWide;  // 0 ~ 1（咧嘴拉宽）
        public float LipRoll;    // 0 ~ 1（轻咬/内卷唇）
        // 氛围感眼睑与中庭精修通道（灵感源自 Humanoit Eye Pose，向下兼容旧 12/20/21 浮点存档）
        public float RelaxUpperLid; // 0 ~ 1（慵懒垂眸：仅自然下垂上眼皮，零挤眼）
        public float LowerLidLift;  // 0 ~ 1（独立卧蚕：单独托起下眼睑，实现眼底含笑/微委屈）
        public float CheekRaise;    // 0 ~ 1（独立苹果肌：不牵扯嘴角单独提亮苹果肌）
        // 进阶三段眉毛与下唇/颏肌微表情（实时面捕 28 通道直驱，向下兼容旧存档）
        public float BrowInnerUp;   // 0 ~ 1（独立挑眉头 Eyebrow1：与眉尾 BrowL/R 分段分离）
        public float ChinShrug;     // 0 ~ 1（下巴/颏肌上推下唇 AU17：微妙撇嘴/思考/委屈忍笑）
        public float LowerLipDepL;  // 0 ~ 1（左下唇独立下拉 AU16）
        public float LowerLipDepR;  // 0 ~ 1（右下唇独立下拉 AU16）
        // 仅在纯面部动捕（未开全身骨架）时使用的自然微转头/歪头（度）
        public float HeadPitch;
        public float HeadYaw;
        public float HeadRoll;
        public bool UseNeutralBase; // 表情动捕时自动清零原动画自带的皱眉/微笑等表情（保留官方捏脸滑块与 ParaFaceLab 捏脸！）

        internal bool LiveSmoothActive;
        internal readonly float[] Target28 = new float[28];
        internal float TargetHeadPitch;
        internal float TargetHeadYaw;
        internal float TargetHeadRoll;

        public bool IsZero()
        {
            if (UseNeutralBase || LiveSmoothActive) return false;
            const float eps = 0.004f;
            return Mathf.Abs(BlinkL) < eps && Mathf.Abs(BlinkR) < eps && Mathf.Abs(Squint) < eps
                && Mathf.Abs(BrowL) < eps && Mathf.Abs(BrowR) < eps && Mathf.Abs(Furrow) < eps
                && Mathf.Abs(SmileL) < eps && Mathf.Abs(SmileR) < eps && Mathf.Abs(JawOpen) < eps
                && Mathf.Abs(Pucker) < eps && Mathf.Abs(Purse) < eps && Mathf.Abs(CheekPuff) < eps
                && Mathf.Abs(EyeXL) < eps && Mathf.Abs(EyeXR) < eps && Mathf.Abs(EyeY) < eps
                && Mathf.Abs(SneerL) < eps && Mathf.Abs(SneerR) < eps
                && Mathf.Abs(MouthX) < eps && Mathf.Abs(Funnel) < eps
                && Mathf.Abs(MouthWide) < eps && Mathf.Abs(LipRoll) < eps
                && Mathf.Abs(RelaxUpperLid) < eps && Mathf.Abs(LowerLidLift) < eps && Mathf.Abs(CheekRaise) < eps
                && Mathf.Abs(BrowInnerUp) < eps && Mathf.Abs(ChinShrug) < eps
                && Mathf.Abs(LowerLipDepL) < eps && Mathf.Abs(LowerLipDepR) < eps
                && Mathf.Abs(HeadPitch) < 0.1f && Mathf.Abs(HeadYaw) < 0.1f && Mathf.Abs(HeadRoll) < 0.1f;
        }

        public void Reset()
        {
            BlinkL = BlinkR = Squint = 0f;
            BrowL = BrowR = Furrow = 0f;
            SmileL = SmileR = JawOpen = 0f;
            Pucker = Purse = CheekPuff = 0f;
            EyeXL = EyeXR = EyeY = SneerL = SneerR = 0f;
            MouthX = Funnel = MouthWide = LipRoll = 0f;
            RelaxUpperLid = LowerLidLift = CheekRaise = 0f;
            BrowInnerUp = ChinShrug = LowerLipDepL = LowerLipDepR = 0f;
            HeadPitch = HeadYaw = HeadRoll = 0f;
            TargetHeadPitch = TargetHeadYaw = TargetHeadRoll = 0f;
            for (int i = 0; i < Target28.Length; i++) Target28[i] = 0f;
            LiveSmoothActive = false;
            UseNeutralBase = false;
        }

        public void FromArray20Immediate(float[] arr, float[] headRot)
        {
            Reset();
            if (arr != null)
            {
                if (arr.Length > 0) BlinkL = Mathf.Clamp01(arr[0]);
                if (arr.Length > 1) BlinkR = Mathf.Clamp01(arr[1]);
                if (arr.Length > 2) Squint = Mathf.Clamp(arr[2], -0.6f, 1.0f);
                if (arr.Length > 3) BrowL = Mathf.Clamp(arr[3], -1f, 1f);
                if (arr.Length > 4) BrowR = Mathf.Clamp(arr[4], -1f, 1f);
                if (arr.Length > 5) Furrow = Mathf.Clamp(arr[5], -1f, 1f);
                if (arr.Length > 6) SmileL = Mathf.Clamp(arr[6], -1f, 1f);
                if (arr.Length > 7) SmileR = Mathf.Clamp(arr[7], -1f, 1f);
                if (arr.Length > 8) JawOpen = Mathf.Clamp(arr[8], -1f, 1f);
                if (arr.Length > 9) Pucker = Mathf.Clamp01(arr[9]);
                if (arr.Length > 10) Purse = Mathf.Clamp01(arr[10]);
                if (arr.Length > 11) CheekPuff = Mathf.Clamp01(arr[11]);
                if (arr.Length > 12)
                {
                    EyeXL = Mathf.Clamp(arr[12], -1f, 1f);
                    EyeXR = arr.Length > 20 ? Mathf.Clamp(arr[20], -1f, 1f) : EyeXL;
                }
                if (arr.Length > 13) EyeY = Mathf.Clamp(arr[13], -1f, 1f);
                if (arr.Length > 14) SneerL = Mathf.Clamp01(arr[14]);
                if (arr.Length > 15) SneerR = Mathf.Clamp01(arr[15]);
                if (arr.Length > 16) MouthX = Mathf.Clamp(arr[16], -1f, 1f);
                if (arr.Length > 17) Funnel = Mathf.Clamp01(arr[17]);
                if (arr.Length > 18) MouthWide = Mathf.Clamp01(arr[18]);
                if (arr.Length > 19) LipRoll = Mathf.Clamp01(arr[19]);
                if (arr.Length > 21) RelaxUpperLid = Mathf.Clamp01(arr[21]);
                if (arr.Length > 22) LowerLidLift = Mathf.Clamp01(arr[22]);
                if (arr.Length > 23) CheekRaise = Mathf.Clamp01(arr[23]);
                if (arr.Length > 24) BrowInnerUp = Mathf.Clamp01(arr[24]);
                if (arr.Length > 25) ChinShrug = Mathf.Clamp01(arr[25]);
                if (arr.Length > 26) LowerLipDepL = Mathf.Clamp01(arr[26]);
                if (arr.Length > 27) LowerLipDepR = Mathf.Clamp01(arr[27]);
            }
            if (headRot != null && headRot.Length >= 3)
            {
                HeadPitch = Mathf.Clamp(headRot[0], -30f, 30f);
                HeadYaw = Mathf.Clamp(headRot[1], -40f, 40f);
                HeadRoll = Mathf.Clamp(headRot[2], -28f, 28f);
            }
        }

        public void SetLiveTarget(float[] arr, float[] headRot)
        {
            for (int i = 0; i < Target28.Length; i++) Target28[i] = 0f;
            if (arr != null)
            {
                if (arr.Length > 0) Target28[0] = Mathf.Clamp01(arr[0]);
                if (arr.Length > 1) Target28[1] = Mathf.Clamp01(arr[1]);
                if (arr.Length > 2) Target28[2] = Mathf.Clamp(arr[2], -0.6f, 1.0f);
                if (arr.Length > 3) Target28[3] = Mathf.Clamp(arr[3], -1f, 1f);
                if (arr.Length > 4) Target28[4] = Mathf.Clamp(arr[4], -1f, 1f);
                if (arr.Length > 5) Target28[5] = Mathf.Clamp(arr[5], -1f, 1f);
                if (arr.Length > 6) Target28[6] = Mathf.Clamp(arr[6], -1f, 1f);
                if (arr.Length > 7) Target28[7] = Mathf.Clamp(arr[7], -1f, 1f);
                if (arr.Length > 8) Target28[8] = Mathf.Clamp(arr[8], -1f, 1f);
                if (arr.Length > 9) Target28[9] = Mathf.Clamp01(arr[9]);
                if (arr.Length > 10) Target28[10] = Mathf.Clamp01(arr[10]);
                if (arr.Length > 11) Target28[11] = Mathf.Clamp01(arr[11]);
                if (arr.Length > 12)
                {
                    Target28[12] = Mathf.Clamp(arr[12], -1f, 1f);
                    Target28[20] = arr.Length > 20 ? Mathf.Clamp(arr[20], -1f, 1f) : Target28[12];
                }
                if (arr.Length > 13) Target28[13] = Mathf.Clamp(arr[13], -1f, 1f);
                if (arr.Length > 14) Target28[14] = Mathf.Clamp01(arr[14]);
                if (arr.Length > 15) Target28[15] = Mathf.Clamp01(arr[15]);
                if (arr.Length > 16) Target28[16] = Mathf.Clamp(arr[16], -1f, 1f);
                if (arr.Length > 17) Target28[17] = Mathf.Clamp01(arr[17]);
                if (arr.Length > 18) Target28[18] = Mathf.Clamp01(arr[18]);
                if (arr.Length > 19) Target28[19] = Mathf.Clamp01(arr[19]);
                if (arr.Length > 21) Target28[21] = Mathf.Clamp01(arr[21]);
                if (arr.Length > 22) Target28[22] = Mathf.Clamp01(arr[22]);
                if (arr.Length > 23) Target28[23] = Mathf.Clamp01(arr[23]);
                if (arr.Length > 24) Target28[24] = Mathf.Clamp01(arr[24]);
                if (arr.Length > 25) Target28[25] = Mathf.Clamp01(arr[25]);
                if (arr.Length > 26) Target28[26] = Mathf.Clamp01(arr[26]);
                if (arr.Length > 27) Target28[27] = Mathf.Clamp01(arr[27]);
            }
            if (headRot != null && headRot.Length >= 3)
            {
                TargetHeadPitch = Mathf.Clamp(headRot[0], -30f, 30f);
                TargetHeadYaw = Mathf.Clamp(headRot[1], -40f, 40f);
                TargetHeadRoll = Mathf.Clamp(headRot[2], -28f, 28f);
            }
            else
            {
                TargetHeadPitch = 0f;
                TargetHeadYaw = 0f;
                TargetHeadRoll = 0f;
            }
            LiveSmoothActive = true;
        }

        public void StepLiveSmoothing(float dt)
        {
            if (!LiveSmoothActive) return;
            float clampedDt = Mathf.Clamp(dt, 0.001f, 0.08f);
            float k = 1f - Mathf.Exp(-26f * clampedDt);
            float kFast = 1f - Mathf.Exp(-36f * clampedDt);
            float kHead = 1f - Mathf.Exp(-15f * clampedDt);

            BlinkL = Mathf.Lerp(BlinkL, Target28[0], kFast);
            BlinkR = Mathf.Lerp(BlinkR, Target28[1], kFast);
            Squint = Mathf.Lerp(Squint, Target28[2], k);
            BrowL = Mathf.Lerp(BrowL, Target28[3], k);
            BrowR = Mathf.Lerp(BrowR, Target28[4], k);
            Furrow = Mathf.Lerp(Furrow, Target28[5], k);
            SmileL = Mathf.Lerp(SmileL, Target28[6], k);
            SmileR = Mathf.Lerp(SmileR, Target28[7], k);
            JawOpen = Mathf.Lerp(JawOpen, Target28[8], kFast);
            Pucker = Mathf.Lerp(Pucker, Target28[9], k);
            Purse = Mathf.Lerp(Purse, Target28[10], k);
            CheekPuff = Mathf.Lerp(CheekPuff, Target28[11], k);
            EyeXL = Mathf.Lerp(EyeXL, Target28[12], kFast);
            EyeXR = Mathf.Lerp(EyeXR, Target28[20], kFast);
            EyeY = Mathf.Lerp(EyeY, Target28[13], kFast);
            SneerL = Mathf.Lerp(SneerL, Target28[14], k);
            SneerR = Mathf.Lerp(SneerR, Target28[15], k);
            MouthX = Mathf.Lerp(MouthX, Target28[16], k);
            Funnel = Mathf.Lerp(Funnel, Target28[17], k);
            MouthWide = Mathf.Lerp(MouthWide, Target28[18], k);
            LipRoll = Mathf.Lerp(LipRoll, Target28[19], k);
            RelaxUpperLid = Mathf.Lerp(RelaxUpperLid, Target28[21], k);
            LowerLidLift = Mathf.Lerp(LowerLidLift, Target28[22], k);
            CheekRaise = Mathf.Lerp(CheekRaise, Target28[23], k);
            BrowInnerUp = Mathf.Lerp(BrowInnerUp, Target28[24], k);
            ChinShrug = Mathf.Lerp(ChinShrug, Target28[25], k);
            LowerLipDepL = Mathf.Lerp(LowerLipDepL, Target28[26], k);
            LowerLipDepR = Mathf.Lerp(LowerLipDepR, Target28[27], k);

            HeadPitch = Mathf.Lerp(HeadPitch, TargetHeadPitch, kHead);
            HeadYaw = Mathf.Lerp(HeadYaw, TargetHeadYaw, kHead);
            HeadRoll = Mathf.Lerp(HeadRoll, TargetHeadRoll, kHead);
        }

        public float[] ToArray12()
        {
            return new float[]
            {
                BlinkL, BlinkR, Squint,
                BrowL, BrowR, Furrow,
                SmileL, SmileR, JawOpen,
                Pucker, Purse, CheekPuff
            };
        }

        public float[] ToArray20()
        {
            return new float[]
            {
                BlinkL, BlinkR, Squint,
                BrowL, BrowR, Furrow,
                SmileL, SmileR, JawOpen,
                Pucker, Purse, CheekPuff,
                EyeXL, EyeY, SneerL, SneerR,
                MouthX, Funnel, MouthWide, LipRoll,
                EyeXR,
                RelaxUpperLid, LowerLidLift, CheekRaise,
                BrowInnerUp, ChinShrug, LowerLipDepL, LowerLipDepR
            };
        }

        public void FromArray12(float[] arr)
        {
            Reset();
            if (arr == null) return;
            if (arr.Length > 0) BlinkL = Mathf.Clamp01(arr[0]);
            if (arr.Length > 1) BlinkR = Mathf.Clamp01(arr[1]);
            if (arr.Length > 2) Squint = Mathf.Clamp(arr[2], -0.6f, 1.0f);
            if (arr.Length > 3) BrowL = Mathf.Clamp(arr[3], -1f, 1f);
            if (arr.Length > 4) BrowR = Mathf.Clamp(arr[4], -1f, 1f);
            if (arr.Length > 5) Furrow = Mathf.Clamp(arr[5], -1f, 1f);
            if (arr.Length > 6) SmileL = Mathf.Clamp(arr[6], -1f, 1f);
            if (arr.Length > 7) SmileR = Mathf.Clamp(arr[7], -1f, 1f);
            if (arr.Length > 8) JawOpen = Mathf.Clamp(arr[8], -1f, 1f);
            if (arr.Length > 9) Pucker = Mathf.Clamp01(arr[9]);
            if (arr.Length > 10) Purse = Mathf.Clamp01(arr[10]);
            if (arr.Length > 11) CheekPuff = Mathf.Clamp01(arr[11]);
        }

        public CharFaceExprState Clone()
        {
            CharFaceExprState c = new CharFaceExprState();
            c.FromArray20Immediate(ToArray20(), null);
            c.UseNeutralBase = UseNeutralBase;
            return c;
        }
    }

    public static class PhotoStudioFaceRig
    {
        public static bool Enabled = true;
        public static bool IncludeHead = false; // 表情动捕是否联动旋转头部/脖子（默认关，保护已手摆好的头颈姿势！）
        public static float Strength = 1.0f; // 0 ~ 2.0 全局表情强度乘数

        private static readonly Dictionary<ulong, CharFaceExprState> StatesByChar = new Dictionary<ulong, CharFaceExprState>();

        private sealed class BoneBackup
        {
            public Transform Tr;
            public Vector3 Pos;
            public Quaternion Rot;
            public Vector3 Scale;
        }

        // 仅用于「清零原动画表情」的动态表情骨骼（含 Eye.L / Eye.R 清除原动画乱看/斗鸡眼，绝不触碰 Nose / Ear / EyeMaster / FaceMaster / Head / JawDeformation 等骨相骨骼！）
        private static readonly string[] NeutralExprBones = new string[]
        {
            "Eye.L", "Eye.R",
            "UpperLid.L", "UpperLid.R", "LowerLid.L", "LowerLid.R",
            "EyebrowMaster.L", "EyebrowMaster.R",
            "Eyebrow1.L", "Eyebrow1.R", "Eyebrow2.L", "Eyebrow2.R", "Eyebrow3.L", "Eyebrow3.R",
            "LipsMasterTop", "LipsMasterBottom", "LipsTop", "LipsBottom",
            "LipsTopMiddle.L", "LipsTopMiddle.R", "LipsBottomMiddle.L", "LipsBottomMiddle.R",
            "LipsSmile.L", "LipsSmile.R",
            "CheekSmile.L", "CheekSmile.R", "CheekInflate.L", "CheekInflate.R",
            "Jaw"
        };

        // 每帧恢复缓冲（key = vis.GetInstanceID()）：先清零原动画表情(PreDeform)，再叠微表情(PostDeform)
        private static readonly Dictionary<int, List<BoneBackup>> PreDeformBackups = new Dictionary<int, List<BoneBackup>>();
        private static readonly Dictionary<int, List<BoneBackup>> FrameBackups = new Dictionary<int, List<BoneBackup>>();

        public static CharFaceExprState GetOrCreateState(ulong charGuid)
        {
            if (charGuid == 0UL) return null;
            CharFaceExprState st;
            if (!StatesByChar.TryGetValue(charGuid, out st) || st == null)
            {
                st = new CharFaceExprState();
                StatesByChar[charGuid] = st;
            }
            return st;
        }

        public static CharFaceExprState TryGetState(ulong charGuid)
        {
            if (charGuid == 0UL) return null;
            CharFaceExprState st;
            return StatesByChar.TryGetValue(charGuid, out st) ? st : null;
        }

        public static bool HasEdits(ulong charGuid)
        {
            CharFaceExprState st = TryGetState(charGuid);
            return st != null && !st.IsZero();
        }

        public static float[] ExportArrayOrNull(ulong charGuid)
        {
            CharFaceExprState st = TryGetState(charGuid);
            if (st == null || st.IsZero()) return null;
            return st.ToArray20();
        }

        public static bool GetUseNeutralBase(ulong charGuid)
        {
            CharFaceExprState st = TryGetState(charGuid);
            return st != null && st.UseNeutralBase;
        }

        public static void ImportArray(ulong charGuid, float[] arr)
        {
            ImportArray(charGuid, arr, false);
        }

        public static void ImportArray(ulong charGuid, float[] arr, bool useNeutralBase)
        {
            ImportMocapFace(charGuid, arr, null, useNeutralBase, false);
        }

        public static void ImportMocapFace(ulong charGuid, float[] arr, float[] headRot, bool useNeutralBase, bool smoothLive)
        {
            if (charGuid == 0UL) return;
            if ((arr == null || arr.Length == 0) && !useNeutralBase)
            {
                ResetCharacter(charGuid);
                return;
            }
            CharFaceExprState st = GetOrCreateState(charGuid);
            if (st != null)
            {
                if (smoothLive && arr != null && arr.Length > 0)
                {
                    st.SetLiveTarget(arr, headRot);
                }
                else
                {
                    if (arr != null && arr.Length > 0) st.FromArray20Immediate(arr, headRot);
                    else st.Reset();
                }
                st.UseNeutralBase = useNeutralBase;
            }
            Enabled = true;
        }

        public static void ResetCharacter(ulong charGuid)
        {
            if (charGuid == 0UL) return;
            CharFaceExprState st;
            if (StatesByChar.TryGetValue(charGuid, out st) && st != null)
                st.Reset();
        }

        public static void ClearAllCharacters()
        {
            RestoreBeforeFrame();
            StatesByChar.Clear();
            PreDeformBackups.Clear();
            FrameBackups.Clear();
            Strength = 1.0f;
            Enabled = true;
        }

        // 0=重置, 1=甜笑(AU6+12), 2=坏笑(单侧), 3=左Wink, 4=委屈(AU1+4+15+17), 5=哭泣(痛哭), 6=生气(AU4+7+24), 7=惊讶(AU1+2+5+26), 8=嘟嘴(AU17+18)
        public static void ApplyPreset(ulong charGuid, int presetIdx)
        {
            CharFaceExprState st = GetOrCreateState(charGuid);
            if (st == null) return;
            bool keepNeutral = st.UseNeutralBase;
            st.Reset();
            st.UseNeutralBase = keepNeutral;
            Enabled = true;

            if (presetIdx == 1) // 甜笑（杜氏真诚笑：嘴角+苹果肌+笑眼卧蚕）
            {
                st.SmileL = 0.72f; st.SmileR = 0.72f;
                st.Squint = 0.36f;
                st.BrowL = 0.16f; st.BrowR = 0.16f;
                st.MouthWide = 0.24f;
            }
            else if (presetIdx == 2) // 歪嘴坏笑
            {
                st.SmileR = 0.88f; st.SmileL = -0.10f;
                st.BrowL = 0.48f; st.BrowR = -0.22f;
                st.Squint = 0.28f;
                st.MouthX = 0.32f;
                st.SneerR = 0.22f;
            }
            else if (presetIdx == 3) // 左 Wink
            {
                st.BlinkL = 1.00f;
                st.SmileL = 0.74f; st.SmileR = 0.68f;
                st.BrowR = 0.38f; st.BrowL = -0.12f;
                st.Squint = 0.25f;
            }
            else if (presetIdx == 4) // 委屈（八字眉+下垂泪眼+倒U撇嘴+下唇微嘟）
            {
                st.Furrow = -0.92f;
                st.SmileL = -0.72f; st.SmileR = -0.72f;
                st.Pucker = 0.28f;
                st.BrowL = -0.12f; st.BrowR = -0.12f;
                st.Squint = 0.18f;
            }
            else if (presetIdx == 5) // 哭泣（紧挤泪眼+极度八字眉+颤抖哽咽嘴）
            {
                st.Furrow = -1.00f;
                st.Squint = 0.82f;
                st.BlinkL = 0.42f; st.BlinkR = 0.42f;
                st.SmileL = -0.88f; st.SmileR = -0.88f;
                st.JawOpen = 0.26f;
                st.MouthWide = 0.28f;
                st.SneerL = 0.35f; st.SneerR = 0.35f;
            }
            else if (presetIdx == 6) // 生气（压眉凶眼+紧抿唇，零穿齿）
            {
                st.Furrow = 0.95f;
                st.BrowL = -0.58f; st.BrowR = -0.58f;
                st.Squint = 0.38f;
                st.SmileL = -0.45f; st.SmileR = -0.45f;
                st.Purse = 0.72f;
                st.SneerL = 0.30f; st.SneerR = 0.30f;
            }
            else if (presetIdx == 7) // 惊讶（高挑眉+睁大亮眼+干净O型嘴，无兔牙）
            {
                st.BrowL = 0.92f; st.BrowR = 0.92f;
                st.Squint = -0.58f;
                st.JawOpen = 0.46f;
                st.Funnel = 0.65f;
            }
            else if (presetIdx == 8) // 嘟嘴（软萌前嘟+轻微鼓腮）
            {
                st.Pucker = 0.85f;
                st.CheekPuff = 0.35f;
                st.BrowL = 0.18f; st.BrowR = 0.18f;
                st.EyeY = 0.25f;
            }
        }

        internal static void RestoreBeforeFrame()
        {
            RestoreBackupDict(FrameBackups);
            RestoreBackupDict(PreDeformBackups);
        }

        private static void RestoreBackupDict(Dictionary<int, List<BoneBackup>> dict)
        {
            if (dict.Count == 0) return;
            foreach (var kv in dict)
            {
                List<BoneBackup> list = kv.Value;
                if (list == null) continue;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    BoneBackup b = list[i];
                    if (b != null && b.Tr != null)
                    {
                        b.Tr.localPosition = b.Pos;
                        b.Tr.localRotation = b.Rot;
                        b.Tr.localScale = b.Scale;
                    }
                }
                list.Clear();
            }
        }

        // 在 UpdateCharacterBoneDeformations.LateUpdate Prefix (Priority.High) 运行：
        // 此时 Animancer 刚写完原动作表情，而官方捏脸滑块与 ParaFaceLab 捏脸尚未叠加！
        // 把 27 根动态表情骨骼复位到 DefaultLocalPosition / DefaultLocalEulerAngle，即可 100% 抹平原动画表情同时完整保留全部捏脸！
        internal static void ZeroBaseFaceBeforeDeformation()
        {
            if (!PhotoStudioPlugin.InPhotoMode || !Enabled || StatesByChar.Count == 0) return;
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;

            foreach (var kv in StatesByChar)
            {
                CharFaceExprState st = kv.Value;
                if (st == null || !st.UseNeutralBase) continue;

                CharacterVisual vis;
                if (!cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(kv.Key, out vis) || vis == null) continue;
                if (!vis.gameObject.activeInHierarchy || vis.BoneTransformByName == null) continue;

                try
                {
                    int visId = vis.GetInstanceID();
                    List<BoneBackup> list;
                    if (!PreDeformBackups.TryGetValue(visId, out list) || list == null)
                    {
                        list = new List<BoneBackup>(NeutralExprBones.Length);
                        PreDeformBackups[visId] = list;
                    }
                    list.Clear();

                    Dictionary<string, BoneTransform> map = vis.BoneTransformByName;
                    for (int i = 0; i < NeutralExprBones.Length; i++)
                    {
                        BoneTransform bt;
                        if (!map.TryGetValue(NeutralExprBones[i], out bt) || bt == null || bt.Transform == null) continue;
                        Transform tr = bt.Transform;
                        list.Add(new BoneBackup
                        {
                            Tr = tr,
                            Pos = tr.localPosition,
                            Rot = tr.localRotation,
                            Scale = tr.localScale
                        });
                        tr.localPosition = bt.DefaultLocalPosition;
                        tr.localRotation = Quaternion.Euler(bt.DefaultLocalEulerAngle);
                    }
                }
                catch { }
            }
        }

        internal static void ApplyAllAfterDeformation()
        {
            if (!PhotoStudioPlugin.InPhotoMode || !Enabled || StatesByChar.Count == 0) return;
            float gStr = Mathf.Clamp(Strength, 0f, 2.0f);
            if (gStr <= 0.001f) return;

            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;

            foreach (var kv in StatesByChar)
            {
                CharFaceExprState st = kv.Value;
                if (st == null) continue;
                st.StepLiveSmoothing(Time.unscaledDeltaTime);
                if (st.IsZero()) continue;

                CharacterVisual vis;
                if (!cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(kv.Key, out vis) || vis == null) continue;
                if (!vis.gameObject.activeInHierarchy) continue;

                try { ApplyToVisual(vis, st, gStr); }
                catch { }
            }
        }

        private static Transform GetBone(Dictionary<string, BoneTransform> map, string name)
        {
            if (map == null || string.IsNullOrEmpty(name)) return null;
            BoneTransform bt;
            return (map.TryGetValue(name, out bt) && bt != null) ? bt.Transform : null;
        }

        private static bool BuildFaceFrame(Dictionary<string, BoneTransform> map,
            out Vector3 charRight, out Vector3 charUp, out Vector3 charFwd, out float headScale)
        {
            charRight = Vector3.right;
            charUp = Vector3.up;
            charFwd = Vector3.forward;
            headScale = 1f;

            Transform head = GetBone(map, "Head");
            Transform neck = GetBone(map, "Neck");
            Transform eyeL = GetBone(map, "Eye.L") ?? GetBone(map, "EyeMaster.L");
            Transform eyeR = GetBone(map, "Eye.R") ?? GetBone(map, "EyeMaster.R");
            Transform nose = GetBone(map, "NoseTip") ?? GetBone(map, "NoseMaster") ?? GetBone(map, "FaceMaster");

            if (head == null || eyeL == null || eyeR == null) return false;

            Vector3 rVec = eyeR.position - eyeL.position;
            float eyeDist = rVec.magnitude;
            if (eyeDist < 0.01f) return false;

            charRight = rVec / eyeDist;
            headScale = Mathf.Clamp(eyeDist / 0.062f, 0.65f, 1.45f);

            Vector3 rawUp = (neck != null && (head.position - neck.position).sqrMagnitude > 0.0001f)
                ? (head.position - neck.position).normalized
                : head.up;
            charUp = (rawUp - charRight * Vector3.Dot(rawUp, charRight));
            if (charUp.sqrMagnitude < 0.0001f) charUp = Vector3.up;
            else charUp.Normalize();

            charFwd = Vector3.Cross(charRight, charUp);
            if (charFwd.sqrMagnitude < 0.0001f) charFwd = head.forward;
            else charFwd.Normalize();

            // 通过鼻尖相对头骨中心的方向验证 charFwd，100% 免疫任何左手/右手坐标系或骨骼旋转偏差
            if (nose != null)
            {
                Vector3 toNose = nose.position - head.position;
                if (toNose.sqrMagnitude > 0.00001f && Vector3.Dot(charFwd, toNose) < 0f)
                    charFwd = -charFwd;
            }
            return true;
        }

        private static void RecordBackup(List<BoneBackup> list, HashSet<int> recorded, Transform tr)
        {
            if (tr == null) return;
            int id = tr.GetInstanceID();
            if (recorded.Contains(id)) return;
            recorded.Add(id);
            list.Add(new BoneBackup
            {
                Tr = tr,
                Pos = tr.localPosition,
                Rot = tr.localRotation,
                Scale = tr.localScale
            });
        }

        private static void MoveBoneWorld(List<BoneBackup> list, HashSet<int> recorded, Transform tr, Vector3 worldDelta)
        {
            if (tr == null || tr.parent == null || worldDelta.sqrMagnitude < 1e-12f) return;
            RecordBackup(list, recorded, tr);
            tr.localPosition += tr.parent.InverseTransformVector(worldDelta);
        }

        private static void RotateBoneWorld(List<BoneBackup> list, HashSet<int> recorded, Transform tr, Vector3 worldAxis, float deg)
        {
            if (tr == null || Mathf.Abs(deg) < 0.02f || worldAxis.sqrMagnitude < 1e-6f) return;
            RecordBackup(list, recorded, tr);
            Quaternion qWorld = Quaternion.AngleAxis(deg, worldAxis.normalized);
            // 使用预缩放空间旋转增量，安全兼容中心与左右镜像骨骼
            if (tr.parent != null)
            {
                Vector3 axisLocal = Vector3.Scale(tr.InverseTransformVector(worldAxis.normalized), tr.localScale);
                float det = tr.lossyScale.x * tr.lossyScale.y * tr.lossyScale.z;
                if (axisLocal.sqrMagnitude > 1e-8f)
                {
                    float signedDeg = (det < 0f) ? -deg : deg;
                    tr.localRotation = tr.localRotation * Quaternion.AngleAxis(signedDeg, axisLocal.normalized);
                    return;
                }
            }
            tr.rotation = qWorld * tr.rotation;
        }

        private static void ScaleBoneMult(List<BoneBackup> list, HashSet<int> recorded, Transform tr, float mult)
        {
            if (tr == null || Mathf.Abs(mult - 1f) < 0.002f) return;
            RecordBackup(list, recorded, tr);
            tr.localScale = tr.localScale * mult;
        }

        // 按人脸世界正交轴 (charRight/charUp/charFwd) 施加精确非均匀缩放，
        // 彻底免疫游戏原骨骼局部 XYZ 朝向与镜像缩放差异，实现“笑越大上唇越薄、委屈瘪嘴下唇微厚嘟起”的真实口轮匝肌体积守恒！
        private static void ScaleBoneWorldAxes(List<BoneBackup> list, HashSet<int> recorded, Transform tr,
            Vector3 charRight, Vector3 charUp, Vector3 charFwd, float sRight, float sUp, float sFwd)
        {
            if (tr == null) return;
            if (Mathf.Abs(sRight - 1f) < 0.002f && Mathf.Abs(sUp - 1f) < 0.002f && Mathf.Abs(sFwd - 1f) < 0.002f) return;
            RecordBackup(list, recorded, tr);
            Vector3 ux = tr.TransformDirection(Vector3.right);
            Vector3 uy = tr.TransformDirection(Vector3.up);
            Vector3 uz = tr.TransformDirection(Vector3.forward);
            if (ux.sqrMagnitude > 1e-6f) ux.Normalize();
            if (uy.sqrMagnitude > 1e-6f) uy.Normalize();
            if (uz.sqrMagnitude > 1e-6f) uz.Normalize();

            float xr = Vector3.Dot(ux, charRight); float xu = Vector3.Dot(ux, charUp); float xf = Vector3.Dot(ux, charFwd);
            float yr = Vector3.Dot(uy, charRight); float yu = Vector3.Dot(uy, charUp); float yf = Vector3.Dot(uy, charFwd);
            float zr = Vector3.Dot(uz, charRight); float zu = Vector3.Dot(uz, charUp); float zf = Vector3.Dot(uz, charFwd);

            float mx = xr * xr * sRight + xu * xu * sUp + xf * xf * sFwd;
            float my = yr * yr * sRight + yu * yu * sUp + yf * yf * sFwd;
            float mz = zr * zr * sRight + zu * zu * sUp + zf * zf * sFwd;

            Vector3 ls = tr.localScale;
            tr.localScale = new Vector3(ls.x * mx, ls.y * my, ls.z * mz);
        }

        private static bool IsDescendantOf(Transform child, Transform ancestor)
        {
            if (child == null || ancestor == null) return false;
            Transform cur = child.parent;
            while (cur != null)
            {
                if (cur == ancestor) return true;
                cur = cur.parent;
            }
            return false;
        }

        private static void ApplyToVisual(CharacterVisual vis, CharFaceExprState st, float gStr)
        {
            Dictionary<string, BoneTransform> map = vis.BoneTransformByName;
            if (map == null || map.Count == 0) return;

            Vector3 charRight, charUp, charFwd;
            float sc;
            if (!BuildFaceFrame(map, out charRight, out charUp, out charFwd, out sc)) return;
            Vector3 charLeft = -charRight;

            int visId = vis.GetInstanceID();
            List<BoneBackup> backups;
            if (!FrameBackups.TryGetValue(visId, out backups) || backups == null)
            {
                backups = new List<BoneBackup>(32);
                FrameBackups[visId] = backups;
            }
            backups.Clear();
            HashSet<int> recorded = new HashSet<int>();

            float mm = 0.001f * sc * gStr;

            // 1) 眼睑（FACS 联动：闭眼/Wink + 笑眼卧蚕 AU6 + 委屈下垂眼尾 / 生气凌厉内倾眼睑！）
            float bL = Mathf.Clamp01(Mathf.Pow(Mathf.Clamp01(st.BlinkL), 0.85f) * gStr);
            float bR = Mathf.Clamp01(Mathf.Pow(Mathf.Clamp01(st.BlinkR), 0.85f) * gStr);
            float sq = Mathf.Clamp(st.Squint, -0.6f, 1.0f);
            float smileWarmL = Mathf.Max(0f, st.SmileL);
            float smileWarmR = Mathf.Max(0f, st.SmileR);
            float sadMood = Mathf.Clamp01(-st.Furrow);
            float angryMood = Mathf.Clamp01(st.Furrow);

            Transform uLidL = GetBone(map, "UpperLid.L");
            Transform uLidR = GetBone(map, "UpperLid.R");
            Transform lLidL = GetBone(map, "LowerLid.L");
            Transform lLidR = GetBone(map, "LowerLid.R");

            // 上眼皮下合闭眼 + 慵懒垂眸（精确匹配真实眼眶开合高度 + 闭眼时自动收束叠加，100% 闭严绝不穿模下眼睑！）
            float relaxLid = Mathf.Clamp01(st.RelaxUpperLid) * gStr;
            float lowLidBoost = Mathf.Clamp01(st.LowerLidLift) * gStr;
            float cheekBoost = Mathf.Clamp01(st.CheekRaise);
            float effSqL = sq > 0f ? sq * (1f - bL * 0.78f) : sq * (1f - bL);
            float effSqR = sq > 0f ? sq * (1f - bR * 0.78f) : sq * (1f - bR);
            float closeL = Mathf.Clamp(bL * 7.4f + relaxLid * 4.0f * (1f - bL * 0.80f) + (effSqL > 0f ? effSqL * 2.6f : effSqL * 5.8f), -5.0f, 8.0f);
            float closeR = Mathf.Clamp(bR * 7.4f + relaxLid * 4.0f * (1f - bR * 0.80f) + (effSqR > 0f ? effSqR * 2.6f : effSqR * 5.8f), -5.0f, 8.0f);
            if (Mathf.Abs(closeL) > 0.04f)
            {
                MoveBoneWorld(backups, recorded, uLidL, (-closeL * 0.001f * sc) * charUp + (Mathf.Max(0f, closeL) * 0.00026f * sc) * charFwd);
                RotateBoneWorld(backups, recorded, uLidL, charRight, closeL * 1.38f);
            }
            if (Mathf.Abs(closeR) > 0.04f)
            {
                MoveBoneWorld(backups, recorded, uLidR, (-closeR * 0.001f * sc) * charUp + (Mathf.Max(0f, closeR) * 0.00026f * sc) * charFwd);
                RotateBoneWorld(backups, recorded, uLidR, charRight, closeR * 1.38f);
            }

            // FACS 情绪眼睑倾角：委屈/哭泣时外眼角温柔下垂，生气时内眼角锐利下压（闭眼态自动收敛防拉歪眼线）
            float lidMoodTilt = (angryMood * 8.5f - sadMood * 9.0f) * gStr * (1f - Mathf.Max(bL, bR) * 0.55f);
            if (Mathf.Abs(lidMoodTilt) > 0.2f)
            {
                RotateBoneWorld(backups, recorded, uLidL, charFwd, lidMoodTilt);
                RotateBoneWorld(backups, recorded, uLidR, charFwd, -lidMoodTilt);
            }

            // 下眼睑按眼球球面弧线贴合上提（自带前向贴球补偿 + 球面微仰角，彻底杜绝卧蚕/眯眼上提时切穿眼球！）
            float liftLowL = Mathf.Clamp(bL * 1.25f + sq * 2.35f * (1f - bL * 0.58f) + lowLidBoost * 2.30f * (1f - bL * 0.65f) + cheekBoost * 0.75f * gStr * (1f - bL * 0.60f) + smileWarmL * 1.75f * gStr * (1f - bL * 0.50f) + sadMood * 0.90f * gStr + angryMood * 1.20f * gStr, -2.5f, 2.65f);
            float liftLowR = Mathf.Clamp(bR * 1.25f + sq * 2.35f * (1f - bR * 0.58f) + lowLidBoost * 2.30f * (1f - bR * 0.65f) + cheekBoost * 0.75f * gStr * (1f - bR * 0.60f) + smileWarmR * 1.75f * gStr * (1f - bR * 0.50f) + sadMood * 0.90f * gStr + angryMood * 1.20f * gStr, -2.5f, 2.65f);
            if (Mathf.Abs(liftLowL) > 0.04f)
            {
                MoveBoneWorld(backups, recorded, lLidL, (liftLowL * 0.001f * sc) * charUp + (Mathf.Max(0f, liftLowL) * 0.00072f * sc) * charFwd);
                RotateBoneWorld(backups, recorded, lLidL, charRight, -liftLowL * 1.45f);
            }
            if (Mathf.Abs(liftLowR) > 0.04f)
            {
                MoveBoneWorld(backups, recorded, lLidR, (liftLowR * 0.001f * sc) * charUp + (Mathf.Max(0f, liftLowR) * 0.00072f * sc) * charFwd);
                RotateBoneWorld(backups, recorded, lLidR, charRight, -liftLowR * 1.45f);
            }

            // 2) 眉毛：左右独立挑眉/压眉（带真实眉峰拱起弧度） + 皱眉 AU4(正) / 委屈八字眉 AU1+AU4(负)
            Transform browML = GetBone(map, "EyebrowMaster.L");
            Transform browMR = GetBone(map, "EyebrowMaster.R");
            Transform brow1L = GetBone(map, "Eyebrow1.L");
            Transform brow1R = GetBone(map, "Eyebrow1.R");
            Transform brow2L = GetBone(map, "Eyebrow2.L");
            Transform brow2R = GetBone(map, "Eyebrow2.R");
            Transform brow3L = GetBone(map, "Eyebrow3.L");
            Transform brow3R = GetBone(map, "Eyebrow3.R");

            if (Mathf.Abs(st.BrowL) > 0.004f)
            {
                MoveBoneWorld(backups, recorded, browML, (st.BrowL * 8.6f * mm) * charUp);
                MoveBoneWorld(backups, recorded, brow2L, (st.BrowL * 4.6f * mm) * charUp);
                MoveBoneWorld(backups, recorded, brow3L, (st.BrowL * 3.5f * mm) * charUp);
                RotateBoneWorld(backups, recorded, brow3L, charFwd, st.BrowL * 8.0f * gStr);
            }
            if (Mathf.Abs(st.BrowR) > 0.004f)
            {
                MoveBoneWorld(backups, recorded, browMR, (st.BrowR * 8.6f * mm) * charUp);
                MoveBoneWorld(backups, recorded, brow2R, (st.BrowR * 4.6f * mm) * charUp);
                MoveBoneWorld(backups, recorded, brow3R, (st.BrowR * 3.5f * mm) * charUp);
                RotateBoneWorld(backups, recorded, brow3R, charFwd, -st.BrowR * 8.0f * gStr);
            }

            if (Mathf.Abs(st.Furrow) > 0.004f)
            {
                float f = st.Furrow;
                if (f > 0f)
                {
                    // AU4 紧锁皱眉：眉头内聚下压 + 锐利 V 形内倾
                    MoveBoneWorld(backups, recorded, brow1L, (-f * 8.2f * mm) * charUp + (f * 5.4f * mm) * charRight);
                    MoveBoneWorld(backups, recorded, brow1R, (-f * 8.2f * mm) * charUp + (f * 5.4f * mm) * charLeft);
                    MoveBoneWorld(backups, recorded, brow2L, (-f * 3.8f * mm) * charUp + (f * 2.2f * mm) * charRight);
                    MoveBoneWorld(backups, recorded, brow2R, (-f * 3.8f * mm) * charUp + (f * 2.2f * mm) * charLeft);
                    RotateBoneWorld(backups, recorded, brow1L, charFwd, f * 20f * gStr);
                    RotateBoneWorld(backups, recorded, brow1R, charFwd, -f * 20f * gStr);
                }
                else
                {
                    // AU1+AU4 委屈/哭泣八字眉：眉头内聚高挑，眉尾温柔垂落
                    float w = -f;
                    MoveBoneWorld(backups, recorded, brow1L, (w * 8.6f * mm) * charUp + (w * 4.0f * mm) * charRight);
                    MoveBoneWorld(backups, recorded, brow1R, (w * 8.6f * mm) * charUp + (w * 4.0f * mm) * charLeft);
                    MoveBoneWorld(backups, recorded, brow2L, (w * 2.4f * mm) * charUp + (w * 1.4f * mm) * charRight);
                    MoveBoneWorld(backups, recorded, brow2R, (w * 2.4f * mm) * charUp + (w * 1.4f * mm) * charLeft);
                    MoveBoneWorld(backups, recorded, brow3L, (-w * 4.2f * mm) * charUp);
                    MoveBoneWorld(backups, recorded, brow3R, (-w * 4.2f * mm) * charUp);
                    RotateBoneWorld(backups, recorded, brow1L, charFwd, -w * 22f * gStr);
                    RotateBoneWorld(backups, recorded, brow1R, charFwd, w * 22f * gStr);
                    RotateBoneWorld(backups, recorded, brow3L, charFwd, -w * 10f * gStr);
                    RotateBoneWorld(backups, recorded, brow3R, charFwd, w * 10f * gStr);
                }
            }

            // 独立挑眉头 (AU1 Frontalis medialis：将 Eyebrow1 眉头与 BrowL/R 眉峰/眉尾彻底分层，实现委屈/好奇/挑眉戏的细腻三段眉形！)
            float browIn = Mathf.Clamp01(st.BrowInnerUp) * (1f - sadMood * 0.65f);
            if (browIn > 0.004f)
            {
                MoveBoneWorld(backups, recorded, brow1L, (browIn * 7.8f * mm) * charUp + (browIn * 1.5f * mm) * charRight);
                MoveBoneWorld(backups, recorded, brow1R, (browIn * 7.8f * mm) * charUp + (browIn * 1.5f * mm) * charLeft);
                MoveBoneWorld(backups, recorded, brow2L, (browIn * 2.6f * mm) * charUp);
                MoveBoneWorld(backups, recorded, brow2R, (browIn * 2.6f * mm) * charUp);
                RotateBoneWorld(backups, recorded, brow1L, charFwd, -browIn * 11.5f * gStr);
                RotateBoneWorld(backups, recorded, brow1R, charFwd, browIn * 11.5f * gStr);
            }

            // 3) 嘴角微笑 (AU6+AU12 杜氏真笑) / 单侧歪嘴坏笑 / 委屈撇嘴 (AU15+AU17 倒U+微嘟下唇)
            Transform smileL = GetBone(map, "LipsSmile.L");
            Transform smileR = GetBone(map, "LipsSmile.R");
            Transform cheekSL = GetBone(map, "CheekSmile.L");
            Transform cheekSR = GetBone(map, "CheekSmile.R");
            Transform jaw = GetBone(map, "Jaw");
            Transform lipsTopM = GetBone(map, "LipsMasterTop");
            Transform lipsBotM = GetBone(map, "LipsMasterBottom");
            Transform lipsTop = GetBone(map, "LipsTop");
            Transform lipsBot = GetBone(map, "LipsBottom");
            Transform lipsTM_L = GetBone(map, "LipsTopMiddle.L");
            Transform lipsTM_R = GetBone(map, "LipsTopMiddle.R");
            Transform lipsBM_L = GetBone(map, "LipsBottomMiddle.L");
            Transform lipsBM_R = GetBone(map, "LipsBottomMiddle.R");
            Transform nosL = GetBone(map, "Nosetril.L");
            Transform nosR = GetBone(map, "Nosetril.R");

            // 统一解剖预算前置：支持双向「嘴部开合」(JawOpen < 0 主动闭紧嘴唇治薄唇捏脸露齿，JawOpen > 0 张嘴！)
            float j = Mathf.Clamp01(st.JawOpen);
            float lipSeal = Mathf.Clamp01(-st.JawOpen);
            float mw = Mathf.Clamp01(st.MouthWide) * (1f - lipSeal);
            float fn = Mathf.Clamp01(st.Funnel);
            float snL = Mathf.Clamp01(st.SneerL);
            float snR = Mathf.Clamp01(st.SneerR);
            float smPosL = Mathf.Max(0f, st.SmileL);
            float smPosR = Mathf.Max(0f, st.SmileR);
            float smPosAvg = (smPosL + smPosR) * 0.5f;
            float smNegL = Mathf.Max(0f, -st.SmileL);
            float smNegR = Mathf.Max(0f, -st.SmileR);
            float smNegAvg = (smNegL + smNegR) * 0.5f;
            float openMouthMix = Mathf.Clamp01(Mathf.Max(j * 2.2f, mw * 1.15f)) * (1f - lipSeal);
            float closedSmileMix = smPosAvg * (1f - openMouthMix);
            float openSmileMix = smPosAvg * openMouthMix;
            float scaleGain = Mathf.Clamp(gStr, 0f, 1.35f);
            float sadPout = smNegAvg * (1f - Mathf.Clamp01(st.Purse * 1.25f));

            if (smPosL > 0.004f)
            {
                float s = smPosL;
                // 真实颧大肌走向（顺牙弓往后上方弧形回拉，不再垂直猛挑 1cm 形成侧脸“鱼钩折角”！）：
                // 嘴角 (+5.6mm 上 / -4.8mm 后 / +5.6mm 外 / 仅 5° 柔倾) 与中段 (+2.6mm 上 / -1.6mm 后 / +2.8mm 外) 构成平滑二次曲线！
                MoveBoneWorld(backups, recorded, smileL, (s * 5.6f * mm) * charUp + (s * 5.6f * mm) * charLeft - (s * 4.8f * mm) * charFwd);
                RotateBoneWorld(backups, recorded, smileL, charFwd, -s * 5.0f * gStr);
                MoveBoneWorld(backups, recorded, cheekSL, (s * 5.4f * mm) * charUp + (s * 2.8f * mm) * charFwd + (s * 2.4f * mm) * charLeft);
                ScaleBoneMult(backups, recorded, cheekSL, 1f + s * 0.07f * scaleGain);
                MoveBoneWorld(backups, recorded, nosL, (s * 1.2f * mm) * charLeft + (s * 0.6f * mm) * charUp);

                // 上唇左侧：与嘴角平滑衔接（纵向 0 -> 46% -> 100%，后收 0 -> 33% -> 100%），侧脸绝无断层鱼钩！
                float tmUpL = s * (2.6f * (1f - openMouthMix) + 3.4f * openMouthMix);
                float tmFwdL = -s * (1.6f * (1f - openMouthMix) + 1.4f * openMouthMix);
                MoveBoneWorld(backups, recorded, lipsTM_L,
                    (tmUpL * mm) * charUp + (s * 2.8f * mm) * charLeft + (tmFwdL * mm) * charFwd);
                RotateBoneWorld(backups, recorded, lipsTM_L, charRight, s * 3.5f * gStr);
                ScaleBoneWorldAxes(backups, recorded, lipsTM_L, charRight, charUp, charFwd,
                    1f + s * 0.08f * scaleGain, 1f - s * (0.16f + 0.08f * openMouthMix) * scaleGain, 1f - s * 0.03f * scaleGain);

                // 下唇左侧：闭口笑顺着上唇柔和上兜后收形成连贯微笑线 ◡，开口大笑时顺着下排牙拉开 U 形微笑弧线！
                float bmUpL = s * (3.0f * (1f - openMouthMix) - 1.2f * openMouthMix);
                float bmFwdL = -s * (1.5f * (1f - openMouthMix) + 1.2f * openMouthMix);
                MoveBoneWorld(backups, recorded, lipsBM_L,
                    (bmUpL * mm) * charUp + (s * 2.6f * mm) * charLeft + (bmFwdL * mm) * charFwd);
                ScaleBoneWorldAxes(backups, recorded, lipsBM_L, charRight, charUp, charFwd,
                    1f + s * 0.07f * scaleGain, 1f - s * (0.09f + 0.05f * openMouthMix) * scaleGain, 1f - s * 0.03f * scaleGain);
            }
            else if (smNegL > 0.004f)
            {
                float d = smNegL;
                // FACS AU15+AU17 委屈/哭泣立体倒 U「︵」：嘴角下沉内收 + 上下唇中段同步向内前拱兜起
                MoveBoneWorld(backups, recorded, smileL, (-d * 12.8f * mm) * charUp + (d * 3.2f * mm) * charRight - (d * 1.4f * mm) * charFwd);
                RotateBoneWorld(backups, recorded, smileL, charFwd, d * 17f * gStr);
                MoveBoneWorld(backups, recorded, lipsTM_L, (-d * 3.6f * mm) * charUp + (d * 1.8f * mm) * charRight + (d * 1.5f * mm) * charFwd);
                RotateBoneWorld(backups, recorded, lipsTM_L, charFwd, d * 7f * gStr);
                MoveBoneWorld(backups, recorded, lipsBM_L, (-d * 3.4f * mm) * charUp + (d * 2.0f * mm) * charRight + (d * 2.6f * mm) * charFwd);
            }

            if (smPosR > 0.004f)
            {
                float s = smPosR;
                MoveBoneWorld(backups, recorded, smileR, (s * 5.6f * mm) * charUp + (s * 5.6f * mm) * charRight - (s * 4.8f * mm) * charFwd);
                RotateBoneWorld(backups, recorded, smileR, charFwd, s * 5.0f * gStr);
                MoveBoneWorld(backups, recorded, cheekSR, (s * 5.4f * mm) * charUp + (s * 2.8f * mm) * charFwd + (s * 2.4f * mm) * charRight);
                ScaleBoneMult(backups, recorded, cheekSR, 1f + s * 0.07f * scaleGain);
                MoveBoneWorld(backups, recorded, nosR, (s * 1.2f * mm) * charRight + (s * 0.6f * mm) * charUp);

                float tmUpR = s * (2.6f * (1f - openMouthMix) + 3.4f * openMouthMix);
                float tmFwdR = -s * (1.6f * (1f - openMouthMix) + 1.4f * openMouthMix);
                MoveBoneWorld(backups, recorded, lipsTM_R,
                    (tmUpR * mm) * charUp + (s * 2.8f * mm) * charRight + (tmFwdR * mm) * charFwd);
                RotateBoneWorld(backups, recorded, lipsTM_R, charRight, s * 3.5f * gStr);
                ScaleBoneWorldAxes(backups, recorded, lipsTM_R, charRight, charUp, charFwd,
                    1f + s * 0.08f * scaleGain, 1f - s * (0.16f + 0.08f * openMouthMix) * scaleGain, 1f - s * 0.03f * scaleGain);

                float bmUpR = s * (3.0f * (1f - openMouthMix) - 1.2f * openMouthMix);
                float bmFwdR = -s * (1.5f * (1f - openMouthMix) + 1.2f * openMouthMix);
                MoveBoneWorld(backups, recorded, lipsBM_R,
                    (bmUpR * mm) * charUp + (s * 2.6f * mm) * charRight + (bmFwdR * mm) * charFwd);
                ScaleBoneWorldAxes(backups, recorded, lipsBM_R, charRight, charUp, charFwd,
                    1f + s * 0.07f * scaleGain, 1f - s * (0.09f + 0.05f * openMouthMix) * scaleGain, 1f - s * 0.03f * scaleGain);
            }
            else if (smNegR > 0.004f)
            {
                float d = smNegR;
                MoveBoneWorld(backups, recorded, smileR, (-d * 12.8f * mm) * charUp + (d * 3.2f * mm) * charLeft - (d * 1.4f * mm) * charFwd);
                RotateBoneWorld(backups, recorded, smileR, charFwd, -d * 17f * gStr);
                MoveBoneWorld(backups, recorded, lipsTM_R, (-d * 3.6f * mm) * charUp + (d * 1.8f * mm) * charLeft + (d * 1.5f * mm) * charFwd);
                RotateBoneWorld(backups, recorded, lipsTM_R, charFwd, -d * 7f * gStr);
                MoveBoneWorld(backups, recorded, lipsBM_R, (-d * 3.4f * mm) * charUp + (d * 2.0f * mm) * charLeft + (d * 2.6f * mm) * charFwd);
            }

            // 上下唇中央动态形态：
            // (a) 微笑/大笑时口轮匝肌横向绷直 -> 上唇中央纵向变薄；闭口笑保留前向气垫绝不往后压穿牙齿，开口大笑呈 U 微笑弧线；
            // (b) 委屈瘪嘴时颏肌(AU17)向上顶推下唇 -> 下唇中央丰厚前嘟外翻、上唇中央柔和微拱！
            float upperStretch = Mathf.Clamp01(Mathf.Max(smPosAvg, mw * 0.85f));
            if (upperStretch > 0.004f)
            {
                float topThin = closedSmileMix > 0.004f ? 0.18f : 0.25f;
                ScaleBoneWorldAxes(backups, recorded, lipsTop, charRight, charUp, charFwd,
                    1f + upperStretch * 0.10f * scaleGain,
                    1f - upperStretch * topThin * scaleGain,
                    1f - upperStretch * (closedSmileMix > 0.004f ? 0.02f : 0.08f) * scaleGain);
                if (closedSmileMix > 0.004f)
                {
                    // 闭口笑时保持自然中心唇位 + 轻微前向防穿牙气垫，从侧脸看与中段/嘴角自然向后延伸！
                    MoveBoneWorld(backups, recorded, lipsTop, (closedSmileMix * 0.2f * mm) * charUp + (closedSmileMix * 0.15f * mm) * charFwd);
                    RotateBoneWorld(backups, recorded, lipsTop, charRight, closedSmileMix * 4.0f * gStr);
                }
                else if (openSmileMix > 0.004f)
                {
                    RotateBoneWorld(backups, recorded, lipsTop, charRight, openSmileMix * 4.5f * gStr);
                }
            }
            if (smPosAvg > 0.004f)
            {
                ScaleBoneWorldAxes(backups, recorded, lipsBot, charRight, charUp, charFwd,
                    1f + smPosAvg * 0.08f * scaleGain,
                    1f - smPosAvg * (closedSmileMix > 0.004f ? 0.09f : 0.14f) * scaleGain,
                    1f - smPosAvg * 0.02f * scaleGain);
                if (closedSmileMix > 0.004f)
                    MoveBoneWorld(backups, recorded, lipsBot, (closedSmileMix * 1.6f * mm) * charUp + (closedSmileMix * 0.20f * mm) * charFwd);
                if (openSmileMix > 0.004f)
                    RotateBoneWorld(backups, recorded, lipsBot, charRight, openSmileMix * 5.5f * gStr);
            }
            if (sadPout > 0.004f)
            {
                // 委屈瘪嘴/嘟下唇：上唇轻扣微拱，下唇中央被下巴颏肌明显顶高、前拱、外翻变厚！
                MoveBoneWorld(backups, recorded, lipsTop, (-sadPout * 0.9f * mm) * charUp + (sadPout * 2.2f * mm) * charFwd);
                RotateBoneWorld(backups, recorded, lipsTop, charRight, -sadPout * 5.0f * gStr);
                ScaleBoneWorldAxes(backups, recorded, lipsTop, charRight, charUp, charFwd,
                    1f - sadPout * 0.08f * scaleGain, 1f + sadPout * 0.08f * scaleGain, 1f + sadPout * 0.08f * scaleGain);

                float chinLift = sadPout * 3.4f * (1f - Mathf.Clamp01(j * 2.0f));
                MoveBoneWorld(backups, recorded, lipsBot, (chinLift * mm) * charUp + (sadPout * 4.2f * mm) * charFwd);
                RotateBoneWorld(backups, recorded, lipsBot, charRight, sadPout * 15.5f * gStr);
                ScaleBoneWorldAxes(backups, recorded, lipsBot, charRight, charUp, charFwd,
                    1f - sadPout * 0.12f * scaleGain, 1f + sadPout * 0.18f * scaleGain, 1f + sadPout * 0.16f * scaleGain);
            }

            // 4) 下颌开合 + 主动闭嘴密封（JawOpen < 0 时专门治各种薄唇/短人中捏脸自带微张露齿！）
            float clenchMix = Mathf.Clamp01(mw * 1.15f) * (1f - Mathf.Clamp01(j / 0.10f));
            float openDeg = Mathf.Clamp(j * 19.2f, 0f, 19.5f);
            float clenchDeg = -Mathf.Max(clenchMix * 2.2f, lipSeal * 2.0f);
            float totalJawDeg = Mathf.Clamp(openDeg + clenchDeg, -2.5f, 19.5f);
            float appliedJawDeg = 0f;
            if (Mathf.Abs(totalJawDeg) > 0.05f)
            {
                appliedJawDeg = totalJawDeg < 0f
                    ? Mathf.Max(totalJawDeg * Mathf.Clamp(gStr, 0.5f, 1.15f), -2.6f)
                    : totalJawDeg * gStr;
                RotateBoneWorld(backups, recorded, jaw, charRight, appliedJawDeg);
            }

            // 主动闭紧嘴唇 (JawOpen < 0)：双唇在牙弓前方温柔并拢包严门牙，任何捏脸都能 100% 闭严！
            if (lipSeal > 0.004f)
            {
                MoveBoneWorld(backups, recorded, lipsTop, (-lipSeal * 3.2f * mm) * charUp + (lipSeal * 1.1f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsTM_L, (-lipSeal * 2.4f * mm) * charUp + (lipSeal * 0.9f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsTM_R, (-lipSeal * 2.4f * mm) * charUp + (lipSeal * 0.9f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsBot, (lipSeal * 3.6f * mm) * charUp + (lipSeal * 1.2f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsBM_L, (lipSeal * 2.6f * mm) * charUp + (lipSeal * 0.9f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsBM_R, (lipSeal * 2.6f * mm) * charUp + (lipSeal * 0.9f * mm) * charFwd);
            }

            // 张嘴口角自然半程随动（真实解剖中嘴角位于上下颌之间；若张嘴时嘴角纹丝不动，O型嘴与开口笑都会变成尖锐倒三角 ▽！）
            if (j > 0.01f || fn > 0.01f)
            {
                float dropL = j * (5.6f - smPosL * 2.8f) + fn * 2.0f;
                float dropR = j * (5.6f - smPosR * 2.8f) + fn * 2.0f;
                float inL = j * 2.4f * (1f - Mathf.Clamp01(Mathf.Max(smPosL, mw)));
                float inR = j * 2.4f * (1f - Mathf.Clamp01(Mathf.Max(smPosR, mw)));
                MoveBoneWorld(backups, recorded, smileL, (-dropL * mm) * charUp + (inL * mm) * charRight);
                MoveBoneWorld(backups, recorded, smileR, (-dropR * mm) * charUp + (inR * mm) * charLeft);
            }

            // 上唇/下唇纵向开合总预算（注意仅露齿咬合 clenchMix 才补偿下唇下移，主动闭紧 lipSeal 绝不反向撑开下唇！）
            float clenchLipComp = (clenchMix > 0.01f && appliedJawDeg < 0f) ? (-appliedJawDeg * 1.75f * clenchMix) : 0f;
            float upperLift = Mathf.Clamp(mw * 3.5f + openSmileMix * 1.6f + (snL + snR) * 0.85f * (1f - lipSeal), 0f, 4.1f) - fn * 0.45f;
            float lowerDrop = Mathf.Clamp(mw * 3.3f + openSmileMix * 2.2f + j * 0.8f, 0f, 4.4f) + clenchLipComp;
            if (Mathf.Abs(upperLift) > 0.04f)
                MoveBoneWorld(backups, recorded, lipsTop, (upperLift * mm) * charUp + (Mathf.Max(0f, upperLift) * 0.25f * mm) * charFwd);
            if (lowerDrop > 0.04f)
                MoveBoneWorld(backups, recorded, lipsBot, (-lowerDrop * mm) * charUp + (lowerDrop * 0.35f * mm) * charFwd);

            // 5) 嘟嘴 / 亲亲（双唇前撮 + 立体聚拢微丰厚 + 柔和外翻，更有肉感！）
            if (st.Pucker > 0.004f)
            {
                float p = Mathf.Clamp01(st.Pucker);
                MoveBoneWorld(backups, recorded, lipsTop, (p * 6.8f * mm) * charFwd - (p * 0.4f * mm) * charUp);
                MoveBoneWorld(backups, recorded, lipsBot, (p * 7.0f * mm) * charFwd + (p * 0.4f * mm) * charUp);
                RotateBoneWorld(backups, recorded, lipsTop, charRight, -p * 10f * gStr);
                RotateBoneWorld(backups, recorded, lipsBot, charRight, p * 11f * gStr);
                ScaleBoneWorldAxes(backups, recorded, lipsTop, charRight, charUp, charFwd,
                    1f - p * 0.14f * scaleGain, 1f + p * 0.12f * scaleGain, 1f + p * 0.14f * scaleGain);
                ScaleBoneWorldAxes(backups, recorded, lipsBot, charRight, charUp, charFwd,
                    1f - p * 0.14f * scaleGain, 1f + p * 0.13f * scaleGain, 1f + p * 0.14f * scaleGain);
                MoveBoneWorld(backups, recorded, lipsTM_L, (p * 4.2f * mm) * charFwd + (p * 3.2f * mm) * charRight);
                MoveBoneWorld(backups, recorded, lipsTM_R, (p * 4.2f * mm) * charFwd + (p * 3.2f * mm) * charLeft);
                MoveBoneWorld(backups, recorded, lipsBM_L, (p * 4.2f * mm) * charFwd + (p * 3.2f * mm) * charRight);
                MoveBoneWorld(backups, recorded, lipsBM_R, (p * 4.2f * mm) * charFwd + (p * 3.2f * mm) * charLeft);
                MoveBoneWorld(backups, recorded, smileL, (p * 8.0f * mm) * charRight + (p * 3.6f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, smileR, (p * 8.0f * mm) * charLeft + (p * 3.6f * mm) * charFwd);
            }

            // 6) 抿嘴 / 内卷唇 (FACS AU23+AU24)：严禁往 -charFwd 硬推穿进牙齿！改用「上下合拢 + 前向防穿模气垫 + 内卷旋转 + 微微收薄」彻底杜绝抿嘴露齿！
            float pressTotal = Mathf.Clamp01(Mathf.Max(st.Purse, st.LipRoll * 0.92f));
            if (pressTotal > 0.004f)
            {
                // 保持 +0.8mm 轻微前向护盾，确保嘴唇绝对浮在牙弓前方绝不穿模！
                MoveBoneWorld(backups, recorded, lipsTop, (-pressTotal * 1.2f * mm) * charUp + (pressTotal * 0.8f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsBot, (pressTotal * 1.6f * mm) * charUp + (pressTotal * 0.9f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsTM_L, (-pressTotal * 0.9f * mm) * charUp + (pressTotal * 0.6f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsTM_R, (-pressTotal * 0.9f * mm) * charUp + (pressTotal * 0.6f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsBM_L, (pressTotal * 1.2f * mm) * charUp + (pressTotal * 0.7f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsBM_R, (pressTotal * 1.2f * mm) * charUp + (pressTotal * 0.7f * mm) * charFwd);

                // 用旋转内卷唇缘 + 轻微缩放变薄，模拟真实口轮匝肌抿唇质感
                RotateBoneWorld(backups, recorded, lipsTop, charRight, pressTotal * 22f * gStr);
                RotateBoneWorld(backups, recorded, lipsBot, charRight, -pressTotal * 26f * gStr);
                RotateBoneWorld(backups, recorded, lipsTM_L, charRight, pressTotal * 14f * gStr);
                RotateBoneWorld(backups, recorded, lipsTM_R, charRight, pressTotal * 14f * gStr);
                RotateBoneWorld(backups, recorded, lipsBM_L, charRight, -pressTotal * 18f * gStr);
                RotateBoneWorld(backups, recorded, lipsBM_R, charRight, -pressTotal * 18f * gStr);

                ScaleBoneMult(backups, recorded, lipsTop, 1f - pressTotal * 0.14f * Mathf.Clamp01(gStr));
                ScaleBoneMult(backups, recorded, lipsBot, 1f - pressTotal * 0.16f * Mathf.Clamp01(gStr));
                MoveBoneWorld(backups, recorded, smileL, (pressTotal * 2.2f * mm) * charRight);
                MoveBoneWorld(backups, recorded, smileR, (pressTotal * 2.2f * mm) * charLeft);
            }

            // 独立苹果肌通道（不牵扯嘴角，单独托起/微丰满苹果肌，实现“不笑也温柔”或叠加微笑更生动）
            if (cheekBoost > 0.004f)
            {
                float crL = cheekBoost * (1f - smPosL * 0.45f);
                float crR = cheekBoost * (1f - smPosR * 0.45f);
                if (crL > 0.004f)
                {
                    MoveBoneWorld(backups, recorded, cheekSL, (crL * 5.8f * mm) * charUp + (crL * 3.2f * mm) * charFwd + (crL * 2.0f * mm) * charLeft);
                    ScaleBoneMult(backups, recorded, cheekSL, 1f + crL * 0.08f * scaleGain);
                }
                if (crR > 0.004f)
                {
                    MoveBoneWorld(backups, recorded, cheekSR, (crR * 5.8f * mm) * charUp + (crR * 3.2f * mm) * charFwd + (crR * 2.0f * mm) * charRight);
                    ScaleBoneMult(backups, recorded, cheekSR, 1f + crR * 0.08f * scaleGain);
                }
            }

            // 6.5) 颏肌顶唇 (AU17 ChinShrug：微妙撇嘴/思考/委屈忍笑) + 左右独立下唇下拉 (AU16 LowerLipDepL/R)
            float chinSh = Mathf.Clamp01(st.ChinShrug) * (1f - Mathf.Clamp01(j * 1.8f)) * (1f - sadPout * 0.55f);
            if (chinSh > 0.004f)
            {
                MoveBoneWorld(backups, recorded, lipsBot, (chinSh * 4.0f * mm) * charUp + (chinSh * 2.6f * mm) * charFwd);
                RotateBoneWorld(backups, recorded, lipsBot, charRight, chinSh * 10.0f * gStr);
                ScaleBoneWorldAxes(backups, recorded, lipsBot, charRight, charUp, charFwd,
                    1f - chinSh * 0.06f * scaleGain, 1f + chinSh * 0.12f * scaleGain, 1f + chinSh * 0.10f * scaleGain);
                MoveBoneWorld(backups, recorded, lipsBM_L, (chinSh * 2.6f * mm) * charUp + (chinSh * 1.6f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsBM_R, (chinSh * 2.6f * mm) * charUp + (chinSh * 1.6f * mm) * charFwd);
                // 同步微顶上唇缘，确保闭唇状态整体柔和上移而不穿插
                MoveBoneWorld(backups, recorded, lipsTop, (chinSh * 1.3f * mm) * charUp + (chinSh * 0.8f * mm) * charFwd);
                Transform chinBone = GetBone(map, "Chin");
                if (chinBone != null)
                    MoveBoneWorld(backups, recorded, chinBone, (chinSh * 1.8f * mm) * charUp + (chinSh * 1.2f * mm) * charFwd);
            }

            float depL = Mathf.Clamp01(st.LowerLipDepL) * (1f - lipSeal);
            float depR = Mathf.Clamp01(st.LowerLipDepR) * (1f - lipSeal);
            if (depL > 0.004f || depR > 0.004f)
            {
                if (depL > 0.004f)
                    MoveBoneWorld(backups, recorded, lipsBM_L, (-depL * 3.8f * mm) * charUp + (depL * 1.5f * mm) * charFwd);
                if (depR > 0.004f)
                    MoveBoneWorld(backups, recorded, lipsBM_R, (-depR * 3.8f * mm) * charUp + (depR * 1.5f * mm) * charFwd);
                float depAvg = (depL + depR) * 0.5f;
                if (depAvg > 0.004f)
                    MoveBoneWorld(backups, recorded, lipsBot, (-depAvg * 2.4f * mm) * charUp + (depAvg * 1.0f * mm) * charFwd);
            }

            // 7) 鼓腮（匹配 Paralives CheekInflate 20mm 行程 + 体积鼓胀）
            if (st.CheekPuff > 0.004f)
            {
                float pf = Mathf.Clamp01(st.CheekPuff);
                Transform cInfL = GetBone(map, "CheekInflate.L");
                Transform cInfR = GetBone(map, "CheekInflate.R");
                MoveBoneWorld(backups, recorded, cInfL, (pf * 15.5f * mm) * charLeft + (pf * 9.0f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, cInfR, (pf * 15.5f * mm) * charRight + (pf * 9.0f * mm) * charFwd);
                ScaleBoneMult(backups, recorded, cInfL, 1f + pf * 0.38f * gStr);
                ScaleBoneMult(backups, recorded, cInfR, 1f + pf * 0.38f * gStr);
            }

            // 8) 扩展细腻微表情：皱鼻微掀唇角 (AU9 皱鼻，绝不额外猛拉上唇珠防露牙龈)
            if (snL > 0.004f)
            {
                MoveBoneWorld(backups, recorded, nosL, (snL * 4.8f * mm) * charUp + (snL * 2.0f * mm) * charLeft);
                MoveBoneWorld(backups, recorded, lipsTM_L, (snL * 2.6f * mm) * charUp + (snL * 0.8f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, cheekSL, (snL * 4.4f * mm) * charUp);
            }
            if (snR > 0.004f)
            {
                MoveBoneWorld(backups, recorded, nosR, (snR * 4.8f * mm) * charUp + (snR * 2.0f * mm) * charRight);
                MoveBoneWorld(backups, recorded, lipsTM_R, (snR * 2.6f * mm) * charUp + (snR * 0.8f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, cheekSR, (snR * 4.4f * mm) * charUp);
            }

            // 9) 嘴部左右歪移 (MouthX：检测父子层级避免 LipsMaster + LipsSmile 重复双倍偏移拉歪嘴角，不再扭转下颌骨！)
            if (Mathf.Abs(st.MouthX) > 0.004f)
            {
                float mx = Mathf.Clamp(st.MouthX, -1f, 1f);
                Vector3 shift = (mx * 3.6f * mm) * charRight;
                if (lipsTopM != null) MoveBoneWorld(backups, recorded, lipsTopM, shift);
                if (lipsBotM != null) MoveBoneWorld(backups, recorded, lipsBotM, shift);
                if (lipsTop != null && !IsDescendantOf(lipsTop, lipsTopM))
                    MoveBoneWorld(backups, recorded, lipsTop, shift);
                if (lipsBot != null && !IsDescendantOf(lipsBot, lipsBotM))
                    MoveBoneWorld(backups, recorded, lipsBot, shift);
                if (smileL != null && !IsDescendantOf(smileL, lipsTopM) && !IsDescendantOf(smileL, lipsBotM))
                    MoveBoneWorld(backups, recorded, smileL, shift * 0.85f);
                if (smileR != null && !IsDescendantOf(smileR, lipsTopM) && !IsDescendantOf(smileR, lipsBotM))
                    MoveBoneWorld(backups, recorded, smileR, shift * 0.85f);
            }

            // 10) O 型圆嘴 (Funnel：双唇柔和前撮收拢成圆润椭圆 O，告别扁顶倒三角 ▽！) / 露齿横拉 (MouthWide)
            if (fn > 0.004f)
            {
                MoveBoneWorld(backups, recorded, lipsTop, (fn * 5.2f * mm) * charFwd + (fn * 0.5f * mm) * charUp);
                MoveBoneWorld(backups, recorded, lipsBot, (fn * 5.4f * mm) * charFwd + (fn * 1.4f * mm) * charUp);
                MoveBoneWorld(backups, recorded, lipsTM_L, (fn * 3.2f * mm) * charFwd + (fn * 2.8f * mm) * charRight + (fn * 1.0f * mm) * charUp);
                MoveBoneWorld(backups, recorded, lipsTM_R, (fn * 3.2f * mm) * charFwd + (fn * 2.8f * mm) * charLeft + (fn * 1.0f * mm) * charUp);
                MoveBoneWorld(backups, recorded, lipsBM_L, (fn * 3.4f * mm) * charFwd + (fn * 3.2f * mm) * charRight + (fn * 2.0f * mm) * charUp);
                MoveBoneWorld(backups, recorded, lipsBM_R, (fn * 3.4f * mm) * charFwd + (fn * 3.2f * mm) * charLeft + (fn * 2.0f * mm) * charUp);
                MoveBoneWorld(backups, recorded, smileL, (fn * 5.8f * mm) * charRight + (fn * 3.0f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, smileR, (fn * 5.8f * mm) * charLeft + (fn * 3.0f * mm) * charFwd);
            }
            if (mw > 0.004f)
            {
                // 嘴角横拉带 +0.5mm 轻微前向防穿模气垫，绝不往 -charFwd 硬塞导致嘴角边缘穿出牙角！
                float midBotExtra = clenchLipComp * 0.72f;
                MoveBoneWorld(backups, recorded, smileL, (mw * 7.0f * mm) * charLeft + (mw * 0.5f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, smileR, (mw * 7.0f * mm) * charRight + (mw * 0.5f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsTM_L, (mw * 2.6f * mm) * charUp + (mw * 0.6f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsTM_R, (mw * 2.6f * mm) * charUp + (mw * 0.6f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsBM_L, (-(mw * 2.6f + midBotExtra) * mm) * charUp + (mw * 0.6f * mm) * charFwd);
                MoveBoneWorld(backups, recorded, lipsBM_R, (-(mw * 2.6f + midBotExtra) * mm) * charUp + (mw * 0.6f * mm) * charFwd);
            }

            // 11) 实时眼球注视（Eye.L / Eye.R 支持左右眼完全独立精调，彻底告别斗鸡眼，闭眼时自动收敛竖向翻眼避免眼球顶穿下眼皮）
            if (Mathf.Abs(st.EyeXL) > 0.008f || Mathf.Abs(st.EyeXR) > 0.008f || Mathf.Abs(st.EyeY) > 0.008f)
            {
                float eyeGain = Mathf.Clamp(gStr, 0.5f, 1.35f);
                float eyeOpenY = 1f - Mathf.Min(bL, bR) * 0.75f;
                float eyeYawL = Mathf.Clamp(st.EyeXL, -1f, 1f) * 22.0f * eyeGain;
                float eyeYawR = Mathf.Clamp(st.EyeXR, -1f, 1f) * 22.0f * eyeGain;
                float eyePitch = -Mathf.Clamp(st.EyeY, -1f, 1f) * 15.5f * eyeGain * eyeOpenY;
                Transform eyeL = GetBone(map, "Eye.L");
                Transform eyeR = GetBone(map, "Eye.R");
                if (eyeL != null && (Mathf.Abs(eyeYawL) > 0.05f || Mathf.Abs(eyePitch) > 0.05f))
                {
                    Quaternion qEyeL = Quaternion.AngleAxis(eyeYawL, charUp) * Quaternion.AngleAxis(eyePitch, charRight);
                    RecordBackup(backups, recorded, eyeL);
                    eyeL.rotation = qEyeL * eyeL.rotation;
                }
                if (eyeR != null && (Mathf.Abs(eyeYawR) > 0.05f || Mathf.Abs(eyePitch) > 0.05f))
                {
                    Quaternion qEyeR = Quaternion.AngleAxis(eyeYawR, charUp) * Quaternion.AngleAxis(eyePitch, charRight);
                    RecordBackup(backups, recorded, eyeR);
                    eyeR.rotation = qEyeR * eyeR.rotation;
                }
            }

            // 12) 纯面部动捕时的自然转头/点头/歪头（受「联动头部」开关控制，关闭后 100% 锁定已摆好的脖子与头姿！）
            if (IncludeHead && (Mathf.Abs(st.HeadPitch) > 0.15f || Mathf.Abs(st.HeadYaw) > 0.15f || Mathf.Abs(st.HeadRoll) > 0.15f))
            {
                float hGain = Mathf.Clamp(gStr, 0.5f, 1.35f);
                float hp = Mathf.Clamp(st.HeadPitch * hGain, -32f, 32f);
                float hy = Mathf.Clamp(st.HeadYaw * hGain, -42f, 42f);
                float hr = Mathf.Clamp(st.HeadRoll * hGain, -28f, 28f);

                Transform neckTr = GetBone(map, "Neck");
                Transform headTr = GetBone(map, "Head");
                if (neckTr != null)
                {
                    Quaternion qNeck = Quaternion.AngleAxis(hy * 0.28f, charUp)
                        * Quaternion.AngleAxis(hp * 0.28f, charRight)
                        * Quaternion.AngleAxis(-hr * 0.28f, charFwd);
                    RecordBackup(backups, recorded, neckTr);
                    neckTr.rotation = qNeck * neckTr.rotation;
                }
                if (headTr != null)
                {
                    Quaternion qHead = Quaternion.AngleAxis(hy * 0.72f, charUp)
                        * Quaternion.AngleAxis(hp * 0.72f, charRight)
                        * Quaternion.AngleAxis(-hr * 0.72f, charFwd);
                    RecordBackup(backups, recorded, headTr);
                    headTr.rotation = qHead * headTr.rotation;
                }
            }
        }
    }

    [HarmonyPatch(typeof(UpdateCharacterBoneDeformations), "Update")]
    internal static class PpsFaceRigPrePatch
    {
        // LIFO 逆序还原：在 LookAt (700) 之后、PoseRig (600) 之前还原上帧微表情偏移
        [HarmonyPriority(650)]
        private static void Prefix()
        {
            try { PhotoStudioFaceRig.RestoreBeforeFrame(); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(UpdateCharacterBoneDeformations), "LateUpdate")]
    internal static class PpsFaceRigPreDeformPatch
    {
        // 在官方捏脸滑块与 ParaFaceLab 之前清零原动画自带的皱眉/微笑表情，完整保留角色捏脸骨相！
        [HarmonyPriority(Priority.High)]
        private static void Prefix()
        {
            try { PhotoStudioFaceRig.ZeroBaseFaceBeforeDeformation(); }
            catch { }
        }
    }

    [HarmonyPatch(typeof(UpdateCharacterBoneDeformations), "LateUpdate")]
    internal static class PpsFaceRigPostPatch
    {
        // 运行在 ParaFaceLab (400) 与 PhotoStudioPoseRig (350) 之后、PhotoStudioLookAt (200) 之前
        [HarmonyPriority(310)]
        private static void Postfix()
        {
            try { PhotoStudioFaceRig.ApplyAllAfterDeformation(); }
            catch { }
        }
    }
}
