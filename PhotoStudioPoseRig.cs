// PhotoStudioPoseRig.cs —— v1.1.0 CSP 3D 人偶式局内关节摆拍引擎（3D 骨架节点 + 三色旋转环 + 手势 + 镜像 + 撤销 + 动作预设）
// 核心架构：
// 1) 零累乘骨骼管线：在 UpdateCharacterBoneDeformations.Update Prefix 与 LateUpdate Postfix (Priority=350)
//    先精准还原上一帧的姿态偏移、再施加当前关节四元数增量，位于 ParaFaceLab (400) 之后、LookAt (200) 与 RimLight (0) 之前，
//    确保与表情分离、捏脸精修、注视镜头、轮廓光与 4K/6K 超清拍照 100% 兼容且暂停帧不漂移！
// 2) CSP 风格 3D 交互：在屏幕空间实时绘制全身 19 关节骨架线与可点击节点，点击任意关节弹出红/绿/蓝 3D 投影旋转环（支持局部/角色坐标系，
//    Shift 精细微调，前后半环景深明暗区分），拖拽任意环绕该可视化轴丝滑旋转、零万向节锁死。
// 3) 精准左右镜像与手势系统：通过角色根坐标系四元数镜像反射 (qx, -qy, -qz, qw) 自动适配 Blender 骨架滚转角；
//    手指弯曲通过手掌几何实时解算真实向掌心弯曲轴，内置 6 套一键手势预设与五指独立弯曲/张合滑块。
// 4) 50 步撤销/重做 + 独立 JSON 姿势预设库（BepInEx\plugins\ParaPhotoStudio.data\poses\），支持全套或仅关节叠加读取。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace ParaPhotoStudio
{
    public sealed class JointDef
    {
        public string Bone;
        public string MirrorBone;
        public string NameKey;
        public int Group;           // 0=头脊, 1=左臂, 2=右臂, 3=左腿, 4=右腿
        public string ParentBone;   // 用于绘制 3D 骨架连线
        public float RingScale;     // 相对基础环半径的缩放系数
        public bool AllowPos;       // 骨盆 (Hips) 允许微移位置
    }

    public sealed class BonePoseDelta
    {
        public Quaternion LocalDelta = Quaternion.identity;
        public Vector3 DisplayEuler = Vector3.zero;
        public Vector3 LocalPosOffset = Vector3.zero;
        public bool UseRestBase = false; // true = 直接以 AssetRig 静息 T/A-Pose 为基准，彻底屏蔽原动画呼吸/驼背漂移，同时保留面部表情！

        public bool IsIdentity()
        {
            return !UseRestBase
                && Quaternion.Angle(LocalDelta, Quaternion.identity) < 0.02f
                && LocalPosOffset.sqrMagnitude < 0.00000025f;
        }

        public BonePoseDelta Clone()
        {
            return new BonePoseDelta
            {
                LocalDelta = LocalDelta,
                DisplayEuler = DisplayEuler,
                LocalPosOffset = LocalPosOffset,
                UseRestBase = UseRestBase
            };
        }
    }

    public sealed class HandFingerState
    {
        // 0=拇指, 1=食指, 2=中指, 3=无名指, 4=小指（弯曲度 -30° ~ +100°）
        public float[] Curls = new float[5];
        public bool[] Locked = new bool[5];
        public float Spread = 0f; // -20° ~ +30°
        public float TriU = 0.50f; // 倒三角横向位置 (0=并掌, 1=张掌)
        public float TriV = 0.25f; // 倒三角纵向位置 (0=张直, 1=握拳)
        public int GripStyle = 0;  // 0=包拇指, 1=握持, 2=捏指, 3=抓握

        public HandFingerState Clone()
        {
            HandFingerState c = new HandFingerState
            {
                Spread = Spread,
                TriU = TriU,
                TriV = TriV,
                GripStyle = GripStyle
            };
            for (int i = 0; i < 5; i++)
            {
                c.Curls[i] = Curls[i];
                c.Locked[i] = Locked[i];
            }
            return c;
        }
    }

    public sealed class CharPoseRigState
    {
        public readonly Dictionary<string, BonePoseDelta> Bones = new Dictionary<string, BonePoseDelta>();
        public HandFingerState LeftHand = new HandFingerState();
        public HandFingerState RightHand = new HandFingerState();
        // 摄像头实时全身/手势动捕时的 60fps 球面插值缓冲（不污染真实目标姿态，松手或手动微调立刻切回瞬时响应）
        internal bool LiveSmoothActive = false;
        internal float LiveSmoothUntil = 0f;
        internal readonly Dictionary<string, Quaternion> SmoothedDeltas = new Dictionary<string, Quaternion>(StringComparer.Ordinal);

        public bool HasAnyModification()
        {
            foreach (var kv in Bones)
            {
                if (kv.Value != null && !kv.Value.IsIdentity()) return true;
            }
            return false;
        }

        public CharPoseRigState Clone()
        {
            CharPoseRigState copy = new CharPoseRigState();
            foreach (var kv in Bones)
            {
                if (kv.Value != null && !kv.Value.IsIdentity())
                    copy.Bones[kv.Key] = kv.Value.Clone();
            }
            copy.LeftHand = LeftHand != null ? LeftHand.Clone() : new HandFingerState();
            copy.RightHand = RightHand != null ? RightHand.Clone() : new HandFingerState();
            return copy;
        }

        public void CopyFrom(CharPoseRigState src)
        {
            Bones.Clear();
            if (src == null)
            {
                LeftHand = new HandFingerState();
                RightHand = new HandFingerState();
                return;
            }
            foreach (var kv in src.Bones)
            {
                if (kv.Value != null && !kv.Value.IsIdentity())
                    Bones[kv.Key] = kv.Value.Clone();
            }
            LeftHand = src.LeftHand != null ? src.LeftHand.Clone() : new HandFingerState();
            RightHand = src.RightHand != null ? src.RightHand.Clone() : new HandFingerState();
        }
    }

    public sealed class PoseQuatDto
    {
        public float x, y, z, w;
        public PoseQuatDto() { w = 1f; }
        public PoseQuatDto(Quaternion q) { x = q.x; y = q.y; z = q.z; w = q.w; }
        public Quaternion ToQuat()
        {
            float m = x * x + y * y + z * z + w * w;
            if (m < 0.0001f) return Quaternion.identity;
            float inv = 1f / Mathf.Sqrt(m);
            return new Quaternion(x * inv, y * inv, z * inv, w * inv);
        }
    }

    public sealed class PoseVec3Dto
    {
        public float x, y, z;
        public PoseVec3Dto() { }
        public PoseVec3Dto(Vector3 v) { x = v.x; y = v.y; z = v.z; }
        public Vector3 ToVec3() { return new Vector3(x, y, z); }
    }

    public sealed class PoseBoneDto
    {
        public PoseQuatDto Delta;
        public PoseVec3Dto Euler;
        public PoseVec3Dto Pos;
        public bool RestBase;
    }

    public sealed class SavedPoseDto
    {
        public string Schema = "ParaPhotoStudio.Pose.v1";
        public int Version = 1;
        public string Name;
        public string SavedAt;

        // 可选记录当前底盘动作与表情分离，套用时可选择「含底盘动作」或「仅叠加关节」
        public bool HasBaseAnim;
        public ulong BodyAnimGuid;
        public float BodyAnimTime;
        public bool ExprEnabled;
        public bool ExprIncludeHead;
        public ulong ExprAnimGuid;
        public float ExprAnimTime = 0.5f;
        public float ExprWeight = 1.0f;

        public float[] LeftHandCurls;
        public float LeftHandSpread;
        public float[] RightHandCurls;
        public float RightHandSpread;
        public float[] FaceExpr;
        public bool FaceNeutralBase;
        public Dictionary<string, PoseBoneDto> Bones;
    }

    public sealed class LandmarkPoseDto
    {
        public string Schema = "ParaPhotoStudio.Landmarks3D.v1";
        public string Name;
        public bool Mirror;
        public bool Body = true;
        public bool UpperOnly = false;
        public bool Hands = true;
        public bool Face = false;
        public float[][] W;   // 33 x [x, y, z] MediaPipe poseWorldLandmarks
        public float[] V;     // 33 visibility scores (0..1)
        public float[] F;     // 可选 [pitchDeg, yawDeg, rollDeg] 由高精度 2D 面部点或 FaceLandmarker 3D 矩阵解算
        public float[] SH;    // 可选 [shrugDegL, shrugDegR] 相对个人基线的真实单/双侧耸肩角度（0°=自然放松）
        public float[] LC;    // 5 left hand finger curls (deg)
        public float LS;      // left hand spread (deg)
        public float[] LP;    // 6 floats [palmFwd(3), palmAcross(3)] from 21-pt HandLandmarker
        public float[] RC;    // 5 right hand finger curls (deg)
        public float RS;      // right hand spread (deg)
        public float[] RP;    // 6 floats [palmFwd(3), palmAcross(3)] from 21-pt HandLandmarker
        public float[] EX;    // 12~20 通道面部微表情 + 实时眼动与细腻唇鼻微调
        public float[] HR;    // 可选 [pitchDeg, yawDeg, rollDeg] 纯面部动捕时的头部微转与歪头
    }

    public sealed class PosePresetEntry
    {
        public string DisplayName;
        public string FilePath;
        public string ThumbPath;
        public Texture2D ThumbTex;
        public bool HasBaseAnim;
    }

    public static class PhotoStudioPoseRig
    {
        public static readonly JointDef[] Joints = new JointDef[]
        {
            // Group 0: 头脊 (Core & Head)
            new JointDef { Bone = "Hips",       MirrorBone = null,         NameKey = "j_hips",     Group = 0, ParentBone = null,         RingScale = 1.28f, AllowPos = true },
            new JointDef { Bone = "Spine",      MirrorBone = null,         NameKey = "j_spine",    Group = 0, ParentBone = "Hips",       RingScale = 1.08f },
            new JointDef { Bone = "Chest",      MirrorBone = null,         NameKey = "j_chest",    Group = 0, ParentBone = "Spine",      RingScale = 1.12f },
            new JointDef { Bone = "Neck",       MirrorBone = null,         NameKey = "j_neck",     Group = 0, ParentBone = "Chest",      RingScale = 0.72f },
            new JointDef { Bone = "Head",       MirrorBone = null,         NameKey = "j_head",     Group = 0, ParentBone = "Neck",       RingScale = 0.96f },

            // Group 1: 左臂 (Left Arm)
            new JointDef { Bone = "Shoulder.L", MirrorBone = "Shoulder.R", NameKey = "j_shd_l",    Group = 1, ParentBone = "Chest",      RingScale = 0.76f },
            new JointDef { Bone = "UpperArm.L", MirrorBone = "UpperArm.R", NameKey = "j_uarm_l",   Group = 1, ParentBone = "Shoulder.L", RingScale = 0.92f },
            new JointDef { Bone = "LowerArm.L", MirrorBone = "LowerArm.R", NameKey = "j_larm_l",   Group = 1, ParentBone = "UpperArm.L", RingScale = 0.80f },
            new JointDef { Bone = "Hand.L",     MirrorBone = "Hand.R",     NameKey = "j_hand_l",   Group = 1, ParentBone = "LowerArm.L", RingScale = 0.64f },

            // Group 2: 右臂 (Right Arm)
            new JointDef { Bone = "Shoulder.R", MirrorBone = "Shoulder.L", NameKey = "j_shd_r",    Group = 2, ParentBone = "Chest",      RingScale = 0.76f },
            new JointDef { Bone = "UpperArm.R", MirrorBone = "UpperArm.L", NameKey = "j_uarm_r",   Group = 2, ParentBone = "Shoulder.R", RingScale = 0.92f },
            new JointDef { Bone = "LowerArm.R", MirrorBone = "LowerArm.L", NameKey = "j_larm_r",   Group = 2, ParentBone = "UpperArm.R", RingScale = 0.80f },
            new JointDef { Bone = "Hand.R",     MirrorBone = "Hand.L",     NameKey = "j_hand_r",   Group = 2, ParentBone = "LowerArm.R", RingScale = 0.64f },

            // Group 3: 左腿 (Left Leg)
            new JointDef { Bone = "UpperLeg.L", MirrorBone = "UpperLeg.R", NameKey = "j_uleg_l",   Group = 3, ParentBone = "Hips",       RingScale = 1.02f },
            new JointDef { Bone = "LowerLeg.L", MirrorBone = "LowerLeg.R", NameKey = "j_lleg_l",   Group = 3, ParentBone = "UpperLeg.L", RingScale = 0.84f },
            new JointDef { Bone = "Foot.L",     MirrorBone = "Foot.R",     NameKey = "j_foot_l",   Group = 3, ParentBone = "LowerLeg.L", RingScale = 0.68f },
            new JointDef { Bone = "Toes.L",     MirrorBone = "Toes.R",     NameKey = "j_toes_l",   Group = 3, ParentBone = "Foot.L",     RingScale = 0.50f },

            // Group 4: 右腿 (Right Leg)
            new JointDef { Bone = "UpperLeg.R", MirrorBone = "UpperLeg.L", NameKey = "j_uleg_r",   Group = 4, ParentBone = "Hips",       RingScale = 1.02f },
            new JointDef { Bone = "LowerLeg.R", MirrorBone = "LowerLeg.L", NameKey = "j_lleg_r",   Group = 4, ParentBone = "UpperLeg.R", RingScale = 0.84f },
            new JointDef { Bone = "Foot.R",     MirrorBone = "Foot.L",     NameKey = "j_foot_r",   Group = 4, ParentBone = "LowerLeg.R", RingScale = 0.68f },
            new JointDef { Bone = "Toes.R",     MirrorBone = "Toes.L",     NameKey = "j_toes_r",   Group = 4, ParentBone = "Foot.R",     RingScale = 0.50f }
        };

        private static readonly string[] FingerPrefixes = new string[] { "Thumb", "Index", "Middle", "Ring", "Pinky" };
        private static readonly Dictionary<string, JointDef> JointByBone = new Dictionary<string, JointDef>(StringComparer.Ordinal);

        // 全 30 节手指骨骼节点（每手 5 指 × 3 节）
        public sealed class FingerNodeDef
        {
            public string Bone;
            public string ParentBone;
            public int FingerIdx; // 0..4
            public int SegIdx;    // 1..3
            public bool IsLeft;
        }
        public static readonly FingerNodeDef[] FingerNodes = BuildFingerNodes();

        // 身体块连线（用于 CSP 风格直接点击大臂/小臂/腰腹/大腿/小腿高亮选中）
        private sealed class BodySegDef
        {
            public string Bone;       // 点击此段选中的目标骨骼
            public string StartBone;
            public string EndBone;
        }
        private static readonly BodySegDef[] BodySegments = new BodySegDef[]
        {
            new BodySegDef { Bone = "Spine",      StartBone = "Hips",       EndBone = "Spine" },
            new BodySegDef { Bone = "Chest",      StartBone = "Spine",      EndBone = "Chest" },
            new BodySegDef { Bone = "Neck",       StartBone = "Chest",      EndBone = "Neck" },
            new BodySegDef { Bone = "Head",       StartBone = "Neck",       EndBone = "Head" },
            new BodySegDef { Bone = "Shoulder.L", StartBone = "Chest",      EndBone = "Shoulder.L" },
            new BodySegDef { Bone = "UpperArm.L", StartBone = "UpperArm.L", EndBone = "LowerArm.L" },
            new BodySegDef { Bone = "LowerArm.L", StartBone = "LowerArm.L", EndBone = "Hand.L" },
            new BodySegDef { Bone = "Shoulder.R", StartBone = "Chest",      EndBone = "Shoulder.R" },
            new BodySegDef { Bone = "UpperArm.R", StartBone = "UpperArm.R", EndBone = "LowerArm.R" },
            new BodySegDef { Bone = "LowerArm.R", StartBone = "LowerArm.R", EndBone = "Hand.R" },
            new BodySegDef { Bone = "UpperLeg.L", StartBone = "UpperLeg.L", EndBone = "LowerLeg.L" },
            new BodySegDef { Bone = "LowerLeg.L", StartBone = "LowerLeg.L", EndBone = "Foot.L" },
            new BodySegDef { Bone = "Foot.L",     StartBone = "Foot.L",     EndBone = "Toes.L" },
            new BodySegDef { Bone = "UpperLeg.R", StartBone = "UpperLeg.R", EndBone = "LowerLeg.R" },
            new BodySegDef { Bone = "LowerLeg.R", StartBone = "LowerLeg.R", EndBone = "Foot.R" },
            new BodySegDef { Bone = "Foot.R",     StartBone = "Foot.R",     EndBone = "Toes.R" }
        };

        // CSP 紫色 IK 直接抓拖手柄（拖手腕弯整条臂、拖脚踝弯整条腿、拖肘/膝转方向、拖骨盆移重心、拖头转头！）
        // Kind: 1 = 2-Bone IK (Hand/Foot), 2 = 1-Bone Aim (Elbow/Knee), 3 = Hips Move, 4 = Head Aim
        private sealed class IkHandleDef
        {
            public string Bone;
            public int Kind;
            public string RootBone;
            public string MidBone;
            public bool IsLeft;
            public bool IsLeg;
        }
        private static readonly IkHandleDef[] IkHandles = new IkHandleDef[]
        {
            new IkHandleDef { Bone = "Hand.L",     Kind = 1, RootBone = "UpperArm.L", MidBone = "LowerArm.L", IsLeft = true,  IsLeg = false },
            new IkHandleDef { Bone = "Hand.R",     Kind = 1, RootBone = "UpperArm.R", MidBone = "LowerArm.R", IsLeft = false, IsLeg = false },
            new IkHandleDef { Bone = "Foot.L",     Kind = 1, RootBone = "UpperLeg.L", MidBone = "LowerLeg.L", IsLeft = true,  IsLeg = true  },
            new IkHandleDef { Bone = "Foot.R",     Kind = 1, RootBone = "UpperLeg.R", MidBone = "LowerLeg.R", IsLeft = false, IsLeg = true  },
            new IkHandleDef { Bone = "LowerArm.L", Kind = 2, RootBone = "UpperArm.L", MidBone = "LowerArm.L", IsLeft = true,  IsLeg = false },
            new IkHandleDef { Bone = "LowerArm.R", Kind = 2, RootBone = "UpperArm.R", MidBone = "LowerArm.R", IsLeft = false, IsLeg = false },
            new IkHandleDef { Bone = "LowerLeg.L", Kind = 2, RootBone = "UpperLeg.L", MidBone = "LowerLeg.L", IsLeft = true,  IsLeg = true  },
            new IkHandleDef { Bone = "LowerLeg.R", Kind = 2, RootBone = "UpperLeg.R", MidBone = "LowerLeg.R", IsLeft = false, IsLeg = true  },
            new IkHandleDef { Bone = "Hips",       Kind = 3, RootBone = "Hips",       MidBone = null,         IsLeft = false, IsLeg = false },
            new IkHandleDef { Bone = "Head",       Kind = 4, RootBone = "Head",       MidBone = null,         IsLeft = false, IsLeg = false }
        };
        private static readonly Dictionary<string, IkHandleDef> IkByBone = new Dictionary<string, IkHandleDef>(StringComparer.Ordinal);

        // UI 控制状态
        public static bool ShowRigOverlay = true;       // 在画面上显示 3D 骨架节点、紫色 IK 球与三色旋转环
        public static bool ShowFingerNodes = false;     // 在手部显示全 30 节可点选/旋转手指骨骼节点（切到「手势」分组时自动显示）
        public static int RingSpaceMode = 0;            // 0 = 局部环 (随骨骼), 1 = 角色环 (随人物朝向)
        public static bool SymmetryMode = false;        // 对称编辑左右关节
        public static int SelectedGroup = 0;            // 0=头脊, 1=左臂, 2=右臂, 3=左腿, 4=右腿, 5=手势
        public static string SelectedBone = "UpperArm.L";
        public static int HandEditSide = 2;             // 0=左手, 1=右手, 2=双手
        public static bool ApplyPresetWithBaseAnim = true;
        public static string LastError = "";
        public static string LastNotice = "";
        public static float LastNoticeTime = -10f;

        // 每角色独立姿态数据
        private static readonly Dictionary<ulong, CharPoseRigState> StatesByChar
            = new Dictionary<ulong, CharPoseRigState>();

        // 每角色 50 步撤销 / 重做栈
        private const int MaxUndoSteps = 50;
        private static readonly Dictionary<ulong, List<CharPoseRigState>> UndoByChar = new Dictionary<ulong, List<CharPoseRigState>>();
        private static readonly Dictionary<ulong, List<CharPoseRigState>> RedoByChar = new Dictionary<ulong, List<CharPoseRigState>>();

        // 零累乘骨骼基态缓存（key = CharacterVisual.GetInstanceID() -> boneName -> BoneBackupRec）
        private sealed class BoneBackupRec
        {
            public Transform Tr;
            public Quaternion BaseRot;
            public Quaternion EffectiveBaseRot;
            public Quaternion FinalRot;
            public Vector3 BasePos;
            public Vector3 FinalPos;
            public bool PosActive;
            public bool Active;
        }

        private static readonly Dictionary<int, Dictionary<string, BoneBackupRec>> SavedBones
            = new Dictionary<int, Dictionary<string, BoneBackupRec>>();

        // 3D 旋转环拖拽状态
        private static int _dragRingAxis = -1; // 0=X(红), 1=Y(绿), 2=Z(蓝)
        private static ulong _dragCharGuid = 0UL;
        private static string _dragBoneName = null;
        private static Vector2 _dragStartMouse;
        private static Vector2 _dragTangentScreen;
        private static Vector3 _dragAxisWorld;
        private static Quaternion _dragStartWorldRot;
        private static Quaternion _dragBaseLocalRot;
        private static Quaternion _dragParentWorldRot;
        private static float _dragDeltaDeg;

        // CSP 紫色 IK 圆点直接抓拖状态（单击 <4px 选关节，按住拖动 >=4px 触发实时 IK 拉拽！）
        private static IkHandleDef _ikActive = null;
        private static ulong _ikCharGuid = 0UL;
        private static bool _ikDragStarted = false;
        private static Vector2 _ikStartMouse;
        private static Vector3 _ikStartHandleWorldPos;
        private static Vector3 _ikStartRootPos;
        private static Vector3 _ikStartMidPos;
        private static Vector3 _ikStartTipPos;
        private static Vector3 _ikPoleDirW;
        private static Quaternion _ikStartRootWorldRot;
        private static Quaternion _ikStartMidWorldRot;
        private static Quaternion _ikStartRootParentW;
        private static Quaternion _ikStartMidParentW;
        private static Quaternion _ikStartRootBaseLocal;
        private static Quaternion _ikStartMidBaseLocal;
        private static Vector3 _ikStartHipsOffset;
        private static float _ikDepthOffset;

        // 姿势预设列表缓存
        public static readonly List<PosePresetEntry> SavedPoses = new List<PosePresetEntry>();
        private static bool _posesLoaded = false;

        static PhotoStudioPoseRig()
        {
            for (int i = 0; i < Joints.Length; i++)
                JointByBone[Joints[i].Bone] = Joints[i];
            for (int i = 0; i < IkHandles.Length; i++)
                IkByBone[IkHandles[i].Bone] = IkHandles[i];
        }

        private static FingerNodeDef[] BuildFingerNodes()
        {
            List<FingerNodeDef> list = new List<FingerNodeDef>(30);
            for (int side = 0; side < 2; side++)
            {
                bool isLeft = (side == 0);
                string suf = isLeft ? ".L" : ".R";
                string handBone = "Hand" + suf;
                for (int f = 0; f < 5; f++)
                {
                    string prev = handBone;
                    for (int s = 1; s <= 3; s++)
                    {
                        string bn = FingerPrefixes[f] + s.ToString(CultureInfo.InvariantCulture) + suf;
                        list.Add(new FingerNodeDef { Bone = bn, ParentBone = prev, FingerIdx = f, SegIdx = s, IsLeft = isLeft });
                        prev = bn;
                    }
                }
            }
            return list.ToArray();
        }

        public static bool IsFingerBone(string boneName)
        {
            if (string.IsNullOrEmpty(boneName)) return false;
            for (int i = 0; i < FingerNodes.Length; i++)
            {
                if (string.Equals(FingerNodes[i].Bone, boneName, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        public static string GetBoneDisplayName(string boneName)
        {
            if (string.IsNullOrEmpty(boneName)) return "";
            JointDef jd = GetJointDef(boneName);
            if (jd != null) return PhotoStudioI18n.T(jd.NameKey);
            for (int i = 0; i < FingerNodes.Length; i++)
            {
                FingerNodeDef fn = FingerNodes[i];
                if (string.Equals(fn.Bone, boneName, StringComparison.Ordinal))
                {
                    string sideStr = PhotoStudioI18n.T(fn.IsLeft ? "rig_side_l" : "rig_side_r");
                    string fStr = PhotoStudioI18n.T("rig_f" + fn.FingerIdx);
                    return sideStr + fStr + " " + fn.SegIdx.ToString(CultureInfo.InvariantCulture);
                }
            }
            return boneName;
        }

        public static string PosesDirectory
        {
            get
            {
                return Path.Combine(Path.Combine(Path.Combine(Paths.PluginPath, "ParaPhotoStudio.data"), "poses"), "");
            }
        }

        public static void SetNotice(string msg)
        {
            LastNotice = msg ?? "";
            LastNoticeTime = Time.unscaledTime;
        }

        public static void ResetSessionDiag()
        {
            LastError = "";
            CancelDrag();
        }

        public static void CancelDrag()
        {
            _dragRingAxis = -1;
            _dragCharGuid = 0UL;
            _dragBoneName = null;
            _dragDeltaDeg = 0f;
            _ikActive = null;
            _ikCharGuid = 0UL;
            _ikDragStarted = false;
            _ikDepthOffset = 0f;
            PhotoStudioInputGuard.GizmoHover = false;
            PhotoStudioInputGuard.GizmoDrag = false;
        }

        public static bool IsCharacterModified(ulong charGuid)
        {
            if (charGuid == 0UL) return false;
            CharPoseRigState st;
            return StatesByChar.TryGetValue(charGuid, out st) && st != null && st.HasAnyModification();
        }

        public static int ModifiedJointCount(ulong charGuid)
        {
            if (charGuid == 0UL) return 0;
            CharPoseRigState st;
            if (!StatesByChar.TryGetValue(charGuid, out st) || st == null) return 0;
            int n = 0;
            foreach (var kv in st.Bones)
            {
                if (kv.Value != null && !kv.Value.IsIdentity()) n++;
            }
            return n;
        }

        public static CharPoseRigState GetOrCreateState(ulong charGuid)
        {
            if (charGuid == 0UL) return new CharPoseRigState();
            CharPoseRigState st;
            if (!StatesByChar.TryGetValue(charGuid, out st) || st == null)
            {
                st = new CharPoseRigState();
                StatesByChar[charGuid] = st;
            }
            return st;
        }

        public static BonePoseDelta GetOrCreateBone(ulong charGuid, string boneName)
        {
            CharPoseRigState st = GetOrCreateState(charGuid);
            BonePoseDelta d;
            if (!st.Bones.TryGetValue(boneName, out d) || d == null)
            {
                d = new BonePoseDelta();
                st.Bones[boneName] = d;
            }
            return d;
        }

        public static BonePoseDelta TryGetBone(ulong charGuid, string boneName)
        {
            if (charGuid == 0UL || string.IsNullOrEmpty(boneName)) return null;
            CharPoseRigState st;
            if (!StatesByChar.TryGetValue(charGuid, out st) || st == null) return null;
            BonePoseDelta d;
            return st.Bones.TryGetValue(boneName, out d) ? d : null;
        }

        public static JointDef GetJointDef(string boneName)
        {
            if (string.IsNullOrEmpty(boneName)) return null;
            JointDef def;
            return JointByBone.TryGetValue(boneName, out def) ? def : null;
        }

        public static void SelectBone(string boneName)
        {
            if (string.IsNullOrEmpty(boneName)) return;
            SelectedBone = boneName;
            if (IsFingerBone(boneName))
            {
                SelectedGroup = 5;
                return;
            }
            JointDef def = GetJointDef(boneName);
            if (def != null)
                SelectedGroup = def.Group;
        }

        // ==================== 撤销 / 重做（50 步） ====================

        public static bool CanUndo(ulong charGuid)
        {
            List<CharPoseRigState> stack;
            return charGuid != 0UL && UndoByChar.TryGetValue(charGuid, out stack) && stack != null && stack.Count > 0;
        }

        public static bool CanRedo(ulong charGuid)
        {
            List<CharPoseRigState> stack;
            return charGuid != 0UL && RedoByChar.TryGetValue(charGuid, out stack) && stack != null && stack.Count > 0;
        }

        public static void PushUndoSnapshot(ulong charGuid)
        {
            if (charGuid == 0UL) return;
            List<CharPoseRigState> undo;
            if (!UndoByChar.TryGetValue(charGuid, out undo) || undo == null)
            {
                undo = new List<CharPoseRigState>(MaxUndoSteps + 2);
                UndoByChar[charGuid] = undo;
            }
            CharPoseRigState curSt = GetOrCreateState(charGuid);
            curSt.LiveSmoothActive = false;
            curSt.SmoothedDeltas.Clear();
            undo.Add(curSt.Clone());
            if (undo.Count > MaxUndoSteps) undo.RemoveAt(0);

            List<CharPoseRigState> redo;
            if (RedoByChar.TryGetValue(charGuid, out redo) && redo != null)
                redo.Clear();
        }

        public static bool Undo(ulong charGuid, CharacterVisual vis)
        {
            List<CharPoseRigState> undo;
            if (charGuid == 0UL || !UndoByChar.TryGetValue(charGuid, out undo) || undo == null || undo.Count == 0)
                return false;

            CharPoseRigState cur = GetOrCreateState(charGuid);
            List<CharPoseRigState> redo;
            if (!RedoByChar.TryGetValue(charGuid, out redo) || redo == null)
            {
                redo = new List<CharPoseRigState>(MaxUndoSteps + 2);
                RedoByChar[charGuid] = redo;
            }
            redo.Add(cur.Clone());
            if (redo.Count > MaxUndoSteps) redo.RemoveAt(0);

            CharPoseRigState prev = undo[undo.Count - 1];
            undo.RemoveAt(undo.Count - 1);
            cur.CopyFrom(prev);
            if (vis != null) RestoreVisualImmediately(vis.GetInstanceID());
            return true;
        }

        public static bool Redo(ulong charGuid, CharacterVisual vis)
        {
            List<CharPoseRigState> redo;
            if (charGuid == 0UL || !RedoByChar.TryGetValue(charGuid, out redo) || redo == null || redo.Count == 0)
                return false;

            CharPoseRigState cur = GetOrCreateState(charGuid);
            List<CharPoseRigState> undo;
            if (!UndoByChar.TryGetValue(charGuid, out undo) || undo == null)
            {
                undo = new List<CharPoseRigState>(MaxUndoSteps + 2);
                UndoByChar[charGuid] = undo;
            }
            undo.Add(cur.Clone());
            if (undo.Count > MaxUndoSteps) undo.RemoveAt(0);

            CharPoseRigState next = redo[redo.Count - 1];
            redo.RemoveAt(redo.Count - 1);
            cur.CopyFrom(next);
            if (vis != null) RestoreVisualImmediately(vis.GetInstanceID());
            return true;
        }

        // ==================== 关节设置 / 镜像 / 归零 ====================

        public static void SetBoneEuler(ulong charGuid, CharacterVisual vis, string boneName, Vector3 eulerDeg, bool applySymmetry)
        {
            if (charGuid == 0UL || string.IsNullOrEmpty(boneName)) return;
            eulerDeg.x = Wrap180(eulerDeg.x);
            eulerDeg.y = Wrap180(eulerDeg.y);
            eulerDeg.z = Wrap180(eulerDeg.z);

            BonePoseDelta d = GetOrCreateBone(charGuid, boneName);
            d.DisplayEuler = eulerDeg;
            d.LocalDelta = Quaternion.Euler(eulerDeg);

            if (applySymmetry && SymmetryMode && vis != null)
            {
                string twin = GetMirrorBoneName(boneName);
                if (!string.IsNullOrEmpty(twin))
                    SyncMirrorBoneFromSource(charGuid, vis, boneName, twin);
            }
        }

        public static void SetHipsPosOffset(ulong charGuid, Vector3 offset)
        {
            if (charGuid == 0UL) return;
            BonePoseDelta d = GetOrCreateBone(charGuid, "Hips");
            d.LocalPosOffset = offset;
        }

        public static void ResetSingleBone(ulong charGuid, CharacterVisual vis, string boneName)
        {
            if (charGuid == 0UL || string.IsNullOrEmpty(boneName)) return;
            PushUndoSnapshot(charGuid);
            CharPoseRigState st = GetOrCreateState(charGuid);
            st.Bones.Remove(boneName);
            if (SymmetryMode)
            {
                string twin = GetMirrorBoneName(boneName);
                if (!string.IsNullOrEmpty(twin)) st.Bones.Remove(twin);
            }
            if (vis != null) RestoreVisualImmediately(vis.GetInstanceID());
        }

        public static void ResetCharacterPose(ulong charGuid, CharacterVisual vis)
        {
            if (charGuid == 0UL) return;
            PushUndoSnapshot(charGuid);
            CharPoseRigState st = GetOrCreateState(charGuid);
            st.Bones.Clear();
            st.LeftHand = new HandFingerState();
            st.RightHand = new HandFingerState();
            if (vis != null) RestoreVisualImmediately(vis.GetInstanceID());
        }

        // 一键进入标准静息站姿 (A/T-Pose)：锁定 19 个核心身体骨骼到官方静息姿态，彻底屏蔽原动画驼背/晃动，同时完整保留角色表情与眨眼！
        public static void ApplyCleanRestPose(ulong charGuid, CharacterVisual vis)
        {
            if (charGuid == 0UL || vis == null) return;
            RigRestCache rc = GetOrCacheRestPose(vis);
            if (rc == null || rc.LocalRots == null || rc.LocalRots.Count == 0) return;

            PushUndoSnapshot(charGuid);
            CharPoseRigState st = GetOrCreateState(charGuid);
            st.Bones.Clear();
            st.LeftHand = new HandFingerState();
            st.RightHand = new HandFingerState();

            for (int i = 0; i < RetargetBodyBones.Length; i++)
            {
                string bn = RetargetBodyBones[i];
                if (!rc.LocalRots.ContainsKey(bn)) continue;
                st.Bones[bn] = new BonePoseDelta
                {
                    LocalDelta = Quaternion.identity,
                    DisplayEuler = Vector3.zero,
                    LocalPosOffset = Vector3.zero,
                    UseRestBase = true
                };
            }
            RestoreVisualImmediately(vis.GetInstanceID());
            SetNotice(PhotoStudioI18n.T("rig_msg_tpose"));
        }

        public static void CopySide(ulong charGuid, CharacterVisual vis, bool leftToRight)
        {
            if (charGuid == 0UL || vis == null) return;
            PushUndoSnapshot(charGuid);
            CharPoseRigState st = GetOrCreateState(charGuid);

            string srcSuf = leftToRight ? ".L" : ".R";
            string dstSuf = leftToRight ? ".R" : ".L";

            List<string> srcKeys = new List<string>();
            foreach (var kv in st.Bones)
            {
                if (kv.Key.EndsWith(srcSuf, StringComparison.Ordinal))
                    srcKeys.Add(kv.Key);
            }

            // 清空目标侧旧偏移
            List<string> dstClear = new List<string>();
            foreach (var kv in st.Bones)
            {
                if (kv.Key.EndsWith(dstSuf, StringComparison.Ordinal))
                    dstClear.Add(kv.Key);
            }
            for (int i = 0; i < dstClear.Count; i++) st.Bones.Remove(dstClear[i]);

            for (int i = 0; i < srcKeys.Count; i++)
            {
                string sb = srcKeys[i];
                string db = sb.Substring(0, sb.Length - 2) + dstSuf;
                SyncMirrorBoneFromSource(charGuid, vis, sb, db);
            }

            if (leftToRight) st.RightHand = st.LeftHand.Clone();
            else st.LeftHand = st.RightHand.Clone();

            RestoreVisualImmediately(vis.GetInstanceID());
        }

        public static void FlipPoseLeftRight(ulong charGuid, CharacterVisual vis)
        {
            if (charGuid == 0UL || vis == null) return;
            PushUndoSnapshot(charGuid);
            CharPoseRigState orig = GetOrCreateState(charGuid).Clone();
            CharPoseRigState st = GetOrCreateState(charGuid);

            // 收集所有涉及的骨骼并做几何镜像交换
            Dictionary<string, BonePoseDelta> nextBones = new Dictionary<string, BonePoseDelta>();
            Quaternion charRot = vis.transform.rotation;
            Quaternion invCharRot = Quaternion.Inverse(charRot);

            foreach (var kv in orig.Bones)
            {
                if (kv.Value == null || kv.Value.IsIdentity()) continue;
                string bn = kv.Key;
                string target = GetMirrorBoneName(bn);
                if (string.IsNullOrEmpty(target)) target = bn; // 中轴骨骼（头/胸/腰/骨盆）自身镜像

                Quaternion mirroredLocal;
                if (ComputeMirroredLocalDelta(vis, bn, target, kv.Value.LocalDelta, charRot, invCharRot, out mirroredLocal))
                {
                    BonePoseDelta nd = new BonePoseDelta
                    {
                        LocalDelta = mirroredLocal,
                        DisplayEuler = WrapEuler180(mirroredLocal.eulerAngles),
                        LocalPosOffset = new Vector3(-kv.Value.LocalPosOffset.x, kv.Value.LocalPosOffset.y, kv.Value.LocalPosOffset.z),
                        UseRestBase = kv.Value.UseRestBase
                    };
                    nextBones[target] = nd;
                }
            }

            st.Bones.Clear();
            foreach (var kv in nextBones) st.Bones[kv.Key] = kv.Value;

            HandFingerState tmpL = orig.LeftHand.Clone();
            st.LeftHand = orig.RightHand.Clone();
            st.RightHand = tmpL;

            RestoreVisualImmediately(vis.GetInstanceID());
        }

        private static string GetMirrorBoneName(string boneName)
        {
            if (string.IsNullOrEmpty(boneName)) return null;
            if (boneName.EndsWith(".L", StringComparison.Ordinal))
                return boneName.Substring(0, boneName.Length - 2) + ".R";
            if (boneName.EndsWith(".R", StringComparison.Ordinal))
                return boneName.Substring(0, boneName.Length - 2) + ".L";
            return null;
        }

        private static void SyncMirrorBoneFromSource(ulong charGuid, CharacterVisual vis, string srcBone, string dstBone)
        {
            BonePoseDelta src = TryGetBone(charGuid, srcBone);
            if (src == null || src.IsIdentity())
            {
                GetOrCreateState(charGuid).Bones.Remove(dstBone);
                return;
            }
            Quaternion charRot = vis.transform.rotation;
            Quaternion invCharRot = Quaternion.Inverse(charRot);
            Quaternion mirrored;
            if (ComputeMirroredLocalDelta(vis, srcBone, dstBone, src.LocalDelta, charRot, invCharRot, out mirrored))
            {
                BonePoseDelta dst = GetOrCreateBone(charGuid, dstBone);
                dst.LocalDelta = mirrored;
                dst.DisplayEuler = WrapEuler180(mirrored.eulerAngles);
                dst.UseRestBase = src.UseRestBase;
            }
        }

        // 通过角色根坐标系 YZ 平面反射公式 Mirror(qx, qy, qz, qw) = (qx, -qy, -qz, qw) 实现不依赖 Blender 骨骼滚转角的绝对精确镜像！
        private static bool ComputeMirroredLocalDelta(CharacterVisual vis, string srcBone, string dstBone,
            Quaternion srcLocalDelta, Quaternion charRot, Quaternion invCharRot, out Quaternion dstLocalDelta)
        {
            dstLocalDelta = Quaternion.identity;
            if (vis == null || vis.BoneTransformByName == null) return false;
            Transform srcTr = GetBone(vis.BoneTransformByName, srcBone);
            Transform dstTr = GetBone(vis.BoneTransformByName, dstBone);
            if (srcTr == null || dstTr == null) return false;

            Quaternion srcBaseLocal = GetCurrentBaseLocalRot(vis.GetInstanceID(), srcBone, srcTr);
            Quaternion dstBaseLocal = GetCurrentBaseLocalRot(vis.GetInstanceID(), dstBone, dstTr);
            Quaternion srcParentW = srcTr.parent != null ? srcTr.parent.rotation : charRot;
            Quaternion dstParentW = dstTr.parent != null ? dstTr.parent.rotation : charRot;

            Quaternion srcBaseW = srcParentW * srcBaseLocal;
            Quaternion srcCurW = srcBaseW * srcLocalDelta;
            Quaternion worldDelta = srcCurW * Quaternion.Inverse(srcBaseW);

            // 转换至角色根空间 -> YZ 平面对称反射 -> 转回世界空间 -> 转入目标骨骼局部增量
            Quaternion charDelta = invCharRot * worldDelta * charRot;
            Quaternion mirroredCharDelta = new Quaternion(charDelta.x, -charDelta.y, -charDelta.z, charDelta.w);
            Quaternion mirroredWorldDelta = charRot * mirroredCharDelta * invCharRot;

            Quaternion dstBaseW = dstParentW * dstBaseLocal;
            Quaternion dstNewW = mirroredWorldDelta * dstBaseW;
            Quaternion dstNewLocal = Quaternion.Inverse(dstParentW) * dstNewW;
            dstLocalDelta = NormalizeQuat(Quaternion.Inverse(dstBaseLocal) * dstNewLocal);
            return true;
        }

        // ==================== CSP 风格倒三角手势控制器 + 锁指 + 四种握拳样式 ====================

        public static void ApplyHandTriangle(ulong charGuid, CharacterVisual vis, int sideMode, float wClosed, float wOpen, float wFist, float triU, float triV, int gripStyle)
        {
            if (charGuid == 0UL || vis == null) return;

            // 顶点 A = 左上并掌(直且紧贴合拢), 顶点 B = 右上张掌(直且大幅张开), 顶点 C = 底部握拳(按 4 种握持风格)
            float[] curlA = new float[] { 2f, -4f, -4f, -4f, -4f };
            float spreadA = -7f;
            float[] curlB = new float[] { -10f, -8f, -6f, -6f, -8f };
            float spreadB = 24f;

            float[] curlC;
            float spreadC;
            switch (gripStyle)
            {
                case 1: // 握持（持物/空心 C 握：适合拿杯子、拉衣领、握话筒）
                    curlC = new float[] { 24f, 74f, 80f, 84f, 86f };
                    spreadC = 1f;
                    break;
                case 2: // 捏指（轻捏：适合扶眼镜、挑下巴、轻捏衣角）
                    curlC = new float[] { 48f, 64f, 38f, 26f, 18f };
                    spreadC = 8f;
                    break;
                case 3: // 抓握（弧形轻捧：适合抚脸、搭肩、搂腰、撩发）
                    curlC = new float[] { 32f, 50f, 54f, 58f, 60f };
                    spreadC = 6f;
                    break;
                default: // 0 = 标准包拇指实心拳（食指微松让出层次，中/环/小指依次渐紧，大拇指前抬横扣在食/中指中节外侧！）
                    curlC = new float[] { 62f, 84f, 90f, 94f, 96f };
                    spreadC = -4.5f;
                    break;
            }

            CharPoseRigState st = GetOrCreateState(charGuid);
            for (int side = 0; side < 2; side++)
            {
                bool isLeft = (side == 0);
                if (sideMode == 0 && !isLeft) continue;
                if (sideMode == 1 && isLeft) continue;

                HandFingerState hs = isLeft ? st.LeftHand : st.RightHand;
                hs.TriU = Mathf.Clamp01(triU);
                hs.TriV = Mathf.Clamp01(triV);
                hs.GripStyle = Mathf.Clamp(gripStyle, 0, 3);
                for (int f = 0; f < 5; f++)
                {
                    if (!hs.Locked[f])
                        hs.Curls[f] = wClosed * curlA[f] + wOpen * curlB[f] + wFist * curlC[f];
                }
                hs.Spread = wClosed * spreadA + wOpen * spreadB + wFist * spreadC;
                RebuildHandFingerDeltas(charGuid, vis, isLeft);
            }
        }

        // gestureIdx: 0=重置默认, 1=自然放松, 2=握拳, 3=张开, 4=剪刀手, 5=食指指
        public static void ApplyHandGesture(ulong charGuid, CharacterVisual vis, int sideMode, int gestureIdx)
        {
            if (charGuid == 0UL || vis == null) return;
            PushUndoSnapshot(charGuid);

            float[] curls;
            float spread;
            switch (gestureIdx)
            {
                case 1: // 自然放松
                    curls = new float[] { 18f, 22f, 30f, 38f, 44f };
                    spread = 4f;
                    break;
                case 2: // 握拳
                    curls = new float[] { 62f, 88f, 92f, 95f, 95f };
                    spread = -4f;
                    break;
                case 3: // 五指张开
                    curls = new float[] { -12f, -8f, -6f, -6f, -8f };
                    spread = 20f;
                    break;
                case 4: // 剪刀手 ✌️
                    curls = new float[] { 58f, -6f, -6f, 88f, 90f };
                    spread = 16f;
                    break;
                case 5: // 食指指 ☝️
                    curls = new float[] { 52f, -6f, 86f, 90f, 92f };
                    spread = 2f;
                    break;
                default: // 0 = 重置默认
                    curls = new float[] { 0f, 0f, 0f, 0f, 0f };
                    spread = 0f;
                    break;
            }

            CharPoseRigState st = GetOrCreateState(charGuid);
            if (sideMode == 0 || sideMode == 2)
            {
                for (int i = 0; i < 5; i++) st.LeftHand.Curls[i] = curls[i];
                st.LeftHand.Spread = spread;
                RebuildHandFingerDeltas(charGuid, vis, true);
            }
            if (sideMode == 1 || sideMode == 2)
            {
                for (int i = 0; i < 5; i++) st.RightHand.Curls[i] = curls[i];
                st.RightHand.Spread = spread;
                RebuildHandFingerDeltas(charGuid, vis, false);
            }
        }

        public static void RebuildHandFingerDeltas(ulong charGuid, CharacterVisual vis, bool isLeft)
        {
            if (charGuid == 0UL || vis == null || vis.BoneTransformByName == null) return;
            CharPoseRigState st = GetOrCreateState(charGuid);
            HandFingerState hs = isLeft ? st.LeftHand : st.RightHand;
            string suf = isLeft ? ".L" : ".R";

            bool allZero = Mathf.Abs(hs.Spread) < 0.05f;
            for (int f = 0; f < 5; f++)
            {
                if (Mathf.Abs(hs.Curls[f]) > 0.05f) { allZero = false; break; }
            }

            if (allZero)
            {
                for (int f = 0; f < 5; f++)
                {
                    for (int s = 1; s <= 3; s++)
                        st.Bones.Remove(FingerPrefixes[f] + s.ToString(CultureInfo.InvariantCulture) + suf);
                }
                RestoreVisualImmediately(vis.GetInstanceID());
                return;
            }

            var map = vis.BoneTransformByName;
            Transform handTr = GetBone(map, "Hand" + suf);
            Transform idx1 = GetBone(map, "Index1" + suf);
            Transform mid1 = GetBone(map, "Middle1" + suf);
            Transform pnk1 = GetBone(map, "Pinky1" + suf);
            if (handTr == null || idx1 == null || mid1 == null || pnk1 == null) return;

            // 先还原该手全部手指到基态再重新计算局部旋转，反复拖动滑块或切换张合零漂移
            RestoreFingerBonesImmediately(vis.GetInstanceID(), suf);

            // 通过手掌三角几何自动解算「手指向前方向 fDir」「食指→小指横向 across」「掌心法向 palmIn」「真实内弯轴 curlAxis」
            Vector3 fDir = (mid1.position - handTr.position);
            if (fDir.sqrMagnitude < 0.00001f) fDir = handTr.up;
            fDir.Normalize();

            Vector3 across = (pnk1.position - idx1.position);
            if (across.sqrMagnitude < 0.00001f) across = handTr.right;
            across.Normalize();

            // Unity 左手坐标系验证：左手 Cross(fDir, across) 指向掌心内侧，右手取反指向掌心内侧
            Vector3 palmIn = isLeft ? Vector3.Cross(fDir, across) : Vector3.Cross(across, fDir);
            if (palmIn.sqrMagnitude < 0.00001f) palmIn = -handTr.forward;
            palmIn.Normalize();

            // 正交化食指->小指横轴，确保 (across, fDir, palmIn) 构成标准掌面正交基
            Vector3 acrossOrtho = isLeft ? Vector3.Cross(palmIn, fDir) : Vector3.Cross(fDir, palmIn);
            if (acrossOrtho.sqrMagnitude > 0.00001f) across = acrossOrtho.normalized;

            Vector3 curlAxisW = Vector3.Cross(fDir, palmIn);
            if (curlAxisW.sqrMagnitude < 0.00001f) curlAxisW = across;
            curlAxisW.Normalize();

            // 剪刀手/张开时的五指展开系数（对齐 CSP 视频：张掌时大拇指外展更舒展，并掌时紧密贴合食指）
            float[] spreadWeights = new float[] { -1.55f, -0.72f, 0.0f, 0.55f, 1.08f };
            float[] segWeights = new float[] { 0.90f, 1.02f, 0.72f }; // 四指 1/2/3 指节：根节收得更实给拇指留出外包空间，中节紧扣、末节防穿掌
            // 解剖级大拇指外包层次：Thumb1 先前抬越过食指厚度 -> Thumb2 沿食/中指外表面横压 -> Thumb3 轻贴中指不往里扎穿模！
            float[] thumbSegWeights = new float[] { 0.58f, 0.52f, 0.28f };
            // 解剖向心汇聚：四指卷曲时指尖自然朝掌心（舟骨方向）收拢，彻底杜绝无名指/小指往手掌外侧撇出！
            float[] inwardCurlBias = new float[] { 0f, -0.06f, 0.02f, 0.13f, 0.24f };
            float[] fistConvergeDeg = new float[] { 0f, 3.5f, 0.0f, -6.5f, -13.0f };

            Transform t1 = GetBone(map, "Thumb1" + suf);
            Transform t2 = GetBone(map, "Thumb2" + suf);
            Transform t3 = GetBone(map, "Thumb3" + suf);

            RigRestCache restCache = GetOrCacheRestPose(vis);
            Dictionary<string, Quaternion> restPose = restCache != null ? restCache.LocalRots : null;

            int visId = vis.GetInstanceID();
            List<KeyValuePair<Transform, Quaternion>> tempRestores = new List<KeyValuePair<Transform, Quaternion>>(15);

            // 先统一把该手 15 节指骨归位到 AssetRig 静态平掌基准（UseRestBase），彻底避免在原动画弯手上二次叠加变形！
            for (int f = 0; f < 5; f++)
            {
                for (int seg = 1; seg <= 3; seg++)
                {
                    string bn = FingerPrefixes[f] + seg.ToString(CultureInfo.InvariantCulture) + suf;
                    Transform fTr = GetBone(map, bn);
                    if (fTr == null) continue;
                    tempRestores.Add(new KeyValuePair<Transform, Quaternion>(fTr, fTr.localRotation));
                    Quaternion restRot;
                    if (restPose != null && restPose.TryGetValue(bn, out restRot))
                        fTr.localRotation = restRot;
                    else
                        fTr.localRotation = GetCurrentBaseLocalRot(visId, bn, fTr);
                }
            }

            for (int f = 0; f < 5; f++)
            {
                float curlDeg = hs.Curls[f];
                // 已弯曲的手指（如剪刀手里收起的无名指/小指、抓握里的四指）自动衰减外张幅度，并叠加自然向心收拢，防止小指歪撇！
                float spreadAtten = (f == 0) ? 1f : (1f - Mathf.Clamp01((curlDeg - 15f) / 50f));
                float curlRatio = (f == 0) ? 0f : Mathf.Clamp01((curlDeg - 20f) / 60f);
                float baseSpread = (hs.Spread * spreadWeights[f] * spreadAtten + fistConvergeDeg[f] * curlRatio);
                float spreadDeg = baseSpread * (isLeft ? 1f : -1f);

                // 为每根手指计算带向心微偏的独立弯曲轴（使卷曲的指尖精准朝向掌心，小指不再甩出手掌边缘）
                Vector3 fingerCurlAxisW = curlAxisW;
                if (f >= 1)
                {
                    Vector3 fRefDir = (fDir + across * inwardCurlBias[f]).normalized;
                    Vector3 ax = Vector3.Cross(fRefDir, palmIn);
                    if (ax.sqrMagnitude > 0.0001f) fingerCurlAxisW = ax.normalized;
                }

                for (int seg = 1; seg <= 3; seg++)
                {
                    string bn = FingerPrefixes[f] + seg.ToString(CultureInfo.InvariantCulture) + suf;
                    Transform fTr = GetBone(map, bn);
                    if (fTr == null) continue;

                    Quaternion restRot = Quaternion.identity;
                    bool hasRest = (restPose != null && restPose.TryGetValue(bn, out restRot));
                    Quaternion baseLocal = hasRest ? restRot : GetCurrentBaseLocalRot(visId, bn, fTr);
                    fTr.localRotation = baseLocal;

                    float segCurl = curlDeg * ((f == 0) ? thumbSegWeights[seg - 1] : segWeights[seg - 1]);
                    Vector3 axisW;
                    if (f == 0)
                    {
                        // 解剖握拳外包防穿模（第一层最表面）：
                        // 1) Thumb1(CMC) 先朝掌心前方 (+palmIn) 抬出食指厚度，绝不抄近道埋进食指里；
                        // 2) Thumb2(MCP) 保持在拳面外侧 (+palmIn) 横跨食指与中指中节；
                        // 3) Thumb3(IP) 仅微弯平贴中指外侧，绝不往掌心深处 (-palmIn) 扎穿食指！
                        Vector3 thDir;
                        Vector3 thTgt;
                        if (seg == 1)
                        {
                            thDir = (t2 != null && (t2.position - fTr.position).sqrMagnitude > 0.000001f)
                                ? (t2.position - fTr.position).normalized
                                : (fDir - across * 0.5f).normalized;
                            thTgt = (palmIn * 0.82f + fDir * 0.48f + across * 0.30f).normalized;
                        }
                        else if (seg == 2)
                        {
                            thDir = (t3 != null && (t3.position - fTr.position).sqrMagnitude > 0.000001f)
                                ? (t3.position - fTr.position).normalized
                                : ((t1 != null && (fTr.position - t1.position).sqrMagnitude > 0.000001f)
                                    ? (fTr.position - t1.position).normalized
                                    : (fDir - across * 0.3f).normalized);
                            thTgt = (across * 0.88f + palmIn * 0.38f + fDir * 0.26f).normalized;
                        }
                        else
                        {
                            thDir = (fTr.childCount > 0 && (fTr.GetChild(0).position - fTr.position).sqrMagnitude > 0.000001f)
                                ? (fTr.GetChild(0).position - fTr.position).normalized
                                : ((t2 != null && (fTr.position - t2.position).sqrMagnitude > 0.000001f)
                                    ? (fTr.position - t2.position).normalized
                                    : across);
                            thTgt = (across * 0.94f + palmIn * 0.16f - fDir * 0.12f).normalized;
                        }
                        axisW = Vector3.Cross(thDir, thTgt);
                        if (axisW.sqrMagnitude < 0.0001f) axisW = isLeft ? palmIn : -palmIn;
                        axisW.Normalize();
                    }
                    else
                    {
                        axisW = fingerCurlAxisW;
                    }

                    // 反射不变局部增量：即使右手指骨带镜像负缩放也 100% 精确不反折！
                    Quaternion localDelta = ComputeLocalAxisAngleDelta(fTr, axisW, segCurl);
                    if (seg == 1 && Mathf.Abs(spreadDeg) > 0.05f)
                    {
                        float effSpread = (f == 0) ? (spreadDeg * 0.85f) : spreadDeg;
                        Quaternion spreadLocal = ComputeLocalAxisAngleDelta(fTr, palmIn, effSpread);
                        localDelta = NormalizeQuat(spreadLocal * localDelta);
                    }

                    // 临时写入使下节拇指 (seg=2/3) 能沿真实旋转后的骨向继续精准贴合拳面
                    fTr.localRotation = NormalizeQuat(baseLocal * localDelta);

                    BonePoseDelta d = GetOrCreateBone(charGuid, bn);
                    d.LocalDelta = localDelta;
                    d.DisplayEuler = WrapEuler180(localDelta.eulerAngles);
                    d.UseRestBase = hasRest;
                }
            }

            // 还原临时改动，交由 LateUpdate 零累乘管线统一应用
            for (int i = tempRestores.Count - 1; i >= 0; i--)
            {
                if (tempRestores[i].Key != null)
                    tempRestores[i].Key.localRotation = tempRestores[i].Value;
            }
        }

        private static Quaternion ComputeLocalAxisAngleDelta(Transform tr, Vector3 axisW, float deg)
        {
            if (tr == null || Mathf.Abs(deg) < 0.001f || axisW.sqrMagnitude < 0.00001f)
                return Quaternion.identity;
            axisW.Normalize();
            Vector3 refV = Mathf.Abs(axisW.y) < 0.9f ? Vector3.up : Vector3.right;
            Vector3 e1W = Vector3.Cross(axisW, refV);
            if (e1W.sqrMagnitude < 0.00001f) return Quaternion.identity;
            e1W.Normalize();
            Vector3 e2W = Quaternion.AngleAxis(deg, axisW) * e1W;

            Vector3 fromL = WorldToBonePreScale(tr, e1W);
            Vector3 toL = WorldToBonePreScale(tr, e2W);
            if (fromL.sqrMagnitude < 0.00001f || toL.sqrMagnitude < 0.00001f)
                return Quaternion.identity;
            return NormalizeQuat(Quaternion.FromToRotation(fromL.normalized, toL.normalized));
        }

        // ==================== 每帧零累乘骨骼应用与还原 ====================

        public static void BeginFrameRestore()
        {
            if (SavedBones.Count == 0) return;
            foreach (var vkv in SavedBones)
            {
                Dictionary<string, BoneBackupRec> recs = vkv.Value;
                if (recs == null) continue;
                foreach (var bkv in recs)
                {
                    BoneBackupRec rec = bkv.Value;
                    if (rec == null || !rec.Active || rec.Tr == null) continue;
                    if (Quaternion.Angle(rec.Tr.localRotation, rec.FinalRot) < 2.0f)
                        rec.Tr.localRotation = rec.BaseRot;
                    if (rec.PosActive && (rec.Tr.localPosition - rec.FinalPos).sqrMagnitude < 0.0004f)
                        rec.Tr.localPosition = rec.BasePos;
                    rec.Active = false;
                    rec.PosActive = false;
                }
            }
        }

        private static void RestoreFingerBonesImmediately(int visId, string suf)
        {
            Dictionary<string, BoneBackupRec> recs;
            if (!SavedBones.TryGetValue(visId, out recs) || recs == null) return;
            for (int f = 0; f < 5; f++)
            {
                for (int s = 1; s <= 3; s++)
                {
                    string bn = FingerPrefixes[f] + s.ToString(CultureInfo.InvariantCulture) + suf;
                    BoneBackupRec rec;
                    if (recs.TryGetValue(bn, out rec) && rec != null && rec.Active && rec.Tr != null)
                    {
                        rec.Tr.localRotation = rec.BaseRot;
                        rec.Active = false;
                    }
                }
            }
        }

        public static void RestoreVisualImmediately(int visId)
        {
            Dictionary<string, BoneBackupRec> recs;
            if (!SavedBones.TryGetValue(visId, out recs) || recs == null) return;
            foreach (var bkv in recs)
            {
                BoneBackupRec rec = bkv.Value;
                if (rec == null || !rec.Active || rec.Tr == null) continue;
                rec.Tr.localRotation = rec.BaseRot;
                if (rec.PosActive) rec.Tr.localPosition = rec.BasePos;
                rec.Active = false;
                rec.PosActive = false;
            }
        }

        public static void RestoreAllImmediately()
        {
            foreach (var vkv in SavedBones)
            {
                Dictionary<string, BoneBackupRec> recs = vkv.Value;
                if (recs == null) continue;
                foreach (var bkv in recs)
                {
                    BoneBackupRec rec = bkv.Value;
                    if (rec == null || !rec.Active || rec.Tr == null) continue;
                    rec.Tr.localRotation = rec.BaseRot;
                    if (rec.PosActive) rec.Tr.localPosition = rec.BasePos;
                    rec.Active = false;
                    rec.PosActive = false;
                }
            }
            SavedBones.Clear();
        }

        public static void ClearAllCharacters()
        {
            CancelDrag();
            RestoreAllImmediately();
            StatesByChar.Clear();
            UndoByChar.Clear();
            RedoByChar.Clear();
            LastError = "";
        }

        public static void ApplyAllInPhotoMode()
        {
            if (!PhotoStudioPlugin.InPhotoMode || StatesByChar.Count == 0) return;
            try
            {
                CharacterManager cm = CharacterManager.Instance;
                if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;

                foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
                {
                    CharacterVisual vis = kv.Value;
                    if (vis == null || !vis.gameObject.activeInHierarchy) continue;
                    ulong g = kv.Key != 0UL ? kv.Key : vis.CharacterGUID;
                    if (g == 0UL) continue;

                    CharPoseRigState st;
                    if (!StatesByChar.TryGetValue(g, out st) || st == null || st.Bones.Count == 0) continue;

                    var map = vis.BoneTransformByName;
                    if (map == null || map.Count == 0) continue;

                    int visId = vis.GetInstanceID();
                    Dictionary<string, BoneBackupRec> recs;
                    if (!SavedBones.TryGetValue(visId, out recs) || recs == null)
                    {
                        recs = new Dictionary<string, BoneBackupRec>();
                        SavedBones[visId] = recs;
                    }

                    RigRestCache rc = GetOrCacheRestPose(vis);
                    Dictionary<string, Quaternion> restPose = rc != null ? rc.LocalRots : null;

                    bool smoothNow = st.LiveSmoothActive && (Time.unscaledTime < st.LiveSmoothUntil);
                    if (!smoothNow && st.LiveSmoothActive)
                    {
                        st.LiveSmoothActive = false;
                        st.SmoothedDeltas.Clear();
                    }
                    float dt = Mathf.Clamp(Time.unscaledDeltaTime, 0.001f, 0.08f);
                    float kBody = 1f - Mathf.Exp(-19f * dt);
                    float kFinger = 1f - Mathf.Exp(-26f * dt);

                    // 施加全部关节增量（支持 UseRestBase 直接以静态 T/A-Pose 为基准，免疫未暂停待机动画的呼吸/低头漂移！）
                    foreach (var bkv in st.Bones)
                    {
                        BonePoseDelta d = bkv.Value;
                        if (d == null || d.IsIdentity()) continue;

                        Transform tr = GetBone(map, bkv.Key);
                        if (tr == null) continue;

                        BoneBackupRec rec;
                        if (!recs.TryGetValue(bkv.Key, out rec) || rec == null || rec.Tr != tr)
                        {
                            rec = new BoneBackupRec { Tr = tr };
                            recs[bkv.Key] = rec;
                        }

                        rec.BaseRot = tr.localRotation;
                        Quaternion effBase = rec.BaseRot;
                        Quaternion restRot;
                        if (d.UseRestBase && restPose != null && restPose.TryGetValue(bkv.Key, out restRot))
                            effBase = restRot;
                        rec.EffectiveBaseRot = effBase;

                        Quaternion applyDelta = d.LocalDelta;
                        if (smoothNow)
                        {
                            Quaternion prevQ;
                            if (!st.SmoothedDeltas.TryGetValue(bkv.Key, out prevQ))
                                prevQ = d.LocalDelta;
                            else
                                prevQ = Quaternion.Slerp(prevQ, d.LocalDelta, IsFingerBone(bkv.Key) ? kFinger : kBody);
                            st.SmoothedDeltas[bkv.Key] = prevQ;
                            applyDelta = prevQ;
                        }
                        tr.localRotation = NormalizeQuat(effBase * applyDelta);
                        rec.FinalRot = tr.localRotation;
                        rec.Active = true;

                        if (d.LocalPosOffset.sqrMagnitude > 0.00000025f)
                        {
                            rec.BasePos = tr.localPosition;
                            // Hips 偏移以角色根坐标系施加，直观对应「左右/上下/前后」
                            Vector3 worldOff = vis.transform.TransformDirection(d.LocalPosOffset);
                            Vector3 localOff = tr.parent != null ? tr.parent.InverseTransformDirection(worldOff) : worldOff;
                            tr.localPosition = rec.BasePos + localOff;
                            rec.FinalPos = tr.localPosition;
                            rec.PosActive = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }

        private static Quaternion GetCurrentBaseLocalRot(int visId, string boneName, Transform tr)
        {
            Dictionary<string, BoneBackupRec> recs;
            BoneBackupRec rec;
            if (SavedBones.TryGetValue(visId, out recs) && recs != null && recs.TryGetValue(boneName, out rec)
                && rec != null && rec.Tr == tr && rec.Active)
                return rec.EffectiveBaseRot;
            return tr.localRotation;
        }

        private static Transform GetBone(Dictionary<string, BoneTransform> map, string name)
        {
            BoneTransform bt;
            if (map != null && map.TryGetValue(name, out bt) && bt != null) return bt.Transform;
            return null;
        }

        // ==================== CSP 风格 3D 骨架、紫色 IK 抓拖球、身体块高亮、手指节点与三色旋转环 ====================

        public static void DrawAndHandle3DRig(Camera cam, ulong charGuid, CharacterVisual vis,
            Texture2D whiteTex, Texture2D dotTex, GUIStyle badgeStyle, Rect panelRect)
        {
            if (cam == null || vis == null || charGuid == 0UL || vis.BoneTransformByName == null)
            {
                CancelDrag();
                return;
            }
            Event e = Event.current;
            if (e == null) return;

            var map = vis.BoneTransformByName;
            int visId = vis.GetInstanceID();
            bool pointerInPanel = panelRect.Contains(e.mousePosition);
            if ((_dragRingAxis >= 0 && _dragCharGuid != charGuid) || (_ikActive != null && _ikCharGuid != charGuid))
                CancelDrag();

            bool anyDragging = (_dragRingAxis >= 0) || (_ikActive != null);

            // 1A) 处理正在拖拽中的 3D 旋转环
            if (_dragRingAxis >= 0 && _dragCharGuid == charGuid && !string.IsNullOrEmpty(_dragBoneName))
            {
                if (e.type == EventType.MouseDrag && e.button == 0)
                {
                    float px = Vector2.Dot(e.mousePosition - _dragStartMouse, _dragTangentScreen);
                    bool fine = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                    float degPerPx = fine ? 0.22f : 0.72f;
                    _dragDeltaDeg = px * degPerPx;

                    Quaternion newWorld = Quaternion.AngleAxis(_dragDeltaDeg, _dragAxisWorld) * _dragStartWorldRot;
                    Quaternion newLocal = Quaternion.Inverse(_dragParentWorldRot) * newWorld;
                    Quaternion newDelta = NormalizeQuat(Quaternion.Inverse(_dragBaseLocalRot) * newLocal);

                    BonePoseDelta bd = GetOrCreateBone(charGuid, _dragBoneName);
                    bd.LocalDelta = newDelta;
                    bd.DisplayEuler = WrapEuler180(newDelta.eulerAngles);

                    if (SymmetryMode)
                    {
                        string twin = GetMirrorBoneName(_dragBoneName);
                        if (!string.IsNullOrEmpty(twin))
                            SyncMirrorBoneFromSource(charGuid, vis, _dragBoneName, twin);
                    }
                    e.Use();
                }
                else if (e.type == EventType.MouseUp || !Input.GetMouseButton(0))
                {
                    CancelDrag();
                    if (e.type == EventType.MouseUp) e.Use();
                }
            }
            // 1B) 处理 CSP 紫色 IK 球抓拖（单击 <4px 选关节，拖动 >=4px 实时联动 IK 弯肘/弯膝/挪重心/转头！）
            else if (_ikActive != null && _ikCharGuid == charGuid)
            {
                if (e.type == EventType.MouseDrag && e.button == 0)
                {
                    if (!_ikDragStarted && Vector2.Distance(e.mousePosition, _ikStartMouse) >= 4f)
                    {
                        _ikDragStarted = true;
                        PushUndoSnapshot(charGuid);
                    }

                    if (_ikDragStarted)
                    {
                        ApplyActiveIkDrag(cam, charGuid, vis, e.mousePosition);
                    }
                    e.Use();
                }
                else if (e.type == EventType.MouseUp || !Input.GetMouseButton(0))
                {
                    string clickedBone = (!_ikDragStarted && _ikActive != null) ? _ikActive.Bone : null;
                    CancelDrag();
                    if (!string.IsNullOrEmpty(clickedBone)) SelectBone(clickedBone);
                    if (e.type == EventType.MouseUp) e.Use();
                }
            }

            anyDragging = (_dragRingAxis >= 0) || (_ikActive != null);

            // 2) 投影全部 21 个身体核心关节到屏幕
            Vector2[] nodeGui = new Vector2[Joints.Length];
            bool[] nodeVis = new bool[Joints.Length];
            Dictionary<string, int> idxByBone = new Dictionary<string, int>(Joints.Length);

            int hoveredJoint = -1;
            float bestJointDist = 15f;

            for (int i = 0; i < Joints.Length; i++)
            {
                idxByBone[Joints[i].Bone] = i;
                Transform tr = GetBone(map, Joints[i].Bone);
                if (tr == null) continue;
                Vector3 sp = cam.WorldToScreenPoint(tr.position);
                if (sp.z <= 0.08f) continue;
                Vector2 g = new Vector2(sp.x, Screen.height - sp.y);
                nodeGui[i] = g;
                nodeVis[i] = true;

                if (!pointerInPanel && !anyDragging)
                {
                    bool isIk = IkByBone.ContainsKey(Joints[i].Bone);
                    float hitR = isIk ? 15f : 12f;
                    float d = Vector2.Distance(e.mousePosition, g);
                    if (d <= hitR && d < bestJointDist)
                    {
                        bestJointDist = d;
                        hoveredJoint = i;
                    }
                }
            }

            // 2B) 投影全 30 节手指节点（严格遵循「手指节点」开关，关闭时彻底隐藏！）
            bool drawFingers = ShowFingerNodes;
            Vector2[] fingerGui = null;
            bool[] fingerVis = null;
            int hoveredFinger = -1;
            float bestFingerDist = 9.5f;
            if (drawFingers)
            {
                fingerGui = new Vector2[FingerNodes.Length];
                fingerVis = new bool[FingerNodes.Length];
                for (int i = 0; i < FingerNodes.Length; i++)
                {
                    Transform ftr = GetBone(map, FingerNodes[i].Bone);
                    if (ftr == null) continue;
                    Vector3 sp = cam.WorldToScreenPoint(ftr.position);
                    if (sp.z <= 0.05f) continue;
                    Vector2 g = new Vector2(sp.x, Screen.height - sp.y);
                    fingerGui[i] = g;
                    fingerVis[i] = true;

                    if (!pointerInPanel && !anyDragging)
                    {
                        float d = Vector2.Distance(e.mousePosition, g);
                        if (d < bestFingerDist)
                        {
                            bestFingerDist = d;
                            hoveredFinger = i;
                        }
                    }
                }
            }

            // 2C) 检测鼠标是否悬停在某段身体块（大臂/小臂/腰腹/胸/腿）上，支持 CSP 风格直接点击身体块选关节
            int hoveredSegment = -1;
            float bestSegDist = 13f;
            if (!pointerInPanel && !anyDragging && hoveredJoint < 0 && hoveredFinger < 0)
            {
                for (int i = 0; i < BodySegments.Length; i++)
                {
                    int si, ei;
                    if (!idxByBone.TryGetValue(BodySegments[i].StartBone, out si) || !nodeVis[si]) continue;
                    if (!idxByBone.TryGetValue(BodySegments[i].EndBone, out ei) || !nodeVis[ei]) continue;
                    float d = DistPointToSegment(e.mousePosition, nodeGui[si], nodeGui[ei]);
                    if (d < bestSegDist)
                    {
                        bestSegDist = d;
                        hoveredSegment = i;
                    }
                }
            }

            // 3) 计算选中关节（手指节点关闭时不绘制指骨旋转环）
            Transform selTr = (!drawFingers && IsFingerBone(SelectedBone)) ? null : GetBone(map, SelectedBone);
            JointDef selDef = GetJointDef(SelectedBone);
            bool selIsFinger = IsFingerBone(SelectedBone);
            bool hasSelRing = false;
            Vector3 selWorldPos = Vector3.zero;
            float ringWorldRadius = 0.14f;
            Vector3[] ringAxes = new Vector3[3];
            const int Segs = 36;
            Vector2[,] ringPts = new Vector2[3, Segs + 1];
            bool[,] ringFront = new bool[3, Segs + 1];
            Vector3[,] ringWorldPts = new Vector3[3, Segs + 1];

            int hoveredRing = -1;
            float bestRingDist = 11f;
            Vector3 bestHitWorld = Vector3.zero;

            if (selTr != null)
            {
                selWorldPos = selTr.position;
                Vector3 spC = cam.WorldToScreenPoint(selWorldPos);
                if (spC.z > 0.05f)
                {
                    hasSelRing = true;
                    float camDist = Vector3.Distance(cam.transform.position, selWorldPos);
                    if (selIsFinger)
                    {
                        ringWorldRadius = Mathf.Clamp(camDist * 0.040f, 0.018f, 0.065f);
                    }
                    else
                    {
                        float scale = selDef != null ? selDef.RingScale : 0.90f;
                        ringWorldRadius = Mathf.Clamp(camDist * 0.085f * scale, 0.045f, 0.28f);
                    }

                    if (RingSpaceMode == 1)
                    {
                        ringAxes[0] = vis.transform.right;
                        ringAxes[1] = vis.transform.up;
                        ringAxes[2] = vis.transform.forward;
                    }
                    else
                    {
                        ringAxes[0] = selTr.right;
                        ringAxes[1] = selTr.up;
                        ringAxes[2] = selTr.forward;
                    }

                    Vector3 toCam = (cam.transform.position - selWorldPos).normalized;

                    for (int a = 0; a < 3; a++)
                    {
                        Vector3 axis = ringAxes[a].normalized;
                        Vector3 refV = Mathf.Abs(Vector3.Dot(axis, Vector3.up)) > 0.92f ? Vector3.right : Vector3.up;
                        Vector3 u = Vector3.Cross(axis, refV).normalized;
                        Vector3 v = Vector3.Cross(axis, u).normalized;

                        for (int s = 0; s <= Segs; s++)
                        {
                            float ang = (s / (float)Segs) * Mathf.PI * 2f;
                            Vector3 radial = u * Mathf.Cos(ang) + v * Mathf.Sin(ang);
                            Vector3 wp = selWorldPos + radial * ringWorldRadius;
                            ringWorldPts[a, s] = wp;
                            Vector3 sp = cam.WorldToScreenPoint(wp);
                            ringPts[a, s] = new Vector2(sp.x, Screen.height - sp.y);
                            ringFront[a, s] = Vector3.Dot(radial, toCam) >= -0.10f;
                        }

                        if (!pointerInPanel && !anyDragging)
                        {
                            for (int s = 0; s < Segs; s++)
                            {
                                float d = DistPointToSegment(e.mousePosition, ringPts[a, s], ringPts[a, s + 1]);
                                float score = ringFront[a, s] ? d : (d + 3.5f);
                                if (d <= 11f && score < bestRingDist)
                                {
                                    bestRingDist = score;
                                    hoveredRing = a;
                                    bestHitWorld = (ringWorldPts[a, s] + ringWorldPts[a, s + 1]) * 0.5f;
                                }
                            }
                        }
                    }
                }
            }

            // 命中优先级：1) 旋转环（除非死点在当前选中关节/紫色 IK 球圆心上） -> 2) 手指节点 -> 3) 关节/紫色 IK 球 -> 4) 身体块
            if (hoveredRing >= 0 && hoveredJoint >= 0)
            {
                bool jointIsIk = IkByBone.ContainsKey(Joints[hoveredJoint].Bone);
                if (!jointIsIk && bestJointDist > 9f) hoveredJoint = -1;
                else if (jointIsIk && bestJointDist > 11f) hoveredJoint = -1;
            }
            if (hoveredRing >= 0 && hoveredSegment >= 0) hoveredSegment = -1;

            bool anyHover = (hoveredJoint >= 0) || (hoveredFinger >= 0) || (hoveredRing >= 0) || (hoveredSegment >= 0);
            PhotoStudioInputGuard.GizmoHover = anyHover;
            PhotoStudioInputGuard.GizmoDrag = anyDragging;

            // 4) 处理鼠标按下交互
            if (!anyDragging && !pointerInPanel && e.type == EventType.MouseDown && e.button == 0)
            {
                if (hoveredFinger >= 0 && hoveredRing < 0)
                {
                    SelectBone(FingerNodes[hoveredFinger].Bone);
                    e.Use();
                }
                else if (hoveredJoint >= 0 && (hoveredRing < 0 || bestJointDist <= 11f))
                {
                    string bn = Joints[hoveredJoint].Bone;
                    IkHandleDef ikDef;
                    if (IkByBone.TryGetValue(bn, out ikDef) && BeginIkDragCandidate(charGuid, vis, ikDef, e.mousePosition))
                    {
                        PhotoStudioInputGuard.GizmoDrag = true;
                        e.Use();
                    }
                    else
                    {
                        SelectBone(bn);
                        e.Use();
                    }
                }
                else if (hoveredRing >= 0 && hasSelRing && selTr != null)
                {
                    PushUndoSnapshot(charGuid);
                    _dragRingAxis = hoveredRing;
                    _dragCharGuid = charGuid;
                    _dragBoneName = SelectedBone;
                    _dragStartMouse = e.mousePosition;
                    _dragAxisWorld = ringAxes[hoveredRing].normalized;
                    _dragStartWorldRot = selTr.rotation;
                    _dragBaseLocalRot = GetCurrentBaseLocalRot(visId, SelectedBone, selTr);
                    _dragParentWorldRot = selTr.parent != null ? selTr.parent.rotation : vis.transform.rotation;
                    _dragDeltaDeg = 0f;

                    Vector3 radial = (bestHitWorld - selWorldPos);
                    if (radial.sqrMagnitude < 0.00001f) radial = Vector3.right;
                    radial.Normalize();
                    Vector3 tangentW = Vector3.Cross(_dragAxisWorld, radial).normalized;
                    Vector3 sp0 = cam.WorldToScreenPoint(bestHitWorld);
                    Vector3 sp1 = cam.WorldToScreenPoint(bestHitWorld + tangentW * (ringWorldRadius * 0.45f));
                    Vector2 g0 = new Vector2(sp0.x, Screen.height - sp0.y);
                    Vector2 g1 = new Vector2(sp1.x, Screen.height - sp1.y);
                    Vector2 td = g1 - g0;
                    _dragTangentScreen = td.sqrMagnitude > 0.25f ? td.normalized : Vector2.right;

                    PhotoStudioInputGuard.GizmoDrag = true;
                    e.Use();
                }
                else if (hoveredSegment >= 0)
                {
                    SelectBone(BodySegments[hoveredSegment].Bone);
                    e.Use();
                }
            }

            if (e.type != EventType.Repaint) return;

            Color prevCol = GUI.color;

            // 5) 绘制 3D 骨架连线 + CSP 身体块悬停/选中高亮
            Color boneLineCol = new Color(0.86f, 0.94f, 1.00f, 0.40f);
            for (int i = 0; i < Joints.Length; i++)
            {
                if (!nodeVis[i] || string.IsNullOrEmpty(Joints[i].ParentBone)) continue;
                int pi;
                if (!idxByBone.TryGetValue(Joints[i].ParentBone, out pi) || !nodeVis[pi]) continue;
                DrawScreenLine(nodeGui[pi], nodeGui[i], 1.8f, boneLineCol, whiteTex);
            }

            // 绘制身体块高亮（当前选中段淡青高亮、鼠标悬停段 CSP 珊瑚红高亮！）
            for (int i = 0; i < BodySegments.Length; i++)
            {
                bool isHovSeg = (hoveredSegment == i);
                bool isSelSeg = string.Equals(BodySegments[i].Bone, SelectedBone, StringComparison.Ordinal);
                if (!isHovSeg && !isSelSeg) continue;
                int si, ei;
                if (!idxByBone.TryGetValue(BodySegments[i].StartBone, out si) || !nodeVis[si]) continue;
                if (!idxByBone.TryGetValue(BodySegments[i].EndBone, out ei) || !nodeVis[ei]) continue;
                Color segCol = isHovSeg
                    ? new Color(1.00f, 0.40f, 0.48f, 0.68f)
                    : new Color(0.22f, 0.84f, 1.00f, 0.50f);
                DrawScreenLine(nodeGui[si], nodeGui[ei], isHovSeg ? 9.0f : 6.0f, segCol, whiteTex);
            }

            // 5B) 绘制全 30 节手指骨架线与可点击指节圆点
            if (drawFingers && fingerGui != null && fingerVis != null)
            {
                Dictionary<string, Vector2> fPosMap = new Dictionary<string, Vector2>(32);
                int hiL, hiR;
                if (idxByBone.TryGetValue("Hand.L", out hiL) && nodeVis[hiL]) fPosMap["Hand.L"] = nodeGui[hiL];
                if (idxByBone.TryGetValue("Hand.R", out hiR) && nodeVis[hiR]) fPosMap["Hand.R"] = nodeGui[hiR];
                for (int i = 0; i < FingerNodes.Length; i++)
                {
                    if (fingerVis[i]) fPosMap[FingerNodes[i].Bone] = fingerGui[i];
                }

                Color fLineCol = new Color(0.76f, 0.96f, 1.00f, 0.55f);
                for (int i = 0; i < FingerNodes.Length; i++)
                {
                    if (!fingerVis[i]) continue;
                    Vector2 pGui;
                    if (fPosMap.TryGetValue(FingerNodes[i].ParentBone, out pGui))
                        DrawScreenLine(pGui, fingerGui[i], 1.3f, fLineCol, whiteTex);
                }

                for (int i = 0; i < FingerNodes.Length; i++)
                {
                    if (!fingerVis[i]) continue;
                    string fbn = FingerNodes[i].Bone;
                    bool isSelF = string.Equals(fbn, SelectedBone, StringComparison.Ordinal);
                    bool isHovF = (hoveredFinger == i);
                    BonePoseDelta fbd = TryGetBone(charGuid, fbn);
                    bool isModF = (fbd != null && !fbd.IsIdentity());

                    float fr = isSelF ? 5.2f : (isHovF ? 4.6f : 3.2f);
                    Color fc = isSelF
                        ? new Color(0.22f, 0.90f, 1.00f, 0.98f)
                        : (isModF ? new Color(1.00f, 0.76f, 0.28f, 0.95f) : new Color(0.92f, 0.98f, 1.00f, isHovF ? 0.96f : 0.72f));
                    GUI.color = fc;
                    GUI.DrawTexture(new Rect(fingerGui[i].x - fr, fingerGui[i].y - fr, fr * 2f, fr * 2f), dotTex ?? whiteTex);
                }
            }

            // 6) 绘制选中关节的三色 3D 旋转环（正在 IK 拖拉时先淡隐，避免遮挡画面）
            if (hasSelRing && !_ikDragStarted)
            {
                Color[] ringCols = new Color[]
                {
                    new Color(0.96f, 0.34f, 0.34f, 0.95f), // 红 X
                    new Color(0.30f, 0.88f, 0.48f, 0.95f), // 绿 Y
                    new Color(0.26f, 0.68f, 1.00f, 0.95f)  // 蓝 Z
                };

                for (int a = 0; a < 3; a++)
                {
                    bool active = (_dragRingAxis == a) || (_dragRingAxis < 0 && hoveredRing == a);
                    bool dimmed = (_dragRingAxis >= 0 && _dragRingAxis != a);
                    Color baseC = active ? Color.Lerp(ringCols[a], Color.white, 0.38f) : ringCols[a];
                    float wFront = active ? 3.2f : 2.1f;
                    float wBack = active ? 1.8f : 1.2f;

                    for (int s = 0; s < Segs; s++)
                    {
                        bool front = ringFront[a, s] || ringFront[a, s + 1];
                        Color segC = baseC;
                        if (dimmed) segC.a = front ? 0.24f : 0.08f;
                        else segC.a = front ? (active ? 0.98f : 0.86f) : (active ? 0.42f : 0.22f);
                        DrawScreenLine(ringPts[a, s], ringPts[a, s + 1], front ? wFront : wBack, segC, whiteTex);
                    }
                }
            }

            // 7) 绘制全身关节圆点（手/脚/肘/膝/骨盆/头为 CSP 薰衣草紫 IK 拖拽大球，其余为白色关节小圆点）
            for (int i = 0; i < Joints.Length; i++)
            {
                if (!nodeVis[i]) continue;
                string bn = Joints[i].Bone;
                bool isSel = (bn == SelectedBone);
                bool isHov = (hoveredJoint == i);
                bool isIk = IkByBone.ContainsKey(bn);
                bool isActiveIk = (_ikActive != null && _ikActive.Bone == bn);
                BonePoseDelta bd = TryGetBone(charGuid, bn);
                bool isMod = (bd != null && !bd.IsIdentity());

                float r = isIk
                    ? (isActiveIk || isHov ? 9.5f : (isSel ? 8.5f : 7.2f))
                    : (isSel ? 7.0f : (isHov ? 6.0f : 4.5f));

                if (isSel || isActiveIk)
                {
                    GUI.color = new Color(1f, 1f, 1f, 0.92f);
                    GUI.DrawTexture(new Rect(nodeGui[i].x - r - 2f, nodeGui[i].y - r - 2f, (r + 2f) * 2f, (r + 2f) * 2f), dotTex ?? whiteTex);
                }
                else if (isIk)
                {
                    // CSP 标志性紫色 IK 光晕外圈
                    GUI.color = new Color(0.76f, 0.60f, 1.00f, isHov ? 0.88f : 0.42f);
                    GUI.DrawTexture(new Rect(nodeGui[i].x - r - 2.5f, nodeGui[i].y - r - 2.5f, (r + 2.5f) * 2f, (r + 2.5f) * 2f), dotTex ?? whiteTex);
                }

                Color col;
                if (isActiveIk) col = new Color(1.00f, 0.56f, 0.88f, 0.98f);
                else if (isSel) col = new Color(0.22f, 0.88f, 1.00f, 0.98f);
                else if (isIk) col = isMod ? new Color(0.92f, 0.64f, 0.98f, 0.96f) : new Color(0.66f, 0.48f, 1.00f, isHov ? 0.98f : 0.88f);
                else if (isMod) col = new Color(1.00f, 0.74f, 0.26f, 0.94f);
                else col = new Color(0.95f, 0.98f, 1.00f, isHov ? 0.95f : 0.68f);

                GUI.color = col;
                GUI.DrawTexture(new Rect(nodeGui[i].x - r, nodeGui[i].y - r, r * 2f, r * 2f), dotTex ?? whiteTex);
            }

            // 8) 实时状态小标签（IK 拖拽 / 旋转角度 / 悬停关节或身体块名称）
            if (badgeStyle != null)
            {
                if (_ikDragStarted && _ikActive != null)
                {
                    string lbl = "IK · " + GetBoneDisplayName(_ikActive.Bone) + " (" + PhotoStudioI18n.T("rig_ik_hint") + ")";
                    DrawFloatingTag(e.mousePosition + new Vector2(16f, -14f), lbl, whiteTex, badgeStyle);
                }
                else if (_dragRingAxis >= 0)
                {
                    string axisName = _dragRingAxis == 0 ? "X" : (_dragRingAxis == 1 ? "Y" : "Z");
                    string txt = axisName + " " + (_dragDeltaDeg >= 0f ? "+" : "") + _dragDeltaDeg.ToString("0.0", CultureInfo.InvariantCulture) + "°";
                    DrawFloatingTag(e.mousePosition + new Vector2(16f, -14f), txt, whiteTex, badgeStyle);
                }
                else if (hoveredFinger >= 0)
                {
                    DrawFloatingTag(fingerGui[hoveredFinger] + new Vector2(10f, -12f), GetBoneDisplayName(FingerNodes[hoveredFinger].Bone), whiteTex, badgeStyle);
                }
                else if (hoveredJoint >= 0)
                {
                    string bn = Joints[hoveredJoint].Bone;
                    string lbl = IkByBone.ContainsKey(bn)
                        ? (PhotoStudioI18n.T("rig_drag_prefix") + GetBoneDisplayName(bn))
                        : GetBoneDisplayName(bn);
                    DrawFloatingTag(nodeGui[hoveredJoint] + new Vector2(12f, -12f), lbl, whiteTex, badgeStyle);
                }
                else if (hoveredSegment >= 0)
                {
                    DrawFloatingTag(e.mousePosition + new Vector2(14f, -14f), GetBoneDisplayName(BodySegments[hoveredSegment].Bone), whiteTex, badgeStyle);
                }
            }

            GUI.color = prevCol;
        }

        private static bool BeginIkDragCandidate(ulong charGuid, CharacterVisual vis, IkHandleDef def, Vector2 mousePos)
        {
            if (vis == null || vis.BoneTransformByName == null || def == null) return false;
            var map = vis.BoneTransformByName;
            int visId = vis.GetInstanceID();

            Transform handleTr = GetBone(map, def.Bone);
            Transform rootTr = GetBone(map, def.RootBone);
            if (handleTr == null || rootTr == null) return false;

            _ikActive = def;
            _ikCharGuid = charGuid;
            _ikDragStarted = false;
            _ikStartMouse = mousePos;
            _ikStartHandleWorldPos = handleTr.position;
            _ikDepthOffset = 0f;

            _ikStartRootPos = rootTr.position;
            _ikStartRootWorldRot = rootTr.rotation;
            _ikStartRootParentW = rootTr.parent != null ? rootTr.parent.rotation : vis.transform.rotation;
            _ikStartRootBaseLocal = GetCurrentBaseLocalRot(visId, def.RootBone, rootTr);

            if (def.Kind == 1) // 2-Bone IK (Hand / Foot)
            {
                Transform midTr = GetBone(map, def.MidBone);
                if (midTr == null) { _ikActive = null; return false; }

                _ikStartMidPos = midTr.position;
                _ikStartTipPos = handleTr.position;
                _ikStartMidWorldRot = midTr.rotation;
                _ikStartMidParentW = midTr.parent != null ? midTr.parent.rotation : rootTr.rotation;
                _ikStartMidBaseLocal = GetCurrentBaseLocalRot(visId, def.MidBone, midTr);

                // 解算自然弯肘 / 弯膝极向：若肢体已有弯曲优先延续当前弯向，若伸直则肘向后外、膝向前
                Vector3 r2t = _ikStartTipPos - _ikStartRootPos;
                Vector3 r2m = _ikStartMidPos - _ikStartRootPos;
                Vector3 proj = r2m - Vector3.Project(r2m, r2t);
                if (proj.sqrMagnitude > 0.0004f)
                {
                    _ikPoleDirW = proj.normalized;
                }
                else if (def.IsLeg)
                {
                    _ikPoleDirW = vis.transform.forward;
                }
                else
                {
                    Vector3 sideOut = def.IsLeft ? -vis.transform.right : vis.transform.right;
                    _ikPoleDirW = (-vis.transform.forward * 0.85f + sideOut * 0.45f).normalized;
                }
            }
            else if (def.Kind == 3) // Hips Move
            {
                BonePoseDelta hd = TryGetBone(charGuid, "Hips");
                _ikStartHipsOffset = hd != null ? hd.LocalPosOffset : Vector3.zero;
            }
            return true;
        }

        private static Vector3 ScreenToCameraPlane(Camera cam, Vector2 guiPos, Vector3 planePoint)
        {
            Ray ray = cam.ScreenPointToRay(new Vector3(guiPos.x, Screen.height - guiPos.y, 0f));
            Vector3 normal = cam.transform.forward;
            float denom = Vector3.Dot(ray.direction, normal);
            if (Mathf.Abs(denom) < 0.0001f) return planePoint;
            float t = Vector3.Dot(planePoint - ray.origin, normal) / denom;
            if (t < 0.05f) t = 0.05f;
            return ray.origin + ray.direction * t;
        }

        private static void ApplyActiveIkDrag(Camera cam, ulong charGuid, CharacterVisual vis, Vector2 mousePos)
        {
            if (_ikActive == null || cam == null || vis == null) return;
            bool fine = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            bool depthMode = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            float scale = fine ? 0.35f : 1.0f;

            Vector3 targetPosW;
            if (depthMode)
            {
                float dy = (_ikStartMouse.y - mousePos.y) * (fine ? 0.0012f : 0.0038f);
                _ikDepthOffset = Mathf.Clamp(dy, -1.2f, 1.2f);
                targetPosW = _ikStartHandleWorldPos + cam.transform.forward * _ikDepthOffset;
            }
            else
            {
                Vector3 pStart = ScreenToCameraPlane(cam, _ikStartMouse, _ikStartHandleWorldPos);
                Vector3 pNow = ScreenToCameraPlane(cam, mousePos, _ikStartHandleWorldPos);
                targetPosW = _ikStartHandleWorldPos + (pNow - pStart) * scale + cam.transform.forward * _ikDepthOffset;
            }

            if (_ikActive.Kind == 1) // 解析式双骨骼 IK（余弦定理：拖手腕弯肘 / 拖脚踝弯膝，零抖动！）
            {
                Vector3 rootPos = _ikStartRootPos;
                float l1 = Vector3.Distance(rootPos, _ikStartMidPos);
                float l2 = Vector3.Distance(_ikStartMidPos, _ikStartTipPos);
                if (l1 < 0.01f || l2 < 0.01f) return;

                Vector3 toTarget = targetPosW - rootPos;
                float rawDist = toTarget.magnitude;
                if (rawDist < 0.001f) return;
                Vector3 dir = toTarget / rawDist;
                float minD = Mathf.Abs(l1 - l2) + 0.012f;
                float maxD = (l1 + l2) * 0.996f;
                float d = Mathf.Clamp(rawDist, minD, maxD);

                float cosAlpha = Mathf.Clamp((l1 * l1 + d * d - l2 * l2) / (2f * l1 * d), -1f, 1f);
                float alpha = Mathf.Acos(cosAlpha);

                Vector3 pole = _ikPoleDirW;
                Vector3 bendNormal = Vector3.Cross(dir, pole);
                if (bendNormal.sqrMagnitude < 0.0001f)
                    bendNormal = Vector3.Cross(dir, Mathf.Abs(Vector3.Dot(dir, Vector3.up)) > 0.9f ? Vector3.right : Vector3.up);
                bendNormal.Normalize();
                Vector3 bendDir = Vector3.Cross(bendNormal, dir).normalized;

                Vector3 desiredMidPos = rootPos + (dir * Mathf.Cos(alpha) + bendDir * Mathf.Sin(alpha)) * l1;
                Vector3 desiredTipPos = rootPos + dir * d;

                Vector3 curUpperDir = (_ikStartMidPos - rootPos).normalized;
                Vector3 desiredUpperDir = (desiredMidPos - rootPos).normalized;
                Quaternion rootDeltaW = Quaternion.FromToRotation(curUpperDir, desiredUpperDir);
                Quaternion newRootW = rootDeltaW * _ikStartRootWorldRot;
                Quaternion newRootLocal = Quaternion.Inverse(_ikStartRootParentW) * newRootW;
                Quaternion rootLocalDelta = NormalizeQuat(Quaternion.Inverse(_ikStartRootBaseLocal) * newRootLocal);

                BonePoseDelta rbd = GetOrCreateBone(charGuid, _ikActive.RootBone);
                rbd.LocalDelta = rootLocalDelta;
                rbd.DisplayEuler = WrapEuler180(rootLocalDelta.eulerAngles);

                // mid 父级世界旋转同步跟随 rootDeltaW（自动兼容 Twist 骨骼夹层！）
                Quaternion movedMidParentW = rootDeltaW * _ikStartMidParentW;
                Quaternion movedMidW = rootDeltaW * _ikStartMidWorldRot;
                Vector3 movedLowerDir = (rootDeltaW * (_ikStartTipPos - _ikStartMidPos)).normalized;
                Vector3 desiredLowerDir = (desiredTipPos - desiredMidPos).normalized;
                Quaternion midDeltaW = Quaternion.FromToRotation(movedLowerDir, desiredLowerDir);
                Quaternion newMidW = midDeltaW * movedMidW;
                Quaternion newMidLocal = Quaternion.Inverse(movedMidParentW) * newMidW;
                Quaternion midLocalDelta = NormalizeQuat(Quaternion.Inverse(_ikStartMidBaseLocal) * newMidLocal);

                BonePoseDelta mbd = GetOrCreateBone(charGuid, _ikActive.MidBone);
                mbd.LocalDelta = midLocalDelta;
                mbd.DisplayEuler = WrapEuler180(midLocalDelta.eulerAngles);

                if (SymmetryMode)
                {
                    string mRoot = GetMirrorBoneName(_ikActive.RootBone);
                    string mMid = GetMirrorBoneName(_ikActive.MidBone);
                    if (!string.IsNullOrEmpty(mRoot)) SyncMirrorBoneFromSource(charGuid, vis, _ikActive.RootBone, mRoot);
                    if (!string.IsNullOrEmpty(mMid)) SyncMirrorBoneFromSource(charGuid, vis, _ikActive.MidBone, mMid);
                }
            }
            else if (_ikActive.Kind == 2) // 单骨指向 IK（直接抓肘/抓膝调整外展与抬升）
            {
                Vector3 curDir = (_ikStartHandleWorldPos - _ikStartRootPos);
                Vector3 desDir = (targetPosW - _ikStartRootPos);
                if (curDir.sqrMagnitude < 0.0001f || desDir.sqrMagnitude < 0.0001f) return;

                Quaternion deltaW = Quaternion.FromToRotation(curDir.normalized, desDir.normalized);
                Quaternion newRootW = deltaW * _ikStartRootWorldRot;
                Quaternion newRootLocal = Quaternion.Inverse(_ikStartRootParentW) * newRootW;
                Quaternion rootLocalDelta = NormalizeQuat(Quaternion.Inverse(_ikStartRootBaseLocal) * newRootLocal);

                BonePoseDelta rbd = GetOrCreateBone(charGuid, _ikActive.RootBone);
                rbd.LocalDelta = rootLocalDelta;
                rbd.DisplayEuler = WrapEuler180(rootLocalDelta.eulerAngles);

                if (SymmetryMode)
                {
                    string mRoot = GetMirrorBoneName(_ikActive.RootBone);
                    if (!string.IsNullOrEmpty(mRoot)) SyncMirrorBoneFromSource(charGuid, vis, _ikActive.RootBone, mRoot);
                }
            }
            else if (_ikActive.Kind == 3) // 骨盆直接拖拽位移（蹲/坐/倚靠/微浮）
            {
                Vector3 worldDelta = targetPosW - _ikStartHandleWorldPos;
                Vector3 charDelta = vis.transform.InverseTransformDirection(worldDelta);
                Vector3 nextPos = _ikStartHipsOffset + charDelta;
                nextPos.x = Mathf.Clamp(nextPos.x, -0.80f, 0.80f);
                nextPos.y = Mathf.Clamp(nextPos.y, -0.80f, 0.80f);
                nextPos.z = Mathf.Clamp(nextPos.z, -0.80f, 0.80f);
                SetHipsPosOffset(charGuid, nextPos);
            }
            else if (_ikActive.Kind == 4) // 头部直接拖转（左右转头 / 上下抬头低头）
            {
                Vector2 md = mousePos - _ikStartMouse;
                float spd = fine ? 0.16f : 0.45f;
                float yaw = -md.x * spd;
                float pitch = md.y * spd;
                Quaternion qYaw = Quaternion.AngleAxis(yaw, vis.transform.up);
                Quaternion qPitch = Quaternion.AngleAxis(pitch, cam.transform.right);
                Quaternion newWorld = qYaw * qPitch * _ikStartRootWorldRot;
                Quaternion newLocal = Quaternion.Inverse(_ikStartRootParentW) * newWorld;
                Quaternion localDelta = NormalizeQuat(Quaternion.Inverse(_ikStartRootBaseLocal) * newLocal);

                BonePoseDelta hbd = GetOrCreateBone(charGuid, "Head");
                hbd.LocalDelta = localDelta;
                hbd.DisplayEuler = WrapEuler180(localDelta.eulerAngles);
            }
        }

        private static void DrawFloatingTag(Vector2 pos, string text, Texture2D whiteTex, GUIStyle style)
        {
            float w = Mathf.Clamp(text.Length * 9f + 18f, 64f, 220f);
            Rect r = new Rect(pos.x, pos.y, w, 20f);
            GUI.color = new Color(0.08f, 0.11f, 0.16f, 0.88f);
            GUI.DrawTexture(r, whiteTex);
            GUI.color = Color.white;
            GUI.Label(r, text, style);
        }

        public static void DrawScreenLinePublic(Vector2 a, Vector2 b, float width, Color color, Texture2D whiteTex)
        {
            DrawScreenLine(a, b, width, color, whiteTex);
        }

        private static void DrawScreenLine(Vector2 a, Vector2 b, float width, Color color, Texture2D whiteTex)
        {
            Vector2 d = b - a;
            float len = d.magnitude;
            if (len < 0.75f) return;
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
            return Vector2.Distance(p, a + ab * t);
        }

        // ==================== 自定义姿势预设保存 / 读取 / 删除 ====================

        public static void EnsurePosesLoaded()
        {
            if (!_posesLoaded)
            {
                RefreshPoseList();
                return;
            }
            for (int i = 0; i < SavedPoses.Count; i++)
            {
                PosePresetEntry ent = SavedPoses[i];
                if (ent != null && ent.ThumbTex == null && !string.IsNullOrEmpty(ent.ThumbPath) && File.Exists(ent.ThumbPath))
                    ent.ThumbTex = LoadThumbTexture(ent.ThumbPath);
            }
        }

        public static void RefreshPoseList()
        {
            DisposePoseThumbnails();
            _posesLoaded = true;
            SavedPoses.Clear();
            try
            {
                string dir = PosesDirectory;
                if (!Directory.Exists(dir)) return;
                string[] files = Directory.GetFiles(dir, "*.json");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < files.Length; i++)
                {
                    string path = files[i];
                    string name = Path.GetFileNameWithoutExtension(path);
                    bool hasAnim = false;
                    try
                    {
                        string raw = File.ReadAllText(path, Encoding.UTF8);
                        SavedPoseDto dto = JsonConvert.DeserializeObject<SavedPoseDto>(raw);
                        if (dto != null)
                        {
                            if (!string.IsNullOrEmpty(dto.Name)) name = dto.Name;
                            hasAnim = dto.HasBaseAnim && dto.BodyAnimGuid != 0UL;
                        }
                    }
                    catch { }
                    string thumbPath = Path.ChangeExtension(path, ".png");
                    Texture2D thumbTex = LoadThumbTexture(thumbPath);
                    SavedPoses.Add(new PosePresetEntry
                    {
                        DisplayName = name,
                        FilePath = path,
                        ThumbPath = thumbPath,
                        ThumbTex = thumbTex,
                        HasBaseAnim = hasAnim
                    });
                }
            }
            catch (Exception ex)
            {
                LastError = "PoseList: " + ex.Message;
            }
        }

        internal static void DisposePoseThumbnails()
        {
            for (int i = 0; i < SavedPoses.Count; i++)
            {
                if (SavedPoses[i] != null && SavedPoses[i].ThumbTex != null)
                {
                    try { UnityEngine.Object.Destroy(SavedPoses[i].ThumbTex); } catch { }
                    SavedPoses[i].ThumbTex = null;
                }
            }
            _posesLoaded = false;
        }

        internal static Texture2D LoadThumbTexture(string pngPath)
        {
            if (string.IsNullOrEmpty(pngPath) || !File.Exists(pngPath)) return null;
            try
            {
                byte[] bytes = File.ReadAllBytes(pngPath);
                if (bytes == null || bytes.Length == 0) return null;
                Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Bilinear;
                if (ImageConversion.LoadImage(tex, bytes, false)) return tex;
                UnityEngine.Object.Destroy(tex);
            }
            catch { }
            return null;
        }

        public static string SuggestNextPoseName()
        {
            EnsurePosesLoaded();
            string pre = PhotoStudioI18n.T("rig_pose_prefix");
            for (int n = 1; n <= 999; n++)
            {
                string cand = pre + n.ToString(CultureInfo.InvariantCulture);
                bool exists = false;
                for (int i = 0; i < SavedPoses.Count; i++)
                {
                    if (string.Equals(SavedPoses[i].DisplayName, cand, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists) return cand;
            }
            return pre + DateTime.Now.ToString("HHmmss");
        }

        public static SavedPoseDto BuildPoseDto(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi, string name)
        {
            CharPoseRigState st = GetOrCreateState(charGuid);
            SavedPoseDto dto = new SavedPoseDto
            {
                Schema = "ParaPhotoStudio.Pose.v1",
                Version = 1,
                Name = name,
                SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                LeftHandCurls = (float[])st.LeftHand.Curls.Clone(),
                LeftHandSpread = st.LeftHand.Spread,
                RightHandCurls = (float[])st.RightHand.Curls.Clone(),
                RightHandSpread = st.RightHand.Spread,
                FaceExpr = PhotoStudioFaceRig.ExportArrayOrNull(charGuid),
                FaceNeutralBase = PhotoStudioFaceRig.GetUseNeutralBase(charGuid),
                Bones = new Dictionary<string, PoseBoneDto>()
            };

            foreach (var kv in st.Bones)
            {
                if (kv.Value == null || kv.Value.IsIdentity()) continue;
                dto.Bones[kv.Key] = new PoseBoneDto
                {
                    Delta = new PoseQuatDto(kv.Value.LocalDelta),
                    Euler = new PoseVec3Dto(kv.Value.DisplayEuler),
                    Pos = new PoseVec3Dto(kv.Value.LocalPosOffset),
                    RestBase = kv.Value.UseRestBase
                };
            }

            CharMotionState ms = PhotoStudioExpressions.CapturePoseMotionSnapshot(photoUi, vis, charGuid);
            if (ms != null)
            {
                if (ms.BodyGuid != 0UL)
                {
                    dto.HasBaseAnim = true;
                    dto.BodyAnimGuid = ms.BodyGuid;
                    dto.BodyAnimTime = ms.BodyTime;
                }
                dto.ExprEnabled = ms.ExprEnabled;
                dto.ExprIncludeHead = ms.IncludeHead;
                dto.ExprAnimGuid = ms.ExprGuid;
                dto.ExprAnimTime = ms.ExprTime;
                dto.ExprWeight = ms.ExprWeight;
            }
            return dto;
        }

        internal static void ApplyPoseDto(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi, SavedPoseDto dto, bool includeBaseAnim)
        {
            PushUndoSnapshot(charGuid);

            if (includeBaseAnim && dto.HasBaseAnim && dto.BodyAnimGuid != 0UL && vis != null)
            {
                PhotoStudioExpressions.EnsureCatalogLoaded();
                PhotoStudioExpressions.ApplyPoseBaseAnim(photoUi, charGuid, vis,
                    dto.BodyAnimGuid, dto.BodyAnimTime,
                    dto.ExprEnabled, dto.ExprIncludeHead, dto.ExprAnimGuid, dto.ExprAnimTime, dto.ExprWeight);
            }
            else if (dto.ExprEnabled && dto.ExprAnimGuid != 0UL && vis != null)
            {
                // 即使未切底盘动作（默认站姿）或选择「仅叠加关节」，依然完整还原姿势里保存的官方表情分离！
                PhotoStudioExpressions.EnsureCatalogLoaded();
                PhotoStudioExpressions.ApplyPoseExpressionOnly(charGuid, vis,
                    dto.ExprEnabled, dto.ExprIncludeHead, dto.ExprAnimGuid, dto.ExprAnimTime, dto.ExprWeight);
            }

            CharPoseRigState st = GetOrCreateState(charGuid);
            st.Bones.Clear();
            if (dto.Bones != null)
            {
                foreach (var kv in dto.Bones)
                {
                    if (kv.Value == null || kv.Value.Delta == null) continue;
                    Quaternion q = kv.Value.Delta.ToQuat();
                    Vector3 pos = kv.Value.Pos != null ? kv.Value.Pos.ToVec3() : Vector3.zero;
                    Vector3 eu = kv.Value.Euler != null ? kv.Value.Euler.ToVec3() : WrapEuler180(q.eulerAngles);
                    st.Bones[kv.Key] = new BonePoseDelta
                    {
                        LocalDelta = q,
                        DisplayEuler = eu,
                        LocalPosOffset = pos,
                        UseRestBase = kv.Value.RestBase
                    };
                }
            }
            if (dto.LeftHandCurls != null && dto.LeftHandCurls.Length == 5)
                Array.Copy(dto.LeftHandCurls, st.LeftHand.Curls, 5);
            else
                st.LeftHand = new HandFingerState();
            st.LeftHand.Spread = dto.LeftHandSpread;

            if (dto.RightHandCurls != null && dto.RightHandCurls.Length == 5)
                Array.Copy(dto.RightHandCurls, st.RightHand.Curls, 5);
            else
                st.RightHand = new HandFingerState();
            st.RightHand.Spread = dto.RightHandSpread;

            if ((dto.FaceExpr != null && dto.FaceExpr.Length > 0) || dto.FaceNeutralBase)
                PhotoStudioFaceRig.ImportArray(charGuid, dto.FaceExpr, dto.FaceNeutralBase);

            if (vis != null) RestoreVisualImmediately(vis.GetInstanceID());
        }

        public static PosePresetEntry FindExistingPoseByName(string rawName)
        {
            EnsurePosesLoaded();
            string name = (rawName ?? "").Trim();
            if (string.IsNullOrEmpty(name)) return null;
            string safe = SanitizeFileName(name) + ".json";
            for (int i = 0; i < SavedPoses.Count; i++)
            {
                PosePresetEntry ent = SavedPoses[i];
                if (ent == null) continue;
                if (string.Equals(ent.DisplayName, name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(ent.FilePath), safe, StringComparison.OrdinalIgnoreCase))
                    return ent;
            }
            return null;
        }

        public static bool OverwritePosePreset(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi, PosePresetEntry entry)
        {
            if (charGuid == 0UL || entry == null || string.IsNullOrEmpty(entry.FilePath)) return false;
            try
            {
                string dir = Path.GetDirectoryName(entry.FilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                SavedPoseDto dto = BuildPoseDto(charGuid, vis, photoUi, entry.DisplayName);
                string json = JsonConvert.SerializeObject(dto, Formatting.Indented);
                File.WriteAllText(entry.FilePath, json, Encoding.UTF8);
                PhotoStudioCapture.CapturePoseThumbnailPng(PhotoStudioPlugin.GetActiveCamera(), Path.ChangeExtension(entry.FilePath, ".png"), 192);
                RefreshPoseList();
                SetNotice(PhotoStudioI18n.T("rig_msg_overwritten") + entry.DisplayName);
                PhotoStudioPlugin.LogBoth("[PoseRig] Overwrote pose: " + entry.DisplayName);
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_save_err") + ex.Message);
                return false;
            }
        }

        public static bool SavePosePreset(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi, string rawName)
        {
            if (charGuid == 0UL) return false;
            try
            {
                string name = string.IsNullOrEmpty(rawName) ? SuggestNextPoseName() : rawName.Trim();
                if (string.IsNullOrEmpty(name)) name = SuggestNextPoseName();

                string dir = PosesDirectory;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                SavedPoseDto dto = BuildPoseDto(charGuid, vis, photoUi, name);
                string filePath = Path.Combine(dir, SanitizeFileName(name) + ".json");
                string json = JsonConvert.SerializeObject(dto, Formatting.Indented);
                File.WriteAllText(filePath, json, Encoding.UTF8);
                PhotoStudioCapture.CapturePoseThumbnailPng(PhotoStudioPlugin.GetActiveCamera(), Path.ChangeExtension(filePath, ".png"), 192);

                RefreshPoseList();
                SetNotice(PhotoStudioI18n.T("rig_msg_saved") + name);
                PhotoStudioPlugin.LogBoth("[PoseRig] Saved pose: " + name + " (" + dto.Bones.Count + " bones)");
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_save_err") + ex.Message);
                return false;
            }
        }

        public static bool CopyPoseToClipboard(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi, string rawName)
        {
            if (charGuid == 0UL) return false;
            try
            {
                string name = string.IsNullOrEmpty(rawName) ? SuggestNextPoseName() : rawName.Trim();
                SavedPoseDto dto = BuildPoseDto(charGuid, vis, photoUi, name);
                string compact = JsonConvert.SerializeObject(dto, Formatting.None);
                GUIUtility.systemCopyBuffer = "PPSPOSE1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(compact));
                SetNotice(PhotoStudioI18n.T("rig_msg_copied"));
                PhotoStudioPlugin.LogBoth("[PoseRig] Copied pose code to clipboard (" + dto.Bones.Count + " bones)");
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_save_err") + ex.Message);
                return false;
            }
        }

        public static bool ImportPoseFromClipboard(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi, bool includeBaseAnim)
        {
            if (charGuid == 0UL) return false;
            string raw = (GUIUtility.systemCopyBuffer ?? "").Trim();
            if (string.IsNullOrEmpty(raw))
            {
                SetNotice(PhotoStudioI18n.T("rig_msg_clip_empty"));
                return false;
            }
            return ImportPayloadString(charGuid, vis, photoUi, raw, includeBaseAnim, true, true);
        }

        public static bool ImportPayloadString(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi,
            string raw, bool includeBaseAnim, bool pushUndo, bool showNotice)
        {
            if (charGuid == 0UL || string.IsNullOrEmpty(raw)) return false;
            try
            {
                string trimmed = raw.Trim();
                bool isLandmark = false;
                string json = trimmed;

                if (trimmed.StartsWith("PPSLM1:", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] bytes = Convert.FromBase64String(trimmed.Substring(7).Trim());
                    json = Encoding.UTF8.GetString(bytes);
                    isLandmark = true;
                }
                else if (trimmed.StartsWith("PPSPOSE1:", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] bytes = Convert.FromBase64String(trimmed.Substring(9).Trim());
                    json = Encoding.UTF8.GetString(bytes);
                }
                else if (trimmed.IndexOf("Landmarks3D", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    isLandmark = true;
                }

                if (isLandmark)
                {
                    LandmarkPoseDto lm = JsonConvert.DeserializeObject<LandmarkPoseDto>(json);
                    if (lm == null || ((lm.W == null || lm.W.Length < 25) && lm.LC == null && lm.RC == null && (lm.EX == null || lm.EX.Length < 8)))
                    {
                        if (showNotice) SetNotice(PhotoStudioI18n.T("rig_msg_clip_bad"));
                        return false;
                    }
                    bool ok = ApplyWorldLandmarks3D(charGuid, vis, lm, pushUndo);
                    if (ok && showNotice)
                        SetNotice(PhotoStudioI18n.T("rig_msg_lm_applied") + (string.IsNullOrEmpty(lm.Name) ? "" : lm.Name));
                    return ok;
                }

                SavedPoseDto dto = JsonConvert.DeserializeObject<SavedPoseDto>(json);
                if (dto == null || (dto.Bones == null && !dto.HasBaseAnim && (dto.FaceExpr == null || dto.FaceExpr.Length == 0)))
                {
                    if (showNotice) SetNotice(PhotoStudioI18n.T("rig_msg_clip_bad"));
                    return false;
                }
                ApplyPoseDto(charGuid, vis, photoUi, dto, includeBaseAnim);
                if (showNotice)
                    SetNotice(PhotoStudioI18n.T("rig_msg_imported") + (string.IsNullOrEmpty(dto.Name) ? "" : dto.Name));
                return true;
            }
            catch
            {
                if (showNotice) SetNotice(PhotoStudioI18n.T("rig_msg_clip_bad"));
                return false;
            }
        }

        // ==================== 照片 / 摄像头 3D 骨架关键点实时重定向 (MediaPipe 33 点 + 21 点手部 -> Paralives HumanRig) ====================

        private static readonly string[] RetargetBodyBones = new string[]
        {
            "Hips", "Spine", "Chest", "Neck", "Head",
            "Shoulder.L", "UpperArm.L", "LowerArm.L", "Hand.L",
            "Shoulder.R", "UpperArm.R", "LowerArm.R", "Hand.R",
            "UpperLeg.L", "LowerLeg.L", "Foot.L",
            "UpperLeg.R", "LowerLeg.R", "Foot.R"
        };

        private static readonly int[] MpMirrorSwapA = new int[] { 1, 2, 3, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31 };
        private static readonly int[] MpMirrorSwapB = new int[] { 4, 5, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30, 32 };

        private sealed class RigRestCache
        {
            public Dictionary<string, Quaternion> LocalRots = new Dictionary<string, Quaternion>(StringComparer.Ordinal);
            public Vector3 HeadFwdLocal = Vector3.forward;
            public Vector3 HeadUpLocal = Vector3.up;
            public bool HasHeadAxes = false;
        }

        // 缓存官方 AssetRig.Rig 静息 T/A-Pose 局部旋转与头部真实平视轴，用于抵消原动画驼背/低头并精准解算头部俯仰与歪头！
        private static readonly Dictionary<ulong, RigRestCache> RestPoseByRig
            = new Dictionary<ulong, RigRestCache>();

        private static RigRestCache GetOrCacheRestPose(CharacterVisual vis)
        {
            if (vis == null || vis.CharacterAnimator == null || vis.CharacterAnimator.AssetRig == null)
                return null;
            ulong rigGuid = vis.CharacterAnimator.AssetRig.GUID;
            RigRestCache cached;
            if (RestPoseByRig.TryGetValue(rigGuid, out cached) && cached != null)
                return cached;

            GameObject rigPrefab = vis.CharacterAnimator.AssetRig.Rig;
            if (rigPrefab == null) return null;

            RigRestCache rc = new RigRestCache();
            CollectRestLocalRots(rigPrefab.transform, rc.LocalRots);

            Transform rHead = FindChildRecursive(rigPrefab.transform, "Head");
            if (rHead != null)
            {
                Vector3 rigUp = rigPrefab.transform.up.sqrMagnitude > 0.001f ? rigPrefab.transform.up.normalized : Vector3.up;
                Vector3 restFaceHoriz = rHead.forward - rigUp * Vector3.Dot(rHead.forward, rigUp);
                if (restFaceHoriz.sqrMagnitude < 0.001f) restFaceHoriz = rigPrefab.transform.forward;
                restFaceHoriz.Normalize();
                rc.HeadFwdLocal = rHead.InverseTransformDirection(restFaceHoriz).normalized;
                rc.HeadUpLocal = rHead.InverseTransformDirection(rigUp).normalized;
                rc.HasHeadAxes = true;
            }

            RestPoseByRig[rigGuid] = rc;
            PhotoStudioPlugin.LogBoth("[PoseRig] Cached AssetRig rest pose (rig=" + rigGuid + ", bones=" + rc.LocalRots.Count + ", headAxes=" + rc.HasHeadAxes + ")");
            return rc;
        }

        private static Transform FindChildRecursive(Transform node, string targetName)
        {
            if (node == null) return null;
            if (string.Equals(node.name, targetName, StringComparison.Ordinal)) return node;
            int cc = node.childCount;
            for (int i = 0; i < cc; i++)
            {
                Transform hit = FindChildRecursive(node.GetChild(i), targetName);
                if (hit != null) return hit;
            }
            return null;
        }

        private static void CollectRestLocalRots(Transform node, Dictionary<string, Quaternion> outMap)
        {
            if (node == null) return;
            if (!outMap.ContainsKey(node.name))
                outMap[node.name] = node.localRotation;
            int cc = node.childCount;
            for (int i = 0; i < cc; i++)
                CollectRestLocalRots(node.GetChild(i), outMap);
        }

        public static bool ApplyWorldLandmarks3D(ulong charGuid, CharacterVisual vis, LandmarkPoseDto dto, bool pushUndo)
        {
            if (charGuid == 0UL || vis == null || vis.BoneTransformByName == null || dto == null) return false;
            var map = vis.BoneTransformByName;
            int visId = vis.GetInstanceID();

            if (pushUndo) PushUndoSnapshot(charGuid);

            bool hasBodyPayload = (dto.Body && dto.W != null && dto.W.Length >= 25);
            bool hasFacePayload = (dto.Face && dto.EX != null && dto.EX.Length >= 8);

            // 仅面部动捕快捷路径：绝不还原/扰动任何身体骨骼，保证 60fps 丝滑零闪烁（含 20 通道微表情 + 眼动 + 自然转头歪头）！
            if (hasFacePayload && !hasBodyPayload && !dto.Hands)
            {
                float[] exOnly = BuildFaceEx20(dto);
                float[] hrOnly = BuildFaceHeadRot(dto);
                PhotoStudioExpressions.ResetCharacterExpression(charGuid, vis, false);
                PhotoStudioFaceRig.ImportMocapFace(charGuid, exOnly, hrOnly, true, !pushUndo);
                return true;
            }

            CharPoseRigState st = GetOrCreateState(charGuid);

            // 1) 先把角色还原回干净基态动画姿势；绝不干涉 Twist 变形夹层骨骼，交由游戏原生 UpdateCharacterBoneDeformations 平滑驱动，彻底杜绝膝盖/手腕拧麻花！
            RestoreVisualImmediately(visId);

            Dictionary<string, Quaternion> baseLocals = new Dictionary<string, Quaternion>(RetargetBodyBones.Length);
            Dictionary<string, Transform> trMap = new Dictionary<string, Transform>(RetargetBodyBones.Length);
            for (int i = 0; i < RetargetBodyBones.Length; i++)
            {
                string bn = RetargetBodyBones[i];
                Transform tr = GetBone(map, bn);
                if (tr != null)
                {
                    trMap[bn] = tr;
                    baseLocals[bn] = tr.localRotation;
                }
            }

            RigRestCache restCache = GetOrCacheRestPose(vis);
            Dictionary<string, Quaternion> restPose = restCache != null ? restCache.LocalRots : null;
            HashSet<string> snappedBones = new HashSet<string>(StringComparer.Ordinal);

            if (dto.Body && dto.W != null && dto.W.Length >= 25)
            {
                // 清空身体骨骼旧增量（仅上半身模式时保留原有骨盆与双腿！）
                for (int i = 0; i < RetargetBodyBones.Length; i++)
                {
                    string bn = RetargetBodyBones[i];
                    if (dto.UpperOnly && (bn == "Hips" || bn.StartsWith("UpperLeg", StringComparison.Ordinal) ||
                        bn.StartsWith("LowerLeg", StringComparison.Ordinal) || bn.StartsWith("Foot", StringComparison.Ordinal)))
                        continue;
                    st.Bones.Remove(bn);
                }

                int count = Mathf.Min(dto.W.Length, 33);
                Vector3[] p = new Vector3[33];
                float[] v = new float[33];

                // MediaPipe 右手系 (+X=图右/人解剖左, +Y=下, +Z=远离镜头) -> Unity 角色根左手系 (+X=角色右, +Y=上, +Z=前)
                // 温和稳定单目深度 Z 轴 (0.72)，兼顾前伸支膝/探身纵深与轮廓贴合！
                for (int i = 0; i < count; i++)
                {
                    float[] w = dto.W[i];
                    if (w != null && w.Length >= 3)
                    {
                        Vector3 charV = new Vector3(-w[0], -w[1], -w[2] * 0.72f);
                        if (dto.Mirror) charV.x = -charV.x;
                        p[i] = vis.transform.TransformDirection(charV);
                    }
                    v[i] = (dto.V != null && i < dto.V.Length) ? dto.V[i] : 0.85f;
                }

                if (dto.Mirror)
                {
                    for (int k = 0; k < MpMirrorSwapA.Length; k++)
                    {
                        int a = MpMirrorSwapA[k];
                        int b = MpMirrorSwapB[k];
                        Vector3 tp = p[a]; p[a] = p[b]; p[b] = tp;
                        float tv = v[a]; v[a] = v[b]; v[b] = tv;
                    }
                }

                // 仅将本次真正重定向的骨骼复位到 AssetRig.Rig 的标准挺直静息态 (A-Pose)，
                // 彻底消除原动画驼背/低头干扰；仅上半身模式绝不动骨盆与双腿，坐姿拍照完美保留！
                bool doLegs = !dto.UpperOnly;
                bool hasHips = doLegs && v[23] > 0.45f && v[24] > 0.45f;
                bool hasShd = v[11] > 0.42f && v[12] > 0.42f;
                bool hasHeadPts = (v[0] > 0.35f && v[7] > 0.35f && v[8] > 0.35f);
                bool hasArmL = v[11] >= 0.42f && v[13] >= 0.42f;
                bool hasArmR = v[12] >= 0.42f && v[14] >= 0.42f;
                bool hasLegL = doLegs && v[23] >= 0.50f && v[25] >= 0.50f;
                bool hasLegR = doLegs && v[24] >= 0.50f && v[26] >= 0.50f;

                if (restPose != null)
                {
                    if (hasHips) SnapBoneToRest(trMap, restPose, snappedBones, "Hips");
                    if (hasShd)
                    {
                        SnapBoneToRest(trMap, restPose, snappedBones, "Spine");
                        SnapBoneToRest(trMap, restPose, snappedBones, "Chest");
                        SnapBoneToRest(trMap, restPose, snappedBones, "Shoulder.L");
                        SnapBoneToRest(trMap, restPose, snappedBones, "Shoulder.R");
                    }
                    if (hasHeadPts)
                    {
                        SnapBoneToRest(trMap, restPose, snappedBones, "Neck");
                        SnapBoneToRest(trMap, restPose, snappedBones, "Head");
                    }
                    if (hasArmL)
                    {
                        SnapBoneToRest(trMap, restPose, snappedBones, "Shoulder.L");
                        SnapBoneToRest(trMap, restPose, snappedBones, "UpperArm.L");
                        SnapBoneToRest(trMap, restPose, snappedBones, "LowerArm.L");
                        SnapBoneToRest(trMap, restPose, snappedBones, "Hand.L");
                    }
                    if (hasArmR)
                    {
                        SnapBoneToRest(trMap, restPose, snappedBones, "Shoulder.R");
                        SnapBoneToRest(trMap, restPose, snappedBones, "UpperArm.R");
                        SnapBoneToRest(trMap, restPose, snappedBones, "LowerArm.R");
                        SnapBoneToRest(trMap, restPose, snappedBones, "Hand.R");
                    }
                    if (hasLegL)
                    {
                        SnapBoneToRest(trMap, restPose, snappedBones, "UpperLeg.L");
                        SnapBoneToRest(trMap, restPose, snappedBones, "LowerLeg.L");
                        SnapBoneToRest(trMap, restPose, snappedBones, "Foot.L");
                    }
                    if (hasLegR)
                    {
                        SnapBoneToRest(trMap, restPose, snappedBones, "UpperLeg.R");
                        SnapBoneToRest(trMap, restPose, snappedBones, "LowerLeg.R");
                        SnapBoneToRest(trMap, restPose, snappedBones, "Foot.R");
                    }
                }

                // A) 躯干核心链：Hips -> Spine -> Chest（真实保留胯部倾斜 + 肩膀反向错落的 S 型动势 Contrapposto！）
                Vector3 solvedTorsoUp = vis.transform.up;
                Vector3 solvedShdFwd = vis.transform.forward;
                if (hasShd)
                {
                    bool hipsVis = v[23] > 0.42f && v[24] > 0.42f;
                    Vector3 shdMid = (p[11] + p[12]) * 0.5f;
                    Vector3 hipMid = hipsVis ? ((p[23] + p[24]) * 0.5f) : (shdMid - vis.transform.up * 0.50f);
                    Vector3 rawTorsoUp = (shdMid - hipMid);
                    if (rawTorsoUp.sqrMagnitude < 0.0001f) rawTorsoUp = vis.transform.up;
                    rawTorsoUp.Normalize();

                    Vector3 torsoUpLocal = vis.transform.InverseTransformDirection(rawTorsoUp);
                    torsoUpLocal.z *= 0.58f;
                    if (torsoUpLocal.sqrMagnitude < 0.001f) torsoUpLocal = Vector3.up;
                    Vector3 tgtTorsoUp = vis.transform.TransformDirection(torsoUpLocal.normalized);
                    solvedTorsoUp = tgtTorsoUp;

                    Vector3 tgtShdRight = (p[12] - p[11]);
                    if (tgtShdRight.sqrMagnitude > 0.0001f) tgtShdRight.Normalize();
                    else tgtShdRight = vis.transform.right;

                    if (hasHips)
                    {
                        Vector3 tgtHipRight = (p[24] - p[23]);
                        if (tgtHipRight.sqrMagnitude > 0.0001f) tgtHipRight.Normalize();
                        else tgtHipRight = tgtShdRight;

                        Vector3 tgtHipFwd = Vector3.Cross(tgtHipRight, tgtTorsoUp);
                        if (tgtHipFwd.sqrMagnitude > 0.0001f)
                        {
                            tgtHipFwd.Normalize();
                            // 骨盆倾斜以中轴脊柱为主 (75%)、高低胯斜率为辅 (25%)，不写死小角度上限，弯腰/俯仰/坐卧全放开！
                            Vector3 hipTiltUp = Vector3.Cross(tgtHipFwd, tgtHipRight).normalized;
                            Vector3 finalHipUp = (hipTiltUp * 0.25f + tgtTorsoUp * 0.75f).normalized;
                            AlignBoneFrameDelta(st, trMap, baseLocals, restPose, "Hips",
                                vis.transform.forward, vis.transform.up, tgtHipFwd, finalHipUp, 0.75f, 178f);
                        }
                    }

                    Vector3 tgtShdFwd = Vector3.Cross(tgtShdRight, tgtTorsoUp);
                    if (tgtShdFwd.sqrMagnitude > 0.0001f)
                    {
                        tgtShdFwd.Normalize();
                        solvedShdFwd = tgtShdFwd;
                        // 半身镜头下由锁骨承担主要单侧耸肩，胸腔仅轻柔联动；全身镜头下保持 44% 动势对位
                        float shdTiltW = hipsVis ? 0.44f : 0.26f;
                        Vector3 shdTiltUp = Vector3.Cross(tgtShdFwd, tgtShdRight).normalized;
                        Vector3 finalShdUp = (shdTiltUp * shdTiltW + tgtTorsoUp * (1f - shdTiltW)).normalized;

                        Transform uArmL = GetBone(map, "UpperArm.L");
                        Transform uArmR = GetBone(map, "UpperArm.R");
                        if (uArmL != null && uArmR != null)
                        {
                            Vector3 curR1 = (uArmR.position - uArmL.position).normalized;
                            Vector3 curU1 = Vector3.Cross(vis.transform.forward, curR1).normalized;
                            if (Vector3.Dot(curU1, vis.transform.up) < 0f) curU1 = -curU1;
                            Vector3 curF1 = Vector3.Cross(curR1, curU1).normalized;
                            AlignBoneFrameDelta(st, trMap, baseLocals, restPose, "Spine", curF1, curU1, tgtShdFwd, finalShdUp, 0.52f, 110f);

                            Vector3 curR2 = (uArmR.position - uArmL.position).normalized;
                            Vector3 curU2 = Vector3.Cross(vis.transform.forward, curR2).normalized;
                            if (Vector3.Dot(curU2, vis.transform.up) < 0f) curU2 = -curU2;
                            Vector3 curF2 = Vector3.Cross(curR2, curU2).normalized;
                            AlignBoneFrameDelta(st, trMap, baseLocals, restPose, "Chest", curF2, curU2, tgtShdFwd, finalShdUp, 0.88f, 125f);
                        }
                    }
                }

                // B) 脖子与头部：优先使用网页端基于像素级 2D 面部五官点解算的 [pitch, yaw, roll]（远景小脸不歪斜、不莫名仰头），
                //    若旧分享码无 F 字段则回退至 3D 几何解算，并用 AssetRig 标定的真实面部平视轴保证零重复俯仰！
                float logHeadPitch = 0f, logHeadYaw = 0f, logHeadRoll = 0f;
                bool hasFace2D = (dto.F != null && dto.F.Length >= 3);
                if (hasHeadPts || hasFace2D)
                {
                    float pitchDeg, yawDeg, rollDeg;
                    if (hasFace2D)
                    {
                        pitchDeg = Mathf.Clamp(dto.F[0], -45f, 50f);
                        yawDeg = Mathf.Clamp(dto.Mirror ? -dto.F[1] : dto.F[1], -78f, 78f);
                        rollDeg = Mathf.Clamp(dto.Mirror ? -dto.F[2] : dto.F[2], -55f, 55f);
                    }
                    else
                    {
                        Vector3 earL = vis.transform.InverseTransformDirection(p[7]);
                        Vector3 earR = vis.transform.InverseTransformDirection(p[8]);
                        Vector3 nose = vis.transform.InverseTransformDirection(p[0]);
                        Vector3 midEar = (earL + earR) * 0.5f;
                        Vector3 earSpan = earR - earL;
                        float earW = Mathf.Max(0.06f, Mathf.Sqrt(earSpan.x * earSpan.x + earSpan.y * earSpan.y));

                        if (v[2] > 0.35f && v[5] > 0.35f)
                        {
                            Vector3 eyeL = vis.transform.InverseTransformDirection(p[2]);
                            Vector3 eyeR = vis.transform.InverseTransformDirection(p[5]);
                            Vector3 eyeVec = eyeR - eyeL;
                            rollDeg = Mathf.Atan2(eyeVec.y, Mathf.Max(0.02f, eyeVec.x)) * Mathf.Rad2Deg;
                        }
                        else
                        {
                            rollDeg = Mathf.Atan2(earSpan.y, Mathf.Max(0.02f, earSpan.x)) * Mathf.Rad2Deg;
                        }
                        rollDeg = Mathf.Clamp(rollDeg, -34f, 34f);

                        float yawRatio = Mathf.Clamp((nose.x - midEar.x) / (earW * 0.62f), -1f, 1f);
                        yawDeg = Mathf.Clamp(Mathf.Asin(yawRatio) * Mathf.Rad2Deg, -55f, 55f);

                        float neutralNoseDrop = earW * 0.10f;
                        float pitchNorm = ((nose.y - midEar.y) + neutralNoseDrop) / (earW * 0.60f);
                        if (Mathf.Abs(pitchNorm) < 0.12f) pitchNorm = 0f;
                        pitchDeg = Mathf.Clamp(-pitchNorm * 22f, -18f, 22f);
                    }

                    logHeadPitch = pitchDeg;
                    logHeadYaw = yawDeg;
                    logHeadRoll = rollDeg;

                    Quaternion headTargetLocal = Quaternion.Euler(pitchDeg, yawDeg, rollDeg);
                    Vector3 tgtHeadF = vis.transform.TransformDirection(headTargetLocal * Vector3.forward);
                    Vector3 tgtHeadU = vis.transform.TransformDirection(headTargetLocal * Vector3.up);

                    Transform headTr = GetBone(map, "Head");
                    if (headTr != null && restCache != null && restCache.HasHeadAxes)
                    {
                        Vector3 curHF1 = headTr.TransformDirection(restCache.HeadFwdLocal).normalized;
                        Vector3 curHU1 = headTr.TransformDirection(restCache.HeadUpLocal).normalized;
                        AlignBoneFrameDelta(st, trMap, baseLocals, restPose, "Neck", curHF1, curHU1, tgtHeadF, tgtHeadU, 0.30f, 60f);

                        Vector3 curHF2 = headTr.TransformDirection(restCache.HeadFwdLocal).normalized;
                        Vector3 curHU2 = headTr.TransformDirection(restCache.HeadUpLocal).normalized;
                        AlignBoneFrameDelta(st, trMap, baseLocals, restPose, "Head", curHF2, curHU2, tgtHeadF, tgtHeadU, 0.96f, 95f);
                    }
                    else
                    {
                        Transform eyeLTr = GetBone(map, "Eye.L");
                        Transform eyeRTr = GetBone(map, "Eye.R");
                        if (eyeLTr != null && eyeRTr != null && headTr != null)
                        {
                            Vector3 curHR = (eyeRTr.position - eyeLTr.position).normalized;
                            Vector3 curHU = headTr.up;
                            Vector3 curHF = Vector3.Cross(curHR, curHU).normalized;
                            AlignBoneFrameDelta(st, trMap, baseLocals, restPose, "Neck", curHF, curHU, tgtHeadF, tgtHeadU, 0.30f, 60f);

                            Vector3 curHR2 = (eyeRTr.position - eyeLTr.position).normalized;
                            Vector3 curHU2 = headTr.up;
                            Vector3 curHF2 = Vector3.Cross(curHR2, curHU2).normalized;
                            AlignBoneFrameDelta(st, trMap, baseLocals, restPose, "Head", curHF2, curHU2, tgtHeadF, tgtHeadU, 0.96f, 95f);
                        }
                    }
                }

                // B2) 锁骨独立耸肩解算（Shoulder.L / Shoulder.R）：
                // 实时摄像头优先采用网页端相对个人自然肩位基线的 SH [shrugL, shrugR]，平时坐姿 100% 稳稳 0° 不乱耸，一耸肩立刻跟手抬起！
                if (hasShd)
                {
                    float shrugL = 0f;
                    float shrugR = 0f;
                    if (dto.SH != null && dto.SH.Length >= 2)
                    {
                        shrugL = Mathf.Clamp(dto.Mirror ? dto.SH[1] : dto.SH[0], -5f, 24f);
                        shrugR = Mathf.Clamp(dto.Mirror ? dto.SH[0] : dto.SH[1], -5f, 24f);
                    }
                    else
                    {
                        // 静态照片无基线时仅做温和单侧高低肩补偿，不做容易误触的绝对耳肩距双侧耸肩
                        Vector3 shdVec = p[12] - p[11];
                        float shdW = shdVec.magnitude;
                        if (shdW > 0.08f)
                        {
                            Vector3 shdOrthoR = Vector3.Cross(solvedTorsoUp, solvedShdFwd);
                            if (shdOrthoR.sqrMagnitude < 0.0001f) shdOrthoR = vis.transform.right;
                            else shdOrthoR.Normalize();
                            float rawSlopeDeg = Mathf.Atan2(Vector3.Dot(shdVec, solvedTorsoUp), Mathf.Max(0.05f, Vector3.Dot(shdVec, shdOrthoR))) * Mathf.Rad2Deg;
                            if (rawSlopeDeg > 5.5f) shrugR = Mathf.Clamp((rawSlopeDeg - 5.5f) * 1.25f, 0f, 18f);
                            else if (rawSlopeDeg < -5.5f) shrugL = Mathf.Clamp((-rawSlopeDeg - 5.5f) * 1.25f, 0f, 18f);
                        }
                    }
                    ApplyClavicleShrug(st, map, trMap, baseLocals, restPose, vis.transform, true, shrugL, solvedTorsoUp, solvedShdFwd, hasArmL);
                    ApplyClavicleShrug(st, map, trMap, baseLocals, restPose, vis.transform, false, shrugR, solvedTorsoUp, solvedShdFwd, hasArmR);
                }

                // C) 左右手臂链 (带 180° 奇异点解剖护栏 + 21 点 HandLandmarker 高精 3D 手腕朝向)
                bool hasLeftHandDet = (dto.Hands && (dto.Mirror ? dto.RC != null : dto.LC != null));
                bool hasRightHandDet = (dto.Hands && (dto.Mirror ? dto.LC != null : dto.RC != null));
                float[] leftPalm6 = dto.Hands ? (dto.Mirror ? dto.RP : dto.LP) : null;
                float[] rightPalm6 = dto.Hands ? (dto.Mirror ? dto.LP : dto.RP) : null;
                RetargetArmChain(st, map, trMap, baseLocals, restPose, vis.transform, true, p, v, 11, 13, 15, 19, 17, hasLeftHandDet, leftPalm6, dto.Mirror);
                RetargetArmChain(st, map, trMap, baseLocals, restPose, vis.transform, false, p, v, 12, 14, 16, 20, 18, hasRightHandDet, rightPalm6, dto.Mirror);

                // D) 左右腿链 (仅当未勾选「仅上半身」且下肢清晰可见时求解，带双腿防交叉穿模与膝盖向后解剖护栏！)
                if (doLegs)
                {
                    bool kneesCrossedInPhoto = (v[25] > 0.50f && v[26] > 0.50f) &&
                        (vis.transform.InverseTransformDirection(p[25]).x > vis.transform.InverseTransformDirection(p[26]).x + 0.04f);
                    RetargetLegChain(st, map, trMap, baseLocals, restPose, vis.transform, true, p, v, 23, 25, 27, 31, kneesCrossedInPhoto);
                    RetargetLegChain(st, map, trMap, baseLocals, restPose, vis.transform, false, p, v, 24, 26, 28, 32, kneesCrossedInPhoto);
                }

                // 动捕求解出的每个身体骨骼一律以静态 AssetRig 静息 T/A-Pose 为基准 (UseRestBase=true)，
                // 即使未暂停游戏待机动画也零呼吸漂移、零低头回弹，滑块数值也干净直观，且面部表情 100% 保持鲜活！
                foreach (string bn in snappedBones)
                {
                    Transform tr;
                    Quaternion restRot = Quaternion.identity;
                    if (!trMap.TryGetValue(bn, out tr) || tr == null) continue;
                    bool hasRest = (restPose != null && restPose.TryGetValue(bn, out restRot));
                    Quaternion refBase = hasRest ? restRot : baseLocals[bn];
                    Quaternion delta = NormalizeQuat(Quaternion.Inverse(refBase) * tr.localRotation);
                    BonePoseDelta bd;
                    if (!st.Bones.TryGetValue(bn, out bd) || bd == null)
                    {
                        bd = new BonePoseDelta();
                        st.Bones[bn] = bd;
                    }
                    bd.LocalDelta = delta;
                    bd.DisplayEuler = WrapEuler180(delta.eulerAngles);
                    bd.UseRestBase = hasRest;
                }

                // 输出一条简短诊断日志（包含缩放矩阵与求解后实际方向，便于瞬间核对负缩放/镜像骨骼）
                if (pushUndo)
                {
                    Vector3 dUA_L = vis.transform.InverseTransformDirection((p[13] - p[11]).normalized);
                    Vector3 dLA_L = vis.transform.InverseTransformDirection((p[15] - p[13]).normalized);
                    Vector3 dUA_R = vis.transform.InverseTransformDirection((p[14] - p[12]).normalized);
                    Vector3 dLA_R = vis.transform.InverseTransformDirection((p[16] - p[14]).normalized);
                    Transform laR = GetBone(map, "LowerArm.R");
                    Transform haR = GetBone(map, "Hand.R");
                    Vector3 actLA_R = (laR != null && haR != null)
                        ? vis.transform.InverseTransformDirection((haR.position - laR.position).normalized)
                        : Vector3.zero;
                    float detLR = laR != null ? laR.localToWorldMatrix.determinant : 1f;
                    float detUR = GetBone(map, "UpperArm.R") != null ? GetBone(map, "UpperArm.R").localToWorldMatrix.determinant : 1f;
                    PhotoStudioPlugin.LogBoth("[PoseRig] LM3D applied (upperOnly=" + dto.UpperOnly + ", mirror=" + dto.Mirror
                        + ") head=(" + logHeadPitch.ToString("0.0") + "," + logHeadYaw.ToString("0.0") + "," + logHeadRoll.ToString("0.0") + ")"
                        + " L_UA=" + dUA_L.ToString("F2") + " L_LA=" + dLA_L.ToString("F2")
                        + " R_UA=" + dUA_R.ToString("F2") + " R_LA=" + dLA_R.ToString("F2")
                        + " actR_LA=" + actLA_R.ToString("F2")
                        + " det(UR/LR)=(" + detUR.ToString("F2") + "," + detLR.ToString("F2") + ")");
                }
            }

            // 2) 还原求解过程中临时改动的身体骨骼到基态，交由 LateUpdate 零累乘管线统一施加
            foreach (var kv in baseLocals)
            {
                Transform tr;
                if (trMap.TryGetValue(kv.Key, out tr) && tr != null)
                    tr.localRotation = kv.Value;
            }

            // 3) 应用 3D 手部识别结果（五指弯曲度 + 指缝张合）
            if (dto.Hands)
            {
                float[] lc = dto.Mirror ? dto.RC : dto.LC;
                float ls = dto.Mirror ? dto.RS : dto.LS;
                float[] rc = dto.Mirror ? dto.LC : dto.RC;
                float rs = dto.Mirror ? dto.LS : dto.RS;

                if (lc != null && lc.Length == 5)
                {
                    for (int f = 0; f < 5; f++) st.LeftHand.Curls[f] = Mathf.Clamp(lc[f], -25f, 100f);
                    st.LeftHand.Spread = Mathf.Clamp(ls, -18f, 30f);
                    RebuildHandFingerDeltas(charGuid, vis, true);
                }
                if (rc != null && rc.Length == 5)
                {
                    for (int f = 0; f < 5; f++) st.RightHand.Curls[f] = Mathf.Clamp(rc[f], -25f, 100f);
                    st.RightHand.Spread = Mathf.Clamp(rs, -18f, 30f);
                    RebuildHandFingerDeltas(charGuid, vis, false);
                }
            }

            // 4) 应用 3D 面部表情动捕结果（FaceLandmarker 52 维混合形状映射为 20 通道微表情与眼动，镜像自动互换左右）
            if (dto.Face && dto.EX != null && dto.EX.Length >= 8)
            {
                float[] ex = BuildFaceEx20(dto);
                float[] hr = (hasBodyPayload || !PhotoStudioFaceRig.IncludeHead) ? null : BuildFaceHeadRot(dto);
                // 表情动捕自动清零原动画自带表情（保留官方滑块与 ParaFaceLab 捏脸！）并关闭冲突的 Layer 2 表情层（绝不在 LateUpdate 内触发 anim.Evaluate 冲掉体型与捏脸！）
                PhotoStudioExpressions.ResetCharacterExpression(charGuid, vis, false);
                PhotoStudioFaceRig.ImportMocapFace(charGuid, ex, hr, true, !pushUndo);
            }

            if (!pushUndo && (hasBodyPayload || dto.Hands))
            {
                st.LiveSmoothActive = true;
                st.LiveSmoothUntil = Time.unscaledTime + 0.65f;
            }
            else if (pushUndo)
            {
                st.LiveSmoothActive = false;
                st.SmoothedDeltas.Clear();
            }

            return true;
        }

        private static float[] BuildFaceEx20(LandmarkPoseDto dto)
        {
            int len = (dto != null && dto.EX != null && dto.EX.Length > 20) ? Mathf.Min(dto.EX.Length, 28) : 20;
            float[] ex = new float[len];
            if (dto == null || dto.EX == null) return ex;
            int n = Mathf.Min(dto.EX.Length, len);
            for (int i = 0; i < n; i++) ex[i] = dto.EX[i];
            if (dto.Mirror)
            {
                float tmp = ex[0]; ex[0] = ex[1]; ex[1] = tmp;       // BlinkL <-> BlinkR
                tmp = ex[3]; ex[3] = ex[4]; ex[4] = tmp;             // BrowL  <-> BrowR
                tmp = ex[6]; ex[6] = ex[7]; ex[7] = tmp;             // SmileL <-> SmileR
                if (len > 20)
                {
                    float eL = ex[12];
                    float eR = ex[20];
                    ex[12] = -eR;
                    ex[20] = -eL;
                }
                else
                {
                    ex[12] = -ex[12];                                // EyeX mirror
                }
                tmp = ex[14]; ex[14] = ex[15]; ex[15] = tmp;         // SneerL <-> SneerR
                ex[16] = -ex[16];                                    // MouthX mirror
                if (len > 27)
                {
                    tmp = ex[26]; ex[26] = ex[27]; ex[27] = tmp;     // LowerLipDepL <-> LowerLipDepR
                }
            }
            return ex;
        }

        private static float[] BuildFaceHeadRot(LandmarkPoseDto dto)
        {
            if (dto == null || dto.HR == null || dto.HR.Length < 3) return null;
            float pitch = dto.HR[0];
            float yaw = dto.Mirror ? -dto.HR[1] : dto.HR[1];
            float roll = dto.Mirror ? -dto.HR[2] : dto.HR[2];
            return new float[] { pitch, yaw, roll };
        }

        private static void SnapBoneToRest(Dictionary<string, Transform> trMap,
            Dictionary<string, Quaternion> restPose, HashSet<string> snappedBones, string bn)
        {
            Transform tr;
            Quaternion restRot;
            if (trMap.TryGetValue(bn, out tr) && tr != null && restPose.TryGetValue(bn, out restRot))
            {
                tr.localRotation = restRot;
                snappedBones.Add(bn);
            }
        }

        private static void ApplyClavicleShrug(CharPoseRigState st, Dictionary<string, BoneTransform> map,
            Dictionary<string, Transform> trMap, Dictionary<string, Quaternion> baseLocals,
            Dictionary<string, Quaternion> restPose, Transform charRoot, bool isLeft, float shrugDeg,
            Vector3 torsoUp, Vector3 torsoFwd, bool hasArm)
        {
            if (Mathf.Abs(shrugDeg) < 0.8f) return;
            string suf = isLeft ? ".L" : ".R";
            Transform shdTr = GetBone(map, "Shoulder" + suf);
            Transform uArmTr = GetBone(map, "UpperArm" + suf);
            Transform lArmTr = GetBone(map, "LowerArm" + suf);
            if (shdTr == null || uArmTr == null) return;

            // 若手肘在画面外，先记录大臂自然下垂方向，耸肩后反向微调大臂保持自然下垂，不往外僵硬翘起
            bool compensateArm = (!hasArm && lArmTr != null);
            Vector3 origArmDir = Vector3.zero;
            if (compensateArm)
            {
                origArmDir = lArmTr.position - uArmTr.position;
                if (origArmDir.sqrMagnitude > 0.00001f) origArmDir.Normalize();
                else compensateArm = false;
            }

            Vector3 curShdDir = uArmTr.position - shdTr.position;
            if (curShdDir.sqrMagnitude < 0.00001f) return;
            curShdDir.Normalize();

            Vector3 upOrtho = torsoUp - curShdDir * Vector3.Dot(torsoUp, curShdDir);
            if (upOrtho.sqrMagnitude < 0.0001f) upOrtho = charRoot.up;
            upOrtho.Normalize();

            float rad = shrugDeg * Mathf.Deg2Rad;
            Vector3 desShdDir = curShdDir * Mathf.Cos(rad) + upOrtho * Mathf.Sin(rad);
            if (shrugDeg > 0f)
                desShdDir += torsoFwd * (Mathf.Clamp01(shrugDeg / 28f) * 0.10f);
            desShdDir.Normalize();

            AimBoneDelta(st, trMap, baseLocals, restPose, "Shoulder" + suf, curShdDir, desShdDir, 1.0f, 30f);

            if (compensateArm)
            {
                Vector3 newArmDir = lArmTr.position - uArmTr.position;
                if (newArmDir.sqrMagnitude > 0.00001f)
                {
                    Vector3 fromL = WorldToBonePreScale(uArmTr, newArmDir.normalized);
                    Vector3 toL = WorldToBonePreScale(uArmTr, origArmDir);
                    if (fromL.sqrMagnitude > 0.00001f && toL.sqrMagnitude > 0.00001f)
                    {
                        Quaternion qRaw = Quaternion.FromToRotation(fromL.normalized, toL.normalized);
                        Quaternion qComp = Quaternion.Slerp(Quaternion.identity, qRaw, 0.86f);
                        uArmTr.localRotation = NormalizeQuat(uArmTr.localRotation * qComp);
                        Quaternion baseUA;
                        if (baseLocals.TryGetValue("UpperArm" + suf, out baseUA))
                        {
                            Quaternion deltaUA = NormalizeQuat(Quaternion.Inverse(baseUA) * uArmTr.localRotation);
                            BonePoseDelta bd;
                            if (!st.Bones.TryGetValue("UpperArm" + suf, out bd) || bd == null)
                            {
                                bd = new BonePoseDelta();
                                st.Bones["UpperArm" + suf] = bd;
                            }
                            bd.LocalDelta = deltaUA;
                            bd.DisplayEuler = WrapEuler180(deltaUA.eulerAngles);
                            bd.UseRestBase = false;
                        }
                    }
                }
            }
        }

        private static void RetargetArmChain(CharPoseRigState st, Dictionary<string, BoneTransform> map,
            Dictionary<string, Transform> trMap, Dictionary<string, Quaternion> baseLocals,
            Dictionary<string, Quaternion> restPose, Transform charRoot, bool isLeft, Vector3[] p, float[] v,
            int iShd, int iElb, int iWri, int iIdx, int iPnk, bool handDetected, float[] palm6, bool mirror)
        {
            string suf = isLeft ? ".L" : ".R";
            if (v[iShd] < 0.42f || v[iElb] < 0.42f) return;

            Vector3 tgtUpper = p[iElb] - p[iShd];
            if (tgtUpper.sqrMagnitude < 0.0001f) return;
            tgtUpper.Normalize();

            Transform shdTr = GetBone(map, "Shoulder" + suf);
            Transform uArmTr = GetBone(map, "UpperArm" + suf);
            Transform lArmTr = GetBone(map, "LowerArm" + suf);
            Transform handTr = GetBone(map, "Hand" + suf);
            if (uArmTr == null || lArmTr == null) return;

            // 抬手时轻微自然耸肩（与独立锁骨耸肩叠加，上限放宽至 30° 不覆盖主动耸肩）
            float upDot = Vector3.Dot(tgtUpper, charRoot.up);
            if (shdTr != null && upDot > 0.25f)
            {
                Vector3 curShdDir = (uArmTr.position - shdTr.position);
                if (curShdDir.sqrMagnitude > 0.00001f)
                {
                    Vector3 desShdDir = (curShdDir.normalized + charRoot.up * ((upDot - 0.25f) * 0.32f)).normalized;
                    AimBoneDelta(st, trMap, baseLocals, restPose, "Shoulder" + suf, curShdDir.normalized, desShdDir, 0.55f, 30f);
                }
            }

            // 上臂：放开大幅度旋转（举过头顶/背手/大角度环抱皆不设死限位）
            Vector3 curUpper = lArmTr.position - uArmTr.position;
            if (curUpper.sqrMagnitude > 0.00001f)
            {
                Vector3 armPref = (charRoot.forward * 0.7f + (isLeft ? -charRoot.right : charRoot.right) * 0.4f - charRoot.up * 0.3f).normalized;
                AimBoneDeltaSafe(st, trMap, baseLocals, restPose, "UpperArm" + suf, curUpper.normalized, tgtUpper, armPref, 1.0f, 178f);
            }

            // 前臂指向：大角度折肘经由解剖向前弯肘中继点旋转，不写死上限
            if (v[iWri] >= 0.42f && handTr != null)
            {
                Vector3 tgtLower = p[iWri] - p[iElb];
                if (tgtLower.sqrMagnitude > 0.0001f)
                {
                    tgtLower.Normalize();
                    Vector3 curLower = handTr.position - lArmTr.position;
                    if (curLower.sqrMagnitude > 0.00001f)
                    {
                        Vector3 elbowPref = (charRoot.forward * 0.75f + (isLeft ? charRoot.right : -charRoot.right) * 0.35f + charRoot.up * 0.45f).normalized;
                        AimBoneDeltaSafe(st, trMap, baseLocals, restPose, "LowerArm" + suf, curLower.normalized, tgtLower, elbowPref, 1.0f, 178f);
                    }
                }

                // 手腕定向：优先使用 21 点 HandLandmarker 的真实 3D 掌面基（精准分辨手心/手背朝向与竖指方向！）
                Transform idx1 = GetBone(map, "Index1" + suf);
                Transform mid1 = GetBone(map, "Middle1" + suf);
                Transform pnk1 = GetBone(map, "Pinky1" + suf);
                if (idx1 != null && mid1 != null && pnk1 != null)
                {
                    if (palm6 != null && palm6.Length >= 6)
                    {
                        Vector3 cf = new Vector3(-palm6[0], -palm6[1], -palm6[2]);
                        Vector3 ca = new Vector3(-palm6[3], -palm6[4], -palm6[5]);
                        if (mirror) { cf.x = -cf.x; ca.x = -ca.x; }
                        Vector3 tgtPalmF = charRoot.TransformDirection(cf);
                        Vector3 tgtAcross = charRoot.TransformDirection(ca);
                        Vector3 curPalmF = mid1.position - handTr.position;
                        Vector3 curAcross = pnk1.position - idx1.position;
                        if (tgtPalmF.sqrMagnitude > 0.0001f && tgtAcross.sqrMagnitude > 0.0001f
                            && curPalmF.sqrMagnitude > 0.00001f && curAcross.sqrMagnitude > 0.00001f)
                        {
                            // 先让前臂分摊 35% 的旋前/旋后滚转，避免翻掌心/手背时手腕拧成糖纸
                            Vector3 forearmAxis = (handTr.position - lArmTr.position);
                            if (forearmAxis.sqrMagnitude > 0.0001f)
                            {
                                forearmAxis.Normalize();
                                Vector3 curAProj = curAcross.normalized - forearmAxis * Vector3.Dot(curAcross.normalized, forearmAxis);
                                Vector3 tgtAProj = tgtAcross.normalized - forearmAxis * Vector3.Dot(tgtAcross.normalized, forearmAxis);
                                if (curAProj.sqrMagnitude > 0.02f && tgtAProj.sqrMagnitude > 0.02f)
                                {
                                    AlignBoneFrameDelta(st, trMap, baseLocals, restPose, "LowerArm" + suf,
                                        forearmAxis, curAProj.normalized,
                                        forearmAxis, tgtAProj.normalized, 0.40f, 178f);
                                }
                            }
                            curPalmF = mid1.position - handTr.position;
                            curAcross = pnk1.position - idx1.position;
                            if (curPalmF.sqrMagnitude > 0.00001f && curAcross.sqrMagnitude > 0.00001f)
                            {
                                AlignBoneFrameDelta(st, trMap, baseLocals, restPose, "Hand" + suf,
                                    curPalmF.normalized, curAcross.normalized,
                                    tgtPalmF.normalized, tgtAcross.normalized, 0.88f, 135f);
                            }
                        }
                    }
                    else if (v[iIdx] >= 0.62f && v[iPnk] >= 0.62f)
                    {
                        Vector3 tgtPalmF = ((p[iIdx] + p[iPnk]) * 0.5f) - p[iWri];
                        Vector3 curPalmF = mid1.position - handTr.position;
                        if (tgtPalmF.sqrMagnitude > 0.00005f && curPalmF.sqrMagnitude > 0.00001f)
                        {
                            if (handDetected)
                            {
                                Vector3 tgtAcross = p[iPnk] - p[iIdx];
                                Vector3 curAcross = pnk1.position - idx1.position;
                                if (tgtAcross.sqrMagnitude > 0.00005f && curAcross.sqrMagnitude > 0.00001f)
                                {
                                    AlignBoneFrameDelta(st, trMap, baseLocals, restPose, "Hand" + suf,
                                        curPalmF.normalized, curAcross.normalized,
                                        tgtPalmF.normalized, tgtAcross.normalized, 0.65f, 85f);
                                }
                            }
                            else
                            {
                                AimBoneDelta(st, trMap, baseLocals, restPose, "Hand" + suf, curPalmF.normalized, tgtPalmF.normalized, 0.55f, 65f);
                            }
                        }
                    }
                }
            }
        }

        private static void RetargetLegChain(CharPoseRigState st, Dictionary<string, BoneTransform> map,
            Dictionary<string, Transform> trMap, Dictionary<string, Quaternion> baseLocals,
            Dictionary<string, Quaternion> restPose, Transform charRoot, bool isLeft, Vector3[] p, float[] v,
            int iHip, int iKnee, int iAnk, int iToe, bool allowCross)
        {
            string suf = isLeft ? ".L" : ".R";
            if (v[iHip] < 0.50f || v[iKnee] < 0.50f) return;

            Transform uLegTr = GetBone(map, "UpperLeg" + suf);
            Transform lLegTr = GetBone(map, "LowerLeg" + suf);
            Transform footTr = GetBone(map, "Foot" + suf);
            Transform toesTr = GetBone(map, "Toes" + suf);
            if (uLegTr == null || lLegTr == null) return;

            Vector3 tgtThigh = p[iKnee] - p[iHip];
            if (tgtThigh.sqrMagnitude < 0.0001f) return;
            tgtThigh.Normalize();

            // 仅在站直下垂且未交叉时轻防阔腿裤误判穿模，抬腿/坐姿/高支膝完全放开不干涉！
            if (!allowCross)
            {
                Vector3 thLoc = charRoot.InverseTransformDirection(tgtThigh);
                if (thLoc.y < -0.55f)
                {
                    if (isLeft && thLoc.x > 0.25f) thLoc.x = 0.25f;
                    if (!isLeft && thLoc.x < -0.25f) thLoc.x = -0.25f;
                    tgtThigh = charRoot.TransformDirection(thLoc.normalized);
                }
            }

            Vector3 curThigh = lLegTr.position - uLegTr.position;
            if (curThigh.sqrMagnitude > 0.00001f)
                AimBoneDeltaSafe(st, trMap, baseLocals, restPose, "UpperLeg" + suf, curThigh.normalized, tgtThigh, charRoot.forward, 1.0f, 178f);

            if (v[iAnk] >= 0.50f && footTr != null)
            {
                Vector3 tgtShin = p[iAnk] - p[iKnee];
                if (tgtShin.sqrMagnitude > 0.0001f)
                {
                    tgtShin.Normalize();
                    Vector3 curShin = footTr.position - lLegTr.position;
                    if (curShin.sqrMagnitude > 0.00001f)
                    {
                        Vector3 kneePref = (-charRoot.forward - charRoot.up * 0.45f).normalized;
                        AimBoneDeltaSafe(st, trMap, baseLocals, restPose, "LowerLeg" + suf, curShin.normalized, tgtShin, kneePref, 1.0f, 178f);
                    }
                }

                if (v[iToe] >= 0.50f && toesTr != null)
                {
                    Vector3 tgtFoot = p[iToe] - p[iAnk];
                    Vector3 curFoot = toesTr.position - footTr.position;
                    if (tgtFoot.sqrMagnitude > 0.0001f && curFoot.sqrMagnitude > 0.00001f)
                        AimBoneDelta(st, trMap, baseLocals, restPose, "Foot" + suf, curFoot.normalized, tgtFoot.normalized, 0.85f, 95f);
                }
            }
        }

        // 将世界方向变换到骨骼 localRotation 右侧的预缩放局部空间 (R^-1 * P^-1 * v)，
        // 即使祖先或自身带有 Blender 镜像负缩放 (det < 0)，右乘 localRotation 也 100% 精确不反折！
        private static Vector3 WorldToBonePreScale(Transform tr, Vector3 worldVec)
        {
            Vector3 v = tr.InverseTransformVector(worldVec);
            return Vector3.Scale(v, tr.localScale);
        }

        private static void AimBoneDeltaSafe(CharPoseRigState st, Dictionary<string, Transform> trMap,
            Dictionary<string, Quaternion> baseLocals, Dictionary<string, Quaternion> restPose, string bn,
            Vector3 curDirW, Vector3 tgtDirW, Vector3 preferredMidW, float weight, float maxDeg)
        {
            Transform tr;
            if (!trMap.TryGetValue(bn, out tr) || tr == null) return;
            if (curDirW.sqrMagnitude < 0.00001f || tgtDirW.sqrMagnitude < 0.00001f) return;

            Vector3 fromL = WorldToBonePreScale(tr, curDirW);
            Vector3 toL = WorldToBonePreScale(tr, tgtDirW);
            if (fromL.sqrMagnitude < 0.00001f || toL.sqrMagnitude < 0.00001f) return;
            fromL.Normalize();
            toL.Normalize();

            Quaternion rawLocal;
            if (Vector3.Dot(fromL, toL) < -0.65f)
            {
                Vector3 prefL = WorldToBonePreScale(tr, preferredMidW);
                Vector3 midL = prefL - fromL * Vector3.Dot(prefL, fromL);
                if (midL.sqrMagnitude < 0.001f)
                    midL = Vector3.Cross(fromL, Mathf.Abs(Vector3.Dot(fromL, Vector3.up)) > 0.9f ? Vector3.right : Vector3.up);
                midL.Normalize();
                rawLocal = NormalizeQuat(Quaternion.FromToRotation(midL, toL) * Quaternion.FromToRotation(fromL, midL));
            }
            else
            {
                rawLocal = Quaternion.FromToRotation(fromL, toL);
            }
            Quaternion qLocal = Quaternion.Slerp(Quaternion.identity, rawLocal, Mathf.Clamp01(weight));
            ApplyLocalRightDeltaToBone(st, trMap, baseLocals, restPose, bn, qLocal, maxDeg);
        }

        private static void AimBoneDelta(CharPoseRigState st, Dictionary<string, Transform> trMap,
            Dictionary<string, Quaternion> baseLocals, Dictionary<string, Quaternion> restPose, string bn,
            Vector3 curDirW, Vector3 tgtDirW, float weight, float maxDeg)
        {
            Transform tr;
            if (!trMap.TryGetValue(bn, out tr) || tr == null) return;
            if (curDirW.sqrMagnitude < 0.00001f || tgtDirW.sqrMagnitude < 0.00001f) return;

            Vector3 fromL = WorldToBonePreScale(tr, curDirW);
            Vector3 toL = WorldToBonePreScale(tr, tgtDirW);
            if (fromL.sqrMagnitude < 0.00001f || toL.sqrMagnitude < 0.00001f) return;

            Quaternion rawLocal = Quaternion.FromToRotation(fromL.normalized, toL.normalized);
            Quaternion qLocal = Quaternion.Slerp(Quaternion.identity, rawLocal, Mathf.Clamp01(weight));
            ApplyLocalRightDeltaToBone(st, trMap, baseLocals, restPose, bn, qLocal, maxDeg);
        }

        private static void AlignBoneFrameDelta(CharPoseRigState st, Dictionary<string, Transform> trMap,
            Dictionary<string, Quaternion> baseLocals, Dictionary<string, Quaternion> restPose, string bn,
            Vector3 curFwd, Vector3 curUp, Vector3 tgtFwd, Vector3 tgtUp, float weight, float maxDeg)
        {
            Transform tr;
            if (!trMap.TryGetValue(bn, out tr) || tr == null) return;
            if (curFwd.sqrMagnitude < 0.00001f || curUp.sqrMagnitude < 0.00001f ||
                tgtFwd.sqrMagnitude < 0.00001f || tgtUp.sqrMagnitude < 0.00001f) return;

            Vector3 curFL = WorldToBonePreScale(tr, curFwd);
            Vector3 curUL = WorldToBonePreScale(tr, curUp);
            Vector3 tgtFL = WorldToBonePreScale(tr, tgtFwd);
            Vector3 tgtUL = WorldToBonePreScale(tr, tgtUp);
            if (curFL.sqrMagnitude < 0.00001f || curUL.sqrMagnitude < 0.00001f ||
                tgtFL.sqrMagnitude < 0.00001f || tgtUL.sqrMagnitude < 0.00001f) return;
            curFL.Normalize(); curUL.Normalize(); tgtFL.Normalize(); tgtUL.Normalize();
            if (Mathf.Abs(Vector3.Dot(curFL, curUL)) > 0.985f) return;
            if (Mathf.Abs(Vector3.Dot(tgtFL, tgtUL)) > 0.985f) return;

            Quaternion qCur = Quaternion.LookRotation(curFL, curUL);
            Quaternion qTgt = Quaternion.LookRotation(tgtFL, tgtUL);
            Quaternion rawLocal = NormalizeQuat(qTgt * Quaternion.Inverse(qCur));
            Quaternion qLocal = Quaternion.Slerp(Quaternion.identity, rawLocal, Mathf.Clamp01(weight));
            ApplyLocalRightDeltaToBone(st, trMap, baseLocals, restPose, bn, qLocal, maxDeg);
        }

        private static void ApplyLocalRightDeltaToBone(CharPoseRigState st, Dictionary<string, Transform> trMap,
            Dictionary<string, Quaternion> baseLocals, Dictionary<string, Quaternion> restPose,
            string bn, Quaternion qLocalRight, float maxAnatDeg)
        {
            Transform tr;
            Quaternion baseLocal;
            if (!trMap.TryGetValue(bn, out tr) || tr == null) return;
            if (!baseLocals.TryGetValue(bn, out baseLocal)) return;

            tr.localRotation = NormalizeQuat(tr.localRotation * qLocalRight);

            // 解剖角度上限相对「标准静息态 restPose」限位，避免被原本驼背/歪斜的动画拖回去！
            Quaternion refLocal = baseLocal;
            Quaternion restRot;
            if (restPose != null && restPose.TryGetValue(bn, out restRot))
                refLocal = restRot;

            Quaternion anatDelta = NormalizeQuat(Quaternion.Inverse(refLocal) * tr.localRotation);
            float ang = Quaternion.Angle(Quaternion.identity, anatDelta);
            if (ang > maxAnatDeg && ang > 0.01f)
            {
                anatDelta = Quaternion.Slerp(Quaternion.identity, anatDelta, maxAnatDeg / ang);
                tr.localRotation = NormalizeQuat(refLocal * anatDelta);
            }

            bool useRest = (restPose != null && restPose.ContainsKey(bn));
            Quaternion localDelta = useRest
                ? NormalizeQuat(Quaternion.Inverse(refLocal) * tr.localRotation)
                : NormalizeQuat(Quaternion.Inverse(baseLocal) * tr.localRotation);
            if (!useRest && Quaternion.Angle(Quaternion.identity, localDelta) < 0.05f) return;

            BonePoseDelta bd;
            if (!st.Bones.TryGetValue(bn, out bd) || bd == null)
            {
                bd = new BonePoseDelta();
                st.Bones[bn] = bd;
            }
            bd.LocalDelta = localDelta;
            bd.DisplayEuler = WrapEuler180(localDelta.eulerAngles);
            bd.UseRestBase = useRest;
        }

        public static void OpenPosesFolder()
        {
            try
            {
                string dir = PosesDirectory;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex)
            {
                SetNotice(ex.Message);
            }
        }

        public static bool LoadPosePreset(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi, PosePresetEntry entry, bool includeBaseAnim)
        {
            if (charGuid == 0UL || entry == null || string.IsNullOrEmpty(entry.FilePath)) return false;
            try
            {
                if (!File.Exists(entry.FilePath))
                {
                    SetNotice(PhotoStudioI18n.T("preset_msg_missing"));
                    RefreshPoseList();
                    return false;
                }

                string json = File.ReadAllText(entry.FilePath, Encoding.UTF8);
                SavedPoseDto dto = JsonConvert.DeserializeObject<SavedPoseDto>(json);
                if (dto == null)
                {
                    SetNotice(PhotoStudioI18n.T("preset_msg_invalid"));
                    return false;
                }

                ApplyPoseDto(charGuid, vis, photoUi, dto, includeBaseAnim);
                SetNotice(PhotoStudioI18n.T("preset_msg_loaded") + (string.IsNullOrEmpty(dto.Name) ? entry.DisplayName : dto.Name));
                PhotoStudioPlugin.LogBoth("[PoseRig] Loaded pose: " + entry.DisplayName + " (withBase=" + includeBaseAnim + ")");
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_load_err") + ex.Message);
                return false;
            }
        }

        public static bool DeletePosePreset(PosePresetEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.FilePath)) return false;
            try
            {
                if (File.Exists(entry.FilePath)) File.Delete(entry.FilePath);
                string tp = Path.ChangeExtension(entry.FilePath, ".png");
                if (File.Exists(tp)) { try { File.Delete(tp); } catch { } }
                string dn = entry.DisplayName;
                RefreshPoseList();
                SetNotice(PhotoStudioI18n.T("preset_msg_deleted") + dn);
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_del_err") + ex.Message);
                return false;
            }
        }

        private static string SanitizeFileName(string name)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool bad = false;
                for (int j = 0; j < invalid.Length; j++) { if (c == invalid[j]) { bad = true; break; } }
                sb.Append(bad ? '_' : c);
            }
            string res = sb.ToString().Trim().TrimEnd('.');
            return string.IsNullOrEmpty(res) ? "pose" : res;
        }

        private static Quaternion NormalizeQuat(Quaternion q)
        {
            float m = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (m < 0.00001f) return Quaternion.identity;
            float inv = 1f / Mathf.Sqrt(m);
            return new Quaternion(q.x * inv, q.y * inv, q.z * inv, q.w * inv);
        }

        private static Vector3 WrapEuler180(Vector3 e)
        {
            return new Vector3(Wrap180(e.x), Wrap180(e.y), Wrap180(e.z));
        }

        public static float Wrap180(float deg)
        {
            while (deg > 180f) deg -= 360f;
            while (deg < -180f) deg += 360f;
            return deg;
        }
    }

    [HarmonyPatch(typeof(UpdateCharacterBoneDeformations), "Update")]
    internal static class PhotoStudioPoseRigPreUpdatePatch
    {
        [HarmonyPriority(Priority.High)]
        private static void Prefix()
        {
            try { PhotoStudioPoseRig.BeginFrameRestore(); }
            catch (Exception ex) { PhotoStudioPoseRig.LastError = "Pre:" + ex.Message; }
        }
    }

    [HarmonyPatch(typeof(UpdateCharacterBoneDeformations), "LateUpdate")]
    internal static class PhotoStudioPoseRigLatePatch
    {
        // Priority 350: 在 ParaFaceLab 捏脸 (400) 之后、LookAt 注视镜头 (200) 与 RimLight 轮廓光 (0) 之前执行！
        [HarmonyPriority(350)]
        private static void Postfix()
        {
            try
            {
                PhotoStudioPoseRig.BeginFrameRestore();
                PhotoStudioPlugin.DrainPoseBridgeInLateUpdate();
                PhotoStudioPoseRig.ApplyAllInPhotoMode();
            }
            catch (Exception ex) { PhotoStudioPoseRig.LastError = "Late:" + ex.Message; }
        }
    }
}
