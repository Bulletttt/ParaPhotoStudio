// PhotoStudioIcons.cs —— v1.2.0 2x 抗锯齿程序化矢量图标、相机光圈徽标、大色块圆角片与彩虹色相条
// 所有图标均为纯白 + 柔和抗锯齿 Alpha（可随 GUI.color 动态着色），零外部图片依赖。
using System;
using UnityEngine;

namespace ParaPhotoStudio
{
    public static class PhotoStudioIcons
    {
        public static Texture2D LogoAperture;
        public static Texture2D RailStage;
        public static Texture2D RailChar;
        public static Texture2D RailPose;
        public static Texture2D RailLight;
        public static Texture2D RailGaze;
        public static Texture2D RailSettings;

        public static Texture2D IconSave;
        public static Texture2D IconClose;
        public static Texture2D IconEyeOn;
        public static Texture2D IconEyeOff;
        public static Texture2D IconCutout;

        public static Texture2D HueBar;
        public static Texture2D SwatchFill;
        public static Texture2D SwatchRing;

        private static bool _ready = false;

        public static void EnsureInitialized()
        {
            if (_ready && LogoAperture != null && HueBar != null) return;
            _ready = true;

            LogoAperture = BuildLogoAperture(72);
            RailStage = BuildRailStage(44);
            RailChar = BuildRailChar(44);
            RailPose = BuildRailPose(44);
            RailLight = BuildRailLight(44);
            RailGaze = BuildRailGaze(44);
            RailSettings = BuildRailSettings(44);

            IconSave = BuildIconSave(36);
            IconClose = BuildIconClose(36);
            IconEyeOn = BuildIconEye(40, false);
            IconEyeOff = BuildIconEye(40, true);
            IconCutout = BuildIconCutout(36);

            HueBar = BuildHueBar(256, 16);
            SwatchFill = BuildRoundedRectTex(48, 32, 7f, false);
            SwatchRing = BuildRoundedRectTex(48, 32, 7f, true);
        }

        private static void SafeDestroyTex(ref Texture2D tex)
        {
            if (tex != null)
            {
                try { UnityEngine.Object.Destroy(tex); } catch { }
                tex = null;
            }
        }

        public static void Dispose()
        {
            SafeDestroyTex(ref LogoAperture);
            SafeDestroyTex(ref RailStage);
            SafeDestroyTex(ref RailChar);
            SafeDestroyTex(ref RailPose);
            SafeDestroyTex(ref RailLight);
            SafeDestroyTex(ref RailGaze);
            SafeDestroyTex(ref RailSettings);
            SafeDestroyTex(ref IconSave);
            SafeDestroyTex(ref IconClose);
            SafeDestroyTex(ref IconEyeOn);
            SafeDestroyTex(ref IconEyeOff);
            SafeDestroyTex(ref IconCutout);
            SafeDestroyTex(ref HueBar);
            SafeDestroyTex(ref SwatchFill);
            SafeDestroyTex(ref SwatchRing);
            _ready = false;
        }

        // ==================== SDF 抗锯齿几何基元 ====================

        private static float SmoothStep(float e0, float e1, float x)
        {
            float t = Mathf.Clamp01((x - e0) / Mathf.Max(0.0001f, e1 - e0));
            return t * t * (3f - 2f * t);
        }

        private static float StrokeAlpha(float dist, float halfWidth, float aa)
        {
            return 1f - SmoothStep(halfWidth - aa, halfWidth + aa, dist);
        }

        private static float FillAlpha(float signedDist, float aa)
        {
            return 1f - SmoothStep(-aa, aa, signedDist);
        }

        private static float DistSeg(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 pa = p - a;
            Vector2 ba = b - a;
            float h = Mathf.Clamp01(Vector2.Dot(pa, ba) / Mathf.Max(0.00001f, Vector2.Dot(ba, ba)));
            return (pa - ba * h).magnitude;
        }

