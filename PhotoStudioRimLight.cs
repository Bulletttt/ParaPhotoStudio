// PhotoStudioRimLight.cs —— v1.0.1 永劫无间同款角色菲涅尔轮廓光引擎（双通道独立轮廓灯 1 / 轮廓灯 2）
// 原理：使用 Paralives 内置 URP Additive 粒子着色器在角色不透明蒙皮网格外 0.6mm 实时构建 HDR 菲涅尔轮廓光壳，
// 仅精准勾勒人物发丝、下颌线、肩膀与衣摆边缘，零背景墙溢出，且高强度 HDR 可自然触发 URP ACES 泛光金边！
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace ParaPhotoStudio
{
    public sealed class RimLightSlot
    {
        public bool Enabled;
        public float AngleDeg;      // 相对镜头水平方向 -180 ~ +180°（-90°=左侧, +90°=右侧）
        public float ElevationDeg;  // 上下仰角 -75 ~ +75°（正值=顶侧发丝光）
        public float Width;         // 边缘宽度 0.05 ~ 1.00
        public float Sharpness;     // 边缘清晰 0.05 ~ 0.98
        public float Coverage;      // 光面范围 0.05 ~ 1.00（1.0 = 全周 360° 轮廓）
        public float Intensity;     // HDR 灯光强度 0.0 ~ 6.0
        public Color Color;
    }

    public static class PhotoStudioRimLight
    {
        public static bool ApplyToAllNearby = true; // true = 近景全部角色, false = 仅当前目标角色
        public static int SelectedRim = 0;          // 0 = 轮廓灯 1, 1 = 轮廓灯 2
        public static string LastError = "";

        public static readonly RimLightSlot[] Slots = new RimLightSlot[]
        {
            new RimLightSlot
            {
                Enabled = false,
                AngleDeg = -75f,
                ElevationDeg = 28f,
                Width = 0.34f,
                Sharpness = 0.58f,
                Coverage = 0.48f,
                Intensity = 0.90f,
                Color = new Color(1.00f, 0.80f, 0.48f, 1f) // 炽金暖落日轮廓
            },
            new RimLightSlot
            {
                Enabled = false,
                AngleDeg = 82f,
                ElevationDeg = 18f,
                Width = 0.32f,
                Sharpness = 0.56f,
                Coverage = 0.44f,
                Intensity = 0.80f,
                Color = new Color(0.46f, 0.84f, 1.00f, 1f) // 冷青月光轮廓
            }
        };

        private sealed class ShellEntry
        {
            public SkinnedMeshRenderer SrcSmr;
            public GameObject ShellGo;
            public MeshFilter Mf;
            public MeshRenderer Mr;
            public Mesh BakedMesh;
            public Color[] Colors;
            public Material[] SlotMats;
            public int LastSeenFrame;
        }

        private static readonly Dictionary<int, ShellEntry> Shells = new Dictionary<int, ShellEntry>();
        private static Material _rimAdditiveMat = null;
        private static Material _invisibleMat = null;
        private static readonly List<int> _staleIds = new List<int>(32);

        public static bool AnyEnabled
        {
            get
            {
                for (int i = 0; i < Slots.Length; i++)
                {
                    if (Slots[i].Enabled && Slots[i].Intensity > 0.005f) return true;
                }
                return false;
            }
        }

        public static void ResetSessionDiag()
        {
            LastError = "";
        }

        public static void ResetDefaults()
        {
            Slots[0].Enabled = false;
            Slots[0].AngleDeg = -75f;
            Slots[0].ElevationDeg = 28f;
            Slots[0].Width = 0.34f;
            Slots[0].Sharpness = 0.58f;
            Slots[0].Coverage = 0.48f;
            Slots[0].Intensity = 0.90f;
            Slots[0].Color = new Color(1.00f, 0.80f, 0.48f, 1f);

            Slots[1].Enabled = false;
            Slots[1].AngleDeg = 82f;
            Slots[1].ElevationDeg = 18f;
            Slots[1].Width = 0.32f;
            Slots[1].Sharpness = 0.56f;
            Slots[1].Coverage = 0.44f;
            Slots[1].Intensity = 0.80f;
            Slots[1].Color = new Color(0.46f, 0.84f, 1.00f, 1f);

            DestroyAll();
        }

        public static void ApplyPresetRim(int presetIdx)
        {
            if (presetIdx == 4)
            {
                ResetDefaults();
                return;
            }
            if (presetIdx == 0)
            {
                // 伦勃朗：左侧克制冷蓝轮廓边
                SetRim(0, true, -105f, 26f, 0.40f, 0.58f, 0.48f, 1.25f, new Color(0.62f, 0.84f, 1.00f, 1f));
                Slots[1].Enabled = false;
            }
            else if (presetIdx == 1)
            {
                // 落日暖调：炽金夕阳发丝与肩背高光轮廓
                SetRim(0, true, 78f, 32f, 0.48f, 0.64f, 0.58f, 2.10f, new Color(1.00f, 0.72f, 0.34f, 1f));
                Slots[1].Enabled = false;
            }
            else if (presetIdx == 2)
            {
                // 暗调青金：冷青轮廓边 + 暖琥珀微光
                SetRim(0, true, -96f, 22f, 0.44f, 0.62f, 0.52f, 1.75f, new Color(0.36f, 0.84f, 0.88f, 1f));
                Slots[1].Enabled = false;
            }
            else if (presetIdx == 3)
            {
                // 冷绿逆光：高强暖金双侧逆光发丝轮廓
                SetRim(0, true, 115f, 36f, 0.50f, 0.66f, 0.64f, 2.30f, new Color(1.00f, 0.88f, 0.62f, 1f));
                Slots[1].Enabled = false;
            }
            else if (presetIdx == 5)
            {
                // 赛博霓虹：左青蓝 + 右洋红双色轮廓撞色！
                SetRim(0, true, -88f, 20f, 0.48f, 0.68f, 0.54f, 2.20f, new Color(0.28f, 0.90f, 1.00f, 1f));
                SetRim(1, true, 88f, 18f, 0.46f, 0.66f, 0.52f, 2.10f, new Color(1.00f, 0.30f, 0.72f, 1f));
            }
        }

        private static void SetRim(int idx, bool on, float ang, float elev, float width, float sharp, float cov, float inten, Color col)
        {
            RimLightSlot s = Slots[idx];
            s.Enabled = on;
            s.AngleDeg = ang;
            s.ElevationDeg = elev;
            s.Width = width;
            s.Sharpness = sharp;
            s.Coverage = cov;
            s.Intensity = inten;
            s.Color = col;
        }

        private static bool EnsureMaterials()
        {
            if (_rimAdditiveMat != null) return true;

            Shader sh = Shader.Find("Universal Render Pipeline/Particles/Unlit");
            if (sh == null) sh = Shader.Find("Sprites/Default");
            if (sh == null) sh = Shader.Find("Universal Render Pipeline/Unlit");
            if (sh == null)
            {
                LastError = "Rim shader not found";
                return false;
            }

            _rimAdditiveMat = new Material(sh);
            _rimAdditiveMat.name = "__PPS_FresnelRimMat";
            _rimAdditiveMat.SetColor("_BaseColor", Color.white);
            if (_rimAdditiveMat.HasProperty("_Color")) _rimAdditiveMat.SetColor("_Color", Color.white);
            if (_rimAdditiveMat.HasProperty("_Surface")) _rimAdditiveMat.SetFloat("_Surface", 1f);
            if (_rimAdditiveMat.HasProperty("_Blend")) _rimAdditiveMat.SetFloat("_Blend", 2f);
            if (_rimAdditiveMat.HasProperty("_ColorMode")) _rimAdditiveMat.SetFloat("_ColorMode", 0f);
            if (_rimAdditiveMat.HasProperty("_SrcBlend")) _rimAdditiveMat.SetFloat("_SrcBlend", (float)BlendMode.One);
            if (_rimAdditiveMat.HasProperty("_DstBlend")) _rimAdditiveMat.SetFloat("_DstBlend", (float)BlendMode.One);
            if (_rimAdditiveMat.HasProperty("_SrcBlendAlpha")) _rimAdditiveMat.SetFloat("_SrcBlendAlpha", (float)BlendMode.Zero);
            if (_rimAdditiveMat.HasProperty("_DstBlendAlpha")) _rimAdditiveMat.SetFloat("_DstBlendAlpha", (float)BlendMode.One);
            if (_rimAdditiveMat.HasProperty("_ZWrite")) _rimAdditiveMat.SetFloat("_ZWrite", 0f);
            if (_rimAdditiveMat.HasProperty("_Cull")) _rimAdditiveMat.SetFloat("_Cull", (float)CullMode.Back);
            _rimAdditiveMat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            _rimAdditiveMat.SetOverrideTag("RenderType", "Transparent");
            _rimAdditiveMat.renderQueue = 3050;

            _invisibleMat = new Material(sh);
            _invisibleMat.name = "__PPS_RimSkipSlotMat";
            _invisibleMat.SetColor("_BaseColor", Color.clear);
            if (_invisibleMat.HasProperty("_Color")) _invisibleMat.SetColor("_Color", Color.clear);
            if (_invisibleMat.HasProperty("_Surface")) _invisibleMat.SetFloat("_Surface", 1f);
            if (_invisibleMat.HasProperty("_SrcBlend")) _invisibleMat.SetFloat("_SrcBlend", (float)BlendMode.Zero);
            if (_invisibleMat.HasProperty("_DstBlend")) _invisibleMat.SetFloat("_DstBlend", (float)BlendMode.One);
            if (_invisibleMat.HasProperty("_ZWrite")) _invisibleMat.SetFloat("_ZWrite", 0f);
            _invisibleMat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            _invisibleMat.SetOverrideTag("RenderType", "Transparent");
            _invisibleMat.renderQueue = 3050;

            return true;
        }

        public static void UpdateRimLights(bool photoModeActive, Camera cam, CharacterVisual focusVisual)
        {
            if (!photoModeActive || !AnyEnabled || cam == null)
            {
                if (Shells.Count > 0) DestroyAll();
                return;
            }
            if (PhotoStudioPlugin.CompareOriginalActive)
            {
                foreach (var kv in Shells)
                {
                    if (kv.Value != null && kv.Value.Mr != null && kv.Value.Mr.enabled)
                        kv.Value.Mr.enabled = false;
                }
                return;
            }
            foreach (var kv in Shells)
            {
                if (kv.Value != null && kv.Value.Mr != null && !kv.Value.Mr.enabled)
                    kv.Value.Mr.enabled = true;
            }

            try
            {
                if (!EnsureMaterials()) return;

                CharacterManager cm = CharacterManager.Instance;
                if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;

                // 计算相对当前镜头水平朝向的两盏轮廓灯方向
                Vector3 camPos = cam.transform.position;
                Vector3 camFwdH = cam.transform.forward;
                camFwdH.y = 0f;
                if (camFwdH.sqrMagnitude < 0.0001f) camFwdH = Vector3.forward;
                else camFwdH.Normalize();
                Vector3 camRightH = Vector3.Cross(Vector3.up, camFwdH).normalized;

                bool r0On = Slots[0].Enabled && Slots[0].Intensity > 0.005f;
                bool r1On = Slots[1].Enabled && Slots[1].Intensity > 0.005f;

                Vector3 dir0 = r0On ? ComputeRimDirection(Slots[0], camFwdH, camRightH) : Vector3.up;
                Vector3 dir1 = r1On ? ComputeRimDirection(Slots[1], camFwdH, camRightH) : Vector3.up;

                bool linearSpace = (QualitySettings.activeColorSpace == UnityEngine.ColorSpace.Linear);
                const float hdrScale = 0.42f; // 适配 URP ACES + Bloom 阈值，默认细腻勾边不烧白，拉高再触发柔光泛光
                Color col0 = r0On ? (linearSpace ? Slots[0].Color.linear : Slots[0].Color) * (Slots[0].Intensity * hdrScale) : Color.black;
                Color col1 = r1On ? (linearSpace ? Slots[1].Color.linear : Slots[1].Color) * (Slots[1].Intensity * hdrScale) : Color.black;

                float edge0A, edge0B, cov0A, cov0B;
                ComputeRimThresholds(Slots[0], out edge0A, out edge0B, out cov0A, out cov0B);
                float edge1A, edge1B, cov1A, cov1B;
                ComputeRimThresholds(Slots[1], out edge1A, out edge1B, out cov1A, out cov1B);
                bool full0 = Slots[0].Coverage >= 0.98f;
                bool full1 = Slots[1].Coverage >= 0.98f;

                int frame = Time.frameCount;

                foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
                {
                    CharacterVisual vis = kv.Value;
                    if (vis == null || !vis.gameObject.activeInHierarchy) continue;

                    if (!ApplyToAllNearby)
                    {
                        if (focusVisual == null || vis != focusVisual) continue;
                    }
                    else
                    {
                        if ((vis.transform.position - camPos).sqrMagnitude > 14f * 14f) continue;
                    }

                    SkinnedMeshRenderer[] smrs = vis.GetComponentsInChildren<SkinnedMeshRenderer>(false);
                    for (int i = 0; i < smrs.Length; i++)
                    {
                        SkinnedMeshRenderer smr = smrs[i];
                        if (smr == null || !smr.enabled || !smr.gameObject.activeInHierarchy) continue;
                        if (smr.sharedMesh == null) continue;
                        string gname = smr.gameObject.name;
                        if (gname == "__PPS_CharDepthProxy" || gname.StartsWith("__PPS_RimShell", StringComparison.Ordinal))
                            continue;

                        Material[] srcMats = smr.sharedMaterials;
                        if (srcMats == null || srcMats.Length == 0) continue;

                        bool hasOpaqueSlot = false;
                        for (int m = 0; m < srcMats.Length; m++)
                        {
                            if (IsOpaqueCharacterMaterial(srcMats[m])) { hasOpaqueSlot = true; break; }
                        }
                        if (!hasOpaqueSlot) continue;

                        int id = smr.GetInstanceID();
                        ShellEntry entry;
                        if (!Shells.TryGetValue(id, out entry) || entry == null || entry.ShellGo == null || entry.BakedMesh == null)
                        {
                            entry = CreateShell(smr, srcMats);
                            if (entry == null) continue;
                            Shells[id] = entry;
                        }
                        else if (entry.SlotMats == null || entry.SlotMats.Length != srcMats.Length)
                        {
                            RebuildSlotMaterials(entry, srcMats);
                        }

                        entry.LastSeenFrame = frame;
                        UpdateShellMesh(entry, camPos,
                            r0On, dir0, col0, edge0A, edge0B, cov0A, cov0B, full0,
                            r1On, dir1, col1, edge1A, edge1B, cov1A, cov1B, full1);
                    }
                }

                // 清理本帧未覆盖到的过期壳（切换目标、角色走远或换装）
                _staleIds.Clear();
                foreach (var kv in Shells)
                {
                    if (kv.Value == null || kv.Value.LastSeenFrame != frame || kv.Value.SrcSmr == null)
                        _staleIds.Add(kv.Key);
                }
                for (int i = 0; i < _staleIds.Count; i++)
                {
                    int sid = _staleIds[i];
                    ShellEntry e;
                    if (Shells.TryGetValue(sid, out e))
                    {
                        DestroyShellEntry(e);
                        Shells.Remove(sid);
                    }
                }

                LastError = "";
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + ": " + ex.Message;
            }
        }

        private static Vector3 ComputeRimDirection(RimLightSlot s, Vector3 camFwdH, Vector3 camRightH)
        {
            // AngleDeg: -90° = 屏幕左侧来光, +90° = 屏幕右侧来光, 0° = 背后正中来光
            float aRad = s.AngleDeg * Mathf.Deg2Rad;
            float eRad = s.ElevationDeg * Mathf.Deg2Rad;
            float cosE = Mathf.Cos(eRad);
            Vector3 horiz = camFwdH * Mathf.Cos(aRad) + camRightH * Mathf.Sin(aRad);
            Vector3 dir = horiz * cosE + Vector3.up * Mathf.Sin(eRad);
            return dir.sqrMagnitude > 0.0001f ? dir.normalized : Vector3.up;
        }

        private static void ComputeRimThresholds(RimLightSlot s, out float edgeA, out float edgeB, out float covA, out float covB)
        {
            float w = Mathf.Clamp(s.Width, 0.05f, 1.0f);
            float sh = Mathf.Clamp(s.Sharpness, 0.05f, 0.98f);
            float cov = Mathf.Clamp(s.Coverage, 0.05f, 1.0f);

            float edgeCenter = Mathf.Lerp(0.96f, 0.56f, w);
            float feather = Mathf.Lerp(0.28f, 0.025f, sh);
            edgeA = Mathf.Clamp01(edgeCenter - feather);
            edgeB = Mathf.Clamp(edgeCenter + feather, edgeA + 0.01f, 1.0f);

            float covCenter = Mathf.Lerp(0.72f, -0.85f, cov);
            float covFeather = Mathf.Lerp(0.24f, 0.50f, cov);
            covA = covCenter - covFeather;
            covB = covCenter + covFeather;
        }

        private static bool IsOpaqueCharacterMaterial(Material mat)
        {
            if (mat == null || mat.shader == null) return false;
            string rt = mat.GetTag("RenderType", false, "");
            if (string.Equals(rt, "Transparent", StringComparison.OrdinalIgnoreCase))
                return false;
            string sn = mat.shader.name ?? "";
            if (sn.IndexOf("Glass", StringComparison.OrdinalIgnoreCase) >= 0
                || sn.IndexOf("Shadow", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return true;
        }

        private static ShellEntry CreateShell(SkinnedMeshRenderer smr, Material[] srcMats)
        {
            GameObject go = new GameObject("__PPS_RimShell_" + smr.GetInstanceID());
            go.layer = smr.gameObject.layer;

            MeshFilter mf = go.AddComponent<MeshFilter>();
            MeshRenderer mr = go.AddComponent<MeshRenderer>();
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = LightProbeUsage.Off;
            mr.reflectionProbeUsage = ReflectionProbeUsage.Off;

            Mesh baked = new Mesh();
            baked.name = "__PPS_RimBaked_" + smr.GetInstanceID();
            baked.MarkDynamic();
            mf.sharedMesh = baked;

            ShellEntry e = new ShellEntry
            {
                SrcSmr = smr,
                ShellGo = go,
                Mf = mf,
                Mr = mr,
                BakedMesh = baked
            };
            RebuildSlotMaterials(e, srcMats);
            return e;
        }

        private static void RebuildSlotMaterials(ShellEntry e, Material[] srcMats)
        {
            Material[] mats = new Material[srcMats.Length];
            for (int i = 0; i < srcMats.Length; i++)
                mats[i] = IsOpaqueCharacterMaterial(srcMats[i]) ? _rimAdditiveMat : _invisibleMat;
            e.SlotMats = mats;
            e.Mr.sharedMaterials = mats;
        }

        private static void UpdateShellMesh(
            ShellEntry e, Vector3 camPos,
            bool r0On, Vector3 dir0, Color col0, float edge0A, float edge0B, float cov0A, float cov0B, bool full0,
            bool r1On, Vector3 dir1, Color col1, float edge1A, float edge1B, float cov1A, float cov1B, bool full1)
        {
            SkinnedMeshRenderer smr = e.SrcSmr;
            Mesh mesh = e.BakedMesh;

            // useScale = true：烘焙后的顶点已包含所有缩放（含 ParaFaceLab 捏脸与身高对齐）
            smr.BakeMesh(mesh, true);

            Transform st = smr.transform;
            Vector3 worldOrigin = st.position;
            Quaternion worldRot = st.rotation;

            Transform gt = e.ShellGo.transform;
            gt.position = worldOrigin;
            gt.rotation = worldRot;
            gt.localScale = Vector3.one;

            Vector3[] verts = mesh.vertices;
            int n = verts != null ? verts.Length : 0;
            if (n == 0) return;

            Vector3[] norms = mesh.normals;
            if (norms == null || norms.Length != n)
            {
                mesh.RecalculateNormals();
                norms = mesh.normals;
                if (norms == null || norms.Length != n) return;
            }

            if (e.Colors == null || e.Colors.Length != n)
                e.Colors = new Color[n];
            Color[] colors = e.Colors;

            // 将相机位置和轮廓光方向变换到网格局部无缩放空间，彻底免去逐顶点四元数旋转开销！
            Quaternion invRot = Quaternion.Inverse(worldRot);
            Vector3 localCam = invRot * (camPos - worldOrigin);
            Vector3 localDir0 = r0On ? (invRot * dir0).normalized : Vector3.up;
            Vector3 localDir1 = r1On ? (invRot * dir1).normalized : Vector3.up;

            float invEdge0 = 1f / Mathf.Max(0.001f, edge0B - edge0A);
            float invCov0 = 1f / Mathf.Max(0.001f, cov0B - cov0A);
            float invEdge1 = 1f / Mathf.Max(0.001f, edge1B - edge1A);
            float invCov1 = 1f / Mathf.Max(0.001f, cov1B - cov1A);

            const float push = 0.0006f; // 0.6 mm 沿法线微推，零 Z-Fighting 闪烁

            for (int i = 0; i < n; i++)
            {
                Vector3 v = verts[i];
                Vector3 nn = norms[i];
                float nLenSq = nn.x * nn.x + nn.y * nn.y + nn.z * nn.z;
                if (nLenSq > 1e-8f)
                {
                    float invN = 1f / Mathf.Sqrt(nLenSq);
                    nn.x *= invN; nn.y *= invN; nn.z *= invN;
                }
                else
                {
                    colors[i] = Color.clear;
                    continue;
                }

                // 微推避免与原皮肤/衣物深度打架
                verts[i] = new Vector3(v.x + nn.x * push, v.y + nn.y * push, v.z + nn.z * push);

                float vx = localCam.x - v.x;
                float vy = localCam.y - v.y;
                float vz = localCam.z - v.z;
                float vLenSq = vx * vx + vy * vy + vz * vz;
                if (vLenSq <= 1e-8f)
                {
                    colors[i] = Color.clear;
                    continue;
                }
                float invV = 1f / Mathf.Sqrt(vLenSq);
                float ndv = (nn.x * vx + nn.y * vy + nn.z * vz) * invV;
                if (ndv < 0f) ndv = 0f;
                else if (ndv > 1f) ndv = 1f;
                float fresnel = 1f - ndv;

                float r = 0f, g = 0f, b = 0f, a = 0f;

                if (r0On)
                {
                    float tE = (fresnel - edge0A) * invEdge0;
                    if (tE > 0f)
                    {
                        if (tE > 1f) tE = 1f;
                        float rim = tE * tE * (3f - 2f * tE);
                        rim *= (fresnel * fresnel * fresnel); // 三次方掠射衰减：紧贴最外沿发丝/衣边勾丝，不涂花平展肩领
                        float dMask = 1f;
                        if (!full0)
                        {
                            float ndl = nn.x * localDir0.x + nn.y * localDir0.y + nn.z * localDir0.z;
                            float tC = (ndl - cov0A) * invCov0;
                            if (tC <= 0f) dMask = 0f;
                            else if (tC < 1f) dMask = tC * tC * (3f - 2f * tC);
                        }
                        float w = rim * dMask;
                        if (w > 0.0005f)
                        {
                            r += col0.r * w;
                            g += col0.g * w;
                            b += col0.b * w;
                            a += w;
                        }
                    }
                }

                if (r1On)
                {
                    float tE = (fresnel - edge1A) * invEdge1;
                    if (tE > 0f)
                    {
                        if (tE > 1f) tE = 1f;
                        float rim = tE * tE * (3f - 2f * tE);
                        rim *= (fresnel * fresnel * fresnel); // 三次方掠射衰减：紧贴最外沿发丝/衣边勾丝，不涂花平展肩领
                        float dMask = 1f;
                        if (!full1)
                        {
                            float ndl = nn.x * localDir1.x + nn.y * localDir1.y + nn.z * localDir1.z;
                            float tC = (ndl - cov1A) * invCov1;
                            if (tC <= 0f) dMask = 0f;
                            else if (tC < 1f) dMask = tC * tC * (3f - 2f * tC);
                        }
                        float w = rim * dMask;
                        if (w > 0.0005f)
                        {
                            r += col1.r * w;
                            g += col1.g * w;
                            b += col1.b * w;
                            a += w;
                        }
                    }
                }

                colors[i] = new Color(r, g, b, a > 1f ? 1f : a);
            }

            mesh.vertices = verts;
            mesh.colors = colors;
        }

        private static void DestroyShellEntry(ShellEntry e)
        {
            if (e == null) return;
            if (e.BakedMesh != null)
            {
                try { UnityEngine.Object.Destroy(e.BakedMesh); } catch { }
                e.BakedMesh = null;
            }
            if (e.ShellGo != null)
            {
                try { UnityEngine.Object.Destroy(e.ShellGo); } catch { }
                e.ShellGo = null;
            }
        }

        public static void DestroyAll()
        {
            if (Shells.Count > 0)
            {
                foreach (var kv in Shells)
                    DestroyShellEntry(kv.Value);
                Shells.Clear();
            }
            if (_rimAdditiveMat != null)
            {
                try { UnityEngine.Object.Destroy(_rimAdditiveMat); } catch { }
                _rimAdditiveMat = null;
            }
            if (_invisibleMat != null)
            {
                try { UnityEngine.Object.Destroy(_invisibleMat); } catch { }
                _invisibleMat = null;
            }
        }
    }

    // 紧接在 UpdateCharacterBoneDeformations.LateUpdate（含 ParaFaceLab 捏脸骨骼 + PhotoStudioLookAt 注视转头）之后烘焙，
    // 确保轮廓光壳 100% 贴合最终姿态与表情，零 1 帧滞后残影！
    [HarmonyPatch(typeof(UpdateCharacterBoneDeformations), "LateUpdate")]
    internal static class PpsRimLightLateUpdatePatch
    {
        [HarmonyPriority(Priority.Last)]
        private static void Postfix()
        {
            if (!PhotoStudioPlugin.InPhotoMode) return;
            try
            {
                PhotoStudioRimLight.UpdateRimLights(
                    true,
                    PhotoStudioPlugin.GetActiveCamera(),
                    PhotoStudioPlugin.CurrentFocusVisual);
            }
            catch { }
        }
    }
}
