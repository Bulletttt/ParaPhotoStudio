# ParaPhotoStudio

A studio photography toolkit for **Paralives** Photo Mode (tested on Patch 0.1.10).  
一款专为 **Paralives（平行人生）** 相机模式打造的影棚级拍照增强插件（已适配 Patch 0.1.10）。

- **Download / 下载**：[GitHub Releases](https://github.com/Bulletttt/ParaPhotoStudio/releases) | [Nexus Mods](https://www.nexusmods.com/paralives/mods/426)
- **Languages / 支持语言**：English / 简体中文（自动跟随游戏语言，标题栏可一键切换）
- **Compatibility / 兼容性**：Fully standalone and 100% compatible with [ParaFaceLab](https://www.nexusmods.com/paralives/mods/422)（完全独立，与 ParaFaceLab 100% 兼容）

---

## Features / 功能特点

- **3-Point Studio Lighting & 4K Soft Shadows（三点影棚布光与 4K 近景软阴影）**
  - Three independent physical lights (**Key / Side / Fill**) supporting **Main Sun**, **Point**, **Spot** (with `6°–110°` cone, adjustable **Beam Crispness** for sharp flashlight/stage circles, and **Pan Left/Right & Forward/Back** offsets), and **Directional** modes, plus **Dual Character Fresnel Rim Lights (`✦ Rim 1 & 2`)** with **Rim Width**, **Sharpness**, **Coverage**, **Angle / Elevation**, and **HDR Intensity** that trace clean glowing silhouettes on characters without spilling onto walls.
  - Five built-in studio looks (**Rembrandt**, **Golden Hour**, **Teal & Gold**, **Cool Backlit**, **Cyber Neon**), an inline **Time of Day (`HH:mm`)** slider synced with Photo Mode, an independent **Soft Skin Shading (`0%–100%`)** slider to smoothly melt harsh cel-shaded neck/face shadow cutoffs even without front fill lights, and unified ambient dimming that seamlessly syncs both scenery and native character shading (`ToonLitWithOutline`) so characters blend naturally into dark scenes while keeping the vanilla art style.
  - Temporarily boosts URP shadow resolution to **4096**, tightens 4-cascade close-range splits (`0–6.16 m`), and enables high-quality soft shadows inside Photo Mode — plus built-in **Studio Gobo Masks** (**Spot Circle**, **Venetian Blinds** with adjustable slat density, **Window Frame**) on the Main Sun for dramatic spotlight beams and cinema window shadows with crisp 4K character shadows (fully restored on exit).
  - Selective **Bypass Walls** mode for indoor shoots: lets the Main Sun pass through walls and roofs while keeping full shadows on characters and furniture.
  - **Lock Lights** (default On): anchors your studio rig in world space when switching targets or rotating characters, with 1-click **Align to Target**.

- **Lens Optics, Composition Guides & Smart DoF（镜头光学、构图辅助线与智能景深）**
  - Free **Field of View (`15°–95°`)** with full-frame equivalent focal presets (`24 / 35 / 50 / 85 mm`), **Camera Roll / Dutch Angle (`-90° ~ +90°`)**, a 1-click **Keep Scenery** toggle, and in-photo **Building Walls, Floors & Full Roof** controls (automatically hides clipped floating ceiling undersides cleanly and restores on exit).
  - **Composition Guides**: Rule of Thirds, `9:16` vertical portrait crop overlay, and center crosshair (automatically hidden on `Ctrl+H` and shutter capture).
  - Independent URP **Depth of Field** (**Background** Gaussian & **Cinematic** Bokeh) that writes opaque character meshes properly into the depth buffer so subjects stay crisp while backgrounds blur smoothly, with per-character **Auto Focus** target pinning (**Focus Target**).

- **GPU 3D LUT Filters, Official/Workshop Filter MOD Bridge, Fog & Character Outlines（纯 GPU 3D LUT 滤镜、官方/工坊滤镜 MOD 桥接、雾效与角色描边）**
  - High-priority temporary URP Volume (auto-destroyed on exit) with **ACES Tonemapping**, **HBAO** (Intensity / Radius / Color Bleed / Skin Warmth), **Shadow Depth & Shadow Lift**, Contrast, Exposure, Saturation, Temperature, 3-slider **Bloom** (Intensity / Threshold / Scatter), **Vignette**, **Film Grain**, **Split Toning**, and a top-bar **Original** hold/toggle comparison button.
  - **12 Built-In GPU 3D LUT Filters**: 6 hand-painted **Everyday Color** LUTs (pure color grading with zero bloom haze) + 6 **Stylized Optical** LUTs (including **Global Selective Red** with adjustable red tolerance, **Golden Glow**, **Silver B&W**, **Porcelain Soft**, **Velvet Dusk**, and **Neon Night**), plus matte-black **Cinema Letterbox Frames** (`2.39:1 / 1.85:1 / 1:1`) that match `1x / 2x / 3x` HD captures pixel-for-pixel.
  - **Official & Workshop Filter MOD Bridge**: automatically discovers all vanilla and third-party `Setting.PostProcessingPresets` filter mods with intensity control and smart component yielding so they coexist cleanly with studio lights, HBAO, and DoF.
  - **Atmospheric Scene Fog & Character Ink Outlines**: 5 scene fog presets with density/distance/color controls, plus wide-range **Character Outline Width** (`0%–400%`) and color tint presets (`ToonLitWithOutline` sync).

- **Multi-Axis Character Placement & 3D Gizmo（多角色三轴摆位与 3D 坐标轴）**
  - Independent per-character **X / Z / Y translation** and **Yaw / Pitch / Roll rotation** (waist-pivoted so tilting keeps subjects in frame).
  - Three reference spaces (**Camera / Local / World**), dual precision (**Std `5 cm / 5°`** & **Fine `5 mm / 1°`**), `-` / `+` nudge buttons, and a direct screen-space RGB **3D Drag Gizmo** (auto-recenters fine anchor on release).
  - **Block Game Drag** (default On): prevents clicked characters in Photo Mode from sticking to the mouse cursor like furniture while keeping click-to-select intact.
  - **Pair Move / Rotate Lock** (`Bind Pair` / `Unbind`): links two characters as a rigid group so translating X/Y/Z or rotating Yaw moves both together cleanly after applying a duo pose.
  - Quick actions: **Face Cam**, **Back Cam**, **To Camera**, **Beside Prev**, **Reset Char**, and **Reset All**.

- **Categorized Animation Library, Expression Separation & Multi-Char Fix（动作分类库、表情分离与多人独立进度）**
  - Auto-scans all official and custom mod animations into 9 categories (**All / Emotion / Pose / Walk / Social / Daily / Sport / Mod / Other**) with instant bilingual keyword search and smooth virtual scrolling.
  - **Expression Layer Separation**: decouples **Body Animation** (Layer 0) from **Facial Expression** (Layer 2 via the official `FaceMaster` bone mask + Humanoid `Jaw` pass-through), with independent **Body Progress**, **Face Progress**, **Face Weight**, and **Include Head** controls.
  - Fixes the vanilla Photo Mode bug where switching characters shares a single global animation progress bar — each character keeps an independent pose, expression, and frame progress.

- **Multi-Character Gaze Studio: Camera, Partner (Mutual Gaze A↔B), Follow Cursor & Auto Open Eyes（多人注视：看镜头 / 双人互看 / 看鼠标与自动睁眼）**
  - Independent per-character gaze state with three targets (**Camera**, **Partner** with 1-click **Mutual Gaze A↔B**, and live **Follow Cursor** with 1-key lock/unlock) and three range modes (**Eyes Only**, **Head + Eyes**, **Body + Head**), plus **All Look** / **Disable All** and fine Yaw / Pitch offsets.
  - Calibrates exact `Neck / Chest / Spine / Head / Eye` rest-pose local frames directly from `AssetRig.Rig` to eliminate cross-eye, upward eye-rolling, and gimbal lock across standing, side-seated, lounger, and flat reclining poses.
  - **Auto Open Eyes** (default On): cleanly opens closed napping or mid-blink eyelids when gaze is enabled while preserving 100% of official eye sliders and `ParaFaceLab` sculpts.

- **CSP-Style 3D Pose Rig, Hand Studio & Photo/Webcam 3D Mocap（CSP 风格 3D 骨架摆拍、可视化手势与本地照片/摄像头动捕）**
  - Direct in-game posing across **21 core body joints + 30 finger bones**, **10 IK drag handles** (hands, elbows, feet, knees, hips, head), clickable body segments, 3-axis local/character rotation rings, 50-step Undo/Redo, Left/Right Mirror & Flip, and a 1-click neutral standing pose.
  - **Interactive Hand Triangle Pad (`▽`) & 5-Finger Visual Palm Locks** with 4 anatomical grip styles (**Fist / Hold / Pinch / Grasp**) and 6 quick hand gestures.
  - **Local Photo & Live Webcam 3D Mocap** (`127.0.0.1:28475`, supports offline local AI models with lazy single-mode WebGL loading & zero-GPU sleep when frozen): extracts full-body 3D pose, 21-pt 3D hand orientation & finger curls, calibrated clavicle shrugs, and **28-channel** FACS facial expressions + eye gaze, enhanced with **One-Euro (`1€`) adaptive filtering**, **60 FPS in-game smoothing**, mouth-occlusion auto-muting, and customizable live freeze hotkeys.
  - **Pose Library & Duo Pose Packs** with auto-captured thumbnail cards, A↔B swap, auto pair-move binding, and clipboard share codes (`PPSPOSE1:` / `PPSDUO1:`).

- **28-Channel FACS Micro-Expression Studio, 2D Gaze Pad & Expression Presets（28 通道微表情精修台、二维视线靶盘与独立表情预设）**
  - Interactive **2D Eye Gaze Pad** with 1-click **Center** (plus independent Left/Right Eye X & Eye Y sliders for asymmetric fine-tuning).
  - Full expressive channels including independent left/right blinks & winks, **Relax Upper Lids**, spherical clip-free **Raise Lower Lids (aegyo-sal)**, **Raise Cheeks**, squint/wide eyes, 3-segment brows (independent inner brow lift), furrow/worried brows, asymmetric smiles/frowns, bidirectional **Mouth Close / Open** (negative actively seals thin-lipped sculpts), clip-free lip pressing, pucker, chin shrug, cheek puff, nose sneer, and **9 built-in FACS presets** plus a **Neutral Base** toggle that clears animation expressions while preserving all official sliders and `ParaFaceLab` sculpts.
  - Standalone **My Expression Presets** library (`PPSEX1:` clipboard share codes) to save and apply expressions across any character or pose.

- **Studio Backdrops (Color Wheel & Virtual LED 3D Image Backdrop), Cast Visibility, Props, Modular Body Parts & Live Wardrobe（影棚色轮/3D 景深图片幕布、拍照道具、出镜筛选、扩展身体部件同步与实时换装）**
  - **Solid & 3D Image Studio Backdrops**: 9 studio backdrop colors + **CSP/PS-style Hue Ring & SV Square Color Wheel** + direct `R/G/B` & `#HEX` input + up to **18 persistent Custom Swatches** (L-Click apply, R-Click remove), PLUS a **Virtual LED 3D Image Backdrop** that imports local PNG/JPG images onto a real depth-writing 3D plane behind characters — supporting **real URP Depth of Field blur**, distance (`0.5–25 m`), zoom, pan, brightness, **Horizontal Flip**, and **Follow Camera / Fixed 3D Parallax** modes.
  - **Photo Mode Props & Vanilla Build Catalog**: automatically restores handheld animation props hidden by vanilla Photo Mode (phones, cups, guitars, books) with accurate live colors & parent-swatch fallback, browses the full vanilla **`BuildModeCatalogTags` category tree** with pre-rendered thumbnails & bilingual search, attaches props to **Right Hand / Left Hand / Head / Free Space**, and manipulates them directly with a **3D Move/Rotate Drag Gizmo** (zero save impact, 100% cleaned up on exit).
  - **Community Modular Body-Part Auto-Sync**: zero-dependency bridge that automatically mirrors active external `SkinnedMeshRenderer` attachments and custom bone chains (e.g., community ears, tails, wings, and body extensions) onto Photo Mode duplicates with BlendShape & texture sync.
  - **Cast Visibility & 1-Click Transparent PNG Cutout**: per-character eye visibility toggles and dual black/white difference matting for crisp alpha-transparent cutouts.
  - **Live Photo Mode Wardrobe Switcher & Lookbook Batch Shoot**: switch between all saved outfits of the active character without leaving Photo Mode or losing your pose/lighting/expression, plus 6-slot **Camera Bookmarks** to save and recall angles instantly.

- **Dual-Rail Darkroom UI, Settings & Custom Combo/Mouse-Side Hotkeys（双栏工作区、设置页与自定义组合/鼠标侧键快捷键）**
  - Sleek **408px Dual-Rail Darkroom Workspace** with custom vector icons, capsule sub-tabs, thin translucent scrollbars, 5-step UI scale (`90%–145%`), and 1-click `[EN]` / `[中]` language switching (**676 bilingual keys**).
  - Dedicated **⚙ Setup** tab featuring in-game **Custom Hotkeys** for 10 studio actions — supports any **`Ctrl / Shift / Alt` modifier combinations** as well as **Mouse Side Buttons (`Side1–Side4`) & Middle Click**, with duplicate-key warnings, conflict-free game shortcut interception, on-screen toast feedback, and automatic config persistence.
  - Save, overwrite, and delete studio presets (Lighting + Lens + DoF + Grading) as standalone JSON files in `BepInEx/plugins/ParaPhotoStudio.data/presets/`.
  - Built-in **Super-Resolution HD Shutter (`1x / 2x 4K / 3x 6K`)**, **1-Click Cutout**, and **Hide Game UI** toggle in the bottom bar; live preview stays quiet and smooth while Capture re-renders a single high-resolution offscreen frame (up to 4K / 6K lossless PNG) with temporary Full-Res Highest HBAO, SMAA High, native `renderScale = 1.0`, and max LOD.
  - Automatic distant character duplicate hibernation (`> 20 m`) reduces GPU and fan load during Photo Mode.
  - Never modifies game saves; every light, backdrop, outfit override, post-processing volume, shadow setting, character transform, and camera override is 100% restored when exiting Photo Mode.

---

## Requirements / 前置要求

- [BepInEx 5.4.x (x64)](https://github.com/BepInEx/BepInEx/releases) installed in your Paralives game directory.

---

## Installation / 安装方法

1. Download the release `.zip` (**Full Offline** includes local AI models for instant zero-network photo/webcam mocap; **Lite** downloads models on demand) and extract it.
2. Copy the `BepInEx` folder into `<Paralives Game Folder>/` so that `BepInEx/plugins/ParaPhotoStudio.dll` and `BepInEx/plugins/ParaPhotoStudio.data/PoseScanner.html` (plus `scanner/` in the Full Offline build) are placed inside `BepInEx/plugins/`.
3. Launch Paralives and enter **Photo Mode** — the ParaPhotoStudio panel appears automatically.

### Controls & Config / 快捷键与配置
All 10 studio hotkeys can be rebound live inside the **⚙ Setup** tab (supporting **`Ctrl / Shift / Alt` combos** and **Mouse Side Buttons / Middle Click**), and are persisted to `BepInEx/config/paralives.photostudio.cfg`:
- **`~` (BackQuote)**: Toggle panel visibility inside Photo Mode
- **`F9`** *(great on a Mouse Side Button!)*: Start Follow-Cursor gaze or lock/unlock gaze in place
- **`Alt+P` / `Ctrl+Alt+P`**: Take HD photo / Transparent PNG cutout
- **`Alt+C` / `Alt+O`**: Switch active character / Hide or show vanilla right-side panel
- **`F10` / `Shift+F10`**: Freeze/resume live webcam mocap sync, or start a 3-second countdown freeze
- **`Ctrl+Z` / `Ctrl+Y`**: Undo / Redo 3D pose edits
- **`Ctrl+H`**: Hide all UI, composition guides, and 3D gizmos cleanly for screenshots
- **Double-click slider track**: Reset a single slider to its default value

---

## Uninstallation / 卸载方法

1. Close Paralives.
2. Delete `BepInEx/plugins/ParaPhotoStudio.dll`.
3. *(Optional)* Delete `BepInEx/plugins/ParaPhotoStudio.data/` and `BepInEx/config/paralives.photostudio.cfg` to remove saved presets and settings.
4. Game saves remain completely untouched.

---

## Build from Source / 从源码编译

Requires Windows .NET Framework 4.x (`csc.exe`) and Paralives with BepInEx 5 installed:

```bat
set PARALIVES_DIR=C:\Path\To\Paralives
build.bat
```

(`build.bat` also auto-detects common Steam library locations if `PARALIVES_DIR` is not set.)

---

## License

MIT License — see [LICENSE](LICENSE).
