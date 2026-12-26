// PhotoStudioDuoPose.cs —— v1.2.0 双人合拍姿势包与相对站位一键套用引擎 (PPSDUO1 分享码)
// 核心特性：
// 1) 将主焦点角色 A 与同伴角色 B 的「相对位置偏移（基于 A 的局部水平坐标系）」「相对朝向角与俯仰倾斜」
//    连同两人的完整 3D 骨骼、五指手势、12 通道微表情与可选底盘动画打包保存为一份双人姿势预设 + 192x192 缩略图；
// 2) 无论换到室内、公园还是海边、角色 A 朝向哪个方向，一键套用即可把角色 B 严丝合缝对齐到毫米级相对位置，
//    牵手、靠肩、壁咚、拥抱零错位！支持一键「互换 A ↔ B」与「PPSDUO1:」单条分享码导入导出。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;
using Newtonsoft.Json;
using UnityEngine;

namespace ParaPhotoStudio
{
    public sealed class SavedDuoPoseDto
    {
        public string Schema = "ParaPhotoStudio.DuoPose.v1";
        public int Version = 1;
        public string Name;
        public string SavedAt;

        // 角色 B 相对角色 A 水平局部系的位置差 (x=右, y=高, z=前) 与相对水平偏航角
        public PoseVec3Dto RelPos;
        public float RelYawDeg;
        public float AnchorOffsetY; // 角色 A 相对地面的 Y 轴摆位偏移（向下兼容旧存档默认 0）
        public float PitchA;
        public float RollA;
        public float PitchB;
        public float RollB;

        public SavedPoseDto PoseA;
        public SavedPoseDto PoseB;
    }

    public sealed class DuoPoseEntry
    {
        public string DisplayName;
        public string FilePath;
        public string ThumbPath;
        public Texture2D ThumbTex;
    }

    public static class PhotoStudioDuoPose
    {
        public static readonly List<DuoPoseEntry> SavedDuoPoses = new List<DuoPoseEntry>();
        public static ulong PinnedPartnerGuid = 0UL;
        public static string LastNotice = "";
        public static float LastNoticeTime = -100f;
        private static bool _loaded = false;

        public static string DuoDirectory
        {
            get { return Path.Combine(Path.Combine(Paths.PluginPath, "ParaPhotoStudio.data"), "duo_poses"); }
        }

        private static void SetNotice(string msg)
        {
            LastNotice = msg ?? "";
            LastNoticeTime = Time.unscaledTime;
        }

        public static void ResetSession()
        {
            PinnedPartnerGuid = 0UL;
            LastNotice = "";
            LastNoticeTime = -100f;
        }

        public static void EnsureLoaded()
        {
            if (!_loaded)
            {
                RefreshList();
                return;
            }
            for (int i = 0; i < SavedDuoPoses.Count; i++)
            {
                DuoPoseEntry ent = SavedDuoPoses[i];
                if (ent != null && ent.ThumbTex == null && !string.IsNullOrEmpty(ent.ThumbPath) && File.Exists(ent.ThumbPath))
                    ent.ThumbTex = PhotoStudioPoseRig.LoadThumbTexture(ent.ThumbPath);
            }
        }

        public static void DisposeThumbnails()
        {
            for (int i = 0; i < SavedDuoPoses.Count; i++)
            {
                if (SavedDuoPoses[i] != null && SavedDuoPoses[i].ThumbTex != null)
                {
                    try { UnityEngine.Object.Destroy(SavedDuoPoses[i].ThumbTex); } catch { }
                    SavedDuoPoses[i].ThumbTex = null;
                }
            }
            _loaded = false;
        }

        public static void RefreshList()
        {
            DisposeThumbnails();
            _loaded = true;
            SavedDuoPoses.Clear();
            try
            {
                string dir = DuoDirectory;
                if (!Directory.Exists(dir)) return;
                string[] files = Directory.GetFiles(dir, "*.json");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < files.Length; i++)
                {
                    string path = files[i];
                    string name = Path.GetFileNameWithoutExtension(path);
                    try
                    {
                        string raw = File.ReadAllText(path, Encoding.UTF8);
                        SavedDuoPoseDto dto = JsonConvert.DeserializeObject<SavedDuoPoseDto>(raw);
                        if (dto != null && !string.IsNullOrEmpty(dto.Name)) name = dto.Name;
                    }
                    catch { }
                    string thumbPath = Path.ChangeExtension(path, ".png");
                    SavedDuoPoses.Add(new DuoPoseEntry
                    {
                        DisplayName = name,
                        FilePath = path,
                        ThumbPath = thumbPath,
                        ThumbTex = PhotoStudioPoseRig.LoadThumbTexture(thumbPath)
                    });
                }
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[DuoPose] RefreshList error: " + ex.Message);
            }
        }

