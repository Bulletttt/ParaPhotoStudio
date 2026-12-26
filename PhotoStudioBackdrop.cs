// PhotoStudioBackdrop.cs —— v1.2.0 影棚纯色幕布 + 真 3D 景深图片幕布 + 出镜人物筛选引擎
// 核心机制：
// 1) 纯色幕布：备份主相机 clearFlags / backgroundColor / cullingMask，切换为仅渲染角色层 + 纯色无缝背景，
//    退出或关闭 100% 无痕还原，永不与室内墙体穿模；
// 2) 图片幕布（虚拟 LED 摄影棚）：在角色隔离层中放置写入真实 3D 深度缓冲（Opaque + DepthOnly）的无光照幕布面片，
//    动态位于出镜角色身后可调 3D 距离处，天然支持真 GPU 景深（背景虚化 & 电影散景 Bokeh）、风格滤镜、电影调色与 4K/6K 超清快门，
//    并支持「跟随镜头」与「固定在 3D 空间（真视差）」双模式 + Windows 原生选图 + 低显存缩略图库；
// 3) 出镜人物筛选：安全记录并关闭被隐藏 NPC 的 Renderer.enabled，退出拍照自动全员恢复。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Rendering;

namespace ParaPhotoStudio
{
    public sealed class CastMemberInfo
    {
        public ulong Guid;
        public string Name;
        public float Distance;
        public bool Hidden;
    }

    public sealed class BackdropImageEntry
    {
        public string FilePath;
        public string DisplayName;
        public Texture2D Thumb;
    }

    public static class PhotoStudioBackdrop
    {
        // 0 = 原场景, 1 = 纯色幕布, 2 = 图片幕布
        public static int BackdropMode = 0;
        public static bool BackdropEnabled = false;
        public static int ActivePresetIdx = 0;
        public static int ActiveCustomIdx = -1;
        public static Color BackdropColor = new Color(0.96f, 0.965f, 0.975f, 1f);
        public static float Hue = 0.60f;
        public static float Sat = 0.02f;
        public static float Val = 0.97f;

        // ==================== 图片幕布参数与图库 ====================
        public static string ActiveImagePath = "";
        public static float ImageDepthDistance = 5.0f;   // 0.5 ~ 25.0m（角色背后真实 3D 距离，直接驱动真景深虚化程度）
        public static float ImageZoom = 1.00f;           // 0.50 ~ 2.50
        public static float ImagePanX = 0.00f;           // -0.60 ~ +0.60
        public static float ImagePanY = 0.00f;           // -0.60 ~ +0.60
        public static float ImageBrightness = 1.00f;     // 0.20 ~ 1.80
        public static bool ImageFlipX = false;
        public static bool ImageFollowCamera = true;     // true = 跟随镜头, false = 固定在 3D 空间（真视差）
        public static string ImageNotice = "";
        public static float ImageNoticeUntil = 0f;

        public static readonly List<BackdropImageEntry> ImageLibrary = new List<BackdropImageEntry>();
        private static bool _imageLibLoaded = false;

        private static GameObject _imgGo = null;
        private static MeshFilter _imgMf = null;
        private static MeshRenderer _imgMr = null;
        private static Mesh _imgMesh = null;
        private static Material _imgMat = null;
        private static Texture2D _imgTex = null;
        private static string _imgTexPath = "";
        private static bool _meshUvFlipped = false;
        private static bool _beginCamHooked = false;

        // 固定空间（视差）模式的 3D 锚点快照
        private static bool _hasWorldAnchor = false;
        private static Vector3 _anchorCenter = Vector3.zero;
        private static Quaternion _anchorRot = Quaternion.identity;
        private static Vector3 _anchorFwd = Vector3.forward;
        private static Vector3 _anchorRight = Vector3.right;
        private static Vector3 _anchorUp = Vector3.up;
        private static float _anchorFrustumW = 6f;
        private static float _anchorFrustumH = 3.4f;
        private static float _anchorDepthRef = 5f;

        public static string BackdropsDirectory
        {
            get { return Path.Combine(Path.Combine(Paths.PluginPath, "ParaPhotoStudio.data"), "backdrops"); }
        }

        public static bool HasLoadedImage
        {
            get { return _imgTex != null && !string.IsNullOrEmpty(ActiveImagePath); }
        }

        // 用户自定义收藏纯色板（持久化到 ParaPhotoStudio.data\backdrop_colors.json，上限 18 色）
        public static readonly List<Color> CustomColors = new List<Color>();
        private static bool _customLoaded = false;

        private static string CustomColorsPath
        {
            get { return Path.Combine(Path.Combine(Paths.PluginPath, "ParaPhotoStudio.data"), "backdrop_colors.json"); }
        }

        public static void EnsureCustomColorsLoaded()
        {
            if (_customLoaded) return;
            _customLoaded = true;
            CustomColors.Clear();
            try
            {
                string path = CustomColorsPath;
                if (!File.Exists(path)) return;
                string raw = File.ReadAllText(path, Encoding.UTF8);
                List<string> hexList = JsonConvert.DeserializeObject<List<string>>(raw);
                if (hexList == null) return;
                for (int i = 0; i < hexList.Count && CustomColors.Count < 18; i++)
                {
                    Color col;
                    if (TryParseHexColor(hexList[i], out col))
                        CustomColors.Add(col);
                }
            }
            catch { }
        }

