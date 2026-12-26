// PhotoStudioBodyParts.cs —— v1.2.0 通用自定义身体部件（ParaBody 等社区身体扩展）拍照模式自动同步桥接
// 核心机制：
// 1) 官方拍照模式会克隆全新替身 PhotoModeDuplicatedCharacterVisuals，但不会复制挂载在活体 CharacterVisual 上的
//    第三方模块化身体部件（如 ParaBody 的猫耳、尾巴、翅膀、角、利爪、替换眼/牙/舌及其他自定义蒙皮部件）；
// 2) 本模块零硬依赖，进入拍照后自动扫描所有可见角色对应的活体 CharacterVisual，提取其当前启用中的外部
//    SkinnedMeshRenderer 与缺失的扩展骨骼链（ParaBody_Anchor_*、自定义子骨、共享骨等），在拍照替身上按原骨骼
//    层级与局部变换精准重建并重绑 SkinnedMeshRenderer，同时同步 BlendShape 变形权重与运行时皮肤贴图覆写；
// 3) 同步后的部件作为拍照替身子节点自然兼容骨骼摆姿、动捕、4K 影棚布光、角色描边定制、写实材质、纯色/图片幕布
//    与透明抠图，退出拍照或关闭开关时 100% 销毁克隆资源，绝不触碰或污染活体角色与存档。
using System;
using System.Collections.Generic;
using UnityEngine;

namespace ParaPhotoStudio
{
    public static class PhotoStudioBodyParts
    {
        public static bool Enabled = true;
        public static int SyncedPartCount = 0;
        public static int SyncedCharCount = 0;

        private const string ClonePrefix = "__PPS_ExtBody_";
        private const string CloneMatPrefix = "__PPS_ExtBodyMat_";

        private sealed class SyncedPiece
        {
            public SkinnedMeshRenderer SrcSmr;
            public GameObject DstGo;
            public SkinnedMeshRenderer DstSmr;
            public int SrcSmrId;
            public int SrcMeshId;
            public int SrcMatId;
            public int SrcTexId;
            public readonly List<Material> OwnedMaterials = new List<Material>();
        }

        private sealed class CharSyncState
        {
            public ulong CharGuid;
            public CharacterVisual PhotoVis;
            public CharacterVisual LiveVis;
            public int PhotoBodySmrId;
            public int LiveBodySmrId;
            public string Signature;

            public readonly List<SyncedPiece> Pieces = new List<SyncedPiece>();
            public readonly List<GameObject> SpawnedBones = new List<GameObject>();
            public readonly Dictionary<Transform, Transform> LiveToPhotoBone = new Dictionary<Transform, Transform>();
            public readonly Dictionary<string, Transform> NativePhotoBones = new Dictionary<string, Transform>(StringComparer.Ordinal);
            public readonly Dictionary<string, Transform> ClonedBoneByKey = new Dictionary<string, Transform>(StringComparer.Ordinal);

            public bool HasSkinTexOverride;
            public Material OverriddenPhotoMat;
            public string OverriddenPropName;
            public Texture OrigPhotoTex;
            public Texture AppliedLiveTex;
        }

        private static readonly Dictionary<ulong, CharSyncState> States = new Dictionary<ulong, CharSyncState>();
        private static readonly List<ulong> StaleGuids = new List<ulong>(16);
        private static float _nextScanTime = 0f;
        private static int _lastLoggedParts = -1;
        private static int _lastLoggedChars = -1;

        public static void OnPhotoModeEnter()
        {
            ClearAllSynced();
            _nextScanTime = 0f;
            _lastLoggedParts = -1;
            _lastLoggedChars = -1;
        }

        public static void OnPhotoModeExit()
        {
            ClearAllSynced();
            _nextScanTime = 0f;
            _lastLoggedParts = -1;
            _lastLoggedChars = -1;
        }

        public static void ForceResync()
        {
            ClearAllSynced();
            _nextScanTime = 0f;
            if (PhotoStudioPlugin.InPhotoMode && Enabled)
                TickInPhotoMode(true);
        }

        public static void ClearAllSynced()
        {
            foreach (var kv in States)
                DisposeCharState(kv.Value);
            States.Clear();
            SyncedPartCount = 0;
            SyncedCharCount = 0;
        }

