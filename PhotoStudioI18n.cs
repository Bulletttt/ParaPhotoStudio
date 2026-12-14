// PhotoStudioI18n.cs —— v1.0.0 中英双语本地化引擎（简体中文 / English）
// 启动时自动识别游戏当前语言（非中文默认 English），支持标题栏一键切换并持久保存至 BepInEx 配置。
using System;
using System.Collections.Generic;

namespace ParaPhotoStudio
{
    public enum PhotoLang
    {
        Zh = 0,
        En = 1
    }

    public static class PhotoStudioI18n
    {
        public static PhotoLang Current = PhotoLang.Zh;

        public static bool IsEn { get { return Current == PhotoLang.En; } }

        public static string CurrentCode { get { return Current == PhotoLang.En ? "en" : "zh"; } }

        public static string ToggleButtonLabel { get { return Current == PhotoLang.En ? "中" : "EN"; } }

        public static PhotoLang ParseCode(string code)
        {
            if (string.IsNullOrEmpty(code)) return DetectGameLanguage();
            string s = code.Trim().ToLowerInvariant();
            if (s == "auto") return DetectGameLanguage();
            if (s == "en" || s == "en-us" || s == "en-gb" || s == "english") return PhotoLang.En;
            if (s == "zh" || s == "zh-cn" || s == "zh-tw" || s == "cn" || s == "chinese") return PhotoLang.Zh;
            return DetectGameLanguage();
        }

        public static PhotoLang DetectGameLanguage()
        {
            try
            {
                string loc = TranslationManager.GetCurrentLocale() ?? "";
                string name = TranslationManager.GetCurrentLanguageName() ?? "";
                string all = (loc + " " + name).ToLowerInvariant();
                if (!string.IsNullOrEmpty(all.Trim()))
                {
                    if (all.Contains("zh") || all.Contains("cn") || all.Contains("tw") || all.Contains("hk")
                        || all.Contains("chinese") || all.Contains("中文"))
                        return PhotoLang.Zh;
                    return PhotoLang.En;
                }
            }
            catch { }

            try
            {
                string sys = System.Globalization.CultureInfo.CurrentUICulture.Name.ToLowerInvariant();
                if (sys.StartsWith("zh")) return PhotoLang.Zh;
                return PhotoLang.En;
            }
            catch { }

            return PhotoLang.En;
        }

