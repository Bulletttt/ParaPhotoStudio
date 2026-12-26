// PhotoStudioPresets.cs —— v0.7.0 影棚完整预设保存 / 加载 / 删除（JSON 存放于 BepInEx\plugins\ParaPhotoStudio.data\presets\）
// 单份预设完整记录：布光（3 盏灯 + 环境光）+ 镜头（FOV / 倾斜）+ 景深虚化 + 后期调色（HBAO / 阴影 / 泛光 / 暗角 / 色调分离）。
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx;
using Newtonsoft.Json;
using UnityEngine;

namespace ParaPhotoStudio
{
    public sealed class StudioColorDto
    {
        public float r, g, b, a;
        public StudioColorDto() { }
        public StudioColorDto(Color c) { r = c.r; g = c.g; b = c.b; a = c.a; }
        public Color ToColor() { return new Color(r, g, b, a <= 0f ? 1f : a); }
    }

    public sealed class StudioLightDto
    {
        public string Name;
        public bool Enabled;
        public int LightMode;
        public bool FollowCamera;
        public bool CastShadows;
        public float ShadowStrength;
        public float AngleDeg;
        public float HeightOffset;
        public float Distance;
        public float PanX;
        public float PanZ;
        public float Intensity;
        public float Range;
        public float SpotAngle;
        public float SpotCrispness = 0.78f;
        public StudioColorDto Color;
    }

    public sealed class StudioRimLightDto
    {
        public bool Enabled;
        public float AngleDeg;
        public float ElevationDeg;
        public float Width;
        public float Sharpness;
        public float Coverage;
        public float Intensity;
        public StudioColorDto Color;
    }

    public sealed class StudioPresetDto
    {
        public int Version = 1;
        public string Name;
        public string SavedAt;

        // 镜头
        public bool FovOverride;
        public float TargetFov = 45f;
        public float RollDeg;

        // 布光
        public float AmbientMultiplier = 1f;
        public float ToonShadowSoftness = 0f;
        public float OutlineWidthScale = 1f;
        public int OutlineColorMode = 0;
        public float OutlineColorStrength = 0.85f;
        public bool FogEnabled = false;
        public int FogPresetIdx = 0;
        public StudioColorDto FogColor;
        public float FogDensityPct = 28.0f;
        public float FogStart = 4.0f;
        public float FogEnd = 28.0f;
        public float FogBrightness = 1.00f;
        public bool MainLightPassWalls = true;
        public int GoboMode;
        public float GoboSize = 1.35f;
        public float GoboBlindsCount = 12f;
        public float GoboOffsetY;
        public float GoboRollDeg;
        public StudioLightDto[] Lights;
        public bool RimApplyAllNearby = true;
        public StudioRimLightDto[] RimLights;

        // 景深
        public bool DofEnabled;
        public int DofMode;
        public bool DofAutoTrack = true;
        public float DofCharMargin = 0.20f;
        public float DofFalloff = 1.40f;
        public float DofGaussianRadius = 1.35f;
        public float DofManualFocus = 1.50f;
        public float DofBokehOffset;
        public float DofFocalLength = 55f;
        public float DofAperture = 3.6f;

        // 后期调色
        public bool PostFxEnabled;
        public bool UseAces = true;
        public float HbaoIntensity = 0.80f;
        public float HbaoRadius = 0.50f;
        public float ColorBleedSat = 0.00f;
        public bool HbaoMultiBounce = true;
        public float ShadowDepth = -0.22f;
        public float BlackCrush = 0.014f;
        public float Contrast = 10f;
        public float PostExposure;
        public float Saturation = 2f;
        public float Temperature;
        public float SkinWarmGamma = 0.04f;
        public float BloomIntensity = 0.65f;
        public float BloomThreshold = 0.68f;
        public float BloomScatter = 0.80f;
        public float VignetteIntensity = 0.30f;
        public float VignetteSmoothness = 0.62f;
        public float FilmGrain = 0.08f;
        public bool UseSplitToning;
        public StudioColorDto ShadowTint;
        public StudioColorDto HighlightTint;
        public float SplitBalance;

        // 风格滤镜、官方/MOD 滤镜与电影画幅遮幅（向下兼容旧预设，默认全 0）
        public int FxStyleMode;
        public float FxStyleIntensity = 0.90f;
        public float FxBloomGlow = 1.00f;
        public float FxRedRange = 0.60f;
        public ulong FxOfficialGuid;
        public float FxOfficialIntensity = 1.00f;
        public int FxFrameMode;
    }