        public static void TickInPhotoMode(bool photoModeActive)
        {
            if (!photoModeActive || !Enabled)
            {
                if (States.Count > 0) ClearAllSynced();
                return;
            }

            float now = Time.unscaledTime;
            if (now < _nextScanTime)
            {
                SyncBlendShapesFast();
                return;
            }
            _nextScanTime = now + 0.25f;

            try
            {
                CharacterManager cm = CharacterManager.Instance;
                if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null)
                {
                    if (States.Count > 0) ClearAllSynced();
                    return;
                }

                // 1) 清理已消失或被重建的角色状态
                StaleGuids.Clear();
                foreach (var kv in States)
                {
                    CharacterVisual curPhoto;
                    if (!cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(kv.Key, out curPhoto)
                        || curPhoto == null
                        || kv.Value == null
                        || kv.Value.PhotoVis != curPhoto)
                    {
                        StaleGuids.Add(kv.Key);
                    }
                }
                for (int i = 0; i < StaleGuids.Count; i++)
                {
                    CharSyncState old;
                    if (States.TryGetValue(StaleGuids[i], out old))
                    {
                        DisposeCharState(old);
                        States.Remove(StaleGuids[i]);
                    }
                }

                // 2) 扫描所有处于活动状态的拍照替身
                int totalParts = 0;
                int totalChars = 0;

                foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
                {
                    ulong charGuid = kv.Key;
                    CharacterVisual photoVis = kv.Value;
                    if (charGuid == 0UL || photoVis == null || !photoVis.gameObject.activeInHierarchy)
                        continue;

                    CharacterVisual liveVis = null;
                    try { liveVis = cm.GetLoadedCharacterVisual(charGuid); }
                    catch { }
                    if (liveVis == null || liveVis == photoVis)
                    {
                        CharSyncState existing;
                        if (States.TryGetValue(charGuid, out existing))
                        {
                            DisposeCharState(existing);
                            States.Remove(charGuid);
                        }
                        continue;
                    }

                    SkinnedMeshRenderer photoBodySmr = photoVis.Renderer as SkinnedMeshRenderer;
                    SkinnedMeshRenderer liveBodySmr = liveVis.Renderer as SkinnedMeshRenderer;
                    if (photoBodySmr == null || liveBodySmr == null || photoBodySmr.bones == null || photoBodySmr.bones.Length == 0)
                        continue;

                    SyncSingleCharacter(charGuid, liveVis, liveBodySmr, photoVis, photoBodySmr);

                    CharSyncState st;
                    if (States.TryGetValue(charGuid, out st) && st != null)
                    {
                        if (st.Pieces.Count > 0)
                        {
                            totalParts += st.Pieces.Count;
                            totalChars++;
                        }
                    }
                }

                SyncedPartCount = totalParts;
                SyncedCharCount = totalChars;

                if (totalParts != _lastLoggedParts || totalChars != _lastLoggedChars)
                {
                    _lastLoggedParts = totalParts;
                    _lastLoggedChars = totalChars;
                    if (totalParts > 0)
                        PhotoStudioPlugin.LogBoth("[BodyParts] Synced " + totalParts + " custom body part(s) across " + totalChars + " character(s).");
                }
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[BodyParts] Tick err: " + ex.Message);
            }
        }

