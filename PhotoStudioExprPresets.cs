// PhotoStudioExprPresets.cs —— v1.2.0 自定义表情预设库 + PPSEX1 分享码导入导出
// 完整保存当前角色的 21 通道微表情（含独立左右眼球方向）、清零原表情开关、整体强度，以及动作库 Layer 2 官方表情分离；
// 套用时仅改变面部表情，绝不覆盖肢体或手部姿势，可自由跨角色、跨动作一键混搭！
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
    public sealed class SavedExprPresetDto
    {
        public string Schema = "ParaPhotoStudio.Expr.v1";
        public int Version = 1;
        public string Name;
        public string SavedAt;

        // 微表情 21 通道（兼容旧 12/20 通道）+ 清零原表情 + 整体强度
        public float[] FaceExpr;
        public bool UseNeutralBase;
        public float Strength = 1.0f;

        // 可选记录动作库 Layer 2 官方表情分离（如在官方表情上叠加微表情）
        public bool ExprEnabled;
        public bool ExprIncludeHead;
        public ulong ExprAnimGuid;
        public float ExprAnimTime = 0.5f;
        public float ExprWeight = 1.0f;
    }

    public sealed class ExprPresetEntry
    {
        public string FilePath;
        public string DisplayName;
        public SavedExprPresetDto Dto;
    }

    public static class PhotoStudioExprPresets
    {
        public static readonly List<ExprPresetEntry> SavedPresets = new List<ExprPresetEntry>();
        private static bool _loaded = false;

        public static string Notice = "";
        public static float NoticeUntil = 0f;

        public static string ExprDirectory
        {
            get { return Path.Combine(Path.Combine(Paths.PluginPath, "ParaPhotoStudio.data"), "expressions"); }
        }

        public static void SetNotice(string msg, float seconds = 3.2f)
        {
            Notice = msg ?? "";
            NoticeUntil = Time.unscaledTime + seconds;
        }

        public static void EnsureLoaded()
        {
            if (!_loaded) RefreshList();
        }

        public static void RefreshList()
        {
            _loaded = true;
            SavedPresets.Clear();
            try
            {
                string dir = ExprDirectory;
                if (!Directory.Exists(dir)) return;
                string[] files = Directory.GetFiles(dir, "*.json");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < files.Length; i++)
                {
                    try
                    {
                        string raw = File.ReadAllText(files[i], Encoding.UTF8);
                        SavedExprPresetDto dto = JsonConvert.DeserializeObject<SavedExprPresetDto>(raw);
                        if (dto == null) continue;
                        string name = !string.IsNullOrEmpty(dto.Name)
                            ? dto.Name
                            : Path.GetFileNameWithoutExtension(files[i]);
                        SavedPresets.Add(new ExprPresetEntry
                        {
                            FilePath = files[i],
                            DisplayName = name,
                            Dto = dto
                        });
                    }
                    catch { }
                }
            }
            catch { }
        }

        public static string SuggestNextName()
        {
            EnsureLoaded();
            string pre = PhotoStudioI18n.IsEn ? "Expr " : "表情 ";
            for (int n = 1; n <= 999; n++)
            {
                string cand = pre + n.ToString(CultureInfo.InvariantCulture);
                if (FindExistingByName(cand) == null) return cand;
            }
            return pre + DateTime.Now.ToString("HHmmss");
        }

        public static ExprPresetEntry FindExistingByName(string rawName)
        {
            EnsureLoaded();
            string name = (rawName ?? "").Trim();
            if (string.IsNullOrEmpty(name)) return null;
            string safe = SanitizeFileName(name) + ".json";
            for (int i = 0; i < SavedPresets.Count; i++)
            {
                ExprPresetEntry ent = SavedPresets[i];
                if (ent == null) continue;
                if (string.Equals(ent.DisplayName, name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(ent.FilePath), safe, StringComparison.OrdinalIgnoreCase))
                    return ent;
            }
            return null;
        }

        public static SavedExprPresetDto BuildDto(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi, string name)
        {
            SavedExprPresetDto dto = new SavedExprPresetDto
            {
                Schema = "ParaPhotoStudio.Expr.v1",
                Version = 1,
                Name = name,
                SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                FaceExpr = PhotoStudioFaceRig.ExportArrayOrNull(charGuid),
                UseNeutralBase = PhotoStudioFaceRig.GetUseNeutralBase(charGuid),
                Strength = PhotoStudioFaceRig.Strength
            };

            CharMotionState ms = PhotoStudioExpressions.CapturePoseMotionSnapshot(photoUi, vis, charGuid);
            if (ms != null)
            {
                dto.ExprEnabled = ms.ExprEnabled;
                dto.ExprIncludeHead = ms.IncludeHead;
                dto.ExprAnimGuid = ms.ExprGuid;
                dto.ExprAnimTime = ms.ExprTime;
                dto.ExprWeight = ms.ExprWeight;
            }
            return dto;
        }

        public static void ApplyDto(ulong charGuid, CharacterVisual vis, SavedExprPresetDto dto)
        {
            if (charGuid == 0UL || dto == null) return;

            if (vis != null)
            {
                if (dto.ExprEnabled && dto.ExprAnimGuid != 0UL)
                {
                    PhotoStudioExpressions.EnsureCatalogLoaded();
                    PhotoStudioExpressions.ApplyPoseExpressionOnly(charGuid, vis,
                        dto.ExprEnabled, dto.ExprIncludeHead, dto.ExprAnimGuid, dto.ExprAnimTime, dto.ExprWeight);
                }
                else
                {
                    PhotoStudioExpressions.SetExpressionEnabled(charGuid, vis, false);
                }
            }

            if ((dto.FaceExpr != null && dto.FaceExpr.Length > 0) || dto.UseNeutralBase)
                PhotoStudioFaceRig.ImportArray(charGuid, dto.FaceExpr, dto.UseNeutralBase);
            else
                PhotoStudioFaceRig.ResetCharacter(charGuid);

            if (dto.Strength > 0.05f)
                PhotoStudioFaceRig.Strength = Mathf.Clamp(dto.Strength, 0.1f, 2.0f);
        }

        public static bool SavePreset(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi, string rawName)
        {
            if (charGuid == 0UL) return false;
            string name = (rawName ?? "").Trim();
            if (string.IsNullOrEmpty(name)) name = SuggestNextName();
            try
            {
                string dir = ExprDirectory;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, SanitizeFileName(name) + ".json");
                SavedExprPresetDto dto = BuildDto(charGuid, vis, photoUi, name);
                File.WriteAllText(file, JsonConvert.SerializeObject(dto, Formatting.Indented), Encoding.UTF8);
                RefreshList();
                SetNotice(PhotoStudioI18n.T("expr_msg_saved") + name);
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_save_err") + ex.Message);
                return false;
            }
        }

        public static bool OverwritePreset(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi, ExprPresetEntry entry)
        {
            if (charGuid == 0UL || entry == null || string.IsNullOrEmpty(entry.FilePath)) return false;
            try
            {
                string name = entry.DisplayName;
                SavedExprPresetDto dto = BuildDto(charGuid, vis, photoUi, name);
                File.WriteAllText(entry.FilePath, JsonConvert.SerializeObject(dto, Formatting.Indented), Encoding.UTF8);
                RefreshList();
                SetNotice(PhotoStudioI18n.T("expr_msg_overwritten") + name);
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_save_err") + ex.Message);
                return false;
            }
        }

        public static void LoadPreset(ulong charGuid, CharacterVisual vis, ExprPresetEntry entry)
        {
            if (charGuid == 0UL || entry == null || entry.Dto == null) return;
            try
            {
                ApplyDto(charGuid, vis, entry.Dto);
                SetNotice(PhotoStudioI18n.T("expr_msg_loaded") + entry.DisplayName);
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_load_err") + ex.Message);
            }
        }

        public static void DeletePreset(ExprPresetEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.FilePath)) return;
            try
            {
                if (File.Exists(entry.FilePath)) File.Delete(entry.FilePath);
                RefreshList();
                SetNotice(PhotoStudioI18n.T("expr_msg_deleted") + entry.DisplayName);
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_del_err") + ex.Message);
            }
        }

        public static void CopyCodeToClipboard(ulong charGuid, CharacterVisual vis, UIPhotoMode photoUi, string rawName)
        {
            if (charGuid == 0UL) return;
            try
            {
                string name = (rawName ?? "").Trim();
                if (string.IsNullOrEmpty(name)) name = SuggestNextName();
                SavedExprPresetDto dto = BuildDto(charGuid, vis, photoUi, name);
                string json = JsonConvert.SerializeObject(dto, Formatting.None);
                GUIUtility.systemCopyBuffer = "PPSEX1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
                SetNotice(PhotoStudioI18n.T("expr_msg_copied"));
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_save_err") + ex.Message);
            }
        }

        public static void ImportCodeFromClipboard(ulong charGuid, CharacterVisual vis)
        {
            if (charGuid == 0UL) return;
            string raw = (GUIUtility.systemCopyBuffer ?? "").Trim();
            if (string.IsNullOrEmpty(raw))
            {
                SetNotice(PhotoStudioI18n.T("expr_msg_invalid"));
                return;
            }
            try
            {
                string json = raw;
                if (raw.StartsWith("PPSEX1:", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] bytes = Convert.FromBase64String(raw.Substring(7).Trim());
                    json = Encoding.UTF8.GetString(bytes);
                }
                SavedExprPresetDto dto = JsonConvert.DeserializeObject<SavedExprPresetDto>(json);
                if (dto == null || (!string.Equals(dto.Schema, "ParaPhotoStudio.Expr.v1", StringComparison.OrdinalIgnoreCase)
                    && dto.FaceExpr == null && !dto.ExprEnabled))
                {
                    SetNotice(PhotoStudioI18n.T("expr_msg_invalid"));
                    return;
                }
                ApplyDto(charGuid, vis, dto);
                string nm = !string.IsNullOrEmpty(dto.Name) ? dto.Name : "Expr";
                SetNotice(PhotoStudioI18n.T("expr_msg_imported") + nm);
            }
            catch
            {
                SetNotice(PhotoStudioI18n.T("expr_msg_invalid"));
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
            string s = sb.ToString().Trim();
            if (s.Length > 48) s = s.Substring(0, 48).Trim();
            return string.IsNullOrEmpty(s) ? "Expression" : s;
        }
    }
}
