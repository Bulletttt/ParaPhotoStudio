// PhotoStudioExpressions.cs —— v0.8.0 动作分类库（中英双语检索）+ 动作与表情分离引擎（独立双进度条）
// 核心机制：
// 1) 扫描 AssetManager 全部官方与 MOD 动画，结合 Setting.Animations 语义名与路径自动归类并生成中文标签，支持中英文瞬时检索。
// 2) 肢体动作运行在 Animancer Layer 0（当前官方目标与右侧官方 UI 实时同步，切换其他角色时同样可独立控制姿势与进度）。
// 3) 面部表情运行在 Paralives 原生 AnimancerLayer.EmotionAndFace (Layer 2)，使用按官方 FaceMaster 骨骼子树生成的 AvatarMask，
//    支持独立选择任意动作的面部表情、独立拖动表情帧进度 (0~1) 与调节表情混合权重 (0~1)，可选是否携带头部姿态。
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Animancer;
using HarmonyLib;
using UnityEngine;

namespace ParaPhotoStudio
{
    public sealed class AnimCatalogEntry
    {
        public ulong Guid;
        public string RawName;
        public string CleanName;
        public string ChineseLabel;
        public string DisplayText;
        public string FolderPath;
        public string UnitName;
        public string SearchBlob;
        public int Category;      // 1=情绪, 2=站坐, 3=行走, 4=社交, 5=日常, 6=运动, 8=其他
        public bool IsMod;
        public bool IsNonAdult;
        public bool IsTestAsset;
    }

    public sealed class CharMotionState
    {
        public bool BodyOverrideActive;
        public ulong BodyGuid;
        public float BodyTime;
        public AnimancerState BodyState;

        public bool ExprEnabled;
        public bool IncludeHead;
        public ulong ExprGuid;
        public float ExprTime = 0.50f;
        public float ExprWeight = 1.00f;
        public AnimancerState ExprState;

        public AvatarMask AppliedMask;
        public bool AppliedIncludeHead;
        public ulong CachedBodyGuid;
        public float CachedBodyTime = -1f;
        public bool HasBodyHeadCache;
        public Quaternion BodyNeckRot;
        public Quaternion BodyHeadRot;
        public bool Dirty;
    }

    public static class PhotoStudioExpressions
    {
        public static readonly string[] CategoryNames = new string[]
        {
            "全部", "情绪", "站坐", "行走", "社交", "日常", "运动", "模组", "其他"
        };

        public const int CatAll = 0;
        public const int CatEmotion = 1;
        public const int CatPose = 2;
        public const int CatWalk = 3;
        public const int CatSocial = 4;
        public const int CatDaily = 5;
        public const int CatSport = 6;
        public const int CatMod = 7;
        public const int CatOther = 8;

        public static string LastError = "";

