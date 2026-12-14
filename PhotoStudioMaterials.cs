// PhotoStudioMaterials.cs —— v0.5.1 相机模式角色写实 PBR 光照引擎
// 仅在相机模式开启时临时替换角色材质为写实 PBR 光照（复用游戏烘焙好的 _BaseMap 与 _TextureNormal 法线贴图），
// 关闭开关或退出相机模式 100% 原样恢复原始材质，不触碰存档与正常游玩画面。
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace ParaPhotoStudio
{
    public static class PhotoStudioMaterials
    {
        public static bool Enabled = false;
        public static float Smoothness = 0.38f;   // 0.00 ~ 0.85（柔和皮肤与布料反光光泽）
        public static float NormalScale = 0.90f;  // 0.00 ~ 2.00
        public static float Metallic = 0.00f;     // 0.00 ~ 0.35

        public static int ActiveRendererCount = 0;
        public static string ActiveShaderUsed = "";
        public static string LastError = "";

        private sealed class RendererBackup
        {
            public Renderer Rend;
            public Material[] OrigSharedMaterials;
            public Material[] PbrMaterials;
            public bool[] SlotIsPbr;
            public bool[] SlotHasNormal;
            public bool[] SlotUsingParaLit;
        }

        private static readonly Dictionary<int, RendererBackup> Backups = new Dictionary<int, RendererBackup>();
        private static bool _loggedOnce = false;

        public static void ResetSessionDiag()
        {
            _loggedOnce = false;
            LastError = "";
        }

        public static void ResetSettings()
        {
            Enabled = false;
            Smoothness = 0.38f;
            NormalScale = 0.90f;
            Metallic = 0.00f;
            RestoreAll();
        }

        internal static Shader ResolveRealisticShader(out bool isParaNativeLit)
        {
            isParaNativeLit = false;

            // 1) 优先使用 Unity 6 URP 原生写实 PBR Lit（无卡通阶梯分界线、无黑描边、原生含 DepthOnly + DepthNormals）
            Shader urpLit = Shader.Find("Universal Render Pipeline/Lit");
            if (urpLit != null) return urpLit;

            // 2) 回退到 Paralives 内置 MaterialReferences 的 Lit 变体（ShaderType.Simple + ShaderLightingMethod.Lit）
            try
            {
                Material refMat = MaterialCreationUtils.GetReferenceMaterial(
                    ShaderType.Simple, ZoneDefinition.None, ShaderLightingMethod.Lit,
                    false, false, false, false, false);
                if (refMat != null && refMat.shader != null)
                {
                    isParaNativeLit = true;
                    return refMat.shader;
                }
            }
            catch { }

            // 3) 兜底遍历 MaterialReferences.MaterialDictionary 寻找任意非透明 Lit 着色器
            try
            {
                MaterialReferences mr = MaterialReferences.Instance;
                if (mr != null && mr.MaterialDictionary != null)
                {
                    foreach (var kv in mr.MaterialDictionary)
                    {
                        Material m = kv.Value;
                        if (m == null || m.shader == null) continue;
                        string sn = m.shader.name ?? "";
                        if (sn.IndexOf("Lit", StringComparison.OrdinalIgnoreCase) >= 0
                            && sn.IndexOf("Toon", StringComparison.OrdinalIgnoreCase) < 0
                            && sn.IndexOf("Unlit", StringComparison.OrdinalIgnoreCase) < 0
                            && sn.IndexOf("Glass", StringComparison.OrdinalIgnoreCase) < 0
                            && sn.IndexOf("Water", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            isParaNativeLit = true;
                            return m.shader;
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        public static void UpdateMaterials(bool photoModeActive, Camera cam)
        {
            if (!photoModeActive || !Enabled)
            {
                if (Backups.Count > 0) RestoreAll();
                ActiveRendererCount = 0;
                return;
            }

            try
            {
                bool isParaLit;
                Shader targetShader = ResolveRealisticShader(out isParaLit);
                if (targetShader == null)
                {
                    LastError = "未找到可用的写实光照着色器";
                    ActiveRendererCount = 0;
                    return;
                }
                ActiveShaderUsed = targetShader.name;

                CharacterManager cm = CharacterManager.Instance;
                if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null)
                {
                    ActiveRendererCount = 0;
                    return;
                }

                Vector3 cPos = cam != null ? cam.transform.position : Vector3.zero;
                int appliedCount = 0;

                foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
                {
                    CharacterVisual vis = kv.Value;
                    if (vis == null || !vis.gameObject.activeInHierarchy) continue;
                    if (cam != null && (vis.transform.position - cPos).sqrMagnitude > 14f * 14f) continue;

                    Renderer[] rends = vis.GetComponentsInChildren<Renderer>(false);
                    for (int i = 0; i < rends.Length; i++)
                    {
                        Renderer r = rends[i];
                        if (r == null || !r.enabled) continue;
                        if (r.gameObject.name == "__PPS_CharDepthProxy") continue;
                        if (!(r is SkinnedMeshRenderer) && !(r is MeshRenderer)) continue;

                        int id = r.GetInstanceID();
                        RendererBackup bak;
                        if (!Backups.TryGetValue(id, out bak) || bak == null || bak.Rend == null)
                        {
                            bak = CreatePbrBackup(vis, r, targetShader, isParaLit);
                            if (bak == null) continue;
                            Backups[id] = bak;
                            r.sharedMaterials = bak.PbrMaterials;
                        }
                        else
                        {
                            // 仅更新滑块参数，并用零分配的 sharedMaterial 校验材质是否被游戏重建
                            UpdateBackupParams(bak);
                            if (bak.PbrMaterials.Length > 0 && bak.SlotIsPbr[0] && r.sharedMaterial != bak.PbrMaterials[0])
                                r.sharedMaterials = bak.PbrMaterials;
                        }

                        appliedCount++;
                    }
                }

                ActiveRendererCount = appliedCount;
                LastError = "";

                if (!_loggedOnce && appliedCount > 0)
                {
                    _loggedOnce = true;
                    PhotoStudioPlugin.LogBoth("[PBR] Active! shader=" + ActiveShaderUsed
                        + " isParaLit=" + isParaLit + " renderers=" + appliedCount
                        + " smooth=" + Smoothness.ToString("0.00") + " normal=" + NormalScale.ToString("0.00"));
                }
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + ": " + ex.Message;
                PhotoStudioPlugin.LogBoth("[PBR][ERR] " + ex);
            }
        }

        private static RendererBackup CreatePbrBackup(CharacterVisual vis, Renderer r, Shader targetShader, bool isParaLit)
        {
            Material[] orig = r.sharedMaterials;
            if (orig == null || orig.Length == 0) return null;

            Material highlightMat = null;
            try { highlightMat = vis.HighlightMaterial; } catch { }

            Material[] pbrArr = new Material[orig.Length];
            bool[] isPbrSlot = new bool[orig.Length];
            bool[] hasNormSlot = new bool[orig.Length];
            bool[] paraLitSlot = new bool[orig.Length];
            bool anyConverted = false;

            for (int s = 0; s < orig.Length; s++)
            {
                Material m = orig[s];
                if (m == null || m == highlightMat || ShouldSkipMaterial(m))
                {
                    pbrArr[s] = m;
                    continue;
                }

                Texture albedo = GetAlbedoTexture(m);
                Texture normal = GetNormalTexture(m);
                Texture smoothMap = m.HasProperty("_TextureSmoothness") ? m.GetTexture("_TextureSmoothness") : null;

                if (albedo == null && !isParaLit)
                {
                    pbrArr[s] = m;
                    continue;
                }

                Material nm;
                if (isParaLit)
                {
                    nm = new Material(m);
                    nm.shader = targetShader;
                    if (nm.HasProperty("_OutlineWidth")) nm.SetFloat("_OutlineWidth", 0f);
                    if (nm.HasProperty("_Smoothness")) nm.SetFloat("_Smoothness", Smoothness);
                    if (nm.HasProperty("_Metallic")) nm.SetFloat("_Metallic", Metallic);
                }
                else
                {
                    nm = new Material(targetShader);
                    nm.name = m.name + "_PPS_PBR";

                    if (albedo != null)
                    {
                        nm.SetTexture("_BaseMap", albedo);
                        nm.SetTextureScale("_BaseMap", Vector2.one);
                        nm.SetTextureOffset("_BaseMap", Vector2.zero);
                        try
                        {
                            string srcProp = m.HasProperty("_BaseMap") ? "_BaseMap" : (m.HasProperty("_MainTex") ? "_MainTex" : null);
                            if (srcProp != null)
                            {
                                Vector2 sc = m.GetTextureScale(srcProp);
                                if (sc.x > 0.01f && sc.y > 0.01f)
                                {
                                    nm.SetTextureScale("_BaseMap", sc);
                                    nm.SetTextureOffset("_BaseMap", m.GetTextureOffset(srcProp));
                                }
                            }
                        }
                        catch { }
                    }

                    // 关键修复：ToonLitWithOutline 的 _BaseColor 可能是未初始化的纯黑 (0,0,0)，直接复制会导致漫反射全黑、只剩边缘高光！
                    // 只有当原材质颜色本身非黑（亮度 > 0.2）时才继承，否则保持纯白 (1,1,1,1) 让 _BaseMap 完整显色！
                    Color baseCol = Color.white;
                    Color rawBase = m.HasProperty("_BaseColor") ? m.GetColor("_BaseColor") : new Color(-1f, -1f, -1f, 1f);
                    Color rawCol = m.HasProperty("_Color") ? m.GetColor("_Color") : new Color(-1f, -1f, -1f, 1f);
                    if (rawCol.r >= 0f && rawCol.maxColorComponent > 0.20f) baseCol = rawCol;
                    else if (rawBase.r >= 0f && rawBase.maxColorComponent > 0.20f) baseCol = rawBase;
                    baseCol.a = 1f;
                    nm.SetColor("_BaseColor", baseCol);

                    if (!_loggedOnce)
                    {
                        string texList = "";
                        try
                        {
                            string[] tps = m.GetTexturePropertyNames();
                            for (int ti = 0; ti < tps.Length; ti++)
                            {
                                Texture tt = m.GetTexture(tps[ti]);
                                if (tt != null) texList += tps[ti] + "(" + tt.width + "x" + tt.height + ") ";
                            }
                        }
                        catch { }
                        PhotoStudioPlugin.LogBoth("[PBR] Diag " + r.name + " rawBase=" + rawBase + " rawCol=" + rawCol
                            + " chosen=" + baseCol + " textures=[" + texList.Trim() + "]");
                    }

                    if (normal != null)
                    {
                        nm.SetTexture("_BumpMap", normal);
                        nm.SetFloat("_BumpScale", NormalScale);
                        nm.EnableKeyword("_NORMALMAP");
                        hasNormSlot[s] = true;
                    }

                    nm.SetFloat("_WorkflowMode", 1f); // Metallic 工作流
                    nm.SetFloat("_Smoothness", Smoothness);
                    nm.SetFloat("_Metallic", Metallic);
                    nm.SetColor("_SpecColor", new Color(0.22f, 0.22f, 0.22f, 1f));
                    nm.SetFloat("_EnvironmentReflections", 1f);
                    nm.SetFloat("_SpecularHighlights", 1f);
                    nm.SetFloat("_Cull", 0f); // 双面渲染，防止发片和薄衣领背面透空
                    nm.SetFloat("_Surface", 0f);

                    bool alphaClip = (m.HasProperty("_UseAlphaClipping") && m.GetFloat("_UseAlphaClipping") > 0.5f)
                        || m.IsKeywordEnabled("_ALPHATEST_ON")
                        || (m.renderQueue >= 2400 && m.renderQueue <= 2500);
                    if (alphaClip)
                    {
                        nm.SetFloat("_AlphaClip", 1f);
                        nm.SetFloat("_Cutoff", 0.45f);
                        nm.EnableKeyword("_ALPHATEST_ON");
                        nm.SetOverrideTag("RenderType", "TransparentCutout");
                        nm.renderQueue = 2450;
                    }
                    else
                    {
                        nm.SetFloat("_AlphaClip", 0f);
                        nm.DisableKeyword("_ALPHATEST_ON");
                        nm.SetOverrideTag("RenderType", "Opaque");
                        nm.renderQueue = 2000;
                    }
                }

                if (!_loggedOnce)
                {
                    PhotoStudioPlugin.LogBoth("[PBR] Converted " + r.name + "[" + s + "]"
                        + " origShader=" + (m.shader != null ? m.shader.name : "null")
                        + " origRQ=" + m.renderQueue
                        + " albedo=" + (albedo != null ? (albedo.width + "x" + albedo.height) : "null")
                        + " normal=" + (normal != null ? (normal.width + "x" + normal.height) : "null")
                        + " smoothMap=" + (smoothMap != null ? (smoothMap.width + "x" + smoothMap.height) : "null"));
                }

                pbrArr[s] = nm;
                isPbrSlot[s] = true;
                paraLitSlot[s] = isParaLit;
                anyConverted = true;
            }

            if (!anyConverted) return null;

            return new RendererBackup
            {
                Rend = r,
                OrigSharedMaterials = orig,
                PbrMaterials = pbrArr,
                SlotIsPbr = isPbrSlot,
                SlotHasNormal = hasNormSlot,
                SlotUsingParaLit = paraLitSlot
            };
        }

        private static void UpdateBackupParams(RendererBackup bak)
        {
            if (bak == null || bak.PbrMaterials == null) return;
            for (int i = 0; i < bak.PbrMaterials.Length; i++)
            {
                if (!bak.SlotIsPbr[i]) continue;
                Material m = bak.PbrMaterials[i];
                if (m == null) continue;
                if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", Smoothness);
                if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", Metallic);
                if (!bak.SlotUsingParaLit[i] && bak.SlotHasNormal[i] && m.HasProperty("_BumpScale"))
                    m.SetFloat("_BumpScale", NormalScale);
            }
        }

        private static bool ShouldSkipMaterial(Material m)
        {
            if (m == null || m.shader == null) return true;
            string sn = m.shader.name ?? "";
            // 显式放行 Paralives 主角色着色器（ToonLitWithOutline 虽然 rq=3000 且带 Outline 字样，但其 RenderType=Opaque，正是我们要替换的目标！）
            if (sn.IndexOf("ToonLit", StringComparison.OrdinalIgnoreCase) >= 0) return false;

            // 保留透明玻璃镜片、水体、打码、高亮叠层等特殊材质不变
            if (sn.IndexOf("Glass", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (sn.IndexOf("Water", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (sn.IndexOf("Highlight", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (sn.IndexOf("Censor", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (sn.IndexOf("Transparent", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            string rtag = m.GetTag("RenderType", false, "");
            if (string.Equals(rtag, "Transparent", StringComparison.OrdinalIgnoreCase)) return true;
            if (m.renderQueue >= 2600 && !string.Equals(rtag, "Opaque", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(rtag, "TransparentCutout", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        private static Texture GetAlbedoTexture(Material m)
        {
            if (m.HasProperty("_BaseMap")) { Texture t = m.GetTexture("_BaseMap"); if (t != null) return t; }
            if (m.HasProperty("_MainTex")) { Texture t = m.GetTexture("_MainTex"); if (t != null) return t; }
            if (m.mainTexture != null) return m.mainTexture;
            if (m.HasProperty("_Texture")) { Texture t = m.GetTexture("_Texture"); if (t != null) return t; }
            if (m.HasProperty("_Texture1")) { Texture t = m.GetTexture("_Texture1"); if (t != null) return t; }
            return null;
        }

        private static Texture GetNormalTexture(Material m)
        {
            if (m.HasProperty("_TextureNormal")) { Texture t = m.GetTexture("_TextureNormal"); if (t != null) return t; }
            if (m.HasProperty("_BumpMap")) { Texture t = m.GetTexture("_BumpMap"); if (t != null) return t; }
            if (m.HasProperty("_NormalMap")) { Texture t = m.GetTexture("_NormalMap"); if (t != null) return t; }
            return null;
        }

        public static void RestoreAll()
        {
            if (Backups.Count > 0)
            {
                foreach (var kv in Backups)
                {
                    RendererBackup bak = kv.Value;
                    if (bak == null) continue;
                    try
                    {
                        if (bak.Rend != null && bak.OrigSharedMaterials != null)
                            bak.Rend.sharedMaterials = bak.OrigSharedMaterials;
                    }
                    catch { }
                    if (bak.PbrMaterials != null)
                    {
                        for (int i = 0; i < bak.PbrMaterials.Length; i++)
                        {
                            if (bak.SlotIsPbr != null && i < bak.SlotIsPbr.Length && bak.SlotIsPbr[i] && bak.PbrMaterials[i] != null)
                            {
                                try { UnityEngine.Object.Destroy(bak.PbrMaterials[i]); } catch { }
                            }
                        }
                    }
                }
                Backups.Clear();
            }
            ActiveRendererCount = 0;
            ActiveShaderUsed = "";
            _loggedOnce = false;
        }
    }
}