        private static float DistRoundBox(Vector2 p, Vector2 center, Vector2 halfSize, float radius)
        {
            Vector2 q = new Vector2(Mathf.Abs(p.x - center.x), Mathf.Abs(p.y - center.y)) - (halfSize - new Vector2(radius, radius));
            float outside = new Vector2(Mathf.Max(q.x, 0f), Mathf.Max(q.y, 0f)).magnitude;
            float inside = Mathf.Min(Mathf.Max(q.x, q.y), 0f);
            return outside + inside - radius;
        }

        private static float DistRing(Vector2 p, Vector2 center, float radius)
        {
            return Mathf.Abs((p - center).magnitude - radius);
        }

        private static Texture2D MakeTex(int w, int h, Color[] px)
        {
            Texture2D t = new Texture2D(w, h, TextureFormat.RGBA32, false);
            t.wrapMode = TextureWrapMode.Clamp;
            t.filterMode = FilterMode.Bilinear;
            t.SetPixels(px);
            t.Apply(false, true);
            return t;
        }

        // 1) 极简取景框品牌徽标（徕卡旁轴风 3:2 细圆角框 + 中心青色对焦点，纯浮空零冗余外框）
        private static Texture2D BuildLogoAperture(int s)
        {
            Color[] px = new Color[s * s];
            float inv = 1f / s;
            float aa = 1.25f * inv;
            Color cyan = new Color(0.22f, 0.74f, 0.97f, 1f);
            Color white = new Color(0.95f, 0.97f, 0.99f, 1f);

            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    Vector2 p = new Vector2(((x + 0.5f) * inv) * 2f - 1f, ((y + 0.5f) * inv) * 2f - 1f);
                    float dFrame = Mathf.Abs(DistRoundBox(p, Vector2.zero, new Vector2(0.64f, 0.47f), 0.195f));
                    float aFrame = StrokeAlpha(dFrame, 0.058f, aa * 1.4f);

                    float aDot = FillAlpha(p.magnitude - 0.128f, aa * 1.4f);

                    float aTot = Mathf.Clamp01(aFrame + aDot * (1f - aFrame));
                    Color col = Color.clear;
                    if (aTot > 0.001f)
                    {
                        float wMix = aFrame / Mathf.Max(0.001f, aFrame + aDot);
                        col = Color.Lerp(cyan, white, wMix);
                        col.a = aTot;
                    }
                    px[y * s + x] = col;
                }
            }
            return MakeTex(s, s, px);
        }

        // 2) 舞台/镜头图标：极简相机轮廓 + 圆形镜头
        private static Texture2D BuildRailStage(int s)
        {
            Color[] px = new Color[s * s];
            float inv = 1f / s;
            float aa = 1.4f * inv;
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    Vector2 p = new Vector2(((x + 0.5f) * inv) * 2f - 1f, ((y + 0.5f) * inv) * 2f - 1f);
                    float dBody = Mathf.Abs(DistRoundBox(p, new Vector2(0f, -0.07f), new Vector2(0.74f, 0.48f), 0.16f));
                    float dTop = DistSeg(p, new Vector2(-0.28f, 0.41f), new Vector2(-0.18f, 0.57f));
                    dTop = Mathf.Min(dTop, DistSeg(p, new Vector2(-0.18f, 0.57f), new Vector2(0.18f, 0.57f)));
                    dTop = Mathf.Min(dTop, DistSeg(p, new Vector2(0.18f, 0.57f), new Vector2(0.28f, 0.41f)));
                    float dLens = DistRing(p, new Vector2(0f, -0.07f), 0.25f);
                    float d = Mathf.Min(Mathf.Min(dBody, dTop), dLens);
                    float a = StrokeAlpha(d, 0.068f, aa);
                    px[y * s + x] = new Color(1f, 1f, 1f, a);
                }
            }
            return MakeTex(s, s, px);
        }

        // 3) 人物图标：圆头 + 柔肩弧线
        private static Texture2D BuildRailChar(int s)
        {
            Color[] px = new Color[s * s];
            float inv = 1f / s;
            float aa = 1.4f * inv;
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    Vector2 p = new Vector2(((x + 0.5f) * inv) * 2f - 1f, ((y + 0.5f) * inv) * 2f - 1f);
                    float dHead = DistRing(p, new Vector2(0f, 0.34f), 0.28f);
                    // 下半身肩拱弧线
                    Vector2 sp = new Vector2(p.x, (p.y + 0.66f) * 1.15f);
                    float dArc = DistRing(sp, Vector2.zero, 0.66f);
                    if (p.y < -0.66f) dArc = Mathf.Min((p - new Vector2(-0.66f, -0.66f)).magnitude, (p - new Vector2(0.66f, -0.66f)).magnitude);
                    float dBase = DistSeg(p, new Vector2(-0.66f, -0.66f), new Vector2(0.66f, -0.66f));
                    float d = Mathf.Min(dHead, Mathf.Min(dArc, dBase));
                    float a = StrokeAlpha(d, 0.068f, aa);
                    px[y * s + x] = new Color(1f, 1f, 1f, a);
                }
            }
            return MakeTex(s, s, px);
        }

        // 4) 姿势图标：3D 关节人偶火柴人
        private static Texture2D BuildRailPose(int s)
        {
            Color[] px = new Color[s * s];
            float inv = 1f / s;
            float aa = 1.4f * inv;
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    Vector2 p = new Vector2(((x + 0.5f) * inv) * 2f - 1f, ((y + 0.5f) * inv) * 2f - 1f);
                    float dHead = DistRing(p, new Vector2(0f, 0.58f), 0.17f);
                    float d = dHead;
                    d = Mathf.Min(d, DistSeg(p, new Vector2(0f, 0.40f), new Vector2(0f, -0.10f)));       // 脊柱
                    d = Mathf.Min(d, DistSeg(p, new Vector2(-0.56f, 0.24f), new Vector2(0f, 0.30f)));   // 左臂微扬
                    d = Mathf.Min(d, DistSeg(p, new Vector2(0f, 0.30f), new Vector2(0.52f, 0.46f)));    // 右臂上举
                    d = Mathf.Min(d, DistSeg(p, new Vector2(0f, -0.10f), new Vector2(-0.36f, -0.74f))); // 左腿
                    d = Mathf.Min(d, DistSeg(p, new Vector2(0f, -0.10f), new Vector2(0.36f, -0.74f)));  // 右腿
                    float a = StrokeAlpha(d, 0.068f, aa);
                    px[y * s + x] = new Color(1f, 1f, 1f, a);
                }
            }
            return MakeTex(s, s, px);
        }

        // 5) 光色图标：太阳核心 + 8 道短光线
        private static Texture2D BuildRailLight(int s)
        {
            Color[] px = new Color[s * s];
            float inv = 1f / s;
            float aa = 1.4f * inv;
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    Vector2 p = new Vector2(((x + 0.5f) * inv) * 2f - 1f, ((y + 0.5f) * inv) * 2f - 1f);
                    float d = DistRing(p, Vector2.zero, 0.32f);
                    for (int k = 0; k < 8; k++)
                    {
                        float ang = k * (Mathf.PI * 0.25f);
                        Vector2 dir = new Vector2(Mathf.Cos(ang), Mathf.Sin(ang));
                        d = Mathf.Min(d, DistSeg(p, dir * 0.54f, dir * 0.76f));
                    }
                    float a = StrokeAlpha(d, 0.066f, aa);
                    px[y * s + x] = new Color(1f, 1f, 1f, a);
                }
            }
            return MakeTex(s, s, px);
        }

        // 6) 注视 / 显隐小眼睛图标
        private static Texture2D BuildRailGaze(int s)
        {
            return BuildIconEye(s, false);
        }

        // 7) 设置齿轮图标（极简同口径线框：中心圆环 + 外环 + 6 枚对称圆头齿）
        private static Texture2D BuildRailSettings(int s)
        {
            Color[] px = new Color[s * s];
            float inv = 1f / s;
            float aa = 1.4f * inv;
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    Vector2 p = new Vector2(((x + 0.5f) * inv) * 2f - 1f, ((y + 0.5f) * inv) * 2f - 1f);
                    float d = Mathf.Min(DistRing(p, Vector2.zero, 0.23f), DistRing(p, Vector2.zero, 0.52f));
                    for (int k = 0; k < 6; k++)
                    {
                        float ang = k * (Mathf.PI / 3f) + (Mathf.PI * 0.5f);
                        Vector2 dir = new Vector2(Mathf.Cos(ang), Mathf.Sin(ang));
                        d = Mathf.Min(d, DistSeg(p, dir * 0.54f, dir * 0.76f));
                    }
                    float a = StrokeAlpha(d, 0.068f, aa);
                    px[y * s + x] = new Color(1f, 1f, 1f, a);
                }
            }
            return MakeTex(s, s, px);
        }

        private static Texture2D BuildIconEye(int s, bool slashed)
        {
            Color[] px = new Color[s * s];
            float inv = 1f / s;
            float aa = 1.5f * inv;
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    Vector2 p = new Vector2(((x + 0.5f) * inv) * 2f - 1f, ((y + 0.5f) * inv) * 2f - 1f);
                    // 杏仁眼廓：上下两段圆弧相交
                    Vector2 cTop = new Vector2(0f, -0.68f);
                    Vector2 cBot = new Vector2(0f, 0.68f);
                    float rArc = 1.06f;
                    float dEye = 10f;
                    if (Mathf.Abs(p.x) <= 0.82f)
                    {
                        if (p.y >= 0f) dEye = Mathf.Abs((p - cTop).magnitude - rArc);
                        else dEye = Mathf.Abs((p - cBot).magnitude - rArc);
                    }
                    else
                    {
                        dEye = Mathf.Min((p - new Vector2(-0.81f, 0f)).magnitude, (p - new Vector2(0.81f, 0f)).magnitude);
                    }
                    float dPupil = DistRing(p, Vector2.zero, 0.21f);
                    float d = Mathf.Min(dEye, dPupil);
                    if (slashed)
                        d = Mathf.Min(d, DistSeg(p, new Vector2(-0.68f, -0.58f), new Vector2(0.68f, 0.58f)));

                    float a = StrokeAlpha(d, 0.072f, aa);
                    if (!slashed)
                        a = Mathf.Max(a, FillAlpha(p.magnitude - 0.09f, aa));
                    px[y * s + x] = new Color(1f, 1f, 1f, a);
                }
            }
            return MakeTex(s, s, px);
        }

        // 7) 机位保存书签图标（彻底取代单字 "存"！）
        private static Texture2D BuildIconSave(int s)
        {
            Color[] px = new Color[s * s];
            float inv = 1f / s;
            float aa = 1.5f * inv;
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    Vector2 p = new Vector2(((x + 0.5f) * inv) * 2f - 1f, ((y + 0.5f) * inv) * 2f - 1f);
                    float d = 10f;
                    // 精致圆角丝带书签轮廓
                    d = Mathf.Min(d, DistSeg(p, new Vector2(-0.46f, 0.64f), new Vector2(0.46f, 0.64f)));
                    d = Mathf.Min(d, DistSeg(p, new Vector2(-0.46f, 0.64f), new Vector2(-0.46f, -0.66f)));
                    d = Mathf.Min(d, DistSeg(p, new Vector2(0.46f, 0.64f), new Vector2(0.46f, -0.66f)));
                    d = Mathf.Min(d, DistSeg(p, new Vector2(-0.46f, -0.66f), new Vector2(0f, -0.26f)));
                    d = Mathf.Min(d, DistSeg(p, new Vector2(0.46f, -0.66f), new Vector2(0f, -0.26f)));
                    float a = StrokeAlpha(d, 0.082f, aa);
                    px[y * s + x] = new Color(1f, 1f, 1f, a);
                }
            }
            return MakeTex(s, s, px);
        }

        // 8) 极简细线 × 图标
        private static Texture2D BuildIconClose(int s)
        {
            Color[] px = new Color[s * s];
            float inv = 1f / s;
            float aa = 1.6f * inv;
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    Vector2 p = new Vector2(((x + 0.5f) * inv) * 2f - 1f, ((y + 0.5f) * inv) * 2f - 1f);
                    float d = Mathf.Min(
                        DistSeg(p, new Vector2(-0.46f, -0.46f), new Vector2(0.46f, 0.46f)),
                        DistSeg(p, new Vector2(-0.46f, 0.46f), new Vector2(0.46f, -0.46f)));
                    float a = StrokeAlpha(d, 0.088f, aa);
                    px[y * s + x] = new Color(1f, 1f, 1f, a);
                }
            }
            return MakeTex(s, s, px);
        }

        // 9) 透明抠图图标（前景小人/方框 + 后景虚线透明格）
        private static Texture2D BuildIconCutout(int s)
        {
            Color[] px = new Color[s * s];
            float inv = 1f / s;
            float aa = 1.5f * inv;
            for (int y = 0; y < s; y++)
            {
                for (int x = 0; x < s; x++)
                {
                    Vector2 p = new Vector2(((x + 0.5f) * inv) * 2f - 1f, ((y + 0.5f) * inv) * 2f - 1f);
                    // 右上前景方框 + 左下镂空轮廓框（清晰传达「抠图/分层」视觉语义）
                    float dFront = Mathf.Abs(DistRoundBox(p, new Vector2(0.18f, 0.18f), new Vector2(0.44f, 0.44f), 0.12f));
                    float dBack = Mathf.Abs(DistRoundBox(p, new Vector2(-0.18f, -0.18f), new Vector2(0.44f, 0.44f), 0.12f));
                    float inFront = FillAlpha(DistRoundBox(p, new Vector2(0.18f, 0.18f), new Vector2(0.44f, 0.44f), 0.12f), aa);
                    float aFront = StrokeAlpha(dFront, 0.08f, aa);
                    float aBack = StrokeAlpha(dBack, 0.07f, aa) * (1f - inFront * 0.85f) * 0.72f;
                    // 前景框内加一个微简人像点
                    float aDot = FillAlpha((p - new Vector2(0.18f, 0.24f)).magnitude - 0.12f, aa) * 0.85f;
                    float a = Mathf.Clamp01(Mathf.Max(aFront, Mathf.Max(aBack, aDot)));
                    px[y * s + x] = new Color(1f, 1f, 1f, a);
                }
            }
            return MakeTex(s, s, px);
        }

        // 10) 真·彩虹渐变色相滑条 (HSV Hue 0..1)
        private static Texture2D BuildHueBar(int w, int h)
        {
            Color[] px = new Color[w * h];
            float rad = h * 0.48f;
            Vector2 center = new Vector2(w * 0.5f, h * 0.5f);
            Vector2 half = new Vector2(w * 0.5f, h * 0.5f);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float hue = (float)x / Mathf.Max(1, w - 1);
                    Color c = Color.HSVToRGB(hue, 0.88f, 0.96f);
                    float sd = DistRoundBox(new Vector2(x + 0.5f, y + 0.5f), center, half, rad);
                    c.a = FillAlpha(sd, 1.0f);
                    px[y * w + x] = c;
                }
            }
            return MakeTex(w, h, px);
        }

        // 11) 圆角大色块色板贴图（填充 / 选中高亮框）
        private static Texture2D BuildRoundedRectTex(int w, int h, float rad, bool ringOnly)
        {
            Color[] px = new Color[w * h];
            Vector2 center = new Vector2(w * 0.5f, h * 0.5f);
            Vector2 half = new Vector2(w * 0.5f - 1f, h * 0.5f - 1f);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float sd = DistRoundBox(new Vector2(x + 0.5f, y + 0.5f), center, half, rad);
                    float a = ringOnly ? StrokeAlpha(Mathf.Abs(sd + 1.0f), 1.45f, 0.9f) : FillAlpha(sd, 0.9f);
                    px[y * w + x] = new Color(1f, 1f, 1f, a);
                }
            }
            return MakeTex(w, h, px);
        }
    }
}