        public static string SuggestNextName()
        {
            EnsureLoaded();
            string pre = PhotoStudioI18n.T("duo_prefix");
            for (int n = 1; n <= 999; n++)
            {
                string cand = pre + n.ToString(CultureInfo.InvariantCulture);
                bool exists = false;
                for (int i = 0; i < SavedDuoPoses.Count; i++)
                {
                    if (string.Equals(SavedDuoPoses[i].DisplayName, cand, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists) return cand;
            }
            return pre + DateTime.Now.ToString("HHmmss");
        }

        public static DuoPoseEntry FindExistingByName(string rawName)
        {
            EnsureLoaded();
            string name = (rawName ?? "").Trim();
            if (string.IsNullOrEmpty(name)) return null;
            string safe = SanitizeFileName(name) + ".json";
            for (int i = 0; i < SavedDuoPoses.Count; i++)
            {
                DuoPoseEntry ent = SavedDuoPoses[i];
                if (ent == null) continue;
                if (string.Equals(ent.DisplayName, name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(ent.FilePath), safe, StringComparison.OrdinalIgnoreCase))
                    return ent;
            }
            return null;
        }

        // 自动挑选与角色 A 最近的可见同伴 B（若用户手动指定过 PinnedPartnerGuid 且有效则优先使用）
        public static ulong ResolvePartnerGuid(ulong guidA, CharacterVisual visA)
        {
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null || guidA == 0UL) return 0UL;
            var dict = cm.PhotoModeDuplicatedCharacterVisuals;

            if (PinnedPartnerGuid != 0UL && PinnedPartnerGuid != guidA)
            {
                CharacterVisual pv;
                if (dict.TryGetValue(PinnedPartnerGuid, out pv) && pv != null && !PhotoStudioBackdrop.IsCharHidden(PinnedPartnerGuid))
                    return PinnedPartnerGuid;
            }

            Vector3 posA = visA != null ? visA.transform.position : Vector3.zero;
            ulong bestGuid = 0UL;
            float bestDist = float.MaxValue;
            foreach (var kv in dict)
            {
                if (kv.Key == guidA || kv.Value == null) continue;
                if (PhotoStudioBackdrop.IsCharHidden(kv.Key)) continue;
                float d = (kv.Value.transform.position - posA).sqrMagnitude;
                if (d < bestDist)
                {
                    bestDist = d;
                    bestGuid = kv.Key;
                }
            }
            return bestGuid;
        }

        public static void CyclePartner(ulong guidA, CharacterVisual visA)
        {
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null || guidA == 0UL) return;

            Vector3 posA = visA != null ? visA.transform.position : Vector3.zero;
            List<KeyValuePair<ulong, float>> cands = new List<KeyValuePair<ulong, float>>();
            foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
            {
                if (kv.Key == guidA || kv.Value == null) continue;
                if (PhotoStudioBackdrop.IsCharHidden(kv.Key)) continue;
                cands.Add(new KeyValuePair<ulong, float>(kv.Key, (kv.Value.transform.position - posA).sqrMagnitude));
            }
            if (cands.Count == 0) return;
            cands.Sort(delegate(KeyValuePair<ulong, float> x, KeyValuePair<ulong, float> y) { return x.Value.CompareTo(y.Value); });

            int limit = Mathf.Min(cands.Count, 8);
            ulong cur = ResolvePartnerGuid(guidA, visA);
            int curIdx = -1;
            for (int i = 0; i < limit; i++)
            {
                if (cands[i].Key == cur) { curIdx = i; break; }
            }
            PinnedPartnerGuid = cands[(curIdx + 1) % limit].Key;
        }