        private static void SyncSingleCharacter(
            ulong charGuid,
            CharacterVisual liveVis,
            SkinnedMeshRenderer liveBodySmr,
            CharacterVisual photoVis,
            SkinnedMeshRenderer photoBodySmr)
        {
            List<SkinnedMeshRenderer> externalParts = CollectExternalSkinnedParts(liveVis, liveBodySmr, photoVis);

            CharSyncState st;
            bool hasState = States.TryGetValue(charGuid, out st) && st != null;

            string sig = BuildSignature(liveVis, liveBodySmr, photoVis, photoBodySmr, externalParts);

            if (!hasState
                || st.PhotoVis != photoVis
                || st.LiveVis != liveVis
                || st.PhotoBodySmrId != photoBodySmr.GetInstanceID()
                || st.LiveBodySmrId != liveBodySmr.GetInstanceID()
                || !string.Equals(st.Signature, sig, StringComparison.Ordinal))
            {
                if (hasState)
                {
                    DisposeCharState(st);
                    States.Remove(charGuid);
                }

                st = new CharSyncState
                {
                    CharGuid = charGuid,
                    PhotoVis = photoVis,
                    LiveVis = liveVis,
                    PhotoBodySmrId = photoBodySmr.GetInstanceID(),
                    LiveBodySmrId = liveBodySmr.GetInstanceID(),
                    Signature = sig
                };

                if (externalParts.Count > 0)
                {
                    BuildNativeBoneIndex(photoVis, photoBodySmr, st.NativePhotoBones);
                    st.LiveToPhotoBone[liveVis.transform] = photoVis.transform;

                    int photoLayer = photoBodySmr.gameObject.layer;
                    for (int i = 0; i < externalParts.Count; i++)
                    {
                        SyncedPiece piece = ClonePieceToPhoto(st, externalParts[i], liveVis, photoVis, photoBodySmr, photoLayer);
                        if (piece != null)
                            st.Pieces.Add(piece);
                    }
                }

                States[charGuid] = st;
            }
            else
            {
                // 结构未变化：仅轻量同步 BlendShape 权重与激活态
                for (int i = 0; i < st.Pieces.Count; i++)
                    SyncPieceBlendShapes(st.Pieces[i]);
            }

            // 同步活体主身体运行时皮肤贴图覆写（若有外部 MOD 直接替换了活体身体材质贴图而未写入 TextureDictionary）
            SyncRuntimeBodySkinTexture(charGuid, st, liveVis, liveBodySmr, photoBodySmr);
        }

        private static List<SkinnedMeshRenderer> CollectExternalSkinnedParts(
            CharacterVisual liveVis,
            SkinnedMeshRenderer liveBodySmr,
            CharacterVisual photoVis)
        {
            List<SkinnedMeshRenderer> result = new List<SkinnedMeshRenderer>();

            // 1) 排除官方主身体与所有已由官方复制到拍照模式的 StandaloneMeshObjects
            HashSet<int> excludedSmrIds = new HashSet<int>();
            excludedSmrIds.Add(liveBodySmr.GetInstanceID());
            try
            {
                List<GameObject> standalones = liveVis.StandaloneMeshObjects;
                if (standalones != null)
                {
                    for (int i = 0; i < standalones.Count; i++)
                    {
                        GameObject sgo = standalones[i];
                        if (sgo == null) continue;
                        SkinnedMeshRenderer[] sSmrs = sgo.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                        for (int j = 0; j < sSmrs.Length; j++)
                        {
                            if (sSmrs[j] != null) excludedSmrIds.Add(sSmrs[j].GetInstanceID());
                        }
                    }
                }
            }
            catch { }

            // 2) 记录拍照替身上原本就存在的原生 SkinnedMeshRenderer 名字，防止重复克隆
            HashSet<string> photoNativeSmrNames = new HashSet<string>(StringComparer.Ordinal);
            SkinnedMeshRenderer[] photoSmrs = photoVis.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int i = 0; i < photoSmrs.Length; i++)
            {
                SkinnedMeshRenderer psmr = photoSmrs[i];
                if (psmr == null || psmr.gameObject == null) continue;
                string pn = psmr.gameObject.name ?? "";
                if (pn.StartsWith(ClonePrefix, StringComparison.Ordinal)) continue;
                photoNativeSmrNames.Add(pn);
            }