    public sealed class PresetEntry
    {
        public string DisplayName;
        public string FilePath;
    }

    public static class PhotoStudioPresets
    {
        public static readonly List<PresetEntry> Entries = new List<PresetEntry>();
        public static string LastNotice = "";
        public static float NoticeUntil = 0f;
        private static bool _loadedOnce = false;

        public static string GetPresetsDir()
        {
            string root = Paths.PluginPath;
            if (string.IsNullOrEmpty(root))
                root = Path.GetDirectoryName(typeof(PhotoStudioPlugin).Assembly.Location);
            return Path.Combine(Path.Combine(root, "ParaPhotoStudio.data"), "presets");
        }

        public static void RefreshList()
        {
            _loadedOnce = true;
            Entries.Clear();
            try
            {
                string dir = GetPresetsDir();
                if (!Directory.Exists(dir)) return;

                string[] files = Directory.GetFiles(dir, "*.json");
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < files.Length; i++)
                {
                    string path = files[i];
                    string name = Path.GetFileNameWithoutExtension(path);
                    try
                    {
                        string json = File.ReadAllText(path, Encoding.UTF8);
                        StudioPresetDto dto = JsonConvert.DeserializeObject<StudioPresetDto>(json);
                        if (dto != null && !string.IsNullOrEmpty(dto.Name))
                            name = dto.Name;
                    }
                    catch { }
                    Entries.Add(new PresetEntry { DisplayName = name, FilePath = path });
                }
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Presets] Refresh err: " + ex.Message);
            }
        }

        public static void EnsureLoaded()
        {
            if (!_loadedOnce) RefreshList();
        }

        public static string SuggestNextName()
        {
            EnsureLoaded();
            string prefix = PhotoStudioI18n.T("preset_prefix");
            for (int n = 1; n <= 99; n++)
            {
                string candidate = prefix + n.ToString("00");
                bool exists = false;
                for (int i = 0; i < Entries.Count; i++)
                {
                    if (string.Equals(Entries[i].DisplayName, candidate, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists) return candidate;
            }
            return prefix + DateTime.Now.ToString("HHmm");
        }

        public static PresetEntry FindExistingByName(string rawName)
        {
            EnsureLoaded();
            string name = (rawName ?? "").Trim();
            if (string.IsNullOrEmpty(name)) return null;
            string safe = SanitizeFileName(name) + ".json";
            for (int i = 0; i < Entries.Count; i++)
            {
                PresetEntry ent = Entries[i];
                if (ent == null) continue;
                if (string.Equals(ent.DisplayName, name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(ent.FilePath), safe, StringComparison.OrdinalIgnoreCase))
                    return ent;
            }
            return null;
        }

        public static bool OverwriteEntry(PresetEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.FilePath)) return false;
            try
            {
                string dir = Path.GetDirectoryName(entry.FilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                StudioPresetDto dto = CaptureCurrent(entry.DisplayName);
                string json = JsonConvert.SerializeObject(dto, Formatting.Indented);
                File.WriteAllText(entry.FilePath, json, new UTF8Encoding(false));
                RefreshList();
                SetNotice(PhotoStudioI18n.T("preset_msg_overwritten") + entry.DisplayName);
                PhotoStudioPlugin.LogBoth("[Presets] Overwritten: " + entry.FilePath);
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_save_err") + ex.Message);
                PhotoStudioPlugin.LogBoth("[Presets] Overwrite err: " + ex);
                return false;
            }
        }

        public static bool SaveCurrent(string rawName)
        {
            string name = (rawName ?? "").Trim();
            if (string.IsNullOrEmpty(name)) name = SuggestNextName();

            try
            {
                string dir = GetPresetsDir();
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                StudioPresetDto dto = CaptureCurrent(name);
                string safeFile = SanitizeFileName(name) + ".json";
                string path = Path.Combine(dir, safeFile);

                string json = JsonConvert.SerializeObject(dto, Formatting.Indented);
                File.WriteAllText(path, json, new UTF8Encoding(false));

                RefreshList();
                SetNotice(PhotoStudioI18n.T("preset_msg_saved") + name);
                PhotoStudioPlugin.LogBoth("[Presets] Saved: " + path);
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_save_err") + ex.Message);
                PhotoStudioPlugin.LogBoth("[Presets] Save err: " + ex);
                return false;
            }
        }

        public static bool LoadFromEntry(PresetEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.FilePath)) return false;
            try
            {
                if (!File.Exists(entry.FilePath))
                {
                    RefreshList();
                    SetNotice(PhotoStudioI18n.T("preset_msg_missing"));
                    return false;
                }
                string json = File.ReadAllText(entry.FilePath, Encoding.UTF8);
                StudioPresetDto dto = JsonConvert.DeserializeObject<StudioPresetDto>(json);
                if (dto == null)
                {
                    SetNotice(PhotoStudioI18n.T("preset_msg_invalid"));
                    return false;
                }
                ApplyDto(dto);
                SetNotice(PhotoStudioI18n.T("preset_msg_loaded") + entry.DisplayName);
                PhotoStudioPlugin.LogBoth("[Presets] Loaded: " + entry.DisplayName);
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_load_err") + ex.Message);
                PhotoStudioPlugin.LogBoth("[Presets] Load err: " + ex);
                return false;
            }
        }

        public static bool DeleteEntry(PresetEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.FilePath)) return false;
            try
            {
                if (File.Exists(entry.FilePath)) File.Delete(entry.FilePath);
                string dn = entry.DisplayName;
                RefreshList();
                SetNotice(PhotoStudioI18n.T("preset_msg_deleted") + dn);
                PhotoStudioPlugin.LogBoth("[Presets] Deleted: " + dn);
                return true;
            }
            catch (Exception ex)
            {
                SetNotice(PhotoStudioI18n.T("preset_msg_del_err") + ex.Message);
                return false;
            }
        }

        private static StudioPresetDto CaptureCurrent(string name)
        {
            StudioPresetDto dto = new StudioPresetDto();
            dto.Name = name;
            dto.SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            dto.FovOverride = PhotoStudioCamera.FovOverride;
            dto.TargetFov = PhotoStudioCamera.TargetFov;
            dto.RollDeg = PhotoStudioCamera.RollDeg;

            dto.AmbientMultiplier = PhotoStudioLights.AmbientMultiplier;
            dto.ToonShadowSoftness = PhotoStudioLights.ToonShadowSoftness;
            dto.OutlineWidthScale = PhotoStudioLights.OutlineWidthScale;
            dto.OutlineColorMode = PhotoStudioLights.OutlineColorMode;
            dto.OutlineColorStrength = PhotoStudioLights.OutlineColorStrength;
            dto.FogEnabled = PhotoStudioLights.FogEnabled;
            dto.FogPresetIdx = PhotoStudioLights.FogPresetIdx;
            dto.FogColor = new StudioColorDto(PhotoStudioLights.FogColor);
            dto.FogDensityPct = PhotoStudioLights.FogDensityPct;
            dto.FogStart = PhotoStudioLights.FogStart;
            dto.FogEnd = PhotoStudioLights.FogEnd;
            dto.FogBrightness = PhotoStudioLights.FogBrightness;
            dto.MainLightPassWalls = PhotoStudioLights.MainLightPassWalls;
            dto.GoboMode = PhotoStudioLights.GoboMode;
            dto.GoboSize = PhotoStudioLights.GoboSize;
            dto.GoboBlindsCount = PhotoStudioLights.GoboBlindsCount;
            dto.GoboOffsetY = PhotoStudioLights.GoboOffsetY;
            dto.GoboRollDeg = PhotoStudioLights.GoboRollDeg;
            dto.Lights = new StudioLightDto[PhotoStudioLights.Slots.Length];
            for (int i = 0; i < PhotoStudioLights.Slots.Length; i++)
            {
                StudioLightSlot s = PhotoStudioLights.Slots[i];
                dto.Lights[i] = new StudioLightDto
                {
                    Name = s.Name,
                    Enabled = s.Enabled,
                    LightMode = s.LightMode,
                    FollowCamera = s.FollowCamera,
                    CastShadows = s.CastShadows,
                    ShadowStrength = s.ShadowStrength,
                    AngleDeg = s.AngleDeg,
                    HeightOffset = s.HeightOffset,
                    Distance = s.Distance,
                    PanX = s.PanX,
                    PanZ = s.PanZ,
                    Intensity = s.Intensity,
                    Range = s.Range,
                    SpotAngle = s.SpotAngle,
                    SpotCrispness = s.SpotCrispness,
                    Color = new StudioColorDto(s.Color)
                };
            }
            dto.RimApplyAllNearby = PhotoStudioRimLight.ApplyToAllNearby;
            dto.RimLights = new StudioRimLightDto[PhotoStudioRimLight.Slots.Length];
            for (int i = 0; i < PhotoStudioRimLight.Slots.Length; i++)
            {
                RimLightSlot rs = PhotoStudioRimLight.Slots[i];
                dto.RimLights[i] = new StudioRimLightDto
                {
                    Enabled = rs.Enabled,
                    AngleDeg = rs.AngleDeg,
                    ElevationDeg = rs.ElevationDeg,
                    Width = rs.Width,
                    Sharpness = rs.Sharpness,
                    Coverage = rs.Coverage,
                    Intensity = rs.Intensity,
                    Color = new StudioColorDto(rs.Color)
                };
            }

            dto.DofEnabled = PhotoStudioPostFX.DofEnabled;
            dto.DofMode = PhotoStudioPostFX.DofMode;
            dto.DofAutoTrack = PhotoStudioPostFX.DofAutoTrack;
            dto.DofCharMargin = PhotoStudioPostFX.DofCharMargin;
            dto.DofFalloff = PhotoStudioPostFX.DofFalloff;
            dto.DofGaussianRadius = PhotoStudioPostFX.DofGaussianRadius;
            dto.DofManualFocus = PhotoStudioPostFX.DofManualFocus;
            dto.DofBokehOffset = PhotoStudioPostFX.DofBokehOffset;
            dto.DofFocalLength = PhotoStudioPostFX.DofFocalLength;
            dto.DofAperture = PhotoStudioPostFX.DofAperture;

            dto.PostFxEnabled = PhotoStudioPostFX.Enabled;
            dto.UseAces = PhotoStudioPostFX.UseAces;
            dto.HbaoIntensity = PhotoStudioPostFX.HbaoIntensity;
            dto.HbaoRadius = PhotoStudioPostFX.HbaoRadius;
            dto.ColorBleedSat = PhotoStudioPostFX.ColorBleedSat;
            dto.HbaoMultiBounce = PhotoStudioPostFX.HbaoMultiBounce;
            dto.ShadowDepth = PhotoStudioPostFX.ShadowDepth;
            dto.BlackCrush = PhotoStudioPostFX.BlackCrush;
            dto.Contrast = PhotoStudioPostFX.Contrast;
            dto.PostExposure = PhotoStudioPostFX.PostExposure;
            dto.Saturation = PhotoStudioPostFX.Saturation;
            dto.Temperature = PhotoStudioPostFX.Temperature;
            dto.SkinWarmGamma = PhotoStudioPostFX.SkinWarmGamma;
            dto.BloomIntensity = PhotoStudioPostFX.BloomIntensity;
            dto.BloomThreshold = PhotoStudioPostFX.BloomThreshold;
            dto.BloomScatter = PhotoStudioPostFX.BloomScatter;
            dto.VignetteIntensity = PhotoStudioPostFX.VignetteIntensity;
            dto.VignetteSmoothness = PhotoStudioPostFX.VignetteSmoothness;
            dto.FilmGrain = PhotoStudioPostFX.FilmGrain;
            dto.UseSplitToning = PhotoStudioPostFX.UseSplitToning;
            dto.ShadowTint = new StudioColorDto(PhotoStudioPostFX.ShadowTint);
            dto.HighlightTint = new StudioColorDto(PhotoStudioPostFX.HighlightTint);
            dto.SplitBalance = PhotoStudioPostFX.SplitBalance;

            dto.FxStyleMode = PhotoStudioFxFilters.StyleMode;
            dto.FxStyleIntensity = PhotoStudioFxFilters.StyleIntensity;
            dto.FxBloomGlow = PhotoStudioFxFilters.BloomGlow;
            dto.FxRedRange = PhotoStudioFxFilters.RedRange;
            dto.FxOfficialGuid = PhotoStudioFxFilters.IsNonDefaultOfficialActive ? PhotoStudioFxFilters.ActiveOfficialFilterGuid : 0UL;
            dto.FxOfficialIntensity = PhotoStudioFxFilters.ActiveOfficialFilterIntensity;
            dto.FxFrameMode = PhotoStudioFxFilters.FrameMode;

            return dto;
        }

        private static void ApplyDto(StudioPresetDto dto)
        {
            PhotoStudioCamera.FovOverride = dto.FovOverride;
            PhotoStudioCamera.TargetFov = Mathf.Clamp(dto.TargetFov, 15f, 95f);
            PhotoStudioCamera.RollDeg = Mathf.Clamp(dto.RollDeg, -90f, 90f);

            PhotoStudioLights.AmbientMultiplier = Mathf.Clamp(dto.AmbientMultiplier, 0f, 1.60f);
            PhotoStudioLights.ToonShadowSoftness = Mathf.Clamp01(dto.ToonShadowSoftness);
            PhotoStudioLights.OutlineWidthScale = Mathf.Clamp(dto.OutlineWidthScale > 0.001f || dto.OutlineColorMode != 0 ? dto.OutlineWidthScale : 1.0f, 0f, 5.0f);
            PhotoStudioLights.OutlineColorMode = Mathf.Clamp(dto.OutlineColorMode, 0, PhotoStudioLights.OutlinePresetColors.Length - 1);
            PhotoStudioLights.OutlineColorStrength = Mathf.Clamp01(dto.OutlineColorStrength > 0.001f || dto.OutlineColorMode != 0 ? dto.OutlineColorStrength : 0.85f);
            PhotoStudioLights.FogEnabled = dto.FogEnabled;
            PhotoStudioLights.FogPresetIdx = Mathf.Clamp(dto.FogPresetIdx, 0, PhotoStudioLights.FogPresetColors.Length - 1);
            if (dto.FogColor != null) PhotoStudioLights.FogColor = dto.FogColor.ToColor();
            PhotoStudioLights.FogDensityPct = Mathf.Clamp(dto.FogDensityPct > 0.01f ? dto.FogDensityPct : 28.0f, 0f, 100f);
            PhotoStudioLights.FogStart = Mathf.Clamp(dto.FogStart > 0.1f ? dto.FogStart : 4.0f, 0.5f, 40f);
            PhotoStudioLights.FogEnd = Mathf.Clamp(dto.FogEnd > 1f ? dto.FogEnd : 28.0f, 5f, 120f);
            PhotoStudioLights.FogBrightness = Mathf.Clamp(dto.FogBrightness > 0.05f ? dto.FogBrightness : 1.0f, 0.20f, 1.60f);
            PhotoStudioLights.MainLightPassWalls = dto.MainLightPassWalls;
            PhotoStudioLights.GoboMode = Mathf.Clamp(dto.GoboMode, 0, 3);
            PhotoStudioLights.GoboSize = Mathf.Clamp(dto.GoboSize > 0.05f ? dto.GoboSize : 1.35f, 0.30f, 4.00f);
            PhotoStudioLights.GoboBlindsCount = Mathf.Clamp(dto.GoboBlindsCount >= 4f ? dto.GoboBlindsCount : 12f, 4f, 64f);
            PhotoStudioLights.GoboOffsetY = Mathf.Clamp(dto.GoboOffsetY, -2.0f, 2.0f);
            PhotoStudioLights.GoboRollDeg = Mathf.Clamp(dto.GoboRollDeg, -90f, 90f);
            if (dto.Lights != null)
            {
                int n = Mathf.Min(dto.Lights.Length, PhotoStudioLights.Slots.Length);
                for (int i = 0; i < n; i++)
                {
                    StudioLightDto ld = dto.Lights[i];
                    if (ld == null) continue;
                    StudioLightSlot s = PhotoStudioLights.Slots[i];
                    s.Enabled = ld.Enabled;
                    s.LightMode = Mathf.Clamp(ld.LightMode, 0, 3);
                    s.FollowCamera = ld.FollowCamera;
                    s.CastShadows = ld.CastShadows;
                    s.ShadowStrength = Mathf.Clamp01(ld.ShadowStrength);
                    s.AngleDeg = Mathf.Clamp(ld.AngleDeg, -180f, 180f);
                    s.HeightOffset = Mathf.Clamp(ld.HeightOffset, -1.2f, 2.0f);
                    s.Distance = Mathf.Clamp(ld.Distance, 0.3f, 8.0f);
                    s.PanX = Mathf.Clamp(ld.PanX, -4.0f, 4.0f);
                    s.PanZ = Mathf.Clamp(ld.PanZ, -4.0f, 4.0f);
                    s.Intensity = Mathf.Clamp(ld.Intensity, 0f, 30f);
                    s.Range = Mathf.Clamp(ld.Range, 1f, 16f);
                    s.SpotAngle = Mathf.Clamp(ld.SpotAngle, 6f, 110f);
                    s.SpotCrispness = Mathf.Clamp(ld.SpotCrispness > 0.01f ? ld.SpotCrispness : 0.78f, 0.15f, 0.96f);
                    if (ld.Color != null) s.Color = ld.Color.ToColor();
                }
            }
            if (dto.RimLights != null)
            {
                PhotoStudioRimLight.ApplyToAllNearby = dto.RimApplyAllNearby;
                int rn = Mathf.Min(dto.RimLights.Length, PhotoStudioRimLight.Slots.Length);
                for (int i = 0; i < rn; i++)
                {
                    StudioRimLightDto rd = dto.RimLights[i];
                    if (rd == null) continue;
                    RimLightSlot rs = PhotoStudioRimLight.Slots[i];
                    rs.Enabled = rd.Enabled;
                    rs.AngleDeg = Mathf.Clamp(rd.AngleDeg, -180f, 180f);
                    rs.ElevationDeg = Mathf.Clamp(rd.ElevationDeg, -75f, 75f);
                    rs.Width = Mathf.Clamp(rd.Width > 0.01f ? rd.Width : 0.46f, 0.05f, 1.0f);
                    rs.Sharpness = Mathf.Clamp(rd.Sharpness > 0.01f ? rd.Sharpness : 0.62f, 0.05f, 0.98f);
                    rs.Coverage = Mathf.Clamp(rd.Coverage > 0.01f ? rd.Coverage : 0.56f, 0.05f, 1.0f);
                    rs.Intensity = Mathf.Clamp(rd.Intensity, 0f, 6f);
                    if (rd.Color != null) rs.Color = rd.Color.ToColor();
                }
            }
            PhotoStudioLights.ResetSessionDiag();

            PhotoStudioPostFX.DofEnabled = dto.DofEnabled;
            PhotoStudioPostFX.DofMode = Mathf.Clamp(dto.DofMode, 0, 1);
            PhotoStudioPostFX.DofAutoTrack = dto.DofAutoTrack;
            PhotoStudioPostFX.DofCharMargin = Mathf.Clamp(dto.DofCharMargin, -0.40f, 2.50f);
            PhotoStudioPostFX.DofFalloff = Mathf.Clamp(dto.DofFalloff, 0.20f, 6.00f);
            PhotoStudioPostFX.DofGaussianRadius = Mathf.Clamp(dto.DofGaussianRadius, 0.50f, 1.50f);
            PhotoStudioPostFX.DofManualFocus = Mathf.Clamp(dto.DofManualFocus, 0.30f, 15.0f);
            PhotoStudioPostFX.DofBokehOffset = Mathf.Clamp(dto.DofBokehOffset, -0.50f, 0.50f);
            PhotoStudioPostFX.DofFocalLength = Mathf.Clamp(dto.DofFocalLength, 20f, 200f);
            PhotoStudioPostFX.DofAperture = Mathf.Clamp(dto.DofAperture, 1.2f, 16.0f);

            PhotoStudioPostFX.Enabled = dto.PostFxEnabled;
            PhotoStudioPostFX.ActiveGradeName = string.IsNullOrEmpty(dto.Name) ? "自定义" : dto.Name;
            PhotoStudioPostFX.UseAces = dto.UseAces;
            PhotoStudioPostFX.HbaoIntensity = Mathf.Clamp(dto.HbaoIntensity, 0f, 2.5f);
            PhotoStudioPostFX.HbaoRadius = Mathf.Clamp(dto.HbaoRadius, 0.15f, 1.50f);
            PhotoStudioPostFX.ColorBleedSat = Mathf.Clamp(dto.ColorBleedSat, 0f, 3.0f);
            PhotoStudioPostFX.HbaoMultiBounce = dto.HbaoMultiBounce;
            PhotoStudioPostFX.ShadowDepth = Mathf.Clamp(dto.ShadowDepth, -0.75f, 0.40f);
            PhotoStudioPostFX.BlackCrush = Mathf.Clamp(dto.BlackCrush, -0.08f, 0.08f);
            PhotoStudioPostFX.Contrast = Mathf.Clamp(dto.Contrast, -30f, 55f);
            PhotoStudioPostFX.PostExposure = Mathf.Clamp(dto.PostExposure, -1.5f, 1.5f);
            PhotoStudioPostFX.Saturation = Mathf.Clamp(dto.Saturation, -60f, 60f);
            PhotoStudioPostFX.Temperature = Mathf.Clamp(dto.Temperature, -60f, 60f);
            PhotoStudioPostFX.SkinWarmGamma = Mathf.Clamp(dto.SkinWarmGamma, 0f, 0.25f);
            PhotoStudioPostFX.BloomIntensity = Mathf.Clamp(dto.BloomIntensity, 0f, 4.0f);
            PhotoStudioPostFX.BloomThreshold = Mathf.Clamp(dto.BloomThreshold, 0.25f, 1.40f);
            PhotoStudioPostFX.BloomScatter = Mathf.Clamp(dto.BloomScatter, 0.35f, 0.95f);
            PhotoStudioPostFX.VignetteIntensity = Mathf.Clamp(dto.VignetteIntensity, 0f, 0.80f);
            PhotoStudioPostFX.VignetteSmoothness = Mathf.Clamp(dto.VignetteSmoothness, 0.20f, 0.95f);
            PhotoStudioPostFX.FilmGrain = Mathf.Clamp(dto.FilmGrain, 0f, 0.50f);
            PhotoStudioPostFX.UseSplitToning = dto.UseSplitToning;
            if (dto.ShadowTint != null) PhotoStudioPostFX.ShadowTint = dto.ShadowTint.ToColor();
            if (dto.HighlightTint != null) PhotoStudioPostFX.HighlightTint = dto.HighlightTint.ToColor();
            PhotoStudioPostFX.SplitBalance = Mathf.Clamp(dto.SplitBalance, -80f, 80f);

            PhotoStudioFxFilters.StyleMode = Mathf.Clamp(dto.FxStyleMode, 0, PhotoStudioFxFilters.MaxStyleMode);
            PhotoStudioFxFilters.StyleIntensity = Mathf.Clamp01(dto.FxStyleIntensity > 0.001f || dto.FxStyleMode != 0 ? dto.FxStyleIntensity : 0.90f);
            PhotoStudioFxFilters.BloomGlow = Mathf.Clamp(dto.FxBloomGlow > 0.001f || dto.FxStyleMode != 0 ? dto.FxBloomGlow : 1.00f, 0f, 2.0f);
            PhotoStudioFxFilters.RedRange = Mathf.Clamp01(dto.FxRedRange > 0.001f || dto.FxStyleMode == 8 ? dto.FxRedRange : 0.60f);
            if (dto.FxStyleMode == 0 && dto.FxOfficialGuid != 0UL)
                PhotoStudioFxFilters.SetOfficialFilter(PhotoStudioPlugin.BoundPhotoUi, dto.FxOfficialGuid, dto.FxOfficialIntensity > 0.01f ? dto.FxOfficialIntensity : 1.0f);
            else if (PhotoStudioPlugin.BoundPhotoUi != null)
                PhotoStudioFxFilters.SetOfficialFilter(PhotoStudioPlugin.BoundPhotoUi, PhotoStudioFxFilters.DefaultOfficialGuid, 1.0f);
            PhotoStudioFxFilters.FrameMode = Mathf.Clamp(dto.FxFrameMode, 0, PhotoStudioFxFilters.MaxFrameMode);

            if (dto.DofEnabled) PhotoStudioPlugin.DisableOfficialDoFIfNeeded();
        }

        private static string SanitizeFileName(string name)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char ch = name[i];
                bool bad = false;
                for (int j = 0; j < invalid.Length; j++)
                {
                    if (ch == invalid[j]) { bad = true; break; }
                }
                sb.Append(bad ? '_' : ch);
            }
            string res = sb.ToString().Trim();
            return string.IsNullOrEmpty(res) ? "preset" : res;
        }

        public static void SetNotice(string msg)
        {
            LastNotice = msg;
            NoticeUntil = Time.unscaledTime + 3.5f;
        }
    }
}