        private static void SaveCustomColors()
        {
            try
            {
                string path = CustomColorsPath;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                List<string> hexList = new List<string>(CustomColors.Count);
                for (int i = 0; i < CustomColors.Count; i++)
                {
                    Color32 c32 = (Color32)CustomColors[i];
                    hexList.Add("#" + c32.r.ToString("X2", CultureInfo.InvariantCulture)
                        + c32.g.ToString("X2", CultureInfo.InvariantCulture)
                        + c32.b.ToString("X2", CultureInfo.InvariantCulture));
                }
                File.WriteAllText(path, JsonConvert.SerializeObject(hexList, Formatting.Indented), Encoding.UTF8);
            }
            catch { }
        }

        public static bool AddCurrentToCustomColors()
        {
            EnsureCustomColorsLoaded();
            Color32 cur = (Color32)BackdropColor;
            for (int i = 0; i < CustomColors.Count; i++)
            {
                Color32 ex = (Color32)CustomColors[i];
                if (ex.r == cur.r && ex.g == cur.g && ex.b == cur.b)
                {
                    ActivePresetIdx = -1;
                    ActiveCustomIdx = i;
                    return false;
                }
            }
            if (CustomColors.Count >= 18) CustomColors.RemoveAt(0);
            CustomColors.Add(new Color(cur.r / 255f, cur.g / 255f, cur.b / 255f, 1f));
            ActivePresetIdx = -1;
            ActiveCustomIdx = CustomColors.Count - 1;
            SaveCustomColors();
            return true;
        }

        public static void ApplyCustomColor(int idx)
        {
            EnsureCustomColorsLoaded();
            if (idx < 0 || idx >= CustomColors.Count) return;
            ActivePresetIdx = -1;
            ActiveCustomIdx = idx;
            BackdropColor = CustomColors[idx];
            float h, s, v;
            Color.RGBToHSV(BackdropColor, out h, out s, out v);
            if (s > 0.001f) Hue = h;
            Sat = s;
            Val = v;
            SetBackdropMode(1);
        }

        public static void RemoveCustomColor(int idx)
        {
            EnsureCustomColorsLoaded();
            if (idx < 0 || idx >= CustomColors.Count) return;
            CustomColors.RemoveAt(idx);
            if (ActiveCustomIdx == idx) ActiveCustomIdx = -1;
            else if (ActiveCustomIdx > idx) ActiveCustomIdx--;
            SaveCustomColors();
        }

        public static bool TryParseHexColor(string text, out Color col)
        {
            col = Color.white;
            if (string.IsNullOrEmpty(text)) return false;
            string s = text.Trim();
            if (s.StartsWith("#", StringComparison.Ordinal)) s = s.Substring(1);
            if (s.Length != 6) return false;
            int r, g, b;
            if (!int.TryParse(s.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)) return false;
            if (!int.TryParse(s.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)) return false;
            if (!int.TryParse(s.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b)) return false;
            col = new Color(r / 255f, g / 255f, b / 255f, 1f);
            return true;
        }

        public static void SetColorFromRgb(int r, int g, int b)
        {
            r = Mathf.Clamp(r, 0, 255);
            g = Mathf.Clamp(g, 0, 255);
            b = Mathf.Clamp(b, 0, 255);
            BackdropColor = new Color(r / 255f, g / 255f, b / 255f, 1f);
            float h, s, v;
            Color.RGBToHSV(BackdropColor, out h, out s, out v);
            if (s > 0.001f) Hue = h;
            Sat = s;
            Val = v;
            ActivePresetIdx = -1;
            ActiveCustomIdx = -1;
        }

        public static bool TrySetColorFromHex(string hex)
        {
            Color col;
            if (!TryParseHexColor(hex, out col)) return false;
            Color32 c32 = (Color32)col;
            SetColorFromRgb(c32.r, c32.g, c32.b);
            return true;
        }

        // 9 款百搭影棚纯色预设（对应 i18n: bg_p0 .. bg_p8）
        public static readonly Color[] PresetColors = new Color[]
        {
            new Color(0.960f, 0.965f, 0.975f, 1f), // 0 纯白
            new Color(0.937f, 0.902f, 0.847f, 1f), // 1 暖米
            new Color(0.776f, 0.800f, 0.831f, 1f), // 2 浅灰
            new Color(0.149f, 0.165f, 0.196f, 1f), // 3 炭灰
            new Color(0.043f, 0.051f, 0.071f, 1f), // 4 纯黑
            new Color(0.875f, 0.769f, 0.784f, 1f), // 5 柔粉
            new Color(0.722f, 0.784f, 0.847f, 1f), // 6 雾蓝
            new Color(0.137f, 0.220f, 0.192f, 1f), // 7 墨绿
            new Color(0.000f, 0.694f, 0.251f, 1f)  // 8 绿幕
        };

        // 临时供透明抠图快门接管的隔离层模式
        internal static bool TempCutoutIsolationActive = false;
        internal static Color TempCutoutBgColor = Color.black;

        private static Camera _savedCam = null;
        private static CameraClearFlags _origClearFlags = CameraClearFlags.Skybox;
        private static Color _origBgColor = Color.black;
        private static int _origCullingMask = -1;
        private static bool _camOverridden = false;

        // 临时修改到角色层的子对象原层记录（退出/关闭 100% 恢复）
        private static readonly Dictionary<int, LayerBackup> SavedLayers = new Dictionary<int, LayerBackup>();
        private sealed class LayerBackup
        {
            public GameObject Go;
            public int OrigLayer;
        }

        // 出镜人物隐藏管理
        private static readonly HashSet<ulong> HiddenChars = new HashSet<ulong>();
        private static readonly Dictionary<int, RendererHideBackup> HiddenRenderers = new Dictionary<int, RendererHideBackup>();
        private sealed class RendererHideBackup
        {
            public Renderer Rend;
            public ulong CharGuid;
            public bool OrigEnabled;
        }

        public static int HiddenCount { get { return HiddenChars.Count; } }