        private static readonly Dictionary<string, string[]> Strs = new Dictionary<string, string[]>
        {
            // 顶部与通用
            { "target_prefix", new[] { "当前目标：", "Target: " } },
            { "target_front", new[] { "镜头前方", "Camera Front" } },
            { "target_none", new[] { "未选中角色", "No Character" } },
            { "target_auto", new[] { "自动搜寻", "Auto" } },
            { "switch_target", new[] { "切换目标", "Switch" } },
            { "take_photo", new[] { "拍照", "Take Photo" } },
            { "capture_hd", new[] { "超清拍照", "HD Capture" } },
            { "capture_saved_prefix", new[] { "已保存超清：", "Saved HD: " } },
            { "capture_err_prefix", new[] { "拍照失败：", "Capture failed: " } },
            { "hide_official", new[] { "隐藏官方面板", "Hide Game UI" } },
            { "show_official", new[] { "显示官方面板", "Show Game UI" } },
            { "time_of_day", new[] { "天光时间", "Time of Day" } },
            { "no_char", new[] { "未检测到可操作的角色", "No character available" } },
            { "footer", new[] { "~ 隐藏面板 · Ctrl+H 隐藏界面 · 双击滑块复位", "~ Panel · Ctrl+H Hide UI · Double-click resets slider" } },
            { "clear", new[] { "清空", "Clear" } },
            { "refresh", new[] { "刷新", "Refresh" } },
            { "delete", new[] { "删除", "Delete" } },
            { "show_all", new[] { "显示全部", "Show All" } },
            { "not_selected", new[] { "未选择", "None" } },

            // 错误前缀
            { "err_cam", new[] { "镜头异常：", "Lens Error: " } },
            { "err_light", new[] { "布光异常：", "Light Error: " } },
            { "err_fx", new[] { "后期异常：", "Grade Error: " } },
            { "err_place", new[] { "摆位异常：", "Move Error: " } },
            { "err_motion", new[] { "动作异常：", "Pose Error: " } },
            { "err_look", new[] { "注视异常：", "Gaze Error: " } },

            // 7 主页签
            { "tab_light", new[] { "布光", "Light" } },
            { "tab_lens", new[] { "镜头", "Lens" } },
            { "tab_grade", new[] { "调色", "Grade" } },
            { "tab_move", new[] { "摆位", "Move" } },
            { "tab_pose", new[] { "动作", "Pose" } },
            { "tab_gaze", new[] { "注视", "Gaze" } },
            { "tab_save", new[] { "预设", "Save" } },

            // 布光页签
            { "light_presets", new[] { "布光预设", "Lighting Presets" } },
            { "preset_rembrandt", new[] { "伦勃朗", "Rembrandt" } },
            { "preset_sunset", new[] { "落日暖调", "Golden Hour" } },
            { "preset_tealgold", new[] { "暗调青金", "Teal & Gold" } },
            { "preset_coolback", new[] { "冷绿逆光", "Cool Backlit" } },
            { "preset_cyber", new[] { "赛博霓虹", "Cyber Neon" } },
            { "dof_on", new[] { "景深虚化：开", "DoF: On" } },
            { "dof_short", new[] { "景深虚化", "DoF Blur" } },
            { "ambient_bright", new[] { "环境光亮度", "Ambient Brightness" } },
            { "lock_lights_on", new[] { "灯位固定：开", "Lock Lights: On" } },
            { "lock_lights_off", new[] { "灯位固定：关", "Lock Lights: Off" } },
            { "align_lights", new[] { "灯位对齐当前目标", "Align to Target" } },
            { "slot_key", new[] { "主光", "Key" } },
            { "slot_rim", new[] { "辅光", "Side" } },
            { "slot_fill", new[] { "补光", "Fill" } },
            { "slot_rim_fresnel", new[] { "✦ 轮廓", "✦ Rim" } },
            { "rim_1", new[] { "轮廓灯 1", "Rim 1" } },
            { "rim_2", new[] { "轮廓灯 2", "Rim 2" } },
            { "rim_on", new[] { "轮廓光：开", "Rim: On" } },
            { "rim_off", new[] { "轮廓光：关", "Rim: Off" } },
            { "rim_scope_all", new[] { "作用：近景全部", "Scope: Nearby" } },
            { "rim_scope_one", new[] { "作用：当前目标", "Scope: Target" } },
            { "rim_elev", new[] { "上下仰角", "Elevation" } },
            { "rim_width", new[] { "边缘宽度", "Rim Width" } },
            { "rim_sharp", new[] { "边缘清晰", "Sharpness" } },
            { "rim_cov", new[] { "光面范围", "Coverage" } },
            { "rim_int", new[] { "灯光强度", "Intensity" } },
            { "rim_reset", new[] { "重置轮廓光", "Reset Rim" } },
            { "light_on", new[] { "灯光：开", "Light: On" } },
            { "light_off", new[] { "灯光：关", "Light: Off" } },
            { "lmode_0", new[] { "点光源", "Point" } },
            { "lmode_1", new[] { "聚光灯", "Spot" } },
            { "lmode_2", new[] { "平行光", "Direct" } },
            { "lmode_3", new[] { "主天光", "Main Sun" } },
            { "follow_cam", new[] { "跟随镜头", "Follow Cam" } },
            { "orbit_char", new[] { "环绕角色", "Orbit Rig" } },
            { "shadows_on", new[] { "实时阴影：开", "Shadows: On" } },
            { "shadows_off", new[] { "实时阴影：关", "Shadows: Off" } },
            { "pass_walls_on", new[] { "室内透光：开", "Bypass Walls: On" } },
            { "pass_walls_off", new[] { "室内透光：关", "Bypass Walls: Off" } },
            { "l_angle", new[] { "水平角度", "Horizontal Angle" } },
            { "l_elev", new[] { "光线仰角", "Elevation" } },
            { "l_height", new[] { "垂直高度", "Height" } },
            { "l_dist", new[] { "光源距离", "Distance" } },
            { "l_panx", new[] { "左右偏移 (X)", "Pan Left / Right" } },
            { "l_panz", new[] { "前后偏移 (Z)", "Pan Forward / Back" } },
            { "l_int", new[] { "亮度", "Intensity" } },
            { "l_range", new[] { "照射范围", "Range" } },
            { "l_spot", new[] { "聚光张角", "Spot Angle" } },
            { "l_crisp", new[] { "光斑锐度", "Beam Crispness" } },
            { "l_shd", new[] { "阴影浓度", "Shadow Density" } },
            { "gobo_sec", new[] { "束光筒 / 遮光片", "Studio Gobo" } },
            { "gobo_0", new[] { "关闭", "Off" } },
            { "gobo_1", new[] { "圆形束光", "Spot" } },
            { "gobo_2", new[] { "百叶窗", "Blinds" } },
            { "gobo_3", new[] { "窗格", "Window" } },
            { "gobo_size", new[] { "光圈 / 窗框大小", "Aperture Size" } },
            { "gobo_slats", new[] { "条纹密度", "Slat Density" } },
            { "gobo_y", new[] { "上下偏移 (Y)", "Shift Up / Down" } },
            { "gobo_roll", new[] { "遮光片旋转", "Gobo Rotation" } },
            { "l_color_sec", new[] { "色温与氛围色", "Color Temperature & Tint" } },
            { "cpre_0", new[] { "自然白", "Neutral" } },
            { "cpre_1", new[] { "暖落日", "Sunset" } },
            { "cpre_2", new[] { "烛光金", "Gold" } },
            { "cpre_3", new[] { "冷月光", "Moon" } },
            { "cpre_4", new[] { "青色", "Cyan" } },
            { "cpre_5", new[] { "洋红", "Magenta" } },
            { "col_r", new[] { "红 (R)", "Red (R)" } },
            { "col_g", new[] { "绿 (G)", "Green (G)" } },
            { "col_b", new[] { "蓝 (B)", "Blue (B)" } },
            { "gizmo_show", new[] { "灯位标记：显示", "Light Gizmos: On" } },
            { "gizmo_hide", new[] { "灯位标记：隐藏", "Light Gizmos: Off" } },
            { "reset_lights", new[] { "重置布光", "Reset Lights" } },

            // 镜头页签
            { "lens_optics", new[] { "镜头光学", "Lens Optics" } },
            { "fov_lbl", new[] { "视野角度 (FOV)", "Field of View (FOV)" } },
            { "roll_lbl", new[] { "镜头倾斜", "Camera Roll" } },
            { "reset_lens", new[] { "重置镜头", "Reset Lens" } },
            { "keep_scenery_on", new[] { "防景物消失：开", "Keep Scenery: On" } },
            { "keep_scenery_off", new[] { "防景物消失：关", "Keep Scenery: Off" } },
            { "guides_sec", new[] { "构图辅助线", "Composition Guides" } },
            { "guide_off", new[] { "关闭", "Off" } },
            { "guide_thirds", new[] { "三分线", "Thirds" } },
            { "guide_cross", new[] { "十字", "Cross" } },
            { "dof_sec", new[] { "景深虚化", "Depth of Field" } },
            { "dof_toggle_on", new[] { "景深虚化：开", "DoF: On" } },
            { "dof_toggle_off", new[] { "景深虚化：关", "DoF: Off" } },
            { "autofocus_on", new[] { "自动对焦：开", "Auto Focus: On" } },
            { "autofocus_off", new[] { "自动对焦：关", "Auto Focus: Off" } },
            { "dof_mode_bg", new[] { "背景虚化", "Background" } },
            { "dof_mode_bokeh", new[] { "电影虚化", "Cinematic" } },
            { "dof_target", new[] { "对焦目标：", "Focus: " } },
            { "dof_pin_btn", new[] { "对焦当前目标", "Focus Target" } },
            { "dof_info_depth", new[] { "目标深度 ", "Subject " } },
            { "dof_info_sharp", new[] { " m · 清晰至 ", " m · Sharp to " } },
            { "dof_info_plane", new[] { "焦平面 ", "Focus " } },
            { "dof_man", new[] { "对焦距离", "Focus Distance" } },
            { "dof_margin", new[] { "清晰范围", "Sharp Range" } },
            { "dof_falloff", new[] { "背景过渡", "Blur Falloff" } },
            { "dof_radius", new[] { "虚化强度", "Blur Radius" } },
            { "dof_boff", new[] { "焦面微调", "Focus Offset" } },
            { "dof_ap", new[] { "光圈 (f/)", "Aperture (f/)" } },
            { "dof_fl", new[] { "焦距 (mm)", "Focal Length (mm)" } },

            // 调色页签
            { "grade_sec", new[] { "后期调色", "Color Grading" } },
            { "grade_on", new[] { "后期调色：开", "Grading: On" } },
            { "grade_off", new[] { "后期调色：关", "Grading: Off" } },
            { "aces_on", new[] { "ACES 色调：开", "ACES: On" } },
            { "aces_off", new[] { "ACES 色调：关", "ACES: Off" } },
            { "reset_grade", new[] { "重置调色", "Reset Grade" } },
            { "ao_sec", new[] { "环境光遮蔽", "Ambient Occlusion" } },
            { "ao_int", new[] { "遮蔽强度", "AO Intensity" } },
            { "ao_rad", new[] { "遮蔽半径", "AO Radius" } },
            { "ao_bleed", new[] { "色彩溢色", "Color Bleed" } },
            { "ao_skin", new[] { "肤色暖调", "Skin Warmth" } },
            { "tone_sec", new[] { "基础调色", "Tone & Color" } },
            { "shd_depth", new[] { "阴影压缩", "Shadow Depth" } },
            { "shd_lift", new[] { "暗部托底", "Shadow Lift" } },
            { "contrast", new[] { "对比度", "Contrast" } },
            { "exposure", new[] { "曝光", "Exposure" } },
            { "saturation", new[] { "饱和度", "Saturation" } },
            { "temp", new[] { "色温", "Temperature" } },
            { "bloom_sec", new[] { "质感与暗角", "Bloom & Vignette" } },
            { "bloom_int", new[] { "泛光强度", "Bloom Intensity" } },
            { "bloom_thr", new[] { "泛光阈值", "Bloom Threshold" } },
            { "bloom_sct", new[] { "泛光扩散", "Bloom Scatter" } },
            { "vig_int", new[] { "暗角强度", "Vignette" } },
            { "vig_smo", new[] { "暗角羽化", "Vignette Feather" } },
            { "grain", new[] { "胶片颗粒", "Film Grain" } },
            { "split_on", new[] { "色调分离：开", "Split Toning: On" } },
            { "split_off", new[] { "色调分离：关", "Split Toning: Off" } },
            { "split_bal", new[] { "冷暖平衡", "Warm / Cool Balance" } },

            // 摆位页签
            { "coord_sec", new[] { "参考坐标系", "Reference Space" } },
            { "coord_0", new[] { "相对镜头", "Camera" } },
            { "coord_1", new[] { "相对角色", "Local" } },
            { "coord_2", new[] { "世界坐标", "World" } },
            { "prec_fine", new[] { "精度：微调 (5 mm)", "Step: Fine (5 mm)" } },
            { "prec_std", new[] { "精度：标准 (5 cm)", "Step: Std (5 cm)" } },
            { "axis_on", new[] { "3D 坐标轴：显示", "3D Gizmo: On" } },
            { "axis_off", new[] { "3D 坐标轴：隐藏", "3D Gizmo: Off" } },
            { "lock_drag_on", new[] { "防原版误拖：开", "Block Game Drag: On" } },
            { "lock_drag_off", new[] { "防原版误拖：关", "Block Game Drag: Off" } },
            { "move_sec", new[] { "三轴平移", "Position" } },
            { "axis_x", new[] { "左右 (X)", "Left / Right (X)" } },
            { "axis_z", new[] { "前后 (Z)", "Forward / Back (Z)" } },
            { "axis_y", new[] { "高度 (Y)", "Height (Y)" } },
            { "recenter_fine", new[] { "归中微调基准点", "Recenter Fine Anchor" } },
            { "rot_sec", new[] { "三轴旋转", "Rotation" } },
            { "rot_yaw", new[] { "水平朝向", "Yaw" } },
            { "rot_pitch", new[] { "前后俯仰", "Pitch" } },
            { "rot_roll", new[] { "左右倾斜", "Roll" } },
            { "quick_sec", new[] { "快捷操作", "Quick Actions" } },
            { "face_cam", new[] { "朝向镜头", "Face Cam" } },
            { "back_cam", new[] { "背对镜头", "Back Cam" } },
            { "to_cam", new[] { "移至镜头前", "To Camera" } },
            { "to_comp", new[] { "移至同伴旁", "Beside Prev" } },
            { "reset_cur", new[] { "重置当前", "Reset Char" } },
            { "reset_all", new[] { "重置全部", "Reset All" } },

            // 动作页签
            { "body_sec", new[] { "肢体动作", "Body Animation" } },
            { "body_prog", new[] { "肢体进度", "Body Progress" } },
            { "expr_sec", new[] { "表情分离", "Expression Layer" } },
            { "expr_on", new[] { "表情分离：开", "Separate: On" } },
            { "expr_off", new[] { "表情分离：关", "Separate: Off" } },
            { "inc_head_on", new[] { "含头部动作：开", "Include Head: On" } },
            { "inc_head_off", new[] { "含头部动作：关", "Include Head: Off" } },
            { "expr_prefix", new[] { "表情：", "Face: " } },
            { "expr_prog", new[] { "表情进度", "Face Progress" } },
            { "expr_weight", new[] { "表情强度", "Face Weight" } },
            { "pick_body", new[] { "选肢体", "Pick Body" } },
            { "pick_face", new[] { "选表情", "Pick Face" } },
            { "search_ph", new[] { "搜索中英文（笑 / 哭 / 吻 / walk）", "Search animations (smile / walk / kiss)..." } },
            { "cat_0", new[] { "全部", "All" } },
            { "cat_1", new[] { "情绪", "Emotion" } },
            { "cat_2", new[] { "站坐", "Pose" } },
            { "cat_3", new[] { "行走", "Walk" } },
            { "cat_4", new[] { "社交", "Social" } },
            { "cat_5", new[] { "日常", "Daily" } },
            { "cat_6", new[] { "运动", "Sport" } },
            { "cat_7", new[] { "模组", "Mod" } },
            { "cat_8", new[] { "其他", "Other" } },
            { "count_pre", new[] { " · 共 ", " · " } },
            { "count_suf", new[] { " 项", " items" } },
            { "no_anim", new[] { "未找到匹配动作", "No matching animations" } },

            // 注视页签
            { "look_on", new[] { "注视镜头：开", "Look at Cam: On" } },
            { "look_off", new[] { "注视镜头：关", "Look at Cam: Off" } },
            { "look_all", new[] { "全部看镜头", "All Look" } },
            { "look_range", new[] { "追踪范围", "Tracking Mode" } },
            { "look_m0", new[] { "仅眼球", "Eyes Only" } },
            { "look_m1", new[] { "头部 + 眼球", "Head + Eyes" } },
            { "look_m2", new[] { "身体 + 头 + 眼", "Body + Head" } },
            { "look_body", new[] { "身体转向", "Body Turn" } },
            { "look_head", new[] { "头部转向", "Head Turn" } },
            { "look_eye", new[] { "眼球转向", "Eye Turn" } },
            { "look_yaw", new[] { "水平偏移", "Yaw Offset" } },
            { "look_pit", new[] { "垂直偏移", "Pitch Offset" } },
            { "close_all", new[] { "关闭全部", "Disable All" } },

            // 预设页签
            { "preset_desc", new[] { "保存当前布光、镜头、景深与调色", "Save current lighting, lens, DoF & grading" } },
            { "preset_save", new[] { "保存预设", "Save" } },
            { "preset_saved_hdr", new[] { "已保存预设", "Saved Presets" } },
            { "preset_empty", new[] { "暂无自定义预设", "No custom presets yet" } },
            { "preset_prefix", new[] { "预设 ", "Preset " } },
            { "preset_msg_saved", new[] { "已保存：", "Saved: " } },
            { "preset_msg_save_err", new[] { "保存失败：", "Save failed: " } },
            { "preset_msg_missing", new[] { "预设文件不存在", "Preset file not found" } },
            { "preset_msg_invalid", new[] { "预设文件格式无效", "Invalid preset format" } },
            { "preset_msg_loaded", new[] { "已应用：", "Applied: " } },
            { "preset_msg_load_err", new[] { "加载失败：", "Load failed: " } },
            { "preset_msg_deleted", new[] { "已删除：", "Deleted: " } },
            { "preset_msg_del_err", new[] { "删除失败：", "Delete failed: " } }
        };

        public static string T(string key)
        {
            string[] pair;
            if (Strs.TryGetValue(key, out pair) && pair != null && pair.Length >= 2)
                return pair[Current == PhotoLang.En ? 1 : 0];
            return key;
        }
    }
}
