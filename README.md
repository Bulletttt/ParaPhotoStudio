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
  - Five built-in studio looks (**Rembrandt**, **Golden Hour**, **Teal & Gold**, **Cool Backlit**, **Cyber Neon**), an inline **Time of Day (`HH:mm`)** slider synced with Photo Mode, and unified ambient dimming that seamlessly syncs both scenery and native character shading (`ToonLitWithOutline` emission, indirect floor, shadow reception, and clean-face smoothing) so characters blend naturally into dark scenes while keeping the vanilla art style.
  - Temporarily boosts URP shadow resolution to **4096**, tightens 4-cascade close-range splits (`0–6.16 m`), and enables high-quality soft shadows inside Photo Mode — plus built-in **Studio Gobo Masks** (**Spot Circle**, **Venetian Blinds** with adjustable slat density, **Window Frame**) on the Main Sun for dramatic spotlight beams and cinema window shadows with crisp 4K character shadows (fully restored on exit).
  - Selective **Bypass Walls** mode for indoor shoots: lets the Main Sun pass through walls and roofs while keeping full shadows on characters and furniture.
  - **Lock Lights** (default On): anchors your studio rig in world space when switching targets or rotating characters, with 1-click **Align to Target**.

- **Lens Optics, Composition Guides & Smart DoF（镜头光学、构图辅助线与智能景深）**
  - Free **Field of View (`15°–95°`)** with full-frame equivalent focal presets (`24 / 35 / 50 / 85 mm`), **Camera Roll / Dutch Angle (`-90° ~ +90°`)**, and a 1-click **Keep Scenery** toggle to stop buildings, fences, and trees from fading out on close-up shots.
  - **Composition Guides**: Rule of Thirds, `9:16` vertical portrait crop overlay, and center crosshair (automatically hidden on `Ctrl+H` and shutter capture).
  - Independent URP **Depth of Field** (**Background** Gaussian & **Cinematic** Bokeh) that writes opaque character meshes properly into the depth buffer so subjects stay crisp while backgrounds blur smoothly, with per-character **Auto Focus** target pinning (**Focus Target**).

- **Cinematic Color Grading（实时电影后期调色）**
  - High-priority temporary URP Volume (auto-destroyed on exit) with **ACES Tonemapping**, **HBAO** (Intensity / Radius / Color Bleed / Skin Warmth), **Shadow Depth & Shadow Lift**, Contrast, Exposure, Saturation, Temperature, 3-slider **Bloom** (Intensity / Threshold / Scatter), **Vignette**, **Film Grain**, and **Split Toning**.

- **Multi-Axis Character Placement & 3D Gizmo（多角色三轴摆位与 3D 坐标轴）**
  - Independent per-character **X / Z / Y translation** and **Yaw / Pitch / Roll rotation** (waist-pivoted so tilting keeps subjects in frame).
  - Three reference spaces (**Camera / Local / World**), dual precision (**Std `5 cm / 5°`** & **Fine `5 mm / 1°`**), `-` / `+` nudge buttons, and a direct screen-space RGB **3D Drag Gizmo** (auto-recenters fine anchor on release).
  - **Block Game Drag** (default On): prevents clicked characters in Photo Mode from sticking to the mouse cursor like furniture while keeping click-to-select intact.
  - Quick actions: **Face Cam**, **Back Cam**, **To Camera**, **Beside Prev**, **Reset Char**, and **Reset All**.

- **Categorized Animation Library, Expression Separation & Multi-Char Fix（动作分类库、表情分离与多人独立进度）**
  - Auto-scans all official and custom mod animations into 9 categories (**All / Emotion / Pose / Walk / Social / Daily / Sport / Mod / Other**) with instant bilingual keyword search and smooth virtual scrolling.
  - **Expression Layer Separation**: decouples **Body Animation** (Layer 0) from **Facial Expression** (Layer 2 via the official `FaceMaster` bone mask + Humanoid `Jaw` pass-through), with independent **Body Progress**, **Face Progress**, **Face Weight**, and **Include Head** controls.
  - Fixes the vanilla Photo Mode bug where switching characters shares a single global animation progress bar — each character keeps an independent pose, expression, and frame progress.

- **Multi-Character Look at Camera（多人独立注视镜头）**
  - Independent per-character gaze state with three modes (**Eyes Only**, **Head + Eyes**, **Body + Head**), **All Look** / **Disable All**, and fine Yaw / Pitch offsets.
  - Calibrates exact horizontal iris axes directly from the character rig's rest pose to eliminate cross-eye and upward eye-rolling even on bowed-head or sideways poses.

- **Presets, Scaling & Non-Destructive Design（预设保存、面板缩放与零污染安全）**
  - Save, apply, overwrite, and delete complete studio presets (Lighting + Lens + DoF + Grading) as standalone JSON files in `BepInEx/plugins/ParaPhotoStudio.data/presets/`.
  - Built-in **Super-Resolution HD Shutter (`1x / 2x 4K / 3x 6K`)** & 1-click **Hide Game UI** toggle in the bottom bar: live preview stays quiet and smooth, while clicking Capture re-renders a single high-resolution offscreen frame (up to 4K / 6K lossless PNG in the official screenshot folder) with temporary Full-Res Highest HBAO, SMAA High, native `renderScale = 1.0`, and max LOD — and **Hide Game UI** hides only the bulky vanilla right-side panel for a wide unobstructed viewport while keeping ParaPhotoStudio open (`Ctrl+H` still hides all UI cleanly).
  - 5-step UI scale (`90% / 100% / 115% / 130% / 145%`) and 1-click `[EN]` / `[中]` language toggle in the title bar, persisted to config.
  - Automatic distant character duplicate hibernation (`> 20 m`) reduces GPU and fan load during Photo Mode.
  - Never modifies game saves; every light, post-processing volume, shadow setting, character transform, and camera override is 100% restored when exiting Photo Mode.

---

## Requirements / 前置要求

- [BepInEx 5.4.x (x64)](https://github.com/BepInEx/BepInEx/releases) installed in your Paralives game directory.

---

## Installation / 安装方法

1. Download `ParaPhotoStudio_v1.0.1.zip` and extract it.
2. Copy `BepInEx/plugins/ParaPhotoStudio.dll` into `<Paralives Game Folder>/BepInEx/plugins/`.
3. Launch Paralives and enter **Photo Mode** — the ParaPhotoStudio panel appears automatically.

### Controls & Config / 快捷键与配置
- **`~` (BackQuote)**: Toggle panel visibility inside Photo Mode (customizable in `BepInEx/config/paralives.photostudio.cfg`)
- **`Ctrl+H`**: Hide all UI, composition guides, and 3D gizmos cleanly for screenshots
- **Double-click slider track**: Reset a single slider to its default value
- **Title bar `[EN]` / `[中]` & `[115%]`**: Switch UI language and panel scale live (automatically saved to `BepInEx/config/paralives.photostudio.cfg`)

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