        private static readonly FieldInfo FiAnimancer = typeof(CharacterAnimator).GetField("_animancer", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        private static readonly FieldInfo FiPhotoData = typeof(UIPhotoMode).GetField("_currentData", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        private static readonly FieldInfo FiPrevAnim = typeof(UIPhotoMode).GetField("_previousAnimation", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);

        private static readonly List<AnimCatalogEntry> AllEntries = new List<AnimCatalogEntry>();
        private static readonly Dictionary<ulong, AnimCatalogEntry> EntryByGuid = new Dictionary<ulong, AnimCatalogEntry>();
        private static readonly int[] CategoryCounts = new int[9];
        private static bool _catalogLoaded = false;

        private static readonly Dictionary<ulong, CharMotionState> StatesByChar = new Dictionary<ulong, CharMotionState>();
        private static readonly Dictionary<string, AvatarMask> MaskCache = new Dictionary<string, AvatarMask>();
        private static bool _loggedMaskOnce = false;
        private static ulong _trackedOfficialGuid = 0UL;
        private static ulong _trackedOfficialAnimGuid = 0UL;
        private static float _trackedOfficialAnimTime = 0f;

        private static readonly List<AnimCatalogEntry> FilteredBuffer = new List<AnimCatalogEntry>();
        private static int _lastFilterCat = -1;
        private static string _lastFilterQuery = null;
        private static int _catalogRevision = 0;
        private static int _lastFilterRev = -1;

        public static void ResetSessionDiag()
        {
            LastError = "";
            _loggedMaskOnce = false;
            _trackedOfficialGuid = 0UL;
            _trackedOfficialAnimGuid = 0UL;
            _trackedOfficialAnimTime = 0f;
        }

        public static bool IsCharacterPinned(ulong charGuid)
        {
            if (charGuid == 0UL) return false;
            CharMotionState st;
            return StatesByChar.TryGetValue(charGuid, out st) && st != null && (st.BodyOverrideActive || st.ExprEnabled);
        }

        public static int TotalCount { get { return AllEntries.Count; } }

        public static int GetCategoryCount(int cat)
        {
            if (cat < 0 || cat >= CategoryCounts.Length) return 0;
            return CategoryCounts[cat];
        }

        public static void EnsureCatalogLoaded()
        {
            if (_catalogLoaded && AllEntries.Count > 0) return;
            RefreshCatalog();
        }

        public static void RefreshCatalog()
        {
            AllEntries.Clear();
            EntryByGuid.Clear();
            for (int i = 0; i < CategoryCounts.Length; i++) CategoryCounts[i] = 0;
            _catalogLoaded = true;
            _catalogRevision++;
            LastError = "";

            try
            {
                AssetManager am = AssetManager.Instance;
                if (am == null) return;

                Dictionary<ulong, AssetData> dict = am.GetAssetDictionary();
                if (dict == null || dict.Count == 0) return;

                Dictionary<ulong, string> guidToUnitName = BuildSettingUnitNameMap();

                foreach (var kv in dict)
                {
                    AssetData asset = kv.Value;
                    if (asset == null) continue;
                    if (asset.AssetType != AssetType.Animation) continue;

                    ulong guid = asset.GUID != 0UL ? asset.GUID : kv.Key;
                    if (guid == 0UL || EntryByGuid.ContainsKey(guid)) continue;

                    string rawName = asset.FileNameNoExtension;
                    if (string.IsNullOrEmpty(rawName)) rawName = asset.FileName ?? ("Anim_" + guid);
                    string folder = asset.FilePathNoName ?? "";
                    string fullPath = asset.FilePath ?? "";

                    // 检查 Addressable 所属 Catalog 路径（判断官方 Main.mod 内打包资产 vs 外置 MOD）
                    bool fromMainModCatalog = false;
                    if (asset.AddressableCatalogGUID != 0UL)
                    {
                        AssetData catAsset;
                        if (dict.TryGetValue(asset.AddressableCatalogGUID, out catAsset) && catAsset != null)
                        {
                            if (ContainsCI(catAsset.FilePath, "Main.mod"))
                                fromMainModCatalog = true;
                        }
                    }

                    // 过滤官方废弃 Addressable 测试包 HumanDizzyAnimation（会导致角色缩放归零/消失）
                    if (guid == 5623281580616353518UL
                        || (fromMainModCatalog && string.Equals(rawName, "HumanDizzyAnimation", StringComparison.OrdinalIgnoreCase)))
                        continue;

                    string unitName;
                    guidToUnitName.TryGetValue(guid, out unitName);
                    if (unitName == null) unitName = "";

                    AnimCatalogEntry entry = BuildEntry(guid, rawName, folder, fullPath, unitName, asset.IsResourceAsset || fromMainModCatalog);
                    AllEntries.Add(entry);
                    EntryByGuid[guid] = entry;
                }

                AllEntries.Sort(CompareEntries);

                for (int i = 0; i < AllEntries.Count; i++)
                {
                    AnimCatalogEntry e = AllEntries[i];
                    CategoryCounts[CatAll]++;
                    if (e.Category >= 1 && e.Category < CategoryCounts.Length)
                        CategoryCounts[e.Category]++;
                    if (e.IsMod)
                        CategoryCounts[CatMod]++;
                }

                PhotoStudioPlugin.LogBoth("Animation catalog loaded: total=" + AllEntries.Count
                    + " (情绪=" + CategoryCounts[CatEmotion]
                    + ", 站坐=" + CategoryCounts[CatPose]
                    + ", 行走=" + CategoryCounts[CatWalk]
                    + ", 社交=" + CategoryCounts[CatSocial]
                    + ", 日常=" + CategoryCounts[CatDaily]
                    + ", 运动=" + CategoryCounts[CatSport]
                    + ", 模组=" + CategoryCounts[CatMod]
                    + ", 其他=" + CategoryCounts[CatOther] + ")");
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                PhotoStudioPlugin.LogBoth("RefreshCatalog error: " + ex);
            }
        }

        public static List<AnimCatalogEntry> GetFiltered(int category, string query)
        {
            EnsureCatalogLoaded();
            string normQ = (query ?? "").Trim();
            if (_lastFilterRev == _catalogRevision && _lastFilterCat == category && string.Equals(_lastFilterQuery, normQ, StringComparison.Ordinal))
                return FilteredBuffer;

            _lastFilterRev = _catalogRevision;
            _lastFilterCat = category;
            _lastFilterQuery = normQ;
            FilteredBuffer.Clear();

            string[] terms = null;
            if (!string.IsNullOrEmpty(normQ))
                terms = normQ.ToLowerInvariant().Split(new char[] { ' ', '\t', ',', '，', '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < AllEntries.Count; i++)
            {
                AnimCatalogEntry e = AllEntries[i];
                if (category == CatMod)
                {
                    if (!e.IsMod) continue;
                }
                else if (category != CatAll)
                {
                    if (e.Category != category) continue;
                }

                if (terms != null && terms.Length > 0)
                {
                    bool allMatch = true;
                    for (int t = 0; t < terms.Length; t++)
                    {
                        if (!MatchesTerm(e.SearchBlob, terms[t]))
                        {
                            allMatch = false;
                            break;
                        }
                    }
                    if (!allMatch) continue;
                }

                FilteredBuffer.Add(e);
            }
            return FilteredBuffer;
        }

        public static string GetCategoryName(int cat)
        {
            return PhotoStudioI18n.T("cat_" + Mathf.Clamp(cat, 0, 8));
        }

        public static string GetEntryDisplayText(AnimCatalogEntry e)
        {
            if (e == null) return PhotoStudioI18n.T("not_selected");
            if (PhotoStudioI18n.IsEn)
                return (e.IsMod ? "[MOD] " : "") + e.CleanName;
            return e.DisplayText;
        }

        public static string GetFriendlyName(ulong guid)
        {
            if (guid == 0UL) return PhotoStudioI18n.T("not_selected");
            EnsureCatalogLoaded();
            AnimCatalogEntry e;
            if (EntryByGuid.TryGetValue(guid, out e) && e != null)
                return GetEntryDisplayText(e);
            try
            {
                AssetManager am = AssetManager.Instance;
                if (am != null)
                {
                    string n = am.GetAssetName(guid);
                    if (!string.IsNullOrEmpty(n)) return CleanRawName(n);
                }
            }
            catch { }
            return (PhotoStudioI18n.IsEn ? "Anim #" : "动画 #") + (guid % 10000);
        }

        public static CharMotionState GetOrCreateState(ulong charGuid)
        {
            CharMotionState st;
            if (!StatesByChar.TryGetValue(charGuid, out st) || st == null)
            {
                st = new CharMotionState();
                StatesByChar[charGuid] = st;
            }
            return st;
        }

        public static CharMotionState TryGetState(ulong charGuid)
        {
            if (charGuid == 0UL) return null;
            CharMotionState st;
            return StatesByChar.TryGetValue(charGuid, out st) ? st : null;
        }

        public static ulong GetCurrentBodyGuid(UIPhotoMode ui, CharacterVisual vis, ulong charGuid)
        {
            if (charGuid == 0UL) return 0UL;
            if (ui != null && charGuid == ui.CurrentCharacterGUID)
            {
                UIPhotoModeData data = GetPhotoData(ui);
                if (data != null && data.Animation != 0UL) return data.Animation;
            }
            CharMotionState st = TryGetState(charGuid);
            if (st != null && st.BodyOverrideActive && st.BodyGuid != 0UL)
                return st.BodyGuid;
            if (vis != null && vis.CharacterAnimator != null)
                return vis.CharacterAnimator.CurrentlyPlayingAnimationGUID;
            return 0UL;
        }

        public static float GetCurrentBodyTime(UIPhotoMode ui, CharacterVisual vis, ulong charGuid)
        {
            if (charGuid == 0UL) return 0f;
            if (ui != null && charGuid == ui.CurrentCharacterGUID)
            {
                UIPhotoModeData data = GetPhotoData(ui);
                if (data != null) return Mathf.Clamp01(data.AnimationTime);
            }
            CharMotionState st = TryGetState(charGuid);
            if (st != null && st.BodyOverrideActive)
                return Mathf.Clamp01(st.BodyTime);

            AnimancerComponent anim = GetAnimancer(vis);
            if (anim != null && anim.Layers != null && anim.Layers.Count > 0)
            {
                AnimancerState cur = anim.Layers[0].CurrentState;
                if (cur != null)
                {
                    float nt = cur.NormalizedTime;
                    if (!float.IsNaN(nt) && !float.IsInfinity(nt))
                        return nt - Mathf.Floor(nt);
                }
            }
            return 0f;
        }

        public static void SetBodyAnimation(UIPhotoMode ui, CharacterVisual vis, ulong charGuid, ulong animGuid)
        {
            if (vis == null || charGuid == 0UL || animGuid == 0UL) return;
            CharacterAnimator ca = vis.CharacterAnimator;
            if (ca == null) return;

            try
            {
                AnimancerState state = ca.PlayAnimation(animGuid, null, 0f, 1f);
                if (ui != null && charGuid == ui.CurrentCharacterGUID)
                {
                    UIPhotoModeData data = GetPhotoData(ui);
                    if (data != null)
                    {
                        data.CurrentAnimancerState = state;
                        data.Animation = animGuid;
                        data.AnimationTime = 0f;
                    }
                    if (FiPrevAnim != null)
                        FiPrevAnim.SetValue(ui, animGuid);
                }

                CharMotionState st = GetOrCreateState(charGuid);
                st.BodyGuid = animGuid;
                st.BodyTime = 0f;
                st.BodyState = state;
                st.BodyOverrideActive = true;
                if (state != null)
                {
                    state.IsPlaying = true;
                    state.Speed = 0f;
                    state.NormalizedTime = 0f;
                }
                if (ui != null && charGuid == ui.CurrentCharacterGUID)
                {
                    _trackedOfficialGuid = charGuid;
                    _trackedOfficialAnimGuid = animGuid;
                    _trackedOfficialAnimTime = 0f;
                }
                st.Dirty = true;
                LastError = "";
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                PhotoStudioPlugin.LogBoth("SetBodyAnimation error: " + ex);
            }
        }

        public static void SetBodyTime(UIPhotoMode ui, CharacterVisual vis, ulong charGuid, float normTime)
        {
            if (vis == null || charGuid == 0UL) return;
            normTime = Mathf.Clamp01(normTime);

            try
            {
                AnimancerComponent anim = GetAnimancer(vis);
                AnimancerState ownState = (anim != null && anim.Layers != null && anim.Layers.Count > 0)
                    ? anim.Layers[0].CurrentState : null;

                if (ui != null && charGuid == ui.CurrentCharacterGUID)
                {
                    UIPhotoModeData data = GetPhotoData(ui);
                    if (data != null)
                    {
                        if (ownState != null && data.CurrentAnimancerState != ownState)
                            data.CurrentAnimancerState = ownState;
                        data.AnimationTime = normTime;
                        if (data.CurrentAnimancerState != null)
                        {
                            data.CurrentAnimancerState.IsPlaying = true;
                            data.CurrentAnimancerState.Speed = 0f;
                            data.CurrentAnimancerState.NormalizedTime = normTime;
                        }
                    }
                    _trackedOfficialGuid = charGuid;
                    _trackedOfficialAnimTime = normTime;
                }

                CharMotionState st = GetOrCreateState(charGuid);
                st.BodyTime = normTime;
                st.BodyOverrideActive = true;
                if (ownState != null) st.BodyState = ownState;
                if (st.BodyState != null)
                {
                    st.BodyState.IsPlaying = true;
                    st.BodyState.Speed = 0f;
                    st.BodyState.NormalizedTime = normTime;
                }
                st.Dirty = true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }

        public static void SetExpressionAnimation(ulong charGuid, ulong animGuid)
        {
            if (charGuid == 0UL || animGuid == 0UL) return;
            CharMotionState st = GetOrCreateState(charGuid);
            bool isFirstOrChanged = (!st.ExprEnabled || st.ExprGuid != animGuid);
            st.ExprGuid = animGuid;
            st.ExprEnabled = true;
            if (isFirstOrChanged && (st.ExprTime < 0.05f || st.ExprTime > 0.95f))
                st.ExprTime = 0.50f;
            st.Dirty = true;
            LastError = "";
        }

        public static void SetExpressionEnabled(ulong charGuid, CharacterVisual vis, bool enabled)
        {
            if (charGuid == 0UL) return;
            CharMotionState st = GetOrCreateState(charGuid);
            st.ExprEnabled = enabled;
            st.Dirty = true;
            if (!enabled && vis != null)
                StopExpressionLayer(vis, st);
        }

        public static void SetExpressionIncludeHead(ulong charGuid, bool includeHead)
        {
            if (charGuid == 0UL) return;
            CharMotionState st = GetOrCreateState(charGuid);
            if (st.IncludeHead != includeHead)
            {
                st.IncludeHead = includeHead;
                st.Dirty = true;
            }
        }

        public static void SetExpressionTime(ulong charGuid, float normTime)
        {
            if (charGuid == 0UL) return;
            CharMotionState st = GetOrCreateState(charGuid);
            st.ExprTime = Mathf.Clamp01(normTime);
            st.Dirty = true;
        }

        public static void SetExpressionWeight(ulong charGuid, float weight)
        {
            if (charGuid == 0UL) return;
            CharMotionState st = GetOrCreateState(charGuid);
            st.ExprWeight = Mathf.Clamp01(weight);
            st.Dirty = true;
        }

        public static void ResetCharacterExpression(ulong charGuid, CharacterVisual vis)
        {
            ResetCharacterExpression(charGuid, vis, true);
        }

        public static void ResetCharacterExpression(ulong charGuid, CharacterVisual vis, bool evaluateNow)
        {
            if (charGuid == 0UL) return;
            CharMotionState st = TryGetState(charGuid);
            if (st == null) return;
            bool wasActive = st.ExprEnabled || st.ExprGuid != 0UL || st.ExprState != null || st.AppliedMask != null;
            st.ExprEnabled = false;
            st.ExprGuid = 0UL;
            st.ExprTime = 0.50f;
            st.ExprWeight = 1.00f;
            st.IncludeHead = false;
            st.HasBodyHeadCache = false;
            st.Dirty = false;
            if (wasActive && vis != null) StopExpressionLayer(vis, st, evaluateNow);
        }

        public static CharMotionState CapturePoseMotionSnapshot(UIPhotoMode ui, CharacterVisual vis, ulong charGuid)
        {
            if (charGuid == 0UL) return null;
            CharMotionState snap = new CharMotionState();
            snap.BodyGuid = GetCurrentBodyGuid(ui, vis, charGuid);
            snap.BodyTime = GetCurrentBodyTime(ui, vis, charGuid);
            CharMotionState existing = TryGetState(charGuid);
            if (existing != null)
            {
                snap.ExprEnabled = existing.ExprEnabled;
                snap.IncludeHead = existing.IncludeHead;
                snap.ExprGuid = existing.ExprGuid;
                snap.ExprTime = existing.ExprTime;
                snap.ExprWeight = existing.ExprWeight;
            }
            return snap;
        }

        public static void ApplyPoseBaseAnim(UIPhotoMode ui, ulong charGuid, CharacterVisual vis,
            ulong bodyGuid, float bodyTime, bool exprOn, bool exprIncHead, ulong exprGuid, float exprTime, float exprWeight)
        {
            if (charGuid == 0UL || vis == null) return;
            if (bodyGuid != 0UL)
            {
                SetBodyAnimation(ui, vis, charGuid, bodyGuid);
                SetBodyTime(ui, vis, charGuid, bodyTime);
            }
            if (exprOn && exprGuid != 0UL)
            {
                SetExpressionIncludeHead(charGuid, exprIncHead);
                SetExpressionAnimation(charGuid, exprGuid);
                SetExpressionTime(charGuid, exprTime);
                SetExpressionWeight(charGuid, exprWeight);
            }
            else
            {
                SetExpressionEnabled(charGuid, vis, false);
            }
        }

        public static void ApplyPoseExpressionOnly(ulong charGuid, CharacterVisual vis,
            bool exprOn, bool exprIncHead, ulong exprGuid, float exprTime, float exprWeight)
        {
            if (charGuid == 0UL || vis == null) return;
            if (exprOn && exprGuid != 0UL)
            {
                SetExpressionIncludeHead(charGuid, exprIncHead);
                SetExpressionAnimation(charGuid, exprGuid);
                SetExpressionTime(charGuid, exprTime);
                SetExpressionWeight(charGuid, exprWeight);
            }
            else
            {
                SetExpressionEnabled(charGuid, vis, false);
            }
        }

        // 修复官方 UIPhotoMode.InitializeAnimatorFields 切人时不更新 CurrentAnimancerState 且共用同一个 AnimationTime 的原版 Bug！
        public static void OnOfficialInitializeAnimatorFields(UIPhotoMode ui)
        {
            if (ui == null || !ui.PhotoModeActive) return;
            SyncOfficialCharacterBinding(ui, true);
        }

        private static void SyncOfficialCharacterBinding(UIPhotoMode ui, bool forceRebind)
        {
            if (ui == null) return;
            UIPhotoModeData data = GetPhotoData(ui);
            if (data == null) return;

            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;
            var visuals = cm.PhotoModeDuplicatedCharacterVisuals;

            ulong curGuid = ui.CurrentCharacterGUID;
            if (curGuid == 0UL) return;

            // 1) 官方选中角色发生了切换：先把上一个角色定格锁进独立状态，再把 _currentData 彻底改绑到新角色自己的 Layer 0！
            if (forceRebind || curGuid != _trackedOfficialGuid)
            {
                if (_trackedOfficialGuid != 0UL && _trackedOfficialGuid != curGuid)
                {
                    CharacterVisual oldVis;
                    if (visuals.TryGetValue(_trackedOfficialGuid, out oldVis) && oldVis != null)
                    {
                        AnimancerComponent oldAnim = GetAnimancer(oldVis);
                        AnimancerState oldState = (oldAnim != null && oldAnim.Layers != null && oldAnim.Layers.Count > 0)
                            ? oldAnim.Layers[0].CurrentState : null;
                        CharMotionState stOld = GetOrCreateState(_trackedOfficialGuid);
                        if (_trackedOfficialAnimGuid != 0UL) stOld.BodyGuid = _trackedOfficialAnimGuid;
                        else if (oldVis.CharacterAnimator != null) stOld.BodyGuid = oldVis.CharacterAnimator.CurrentlyPlayingAnimationGUID;
                        stOld.BodyTime = Mathf.Clamp01(_trackedOfficialAnimTime);
                        if (oldState != null)
                        {
                            stOld.BodyState = oldState;
                            oldState.IsPlaying = true;
                            oldState.Speed = 0f;
                            oldState.NormalizedTime = stOld.BodyTime;
                        }
                        stOld.BodyOverrideActive = true;
                    }
                }

                CharacterVisual newVis;
                if (visuals.TryGetValue(curGuid, out newVis) && newVis != null)
                {
                    AnimancerComponent newAnim = GetAnimancer(newVis);
                    AnimancerState newState = (newAnim != null && newAnim.Layers != null && newAnim.Layers.Count > 0)
                        ? newAnim.Layers[0].CurrentState : null;

                    CharMotionState stNew = GetOrCreateState(curGuid);
                    ulong targetAnimGuid;
                    float targetTime;

                    if (stNew.BodyOverrideActive)
                    {
                        targetAnimGuid = stNew.BodyGuid != 0UL ? stNew.BodyGuid
                            : (newVis.CharacterAnimator != null ? newVis.CharacterAnimator.CurrentlyPlayingAnimationGUID : data.Animation);
                        targetTime = Mathf.Clamp01(stNew.BodyTime);
                    }
                    else
                    {
                        targetAnimGuid = newVis.CharacterAnimator != null
                            ? newVis.CharacterAnimator.CurrentlyPlayingAnimationGUID : data.Animation;
                        targetTime = 0f;
                        if (newState != null)
                        {
                            float nt = newState.NormalizedTime;
                            if (!float.IsNaN(nt) && !float.IsInfinity(nt))
                                targetTime = Mathf.Clamp01(nt - Mathf.Floor(nt));
                        }
                        stNew.BodyGuid = targetAnimGuid;
                        stNew.BodyTime = targetTime;
                        stNew.BodyOverrideActive = true;
                    }

                    if (newState == null && targetAnimGuid != 0UL && newVis.CharacterAnimator != null)
                        newState = newVis.CharacterAnimator.PlayAnimation(targetAnimGuid, null, 0f, 1f);

                    if (newState != null)
                    {
                        newState.IsPlaying = true;
                        newState.Speed = 0f;
                        newState.NormalizedTime = targetTime;
                        data.CurrentAnimancerState = newState;
                        stNew.BodyState = newState;
                    }

                    data.Animation = targetAnimGuid;
                    data.AnimationTime = targetTime;
                    if (FiPrevAnim != null) FiPrevAnim.SetValue(ui, targetAnimGuid);

                    _trackedOfficialGuid = curGuid;
                    _trackedOfficialAnimGuid = targetAnimGuid;
                    _trackedOfficialAnimTime = targetTime;
                }
                return;
            }

            // 2) 同一个官方角色：每帧校验 CurrentAnimancerState 是否属于该角色，并持续记录其最新独立进度（兼容右侧官方滑块拖动！）
            CharacterVisual curVis;
            if (visuals.TryGetValue(curGuid, out curVis) && curVis != null)
            {
                AnimancerComponent curAnim = GetAnimancer(curVis);
                AnimancerState ownState = (curAnim != null && curAnim.Layers != null && curAnim.Layers.Count > 0)
                    ? curAnim.Layers[0].CurrentState : null;
                if (ownState != null && data.CurrentAnimancerState != ownState)
                    data.CurrentAnimancerState = ownState;

                float t = Mathf.Clamp01(data.AnimationTime);
                if (data.CurrentAnimancerState != null)
                {
                    data.CurrentAnimancerState.IsPlaying = true;
                    data.CurrentAnimancerState.Speed = 0f;
                    data.CurrentAnimancerState.NormalizedTime = t;
                }

                CharMotionState stCur = GetOrCreateState(curGuid);
                stCur.BodyGuid = data.Animation;
                stCur.BodyTime = t;
                stCur.BodyState = data.CurrentAnimancerState;
                stCur.BodyOverrideActive = true;

                _trackedOfficialGuid = curGuid;
                _trackedOfficialAnimGuid = data.Animation;
                _trackedOfficialAnimTime = t;
            }
        }

        public static void UpdateAll(UIPhotoMode ui)
        {
            if (!PhotoStudioPlugin.InPhotoMode) return;

            SyncOfficialCharacterBinding(ui, false);
            if (StatesByChar.Count == 0) return;

            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;

            var visuals = cm.PhotoModeDuplicatedCharacterVisuals;
            foreach (var kv in StatesByChar)
            {
                ulong guid = kv.Key;
                CharMotionState st = kv.Value;
                if (st == null) continue;
                if (!st.ExprEnabled && !st.BodyOverrideActive && !st.Dirty) continue;

                CharacterVisual vis;
                if (!visuals.TryGetValue(guid, out vis) || vis == null || !vis.gameObject.activeInHierarchy)
                    continue;

                ApplyCharacterState(ui, vis, guid, st);
            }
        }

        public static void CleanupAll()
        {
            try
            {
                CharacterManager cm = CharacterManager.Instance;
                var visuals = (cm != null) ? cm.PhotoModeDuplicatedCharacterVisuals : null;
                if (visuals != null)
                {
                    foreach (var kv in StatesByChar)
                    {
                        CharacterVisual vis;
                        if (visuals.TryGetValue(kv.Key, out vis) && vis != null)
                            StopExpressionLayer(vis, kv.Value);
                    }
                }
            }
            catch { }

            StatesByChar.Clear();
            _trackedOfficialGuid = 0UL;
            _trackedOfficialAnimGuid = 0UL;
            _trackedOfficialAnimTime = 0f;

            foreach (var kv in MaskCache)
            {
                if (kv.Value != null)
                {
                    try { UnityEngine.Object.Destroy(kv.Value); } catch { }
                }
            }
            MaskCache.Clear();
            LastError = "";
        }

        private static void ApplyCharacterState(UIPhotoMode ui, CharacterVisual vis, ulong charGuid, CharMotionState st)
        {
            CharacterAnimator ca = vis.CharacterAnimator;
            AnimancerComponent anim = GetAnimancer(vis);
            if (ca == null || anim == null) return;

            bool needEval = st.Dirty;
            bool isPrimary = (ui != null && charGuid == ui.CurrentCharacterGUID);

            try
            {
                // 1) 非官方主选中角色：保持其独立肢体帧进度
                if (!isPrimary && st.BodyOverrideActive)
                {
                    AnimancerState ownL0 = (anim.Layers != null && anim.Layers.Count > 0) ? anim.Layers[0].CurrentState : null;
                    if (ownL0 != null && st.BodyState != ownL0)
                        st.BodyState = ownL0;
                    if (st.BodyState != null)
                    {
                        st.BodyState.IsPlaying = true;
                        st.BodyState.Speed = 0f;
                        st.BodyState.NormalizedTime = Mathf.Clamp01(st.BodyTime);
                    }
                }

                // 2) 表情分离层（Animancer Layer 2 = EmotionAndFace）
                if (st.ExprEnabled && st.ExprGuid != 0UL)
                {
                    AssetManager am = AssetManager.Instance;
                    AnimationClip clip = am != null ? am.GetAnimation(st.ExprGuid, false) : null;
                    if (clip == null)
                    {
                        st.Dirty = false;
                        return;
                    }

                    AvatarMask mask = GetOrCreateFaceMask(ca, anim, st.IncludeHead);
                    if (anim.Layers.Count <= 2)
                        anim.Layers.SetMinCount(3);

                    AnimancerLayer layer2 = anim.Layers[2];
                    anim.Layers.SetAdditive(2, false);
                    if (mask != null && layer2.Mask != mask)
                    {
                        anim.Layers.SetMask(2, mask);
                        st.AppliedMask = mask;
                        st.AppliedIncludeHead = st.IncludeHead;
                        needEval = true;
                    }

                    AnimancerState es = layer2.CurrentState;
                    if (es == null || es.Clip != clip)
                    {
                        es = layer2.Play(clip);
                        needEval = true;
                    }
                    if (es != null)
                    {
                        es.IsPlaying = true;
                        es.Speed = 0f;
                        es.Weight = 1f;
                        es.NormalizedTime = Mathf.Clamp01(st.ExprTime);
                        st.ExprState = es;
                    }

                    // 底层始终放行 Humanoid Head 肌肉以保证下颌骨 (Jaw) 正常张嘴；
                    // 当「含头部动作：关」时，在肢体帧变更时采样一次纯净 Layer 0 的 Neck/Head 旋转并在 LateUpdate 锁定还原！
                    if (!st.IncludeHead)
                    {
                        ulong curBodyGuid = GetCurrentBodyGuid(ui, vis, charGuid);
                        float curBodyTime = GetCurrentBodyTime(ui, vis, charGuid);
                        if (!st.HasBodyHeadCache || st.CachedBodyGuid != curBodyGuid
                            || Mathf.Abs(st.CachedBodyTime - curBodyTime) > 0.0002f || needEval)
                        {
                            PhotoStudioLookAt.BeginFrameRestore();
                            layer2.Weight = 0f;
                            anim.Evaluate();
                            Transform neck = GetBone(vis, "Neck");
                            Transform head = GetBone(vis, "Head");
                            if (neck != null) st.BodyNeckRot = neck.localRotation;
                            if (head != null) st.BodyHeadRot = head.localRotation;
                            st.HasBodyHeadCache = (neck != null || head != null);
                            st.CachedBodyGuid = curBodyGuid;
                            st.CachedBodyTime = curBodyTime;
                            needEval = true;
                        }
                    }
                    else
                    {
                        st.HasBodyHeadCache = false;
                    }

                    layer2.Weight = Mathf.Clamp01(st.ExprWeight);
                }
                else if (st.ExprState != null || st.AppliedMask != null)
                {
                    StopExpressionLayer(vis, st);
                    needEval = false;
                }

                if (needEval)
                {
                    PhotoStudioLookAt.BeginFrameRestore();
                    anim.Evaluate();
                    if (st.ExprEnabled && !st.IncludeHead && st.HasBodyHeadCache)
                        RestoreBodyHeadPose(vis, st);
                }
                st.Dirty = false;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                st.Dirty = false;
            }
        }

        public static void ApplyHeadLocksBeforeDeform()
        {
            if (!PhotoStudioPlugin.InPhotoMode || StatesByChar.Count == 0) return;

            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;

            var visuals = cm.PhotoModeDuplicatedCharacterVisuals;
            foreach (var kv in StatesByChar)
            {
                CharMotionState st = kv.Value;
                if (st == null || !st.ExprEnabled || st.IncludeHead || !st.HasBodyHeadCache) continue;

                CharacterVisual vis;
                if (!visuals.TryGetValue(kv.Key, out vis) || vis == null || !vis.gameObject.activeInHierarchy)
                    continue;

                RestoreBodyHeadPose(vis, st);
            }
        }

        private static void RestoreBodyHeadPose(CharacterVisual vis, CharMotionState st)
        {
            Transform neck = GetBone(vis, "Neck");
            Transform head = GetBone(vis, "Head");
            if (neck != null) neck.localRotation = st.BodyNeckRot;
            if (head != null) head.localRotation = st.BodyHeadRot;
        }

        private static Transform GetBone(CharacterVisual vis, string name)
        {
            if (vis == null || vis.BoneTransformByName == null) return null;
            BoneTransform bt;
            if (vis.BoneTransformByName.TryGetValue(name, out bt) && bt != null) return bt.Transform;
            return null;
        }

        private static void StopExpressionLayer(CharacterVisual vis, CharMotionState st)
        {
            StopExpressionLayer(vis, st, true);
        }

        private static void StopExpressionLayer(CharacterVisual vis, CharMotionState st, bool evaluateNow)
        {
            try
            {
                AnimancerComponent anim = GetAnimancer(vis);
                if (anim != null && anim.Layers != null && anim.Layers.Count > 2)
                {
                    AnimancerLayer layer2 = anim.Layers[2];
                    if (layer2 != null)
                    {
                        layer2.Stop();
                        layer2.Weight = 0f;
                    }
                    anim.Layers.SetMask(2, null);
                    if (evaluateNow)
                    {
                        PhotoStudioLookAt.BeginFrameRestore();
                        anim.Evaluate();
                    }
                }
            }
            catch { }

            if (st != null)
            {
                st.ExprState = null;
                st.AppliedMask = null;
            }
        }

        private static AvatarMask GetOrCreateFaceMask(CharacterAnimator ca, AnimancerComponent anim, bool includeHead)
        {
            string rigKey = "default";
            if (ca != null && ca.AssetRig != null)
                rigKey = ca.AssetRig.GUID != 0UL ? ca.AssetRig.GUID.ToString() : ca.AssetRig.FileNameNoExtension;
            string cacheKey = rigKey + (includeHead ? "|H1" : "|H0");

            AvatarMask cached;
            if (MaskCache.TryGetValue(cacheKey, out cached) && cached != null)
                return cached;

            AvatarMask mask = new AvatarMask();
            mask.name = includeHead ? "PPS_FaceHeadMask" : "PPS_FaceOnlyMask";

            // 关闭躯干与四肢 Humanoid 部位，但始终开启 Head 部位以放行 Humanoid 下颌骨 (Jaw) 张嘴肌肉！
            // （当「含头部动作：关」时，由 LateUpdate Prefix 精准把 Neck/Head 锁回 Layer 0 肢体角度）
            for (int bp = 0; bp < 13; bp++)
                mask.SetHumanoidBodyPartActive((AvatarMaskBodyPart)bp, false);
            mask.SetHumanoidBodyPartActive(AvatarMaskBodyPart.Head, true);

            bool populated = false;
            // 优先采用与 Paralives 官方 AnimationMaskManager 完全一致的 AssetRig.Rig 模板路径
            if (ca != null && ca.AssetRig != null && ca.AssetRig.Rig != null)
            {
                Transform rigTf = ca.AssetRig.Rig.transform;
                Transform oldParent = rigTf.parent;
                try
                {
                    rigTf.parent = null;
                    mask.AddTransformPath(rigTf, true);
                    populated = (mask.transformCount > 0);
                }
                finally
                {
                    rigTf.parent = oldParent;
                }
            }

            // 兜底：直接从 Animator 节点递归生成相对路径（不修改场景层级）
            if (!populated && anim != null && anim.Animator != null)
            {
                List<string> paths = new List<string>(160);
                CollectRelativePaths(anim.Animator.transform, "", paths);
                mask.transformCount = paths.Count;
                for (int i = 0; i < paths.Count; i++)
                    mask.SetTransformPath(i, paths[i]);
            }

            int activeCount = 0;
            StringBuilder sample = _loggedMaskOnce ? null : new StringBuilder();
            int sampleCount = 0;
            int total = mask.transformCount;
            for (int i = 0; i < total; i++)
            {
                string path = mask.GetTransformPath(i);
                bool active = IsFaceTransformPath(path, includeHead);
                mask.SetTransformActive(i, active);
                if (active)
                {
                    activeCount++;
                    if (sample != null && sampleCount < 6)
                    {
                        if (sampleCount > 0) sample.Append(", ");
                        sample.Append(path);
                        sampleCount++;
                    }
                }
            }

            if (!_loggedMaskOnce)
            {
                _loggedMaskOnce = true;
                PhotoStudioPlugin.LogBoth("FaceMask created (" + cacheKey + "): active=" + activeCount + "/" + total
                    + " sample=[" + (sample != null ? sample.ToString() : "") + "]");
            }

            MaskCache[cacheKey] = mask;
            return mask;
        }

        private static void CollectRelativePaths(Transform tf, string prefix, List<string> outPaths)
        {
            if (tf == null) return;
            outPaths.Add(prefix);
            int cc = tf.childCount;
            for (int i = 0; i < cc; i++)
            {
                Transform ch = tf.GetChild(i);
                if (ch == null) continue;
                string next = string.IsNullOrEmpty(prefix) ? ch.name : (prefix + "/" + ch.name);
                CollectRelativePaths(ch, next, outPaths);
            }
        }

        private static bool IsFaceTransformPath(string path, bool includeHead)
        {
            if (string.IsNullOrEmpty(path)) return false;

            // 官方 FaceMaster 及其全部子骨骼（眉、眼皮、唇、颊、下巴、舌、鼻等全在此子树下）
            if (ContainsCI(path, "/FaceMaster/") || EndsWithCI(path, "/FaceMaster")
                || StartsWithCI(path, "FaceMaster/") || string.Equals(path, "FaceMaster", StringComparison.OrdinalIgnoreCase))
                return true;

            int slash = path.LastIndexOf('/');
            string leaf = (slash >= 0 && slash + 1 < path.Length) ? path.Substring(slash + 1) : path;
            string low = leaf.ToLowerInvariant();

            if (low == "head" || low == "neck" || low == "head_end")
                return includeHead;

            // 兼容直接挂在 Head 下的眼球/下颌/面部骨骼（不含头骨与颈骨）
            if (low.IndexOf("eye") >= 0 || low.IndexOf("lid") >= 0 || low.IndexOf("brow") >= 0
                || low.IndexOf("jaw") >= 0 || low.IndexOf("lip") >= 0 || low.IndexOf("mouth") >= 0
                || low.IndexOf("cheek") >= 0 || low.IndexOf("chin") >= 0 || low.IndexOf("nose") >= 0
                || low.IndexOf("tongue") >= 0 || low.IndexOf("teeth") >= 0 || low.IndexOf("face") >= 0
                || low.IndexOf("lash") >= 0 || low.IndexOf("pupil") >= 0)
                return true;

            return false;
        }

        private static UIPhotoModeData GetPhotoData(UIPhotoMode ui)
        {
            if (ui == null || FiPhotoData == null) return null;
            try { return FiPhotoData.GetValue(ui) as UIPhotoModeData; }
            catch { return null; }
        }

        private static AnimancerComponent GetAnimancer(CharacterVisual vis)
        {
            if (vis == null || vis.CharacterAnimator == null || FiAnimancer == null) return null;
            try { return FiAnimancer.GetValue(vis.CharacterAnimator) as AnimancerComponent; }
            catch { return null; }
        }

        // ==================== 官方 Setting.Animations 语义映射 & 自动分类翻译 ====================

        private static Dictionary<ulong, string> BuildSettingUnitNameMap()
        {
            Dictionary<ulong, string> map = new Dictionary<ulong, string>();
            try
            {
                Setting.Animations animSettings = Settings.Get<Setting.Animations>();
                if (animSettings != null && animSettings.AllAnimations != null)
                {
                    for (int i = 0; i < animSettings.AllAnimations.Length; i++)
                        CollectUnitNames(animSettings.AllAnimations[i], map, 0);
                }
            }
            catch { }
            return map;
        }

        private static void CollectUnitNames(Setting.AnimationUnit unit, Dictionary<ulong, string> map, int depth)
        {
            if (unit == null || depth > 8) return;
            if (unit.AnimationAsset != 0UL && !string.IsNullOrEmpty(unit.DisplayName))
            {
                if (!map.ContainsKey(unit.AnimationAsset))
                    map[unit.AnimationAsset] = unit.DisplayName;
            }
            if (unit.Container != null)
            {
                for (int i = 0; i < unit.Container.Length; i++)
                    CollectUnitNames(unit.Container[i], map, depth + 1);
            }
        }

        private static AnimCatalogEntry BuildEntry(ulong guid, string rawName, string folder, string fullPath, string unitName, bool isResource)
        {
            string clean = CleanRawName(rawName);
            string probe = (rawName + " " + unitName + " " + folder).ToLowerInvariant();

            bool isMod = !isResource && !ContainsCI(fullPath, "Main.mod") && !StartsWithCI(fullPath, "Species/") && !StartsWithCI(fullPath, "Animations/");
            bool isTest = ContainsCI(rawName, "DELETEME") || ContainsCI(rawName, "TEST") || ContainsCI(rawName, "NoneAnimated");
            bool isNonAdult = HasAny(probe, "dog", "rabbit", "cat", "pet", "horse", "baby", "toddler", "crib", "highchair", "diaper", "potty", "sandcastle", "plushie");

            int cat = ClassifyAnimation(probe, isNonAdult, isTest);
            string cn = BuildChineseLabel(rawName, unitName);

            string display;
            if (!string.IsNullOrEmpty(cn))
                display = (isMod ? "[MOD] " : "") + cn + "  ·  " + clean;
            else
                display = (isMod ? "[MOD] " : "") + clean;

            string searchBlob = (rawName + " " + clean + " " + cn + " " + unitName + " " + folder).ToLowerInvariant();

            AnimCatalogEntry e = new AnimCatalogEntry();
            e.Guid = guid;
            e.RawName = rawName;
            e.CleanName = clean;
            e.ChineseLabel = cn;
            e.DisplayText = display;
            e.FolderPath = folder;
            e.UnitName = unitName;
            e.SearchBlob = searchBlob;
            e.Category = cat;
            e.IsMod = isMod;
            e.IsNonAdult = isNonAdult;
            e.IsTestAsset = isTest;
            return e;
        }

        private static int CompareEntries(AnimCatalogEntry a, AnimCatalogEntry b)
        {
            if (a.IsTestAsset != b.IsTestAsset) return a.IsTestAsset ? 1 : -1;
            if (a.IsNonAdult != b.IsNonAdult) return a.IsNonAdult ? 1 : -1;
            if (a.Category != b.Category) return a.Category.CompareTo(b.Category);
            return string.Compare(a.DisplayText, b.DisplayText, StringComparison.OrdinalIgnoreCase);
        }

        private static int ClassifyAnimation(string p, bool isNonAdult, bool isTest)
        {
            if (isTest || isNonAdult) return CatOther;
            if (HasAny(p, "death", "fire", "extinguish", "pregnant", "givingbirth", "vandal", "crowbar")) return CatOther;

            // 1) 行走移动（先识别带情绪的行走，归入行走；但情绪关键词仍保留在检索与标签里）
            if (HasAny(p, "walk", "jog", "run", "stairs", "stair", "goingup", "goingdown", "ladder", "crawl", "halfstep", "endturn", "startturn", "turn90", "turn180", "turn-90", "turn-180"))
                return CatWalk;

            // 2) 社交与亲密互动
            if (HasAny(p, "kiss", "hug", "cuddle", "intima", "makelove", "flirt", "propos", "marry", "ring",
                "talk", "discuss", "listen", "handshake", "hanshake", "joke", "brag", "complain", "praise",
                "fight", "poke", "shove", "comfort", "slowdance", "dance", "sharetips", "yell", "mean", "friendly", "awkward", "motivational", "mischiev", "meaningful", "startled"))
                return CatSocial;

            // 3) 情绪与反应（最适合做面部表情库！）
            if (HasAny(p, "angry", "sad", "cry", "sob", "happy", "overjoyed", "bored", "yawn", "stressed", "tense",
                "disgust", "nausea", "embarass", "embarrass", "scare", "panic", "gloomy", "energetic", "jester",
                "serious", "surpris", "dizzy", "sick", "sneeze", "pain", "uncomfortable", "nightmare", "calmself",
                "emotion", "reaction", "needbathroom", "needhunger", "needhygiene", "needsleep", "needtopee", "bladder",
                "smile", "laugh", "giggle", "blush", "shy", "pout", "smirk", "wink", "frown", "whistle", "breathe", "breath"))
                return CatEmotion;

            // 4) 运动与健身
            if (HasAny(p, "workout", "workingout", "pushup", "pullup", "squat", "benchpress", "crunch", "plank",
                "yoga", "jumpingjack", "hopscotch", "flexmuscle", "stretch", "treadmill", "swim"))
                return CatSport;

            // 5) 站坐躺睡与静态摆拍姿态
            if (HasAny(p, "stand", "sit", "seat", "chair", "couch", "sofa", "bed", "lay", "lie", "sleep", "nap",
                "lounge", "floor", "pose", "thumbnail", "storyteller", "idle", "wait", "knees", "slouch", "uptight", "getup", "fromnap", "backtoside", "sidetoback"))
                return CatPose;

            // 6) 日常生活与物件互动
            if (HasAny(p, "eat", "drink", "coffee", "cook", "cut", "mix", "fridge", "oven", "stove", "microwave", "barbecue", "plate", "bowl", "food", "sandwich", "icecream", "apple", "mushroom",
                "read", "book", "newspaper", "phone", "call", "computer", "type", "typing", "laptop", "game", "console", "videogame", "tv",
                "music", "guitar", "piano", "triangle", "paint", "art", "contemplate", "flower", "admire", "smell",
                "clean", "wash", "shower", "bath", "brush", "teeth", "toilet", "flush", "mop", "repair", "plumb", "electr",
                "dig", "shovel", "grab", "carry", "hold", "pickup", "drop", "knock", "telescope", "vending", "coin", "spintowinni", "board", "card", "pawn", "nails", "scratch", "swingarms", "train"))
                return CatDaily;

            return CatOther;
        }

        private static string CleanRawName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw;
            if (EndsWithCI(s, ".fbx")) s = s.Substring(0, s.Length - 4);
            if (StartsWithCI(s, "TEMP_")) s = s.Substring(5);
            if (StartsWithCI(s, "Human")) s = s.Substring(5);
            if (EndsWithCI(s, "Animation")) s = s.Substring(0, s.Length - 9);
            s = s.Trim('_', '-', ' ');
            if (string.IsNullOrEmpty(s)) s = raw;
            return s;
        }

        private static readonly string[][] TokenZhMap = new string[][]
        {
            // 情绪与性格神态
            new string[] { "overjoyed", "欣喜" },
            new string[] { "happy", "开心" },
            new string[] { "smile", "微笑" },
            new string[] { "laugh", "大笑" },
            new string[] { "amused", "愉悦" },
            new string[] { "funny", "逗笑" },
            new string[] { "sad", "悲伤" },
            new string[] { "gloomy", "忧郁" },
            new string[] { "cry", "哭泣" },
            new string[] { "sob", "啜泣" },
            new string[] { "angry", "愤怒" },
            new string[] { "yell", "怒吼" },
            new string[] { "mean", "刻薄" },
            new string[] { "bored", "无聊" },
            new string[] { "yawn", "哈欠" },
            new string[] { "stressed", "焦虑" },
            new string[] { "tense", "紧张" },
            new string[] { "disgust", "嫌弃" },
            new string[] { "nausea", "反胃" },
            new string[] { "embarass", "害羞尴尬" },
            new string[] { "embarrass", "害羞尴尬" },
            new string[] { "shy", "害羞" },
            new string[] { "blush", "脸红" },
            new string[] { "flirt", "调情" },
            new string[] { "scare", "惊恐" },
            new string[] { "startled", "受惊" },
            new string[] { "panic", "惊慌" },
            new string[] { "surpris", "惊喜" },
            new string[] { "awkward", "尴尬" },
            new string[] { "serious", "严肃" },
            new string[] { "energetic", "活力" },
            new string[] { "jester", "俏皮" },
            new string[] { "mischiev", "坏笑淘气" },
            new string[] { "dizzy", "头晕" },
            new string[] { "sick", "生病" },
            new string[] { "sneeze", "打喷嚏" },
            new string[] { "pain", "疼痛" },
            new string[] { "uncomfortable", "不适" },
            new string[] { "nightmare", "噩梦惊醒" },
            new string[] { "calmself", "对镜平复" },
            new string[] { "whistle", "吹口哨" },
            new string[] { "daydream", "发呆" },
            new string[] { "contemplate", "沉思欣赏" },
            new string[] { "admire", "赞叹" },

            // 亲密与社交
            new string[] { "kisspassionate", "热吻" },
            new string[] { "kiss", "亲吻" },
            new string[] { "makelove", "亲密互动" },
            new string[] { "intima", "亲密" },
            new string[] { "cuddle", "相拥依偎" },
            new string[] { "hug", "拥抱" },
            new string[] { "propos", "求婚" },
            new string[] { "marry", "交换戒指" },
            new string[] { "slowdance", "慢舞" },
            new string[] { "dance", "跳舞" },
            new string[] { "handshake", "握手" },
            new string[] { "hanshake", "握手" },
            new string[] { "comfort", "安慰" },
            new string[] { "praise", "夸赞" },
            new string[] { "brag", "炫耀" },
            new string[] { "complain", "抱怨" },
            new string[] { "joke", "讲笑话" },
            new string[] { "fight", "推搡争执" },
            new string[] { "poke", "推搡" },
            new string[] { "friendly", "友好" },
            new string[] { "motivational", "鼓励" },
            new string[] { "meaningful", "深谈" },
            new string[] { "sharetips", "分享心得" },
            new string[] { "talker", "倾诉" },
            new string[] { "listener", "倾听" },
            new string[] { "listen", "倾听" },
            new string[] { "talk", "对话" },
            new string[] { "discuss", "交谈" },

            // 移动与姿态
            new string[] { "leisurely", "悠闲" },
            new string[] { "walk", "行走" },
            new string[] { "jog", "慢跑" },
            new string[] { "run", "奔跑" },
            new string[] { "stair", "上下楼" },
            new string[] { "ladder", "爬梯" },
            new string[] { "crawl", "爬行" },
            new string[] { "turn", "转身" },
            new string[] { "sleep", "睡觉" },
            new string[] { "nap", "小憩" },
            new string[] { "lounge", "躺椅" },
            new string[] { "couch", "沙发" },
            new string[] { "chair", "椅子" },
            new string[] { "bed", "床" },
            new string[] { "lay", "躺卧" },
            new string[] { "sit", "坐姿" },
            new string[] { "crossedarms", "抱臂" },
            new string[] { "outfitreaction", "换装反应" },
            new string[] { "pamvideo", "宣传片" },
            new string[] { "trainintro", "列车开场" },
            new string[] { "shrug", "耸肩" },
            new string[] { "wave", "挥手" },
            new string[] { "clap", "鼓掌" },
            new string[] { "cheer", "欢呼" },
            new string[] { "sigh", "叹气" },
            new string[] { "stand", "站姿" },
            new string[] { "slouch", "慵懒瘫坐" },
            new string[] { "uptight", "端坐" },
            new string[] { "relax", "放松" },
            new string[] { "focus", "专注" },
            new string[] { "pose", "摆拍" },
            new string[] { "wait", "等待" },
            new string[] { "pregnant", "孕期" },

            // 运动
            new string[] { "pushup", "俯卧撑" },
            new string[] { "pullup", "引体向上" },
            new string[] { "squat", "深蹲" },
            new string[] { "benchpress", "卧推" },
            new string[] { "crunch", "卷腹" },
            new string[] { "plank", "平板支撑" },
            new string[] { "yoga", "瑜伽" },
            new string[] { "jumpingjack", "开合跳" },
            new string[] { "flexmuscle", "秀肌肉" },
            new string[] { "stretch", "伸展" },
            new string[] { "hopscotch", "跳房子" },

            // 日常动作
            new string[] { "phone", "手机" },
            new string[] { "computer", "电脑" },
            new string[] { "laptop", "笔记本" },
            new string[] { "console", "掌机游戏" },
            new string[] { "book", "看书" },
            new string[] { "newspaper", "看报" },
            new string[] { "read", "阅读" },
            new string[] { "guitar", "弹吉他" },
            new string[] { "piano", "弹钢琴" },
            new string[] { "triangle", "三角铁" },
            new string[] { "music", "听音乐" },
            new string[] { "paint", "画画" },
            new string[] { "flower", "闻花" },
            new string[] { "coffee", "喝咖啡" },
            new string[] { "drink", "喝水" },
            new string[] { "icecream", "吃冰淇淋" },
            new string[] { "sandwich", "吃三明治" },
            new string[] { "eat", "进食" },
            new string[] { "cook", "做饭" },
            new string[] { "shower", "淋浴" },
            new string[] { "bath", "泡澡" },
            new string[] { "brushteeth", "刷牙" },
            new string[] { "toilet", "如厕" },
            new string[] { "wash", "洗手清洗" },
            new string[] { "clean", "打扫" },
            new string[] { "mop", "拖地" },
            new string[] { "repair", "修理" },
            new string[] { "telescope", "观星望远" },
            new string[] { "nails", "看指甲" },
            new string[] { "scratch", "挠头" },
            new string[] { "knock", "敲门" },
            new string[] { "carry", "抱持" },
            new string[] { "hold", "手持" },
            new string[] { "grab", "拿取" },
            new string[] { "dig", "挖土" },
            new string[] { "card", "抽牌" },

            // 幼童/宠物/特殊
            new string[] { "baby", "婴儿" },
            new string[] { "toddler", "幼儿" },
            new string[] { "child", "儿童" },
            new string[] { "dog", "狗狗" },
            new string[] { "rabbit", "兔子" },
            new string[] { "fire", "着火" },
            new string[] { "death", "倒地" },

            // 方向/结果修饰
            new string[] { "success", "成功" },
            new string[] { "fail", "失败" }
        };

        private static string BuildChineseLabel(string rawName, string unitName)
        {
            string probe = ((rawName ?? "") + " " + (unitName ?? "")).ToLowerInvariant();
            List<string> tags = new List<string>(3);
            for (int i = 0; i < TokenZhMap.Length; i++)
            {
                string key = TokenZhMap[i][0];
                string zh = TokenZhMap[i][1];
                if (probe.IndexOf(key, StringComparison.Ordinal) >= 0)
                {
                    if (!tags.Contains(zh))
                    {
                        // 避免重复短词（如已有“热吻”就不再追加“亲吻”，已有“害羞尴尬”不再追加“害羞”/“尴尬”）
                        bool covered = false;
                        for (int k = 0; k < tags.Count; k++)
                        {
                            if (tags[k].IndexOf(zh, StringComparison.Ordinal) >= 0) { covered = true; break; }
                        }
                        if (!covered)
                        {
                            tags.Add(zh);
                            if (tags.Count >= 2) break;
                        }
                    }
                }
            }
            if (tags.Count == 0) return "";
            if (tags.Count == 1) return tags[0];
            return tags[0] + " · " + tags[1];
        }

        // 中文口语同义词扩展，搜“笑/哭/亲/气/躺/走”等一字即中
        private static readonly string[][] SearchSynonyms = new string[][]
        {
            new string[] { "笑", "happy", "smile", "laugh", "amused", "funny", "joke", "overjoyed", "jester", "开心", "微笑", "大笑", "愉悦" },
            new string[] { "哭", "cry", "sob", "sad", "gloomy", "哭泣", "啜泣", "悲伤" },
            new string[] { "难过", "sad", "gloomy", "cry", "sob", "悲伤", "忧郁" },
            new string[] { "伤心", "sad", "gloomy", "cry", "sob", "悲伤", "忧郁" },
            new string[] { "生气", "angry", "yell", "fight", "mean", "愤怒", "怒吼" },
            new string[] { "怒", "angry", "yell", "fight", "愤怒", "怒吼" },
            new string[] { "气", "angry", "yell", "愤怒" },
            new string[] { "亲", "kiss", "flirt", "亲吻", "热吻" },
            new string[] { "吻", "kiss", "亲吻", "热吻" },
            new string[] { "抱", "hug", "cuddle", "carry", "hold", "拥抱", "相拥" },
            new string[] { "撩", "flirt", "wink", "调情" },
            new string[] { "羞", "embarass", "embarrass", "shy", "blush", "flirt", "害羞" },
            new string[] { "怕", "scare", "panic", "startled", "nightmare", "惊恐", "惊慌" },
            new string[] { "惊", "surpris", "startled", "scare", "惊喜", "受惊" },
            new string[] { "困", "sleep", "nap", "yawn", "tired", "睡觉", "小憩", "哈欠" },
            new string[] { "睡", "sleep", "nap", "bed", "睡觉", "小憩" },
            new string[] { "躺", "lay", "lie", "sleep", "nap", "lounge", "bed", "躺卧" },
            new string[] { "坐", "sit", "chair", "couch", "sofa", "坐姿", "沙发" },
            new string[] { "站", "stand", "idle", "pose", "站姿" },
            new string[] { "走", "walk", "step", "stair", "行走" },
            new string[] { "跑", "run", "jog", "奔跑", "慢跑" },
            new string[] { "舞", "dance", "slowdance", "跳舞", "慢舞" },
            new string[] { "吃", "eat", "food", "sandwich", "icecream", "进食" },
            new string[] { "喝", "drink", "coffee", "喝水", "喝咖啡" },
            new string[] { "书", "book", "read", "看书", "阅读" },
            new string[] { "话", "talk", "discuss", "listen", "对话", "交谈" },
            new string[] { "聊", "talk", "discuss", "listen", "对话", "交谈" },
            new string[] { "爱", "kiss", "hug", "cuddle", "flirt", "intima", "makelove", "亲密", "热吻", "拥抱" },
            new string[] { "拍", "pose", "stand", "sit", "thumbnail", "摆拍" },
            new string[] { "冷漠", "serious", "bored", "gloomy", "严肃", "无聊", "忧郁" },
            new string[] { "嫌", "disgust", "nausea", "嫌弃" },
            new string[] { "吐", "nausea", "disgust", "反胃" }
        };

        private static bool MatchesTerm(string blob, string term)
        {
            if (string.IsNullOrEmpty(term)) return true;
            if (blob.IndexOf(term, StringComparison.Ordinal) >= 0) return true;

            for (int i = 0; i < SearchSynonyms.Length; i++)
            {
                string[] group = SearchSynonyms[i];
                if (string.Equals(group[0], term, StringComparison.Ordinal))
                {
                    for (int j = 1; j < group.Length; j++)
                    {
                        if (blob.IndexOf(group[j], StringComparison.Ordinal) >= 0)
                            return true;
                    }
                    break;
                }
            }
            return false;
        }

        private static bool HasAny(string src, params string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                if (src.IndexOf(keys[i], StringComparison.Ordinal) >= 0)
                    return true;
            }
            return false;
        }

        private static bool ContainsCI(string src, string sub)
        {
            return !string.IsNullOrEmpty(src) && !string.IsNullOrEmpty(sub)
                && src.IndexOf(sub, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool StartsWithCI(string src, string prefix)
        {
            return !string.IsNullOrEmpty(src) && !string.IsNullOrEmpty(prefix)
                && src.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool EndsWithCI(string src, string suffix)
        {
            return !string.IsNullOrEmpty(src) && !string.IsNullOrEmpty(suffix)
                && src.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
        }
    }

    // 修复官方 UIPhotoMode.InitializeAnimatorFields 切人时把旧角色的 CurrentAnimancerState 和 AnimationTime 错绑到新角色的漏洞！
    [HarmonyPatch(typeof(UIPhotoMode), "InitializeAnimatorFields")]
    internal static class PhotoStudioFixOfficialAnimSwitchPatch
    {
        private static void Postfix(UIPhotoMode __instance)
        {
            try { PhotoStudioExpressions.OnOfficialInitializeAnimatorFields(__instance); }
            catch { }
        }
    }

    // 在骨骼形变与注视镜头之前执行：当「表情分离：开」且「含头部动作：关」时锁定 Neck/Head 保持原肢体角度，同时完整保留下颌骨 Jaw 张嘴！
    [HarmonyPatch(typeof(UpdateCharacterBoneDeformations), "LateUpdate")]
    internal static class PhotoStudioExprHeadLockPatch
    {
        [HarmonyPriority(Priority.High)]
        private static void Prefix()
        {
            try { PhotoStudioExpressions.ApplyHeadLocksBeforeDeform(); }
            catch { }
        }
    }
}