        public static SavedDuoPoseDto BuildDuoDto(ulong guidA, CharacterVisual visA, ulong guidB, CharacterVisual visB, UIPhotoMode photoUi, string name)
        {
            if (guidA == 0UL || guidB == 0UL || visA == null || visB == null || guidA == guidB) return null;

            Vector3 aPos = visA.transform.position;
            Vector3 aFwd = visA.transform.forward;
            aFwd.y = 0f;
            if (aFwd.sqrMagnitude < 0.0001f) aFwd = Vector3.forward;
            aFwd.Normalize();
            Vector3 aRight = Vector3.Cross(Vector3.up, aFwd).normalized;

            Vector3 dPos = visB.transform.position - aPos;
            Vector3 relLocal = new Vector3(Vector3.Dot(dPos, aRight), dPos.y, Vector3.Dot(dPos, aFwd));

            Vector3 bFwd = visB.transform.forward;
            bFwd.y = 0f;
            if (bFwd.sqrMagnitude < 0.0001f) bFwd = Vector3.forward;
            bFwd.Normalize();
            float relYaw = Vector3.SignedAngle(aFwd, bFwd, Vector3.up);

            CharPlacementState plA = PhotoStudioPlacement.GetOrCreateState(guidA, visA);
            CharPlacementState plB = PhotoStudioPlacement.GetOrCreateState(guidB, visB);

            return new SavedDuoPoseDto
            {
                Schema = "ParaPhotoStudio.DuoPose.v1",
                Version = 1,
                Name = name,
                SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                RelPos = new PoseVec3Dto(relLocal),
                RelYawDeg = relYaw,
                AnchorOffsetY = plA != null ? plA.WorldPosOffset.y : 0f,
                PitchA = plA != null ? plA.PitchOffsetDeg : 0f,
                RollA = plA != null ? plA.RollOffsetDeg : 0f,
                PitchB = plB != null ? plB.PitchOffsetDeg : 0f,
                RollB = plB != null ? plB.RollOffsetDeg : 0f,
                PoseA = PhotoStudioPoseRig.BuildPoseDto(guidA, visA, photoUi, name + "_A"),
                PoseB = PhotoStudioPoseRig.BuildPoseDto(guidB, visB, photoUi, name + "_B")
            };
        }

        public static bool ApplyDuoDto(ulong guidA, CharacterVisual visA, ulong guidB, CharacterVisual visB,
            UIPhotoMode photoUi, SavedDuoPoseDto dto, bool includeBaseAnim, bool swapAB)
        {
            if (dto == null || guidA == 0UL || guidB == 0UL || visA == null || visB == null || guidA == guidB)
            {
                SetNotice(PhotoStudioI18n.T("duo_need_two"));
                return false;
            }

            // 若勾选/触发互换 A ↔ B，将 B 作为锚点、A 对齐到相对站位，并互换两人的姿势
            ulong anchorGuid = swapAB ? guidB : guidA;
            CharacterVisual anchorVis = swapAB ? visB : visA;
            ulong followerGuid = swapAB ? guidA : guidB;
            CharacterVisual followerVis = swapAB ? visA : visB;

            CharPlacementState stAnchor = PhotoStudioPlacement.GetOrCreateState(anchorGuid, anchorVis);
            CharPlacementState stFollower = PhotoStudioPlacement.GetOrCreateState(followerGuid, followerVis);
            if (stAnchor != null)
            {
                bool anchorChanged = false;
                if (Mathf.Abs(dto.AnchorOffsetY) > 0.0005f)
                {
                    stAnchor.WorldPosOffset.y = dto.AnchorOffsetY;
                    stAnchor.FineAnchorPos = stAnchor.WorldPosOffset;
                    stAnchor.HasFineAnchor = true;
                    anchorChanged = true;
                }
                if (Mathf.Abs(dto.PitchA) > 0.05f || Mathf.Abs(dto.RollA) > 0.05f)
                {
                    stAnchor.PitchOffsetDeg = dto.PitchA;
                    stAnchor.RollOffsetDeg = dto.RollA;
                    anchorChanged = true;
                }
                if (anchorChanged)
                {
                    stAnchor.Modified = true;
                    PhotoStudioPlacement.ApplySingle(stAnchor);
                }
            }

            Vector3 aPos = anchorVis.transform.position;
            Vector3 aFwd = anchorVis.transform.forward;
            aFwd.y = 0f;
            if (aFwd.sqrMagnitude < 0.0001f) aFwd = Vector3.forward;
            aFwd.Normalize();
            Vector3 aRight = Vector3.Cross(Vector3.up, aFwd).normalized;

            Vector3 rel = dto.RelPos != null ? dto.RelPos.ToVec3() : new Vector3(0.58f, 0f, 0f);
            Vector3 targetBPos = aPos + aRight * rel.x + Vector3.up * rel.y + aFwd * rel.z;
            Vector3 targetBFwd = Quaternion.AngleAxis(dto.RelYawDeg, Vector3.up) * aFwd;
            targetBFwd.y = 0f;
            if (targetBFwd.sqrMagnitude < 0.0001f) targetBFwd = aFwd;
            targetBFwd.Normalize();

            if (stFollower != null)
            {
                Vector3 baseBFwd = stFollower.BaseRotation * Vector3.forward;
                baseBFwd.y = 0f;
                if (baseBFwd.sqrMagnitude < 0.0001f) baseBFwd = Vector3.forward;
                baseBFwd.Normalize();
                stFollower.YawOffsetDeg = Wrap180(Vector3.SignedAngle(baseBFwd, targetBFwd, Vector3.up));
                stFollower.PitchOffsetDeg = dto.PitchB;
                stFollower.RollOffsetDeg = dto.RollB;

                // 精确抵消 ApplySingle 的腰心(0.90m)俯仰倾斜位移，即使 B 带俯仰/侧躺也能毫米级贴合！
                Quaternion yawRotB = Quaternion.AngleAxis(stFollower.YawOffsetDeg, Vector3.up) * stFollower.BaseRotation;
                Quaternion finalRotB = yawRotB * Quaternion.Euler(dto.PitchB, 0f, dto.RollB);
                Vector3 pivotLocal = new Vector3(0f, 0.90f, 0f);
                Vector3 pivotShiftB = (yawRotB * pivotLocal) - (finalRotB * pivotLocal);

                stFollower.WorldPosOffset = (targetBPos - pivotShiftB) - stFollower.BasePosition;
                stFollower.FineAnchorPos = stFollower.WorldPosOffset;
                stFollower.HasFineAnchor = true;
                stFollower.Modified = true;
                PhotoStudioPlacement.ApplySingle(stFollower);
            }

            if (dto.PoseA != null)
                PhotoStudioPoseRig.ApplyPoseDto(anchorGuid, anchorVis, photoUi, dto.PoseA, includeBaseAnim);
            if (dto.PoseB != null)
                PhotoStudioPoseRig.ApplyPoseDto(followerGuid, followerVis, photoUi, dto.PoseB, includeBaseAnim);

            // 套用双人姿势后自动绑定联动摆位：去「人物 → 摆位」挪动或水平转身时两人自动一起走！
            PhotoStudioPlacement.BindPair(anchorGuid, followerGuid);

            SetNotice(PhotoStudioI18n.T("duo_msg_applied") + (dto.Name ?? ""));
            PhotoStudioPlugin.LogBoth("[DuoPose] Applied duo pose: " + (dto.Name ?? "") + " (swap=" + swapAB + ")");
            return true;
        }