        public static bool IsCharHidden(ulong guid)
        {
            return guid != 0UL && HiddenChars.Contains(guid);
        }

        public static void SetImageNotice(string msg)
        {
            ImageNotice = msg ?? "";
            ImageNoticeUntil = Time.unscaledTime + 3.2f;
        }

        public static void SetBackdropMode(int mode)
        {
            mode = Mathf.Clamp(mode, 0, 2);
            BackdropMode = mode;
            BackdropEnabled = (mode != 0);
            if (mode == 2)
            {
                EnsureImageLibraryLoaded();
                if (!HasLoadedImage && ImageLibrary.Count > 0)
                    SelectBackdropImage(ImageLibrary[0].FilePath);
            }
            if (mode != 2)
                HideImageBackdropQuad();
            if (mode == 0 && !TempCutoutIsolationActive)
                RestoreCameraAndLayers();
        }

        public static void ApplyPreset(int idx)
        {
            if (idx < 0 || idx >= PresetColors.Length) return;
            ActivePresetIdx = idx;
            ActiveCustomIdx = -1;
            BackdropColor = PresetColors[idx];
            float h, s, v;
            Color.RGBToHSV(BackdropColor, out h, out s, out v);
            if (s > 0.001f) Hue = h;
            Sat = s;
            Val = v;
            SetBackdropMode(1);
        }

        public static void SetColorFromHsv(float h, float s, float v)
        {
            Hue = Mathf.Repeat(h, 1f);
            Sat = Mathf.Clamp01(s);
            Val = Mathf.Clamp01(v);
            BackdropColor = Color.HSVToRGB(Hue, Sat, Val);
            BackdropColor.a = 1f;
            ActivePresetIdx = -1;
            ActiveCustomIdx = -1;
        }

        public static void SetBackdropEnabled(bool on)
        {
            if (on) SetBackdropMode(BackdropMode == 2 ? 2 : 1);
            else SetBackdropMode(0);
        }

        public static void ResetImageTransform()
        {
            ImageDepthDistance = 5.0f;
            ImageZoom = 1.00f;
            ImagePanX = 0.00f;
            ImagePanY = 0.00f;
            ImageBrightness = 1.00f;
            ImageFlipX = false;
            if (!ImageFollowCamera)
                SnapWorldAnchorToCamera(PhotoStudioPlugin.GetActiveCamera());
        }

        public static void SetImageFollowCamera(bool follow, Camera cam)
        {
            if (ImageFollowCamera == follow) return;
            ImageFollowCamera = follow;
            if (!follow)
                SnapWorldAnchorToCamera(cam);
        }

        public static void SnapWorldAnchorToCamera(Camera cam)
        {
            if (cam == null) return;
            float charBackZ = ComputeVisibleCharactersBackZ(cam);
            float maxDist = Mathf.Max(2.0f, cam.farClipPlane * 0.88f);
            float quadDist = Mathf.Clamp(charBackZ + Mathf.Clamp(ImageDepthDistance, 0.45f, 30f), charBackZ + 0.45f, maxDist);
            float frustumH = 2f * quadDist * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            float aspect = cam.aspect > 0.2f ? cam.aspect : (Screen.width / Mathf.Max(1f, (float)Screen.height));
            float frustumW = frustumH * aspect;

            Transform ct = cam.transform;
            _anchorCenter = ct.position + ct.forward * quadDist;
            _anchorRot = ct.rotation;
            _anchorFwd = ct.forward;
            _anchorRight = ct.right;
            _anchorUp = ct.up;
            _anchorFrustumW = frustumW;
            _anchorFrustumH = frustumH;
            _anchorDepthRef = ImageDepthDistance;
            _hasWorldAnchor = true;
        }

        public static void ResetSession()
        {
            RestoreAll();
            BackdropMode = 0;
            BackdropEnabled = false;
            ActivePresetIdx = 0;
            ActiveCustomIdx = -1;
            BackdropColor = PresetColors[0];
            Color.RGBToHSV(BackdropColor, out Hue, out Sat, out Val);
            TempCutoutIsolationActive = false;
        }