            // 3) 扫描活体角色全部 SkinnedMeshRenderer，筛选出本地处于启用状态的外部身体部件
            SkinnedMeshRenderer[] liveSmrs = liveVis.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int i = 0; i < liveSmrs.Length; i++)
            {
                SkinnedMeshRenderer smr = liveSmrs[i];
                if (smr == null || smr.gameObject == null) continue;
                if (excludedSmrIds.Contains(smr.GetInstanceID())) continue;
                if (!smr.enabled || smr.sharedMesh == null) continue;

                string goName = smr.gameObject.name ?? "";
                if (goName.StartsWith("__PPS_", StringComparison.Ordinal)) continue;
                if (goName.IndexOf("Censor", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                bool isParaBody = goName.StartsWith("ParaBody_", StringComparison.Ordinal);
                if (!isParaBody && photoNativeSmrNames.Contains(goName)) continue;

                // 活体在拍照模式可能被整株隐藏，必须检查相对于 liveVis 的局部 activeSelf 链
                if (!IsLocallyActiveUnder(smr.transform, liveVis.transform)) continue;

                Transform[] bones = smr.bones;
                if (bones == null || bones.Length == 0) continue;

                result.Add(smr);
            }

            return result;
        }

        private static bool IsLocallyActiveUnder(Transform leaf, Transform stopRoot)
        {
            Transform cur = leaf;
            int guard = 0;
            while (cur != null && cur != stopRoot && guard < 64)
            {
                if (!cur.gameObject.activeSelf) return false;
                cur = cur.parent;
                guard++;
            }
            return true;
        }

        private static string BuildSignature(
            CharacterVisual liveVis,
            SkinnedMeshRenderer liveBodySmr,
            CharacterVisual photoVis,
            SkinnedMeshRenderer photoBodySmr,
            List<SkinnedMeshRenderer> parts)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder(128);
            sb.Append(liveVis.GetInstanceID()).Append(':')
              .Append(liveBodySmr.GetInstanceID()).Append(':')
              .Append(photoVis.GetInstanceID()).Append(':')
              .Append(photoBodySmr.GetInstanceID()).Append('|')
              .Append(parts.Count);

            for (int i = 0; i < parts.Count; i++)
            {
                SkinnedMeshRenderer smr = parts[i];
                Material m = smr.sharedMaterial;
                Texture tex = GetSkinTex(m);
                sb.Append(';')
                  .Append(smr.GetInstanceID()).Append(',')
                  .Append(smr.sharedMesh != null ? smr.sharedMesh.GetInstanceID() : 0).Append(',')
                  .Append(m != null ? m.GetInstanceID() : 0).Append(',')
                  .Append(tex != null ? tex.GetInstanceID() : 0);
            }
            return sb.ToString();
        }

        private static void BuildNativeBoneIndex(
            CharacterVisual photoVis,
            SkinnedMeshRenderer photoBodySmr,
            Dictionary<string, Transform> map)
        {
            map.Clear();

            // 1) 优先索引主身体蒙皮的真实骨骼数组
            Transform[] bodyBones = photoBodySmr.bones;
            if (bodyBones != null)
            {
                for (int i = 0; i < bodyBones.Length; i++)
                {
                    Transform b = bodyBones[i];
                    if (b != null && !string.IsNullOrEmpty(b.name) && !map.ContainsKey(b.name))
                        map[b.name] = b;
                }
            }

            // 2) 索引 CharacterVisual.BoneTransformByName
            if (photoVis.BoneTransformByName != null)
            {
                foreach (var kv in photoVis.BoneTransformByName)
                {
                    if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null && kv.Value.Transform != null && !map.ContainsKey(kv.Key))
                        map[kv.Key] = kv.Value.Transform;
                }
            }

            // 3) 补全 RigRoot / rootBone 下的其余原生骨架节点（排除本插件克隆物）
            Transform rigRoot = photoBodySmr.rootBone;
            if (photoVis.CharacterAnimator != null && photoVis.CharacterAnimator.RigRoot != null)
                rigRoot = photoVis.CharacterAnimator.RigRoot.transform;
            if (rigRoot != null)
                IndexBoneSubtree(rigRoot, map);
        }

        private static void IndexBoneSubtree(Transform root, Dictionary<string, Transform> map)
        {
            if (root == null) return;
            string n = root.name ?? "";
            if (n.StartsWith("__PPS_", StringComparison.Ordinal)) return;
            if (!string.IsNullOrEmpty(n) && !map.ContainsKey(n))
                map[n] = root;

            int cc = root.childCount;
            for (int i = 0; i < cc; i++)
                IndexBoneSubtree(root.GetChild(i), map);
        }

        private static Transform MapOrCloneBone(
            CharSyncState st,
            Transform srcBone,
            CharacterVisual liveVis,
            CharacterVisual photoVis,
            SkinnedMeshRenderer photoBodySmr,
            int photoLayer,
            int depth)
        {
            if (srcBone == null || depth > 48) return null;

            Transform mapped;
            if (st.LiveToPhotoBone.TryGetValue(srcBone, out mapped) && mapped != null)
                return mapped;

            if (srcBone == liveVis.transform)
            {
                st.LiveToPhotoBone[srcBone] = photoVis.transform;
                return photoVis.transform;
            }

            // 1) 游戏原生骨骼：直接映射到拍照替身的同名真实骨骼，实现摆姿/动画/动捕 100% 跟随
            Transform nativeBone;
            if (!string.IsNullOrEmpty(srcBone.name) && st.NativePhotoBones.TryGetValue(srcBone.name, out nativeBone) && nativeBone != null)
            {
                st.LiveToPhotoBone[srcBone] = nativeBone;
                return nativeBone;
            }

            // 2) 扩展骨骼（ParaBody_Anchor_*、自定义骨骼链、共享骨骼）：递归补齐父链并原样克隆局部变换
            Transform dstParent = null;
            if (srcBone.parent != null)
                dstParent = MapOrCloneBone(st, srcBone.parent, liveVis, photoVis, photoBodySmr, photoLayer, depth + 1);
            if (dstParent == null)
                dstParent = photoBodySmr.rootBone != null ? photoBodySmr.rootBone : photoVis.transform;

            string boneKey = dstParent.GetInstanceID().ToString() + "/" + (srcBone.name ?? "");
            Transform existingClone;
            if (st.ClonedBoneByKey.TryGetValue(boneKey, out existingClone) && existingClone != null)
            {
                st.LiveToPhotoBone[srcBone] = existingClone;
                return existingClone;
            }

            GameObject cloneGo = new GameObject(srcBone.name);
            cloneGo.layer = photoLayer;
            Transform ct = cloneGo.transform;
            ct.SetParent(dstParent, false);
            ct.localPosition = srcBone.localPosition;
            ct.localRotation = srcBone.localRotation;
            ct.localScale = srcBone.localScale;

            st.SpawnedBones.Add(cloneGo);
            st.ClonedBoneByKey[boneKey] = ct;
            st.LiveToPhotoBone[srcBone] = ct;
            return ct;
        }

        private static SyncedPiece ClonePieceToPhoto(
            CharSyncState st,
            SkinnedMeshRenderer srcSmr,
            CharacterVisual liveVis,
            CharacterVisual photoVis,
            SkinnedMeshRenderer photoBodySmr,
            int photoLayer)
        {
            try
            {
                Transform[] srcBones = srcSmr.bones;
                if (srcBones == null || srcBones.Length == 0) return null;

                Transform[] dstBones = new Transform[srcBones.Length];
                int validMapped = 0;
                for (int i = 0; i < srcBones.Length; i++)
                {
                    Transform mapped = MapOrCloneBone(st, srcBones[i], liveVis, photoVis, photoBodySmr, photoLayer, 0);
                    dstBones[i] = mapped != null ? mapped : photoBodySmr.rootBone;
                    if (mapped != null) validMapped++;
                }
                if (validMapped == 0) return null;

                Transform dstRootBone = srcSmr.rootBone != null
                    ? MapOrCloneBone(st, srcSmr.rootBone, liveVis, photoVis, photoBodySmr, photoLayer, 0)
                    : photoBodySmr.rootBone;
                if (dstRootBone == null) dstRootBone = photoBodySmr.rootBone;

                Transform dstParent = srcSmr.transform.parent != null
                    ? MapOrCloneBone(st, srcSmr.transform.parent, liveVis, photoVis, photoBodySmr, photoLayer, 0)
                    : photoVis.transform;
                if (dstParent == null) dstParent = photoVis.transform;

                GameObject dstGo = new GameObject(ClonePrefix + srcSmr.gameObject.name);
                dstGo.layer = photoLayer;
                Transform dt = dstGo.transform;
                dt.SetParent(dstParent, false);
                dt.localPosition = srcSmr.transform.localPosition;
                dt.localRotation = srcSmr.transform.localRotation;
                dt.localScale = srcSmr.transform.localScale;

                SkinnedMeshRenderer dstSmr = dstGo.AddComponent<SkinnedMeshRenderer>();
                dstSmr.sharedMesh = srcSmr.sharedMesh;
                dstSmr.bones = dstBones;
                dstSmr.rootBone = dstRootBone;
                dstSmr.localBounds = srcSmr.localBounds;
                dstSmr.updateWhenOffscreen = true;
                dstSmr.quality = srcSmr.quality;
                dstSmr.shadowCastingMode = srcSmr.shadowCastingMode;
                dstSmr.receiveShadows = srcSmr.receiveShadows;
                dstSmr.lightProbeUsage = srcSmr.lightProbeUsage;
                dstSmr.reflectionProbeUsage = srcSmr.reflectionProbeUsage;

                SyncedPiece piece = new SyncedPiece
                {
                    SrcSmr = srcSmr,
                    DstGo = dstGo,
                    DstSmr = dstSmr,
                    SrcSmrId = srcSmr.GetInstanceID(),
                    SrcMeshId = srcSmr.sharedMesh != null ? srcSmr.sharedMesh.GetInstanceID() : 0,
                    SrcMatId = srcSmr.sharedMaterial != null ? srcSmr.sharedMaterial.GetInstanceID() : 0,
                    SrcTexId = 0
                };

                // 克隆独立材质实例：100% 复用原贴图（零额外显存），同时确保描边与布光微调绝不污染活体原材质
                Material[] srcMats = srcSmr.sharedMaterials;
                if (srcMats != null && srcMats.Length > 0)
                {
                    Material[] dstMats = new Material[srcMats.Length];
                    for (int i = 0; i < srcMats.Length; i++)
                    {
                        Material sm = srcMats[i];
                        if (sm != null)
                        {
                            Material copy = new Material(sm);
                            copy.name = CloneMatPrefix + sm.name;
                            dstMats[i] = copy;
                            piece.OwnedMaterials.Add(copy);
                        }
                    }
                    dstSmr.sharedMaterials = dstMats;
                    Texture t0 = GetSkinTex(srcMats[0]);
                    if (t0 != null) piece.SrcTexId = t0.GetInstanceID();
                }

                SyncPieceBlendShapes(piece);
                return piece;
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[BodyParts] ClonePiece err (" + (srcSmr != null ? srcSmr.name : "null") + "): " + ex.Message);
                return null;
            }
        }

        private static void SyncBlendShapesFast()
        {
            if (States.Count == 0) return;
            foreach (var kv in States)
            {
                CharSyncState st = kv.Value;
                if (st == null || st.Pieces.Count == 0) continue;
                for (int i = 0; i < st.Pieces.Count; i++)
                    SyncPieceBlendShapes(st.Pieces[i]);
            }
        }

        private static void SyncPieceBlendShapes(SyncedPiece piece)
        {
            if (piece == null || piece.SrcSmr == null || piece.DstSmr == null) return;
            Mesh mesh = piece.DstSmr.sharedMesh;
            if (mesh == null) return;
            int cnt = mesh.blendShapeCount;
            if (cnt <= 0) return;
            for (int i = 0; i < cnt; i++)
            {
                float w = piece.SrcSmr.GetBlendShapeWeight(i);
                if (Mathf.Abs(piece.DstSmr.GetBlendShapeWeight(i) - w) > 0.01f)
                    piece.DstSmr.SetBlendShapeWeight(i, w);
            }
        }

        private static void SyncRuntimeBodySkinTexture(
            ulong charGuid,
            CharSyncState st,
            CharacterVisual liveVis,
            SkinnedMeshRenderer liveBodySmr,
            SkinnedMeshRenderer photoBodySmr)
        {
            try
            {
                // 如果用户在拍照模式里刚刚自己换了套装，还原运行时皮肤贴图覆盖以免盖住新服装
                if (PhotoStudioOutfits.HasChangedOutfit(charGuid))
                {
                    RestoreBodySkinOverride(st);
                    return;
                }

                Material liveMat = liveBodySmr.sharedMaterial;
                Material photoMat = photoBodySmr.sharedMaterial;
                if (liveMat == null || photoMat == null || liveMat == photoMat) return;
                // 若当前正使用影棚 PBR 替换材质，跳过覆盖（保持底层材质同步状态，关掉 PBR 时自动无损生效）
                if ((photoMat.name ?? "").StartsWith("__PPS_", StringComparison.Ordinal)) return;

                string propName = GetSkinTexPropName(photoMat);
                if (string.IsNullOrEmpty(propName)) return;

                Texture liveTex = GetSkinTex(liveMat);
                Texture photoTex = photoMat.GetTexture(propName);
                if (liveTex == null) return;

                if (st.HasSkinTexOverride && st.OverriddenPhotoMat == photoMat && st.AppliedLiveTex == liveTex && photoTex == liveTex)
                    return;

                // 仅当活体主身体材质贴图明显不同于 TextureDictionary（说明有运行时贴图覆写未被官方拍照复制）时同步
                if (liveTex != photoTex && !IsTextureInDictionary(liveVis, liveTex))
                {
                    if (!st.HasSkinTexOverride || st.OverriddenPhotoMat != photoMat)
                    {
                        RestoreBodySkinOverride(st);
                        st.OverriddenPhotoMat = photoMat;
                        st.OverriddenPropName = propName;
                        st.OrigPhotoTex = photoTex;
                        st.HasSkinTexOverride = true;
                    }
                    photoMat.SetTexture(propName, liveTex);
                    st.AppliedLiveTex = liveTex;
                }
            }
            catch { }
        }

        private static bool IsTextureInDictionary(CharacterVisual vis, Texture tex)
        {
            if (vis == null || tex == null) return false;
            try
            {
                Dictionary<string, Texture> dict = vis.TextureDictionary;
                if (dict == null) return false;
                foreach (var kv in dict)
                {
                    if (kv.Value == tex) return true;
                }
            }
            catch { }
            return false;
        }

        private static string GetSkinTexPropName(Material m)
        {
            if (m == null) return null;
            if (m.HasProperty("_BaseMap")) return "_BaseMap";
            if (m.HasProperty("_MainTex")) return "_MainTex";
            return null;
        }

        private static Texture GetSkinTex(Material m)
        {
            if (m == null) return null;
            if (m.HasProperty("_BaseMap"))
            {
                Texture t = m.GetTexture("_BaseMap");
                if (t != null) return t;
            }
            if (m.HasProperty("_MainTex"))
                return m.GetTexture("_MainTex");
            return null;
        }

        private static void RestoreBodySkinOverride(CharSyncState st)
        {
            if (st == null || !st.HasSkinTexOverride) return;
            try
            {
                if (st.OverriddenPhotoMat != null && !string.IsNullOrEmpty(st.OverriddenPropName) && st.OrigPhotoTex != null)
                    st.OverriddenPhotoMat.SetTexture(st.OverriddenPropName, st.OrigPhotoTex);
            }
            catch { }
            st.HasSkinTexOverride = false;
            st.OverriddenPhotoMat = null;
            st.OverriddenPropName = null;
            st.OrigPhotoTex = null;
            st.AppliedLiveTex = null;
        }

        private static void DisposeCharState(CharSyncState st)
        {
            if (st == null) return;
            RestoreBodySkinOverride(st);

            for (int i = st.Pieces.Count - 1; i >= 0; i--)
            {
                SyncedPiece p = st.Pieces[i];
                if (p == null) continue;
                for (int mi = 0; mi < p.OwnedMaterials.Count; mi++)
                {
                    if (p.OwnedMaterials[mi] != null)
                    {
                        try { UnityEngine.Object.Destroy(p.OwnedMaterials[mi]); } catch { }
                    }
                }
                p.OwnedMaterials.Clear();
                if (p.DstGo != null)
                {
                    try { UnityEngine.Object.Destroy(p.DstGo); } catch { }
                    p.DstGo = null;
                }
            }
            st.Pieces.Clear();

            for (int i = st.SpawnedBones.Count - 1; i >= 0; i--)
            {
                if (st.SpawnedBones[i] != null)
                {
                    try { UnityEngine.Object.Destroy(st.SpawnedBones[i]); } catch { }
                }
            }
            st.SpawnedBones.Clear();
            st.LiveToPhotoBone.Clear();
            st.NativePhotoBones.Clear();
            st.ClonedBoneByKey.Clear();
        }
    }
}