        public static bool SaveDuoPose(ulong guidA, CharacterVisual visA, ulong guidB, CharacterVisual visB, UIPhotoMode photoUi, string rawName)
        {
            if (guidA == 0UL || guidB == 0UL || visA == null || visB == null || guidA == guidB)
            {
                SetNotice(PhotoStudioI18n.T("duo_need_two"));
                return false;
            }
            try
            {
                string name = string.IsNullOrEmpty(rawName) ? SuggestNextName() : rawName.Trim();
                if (string.IsNullOrEmpty(name)) name = SuggestNextName();
                string dir = DuoDirectory;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                SavedDuoPoseDto dto = BuildDuoDto(guidA, visA, guidB, visB, photoUi, name);
                if (dto == null) return false;

                string filePath = Path.Combine(dir, SanitizeFileName(name) + ".json");
                File.WriteAllText(filePath, JsonConvert.SerializeObject(dto, Formatting.Indented), Encoding.UTF8);
                PhotoStudioCapture.CapturePoseThumbnailPng(PhotoStudioPlugin.GetActiveCamera(), Path.ChangeExtension(filePath, ".png"), 192);
                RefreshList();
                SetNotice(PhotoStudioI18n.T("duo_msg_saved") + name);
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_save_err") + ex.Message);
                return false;
            }
        }

