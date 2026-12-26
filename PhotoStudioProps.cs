// PhotoStudioProps.cs —— v1.2.0 影棚拍照道具系统（官方原版建造分类 + 原版缩略图网格 + 3D 屏幕坐标轴拖拽）
// 核心机制：
// 1) 自动补全官方拍照模式隐藏的手持道具（手机/咖啡杯/书本等）：进入拍照瞬间扫描活体 AnimationItem 与当前动作 ItemsRequired，
//    通过 ItemManager.SpawnItemForThumbnail 生成零存档污染的独立 3D 道具副本，并按官方 CharacterBodyLocator 精准贴合手掌；
// 2) 完全复用游戏原版 BuildModeCatalogTags 分类树（支持多级原版分类下钻 + 变体去重 + 同名自动附带子标签消歧 + 官方标签中英搜索）
//    与官方磁盘预渲染 PNG 缩略图（懒加载 LRU 缓存，每帧限流解码，零卡顿零显存泄漏）；
// 3) 内置同人物摆位一致的 3D 屏幕三色坐标轴（红 X / 绿 Y / 蓝 Z），支持「移动轴 / 旋转轴」双模式与「精调 0.25x」，
//    无论自由摆放还是手部/头部挂载均可直接在 3D 画面中按住箭头平滑拖拽与旋转，退出拍照 100% 清理零残留。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Setting;
using UnityEngine;

namespace ParaPhotoStudio
{
    public sealed class PropCatalogEntry
    {
        public ulong Guid;
        public string DisplayName;
        public string RawDisplayName;
        public string LeafTagName;
        public string SearchText;
        public bool IsHandheld;
        public ulong DefaultLocatorGuid;
        public Vector3 DefaultPosOffset;
        public Vector3 DefaultRotOffset;
        public UlongAndGuid[] RawTags;
        public bool HasKnownCatalogTag;
    }

    public sealed class PropCategoryNode
    {
        public ulong TagGuid;
        public string DisplayName;
        public int ItemCount;
        public bool IsUncategorizedBucket;
        public readonly List<PropCategoryNode> Children = new List<PropCategoryNode>();
    }

    public sealed class SpawnedPropEntry
    {
        public int Id;
        public ulong CatalogueGuid;
        public string DisplayName;
        public ulong TargetCharGuid;
        public bool IsAutoSynced;

        // 0 = 右手 / 官方挂点, 1 = 左手, 2 = 头部, 3 = 自由空间
        public int AttachSlot;
        public ulong OfficialLocatorGuid;
        public Vector3 OfficialPosOffset;
        public Vector3 OfficialRotOffset;
        public bool ScaleWithCharHeight;

        public Vector3 UserPosOffset;
        public Vector3 UserRotOffset;
        public float Scale = 1.0f;

        public Vector3 WorldPos;
        public Vector3 WorldEuler;

        // 实时记录最近一帧的挂点锚点位姿，供 3D 坐标轴把屏幕世界拖动量精准换算到挂点局部坐标
        internal Vector3 LastAnchorPos;
        internal Quaternion LastAnchorRot = Quaternion.identity;

        internal ItemObjectRoot Root;
        internal GameObject Go;
        internal int CleanColliderFrames;
    }

    public static class PhotoStudioProps
    {
        public static bool AutoSyncAnimProps = true;
        public static bool ShowPropGizmo = true;
        public static int GizmoMode = 0;         // 0 = 移动轴, 1 = 旋转轴
        public static bool GizmoFineMode = false;
        public static int SelectedPropId = -1;
        public static string LastNotice = "";
        public static float LastNoticeUntil = 0f;

        public static readonly List<PropCatalogEntry> HandheldEntries = new List<PropCatalogEntry>();
        public static readonly List<PropCatalogEntry> AllItemEntries = new List<PropCatalogEntry>();
        public static readonly List<PropCategoryNode> RootCategories = new List<PropCategoryNode>();
        public static readonly List<SpawnedPropEntry> Spawned = new List<SpawnedPropEntry>();

        private static readonly Dictionary<ulong, PropCatalogEntry> EntryByGuid = new Dictionary<ulong, PropCatalogEntry>();
        private static readonly Dictionary<ulong, ulong> AnimParentByGuid = new Dictionary<ulong, ulong>();
        private static readonly Dictionary<ulong, PropCategoryNode> CategoryByGuid = new Dictionary<ulong, PropCategoryNode>();
        private static readonly Dictionary<ulong, List<PropCatalogEntry>> ItemsByCatTag = new Dictionary<ulong, List<PropCatalogEntry>>();
        private static readonly List<PropCatalogEntry> UncategorizedEntries = new List<PropCatalogEntry>();

        private static readonly Dictionary<ulong, ulong> LastSyncedAnimByChar = new Dictionary<ulong, ulong>();
        private static readonly Dictionary<int, LayerBak> SavedPropLayers = new Dictionary<int, LayerBak>();
        private sealed class LayerBak { public GameObject Go; public int OrigLayer; }

        // 官方原版 PNG 缩略图轻量 LRU 缓存（上限 140 张，每帧最多磁盘解码 4 张，退出拍照 100% 释放）
        private const int MaxThumbCache = 140;
        private static readonly Dictionary<ulong, Texture2D> ThumbCache = new Dictionary<ulong, Texture2D>();
        private static readonly LinkedList<ulong> ThumbLru = new LinkedList<ulong>();
        private static readonly Dictionary<ulong, LinkedListNode<ulong>> ThumbLruNodes = new Dictionary<ulong, LinkedListNode<ulong>>();
        private static readonly HashSet<ulong> MissingThumbs = new HashSet<ulong>();
        private static int _thumbLoadsThisFrame = 0;

        private static bool _catalogLoaded = false;
        private static int _catalogLang = -1;
        private static bool _pendingInitialLiveSync = false;
        private static int _nextPropId = 1;

        private static ulong _rightHandLocatorGuid = 0UL;
        private static ulong _leftHandLocatorGuid = 0UL;

        // 3D 屏幕三轴 Gizmo 拖拽状态
        private static int _dragAxis = -1; // 0 = X(红), 1 = Y(绿), 2 = Z(蓝)
        private static int _dragPropId = -1;
        private static int _dragMode = 0;  // 0 = 移动, 1 = 旋转
        private static Vector2 _dragStartMouse;
        private static Vector3 _dragStartPos;
        private static Vector3 _dragStartRot;
        private static Vector3 _dragWorldDir;
        private static Vector2 _dragScreenDir;
        private static Quaternion _dragAnchorRotInv = Quaternion.identity;
        private static float _dragPxPerMeter = 120f;
        private static float _dragDeltaValue = 0f;