        // ==================== Windows 原生选图 + 低显存缩略图库 ====================

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OpenFileNameW
        {
            public int lStructSize;
            public IntPtr hwndOwner;
            public IntPtr hInstance;
            public string lpstrFilter;
            public string lpstrCustomFilter;
            public int nMaxCustFilter;
            public int nFilterIndex;
            public string lpstrFile;
            public int nMaxFile;
            public string lpstrFileTitle;
            public int nMaxFileTitle;
            public string lpstrInitialDir;
            public string lpstrTitle;
            public int Flags;
            public short nFileOffset;
            public short nFileExtension;
            public string lpstrDefExt;
            public IntPtr lCustData;
            public IntPtr lpfnHook;
            public string lpTemplateName;
            public IntPtr pvReserved;
            public int dwReserved;
            public int FlagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetOpenFileNameW(ref OpenFileNameW ofn);

        [DllImport("user32.dll")]
        private static extern IntPtr GetActiveWindow();

        public static bool PickAndImportBackdropImage()
        {
            try
            {
                string dir = BackdropsDirectory;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                OpenFileNameW ofn = new OpenFileNameW();
                ofn.lStructSize = Marshal.SizeOf(typeof(OpenFileNameW));
                try { ofn.hwndOwner = GetActiveWindow(); } catch { ofn.hwndOwner = IntPtr.Zero; }
                ofn.lpstrFilter = "Image Files (*.png;*.jpg;*.jpeg)\0*.png;*.jpg;*.jpeg\0All Files (*.*)\0*.*\0\0";
                ofn.lpstrFile = new string('\0', 1024);
                ofn.nMaxFile = 1024;
                ofn.lpstrTitle = PhotoStudioI18n.T("bg_img_dialog_title");
                // OFN_EXPLORER | OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR
                ofn.Flags = 0x00080000 | 0x00001000 | 0x00000800 | 0x00000008;

                if (!GetOpenFileNameW(ref ofn)) return false;

                string chosen = ofn.lpstrFile;
                if (string.IsNullOrEmpty(chosen)) return false;
                int nul = chosen.IndexOf('\0');
                if (nul >= 0) chosen = chosen.Substring(0, nul);
                chosen = chosen.Trim();
                if (string.IsNullOrEmpty(chosen) || !File.Exists(chosen)) return false;

                // 若已在图库目录则直接选中，否则自动复制一份进图库方便以后一键复用
                string fullChosen = Path.GetFullPath(chosen);
                string fullDir = Path.GetFullPath(dir);
                string targetPath = fullChosen;
                if (!fullChosen.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase))
                {
                    string baseName = Path.GetFileNameWithoutExtension(fullChosen);
                    string ext = Path.GetExtension(fullChosen);
                    if (string.IsNullOrEmpty(ext)) ext = ".png";
                    targetPath = Path.Combine(dir, baseName + ext);
                    if (File.Exists(targetPath))
                    {
                        FileInfo fiSrc = new FileInfo(fullChosen);
                        FileInfo fiDst = new FileInfo(targetPath);
                        if (fiSrc.Length != fiDst.Length)
                        {
                            int n = 2;
                            while (File.Exists(Path.Combine(dir, baseName + "_" + n + ext))) n++;
                            targetPath = Path.Combine(dir, baseName + "_" + n + ext);
                            File.Copy(fullChosen, targetPath, false);
                        }
                    }
                    else
                    {
                        File.Copy(fullChosen, targetPath, false);
                    }
                }

                RefreshImageLibrary();
                if (SelectBackdropImage(targetPath))
                {
                    SetBackdropMode(2);
                    SetImageNotice(PhotoStudioI18n.T("bg_img_imported"));
                    return true;
                }
                SetImageNotice(PhotoStudioI18n.T("bg_img_load_fail"));
                return false;
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Backdrop] PickAndImport err: " + ex.Message);
                SetImageNotice(PhotoStudioI18n.T("bg_img_load_fail"));
                return false;
            }
        }

        public static void EnsureImageLibraryLoaded()
        {
            if (!_imageLibLoaded) RefreshImageLibrary();
        }

