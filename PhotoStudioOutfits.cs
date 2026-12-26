// PhotoStudioOutfits.cs —— v1.1.0 赛博朋克 2077 同款拍照模式实时换装引擎
// 核心机制：
// 1) 读取当前焦点角色当前人生阶段（LifeStage）的全部已配置套装（日常 / 睡衣 / 运动 / 正式 / 泳装 / 派对 / 保暖等），
//    调用 Paralives 原生 OutfitManager.ChangeCurrentOutfit 触发官方网格 + 独立饰品 + 皮肤贴图异步重建；
// 2) 通过 Harmony Prefix 挂钩 UpdateCharacterVisualCombineMeshTexture.SetMesh / SetTexture，
//    将重建完成的合并网格、独立饰品（发型/眼镜/帽子/耳饰等）与皮肤贴图克隆为独立副本实时注入
//    PhotoModeDuplicatedCharacterVisuals 拍照替身，全程不破坏本体共享资源且 100% 复用原 130 根骨骼，
//    完美保留当前 3D 关节姿势、表情分离、摆位、注视与布光！
// 3) 默认退出拍照模式时自动无痕还原角色原套装（不污染游戏存档与日常着装），亦支持切换「退出保留换装」。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace ParaPhotoStudio
{
    public sealed class PhotoOutfitItem
    {
        public ulong OutfitGuid;
        public ulong OutfitTypeGuid;
        public string Label;
    }

    public static class PhotoStudioOutfits
    {
        public static bool KeepOutfitOnExit = false;

        // 记录本次拍照会话中被换过装的角色 -> 进入拍照时的原始套装 GUID（退出自动还原）
        private static readonly Dictionary<ulong, ulong> OriginalOutfitByChar = new Dictionary<ulong, ulong>();
        // 正在同步换装网格/贴图的拍照角色 GUID
        private static readonly HashSet<ulong> ActiveSyncChars = new HashSet<ulong>();
        // 仅托管由本引擎克隆给拍照替身的独立网格与贴图副本，绝不销毁 liveVis 原生共享资源
        private static readonly Dictionary<ulong, List<UnityEngine.Object>> OwnedMeshesByChar = new Dictionary<ulong, List<UnityEngine.Object>>();
        private static readonly Dictionary<ulong, List<UnityEngine.Object>> OwnedTexturesByChar = new Dictionary<ulong, List<UnityEngine.Object>>();

        // CharacterVisual 私有字段反射缓存
        private static readonly FieldInfo FiSmr = typeof(CharacterVisual).GetField("_skinnedMeshRenderer", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiMeshObj = typeof(CharacterVisual).GetField("_meshObject", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiRigRoot = typeof(CharacterVisual).GetField("_rigRoot", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo FiMaterial = typeof(CharacterVisual).GetField("_material", BindingFlags.NonPublic | BindingFlags.Instance);

        public static string LastNotice = "";
        public static float LastNoticeUntil = 0f;

        private static void SetNotice(string msg)
        {
            LastNotice = msg ?? "";
            LastNoticeUntil = Time.unscaledTime + 3.2f;
        }

        public static void ResetSession()
        {
            OriginalOutfitByChar.Clear();
            ActiveSyncChars.Clear();
            ClearAllOwnedCopies();
            LastNotice = "";
            LastNoticeUntil = 0f;
        }

        public static bool NeedsSync(ulong charGuid)
        {
            return charGuid != 0UL && ActiveSyncChars.Contains(charGuid);
        }

        public static bool HasChangedOutfit(ulong charGuid)
        {
            ulong origGuid;
            if (charGuid == 0UL || !OriginalOutfitByChar.TryGetValue(charGuid, out origGuid) || origGuid == 0UL)
                return false;
            ulong cur = GetCurrentOutfitGuid(charGuid);
            return cur == 0UL || cur != origGuid;
        }

        public static ulong GetCurrentOutfitGuid(ulong charGuid)
        {
            AssetCharacter ch = ResolveCharacter(charGuid);
            if (ch == null) return 0UL;
            try
            {
                SaveDataCharacterModel model = ch.GetCurrentCharacterModel();
                return model != null ? model.CurrentOutfit : 0UL;
            }
            catch { return 0UL; }
        }

        public static AssetCharacter ResolveCharacter(ulong charGuid)
        {
            if (charGuid == 0UL) return null;
            try
            {
                CharacterManager cm = CharacterManager.Instance;
                if (cm == null) return null;
                AssetCharacter ch = cm.GetPhotoModeCharacterByGUID(charGuid);
                if (ch != null) return ch;
                return cm.GetCharacterByGUID(charGuid);
            }
            catch { return null; }
        }

        public static List<PhotoOutfitItem> GetOutfitsForCharacter(ulong charGuid, out ulong currentOutfitGuid)
        {
            currentOutfitGuid = 0UL;
            List<PhotoOutfitItem> list = new List<PhotoOutfitItem>();
            AssetCharacter ch = ResolveCharacter(charGuid);
            if (ch == null) return list;

            try
            {
                SaveDataCharacterModel model = ch.GetCurrentCharacterModel();
                if (model == null || model.Outfits == null || model.Outfits.Count == 0) return list;

                currentOutfitGuid = model.CurrentOutfit;
                Setting.CharacterOutfits coSet = null;
                try { coSet = Settings.Get<Setting.CharacterOutfits>(); } catch { }

                ulong targetLifeStageGuid = 0UL;
                try
                {
                    if (coSet != null && LifeStageManager.Instance != null)
                    {
                        Setting.LifeStage ls = LifeStageManager.Instance.GetCurrentLifeStageOfCharacter(ch);
                        if (ls != null)
                        {
                            Setting.OutfitLifeStage ols = coSet.GetOutfitLigeStageByLifeStage(ls.GUID);
                            if (ols != null) targetLifeStageGuid = ols.GUID;
                        }
                    }
                }
                catch { }

                // 优先筛选当前人生阶段（若无匹配则回退全部已配置套装）
                List<SaveDataCharacterOutfit> matched = new List<SaveDataCharacterOutfit>();
                for (int i = 0; i < model.Outfits.Count; i++)
                {
                    SaveDataCharacterOutfit o = model.Outfits[i];
                    if (o == null || o.GUID == 0UL) continue;
                    if (targetLifeStageGuid == 0UL || o.OutfitLifeStage == targetLifeStageGuid)
                        matched.Add(o);
                }
                if (matched.Count == 0)
                {
                    for (int i = 0; i < model.Outfits.Count; i++)
                    {
                        SaveDataCharacterOutfit o = model.Outfits[i];
                        if (o != null && o.GUID != 0UL) matched.Add(o);
                    }
                }

                // 统计每种分类套装数量：仅 1 套时直显分类名，多套时自动编号（如 日常 1 / 日常 2）
                Dictionary<ulong, int> totalByType = new Dictionary<ulong, int>();
                for (int i = 0; i < matched.Count; i++)
                {
                    ulong tg = matched[i].OutfitType;
                    int cnt;
                    totalByType.TryGetValue(tg, out cnt);
                    totalByType[tg] = cnt + 1;
                }

                Dictionary<ulong, int> seenByType = new Dictionary<ulong, int>();
                for (int i = 0; i < matched.Count; i++)
                {
                    SaveDataCharacterOutfit o = matched[i];
                    ulong tg = o.OutfitType;
                    int idx;
                    seenByType.TryGetValue(tg, out idx);
                    idx++;
                    seenByType[tg] = idx;

                    string baseName = ResolveOutfitTypeName(coSet, tg);
                    int total = 1;
                    totalByType.TryGetValue(tg, out total);
                    string label = (total > 1)
                        ? (baseName + " " + idx.ToString(CultureInfo.InvariantCulture))
                        : baseName;

                    list.Add(new PhotoOutfitItem
                    {
                        OutfitGuid = o.GUID,
                        OutfitTypeGuid = tg,
                        Label = label
                    });
                }
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Outfits] GetOutfits error: " + ex.Message);
            }
            return list;
        }

        private static string ResolveOutfitTypeName(Setting.CharacterOutfits coSet, ulong outfitTypeGuid)
        {
            try
            {
                if (coSet != null && outfitTypeGuid != 0UL)
                {
                    if (outfitTypeGuid == coSet.DefaultOutfitType)
                        return PhotoStudioI18n.T("outfit_everyday");

                    Setting.OutfitType ot = coSet.GetOutfitTypeByGUID(outfitTypeGuid);
                    if (ot != null && !string.IsNullOrEmpty(ot.DisplayName))
                    {
                        string mapped = MapKnownOutfitType(ot.DisplayName);
                        if (!string.IsNullOrEmpty(mapped)) return mapped;

                        string key = "OutfitType_" + ot.DisplayName;
                        try
                        {
                            string loc = TranslationManager.Get(key, new string[0]);
                            if (!string.IsNullOrEmpty(loc) && !string.Equals(loc, key, StringComparison.Ordinal))
                                return loc;
                        }
                        catch { }
                        return ot.DisplayName;
                    }
                }
            }
            catch { }
            return PhotoStudioI18n.T("outfit_fallback");
        }

        private static string MapKnownOutfitType(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            string s = raw.Trim().ToLowerInvariant();
            if (s.StartsWith("outfittype_")) s = s.Substring("outfittype_".Length);
            if (s == "everyday" || s == "casual" || s == "default" || s == "daily" || s == "regular" || s == "outfit")
                return PhotoStudioI18n.T("outfit_everyday");
            if (s == "formal" || s == "evening")
                return PhotoStudioI18n.T("outfit_formal");
            if (s == "athletic" || s == "sport" || s == "sports" || s == "workout" || s == "active" || s == "activewear")
                return PhotoStudioI18n.T("outfit_athletic");
            if (s == "sleep" || s == "sleepwear" || s == "pajamas" || s == "pyjamas" || s == "nightwear")
                return PhotoStudioI18n.T("outfit_sleep");
            if (s == "party")
                return PhotoStudioI18n.T("outfit_party");
            if (s == "swim" || s == "swimwear" || s == "bathing")
                return PhotoStudioI18n.T("outfit_swim");
            if (s == "hot" || s == "hotweather" || s == "summer" || s == "warm")
                return PhotoStudioI18n.T("outfit_hot");
            if (s == "cold" || s == "coldweather" || s == "winter" || s == "outerwear")
                return PhotoStudioI18n.T("outfit_cold");
            if (s == "intimacy" || s == "intimate" || s == "lingerie" || s == "underwear")
                return PhotoStudioI18n.T("outfit_intimacy");
            if (s == "work" || s == "career")
                return PhotoStudioI18n.T("outfit_work");
            return null;
        }

        private static void MarkVisualDirty(AssetCharacter ch)
        {
            try
            {
                if (ch != null && ch.Visual != null && ch.Visual.Data != null)
                {
                    ch.Visual.Data.IsStandaloneItemsDirty = true;
                    ch.Visual.Data.IsMeshCompositionDirty = true;
                    ch.Visual.Data.IsTextureDirty = true;
                }
            }
            catch { }
        }

        public static bool ApplyOutfit(ulong charGuid, ulong outfitGuid, string displayLabel)
        {
            if (charGuid == 0UL || outfitGuid == 0UL) return false;
            AssetCharacter ch = ResolveCharacter(charGuid);
            if (ch == null) return false;

            try
            {
                SaveDataCharacterModel model = ch.GetCurrentCharacterModel();
                if (model == null) return false;

                if (!OriginalOutfitByChar.ContainsKey(charGuid))
                    OriginalOutfitByChar[charGuid] = model.CurrentOutfit;

                ActiveSyncChars.Add(charGuid);

                OutfitManager om = OutfitManager.Instance;
                if (om == null) return false;
                om.ChangeCurrentOutfit(ch, outfitGuid, false);
                MarkVisualDirty(ch);

                if (!string.IsNullOrEmpty(displayLabel))
                    SetNotice(PhotoStudioI18n.T("outfit_switched") + displayLabel);
                PhotoStudioPlugin.LogBoth("[Outfits] Switched char=" + charGuid + " outfit=" + outfitGuid + " (" + (displayLabel ?? "") + ")");
                return true;
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Outfits] ApplyOutfit error: " + ex.Message);
                return false;
            }
        }

        public static void RestoreCharacterOutfit(ulong charGuid)
        {
            ulong origGuid;
            if (!OriginalOutfitByChar.TryGetValue(charGuid, out origGuid) || origGuid == 0UL) return;
            AssetCharacter ch = ResolveCharacter(charGuid);
            if (ch == null) return;
            try
            {
                ActiveSyncChars.Add(charGuid);
                if (OutfitManager.Instance != null)
                    OutfitManager.Instance.ChangeCurrentOutfit(ch, origGuid, false);
                MarkVisualDirty(ch);
                OriginalOutfitByChar.Remove(charGuid);
                SetNotice(PhotoStudioI18n.T("outfit_restored"));
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Outfits] RestoreCharacter error: " + ex.Message);
            }
        }

        public static void RestoreOnExit()
        {
            // 先停止向即将销毁的拍照替身同步，再将世界本体还原回进入拍照前的套装
            ActiveSyncChars.Clear();

            if (!KeepOutfitOnExit && OriginalOutfitByChar.Count > 0)
            {
                foreach (var kv in OriginalOutfitByChar)
                {
                    try
                    {
                        AssetCharacter ch = ResolveCharacter(kv.Key);
                        if (ch == null || OutfitManager.Instance == null || kv.Value == 0UL) continue;
                        SaveDataCharacterModel model = ch.GetCurrentCharacterModel();
                        if (model != null && model.CurrentOutfit == kv.Value) continue;
                        OutfitManager.Instance.ChangeCurrentOutfit(ch, kv.Value, false);
                        MarkVisualDirty(ch);
                    }
                    catch { }
                }
            }
            OriginalOutfitByChar.Clear();
            ClearAllOwnedCopies();
            LastNotice = "";
            LastNoticeUntil = 0f;
        }

        private static CharacterVisual GetPhotoVisual(ulong charGuid)
        {
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return null;
            CharacterVisual vis;
            return cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(charGuid, out vis) ? vis : null;
        }

        private static void DestroyObjectList(List<UnityEngine.Object> list)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] != null)
                {
                    try
                    {
                        RenderTexture rt = list[i] as RenderTexture;
                        if (rt != null) rt.Release();
                        UnityEngine.Object.Destroy(list[i]);
                    }
                    catch { }
                }
            }
            list.Clear();
        }

        private static void ClearAllOwnedCopies()
        {
            foreach (var kv in OwnedMeshesByChar) DestroyObjectList(kv.Value);
            OwnedMeshesByChar.Clear();
            foreach (var kv in OwnedTexturesByChar) DestroyObjectList(kv.Value);
            OwnedTexturesByChar.Clear();
        }

        // 清理进入拍照模式时由 AddPhotoModeStandaloneItem 克隆出来、未被 StandaloneMeshObjects 托管的旧独立饰品子节点
        private static void DestroyUntrackedPhotoStandaloneChildren(CharacterVisual photoVis)
        {
            if (photoVis == null) return;
            GameObject meshObj = FiMeshObj != null ? (FiMeshObj.GetValue(photoVis) as GameObject) : null;
            GameObject rigRoot = FiRigRoot != null ? (FiRigRoot.GetValue(photoVis) as GameObject) : null;
            List<GameObject> tracked = photoVis.StandaloneMeshObjects;
            Transform root = photoVis.transform;
            List<GameObject> toDestroy = new List<GameObject>();
            for (int i = 0; i < root.childCount; i++)
            {
                Transform c = root.GetChild(i);
                if (c == null) continue;
                GameObject go = c.gameObject;
                if (go == meshObj || go == rigRoot) continue;
                if (tracked != null && tracked.Contains(go)) continue;
                if (go.GetComponent<SkinnedMeshRenderer>() != null)
                    toDestroy.Add(go);
            }
            for (int i = 0; i < toDestroy.Count; i++)
            {
                try { UnityEngine.Object.Destroy(toDestroy[i]); } catch { }
            }
        }

        private static Texture CloneTextureForPhotoVis(Texture src)
        {
            if (src == null) return null;
            Texture2D tempTex = null;
            try
            {
                Texture2D src2d = src as Texture2D;
                if (src2d != null)
                {
                    bool isLinear = !GraphicsFormatUtility.IsSRGBFormat(src2d.graphicsFormat);
                    tempTex = new Texture2D(src2d.width, src2d.height, src2d.format, src2d.mipmapCount, isLinear);
                    Graphics.CopyTexture(src2d, tempTex);
                    Texture2D ok2d = tempTex;
                    tempTex = null;
                    return ok2d;
                }
                // 与 Paralives 原生 UpdateCharacterVisualCombineMeshTexture.PassOnOriginalTextureOrCopy 一致：RGBA64 + linear
                tempTex = new Texture2D(src.width, src.height, TextureFormat.RGBA64, src.mipmapCount, true);
                Graphics.CopyTexture(src, tempTex);
                Texture2D ok64 = tempTex;
                tempTex = null;
                return ok64;
            }
            catch
            {
                if (tempTex != null) { try { UnityEngine.Object.Destroy(tempTex); } catch { } tempTex = null; }
                try
                {
                    RenderTexture rt = new RenderTexture(src.width, src.height, 0, RenderTextureFormat.ARGBHalf);
                    rt.Create();
                    Graphics.Blit(src, rt);
                    return rt;
                }
                catch { return null; }
            }
        }

        // Prefix（统一处理世界角色与拍照临时添加角色）：在原方法移除/释放 NewMeshes 之前，克隆主网格与独立饰品注入拍照替身
        internal static void OnBeforeSetMesh(AssetCharacterVisualData visData, AssetCharacter character)
        {
            if (!PhotoStudioPlugin.InPhotoMode || character == null || visData == null) return;
            if (!NeedsSync(character.GUID)) return;
            try
            {
                CharacterVisual photoVis = GetPhotoVisual(character.GUID);
                if (photoVis == null) return;
                List<Mesh> newMeshes = visData.NewMeshes;
                if (newMeshes == null || newMeshes.Count == 0 || newMeshes[0] == null) return;

                if (PhotoStudioMaterials.Enabled)
                    PhotoStudioMaterials.RestoreAll();

                List<UnityEngine.Object> prevOwned;
                OwnedMeshesByChar.TryGetValue(character.GUID, out prevOwned);
                List<UnityEngine.Object> nextOwned = new List<UnityEngine.Object>();

                // 1) 克隆主身体+服装合并网格并赋给拍照替身（不触碰 _rigRoot / _bones，100% 保留当前 3D 姿势）
                SkinnedMeshRenderer smr = FiSmr != null ? (FiSmr.GetValue(photoVis) as SkinnedMeshRenderer) : null;
                if (smr != null)
                {
                    Mesh mainCopy = UnityEngine.Object.Instantiate<Mesh>(newMeshes[0]);
                    nextOwned.Add(mainCopy);
                    smr.sharedMesh = mainCopy;
                    smr.localBounds = mainCopy.bounds;
                }

                // 2) 克隆全部独立饰品（发型 / 眼镜 / 帽子 / 耳饰 / 项链等）并通过官方接口重新绑定至拍照替身原骨骼
                DestroyUntrackedPhotoStandaloneChildren(photoVis);
                List<Mesh> standMeshes = new List<Mesh>();
                List<Material> standMats = new List<Material>();
                List<Material> srcMats = visData.NewStandaloneMaterials;
                for (int i = 1; i < newMeshes.Count; i++)
                {
                    Mesh m = newMeshes[i];
                    int matIdx = i - 1;
                    Material mat = (srcMats != null && matIdx < srcMats.Count) ? srcMats[matIdx] : null;
                    if (m == null || mat == null) continue;
                    Mesh mCopy = UnityEngine.Object.Instantiate<Mesh>(m);
                    nextOwned.Add(mCopy);
                    standMeshes.Add(mCopy);
                    standMats.Add(mat);
                }

                ulong modelGuid = (character.Data != null) ? character.Data.CurrentCharacterModelGUID : 0UL;
                if (modelGuid != 0UL)
                {
                    photoVis.UpdateStandaloneEquipments(modelGuid, standMeshes, standMats);
                    GameObject meshObj = FiMeshObj != null ? (FiMeshObj.GetValue(photoVis) as GameObject) : null;
                    int charLayer = meshObj != null ? meshObj.layer : photoVis.gameObject.layer;
                    if (photoVis.StandaloneMeshObjects != null)
                    {
                        for (int i = 0; i < photoVis.StandaloneMeshObjects.Count; i++)
                        {
                            GameObject sgo = photoVis.StandaloneMeshObjects[i];
                            if (sgo != null) sgo.layer = charLayer;
                        }
                    }
                }

                // 新网格全部挂接完成后再释放上一次换装的旧副本，确保零闪断、零内存泄漏
                DestroyObjectList(prevOwned);
                OwnedMeshesByChar[character.GUID] = nextOwned;
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Outfits] OnBeforeSetMesh error: " + ex.Message);
            }
        }

        // Prefix（统一处理世界角色与拍照临时添加角色）：克隆烘焙好的皮肤/衣物贴图注入拍照替身材质，不销毁 liveVis 原贴图
        internal static void OnBeforeSetTexture(AssetCharacterVisualData visData, AssetCharacter character)
        {
            if (!PhotoStudioPlugin.InPhotoMode || character == null || visData == null) return;
            if (!NeedsSync(character.GUID)) return;
            try
            {
                CharacterVisual photoVis = GetPhotoVisual(character.GUID);
                if (photoVis == null || visData.NewTextures == null || visData.NewTextures.Count == 0) return;

                if (PhotoStudioMaterials.Enabled)
                    PhotoStudioMaterials.RestoreAll();

                Material photoMat = ResolvePhotoMainMaterial(photoVis);
                if (photoMat == null) return;

                List<UnityEngine.Object> prevOwned;
                OwnedTexturesByChar.TryGetValue(character.GUID, out prevOwned);
                List<UnityEngine.Object> nextOwned = new List<UnityEngine.Object>();

                foreach (var kv in visData.NewTextures)
                {
                    if (kv.Value == null) continue;
                    Texture copy = CloneTextureForPhotoVis(kv.Value);
                    if (copy == null) continue;
                    nextOwned.Add(copy);
                    photoMat.SetTexture(kv.Key, copy);
                    if (photoVis.TextureDictionary != null)
                        photoVis.TextureDictionary[kv.Key] = copy;
                }

                DestroyObjectList(prevOwned);
                OwnedTexturesByChar[character.GUID] = nextOwned;
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Outfits] OnBeforeSetTexture error: " + ex.Message);
            }
        }

        private static Material ResolvePhotoMainMaterial(CharacterVisual photoVis)
        {
            if (photoVis == null) return null;
            Material mat = FiMaterial != null ? (FiMaterial.GetValue(photoVis) as Material) : null;
            if (mat != null) return mat;
            SkinnedMeshRenderer smr = FiSmr != null ? (FiSmr.GetValue(photoVis) as SkinnedMeshRenderer) : null;
            if (smr != null) return smr.sharedMaterial;
            return null;
        }
    }

    [HarmonyPatch(typeof(UpdateCharacterVisualCombineMeshTexture), "SetMesh")]
    internal static class PpsOutfitMeshSyncPatch
    {
        private static void Prefix(AssetCharacterVisualData characterVisual, AssetCharacter character)
        {
            PhotoStudioOutfits.OnBeforeSetMesh(characterVisual, character);
        }
    }

    [HarmonyPatch(typeof(UpdateCharacterVisualCombineMeshTexture), "SetTexture")]
    internal static class PpsOutfitTexSyncPatch
    {
        private static void Prefix(AssetCharacterVisualData characterVisual, AssetCharacter character)
        {
            PhotoStudioOutfits.OnBeforeSetTexture(characterVisual, character);
        }
    }
}