        public static bool OverwriteDuoPose(ulong guidA, CharacterVisual visA, ulong guidB, CharacterVisual visB, UIPhotoMode photoUi, DuoPoseEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.FilePath)) return false;
            if (guidA == 0UL || guidB == 0UL || visA == null || visB == null || guidA == guidB)
            {
                SetNotice(PhotoStudioI18n.T("duo_need_two"));
                return false;
            }
            try
            {
                SavedDuoPoseDto dto = BuildDuoDto(guidA, visA, guidB, visB, photoUi, entry.DisplayName);
                if (dto == null) return false;
                File.WriteAllText(entry.FilePath, JsonConvert.SerializeObject(dto, Formatting.Indented), Encoding.UTF8);
                PhotoStudioCapture.CapturePoseThumbnailPng(PhotoStudioPlugin.GetActiveCamera(), Path.ChangeExtension(entry.FilePath, ".png"), 192);
                RefreshList();
                SetNotice(PhotoStudioI18n.T("duo_msg_overwritten") + entry.DisplayName);
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_save_err") + ex.Message);
                return false;
            }
        }

        public static bool LoadDuoPose(ulong guidA, CharacterVisual visA, ulong guidB, CharacterVisual visB,
            UIPhotoMode photoUi, DuoPoseEntry entry, bool includeBaseAnim, bool swapAB)
        {
            if (entry == null || string.IsNullOrEmpty(entry.FilePath) || !File.Exists(entry.FilePath))
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_missing"));
                return false;
            }
            try
            {
                string raw = File.ReadAllText(entry.FilePath, Encoding.UTF8);
                SavedDuoPoseDto dto = JsonConvert.DeserializeObject<SavedDuoPoseDto>(raw);
                if (dto == null)
                {
                    SetNotice(PhotoStudioI18n.T("preset_msg_invalid"));
                    return false;
                }
                return ApplyDuoDto(guidA, visA, guidB, visB, photoUi, dto, includeBaseAnim, swapAB);
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_load_err") + ex.Message);
                return false;
            }
        }

        public static bool DeleteDuoPose(DuoPoseEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.FilePath)) return false;
            try
            {
                if (File.Exists(entry.FilePath)) File.Delete(entry.FilePath);
                string tp = Path.ChangeExtension(entry.FilePath, ".png");
                if (File.Exists(tp)) { try { File.Delete(tp); } catch { } }
                string dn = entry.DisplayName;
                RefreshList();
                SetNotice(PhotoStudioI18n.T("preset_msg_deleted") + dn);
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_del_err") + ex.Message);
                return false;
            }
        }

        public static bool CopyDuoToClipboard(ulong guidA, CharacterVisual visA, ulong guidB, CharacterVisual visB, UIPhotoMode photoUi, string rawName)
        {
            if (guidA == 0UL || guidB == 0UL || visA == null || visB == null || guidA == guidB)
            {
                SetNotice(PhotoStudioI18n.T("duo_need_two"));
                return false;
            }
            try
            {
                string name = string.IsNullOrEmpty(rawName) ? SuggestNextName() : rawName.Trim();
                SavedDuoPoseDto dto = BuildDuoDto(guidA, visA, guidB, visB, photoUi, name);
                if (dto == null) return false;
                string compact = JsonConvert.SerializeObject(dto, Formatting.None);
                GUIUtility.systemCopyBuffer = "PPSDUO1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(compact));
                SetNotice(PhotoStudioI18n.T("duo_msg_copied"));
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_save_err") + ex.Message);
                return false;
            }
        }

        public static bool ImportDuoFromClipboard(ulong guidA, CharacterVisual visA, ulong guidB, CharacterVisual visB,
            UIPhotoMode photoUi, bool includeBaseAnim)
        {
            string raw = (GUIUtility.systemCopyBuffer ?? "").Trim();
            if (string.IsNullOrEmpty(raw))
            {
                SetNotice(PhotoStudioI18n.T("rig_msg_clip_empty"));
                return false;
            }
            try
            {
                string json = raw;
                if (raw.StartsWith("PPSDUO1:", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] bytes = Convert.FromBase64String(raw.Substring(8).Trim());
                    json = Encoding.UTF8.GetString(bytes);
                }
                else if (raw.IndexOf("DuoPose", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    SetNotice(PhotoStudioI18n.T("duo_msg_clip_bad"));
                    return false;
                }
                SavedDuoPoseDto dto = JsonConvert.DeserializeObject<SavedDuoPoseDto>(json);
                if (dto == null || (dto.PoseA == null && dto.PoseB == null))
                {
                    SetNotice(PhotoStudioI18n.T("duo_msg_clip_bad"));
                    return false;
                }
                return ApplyDuoDto(guidA, visA, guidB, visB, photoUi, dto, includeBaseAnim, false);
            }
            catch
            {
                SetNotice(PhotoStudioI18n.T("duo_msg_clip_bad"));
                return false;
            }
        }

        private static float Wrap180(float deg)
        {
            while (deg > 180f) deg -= 360f;
            while (deg < -180f) deg += 360f;
            return deg;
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
            return string.IsNullOrEmpty(res) ? "duo_pose" : res;
        }
    }
}