        public static void RefreshImageLibrary()
        {
            DisposeLibraryThumbs();
            _imageLibLoaded = true;
            try
            {
                string dir = BackdropsDirectory;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string[] files = Directory.GetFiles(dir);
                List<FileInfo> imgs = new List<FileInfo>();
                for (int i = 0; i < files.Length; i++)
                {
                    string ext = (Path.GetExtension(files[i]) ?? "").ToLowerInvariant();
                    if (ext == ".png" || ext == ".jpg" || ext == ".jpeg")
                        imgs.Add(new FileInfo(files[i]));
                }
                imgs.Sort(delegate(FileInfo a, FileInfo b) { return b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc); });

                int limit = Mathf.Min(imgs.Count, 36);
                for (int i = 0; i < limit; i++)
                {
                    string fp = imgs[i].FullName;
                    Texture2D thumb = BuildThumbnailFromFile(fp, 160, 96);
                    ImageLibrary.Add(new BackdropImageEntry
                    {
                        FilePath = fp,
                        DisplayName = Path.GetFileNameWithoutExtension(fp),
                        Thumb = thumb
                    });
                }
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Backdrop] RefreshImageLibrary err: " + ex.Message);
            }
        }

        private static Texture2D BuildThumbnailFromFile(string path, int tw, int th)
        {
            Texture2D src = null;
            RenderTexture rt = null;
            RenderTexture prev = RenderTexture.active;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes == null || bytes.Length < 16) return null;
                src = new Texture2D(2, 2, TextureFormat.RGBA32, false, false);
                if (!ImageConversion.LoadImage(src, bytes, false))
                {
                    UnityEngine.Object.Destroy(src);
                    return null;
                }

                // 居中裁切 Cover 到 160x96，避免 4K 大图常驻显存
                float srcAsp = src.width / Mathf.Max(1f, (float)src.height);
                float dstAsp = tw / Mathf.Max(1f, (float)th);
                Vector2 scale = Vector2.one;
                Vector2 offset = Vector2.zero;
                if (srcAsp > dstAsp)
                {
                    scale.x = dstAsp / srcAsp;
                    offset.x = (1f - scale.x) * 0.5f;
                }
                else
                {
                    scale.y = srcAsp / dstAsp;
                    offset.y = (1f - scale.y) * 0.5f;
                }

                rt = RenderTexture.GetTemporary(tw, th, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                Graphics.Blit(src, rt, scale, offset);
                RenderTexture.active = rt;

                Texture2D thumb = new Texture2D(tw, th, TextureFormat.RGB24, false, false);
                thumb.wrapMode = TextureWrapMode.Clamp;
                thumb.filterMode = FilterMode.Bilinear;
                thumb.ReadPixels(new Rect(0f, 0f, tw, th), 0, 0, false);
                thumb.Apply(false, true);
                return thumb;
            }
            catch
            {
                return null;
            }
            finally
            {
                RenderTexture.active = prev;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                if (src != null) { try { UnityEngine.Object.Destroy(src); } catch { } }
            }
        }

        public static bool SelectBackdropImage(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            if (_imgTex != null && string.Equals(_imgTexPath, path, StringComparison.OrdinalIgnoreCase))
            {
                ActiveImagePath = path;
                SetBackdropMode(2);
                return true;
            }
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes == null || bytes.Length < 16) return false;
                Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, false);
                if (!ImageConversion.LoadImage(tex, bytes, false))
                {
                    UnityEngine.Object.Destroy(tex);
                    return false;
                }
                tex.name = "__PPS_BackdropImg";
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Bilinear;
                tex.anisoLevel = 8;

                if (_imgTex != null) { try { UnityEngine.Object.Destroy(_imgTex); } catch { } }
                _imgTex = tex;
                _imgTexPath = path;
                ActiveImagePath = path;
                BackdropMode = 2;
                BackdropEnabled = true;

                if (_imgMat != null)
                {
                    _imgMat.SetTexture("_BaseMap", _imgTex);
                    if (_imgMat.HasProperty("_MainTex")) _imgMat.SetTexture("_MainTex", _imgTex);
                }
                if (!ImageFollowCamera && !_hasWorldAnchor)
                    SnapWorldAnchorToCamera(PhotoStudioPlugin.GetActiveCamera());

                return true;
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Backdrop] SelectBackdropImage err: " + ex.Message);
                return false;
            }
        }

        public static void DeleteLibraryImage(int idx)
        {
            if (idx < 0 || idx >= ImageLibrary.Count) return;
            BackdropImageEntry ent = ImageLibrary[idx];
            if (ent == null) return;
            try
            {
                bool wasActive = string.Equals(ActiveImagePath, ent.FilePath, StringComparison.OrdinalIgnoreCase);
                if (File.Exists(ent.FilePath)) File.Delete(ent.FilePath);
                if (ent.Thumb != null) { try { UnityEngine.Object.Destroy(ent.Thumb); } catch { } }
                ImageLibrary.RemoveAt(idx);
                if (wasActive)
                {
                    if (_imgTex != null) { try { UnityEngine.Object.Destroy(_imgTex); } catch { } _imgTex = null; }
                    _imgTexPath = "";
                    ActiveImagePath = "";
                    if (ImageLibrary.Count > 0) SelectBackdropImage(ImageLibrary[0].FilePath);
                    else HideImageBackdropQuad();
                }
            }
            catch { }
        }

        private static void DisposeLibraryThumbs()
        {
            for (int i = 0; i < ImageLibrary.Count; i++)
            {
                if (ImageLibrary[i] != null && ImageLibrary[i].Thumb != null)
                {
                    try { UnityEngine.Object.Destroy(ImageLibrary[i].Thumb); } catch { }
                    ImageLibrary[i].Thumb = null;
                }
            }
            ImageLibrary.Clear();
        }

        // ==================== 真 3D 深度幕布面片（支持真 GPU 景深 + 滤镜 + 4K/6K 快门） ====================

        private static bool EnsureImageBackdropObject(int charLayer)
        {
            if (_imgMat == null)
            {
                Shader sh = Shader.Find("Universal Render Pipeline/Unlit");
                if (sh == null) sh = Shader.Find("Unlit/Texture");
                if (sh == null) sh = Shader.Find("Sprites/Default");
                if (sh == null) return false;

                Material m = new Material(sh);
                m.name = "__PPS_ImageBackdropMat";
                // 保持 Opaque + ZWrite On + DepthOnly 开启，使 URP 景深通道准确获取幕布真实 3D 深度！
                if (m.HasProperty("_Surface")) m.SetFloat("_Surface", 0f);
                if (m.HasProperty("_ZWrite")) m.SetFloat("_ZWrite", 1f);
                if (m.HasProperty("_Cull")) m.SetFloat("_Cull", (float)CullMode.Off);
                m.SetOverrideTag("RenderType", "Opaque");
                m.renderQueue = 2000;
                try
                {
                    if (m.FindPass("DepthOnly") >= 0) m.SetShaderPassEnabled("DepthOnly", true);
                    if (m.FindPass("DepthNormals") >= 0) m.SetShaderPassEnabled("DepthNormals", true);
                }
                catch { }
                _imgMat = m;
            }

            if (_imgGo == null)
            {
                _imgGo = new GameObject("__PPS_ImageBackdropQuad");
                _imgGo.layer = charLayer;
                _imgMf = _imgGo.AddComponent<MeshFilter>();
                _imgMr = _imgGo.AddComponent<MeshRenderer>();
                _imgMr.shadowCastingMode = ShadowCastingMode.Off;
                _imgMr.receiveShadows = false;
                _imgMr.lightProbeUsage = LightProbeUsage.Off;
                _imgMr.reflectionProbeUsage = ReflectionProbeUsage.Off;

                _imgMesh = new Mesh();
                _imgMesh.name = "__PPS_ImageBackdropMesh";
                _imgMesh.vertices = new Vector3[]
                {
                    new Vector3(-0.5f, -0.5f, 0f),
                    new Vector3( 0.5f, -0.5f, 0f),
                    new Vector3( 0.5f,  0.5f, 0f),
                    new Vector3(-0.5f,  0.5f, 0f)
                };
                _imgMesh.normals = new Vector3[] { -Vector3.forward, -Vector3.forward, -Vector3.forward, -Vector3.forward };
                _imgMesh.uv = BuildBackdropUvs(ImageFlipX);
                _meshUvFlipped = ImageFlipX;
                _imgMesh.triangles = new int[] { 0, 2, 1, 0, 3, 2 };
                _imgMesh.RecalculateBounds();
                _imgMf.sharedMesh = _imgMesh;
                _imgMr.sharedMaterial = _imgMat;
            }

            if (_imgGo.layer != charLayer) _imgGo.layer = charLayer;
            if (!_beginCamHooked)
            {
                RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
                _beginCamHooked = true;
            }
            return _imgGo != null && _imgMr != null && _imgMat != null;
        }

        private static void HideImageBackdropQuad()
        {
            if (_imgMr != null) _imgMr.enabled = false;
        }

        private static void DestroyImageBackdropObject()
        {
            if (_beginCamHooked)
            {
                try { RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering; } catch { }
                _beginCamHooked = false;
            }
            if (_imgMesh != null) { try { UnityEngine.Object.Destroy(_imgMesh); } catch { } _imgMesh = null; }
            if (_imgGo != null) { try { UnityEngine.Object.Destroy(_imgGo); } catch { } _imgGo = null; }
            if (_imgMat != null) { try { UnityEngine.Object.Destroy(_imgMat); } catch { } _imgMat = null; }
            _imgMf = null;
            _imgMr = null;
            _meshUvFlipped = false;
            _hasWorldAnchor = false;
        }

        private static Vector2[] BuildBackdropUvs(bool flipX)
        {
            if (flipX)
            {
                return new Vector2[]
                {
                    new Vector2(1f, 0f),
                    new Vector2(0f, 0f),
                    new Vector2(0f, 1f),
                    new Vector2(1f, 1f)
                };
            }
            return new Vector2[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 1f),
                new Vector2(0f, 1f)
            };
        }

        private static void OnBeginCameraRendering(ScriptableRenderContext ctx, Camera cam)
        {
            if (BackdropMode != 2 || TempCutoutIsolationActive || _imgGo == null || _imgMr == null || _imgTex == null) return;
            if (cam == null || _savedCam == null || cam != _savedCam) return;
            try { UpdateImageBackdropTransform(cam); } catch { }
        }

        private static float ComputeVisibleCharactersBackZ(Camera cam)
        {
            float maxBackZ = 1.6f;
            if (cam == null) return maxBackZ;
            Vector3 cPos = cam.transform.position;
            Vector3 cFwd = cam.transform.forward;
            bool found = false;

            CharacterManager cm = CharacterManager.Instance;
            if (cm != null && cm.PhotoModeDuplicatedCharacterVisuals != null)
            {
                foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
                {
                    if (HiddenChars.Contains(kv.Key)) continue;
                    CharacterVisual vis = kv.Value;
                    if (vis == null || !vis.gameObject.activeInHierarchy) continue;
                    Vector3 vp = vis.transform.position + Vector3.up * 1.0f;
                    if ((vp - cPos).sqrMagnitude > 14f * 14f) continue;
                    float z = Vector3.Dot(vp - cPos, cFwd);
                    if (z > 0.15f)
                    {
                        float back = z + 0.50f;
                        if (!found || back > maxBackZ)
                        {
                            maxBackZ = back;
                            found = true;
                        }
                    }
                }
            }
            return maxBackZ;
        }

        private static void UpdateImageBackdropTransform(Camera cam)
        {
            if (_imgGo == null || _imgMr == null || _imgMat == null || _imgTex == null || cam == null) return;

            float br = Mathf.Clamp(ImageBrightness, 0.20f, 1.80f);
            Color tint = new Color(br, br, br, 1f);
            if (_imgMesh != null && _meshUvFlipped != ImageFlipX)
            {
                _imgMesh.uv = BuildBackdropUvs(ImageFlipX);
                _meshUvFlipped = ImageFlipX;
            }
            _imgMat.SetTexture("_BaseMap", _imgTex);
            if (_imgMat.HasProperty("_MainTex")) _imgMat.SetTexture("_MainTex", _imgTex);
            _imgMat.SetColor("_BaseColor", tint);
            if (_imgMat.HasProperty("_Color")) _imgMat.SetColor("_Color", tint);

            float imgAspect = _imgTex.width / Mathf.Max(1f, (float)_imgTex.height);
            float zoom = Mathf.Clamp(ImageZoom, 0.50f, 2.50f);
            float panX = Mathf.Clamp(ImagePanX, -0.60f, 0.60f);
            float panY = Mathf.Clamp(ImagePanY, -0.60f, 0.60f);

            if (ImageFollowCamera || !_hasWorldAnchor)
            {
                float charBackZ = ComputeVisibleCharactersBackZ(cam);
                float maxDist = Mathf.Max(2.0f, cam.farClipPlane * 0.88f);
                float quadDist = Mathf.Clamp(charBackZ + Mathf.Clamp(ImageDepthDistance, 0.45f, 30f), charBackZ + 0.45f, maxDist);

                float aspect = cam.aspect > 0.2f ? cam.aspect : (Screen.width / Mathf.Max(1f, (float)Screen.height));
                float frustumH = 2f * quadDist * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
                float frustumW = frustumH * aspect;

                float coverW, coverH;
                if (imgAspect >= aspect)
                {
                    coverH = frustumH;
                    coverW = frustumH * imgAspect;
                }
                else
                {
                    coverW = frustumW;
                    coverH = frustumW / imgAspect;
                }

                float quadW = coverW * zoom;
                float quadH = coverH * zoom;

                Transform ct = cam.transform;
                Vector3 center = ct.position + ct.forward * quadDist + ct.right * (panX * frustumW) + ct.up * (panY * frustumH);
                Transform gt = _imgGo.transform;
                gt.position = center;
                gt.rotation = ct.rotation;
                gt.localScale = new Vector3(quadW, quadH, 1f);
            }
            else
            {
                // 固定在 3D 空间模式（真视差）：保持锁定的朝向与基准画幅，仅响应用户微调的景深距离、平移、缩放与翻转
                float baseAspect = _anchorFrustumW / Mathf.Max(0.001f, _anchorFrustumH);
                float coverW, coverH;
                if (imgAspect >= baseAspect)
                {
                    coverH = _anchorFrustumH;
                    coverW = _anchorFrustumH * imgAspect;
                }
                else
                {
                    coverW = _anchorFrustumW;
                    coverH = _anchorFrustumW / imgAspect;
                }

                float depthDelta = ImageDepthDistance - _anchorDepthRef;
                float quadW = coverW * zoom;
                float quadH = coverH * zoom;

                Vector3 center = _anchorCenter + _anchorFwd * depthDelta
                    + _anchorRight * (panX * _anchorFrustumW)
                    + _anchorUp * (panY * _anchorFrustumH);

                Transform gt = _imgGo.transform;
                gt.position = center;
                gt.rotation = _anchorRot;
                gt.localScale = new Vector3(quadW, quadH, 1f);
            }

            _imgMr.enabled = true;
        }

        public static int ResolveCharacterLayer()
        {
            try
            {
                if (HybridReferences.Instance != null && HybridReferences.Instance.LayerCharacterVisual > 0)
                    return HybridReferences.Instance.LayerCharacterVisual;
            }
            catch { }

            try
            {
                CharacterVisual focus = PhotoStudioPlugin.CurrentFocusVisual;
                if (focus != null)
                {
                    SkinnedMeshRenderer smr = focus.GetComponentInChildren<SkinnedMeshRenderer>(false);
                    if (smr != null && smr.gameObject.layer > 0) return smr.gameObject.layer;
                    if (focus.gameObject.layer > 0) return focus.gameObject.layer;
                }
            }
            catch { }

            return 0;
        }

        public static void SetCharHidden(ulong guid, bool hidden)
        {
            if (guid == 0UL) return;
            if (hidden)
            {
                HiddenChars.Add(guid);
                ApplyHiddenForChar(guid);
            }
            else
            {
                HiddenChars.Remove(guid);
                RestoreHiddenForChar(guid);
            }
        }

        public static void ToggleCharHidden(ulong guid)
        {
            SetCharHidden(guid, !IsCharHidden(guid));
        }

        public static void KeepOnlyCharacter(ulong keepGuid)
        {
            if (keepGuid == 0UL) return;
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;
            foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
            {
                if (kv.Key == keepGuid)
                {
                    HiddenChars.Remove(kv.Key);
                    RestoreHiddenForChar(kv.Key);
                }
                else
                {
                    HiddenChars.Add(kv.Key);
                    ApplyHiddenForChar(kv.Key);
                }
            }
        }

        public static void HidePassersby(ulong focusGuid, float keepRadiusMeters)
        {
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;
            CharacterVisual focusVis = null;
            if (focusGuid != 0UL) cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(focusGuid, out focusVis);
            if (focusVis == null) focusVis = PhotoStudioPlugin.CurrentFocusVisual;
            if (focusVis == null) return;

            Vector3 anchor = focusVis.transform.position;
            float maxSqr = keepRadiusMeters * keepRadiusMeters;

            foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
            {
                if (kv.Key == focusGuid || kv.Value == null)
                {
                    HiddenChars.Remove(kv.Key);
                    RestoreHiddenForChar(kv.Key);
                    continue;
                }
                float dSqr = (kv.Value.transform.position - anchor).sqrMagnitude;
                if (dSqr <= maxSqr)
                {
                    HiddenChars.Remove(kv.Key);
                    RestoreHiddenForChar(kv.Key);
                }
                else
                {
                    HiddenChars.Add(kv.Key);
                    ApplyHiddenForChar(kv.Key);
                }
            }
        }

        public static void ShowAllCharacters()
        {
            HiddenChars.Clear();
            foreach (var kv in HiddenRenderers)
            {
                RendererHideBackup b = kv.Value;
                if (b != null && b.Rend != null)
                {
                    try { b.Rend.enabled = b.OrigEnabled; } catch { }
                }
            }
            HiddenRenderers.Clear();
        }

        public static List<CastMemberInfo> GetNearbyCastList(Camera cam, ulong focusGuid, int maxCount)
        {
            List<CastMemberInfo> result = new List<CastMemberInfo>();
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return result;

            Vector3 camPos = cam != null ? cam.transform.position : Vector3.zero;
            foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
            {
                CharacterVisual vis = kv.Value;
                if (vis == null) continue;
                float dist = cam != null ? Vector3.Distance(camPos, vis.transform.position) : 0f;
                result.Add(new CastMemberInfo
                {
                    Guid = kv.Key,
                    Name = PhotoStudioPlugin.ResolveCharacterDisplayName(kv.Key),
                    Distance = dist,
                    Hidden = HiddenChars.Contains(kv.Key)
                });
            }

            result.Sort(delegate(CastMemberInfo a, CastMemberInfo b)
            {
                bool aFocus = (a.Guid == focusGuid);
                bool bFocus = (b.Guid == focusGuid);
                if (aFocus != bFocus) return aFocus ? -1 : 1;
                return a.Distance.CompareTo(b.Distance);
            });

            if (maxCount > 0 && result.Count > maxCount)
                result.RemoveRange(maxCount, result.Count - maxCount);
            return result;
        }

        private static void ApplyHiddenForChar(ulong guid)
        {
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;
            CharacterVisual vis;
            if (!cm.PhotoModeDuplicatedCharacterVisuals.TryGetValue(guid, out vis) || vis == null) return;

            Renderer[] rends = vis.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < rends.Length; i++)
            {
                Renderer r = rends[i];
                if (r == null) continue;
                int id = r.GetInstanceID();
                if (!HiddenRenderers.ContainsKey(id))
                {
                    HiddenRenderers[id] = new RendererHideBackup
                    {
                        Rend = r,
                        CharGuid = guid,
                        OrigEnabled = r.enabled
                    };
                }
                if (r.enabled) r.enabled = false;
            }
        }

        private static void RestoreHiddenForChar(ulong guid)
        {
            List<int> toRemove = null;
            foreach (var kv in HiddenRenderers)
            {
                RendererHideBackup b = kv.Value;
                if (b == null || b.CharGuid != guid) continue;
                if (b.Rend != null)
                {
                    try { b.Rend.enabled = b.OrigEnabled; } catch { }
                }
                if (toRemove == null) toRemove = new List<int>();
                toRemove.Add(kv.Key);
            }
            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++) HiddenRenderers.Remove(toRemove[i]);
            }
        }

        // 确保纯色/图片影棚与透明抠图模式下所有可见角色（含自定义 CC 发型/饰品）都位于角色渲染层，绝不丢失配件
        internal static void EnsureVisibleCharactersOnLayer(int charLayer)
        {
            if (charLayer <= 0) return;
            CharacterManager cm = CharacterManager.Instance;
            if (cm == null || cm.PhotoModeDuplicatedCharacterVisuals == null) return;

            foreach (var kv in cm.PhotoModeDuplicatedCharacterVisuals)
            {
                CharacterVisual vis = kv.Value;
                if (vis == null || HiddenChars.Contains(kv.Key)) continue;
                Renderer[] rends = vis.GetComponentsInChildren<Renderer>(false);
                for (int i = 0; i < rends.Length; i++)
                {
                    Renderer r = rends[i];
                    if (r == null) continue;
                    GameObject go = r.gameObject;
                    if (go.layer == charLayer) continue;
                    int id = go.GetInstanceID();
                    if (!SavedLayers.ContainsKey(id))
                        SavedLayers[id] = new LayerBackup { Go = go, OrigLayer = go.layer };
                    go.layer = charLayer;
                }
            }
        }

        public static void UpdateBackdrop(bool photoModeActive, Camera cam)
        {
            if (!photoModeActive)
            {
                RestoreAll();
                return;
            }

            // 1) 持续维护被隐藏 NPC 的状态（防止换装/重挂载饰品重新显现）
            if (HiddenChars.Count > 0)
            {
                foreach (ulong g in HiddenChars)
                    ApplyHiddenForChar(g);
            }

            // 2) 纯色影棚幕布、图片幕布或透明抠图隔离渲染
            bool isolate = BackdropEnabled || TempCutoutIsolationActive;
            if (!isolate || cam == null)
            {
                HideImageBackdropQuad();
                if (_camOverridden) RestoreCameraAndLayers();
                return;
            }

            try
            {
                int charLayer = ResolveCharacterLayer();
                if (charLayer <= 0) return;

                if (!_camOverridden || _savedCam != cam)
                {
                    if (_camOverridden && _savedCam != null) RestoreCameraOnly();
                    _savedCam = cam;
                    _origClearFlags = cam.clearFlags;
                    _origBgColor = cam.backgroundColor;
                    _origCullingMask = cam.cullingMask;
                    _camOverridden = true;
                }

                EnsureVisibleCharactersOnLayer(charLayer);

                cam.clearFlags = CameraClearFlags.SolidColor;
                if (TempCutoutIsolationActive)
                {
                    HideImageBackdropQuad();
                    cam.backgroundColor = TempCutoutBgColor;
                }
                else if (BackdropMode == 2)
                {
                    cam.backgroundColor = new Color(0.05f, 0.06f, 0.08f, 1f);
                    if (_imgTex != null && EnsureImageBackdropObject(charLayer))
                    {
                        if (!ImageFollowCamera && !_hasWorldAnchor)
                            SnapWorldAnchorToCamera(cam);
                        UpdateImageBackdropTransform(cam);
                    }
                    else
                    {
                        HideImageBackdropQuad();
                    }
                }
                else
                {
                    HideImageBackdropQuad();
                    cam.backgroundColor = BackdropColor;
                }
                cam.cullingMask = (1 << charLayer);
            }
            catch (Exception ex)
            {
                PhotoStudioPlugin.LogBoth("[Backdrop] Update error: " + ex.Message);
            }
        }

        private static void RestoreCameraOnly()
        {
            if (!_camOverridden) return;
            if (_savedCam != null)
            {
                try
                {
                    _savedCam.clearFlags = _origClearFlags;
                    _savedCam.backgroundColor = _origBgColor;
                    _savedCam.cullingMask = _origCullingMask;
                }
                catch { }
            }
            _camOverridden = false;
            _savedCam = null;
        }

        public static void RestoreCameraAndLayers()
        {
            HideImageBackdropQuad();
            RestoreCameraOnly();
            if (SavedLayers.Count > 0)
            {
                foreach (var kv in SavedLayers)
                {
                    LayerBackup lb = kv.Value;
                    if (lb != null && lb.Go != null)
                    {
                        try { lb.Go.layer = lb.OrigLayer; } catch { }
                    }
                }
                SavedLayers.Clear();
            }
        }

        public static void RestoreAll()
        {
            TempCutoutIsolationActive = false;
            DestroyImageBackdropObject();
            RestoreCameraAndLayers();
            ShowAllCharacters();
        }

        public static void DisposeAll()
        {
            RestoreAll();
            DisposeLibraryThumbs();
            _imageLibLoaded = false;
            if (_imgTex != null)
            {
                try { UnityEngine.Object.Destroy(_imgTex); } catch { }
                _imgTex = null;
            }
            _imgTexPath = "";
            ActiveImagePath = "";
        }
    }
}