        private static readonly FieldInfo FiPhotoCurrentData =
            typeof(UIPhotoMode).GetField("_currentData", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly MethodInfo MiGetLocatorPosRot =
            typeof(CharacterBodyLocatorManager).GetMethod("GetLocatorPositionAndRotation", BindingFlags.Public | BindingFlags.Instance);

        public static int ActivePropCount { get { return Spawned.Count; } }

        public static void SetNotice(string msg)
        {
            LastNotice = msg ?? "";
            LastNoticeUntil = Time.unscaledTime + 3.0f;
        }

        public static void CancelGizmoDrag()
        {
            if (_dragAxis >= 0)
            {
                _dragAxis = -1;
                _dragPropId = -1;
                PhotoStudioInputGuard.GizmoHover = false;
                PhotoStudioInputGuard.GizmoDrag = false;
            }
        }

        public static void OnPhotoModeEnter()
        {
            CancelGizmoDrag();
            DestroyAllProps();
            EnsureCatalogLoaded();
            LastSyncedAnimByChar.Clear();
            _pendingInitialLiveSync = true;
        }

        public static void OnPhotoModeExit()
        {
            CancelGizmoDrag();
            DestroyAllProps();
            DisposeThumbnailCache();
            LastSyncedAnimByChar.Clear();
            _pendingInitialLiveSync = false;
        }

        public static void EnsureCatalogLoaded()
        {
            int curLang = (int)PhotoStudioI18n.Current;
            if (_catalogLoaded && _catalogLang == curLang) return;
            _catalogLoaded = true;
            _catalogLang = curLang;

            HandheldEntries.Clear();
            AllItemEntries.Clear();
            RootCategories.Clear();
            EntryByGuid.Clear();
            AnimParentByGuid.Clear();
            CategoryByGuid.Clear();
            ItemsByCatTag.Clear();
            UncategorizedEntries.Clear();

            try
            {
                ResolveHandLocators();

                // 1) 扫描全部官方动作，提取官方真实手持道具（手机、咖啡杯、书本、吉他、餐具、雨伞等）及官方握持挂点与偏移
                Dictionary<ulong, AnimationItemRequired> reqByItem = new Dictionary<ulong, AnimationItemRequired>();
                try
                {
                    Animations anims = Settings.Get<Animations>();
                    if (anims != null && anims.AllAnimations != null)
                    {
                        for (int i = 0; i < anims.AllAnimations.Length; i++)
                            CollectRequiredItemsRecursive(anims.AllAnimations[i], reqByItem, 0);
                    }
                }
                catch { }

                BuildModeCatalogTags tagSet = null;
                try { tagSet = Settings.Get<BuildModeCatalogTags>(); } catch { }

                // 2) 扫描 Setting.Items.AllItems，按官方建造模式逻辑去重 ItemVariants 从属变体，并提取原版翻译名与全部标签关键词
                Items items = Settings.Get<Items>();
                if (items != null && items.AllItems != null)
                {
                    // 建立“动画手持衍生道具(*Anim) -> 对应的真实建造家具”映射（例如 HobbyMusicGuitarAnim -> HobbyMusicGuitar）
                    // 官方 *Anim 衍生道具本身没有 DefaultSwatch，缩略图与默认色会回退成青色，因此复用主家具的默认色板与真实缩略图
                    Dictionary<string, CatalogueItem> swatchParentByRawName = new Dictionary<string, CatalogueItem>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < items.AllItems.Length; i++)
                    {
                        CatalogueItem ci = items.AllItems[i];
                        if (ci == null || ci.GUID == 0UL) continue;
                        if (ci.OverrideItemForAnimation != 0UL && !AnimParentByGuid.ContainsKey(ci.OverrideItemForAnimation))
                            AnimParentByGuid[ci.OverrideItemForAnimation] = ci.GUID;
                        if (!string.IsNullOrEmpty(ci.DisplayName) && (ci.DefaultSwatch != 0UL || ci.SwatchGroup != 0UL))
                        {
                            if (!swatchParentByRawName.ContainsKey(ci.DisplayName))
                                swatchParentByRawName[ci.DisplayName] = ci;
                        }
                    }
                    for (int i = 0; i < items.AllItems.Length; i++)
                    {
                        CatalogueItem ci = items.AllItems[i];
                        if (ci == null || ci.GUID == 0UL || AnimParentByGuid.ContainsKey(ci.GUID)) continue;
                        if (ci.DefaultSwatch != 0UL || ci.SwatchGroup != 0UL) continue;
                        string dn = ci.DisplayName ?? "";
                        if (dn.Length > 4 && dn.EndsWith("Anim", StringComparison.OrdinalIgnoreCase))
                        {
                            string baseName = dn.Substring(0, dn.Length - 4);
                            CatalogueItem parent;
                            if (swatchParentByRawName.TryGetValue(baseName, out parent) && parent != null && parent.GUID != ci.GUID)
                                AnimParentByGuid[ci.GUID] = parent.GUID;
                        }
                    }

                    // 先记录所有“已作为某个主物品的从属 ItemVariant 出现”的 GUID，避免把同款家具的 10 个变体重复铺平塞进列表
                    HashSet<ulong> secondaryVariantGuids = new HashSet<ulong>();
                    HashSet<ulong> primarySeen = new HashSet<ulong>();
                    for (int i = 0; i < items.AllItems.Length; i++)
                    {
                        CatalogueItem ci = items.AllItems[i];
                        if (ci == null || ci.GUID == 0UL || ci.HideFromCatalog) continue;
                        if (secondaryVariantGuids.Contains(ci.GUID)) continue;
                        primarySeen.Add(ci.GUID);
                        if (ci.ItemVariants != null && ci.ItemVariants.Length > 0)
                        {
                            for (int v = 0; v < ci.ItemVariants.Length; v++)
                            {
                                ItemVariant iv = ci.ItemVariants[v];
                                if (iv == null || iv.ItemVariantGUID == 0UL || iv.ItemVariantGUID == ci.GUID) continue;
                                if (!primarySeen.Contains(iv.ItemVariantGUID))
                                    secondaryVariantGuids.Add(iv.ItemVariantGUID);
                            }
                        }
                    }

                    HashSet<ulong> seen = new HashSet<ulong>();
                    for (int i = 0; i < items.AllItems.Length; i++)
                    {
                        CatalogueItem ci = items.AllItems[i];
                        if (ci == null || ci.GUID == 0UL || seen.Contains(ci.GUID)) continue;
                        seen.Add(ci.GUID);

                        AnimationItemRequired req;
                        bool isHandheld = reqByItem.TryGetValue(ci.GUID, out req) && req != null;

                        // 跳过完全没有 Prefab 的抽象/空占位条目
                        if (ci.Prefab == 0UL) continue;

                        string rawName = ci.DisplayName ?? "";
                        string lowRaw = rawName.ToLowerInvariant();
                        if (lowRaw.Contains("placeholder") || lowRaw.Contains("debug") || lowRaw.Contains("lotmoving"))
                            continue;

                        // 跳过游戏内部无缩略图也无实体的抽象手持占位符（如 BookGeneric）
                        if (ci.HideFromCatalog)
                        {
                            if (!isHandheld) continue;
                            bool hasThumb = HasDiskThumbnail(ci.GUID);
                            bool hasMeshParts = ci.MeshParts != null && ci.MeshParts.Length > 0;
                            if (!hasThumb && (!hasMeshParts || lowRaw.Contains("generic") || lowRaw.Contains("empty") || lowRaw.Contains("dummy")))
                                continue;
                            try
                            {
                                AssetManager am = AssetManager.Instance;
                                if (am != null && am.GetPrefab(ci.Prefab) == null) continue;
                            }
                            catch { }
                        }
                        else if (!isHandheld)
                        {
                            if (secondaryVariantGuids.Contains(ci.GUID)) continue;
                        }

                        string friendly = ResolveCatalogueName(ci);
                        if (string.IsNullOrEmpty(friendly)) continue;

                        string leafTagName;
                        string tagSearchBlob;
                        ExtractItemTagInfo(ci, tagSet, out leafTagName, out tagSearchBlob);

                        PropCatalogEntry ent = new PropCatalogEntry
                        {
                            Guid = ci.GUID,
                            DisplayName = friendly,
                            RawDisplayName = friendly,
                            LeafTagName = leafTagName,
                            SearchText = (friendly + " " + rawName + " " + tagSearchBlob).ToLowerInvariant(),
                            IsHandheld = isHandheld,
                            DefaultLocatorGuid = isHandheld ? req.BodyLocatorGUID : 0UL,
                            DefaultPosOffset = isHandheld ? req.OffsetTowardCharacterRotation : Vector3.zero,
                            DefaultRotOffset = isHandheld ? req.AngleOffset : Vector3.zero,
                            RawTags = ci.Tag,
                            HasKnownCatalogTag = false
                        };

                        EntryByGuid[ci.GUID] = ent;
                        if (isHandheld) HandheldEntries.Add(ent);
                        if (!ci.HideFromCatalog || isHandheld) AllItemEntries.Add(ent);
                    }

                    // 3) 同名智能消歧：若多个不同家具共用同一赞助者名（如 Agi），自动拼接其最具体的原版子分类标签（如 "Agi · 台灯"）
                    Dictionary<string, int> nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < AllItemEntries.Count; i++)
                    {
                        string dn = AllItemEntries[i].RawDisplayName;
                        int cnt;
                        nameCounts.TryGetValue(dn, out cnt);
                        nameCounts[dn] = cnt + 1;
                    }
                    for (int i = 0; i < AllItemEntries.Count; i++)
                    {
                        PropCatalogEntry ent = AllItemEntries[i];
                        int cnt;
                        if (nameCounts.TryGetValue(ent.RawDisplayName, out cnt) && cnt > 1 && !string.IsNullOrEmpty(ent.LeafTagName))
                        {
                            if (ent.RawDisplayName.IndexOf(ent.LeafTagName, StringComparison.OrdinalIgnoreCase) < 0)
                                ent.DisplayName = ent.RawDisplayName + " · " + ent.LeafTagName;
                        }
                    }
                }

                // 4) 排序手持道具（常用摄影道具优先）与全量家具
                HandheldEntries.Sort(delegate(PropCatalogEntry a, PropCatalogEntry b)
                {
                    int pa = HandheldPriority(a.SearchText);
                    int pb = HandheldPriority(b.SearchText);
                    if (pa != pb) return pa.CompareTo(pb);
                    return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
                });

                AllItemEntries.Sort(delegate(PropCatalogEntry a, PropCatalogEntry b)
                {
                    int cmp = string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
                    if (cmp != 0) return cmp;
                    return a.Guid.CompareTo(b.Guid);
                });

                // 5) 按游戏建造模式原版 BuildModeCatalogTags 构建多级分类树
                BuildVanillaCategoryTree(tagSet);

                PhotoStudioPlugin.LogBoth("[Props] Catalog loaded: handheld=" + HandheldEntries.Count
                    + " dedupedItems=" + AllItemEntries.Count
                    + " rootCats=" + RootCategories.Count);
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Props] EnsureCatalogLoaded err: " + ex.Message);
            }
        }

        private static void BuildVanillaCategoryTree(BuildModeCatalogTags tagSet)
        {
            if (tagSet == null) return;

            try
            {
                BuildModeCatalogTag rootTag = tagSet.Catalogue != 0UL ? tagSet.GetTagByGUID(tagSet.Catalogue) : null;
                List<ulong> topTagGuids = new List<ulong>();

                if (rootTag != null && rootTag.ChildTags != null && rootTag.ChildTags.Length > 0)
                {
                    for (int i = 0; i < rootTag.ChildTags.Length; i++)
                    {
                        if (rootTag.ChildTags[i] != null && rootTag.ChildTags[i].Value != 0UL)
                            topTagGuids.Add(rootTag.ChildTags[i].Value);
                    }
                }
                else if (tagSet.BuildModeMainTags != null && tagSet.BuildModeMainTags.Length > 0)
                {
                    for (int i = 0; i < tagSet.BuildModeMainTags.Length; i++)
                    {
                        if (tagSet.BuildModeMainTags[i] != null && tagSet.BuildModeMainTags[i].Value != 0UL)
                            topTagGuids.Add(tagSet.BuildModeMainTags[i].Value);
                    }
                }

                // 逐个递归构建包含真实可生成 3D 家具的分类节点（自动跳过纯造墙/铺地/画漆/地形工具与空分类）
                HashSet<ulong> visited = new HashSet<ulong>();
                for (int i = 0; i < topTagGuids.Count; i++)
                {
                    PropCategoryNode node = BuildCategoryNodeRecursive(tagSet, topTagGuids[i], visited, 0);
                    if (node != null && node.ItemCount > 0)
                        RootCategories.Add(node);
                }

                // 如果顶层只有 1 个总容器包装节点，自动展开一层减少多余点击
                if (RootCategories.Count == 1 && RootCategories[0].Children.Count > 1)
                {
                    List<PropCategoryNode> unwrapped = new List<PropCategoryNode>(RootCategories[0].Children);
                    RootCategories.Clear();
                    RootCategories.AddRange(unwrapped);
                }

                // 把未命中任何官方建造目录分类的第三方 MOD 独立家具汇总到「其他 / MOD」，保证一个不漏
                for (int i = 0; i < AllItemEntries.Count; i++)
                {
                    if (!AllItemEntries[i].HasKnownCatalogTag)
                        UncategorizedEntries.Add(AllItemEntries[i]);
                }
                if (UncategorizedEntries.Count > 0)
                {
                    PropCategoryNode other = new PropCategoryNode
                    {
                        TagGuid = 0UL,
                        DisplayName = PhotoStudioI18n.T("prop_cat_other"),
                        ItemCount = UncategorizedEntries.Count,
                        IsUncategorizedBucket = true
                    };
                    RootCategories.Add(other);
                }
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Props] BuildVanillaCategoryTree err: " + ex.Message);
            }
        }

        private static PropCategoryNode BuildCategoryNodeRecursive(
            BuildModeCatalogTags tagSet,
            ulong tagGuid,
            HashSet<ulong> visited,
            int depth)
        {
            if (tagGuid == 0UL || depth > 4) return null;
            if (visited.Contains(tagGuid)) return null;

            BuildModeCatalogTag tag = tagSet.GetTagByGUID(tagGuid);
            if (tag == null) return null;
            string rawName = tag.DisplayName ?? "";
            if (rawName.StartsWith("_", StringComparison.Ordinal)) return null;
            if (tag.Modes != BuildModeTagModes.None) return null;
            if (tag.OnlyShowWhenInEditTownCheat || tag.OnlyShowWhenInUnityEditorOrEditTownCheat) return null;
            if (tagGuid == tagSet.WallModeTag || tagGuid == tagSet.LotPerimeterModeTag || tagGuid == tagSet.TerrainTools || tagGuid == tagSet.Search)
                return null;

            visited.Add(tagGuid);

            List<PropCatalogEntry> matched = GetOrBuildItemsForTag(tagSet, tagGuid);
            if (matched.Count == 0) return null;

            for (int i = 0; i < matched.Count; i++)
                matched[i].HasKnownCatalogTag = true;

            PropCategoryNode node = new PropCategoryNode
            {
                TagGuid = tagGuid,
                DisplayName = ResolveTagName(tag),
                ItemCount = matched.Count,
                IsUncategorizedBucket = false
            };
            if (!CategoryByGuid.ContainsKey(tagGuid))
                CategoryByGuid[tagGuid] = node;

            if (tag.ChildTags != null && tag.ChildTags.Length > 0 && depth < 3)
            {
                HashSet<ulong> localVisited = new HashSet<ulong>(visited);
                for (int i = 0; i < tag.ChildTags.Length; i++)
                {
                    if (tag.ChildTags[i] == null || tag.ChildTags[i].Value == 0UL) continue;
                    PropCategoryNode child = BuildCategoryNodeRecursive(tagSet, tag.ChildTags[i].Value, localVisited, depth + 1);
                    if (child != null && child.ItemCount > 0)
                        node.Children.Add(child);
                }
            }

            return node;
        }

        private static List<PropCatalogEntry> GetOrBuildItemsForTag(BuildModeCatalogTags tagSet, ulong tagGuid)
        {
            List<PropCatalogEntry> cached;
            if (ItemsByCatTag.TryGetValue(tagGuid, out cached))
                return cached;

            List<PropCatalogEntry> list = new List<PropCatalogEntry>();
            ulong[] req = new ulong[] { tagGuid };
            for (int i = 0; i < AllItemEntries.Count; i++)
            {
                PropCatalogEntry ent = AllItemEntries[i];
                if (ent.RawTags == null || ent.RawTags.Length == 0) continue;
                try
                {
                    if (tagSet.ItemHasAllRequiredTags(ent.RawTags, req))
                        list.Add(ent);
                }
                catch { }
            }
            ItemsByCatTag[tagGuid] = list;
            return list;
        }

        public static PropCategoryNode FindCategoryNode(ulong tagGuid)
        {
            PropCategoryNode node;
            return CategoryByGuid.TryGetValue(tagGuid, out node) ? node : null;
        }

        public static List<PropCatalogEntry> GetItemsForCategory(PropCategoryNode node)
        {
            if (node == null) return AllItemEntries;
            if (node.IsUncategorizedBucket) return UncategorizedEntries;
            List<PropCatalogEntry> list;
            if (ItemsByCatTag.TryGetValue(node.TagGuid, out list))
                return list;
            return AllItemEntries;
        }

        private static void ExtractItemTagInfo(CatalogueItem ci, BuildModeCatalogTags tagSet, out string leafTagName, out string searchBlob)
        {
            leafTagName = "";
            searchBlob = "";
            if (ci == null || ci.Tag == null || ci.Tag.Length == 0 || tagSet == null) return;

            StringBuilder sb = new StringBuilder(64);
            string bestLeaf = "";
            int bestDepth = -1;

            for (int i = 0; i < ci.Tag.Length; i++)
            {
                UlongAndGuid ug = ci.Tag[i];
                if (ug == null || ug.Value == 0UL) continue;
                BuildModeCatalogTag tag = tagSet.GetTagByGUID(ug.Value);
                if (tag == null) continue;
                string raw = tag.DisplayName ?? "";
                if (raw.StartsWith("_", StringComparison.Ordinal)) continue;

                string tr = ResolveTagName(tag);
                if (!string.IsNullOrEmpty(tr))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(tr);
                }
                if (!string.IsNullOrEmpty(raw))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(raw);
                }

                // 优先选择没有子标签的最具体叶子标签（如「台灯」「餐椅」「盆栽」）作为同名物品消歧副标题
                int score = (tag.ChildTags == null || tag.ChildTags.Length == 0) ? 10 : 1;
                try
                {
                    List<ulong> parents = tagSet.GetParentTags(ug.Value);
                    if (parents != null) score += parents.Count;
                }
                catch { }
                if (score > bestDepth && !string.IsNullOrEmpty(tr))
                {
                    bestDepth = score;
                    bestLeaf = tr;
                }
            }

            leafTagName = bestLeaf;
            searchBlob = sb.ToString();
        }

        private static string ResolveTagName(BuildModeCatalogTag tag)
        {
            if (tag == null) return "";
            string raw = tag.DisplayName ?? "";
            if (string.IsNullOrEmpty(raw)) return "";
            try
            {
                string key = "ItemTag_" + raw;
                if (TranslationManager.GetTranslationItem(key) != null)
                {
                    string tr = TranslationManager.Get(key);
                    if (!string.IsNullOrEmpty(tr)) return tr;
                }
                if (TranslationManager.GetTranslationItem(raw) != null)
                {
                    string tr = TranslationManager.Get(raw);
                    if (!string.IsNullOrEmpty(tr)) return tr;
                }
            }
            catch { }
            return raw;
        }

        private static int HandheldPriority(string low)
        {
            if (low.Contains("phone") || low.Contains("手机") || low.Contains("电话")) return 0;
            if (low.Contains("mug") || low.Contains("cup") || low.Contains("coffee") || low.Contains("glass") || low.Contains("杯") || low.Contains("咖啡") || low.Contains("酒")) return 1;
            if (low.Contains("book") || low.Contains("书") || low.Contains("杂志") || low.Contains("笔记")) return 2;
            if (low.Contains("flower") || low.Contains("rose") || low.Contains("bouquet") || low.Contains("花")) return 3;
            if (low.Contains("umbrella") || low.Contains("伞") || low.Contains("guitar") || low.Contains("吉他") || low.Contains("camera") || low.Contains("相机")) return 4;
            return 10;
        }

        private static void CollectRequiredItemsRecursive(AnimationUnit unit, Dictionary<ulong, AnimationItemRequired> map, int depth)
        {
            if (unit == null || depth > 4) return;
            if (unit.ItemsRequired != null)
            {
                for (int i = 0; i < unit.ItemsRequired.Length; i++)
                {
                    AnimationItemRequired r = unit.ItemsRequired[i];
                    if (r != null && r.ItemCatalogueGUID != 0UL && !map.ContainsKey(r.ItemCatalogueGUID))
                        map[r.ItemCatalogueGUID] = r;
                }
            }
            if (unit.Container != null)
            {
                for (int i = 0; i < unit.Container.Length; i++)
                    CollectRequiredItemsRecursive(unit.Container[i], map, depth + 1);
            }
        }

        private static void ResolveHandLocators()
        {
            _rightHandLocatorGuid = 0UL;
            _leftHandLocatorGuid = 0UL;
            try
            {
                CharacterBodyLocators locs = Settings.Get<CharacterBodyLocators>();
                if (locs == null || locs.BodyLocators == null) return;
                for (int i = 0; i < locs.BodyLocators.Length; i++)
                {
                    CharacterBodyLocator loc = locs.BodyLocators[i];
                    if (loc == null || loc.GUID == 0UL) continue;
                    string bn = loc.BoneName ?? "";
                    string dn = (loc.DisplayName ?? "").ToLowerInvariant();
                    if (_rightHandLocatorGuid == 0UL && (string.Equals(bn, "Hand.R", StringComparison.OrdinalIgnoreCase) || (dn.Contains("right") && dn.Contains("hand"))))
                        _rightHandLocatorGuid = loc.GUID;
                    if (_leftHandLocatorGuid == 0UL && (string.Equals(bn, "Hand.L", StringComparison.OrdinalIgnoreCase) || (dn.Contains("left") && dn.Contains("hand"))))
                        _leftHandLocatorGuid = loc.GUID;
                }
            }
            catch { }
        }

        private static string ResolveCatalogueName(CatalogueItem ci)
        {
            if (ci == null) return "";
            try
            {
                ItemManager im = ItemManager.Instance;
                if (im != null)
                {
                    string sk = im.GetSkinnedDisplayName(ci, 0UL);
                    if (!string.IsNullOrEmpty(sk))
                    {
                        if (TranslationManager.GetTranslationItem(sk) != null)
                        {
                            string tr = TranslationManager.Get(sk);
                            if (!string.IsNullOrEmpty(tr)) return tr;
                        }
                    }
                }
            }
            catch { }

            try
            {
                string tk = ci.TranslationKey;
                if (!string.IsNullOrEmpty(tk) && TranslationManager.GetTranslationItem(tk) != null)
                {
                    string tr = TranslationManager.Get(tk);
                    if (!string.IsNullOrEmpty(tr)) return tr;
                }
            }
            catch { }

            string raw = ci.DisplayName ?? "";
            if (!string.IsNullOrEmpty(raw))
            {
                try
                {
                    string prefixed = "Item_" + raw;
                    if (TranslationManager.GetTranslationItem(prefixed) != null)
                    {
                        string tr = TranslationManager.Get(prefixed);
                        if (!string.IsNullOrEmpty(tr)) return tr;
                    }
                    if (TranslationManager.GetTranslationItem(raw) != null)
                    {
                        string tr = TranslationManager.Get(raw);
                        if (!string.IsNullOrEmpty(tr)) return tr;
                    }
                }
                catch { }
                return raw;
            }
            return "";
        }

        // ==================== 官方原版 PNG 缩略图懒加载 LRU 缓存 ====================

        private static bool HasDiskThumbnail(ulong guid)
        {
            if (guid == 0UL) return false;
            try
            {
                string path = ThumbnailManager.GetItemThumbnailPath(guid);
                return !string.IsNullOrEmpty(path) && File.Exists(path);
            }
            catch { return false; }
        }

        public static Texture2D GetItemThumbnail(ulong guid)
        {
            if (guid == 0UL) return null;

            // 若是无默认配色的 *Anim 衍生手持道具，优先显示其主家具的真实配色缩略图（避免吉他显示成青色占位缩略图）
            ulong lookupGuid = guid;
            ulong parentGuid;
            if (AnimParentByGuid.TryGetValue(guid, out parentGuid) && parentGuid != 0UL && HasDiskThumbnail(parentGuid))
                lookupGuid = parentGuid;

            Texture2D tex;
            if (ThumbCache.TryGetValue(lookupGuid, out tex))
            {
                TouchThumbLru(lookupGuid);
                return tex;
            }
            if (MissingThumbs.Contains(lookupGuid)) return null;
            if (_thumbLoadsThisFrame >= 4) return null;

            _thumbLoadsThisFrame++;
            try
            {
                string path = ThumbnailManager.GetItemThumbnailPath(lookupGuid);
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    MissingThumbs.Add(lookupGuid);
                    return null;
                }

                byte[] bytes = File.ReadAllBytes(path);
                if (bytes == null || bytes.Length < 16)
                {
                    MissingThumbs.Add(lookupGuid);
                    return null;
                }

                Texture2D loaded = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                loaded.hideFlags = HideFlags.HideAndDontSave;
                loaded.wrapMode = TextureWrapMode.Clamp;
                loaded.filterMode = FilterMode.Bilinear;
                if (!ImageConversion.LoadImage(loaded, bytes, true))
                {
                    UnityEngine.Object.Destroy(loaded);
                    MissingThumbs.Add(lookupGuid);
                    return null;
                }

                if (ThumbCache.Count >= MaxThumbCache && ThumbLru.Last != null)
                {
                    ulong evict = ThumbLru.Last.Value;
                    ThumbLru.RemoveLast();
                    ThumbLruNodes.Remove(evict);
                    Texture2D oldTex;
                    if (ThumbCache.TryGetValue(evict, out oldTex))
                    {
                        ThumbCache.Remove(evict);
                        if (oldTex != null)
                        {
                            try { UnityEngine.Object.Destroy(oldTex); } catch { }
                        }
                    }
                }

                ThumbCache[lookupGuid] = loaded;
                LinkedListNode<ulong> node = ThumbLru.AddFirst(lookupGuid);
                ThumbLruNodes[lookupGuid] = node;
                return loaded;
            }
            catch
            {
                MissingThumbs.Add(lookupGuid);
                return null;
            }
        }

        private static void TouchThumbLru(ulong guid)
        {
            LinkedListNode<ulong> node;
            if (ThumbLruNodes.TryGetValue(guid, out node) && node != null && node.List == ThumbLru)
            {
                if (ThumbLru.First != node)
                {
                    ThumbLru.Remove(node);
                    ThumbLru.AddFirst(node);
                }
            }
        }

        public static void DisposeThumbnailCache()
        {
            foreach (var kv in ThumbCache)
            {
                if (kv.Value != null)
                {
                    try { UnityEngine.Object.Destroy(kv.Value); } catch { }
                }
            }
            ThumbCache.Clear();
            ThumbLru.Clear();
            ThumbLruNodes.Clear();
            MissingThumbs.Clear();
        }

        // ==================== 自动同步官方动作 / 活体手持道具（手机/杯子/书本等） ====================

        public static void TickInPhotoMode(bool photoModeActive, ulong focusGuid, CharacterVisual focusVis, UIPhotoMode ui)
        {
            _thumbLoadsThisFrame = 0;
            if (!photoModeActive) return;
            EnsureCatalogLoaded();

            if (_pendingInitialLiveSync)
            {
                _pendingInitialLiveSync = false;
                if (AutoSyncAnimProps)
                    AutoSyncLiveHeldPropsOnEnter();
            }

            if (AutoSyncAnimProps && focusGuid != 0UL && focusVis != null)
            {
                ulong curAnim = ResolveActiveAnimGuid(focusGuid, ui);
                ulong prevAnim;
                if (curAnim != 0UL && (!LastSyncedAnimByChar.TryGetValue(focusGuid, out prevAnim) || prevAnim != curAnim))
                {
                    LastSyncedAnimByChar[focusGuid] = curAnim;
                    SyncPropsForAnimation(focusGuid, focusVis, curAnim, false);
                }
            }

            // 若开启纯色/图片幕布或抠图隔离，确保所有影棚道具归入角色渲染层一同显示
            if (PhotoStudioBackdrop.BackdropEnabled || PhotoStudioBackdrop.TempCutoutIsolationActive)
            {
                int charLayer = PhotoStudioBackdrop.ResolveCharacterLayer();
                if (charLayer > 0) EnsurePropsOnLayer(charLayer);
            }
            else if (SavedPropLayers.Count > 0)
            {
                RestorePropLayers();
            }
        }

        private static ulong ResolveActiveAnimGuid(ulong charGuid, UIPhotoMode ui)
        {
            CharMotionState st = PhotoStudioExpressions.TryGetState(charGuid);
            if (st != null && st.BodyGuid != 0UL) return st.BodyGuid;
            if (ui != null && FiPhotoCurrentData != null && charGuid == PhotoStudioPlugin.CurrentFocusGuid)
            {
                try
                {
                    UIPhotoModeData d = FiPhotoCurrentData.GetValue(ui) as UIPhotoModeData;
                    if (d != null && d.Animation != 0UL) return d.Animation;
                }
                catch { }
            }
            return 0UL;
        }

        private static void AutoSyncLiveHeldPropsOnEnter()
        {
            try
            {
                ItemManager im = ItemManager.Instance;
                CharacterManager cm = CharacterManager.Instance;
                if (im == null || cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;

                foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
                {
                    ulong charGuid = kv.Key;
                    CharacterVisual vis = kv.Value;
                    if (vis == null || !vis.gameObject.activeInHierarchy) continue;

                    List<AnimationItem> liveItems = null;
                    try { liveItems = im.GetAnimationItems(charGuid); } catch { }
                    if (liveItems == null || liveItems.Count == 0) continue;

                    for (int i = 0; i < liveItems.Count; i++)
                    {
                        AnimationItem ai = liveItems[i];
                        if (ai.ItemCatalogueGUID == 0UL) continue;
                        Color[] liveColors = ExtractLiveItemColors(ai.ItemObject);
                        SpawnPropInternal(
                            ai.ItemCatalogueGUID,
                            charGuid,
                            vis,
                            0,
                            ai.BodyLocatorGUID,
                            ai.OffsetTowardCharacterRotation,
                            ai.RotationOffset,
                            true,
                            true,
                            liveColors,
                            ai.ItemObject);
                    }
                }
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Props] AutoSyncLiveHeld err: " + ex.Message);
            }
        }

        public static int SyncPropsForCurrentAnimation(ulong charGuid, CharacterVisual vis, UIPhotoMode ui)
        {
            if (charGuid == 0UL || vis == null) return 0;
            ulong animGuid = ResolveActiveAnimGuid(charGuid, ui);
            int added = 0;
            if (animGuid != 0UL)
                added = SyncPropsForAnimation(charGuid, vis, animGuid, true);

            if (added == 0)
            {
                try
                {
                    ItemManager im = ItemManager.Instance;
                    List<AnimationItem> liveItems = im != null ? im.GetAnimationItems(charGuid) : null;
                    if (liveItems != null && liveItems.Count > 0)
                    {
                        RemoveAutoSyncedPropsForChar(charGuid);
                        for (int i = 0; i < liveItems.Count; i++)
                        {
                            AnimationItem ai = liveItems[i];
                            if (ai.ItemCatalogueGUID == 0UL) continue;
                            Color[] liveColors = ExtractLiveItemColors(ai.ItemObject);
                            if (SpawnPropInternal(ai.ItemCatalogueGUID, charGuid, vis, 0, ai.BodyLocatorGUID, ai.OffsetTowardCharacterRotation, ai.RotationOffset, true, true, liveColors, ai.ItemObject) != null)
                                added++;
                        }
                    }
                }
                catch { }
            }

            if (added > 0) SetNotice(PhotoStudioI18n.T("prop_synced_ok"));
            else SetNotice(PhotoStudioI18n.T("prop_synced_none"));
            return added;
        }

        private static int SyncPropsForAnimation(ulong charGuid, CharacterVisual vis, ulong animGuid, bool clearWhenEmpty)
        {
            List<AnimationItemRequired> list = new List<AnimationItemRequired>();
            try
            {
                Animations anims = Settings.Get<Animations>();
                AnimationUnit u = anims != null ? anims.GetAnimationByGUID(animGuid) : null;
                CollectAnimationUnitProps(u, list, 0);
            }
            catch { }

            if (list.Count == 0)
            {
                if (clearWhenEmpty) RemoveAutoSyncedPropsForChar(charGuid);
                return 0;
            }

            // 若活体角色正拿着同一物品，优先复用其当前真实配色与材质块，避免重生成时变成青色/随机色
            Dictionary<ulong, GameObject> liveObjByCat = new Dictionary<ulong, GameObject>();
            try
            {
                ItemManager im = ItemManager.Instance;
                List<AnimationItem> liveItems = im != null ? im.GetAnimationItems(charGuid) : null;
                if (liveItems != null)
                {
                    for (int i = 0; i < liveItems.Count; i++)
                    {
                        if (liveItems[i].ItemCatalogueGUID != 0UL && liveItems[i].ItemObject != null && !liveObjByCat.ContainsKey(liveItems[i].ItemCatalogueGUID))
                            liveObjByCat[liveItems[i].ItemCatalogueGUID] = liveItems[i].ItemObject;
                    }
                }
            }
            catch { }

            RemoveAutoSyncedPropsForChar(charGuid);
            int added = 0;
            HashSet<ulong> spawnedGuids = new HashSet<ulong>();
            for (int i = 0; i < list.Count; i++)
            {
                AnimationItemRequired r = list[i];
                if (r == null || r.ItemCatalogueGUID == 0UL || spawnedGuids.Contains(r.ItemCatalogueGUID)) continue;
                spawnedGuids.Add(r.ItemCatalogueGUID);
                GameObject liveGo;
                liveObjByCat.TryGetValue(r.ItemCatalogueGUID, out liveGo);
                Color[] liveColors = ExtractLiveItemColors(liveGo);
                if (SpawnPropInternal(r.ItemCatalogueGUID, charGuid, vis, 0, r.BodyLocatorGUID, r.OffsetTowardCharacterRotation, r.AngleOffset, r.ScaleItemToFitCharacterHeight, true, liveColors, liveGo) != null)
                    added++;
            }
            return added;
        }

        private static void CollectAnimationUnitProps(AnimationUnit unit, List<AnimationItemRequired> dst, int depth)
        {
            if (unit == null || depth > 3) return;
            if (unit.ItemsRequired != null)
            {
                for (int i = 0; i < unit.ItemsRequired.Length; i++)
                {
                    if (unit.ItemsRequired[i] != null && unit.ItemsRequired[i].ItemCatalogueGUID != 0UL)
                        dst.Add(unit.ItemsRequired[i]);
                }
            }
            if (dst.Count == 0 && unit.Container != null)
            {
                for (int i = 0; i < unit.Container.Length; i++)
                    CollectAnimationUnitProps(unit.Container[i], dst, depth + 1);
            }
        }

        private static void RemoveAutoSyncedPropsForChar(ulong charGuid)
        {
            for (int i = Spawned.Count - 1; i >= 0; i--)
            {
                if (Spawned[i].IsAutoSynced && Spawned[i].TargetCharGuid == charGuid)
                    RemovePropAt(i);
            }
        }

        // ==================== 生成、编辑与清理道具 ====================

        public static SpawnedPropEntry SpawnPropForUser(PropCatalogEntry entry, ulong charGuid, CharacterVisual vis, int preferredSlot)
        {
            if (entry == null || entry.Guid == 0UL) return null;
            int slot = preferredSlot;
            ulong locGuid = 0UL;
            Vector3 offPos = Vector3.zero;
            Vector3 offRot = Vector3.zero;

            if (slot == 0 && entry.IsHandheld && entry.DefaultLocatorGuid != 0UL)
            {
                locGuid = entry.DefaultLocatorGuid;
                offPos = entry.DefaultPosOffset;
                offRot = entry.DefaultRotOffset;
            }

            SpawnedPropEntry sp = SpawnPropInternal(entry.Guid, charGuid, vis, slot, locGuid, offPos, offRot, entry.IsHandheld, false, null, null);
            if (sp != null)
            {
                SelectedPropId = sp.Id;
                SetNotice(PhotoStudioI18n.T("prop_spawned") + entry.DisplayName);
            }
            else
            {
                SetNotice(PhotoStudioI18n.T("prop_spawn_fail"));
            }
            return sp;
        }

        private static Color[] ExtractLiveItemColors(GameObject liveGo)
        {
            if (liveGo == null) return null;
            try
            {
                ItemObjectRoot liveRoot = liveGo.GetComponent<ItemObjectRoot>();
                if (liveRoot == null) liveRoot = liveGo.GetComponentInParent<ItemObjectRoot>();
                if (liveRoot == null) liveRoot = liveGo.GetComponentInChildren<ItemObjectRoot>(true);
                if (liveRoot != null && liveRoot.Colors != null && liveRoot.Colors.Length > 0)
                {
                    Color[] copy = new Color[liveRoot.Colors.Length];
                    Array.Copy(liveRoot.Colors, copy, liveRoot.Colors.Length);
                    return copy;
                }
            }
            catch { }
            return null;
        }

        private static Color[] ResolveDefaultSwatchColors(ulong catalogueGuid)
        {
            if (catalogueGuid == 0UL) return null;
            try
            {
                Items items = Settings.Get<Items>();
                Swatches swatches = Settings.Get<Swatches>();
                if (items == null || items.AllItems == null || swatches == null) return null;

                CatalogueItem target = null;
                for (int i = 0; i < items.AllItems.Length; i++)
                {
                    if (items.AllItems[i] != null && items.AllItems[i].GUID == catalogueGuid)
                    {
                        target = items.AllItems[i];
                        break;
                    }
                }
                if (target == null) return null;

                // 若当前为无默认色板的 *Anim 衍生道具，回退查找其主家具的默认色板
                if (target.DefaultSwatch == 0UL && target.SwatchGroup == 0UL)
                {
                    ulong parentGuid;
                    if (AnimParentByGuid.TryGetValue(catalogueGuid, out parentGuid) && parentGuid != 0UL)
                    {
                        for (int i = 0; i < items.AllItems.Length; i++)
                        {
                            if (items.AllItems[i] != null && items.AllItems[i].GUID == parentGuid)
                            {
                                target = items.AllItems[i];
                                break;
                            }
                        }
                    }
                }

                Swatch sw = null;
                if (target.DefaultSwatch != 0UL)
                    sw = swatches.GetSwatchByGUID(target.DefaultSwatch);
                if (sw == null && target.SwatchGroup != 0UL && swatches.AllSwatches != null)
                {
                    for (int i = 0; i < swatches.AllSwatches.Length; i++)
                    {
                        Swatch cand = swatches.AllSwatches[i];
                        if (cand != null && cand.SwatchGroup == target.SwatchGroup)
                        {
                            sw = cand;
                            break;
                        }
                    }
                }
                if (sw != null)
                {
                    Color[] cols = sw.GetColors();
                    if (cols != null && cols.Length > 0) return cols;
                }
            }
            catch { }
            return null;
        }

        private static void CopyLivePropertyBlocksIfMatched(GameObject srcGo, GameObject dstGo)
        {
            if (srcGo == null || dstGo == null) return;
            try
            {
                Renderer[] srcRends = srcGo.GetComponentsInChildren<Renderer>(true);
                Renderer[] dstRends = dstGo.GetComponentsInChildren<Renderer>(true);
                if (srcRends == null || dstRends == null || srcRends.Length != dstRends.Length) return;

                MaterialPropertyBlock mpb = new MaterialPropertyBlock();
                for (int i = 0; i < srcRends.Length; i++)
                {
                    Renderer sr = srcRends[i];
                    Renderer dr = dstRends[i];
                    if (sr == null || dr == null || !sr.HasPropertyBlock()) continue;
                    mpb.Clear();
                    sr.GetPropertyBlock(mpb);
                    dr.SetPropertyBlock(mpb);
                }
            }
            catch { }
        }

        private static SpawnedPropEntry SpawnPropInternal(
            ulong catalogueGuid, ulong charGuid, CharacterVisual vis, int attachSlot,
            ulong officialLocatorGuid, Vector3 offPos, Vector3 offRot, bool scaleWithChar, bool isAutoSynced,
            Color[] preferredColors, GameObject liveSourceGo)
        {
            try
            {
                ItemManager im = ItemManager.Instance;
                if (im == null || catalogueGuid == 0UL) return null;

                Color[] spawnColors = preferredColors;
                if (spawnColors == null || spawnColors.Length == 0)
                    spawnColors = ResolveDefaultSwatchColors(catalogueGuid);

                ItemObjectRoot root = im.SpawnItemForThumbnail(catalogueGuid, spawnColors);
                if (root == null || root.gameObject == null) return null;

                GameObject go = root.gameObject;
                go.SetActive(true);
                DisableColliders(go);
                if (liveSourceGo != null)
                    CopyLivePropertyBlocksIfMatched(liveSourceGo, go);

                string dispName = "";
                PropCatalogEntry catEntry;
                if (EntryByGuid.TryGetValue(catalogueGuid, out catEntry) && catEntry != null)
                    dispName = catEntry.DisplayName;
                if (string.IsNullOrEmpty(dispName))
                {
                    try
                    {
                        Items items = Settings.Get<Items>();
                        if (items != null && items.AllItems != null)
                        {
                            for (int i = 0; i < items.AllItems.Length; i++)
                            {
                                if (items.AllItems[i] != null && items.AllItems[i].GUID == catalogueGuid)
                                {
                                    dispName = ResolveCatalogueName(items.AllItems[i]);
                                    break;
                                }
                            }
                        }
                    }
                    catch { }
                }
                if (string.IsNullOrEmpty(dispName)) dispName = "Prop #" + catalogueGuid;

                Vector3 worldPos = Vector3.zero;
                Vector3 worldEuler = Vector3.zero;
                if (vis != null)
                {
                    worldPos = vis.transform.position + vis.transform.right * 0.55f;
                    worldEuler = vis.transform.eulerAngles;
                }
                else
                {
                    Camera cam = PhotoStudioPlugin.GetActiveCamera();
                    if (cam != null) worldPos = cam.transform.position + cam.transform.forward * 1.5f;
                }

                SpawnedPropEntry entry = new SpawnedPropEntry
                {
                    Id = _nextPropId++,
                    CatalogueGuid = catalogueGuid,
                    DisplayName = dispName,
                    TargetCharGuid = charGuid,
                    IsAutoSynced = isAutoSynced,
                    AttachSlot = attachSlot,
                    OfficialLocatorGuid = officialLocatorGuid,
                    OfficialPosOffset = offPos,
                    OfficialRotOffset = offRot,
                    ScaleWithCharHeight = scaleWithChar,
                    UserPosOffset = Vector3.zero,
                    UserRotOffset = Vector3.zero,
                    Scale = 1.0f,
                    WorldPos = worldPos,
                    WorldEuler = worldEuler,
                    LastAnchorPos = worldPos,
                    LastAnchorRot = Quaternion.Euler(worldEuler),
                    Root = root,
                    Go = go,
                    CleanColliderFrames = 6
                };

                Spawned.Add(entry);
                UpdateSinglePropTransform(entry);
                return entry;
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Props] Spawn err: " + ex.Message);
                return null;
            }
        }

        public static SpawnedPropEntry GetSelectedProp()
        {
            for (int i = 0; i < Spawned.Count; i++)
            {
                if (Spawned[i].Id == SelectedPropId) return Spawned[i];
            }
            if (Spawned.Count > 0)
            {
                SelectedPropId = Spawned[Spawned.Count - 1].Id;
                return Spawned[Spawned.Count - 1];
            }
            SelectedPropId = -1;
            return null;
        }

        public static void ChangePropSlot(SpawnedPropEntry entry, int newSlot)
        {
            if (entry == null) return;
            CancelGizmoDrag();
            int prev = entry.AttachSlot;
            entry.AttachSlot = Mathf.Clamp(newSlot, 0, 3);
            if (entry.AttachSlot == 3 && prev != 3 && entry.Go != null)
            {
                entry.WorldPos = entry.Go.transform.position;
                entry.WorldEuler = entry.Go.transform.eulerAngles;
                entry.UserPosOffset = Vector3.zero;
                entry.UserRotOffset = Vector3.zero;
            }
            else if (entry.AttachSlot != 3)
            {
                entry.UserPosOffset = Vector3.zero;
                entry.UserRotOffset = Vector3.zero;
                if (entry.AttachSlot != 0) entry.OfficialLocatorGuid = 0UL;
            }
            entry.IsAutoSynced = false;
        }

        public static void ResetPropOffsets(SpawnedPropEntry entry)
        {
            if (entry == null) return;
            CancelGizmoDrag();
            entry.UserPosOffset = Vector3.zero;
            entry.UserRotOffset = Vector3.zero;
            entry.Scale = 1.0f;
            if (entry.AttachSlot == 3)
            {
                CharacterVisual vis = ResolveVisual(entry.TargetCharGuid);
                if (vis != null)
                {
                    entry.WorldPos = vis.transform.position + vis.transform.right * 0.55f;
                    entry.WorldEuler = vis.transform.eulerAngles;
                }
            }
        }

        public static void RemovePropById(int id)
        {
            if (_dragPropId == id) CancelGizmoDrag();
            for (int i = Spawned.Count - 1; i >= 0; i--)
            {
                if (Spawned[i].Id == id)
                {
                    RemovePropAt(i);
                    break;
                }
            }
        }

        private static void RemovePropAt(int idx)
        {
            if (idx < 0 || idx >= Spawned.Count) return;
            SpawnedPropEntry e = Spawned[idx];
            if (_dragPropId == e.Id) CancelGizmoDrag();
            Spawned.RemoveAt(idx);
            DestroyPropEntry(e);
            if (SelectedPropId == e.Id)
                SelectedPropId = Spawned.Count > 0 ? Spawned[Spawned.Count - 1].Id : -1;
        }

        private static void DestroyPropEntry(SpawnedPropEntry e)
        {
            if (e == null) return;
            try
            {
                if (e.Root != null && ItemManager.Instance != null)
                    ItemManager.Instance.DestroyItem(e.Root);
            }
            catch { }
            try
            {
                if (e.Go != null) UnityEngine.Object.Destroy(e.Go);
            }
            catch { }
            e.Root = null;
            e.Go = null;
        }

        public static void DestroyAllProps()
        {
            CancelGizmoDrag();
            RestorePropLayers();
            for (int i = Spawned.Count - 1; i >= 0; i--)
                DestroyPropEntry(Spawned[i]);
            Spawned.Clear();
            SelectedPropId = -1;
        }

        private static void DisableColliders(GameObject go)
        {
            if (go == null) return;
            try
            {
                Component[] comps = go.GetComponentsInChildren<Component>(true);
                for (int i = 0; i < comps.Length; i++)
                {
                    Component c = comps[i];
                    if (c == null) continue;
                    string tn = c.GetType().Name;
                    if (tn.EndsWith("Collider", StringComparison.Ordinal))
                    {
                        PropertyInfo pi = c.GetType().GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance);
                        if (pi != null && pi.CanWrite) pi.SetValue(c, false, null);
                    }
                }
            }
            catch { }
        }

        private static void EnsurePropsOnLayer(int charLayer)
        {
            for (int i = 0; i < Spawned.Count; i++)
            {
                GameObject go = Spawned[i].Go;
                if (go == null) continue;
                Renderer[] rends = go.GetComponentsInChildren<Renderer>(true);
                for (int ri = 0; ri < rends.Length; ri++)
                {
                    Renderer r = rends[ri];
                    if (r == null) continue;
                    GameObject rgo = r.gameObject;
                    if (rgo.layer == charLayer) continue;
                    int id = rgo.GetInstanceID();
                    if (!SavedPropLayers.ContainsKey(id))
                        SavedPropLayers[id] = new LayerBak { Go = rgo, OrigLayer = rgo.layer };
                    rgo.layer = charLayer;
                }
            }
        }

        private static void RestorePropLayers()
        {
            if (SavedPropLayers.Count == 0) return;
            foreach (var kv in SavedPropLayers)
            {
                if (kv.Value != null && kv.Value.Go != null)
                {
                    try { kv.Value.Go.layer = kv.Value.OrigLayer; } catch { }
                }
            }
            SavedPropLayers.Clear();
        }

        // ==================== LateUpdate 60 FPS 贴合骨骼定位 ====================

        internal static void UpdateAllPropTransformsLate()
        {
            if (Spawned.Count == 0) return;
            for (int i = Spawned.Count - 1; i >= 0; i--)
            {
                SpawnedPropEntry e = Spawned[i];
                if (e == null || e.Go == null)
                {
                    Spawned.RemoveAt(i);
                    continue;
                }
                if (e.CleanColliderFrames > 0)
                {
                    DisableColliders(e.Go);
                    e.CleanColliderFrames--;
                }
                UpdateSinglePropTransform(e);
            }
        }

        private static void UpdateSinglePropTransform(SpawnedPropEntry e)
        {
            if (e == null || e.Go == null) return;
            Transform pt = e.Go.transform;

            if (e.AttachSlot == 3)
            {
                e.LastAnchorPos = e.WorldPos;
                e.LastAnchorRot = Quaternion.identity;
                pt.position = e.WorldPos + e.UserPosOffset;
                pt.rotation = Quaternion.Euler(e.WorldEuler + e.UserRotOffset);
                float sc = Mathf.Clamp(e.Scale, 0.15f, 3.0f);
                pt.localScale = new Vector3(sc, sc, sc);
                return;
            }

            CharacterVisual vis = ResolveVisual(e.TargetCharGuid);
            if (vis == null) return;

            Vector3 anchorPos = vis.transform.position + Vector3.up * 1.1f;
            Quaternion anchorRot = vis.transform.rotation;
            bool resolved = false;

            ulong locGuid = 0UL;
            if (e.AttachSlot == 0)
                locGuid = e.OfficialLocatorGuid != 0UL ? e.OfficialLocatorGuid : _rightHandLocatorGuid;
            else if (e.AttachSlot == 1)
                locGuid = _leftHandLocatorGuid;

            if (locGuid != 0UL && TryGetLocatorTransform(vis, locGuid, out anchorPos, out anchorRot))
            {
                if (e.AttachSlot == 0 && e.OfficialLocatorGuid != 0UL)
                {
                    anchorPos += vis.transform.rotation * e.OfficialPosOffset;
                    anchorRot = anchorRot * Quaternion.Euler(e.OfficialRotOffset);
                }
                resolved = true;
            }

            if (!resolved && vis.BoneTransformByName != null)
            {
                string boneName = e.AttachSlot == 1 ? "Hand.L" : (e.AttachSlot == 2 ? "Head" : "Hand.R");
                BoneTransform bt;
                if (vis.BoneTransformByName.TryGetValue(boneName, out bt) && bt != null && bt.Transform != null)
                {
                    anchorPos = bt.Transform.position;
                    anchorRot = bt.Transform.rotation;
                    resolved = true;
                }
            }

            e.LastAnchorPos = anchorPos;
            e.LastAnchorRot = anchorRot;

            pt.position = anchorPos + anchorRot * e.UserPosOffset;
            pt.rotation = anchorRot * Quaternion.Euler(e.UserRotOffset);

            float s = Mathf.Clamp(e.Scale, 0.15f, 3.0f);
            Vector3 baseScale = Vector3.one;
            if (e.ScaleWithCharHeight && vis.CharacterAnimator != null && vis.CharacterAnimator.RigRoot != null)
                baseScale = vis.CharacterAnimator.RigRoot.transform.localScale;
            pt.localScale = new Vector3(baseScale.x * s, baseScale.y * s, baseScale.z * s);
        }

        // ==================== 3D 屏幕三轴 Gizmo（移动轴 / 旋转轴 直接鼠标拖拽！） ====================

        public static void DrawAndHandlePropGizmo(
            Camera cam,
            Texture2D whiteTex,
            Texture2D dotTex,
            GUIStyle badgeStyle,
            Rect panelRect)
        {
            SpawnedPropEntry cur = GetSelectedProp();
            if (!ShowPropGizmo || cam == null || cur == null || cur.Go == null || whiteTex == null)
            {
                PhotoStudioInputGuard.GizmoHover = false;
                if (_dragAxis >= 0) CancelGizmoDrag();
                return;
            }

            Event e = Event.current;
            if (e == null) return;

            if (_dragAxis >= 0 && _dragPropId != cur.Id)
                CancelGizmoDrag();

            // 正在拖拽某条轴
            if (_dragAxis >= 0 && _dragPropId == cur.Id)
            {
                if (e.type == EventType.MouseDrag && e.button == 0)
                {
                    float deltaPx = Vector2.Dot(e.mousePosition - _dragStartMouse, _dragScreenDir);
                    float fine = GizmoFineMode ? 0.25f : 1.0f;

                    if (_dragMode == 0)
                    {
                        float deltaM = (deltaPx / Mathf.Max(25f, _dragPxPerMeter)) * fine;
                        _dragDeltaValue = deltaM;
                        Vector3 worldDelta = _dragWorldDir * deltaM;
                        if (cur.AttachSlot == 3)
                            cur.WorldPos = _dragStartPos + worldDelta;
                        else
                            cur.UserPosOffset = _dragStartPos + (_dragAnchorRotInv * worldDelta);
                    }
                    else
                    {
                        float deltaDeg = deltaPx * (GizmoFineMode ? 0.18f : 0.65f);
                        _dragDeltaValue = deltaDeg;
                        Vector3 r = _dragStartRot;
                        if (_dragAxis == 0) r.x = Wrap180(r.x + deltaDeg);
                        else if (_dragAxis == 1) r.y = Wrap180(r.y + deltaDeg);
                        else r.z = Wrap180(r.z + deltaDeg);
                        cur.UserRotOffset = r;
                    }

                    UpdateSinglePropTransform(cur);
                    e.Use();
                }
                else if (e.type == EventType.MouseUp || !Input.GetMouseButton(0))
                {
                    CancelGizmoDrag();
                    if (e.type == EventType.MouseUp) e.Use();
                }
            }

            Vector3 originWorld = GetPropVisualCenter(cur.Go);
            Vector3 spO = cam.WorldToScreenPoint(originWorld);
            if (spO.z <= 0.08f)
            {
                PhotoStudioInputGuard.GizmoHover = false;
                return;
            }

            Vector2 guiO = new Vector2(spO.x, Screen.height - spO.y);
            float camDist = Vector3.Distance(cam.transform.position, originWorld);
            float axisWorldLen = Mathf.Clamp(camDist * 0.16f, 0.14f, 0.65f);

            // 移动轴沿直观的镜头水平右/世界正上/镜头水平前；旋转轴沿道具当前局部 X/Y/Z 轴
            Vector3[] worldDirs;
            if (GizmoMode == 0)
            {
                Vector3 cf = cam.transform.forward;
                cf.y = 0f;
                if (cf.sqrMagnitude < 0.0001f) cf = Vector3.forward;
                cf.Normalize();
                Vector3 cr = Vector3.Cross(Vector3.up, cf).normalized;
                worldDirs = new Vector3[] { cr, Vector3.up, cf };
            }
            else
            {
                Transform tr = cur.Go.transform;
                worldDirs = new Vector3[] { tr.right, tr.up, tr.forward };
            }

            Color[] colors = new Color[]
            {
                new Color(0.95f, 0.34f, 0.32f, 0.95f), // 红 X
                new Color(0.30f, 0.86f, 0.45f, 0.95f), // 绿 Y
                new Color(0.24f, 0.66f, 1.00f, 0.95f)  // 蓝 Z
            };
            string[] labels = (GizmoMode == 0)
                ? new string[] { "X", "Y", "Z" }
                : new string[] { "RX", "RY", "RZ" };

            bool pointerInPanel = panelRect.Contains(e.mousePosition);
            int hoveredAxis = -1;
            Vector2[] tips = new Vector2[3];
            bool[] valid = new bool[3];

            for (int a = 0; a < 3; a++)
            {
                Vector3 spT = cam.WorldToScreenPoint(originWorld + worldDirs[a] * axisWorldLen);
                if (spT.z <= 0.08f) continue;
                Vector2 guiT = new Vector2(spT.x, Screen.height - spT.y);
                Vector2 diff = guiT - guiO;
                float lenPx = diff.magnitude;
                if (lenPx < 14f) continue;

                if (lenPx > 130f)
                {
                    guiT = guiO + (diff / lenPx) * 130f;
                    lenPx = 130f;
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

            if (_dragAxis < 0 && hoveredAxis >= 0 && !pointerInPanel && e.type == EventType.MouseDown && e.button == 0)
            {
                _dragAxis = hoveredAxis;
                _dragPropId = cur.Id;
                _dragMode = GizmoMode;
                _dragStartMouse = e.mousePosition;
                _dragStartPos = (cur.AttachSlot == 3) ? cur.WorldPos : cur.UserPosOffset;
                _dragStartRot = cur.UserRotOffset;
                _dragWorldDir = worldDirs[hoveredAxis];
                _dragAnchorRotInv = Quaternion.Inverse(cur.LastAnchorRot);
                Vector2 rawVec = tips[hoveredAxis] - guiO;
                _dragScreenDir = rawVec.normalized;
                Vector3 spRaw = cam.WorldToScreenPoint(originWorld + _dragWorldDir * axisWorldLen);
                Vector2 rawGui = new Vector2(spRaw.x, Screen.height - spRaw.y);
                _dragPxPerMeter = Mathf.Max(25f, Vector2.Distance(rawGui, guiO) / Mathf.Max(0.04f, axisWorldLen));
                _dragDeltaValue = 0f;
                PhotoStudioInputGuard.GizmoDrag = true;
                e.Use();
            }

            if (e.type != EventType.Repaint) return;

            Color prevCol = GUI.color;
            GUI.color = new Color(1f, 0.94f, 0.72f, 0.92f);
            if (dotTex != null)
                GUI.DrawTexture(new Rect(guiO.x - 5f, guiO.y - 5f, 10f, 10f), dotTex);
            else
                GUI.DrawTexture(new Rect(guiO.x - 4f, guiO.y - 4f, 8f, 8f), whiteTex);

            for (int a = 0; a < 3; a++)
            {
                if (!valid[a]) continue;
                bool active = (_dragAxis == a) || (_dragAxis < 0 && hoveredAxis == a);
                Color col = active ? Color.Lerp(colors[a], Color.white, 0.35f) : colors[a];
                if (_dragAxis >= 0 && _dragAxis != a) col.a = 0.35f;

                DrawScreenLine(guiO, tips[a], active ? 3.4f : 2.2f, col, whiteTex);

                float r = active ? 12.5f : 10.5f;
                Rect handleRect = new Rect(tips[a].x - r, tips[a].y - r, r * 2f, r * 2f);
                GUI.color = col;
                GUI.DrawTexture(handleRect, dotTex != null ? dotTex : whiteTex);

                GUI.color = Color.white;
                if (badgeStyle != null)
                    GUI.Label(handleRect, labels[a], badgeStyle);

                if (_dragAxis == a && badgeStyle != null)
                {
                    string num = (_dragMode == 0)
                        ? ((_dragDeltaValue >= 0f ? "+" : "") + _dragDeltaValue.ToString(GizmoFineMode ? "0.000" : "0.00", CultureInfo.InvariantCulture) + " m")
                        : ((_dragDeltaValue >= 0f ? "+" : "") + _dragDeltaValue.ToString("0.0", CultureInfo.InvariantCulture) + "°");
                    Rect tipLbl = new Rect(tips[a].x + 14f, tips[a].y - 10f, 76f, 20f);
                    GUI.color = new Color(0.08f, 0.10f, 0.14f, 0.85f);
                    GUI.DrawTexture(tipLbl, whiteTex);
                    GUI.color = Color.white;
                    GUI.Label(tipLbl, num, badgeStyle);
                }
            }

            GUI.color = prevCol;
        }

        private static Vector3 GetPropVisualCenter(GameObject go)
        {
            if (go == null) return Vector3.zero;
            try
            {
                Renderer[] rends = go.GetComponentsInChildren<Renderer>(false);
                bool hasB = false;
                Bounds b = new Bounds(go.transform.position, Vector3.zero);
                for (int i = 0; i < rends.Length; i++)
                {
                    Renderer r = rends[i];
                    if (r == null || !r.enabled) continue;
                    if (!hasB) { b = r.bounds; hasB = true; }
                    else b.Encapsulate(r.bounds);
                }
                if (hasB) return b.center;
            }
            catch { }
            return go.transform.position;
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

        private static bool TryGetLocatorTransform(CharacterVisual vis, ulong locGuid, out Vector3 pos, out Quaternion rot)
        {
            pos = Vector3.zero;
            rot = Quaternion.identity;
            try
            {
                CharacterBodyLocators locs = Settings.Get<CharacterBodyLocators>();
                CharacterBodyLocatorManager mgr = CharacterBodyLocatorManager.Instance;
                if (locs == null || mgr == null || MiGetLocatorPosRot == null) return false;
                CharacterBodyLocator loc = locs.GetLocatorByGUID(locGuid);
                if (loc == null) return false;
                object res = MiGetLocatorPosRot.Invoke(mgr, new object[] { vis, loc });
                if (res == null) return false;
                Type rt = res.GetType();
                FieldInfo f1 = rt.GetField("Item1");
                FieldInfo f2 = rt.GetField("Item2");
                if (f1 == null || f2 == null) return false;
                pos = (Vector3)f1.GetValue(res);
                rot = (Quaternion)f2.GetValue(res);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static CharacterVisual ResolveVisual(ulong guid)
        {
            if (guid == 0UL) return PhotoStudioPlugin.CurrentFocusVisual;
            CharacterManager cm = CharacterManager.Instance;
            if (cm != null && cm.PhotoModeDuplicatedCharacterVisuals != null)
            {
                CharacterVisual v;
                if (cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(guid, out v) && v != null)
                    return v;
            }
            return PhotoStudioPlugin.CurrentFocusVisual;
        }
    }

    // 紧接在 UpdateCharacterBoneDeformations.LateUpdate 之后贴合手部/头部骨骼，支持骨骼摆姿与动捕 60 FPS 零滞后跟随！
    [HarmonyPatch(typeof(UpdateCharacterBoneDeformations), "LateUpdate")]
    internal static class PpsPropsLateUpdatePatch
    {
        [HarmonyPriority(Priority.Last)]
        private static void Postfix()
        {
            if (!PhotoStudioPlugin.InPhotoMode) return;
            try { PhotoStudioProps.UpdateAllPropTransformsLate(); }
            catch { }
        }
    }
}
