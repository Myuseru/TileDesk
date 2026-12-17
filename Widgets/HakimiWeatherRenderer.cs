using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace TileDesk
{
    internal enum HakimiWeatherKind
    {
        Sunny,
        Cloudy,
        Rain,
        Storm,
        Snow,
        Night
    }

    /// <summary>
    /// 纯 GDI+ 矢量动态二头身「Gemini 哈基米」天气精灵渲染器（零外部素材、零 WebView、任意 DPI 矢量锐利）：
    ///   · 逻辑画布 140×140，自动等比缩放绘制到右下角时钟天气旁；
    ///   · 6 态天气联动：晴天（ω 猫嘴 + 扁平旋转小太阳）、多云（怀抱微笑云）、下雨（星空小伞 + 渐隐斜雨）、
    ///     雷阵雨（标准 の 字回旋晕晕眼 + 轻抖 + 闪电）、下雪（流苏针织围巾 + 渐隐飘雪）、夜间晴（香睡鼻涕泡 + 弯月 Zzz）；
    ///   · 清透低饱和日系莫兰迪粉彩色阶 + 5 层琉璃异色瞳 + 垂坠柔卷尖梢长发 + 精细 M 型空气刘海与抱脸侧鬓。
    /// </summary>
    internal static class HakimiWeatherRenderer
    {
        private static readonly Color Ink = Color.FromArgb(255, 70, 58, 99);       // #463A63 温润灰紫靛
        private static readonly Color HairInk = Color.FromArgb(255, 82, 71, 120);  // #524778 发廓线
        private static readonly Color LashInk = Color.FromArgb(255, 62, 47, 86);   // #3E2F56 柔睫毛
        private static readonly Color MouthInk = Color.FromArgb(255, 110, 78, 107);// #6E4E6B 嘴线

        public static HakimiWeatherKind ResolveWeatherKind(string descEn, string descZh, DateTime localNow)
        {
            string s = ((descEn ?? "") + " " + (descZh ?? "")).ToLowerInvariant();
            if (s.Contains("thunder") || s.Contains("storm") || s.Contains("雷"))
                return HakimiWeatherKind.Storm;
            if (s.Contains("snow") || s.Contains("sleet") || s.Contains("blizzard") || s.Contains("ice") || s.Contains("雪") || s.Contains("冰"))
                return HakimiWeatherKind.Snow;
            if (s.Contains("rain") || s.Contains("drizzle") || s.Contains("shower") || s.Contains("雨"))
                return HakimiWeatherKind.Rain;
            if (s.Contains("cloud") || s.Contains("overcast") || s.Contains("fog") || s.Contains("mist") || s.Contains("haze") ||
                s.Contains("云") || s.Contains("阴") || s.Contains("雾") || s.Contains("霾"))
                return HakimiWeatherKind.Cloudy;

            bool isNight = localNow.Hour >= 19 || localNow.Hour < 6;
            return isNight ? HakimiWeatherKind.Night : HakimiWeatherKind.Sunny;
        }

        public static void Draw(Graphics g, float x, float y, float size, HakimiWeatherKind kind, double timeSec)
        {
            if (size <= 4f) return;
            var rootState = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TranslateTransform(x, y);
                float k = size / 140f;
                g.ScaleTransform(k, k);

                float t = (float)timeSec;
                bool isSunny = kind == HakimiWeatherKind.Sunny;
                bool isCloudy = kind == HakimiWeatherKind.Cloudy;
                bool isRain = kind == HakimiWeatherKind.Rain;
                bool isStorm = kind == HakimiWeatherKind.Storm;
                bool isSnow = kind == HakimiWeatherKind.Snow;
                bool isNight = kind == HakimiWeatherKind.Night;

                using var hairG = MakeGrad4(0, 22, 0, 118,
                    Color.FromArgb(255, 155, 174, 230), 0f,
                    Color.FromArgb(255, 182, 167, 224), 0.48f,
                    Color.FromArgb(255, 223, 184, 220), 0.85f,
                    Color.FromArgb(255, 239, 205, 231), 1f);
                using var hairDeep = MakeGrad3(0, 52, 0, 116,
                    Color.FromArgb(255, 123, 141, 196), 0f,
                    Color.FromArgb(255, 150, 136, 196), 0.52f,
                    Color.FromArgb(255, 194, 150, 196), 1f);
                using var hairWave = MakeGrad3(0, 52, 0, 118,
                    Color.FromArgb(255, 159, 178, 232), 0f,
                    Color.FromArgb(255, 186, 170, 226), 0.48f,
                    Color.FromArgb(255, 239, 201, 230), 1f);
                using var skinG = new LinearGradientBrush(new PointF(0, 40), new PointF(0, 89),
                    Color.FromArgb(255, 252, 244, 238), Color.FromArgb(255, 247, 227, 218));

                // 主体整体动画（雷阵雨轻微高频发抖，其余轻柔呼吸起伏）
                var bodyState = g.Save();
                if (isStorm)
                {
                    float sx = (float)Math.Sin(t * 42.0) * 0.95f;
                    float sy = (float)Math.Cos(t * 36.0) * 0.35f;
                    g.TranslateTransform(sx, sy);
                }
                else
                {
                    float bob = (float)(Math.Sin(t * (Math.PI * 2.0 / 2.6)) * 0.5 - 0.5) * 2.6f;
                    float rot = (float)(Math.Sin(t * (Math.PI * 2.0 / 2.6)) * 0.5 + 0.5) * 0.85f;
                    g.TranslateTransform(70f, 104f + bob);
                    g.RotateTransform(rot);
                    g.TranslateTransform(-70f, -104f);
                }

                // 1) 摇摆渐变毛茸茸小猫尾
                DrawTail(g, t);

                // 2) 垂坠柔卷双层长发（自然垂落 + S 型柔卷感 + 纤细弯月尖梢）
                DrawBackHair(g, t, hairG, hairDeep, hairWave);

                // 3) 娇小二头身星光燕尾小裙 + 袜靴
                DrawOutfitAndLegs(g);

                // 4) 天气联动手臂 + 下雪流苏针织围巾
                DrawArms(g, kind);
                if (isSnow) DrawScarf(g);

                // 5) 双侧螺旋丸子发髻
                DrawHairBuns(g, hairG);

                // 6) 毛茸茸蓝粉白猫耳（右耳偶发微抖）
                DrawCatEars(g, t);

                // 7) 柔美月牙弯呆毛
                DrawAhoge(g, t);

                // 8) 头部底廓 + 温润立体小圆脸 + 腮红 + 额头刘海柔影
                DrawHeadAndFaceBase(g, hairG, skinG);

                // 9) 5 层清透琉璃异色瞳（或雷雨の字回旋眼 / 夜间闭眼）+ 鼻点 + 表情嘴
                DrawEyesAndMouth(g, kind, t);

                // 10) 双层抱脸内扣侧鬓 + 7 缕精细 M 型空气刘海 + 天使光环高光
                DrawFrontHairAndBangs(g, hairG);

                // 11) 珠光彩虹四角星发夹 + 小闪星
                DrawStarClip(g, t);

                g.Restore(bodyState);

                // 12) 天气前景特效层（扁平旋转小太阳 / 微笑云 / 星空伞+渐隐雨 / 乌云闪电 / 渐隐雪花 / 弯月 Zzz）
                DrawWeatherEffects(g, kind, t);
            }
            finally
            {
                g.Restore(rootState);
            }
        }

        // ================================================================
        //  角色分层绘制
        // ================================================================

        private static void DrawTail(Graphics g, float t)
        {
            float ang = (float)(Math.Sin(t * (Math.PI * 2.0 / 2.2)) * 8.0 + 2.0);
            var st = g.Save();
            g.TranslateTransform(54f, 108f);
            g.RotateTransform(ang);
            g.TranslateTransform(-54f, -108f);
            using var p = new GraphicsPath();
            p.AddBezier(56, 108, 41, 111, 33, 121, 41, 124.5f);
            p.AddBezier(41, 124.5f, 47, 126.8f, 52, 120, 50.5f, 114);
            using var pOut = RoundPen(Ink, 6.8f);
            using var tBr = new LinearGradientBrush(new PointF(34, 108), new PointF(56, 126),
                Color.FromArgb(255, 155, 174, 230), Color.FromArgb(255, 232, 191, 224));
            using var pIn = RoundPen(tBr, 4.2f);
            g.DrawPath(pOut, p);
            g.DrawPath(pIn, p);
            g.Restore(st);
        }

        private static void DrawBackHair(Graphics g, float t, Brush hairG, Brush hairDeep, Brush hairWave)
        {
            using var penDeep = RoundPen(HairInk, 1.35f);
            using var penWave = RoundPen(HairInk, 1.3f);
            using var penShadow = RoundPen(Color.FromArgb(115, 140, 123, 184), 0.9f);
            using var penHi = RoundPen(Color.FromArgb(122, 255, 255, 255), 0.95f);

            // 底层自然垂坠暗部背发（下缘收出柔和尖梢缺口）
            using (var deep = new GraphicsPath())
            {
                deep.AddBezier(43, 56, 35, 70, 32, 88, 34, 103);
                deep.AddLine(34, 103, 37, 112);
                deep.AddBezier(37, 112, 41, 107, 43, 103, 45, 107);
                deep.AddLine(45, 107, 49, 113);
                deep.AddBezier(49, 113, 53, 109, 56, 105, 60, 107);
                deep.AddLine(60, 107, 80, 107);
                deep.AddBezier(80, 107, 84, 105, 87, 109, 91, 113);
                deep.AddLine(91, 113, 95, 107);
                deep.AddBezier(95, 107, 97, 103, 99, 107, 103, 112);
                deep.AddLine(103, 112, 106, 103);
                deep.AddBezier(106, 103, 108, 88, 105, 70, 97, 56);
                deep.CloseFigure();
                g.FillPath(hairDeep, deep);
                g.DrawPath(penDeep, deep);
            }

            float sway = (float)(Math.Sin(t * (Math.PI * 2.0 / 3.1)) * 0.5 + 0.5) * 2.1f;

            // 左右镜像绘制垂坠柔卷三缕波浪长发（保持自然垂坠 A 字轮廓 + 纤细弯月尖梢 + 柔美 S 卷度！）
            for (int side = -1; side <= 1; side += 2)
            {
                var st = g.Save();
                float pivX = side < 0 ? 42f : 98f;
                g.TranslateTransform(pivX, 62f);
                g.RotateTransform(side < 0 ? sway : -sway);
                g.TranslateTransform(-pivX, -62f);
                if (side > 0)
                {
                    g.TranslateTransform(140f, 0f);
                    g.ScaleTransform(-1f, 1f);
                }

                // 1) 外侧垂坠柔卷长发（腰部内收再向外柔和卷起，发梢收出灵动微翘尖！）
                using (var w1 = new GraphicsPath())
                {
                    w1.AddBezier(43, 56, 33, 63, 29, 73, 35, 81);
                    w1.AddBezier(35, 81, 28, 88, 25, 97, 22, 105);
                    w1.AddBezier(22, 105, 29, 106, 36, 100, 39, 92);
                    w1.AddBezier(39, 92, 36, 85, 42, 75, 46, 59);
                    w1.CloseFigure();
                    g.FillPath(hairWave, w1);
                    g.DrawPath(penWave, w1);
                }

                // 2) 中股主 S 型卷发（清晰柔美 S 波浪起伏，发尾向内轻卷收尖！）
                using (var w2 = new GraphicsPath())
                {
                    w2.AddBezier(47, 61, 38, 69, 34, 79, 41, 88);
                    w2.AddBezier(41, 88, 34, 96, 33, 106, 29, 114);
                    w2.AddBezier(29, 114, 37, 113, 44, 107, 47, 97);
                    w2.AddBezier(47, 97, 43, 89, 51, 77, 50, 62);
                    w2.CloseFigure();
                    g.FillPath(hairWave, w2);
                    g.DrawPath(penWave, w2);
                }

                // 3) 内贴肩小卷尖梢发尾
                using (var w3 = new GraphicsPath())
                {
                    w3.AddBezier(51, 74, 45, 83, 45, 94, 49, 102);
                    w3.AddBezier(49, 102, 47, 108, 45, 112, 42, 116);
                    w3.AddBezier(42, 116, 49, 114, 55, 107, 56, 98);
                    w3.AddBezier(56, 98, 54, 89, 56, 81, 55, 74);
                    w3.CloseFigure();
                    g.FillPath(hairG, w3);
                    g.DrawPath(penWave, w3);
                }

                // S 卷发折光暗部弯影 + 顺滑丝光曲线（强化“卷发”立体感！）
                using (var sh = new GraphicsPath())
                {
                    sh.AddBezier(36, 79, 31, 86, 30, 95, 27, 101);
                    sh.StartFigure();
                    sh.AddBezier(42, 87, 37, 95, 37, 104, 34, 110);
                    g.DrawPath(penShadow, sh);
                }
                using (var hi = new GraphicsPath())
                {
                    hi.AddBezier(34, 67, 31, 75, 37, 84, 31, 96);
                    hi.StartFigure();
                    hi.AddBezier(44, 72, 39, 82, 45, 91, 40, 104);
                    g.DrawPath(penHi, hi);
                }

                g.Restore(st);
            }
        }

        private static void DrawOutfitAndLegs(Graphics g)
        {
            using var pInk = RoundPen(Ink, 1.35f);
            using var pInkThin = RoundPen(Ink, 0.85f);
            using var skinBr = new SolidBrush(Color.FromArgb(255, 251, 229, 220));
            using var whiteBr = new SolidBrush(Color.FromArgb(255, 250, 248, 252));
            using var bootBr = new SolidBrush(Color.FromArgb(255, 52, 53, 94));
            using var tailDressBr = new SolidBrush(Color.FromArgb(255, 48, 50, 90));
            using var dressBr = new SolidBrush(Color.FromArgb(255, 51, 54, 96));
            using var starTinyBr = new SolidBrush(Color.FromArgb(255, 230, 236, 250));
            using var goldPen = RoundPen(Color.FromArgb(220, 232, 210, 152), 1.05f);

            // 小腿 + 白袜 + 圆头深蓝小靴
            for (int side = 0; side < 2; side++)
            {
                float lx = side == 0 ? 59.5f : 73.3f;
                using var leg = RoundedRect(new RectangleF(lx, 109, 7.2f, 12), 3.2f);
                g.FillPath(skinBr, leg);
                g.DrawPath(pInk, leg);

                float sx = side == 0 ? 58.5f : 72.2f;
                using var sock = new GraphicsPath();
                sock.AddLine(sx, 114, sx + 9.3f, 114);
                sock.AddLine(sx + 9.3f, 114, sx + 9.3f, 122.5f);
                sock.AddBezier(sx + 9.3f, 122.5f, sx + 6.2f, 124.5f, sx + 3.1f, 124.5f, sx, 122.5f);
                sock.CloseFigure();
                g.FillPath(whiteBr, sock);
                g.DrawPath(pInk, sock);

                float bx = side == 0 ? 62.8f : 77.2f;
                g.FillEllipse(bootBr, bx - 5.5f, 124f - 3.3f, 11f, 6.6f);
                g.DrawEllipse(pInk, bx - 5.5f, 124f - 3.3f, 11f, 6.6f);
            }

            // 星光燕尾后摆 + 金细线 + 末梢小星坠
            using (var swL = new GraphicsPath())
            {
                swL.AddBezier(56, 97, 46, 104, 41, 112, 37, 119);
                swL.AddBezier(37, 119, 45, 117, 51, 112, 56, 108);
                swL.CloseFigure();
                g.FillPath(tailDressBr, swL);
                g.DrawPath(pInk, swL);
            }
            using (var swR = new GraphicsPath())
            {
                swR.AddBezier(84, 97, 94, 104, 99, 112, 103, 119);
                swR.AddBezier(103, 119, 95, 117, 89, 112, 84, 108);
                swR.CloseFigure();
                g.FillPath(tailDressBr, swR);
                g.DrawPath(pInk, swR);
            }
            g.DrawLine(goldPen, 40, 116, 54, 103);
            g.DrawLine(goldPen, 100, 116, 86, 103);
            DrawFourStar(g, 37f, 120.5f, 4.5f, 1.4f, starTinyBr, pInkThin);
            DrawFourStar(g, 103f, 120.5f, 4.5f, 1.4f, starTinyBr, pInkThin);

            // 奶白蓬蓬内衬裙 + 褶皱微影
            using (var petti = new GraphicsPath())
            {
                petti.AddBezier(53, 106, 59, 111, 65, 111, 70, 109);
                petti.AddBezier(70, 109, 75, 111, 81, 111, 87, 106);
                petti.AddLine(87, 106, 89, 111);
                petti.AddBezier(89, 111, 76, 116, 64, 116, 51, 111);
                petti.CloseFigure();
                g.FillPath(whiteBr, petti);
                g.DrawPath(pInk, petti);
            }
            using (var foldPen = RoundPen(Color.FromArgb(255, 210, 203, 230), 0.9f))
            {
                g.DrawLine(foldPen, 62, 110, 62, 113.5f);
                g.DrawLine(foldPen, 78, 110, 78, 113.5f);
            }

            // 灰调午夜靛主裙身 + 领口金边 + 胸前浅冰蓝星纹 + 柔紫腰带
            using (var skirt = new GraphicsPath())
            {
                skirt.AddLine(58, 87, 82, 87);
                skirt.AddLine(82, 87, 88, 107);
                skirt.AddBezier(88, 107, 76, 111, 64, 111, 52, 107);
                skirt.CloseFigure();
                g.FillPath(dressBr, skirt);
                g.DrawPath(pInk, skirt);
            }
            g.DrawLines(goldPen, new[] { new PointF(62, 88), new PointF(70, 95), new PointF(78, 88) });
            using (var chestStar = new SolidBrush(Color.FromArgb(255, 201, 220, 245)))
                DrawFourStar(g, 70f, 93.5f, 5.1f, 1.8f, chestStar, null);
            using (var beltPen = RoundPen(Color.FromArgb(255, 159, 142, 201), 2.2f))
                g.DrawBezier(beltPen, 56, 100, 65, 103.5f, 75, 103.5f, 84, 100);
            g.DrawBezier(goldPen, 54, 105, 65, 109.2f, 75, 109.2f, 86, 105);
            using (var creasePen = RoundPen(Color.FromArgb(165, 38, 40, 74), 0.9f))
            {
                g.DrawLine(creasePen, 63, 103, 61.5f, 107.5f);
                g.DrawLine(creasePen, 77, 103, 78.5f, 107.5f);
            }
        }

        private static void DrawArms(Graphics g, HakimiWeatherKind kind)
        {
            using var pInk = RoundPen(Ink, 1.35f);
            using var sleeveBr = new SolidBrush(Color.FromArgb(255, 250, 248, 252));
            using var skinBr = new SolidBrush(Color.FromArgb(255, 251, 229, 220));
            using var foldPen = RoundPen(Color.FromArgb(255, 199, 191, 224), 1.05f);

            if (kind == HakimiWeatherKind.Sunny)
            {
                using (var al = new GraphicsPath())
                {
                    al.AddBezier(56, 90, 46, 86, 38, 80, 35, 72);
                    al.AddBezier(35, 72, 32, 73, 31, 78, 34, 82);
                    al.AddBezier(34, 82, 39, 89, 47, 94, 55, 96);
                    al.CloseFigure();
                    g.FillPath(sleeveBr, al); g.DrawPath(pInk, al);
                }
                g.DrawBezier(foldPen, 38, 77, 42, 82, 47, 86, 52, 88);
                g.FillEllipse(skinBr, 34.5f - 3.4f, 70.5f - 3.4f, 6.8f, 6.8f);
                g.DrawEllipse(pInk, 34.5f - 3.4f, 70.5f - 3.4f, 6.8f, 6.8f);

                using (var ar = new GraphicsPath())
                {
                    ar.AddBezier(84, 90, 94, 86, 102, 80, 105, 72);
                    ar.AddBezier(105, 72, 108, 73, 109, 78, 106, 82);
                    ar.AddBezier(106, 82, 101, 89, 93, 94, 85, 96);
                    ar.CloseFigure();
                    g.FillPath(sleeveBr, ar); g.DrawPath(pInk, ar);
                }
                g.DrawBezier(foldPen, 102, 77, 98, 82, 93, 86, 88, 88);
                g.FillEllipse(skinBr, 105.5f - 3.4f, 70.5f - 3.4f, 6.8f, 6.8f);
                g.DrawEllipse(pInk, 105.5f - 3.4f, 70.5f - 3.4f, 6.8f, 6.8f);
            }
            else if (kind == HakimiWeatherKind.Snow)
            {
                using (var al = new GraphicsPath())
                {
                    al.AddBezier(56, 91, 51, 96, 54, 103, 63, 101);
                    al.AddLine(63, 101, 64, 94);
                    al.CloseFigure();
                    g.FillPath(sleeveBr, al); g.DrawPath(pInk, al);
                }
                using (var ar = new GraphicsPath())
                {
                    ar.AddBezier(84, 91, 89, 96, 86, 103, 77, 101);
                    ar.AddLine(77, 101, 76, 94);
                    ar.CloseFigure();
                    g.FillPath(sleeveBr, ar); g.DrawPath(pInk, ar);
                }
                g.FillEllipse(skinBr, 66.2f - 3.1f, 98.2f - 3.1f, 6.2f, 6.2f);
                g.DrawEllipse(pInk, 66.2f - 3.1f, 98.2f - 3.1f, 6.2f, 6.2f);
                g.FillEllipse(skinBr, 73.8f - 3.1f, 98.2f - 3.1f, 6.2f, 6.2f);
                g.DrawEllipse(pInk, 73.8f - 3.1f, 98.2f - 3.1f, 6.2f, 6.2f);
            }
            else if (kind == HakimiWeatherKind.Cloudy)
            {
                using (var al = new GraphicsPath())
                {
                    al.AddBezier(56, 91, 46, 92, 38, 92, 35, 88);
                    al.AddBezier(35, 88, 33, 91, 35, 96, 42, 97);
                    al.AddBezier(42, 97, 48, 98, 53, 96, 57, 94);
                    al.CloseFigure();
                    g.FillPath(sleeveBr, al); g.DrawPath(pInk, al);
                }
                g.FillEllipse(skinBr, 35.5f - 3.1f, 89.5f - 3.1f, 6.2f, 6.2f);
                g.DrawEllipse(pInk, 35.5f - 3.1f, 89.5f - 3.1f, 6.2f, 6.2f);

                using (var ar = new GraphicsPath())
                {
                    ar.AddBezier(84, 91, 89, 96, 89, 102, 85, 104);
                    ar.AddBezier(85, 104, 81, 105, 78, 101, 77, 95);
                    ar.CloseFigure();
                    g.FillPath(sleeveBr, ar); g.DrawPath(pInk, ar);
                }
            }
            else
            {
                using (var al = new GraphicsPath())
                {
                    al.AddBezier(56, 91, 50, 95, 51, 103, 57, 103);
                    al.AddBezier(57, 103, 62, 103, 64, 98, 64, 93);
                    al.CloseFigure();
                    g.FillPath(sleeveBr, al); g.DrawPath(pInk, al);
                }
                using (var ar = new GraphicsPath())
                {
                    ar.AddBezier(84, 91, 90, 95, 90, 103, 85, 104);
                    ar.AddBezier(85, 104, 80, 105, 77, 100, 76, 94);
                    ar.CloseFigure();
                    g.FillPath(sleeveBr, ar); g.DrawPath(pInk, ar);
                }
            }
        }

        private static void DrawScarf(Graphics g)
        {
            using var scarfG = new LinearGradientBrush(new PointF(50, 84), new PointF(88, 108),
                Color.FromArgb(255, 239, 231, 250), Color.FromArgb(255, 200, 172, 230));
            using var pInk = RoundPen(Ink, 1.3f);
            using var pLine = RoundPen(Color.FromArgb(255, 250, 242, 253), 1.05f);
            using var pTassel = RoundPen(Ink, 1.1f);

            using (var neck = new GraphicsPath())
            {
                neck.AddBezier(53, 85, 64, 91, 76, 91, 87, 85);
                neck.AddBezier(87, 85, 89, 91, 87, 94, 85, 95);
                neck.AddBezier(85, 95, 75, 99.5f, 65, 99.5f, 55, 95);
                neck.AddBezier(55, 95, 52, 93, 51, 90, 53, 85);
                neck.CloseFigure();
                g.FillPath(scarfG, neck);
                g.DrawPath(pInk, neck);
            }
            using (var tail = new GraphicsPath())
            {
                tail.AddPolygon(new[] { new PointF(55, 92), new PointF(50, 106), new PointF(58, 107), new PointF(61, 94) });
                g.FillPath(scarfG, tail);
                g.DrawPath(pInk, tail);
            }
            g.DrawBezier(pLine, 57, 88.5f, 65, 92.5f, 75, 92.5f, 83, 88.5f);
            g.DrawBezier(pLine, 57, 92, 65, 95.5f, 75, 95.5f, 83, 92);
            g.DrawLine(pTassel, 51, 106, 49.5f, 109.5f);
            g.DrawLine(pTassel, 54, 106.5f, 53, 110);
            g.DrawLine(pTassel, 57, 106.8f, 56.5f, 110);
        }

        private static void DrawHairBuns(Graphics g, Brush hairG)
        {
            using var pHair = RoundPen(HairInk, 1.4f);
            using var pSwirl = RoundPen(Color.FromArgb(148, HairInk.R, HairInk.G, HairInk.B), 0.95f);
            using var pHi = RoundPen(Color.FromArgb(184, 237, 241, 252), 1.25f);

            foreach (float cx in new[] { 35.5f, 104.5f })
            {
                g.FillEllipse(hairG, cx - 9f, 52f - 9f, 18f, 18f);
                g.DrawEllipse(pHair, cx - 9f, 52f - 9f, 18f, 18f);
                g.DrawBezier(pSwirl, cx - 5f, 51f, cx - 1.5f, 47f, cx + 1.5f, 47f, cx + 5f, 51.3f);
                g.DrawBezier(pSwirl, cx - 3.2f, 55f, cx, 53.2f, cx + 1.5f, 53.2f, cx + 3.8f, 55.3f);
                g.DrawBezier(pHi, cx - 4f, 48f, cx - 1f, 46f, cx + 1f, 46f, cx + 3.6f, 48f);
            }
        }

        private static void DrawCatEars(Graphics g, float t)
        {
            using var earBr = new SolidBrush(Color.FromArgb(255, 153, 172, 230));
            using var innerBr = new SolidBrush(Color.FromArgb(255, 242, 208, 222));
            using var fluffBr = new SolidBrush(Color.FromArgb(255, 252, 251, 253));
            using var pHair = RoundPen(HairInk, 1.45f);

            // 右耳每 4.6s 偶发轻抖一下
            float phase = (t % 4.6f) / 4.6f;
            float twitch = 0f;
            if (phase > 0.84f && phase < 0.98f)
                twitch = (float)Math.Sin((phase - 0.84f) / 0.14f * Math.PI * 3.0) * -6.5f;

            for (int side = -1; side <= 1; side += 2)
            {
                var st = g.Save();
                if (side > 0)
                {
                    g.TranslateTransform(89f, 39f);
                    g.RotateTransform(twitch);
                    g.TranslateTransform(-89f, -39f);
                    g.TranslateTransform(140f, 0f);
                    g.ScaleTransform(-1f, 1f);
                }

                using (var outer = new GraphicsPath())
                {
                    outer.AddBezier(39.5f, 47, 34.5f, 34, 35.5f, 21, 39.5f, 19.5f);
                    outer.AddBezier(39.5f, 19.5f, 45.5f, 18.5f, 55, 26, 60, 34);
                    outer.CloseFigure();
                    g.FillPath(earBr, outer);
                    g.DrawPath(pHair, outer);
                }
                using (var inner = new GraphicsPath())
                {
                    inner.AddBezier(42.5f, 43.5f, 40, 35, 40.8f, 27.5f, 43.2f, 26.2f);
                    inner.AddBezier(43.2f, 26.2f, 46.8f, 25.5f, 52.5f, 30, 56, 35.5f);
                    inner.CloseFigure();
                    g.FillPath(innerBr, inner);
                }
                using (var fluff = new GraphicsPath())
                {
                    fluff.AddBezier(42.2f, 44, 41.2f, 38.5f, 43.5f, 35.5f, 46.2f, 37.5f);
                    fluff.AddBezier(46.2f, 37.5f, 46.2f, 34, 49, 33.5f, 50.8f, 36.8f);
                    fluff.AddBezier(50.8f, 36.8f, 52.2f, 34.8f, 54.5f, 36.2f, 54.8f, 39.5f);
                    fluff.AddLine(54.8f, 39.5f, 49, 44.5f);
                    fluff.CloseFigure();
                    g.FillPath(fluffBr, fluff);
                }
                g.Restore(st);
            }
        }

        private static void DrawAhoge(Graphics g, float t)
        {
            float ang = (float)(Math.Sin(t * (Math.PI * 2.0 / 2.1)) * 7.0 + 1.0);
            var st = g.Save();
            g.TranslateTransform(68f, 28f);
            g.RotateTransform(ang);
            g.TranslateTransform(-68f, -28f);
            using var pOut = RoundPen(HairInk, 3.3f);
            using var pIn = RoundPen(Color.FromArgb(255, 163, 180, 234), 1.65f);
            g.DrawBezier(pOut, 68, 29, 63.5f, 17, 74.5f, 12, 79, 20);
            g.DrawBezier(pIn, 68, 29, 63.5f, 17, 74.5f, 12, 79, 20);
            g.Restore(st);
        }

        private static void DrawHeadAndFaceBase(Graphics g, Brush hairG, Brush skinG)
        {
            using var pHair = RoundPen(HairInk, 1.45f);
            using var pInk = RoundPen(Ink, 1.3f);

            g.FillEllipse(hairG, 70f - 32.5f, 56.5f - 29f, 65f, 58f);
            g.DrawEllipse(pHair, 70f - 32.5f, 56.5f - 29f, 65f, 58f);

            // 温润立体小圆脸
            using (var face = new GraphicsPath())
            {
                face.AddBezier(46.5f, 55, 45.5f, 63.5f, 45.2f, 71.5f, 48.2f, 78.2f);
                face.AddBezier(48.2f, 78.2f, 51.6f, 85.2f, 60, 88.2f, 70, 88.2f);
                face.AddBezier(70, 88.2f, 80, 88.2f, 88.4f, 85.2f, 91.8f, 78.2f);
                face.AddBezier(91.8f, 78.2f, 94.8f, 71.5f, 94.5f, 63.5f, 93.5f, 55);
                face.AddBezier(93.5f, 55, 92.2f, 43.5f, 82, 40, 70, 40);
                face.AddBezier(70, 40, 58, 40, 47.8f, 43.5f, 46.5f, 55);
                face.CloseFigure();
                g.FillPath(skinG, face);
                g.DrawPath(pInk, face);
            }

            // 极淡柔雾腮红 + 细嫩斜线
            foreach (float cx in new[] { 52.5f, 87.5f })
                DrawRadialBlush(g, cx, 75.2f, 6.4f, 3.6f, Color.FromArgb(112, 229, 139, 152));
            using (var blPen = RoundPen(Color.FromArgb(132, 227, 154, 164), 0.85f))
            {
                g.DrawLine(blPen, 50.4f, 76.2f, 51.6f, 74.3f);
                g.DrawLine(blPen, 53.1f, 76.2f, 54.3f, 74.3f);
                g.DrawLine(blPen, 85.7f, 76.2f, 86.9f, 74.3f);
                g.DrawLine(blPen, 88.4f, 76.2f, 89.6f, 74.3f);
            }

            // 额头淡紫灰刘海投影
            using (var sh = new GraphicsPath())
            {
                sh.AddBezier(46, 57, 50, 53, 54, 55, 56.5f, 60.5f);
                sh.AddBezier(56.5f, 60.5f, 60, 54, 64, 55, 68.5f, 63.5f);
                sh.AddBezier(68.5f, 63.5f, 73, 56, 76, 55, 81.5f, 61);
                sh.AddBezier(81.5f, 61, 84, 55, 88, 54, 94, 58);
                sh.AddLine(94, 58, 94, 46);
                sh.AddLine(94, 46, 46, 46);
                sh.CloseFigure();
                using var shBr = new SolidBrush(Color.FromArgb(52, 177, 160, 214));
                g.FillPath(shBr, sh);
            }
        }

        private static void DrawEyesAndMouth(Graphics g, HakimiWeatherKind kind, float t)
        {
            if (kind == HakimiWeatherKind.Storm)
            {
                using (var gloom = new LinearGradientBrush(new PointF(0, 46), new PointF(0, 67),
                    Color.FromArgb(88, 154, 138, 201), Color.FromArgb(0, 154, 138, 201)))
                    g.FillRectangle(gloom, 46, 47, 48, 19);

                using var pBrow = RoundPen(Ink, 1.5f);
                g.DrawBezier(pBrow, 51, 57.5f, 55, 56.5f, 58, 55.5f, 61, 54.5f);
                g.DrawBezier(pBrow, 89, 57.5f, 85, 56.5f, 82, 55.5f, 79, 54.5f);

                // 标准平滑 の 字阿基米德回旋晕晕眼
                DrawSpiralEye(g, 57.5f, 67f, t * 200f);
                DrawSpiralEye(g, 82.5f, 67f, -t * 200f);
            }
            else if (kind == HakimiWeatherKind.Night)
            {
                using var pSleep = RoundPen(LashInk, 2.2f);
                g.DrawBezier(pSleep, 51.5f, 67.5f, 55.5f, 70.6f, 59.5f, 70.6f, 63.5f, 67.5f);
                g.DrawBezier(pSleep, 76.5f, 67.5f, 80.5f, 70.6f, 84.5f, 70.6f, 88.5f, 67.5f);
            }
            else
            {
                // 每 4.3s 自然眨眼（scaleY 1 -> 0.08 -> 1）
                float bp = (t % 4.3f) / 4.3f;
                float blinkScaleY = 1f;
                if (bp > 0.44f && bp < 0.48f)
                    blinkScaleY = 1f - 0.92f * (float)Math.Sin((bp - 0.44f) / 0.04f * Math.PI);
                else if (bp > 0.94f && bp < 0.98f)
                    blinkScaleY = 1f - 0.92f * (float)Math.Sin((bp - 0.94f) / 0.04f * Math.PI);

                var est = g.Save();
                g.TranslateTransform(70f, 67f);
                g.ScaleTransform(1f, blinkScaleY);
                g.TranslateTransform(-70f, -67f);

                DrawDetailedGemEye(g, isLeft: true);
                DrawDetailedGemEye(g, isLeft: false);

                g.Restore(est);
            }

            // 鼻尖微点
            using (var noseBr = new SolidBrush(Color.FromArgb(255, 219, 166, 157)))
                g.FillEllipse(noseBr, 70f - 0.6f, 71.6f - 0.6f, 1.2f, 1.2f);

            // 表情嘴（晴天为软糯 ω 猫猫嘴！）
            using var pMouth = RoundPen(MouthInk, 1.48f);
            if (kind == HakimiWeatherKind.Sunny)
            {
                using var w = new GraphicsPath();
                w.AddBezier(65.6f, 76.4f, 67.1f, 78.9f, 68.7f, 78.9f, 70.0f, 76.9f);
                w.AddBezier(70.0f, 76.9f, 71.3f, 78.9f, 72.9f, 78.9f, 74.4f, 76.4f);
                g.DrawPath(pMouth, w);
            }
            else if (kind == HakimiWeatherKind.Rain)
            {
                using var fill = new SolidBrush(Color.FromArgb(255, 230, 165, 181));
                using var p = RoundPen(MouthInk, 1.05f);
                g.FillEllipse(fill, 70f - 1.45f, 77.2f - 1.65f, 2.9f, 3.3f);
                g.DrawEllipse(p, 70f - 1.45f, 77.2f - 1.65f, 2.9f, 3.3f);
            }
            else if (kind == HakimiWeatherKind.Storm)
            {
                g.DrawBezier(pMouth, 67.4f, 77.8f, 69f, 76.4f, 71f, 76.4f, 72.6f, 77.8f);
            }
            else if (kind == HakimiWeatherKind.Night)
            {
                using (var mBr = new SolidBrush(Color.FromArgb(255, 228, 158, 176)))
                    g.FillEllipse(mBr, 70f - 1.35f, 77.2f - 1.35f, 2.7f, 2.7f);

                // 呼吸鼓缩的透明小鼻涕泡
                float bs = 0.76f + 0.36f * (float)(Math.Sin(t * (Math.PI * 2.0 / 2.6)) * 0.5 + 0.5);
                var bst = g.Save();
                g.TranslateTransform(73f, 79f);
                g.ScaleTransform(bs, bs);
                g.TranslateTransform(-73f, -79f);
                using (var bBr = new SolidBrush(Color.FromArgb(182, 230, 242, 250)))
                using (var bPen = RoundPen(Color.FromArgb(220, 165, 200, 228), 1.2f))
                using (var wBr = new SolidBrush(Color.White))
                {
                    g.FillEllipse(bBr, 75.5f - 5.2f, 78.8f - 5.2f, 10.4f, 10.4f);
                    g.DrawEllipse(bPen, 75.5f - 5.2f, 78.8f - 5.2f, 10.4f, 10.4f);
                    g.FillEllipse(wBr, 73.8f - 1.4f, 77.0f - 1.4f, 2.8f, 2.8f);
                }
                g.Restore(bst);
            }
            else
            {
                g.DrawBezier(pMouth, 66.8f, 76.2f, 69f, 78.7f, 71f, 78.7f, 73.2f, 76.2f);
            }
        }

        private static void DrawDetailedGemEye(Graphics g, bool isLeft)
        {
            var st = g.Save();
            if (!isLeft)
            {
                g.TranslateTransform(140f, 0f);
                g.ScaleTransform(-1f, 1f);
            }

            // 极柔和双眼皮细弧
            using (var lidPen = RoundPen(Color.FromArgb(165, 159, 134, 170), 0.9f))
                g.DrawBezier(lidPen, 51.8f, 58.6f, 55.8f, 56.2f, 59.8f, 56.2f, 63.4f, 58.4f);

            // 1) 杏仁圆润眼白 + 上眼睑淡灰紫球体投影
            using (var sclera = new GraphicsPath())
            {
                sclera.AddBezier(50.5f, 65.8f, 50.5f, 60.4f, 54.4f, 58.6f, 58.4f, 59.0f);
                sclera.AddBezier(58.4f, 59.0f, 62.2f, 59.4f, 64.2f, 62.2f, 64.2f, 66.2f);
                sclera.AddBezier(64.2f, 66.2f, 64.2f, 70.6f, 61.4f, 73.2f, 57.6f, 73.2f);
                sclera.AddBezier(57.6f, 73.2f, 53.4f, 73.2f, 50.5f, 70.4f, 50.5f, 65.8f);
                sclera.CloseFigure();
                using var wBr = new SolidBrush(Color.FromArgb(255, 253, 251, 252));
                g.FillPath(wBr, sclera);
            }
            using (var scSh = new GraphicsPath())
            {
                scSh.AddBezier(50.8f, 64.8f, 51.2f, 60.4f, 54.6f, 58.8f, 58.4f, 59.1f);
                scSh.AddBezier(58.4f, 59.1f, 61.8f, 59.5f, 63.8f, 61.8f, 64.0f, 64.8f);
                scSh.AddBezier(64.0f, 64.8f, 59.5f, 62.8f, 55.5f, 62.8f, 50.8f, 64.8f);
                scSh.CloseFigure();
                using var scBr = new SolidBrush(isLeft ? Color.FromArgb(148, 217, 204, 224) : Color.FromArgb(142, 221, 209, 206));
                g.FillPath(scBr, scSh);
            }

            // 2) 4 段低饱和清透琉璃虹膜 + 极淡 34% 外柔边
            using (var irisG = isLeft
                ? MakeGrad4(58, 60.8f, 58, 72.8f,
                    Color.FromArgb(255, 120, 66, 111), 0f,
                    Color.FromArgb(255, 190, 100, 152), 0.42f,
                    Color.FromArgb(255, 224, 154, 192), 0.78f,
                    Color.FromArgb(255, 247, 217, 234), 1f)
                : MakeGrad4(58, 60.8f, 58, 72.8f,
                    Color.FromArgb(255, 132, 96, 62), 0f,
                    Color.FromArgb(255, 204, 160, 88), 0.42f,
                    Color.FromArgb(255, 230, 199, 130), 0.78f,
                    Color.FromArgb(255, 250, 240, 200), 1f))
            using (var rimPen = RoundPen(isLeft ? Color.FromArgb(86, 176, 127, 168) : Color.FromArgb(86, 186, 156, 120), 0.5f))
            {
                g.FillEllipse(irisG, 58f - 5.35f, 66.8f - 5.9f, 10.7f, 11.8f);
                g.DrawEllipse(rimPen, 58f - 5.35f, 66.8f - 5.9f, 10.7f, 11.8f);
            }

            // 3) 上半截上睫毛遮光柔影 + 柔和椭圆瞳孔 + 极细内环光丝
            using (var topSh = new GraphicsPath())
            {
                topSh.AddBezier(52.8f, 66.0f, 53.2f, 62.0f, 55.6f, 60.9f, 58.0f, 60.9f);
                topSh.AddBezier(58.0f, 60.9f, 60.4f, 60.9f, 62.8f, 62.0f, 63.2f, 66.0f);
                topSh.AddBezier(63.2f, 66.0f, 59.8f, 64.2f, 56.2f, 64.2f, 52.8f, 66.0f);
                topSh.CloseFigure();
                using var tBr = new SolidBrush(isLeft ? Color.FromArgb(116, 107, 60, 100) : Color.FromArgb(106, 122, 90, 58));
                g.FillPath(tBr, topSh);
            }
            using (var pupilBr = new SolidBrush(isLeft ? Color.FromArgb(182, 93, 48, 88) : Color.FromArgb(172, 110, 78, 49)))
                g.FillEllipse(pupilBr, 58f - 2.4f, 66.6f - 2.8f, 4.8f, 5.6f);
            using (var ringPen = RoundPen(isLeft ? Color.FromArgb(108, 248, 220, 235) : Color.FromArgb(116, 252, 241, 205), 0.65f))
                g.DrawEllipse(ringPen, 58f - 4.0f, 67.0f - 4.4f, 8.0f, 8.8f);

            // 4) 底部水润月牙反光
            using (var cres = new GraphicsPath())
            {
                cres.AddBezier(54.3f, 69.8f, 56.5f, 72.3f, 59.5f, 72.3f, 61.7f, 69.8f);
                cres.AddBezier(61.7f, 69.8f, 59.5f, 70.7f, 56.5f, 70.7f, 54.3f, 69.8f);
                cres.CloseFigure();
                using var cBr = new SolidBrush(isLeft ? Color.FromArgb(224, 255, 242, 248) : Color.FromArgb(228, 255, 251, 232));
                g.FillPath(cBr, cres);
            }

            // 5) 温润错落水光点（左眼右侧镜射时保持高光都在左上角一致光源！）
            g.Restore(st);
            float hcx = isLeft ? 58f : 82f;
            using (var hi1 = new SolidBrush(Color.FromArgb(240, 255, 255, 255)))
            using (var hi2 = new SolidBrush(Color.FromArgb(190, 255, 255, 255)))
            using (var hi3 = new SolidBrush(Color.FromArgb(230, 255, 250, 252)))
            {
                var hst = g.Save();
                g.TranslateTransform(hcx - 2.65f, 64.0f);
                g.RotateTransform(-18f);
                g.FillEllipse(hi1, -2.1f, -1.85f, 4.2f, 3.7f);
                g.Restore(hst);
                g.FillEllipse(hi2, hcx + 2.45f - 0.7f, 64.6f - 0.7f, 1.4f, 1.4f);
                g.FillEllipse(hi3, hcx + 2.35f - 1.0f, 69.1f - 1.0f, 2.0f, 2.0f);
            }

            // 6) 温润弧形上睫毛 + 极淡下眼线
            st = g.Save();
            if (!isLeft)
            {
                g.TranslateTransform(140f, 0f);
                g.ScaleTransform(-1f, 1f);
            }
            using (var lash = new GraphicsPath())
            {
                lash.AddBezier(49.5f, 64.2f, 51.2f, 59.8f, 54.8f, 58.2f, 58.6f, 58.8f);
                lash.AddBezier(58.6f, 58.8f, 61.8f, 59.3f, 63.8f, 61.0f, 64.6f, 63.2f);
                lash.AddBezier(64.6f, 63.2f, 62.8f, 60.8f, 60.5f, 60.0f, 57.6f, 60.0f);
                lash.AddBezier(57.6f, 60.0f, 54.2f, 60.0f, 51.6f, 61.5f, 50.1f, 65.2f);
                lash.CloseFigure();
                using var lBr = new SolidBrush(LashInk);
                g.FillPath(lBr, lash);
            }
            using (var wispPen = RoundPen(LashInk, 1.15f))
            {
                g.DrawLine(wispPen, 50.4f, 62.5f, 48.4f, 61.0f);
                g.DrawLine(wispPen, 52.0f, 60.6f, 50.6f, 59.0f);
            }
            using (var lowPen = RoundPen(isLeft ? Color.FromArgb(86, 156, 126, 158) : Color.FromArgb(86, 168, 139, 114), 0.75f))
                g.DrawBezier(lowPen, 53.2f, 73.1f, 56.2f, 73.9f, 59.2f, 73.9f, 62.2f, 72.8f);
            g.Restore(st);
        }

        private static void DrawSpiralEye(Graphics g, float cx, float cy, float rotDeg)
        {
            var st = g.Save();
            g.TranslateTransform(cx, cy);
            g.RotateTransform(rotDeg);
            const int steps = 38;
            var pts = new PointF[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                float u = i / (float)steps;
                double ang = u * 2.15 * Math.PI * 2.0 - Math.PI * 0.65;
                float r = u * 5.4f;
                pts[i] = new PointF((float)(Math.Cos(ang) * r), (float)(Math.Sin(ang) * r));
            }
            using var p = RoundPen(Ink, 1.55f);
            g.DrawCurve(p, pts, 0.5f);
            g.Restore(st);
        }

        private static void DrawFrontHairAndBangs(Graphics g, Brush hairG)
        {
            using var pHair = RoundPen(HairInk, 1.28f);
            using var pThin = RoundPen(HairInk, 1.1f);
            using var pStrand = RoundPen(Color.FromArgb(118, 122, 109, 166), 0.85f);

            // 左右双层内扣抱脸侧鬓
            for (int side = -1; side <= 1; side += 2)
            {
                var st = g.Save();
                if (side > 0)
                {
                    g.TranslateTransform(140f, 0f);
                    g.ScaleTransform(-1f, 1f);
                }
                using (var sOut = new GraphicsPath())
                {
                    sOut.AddBezier(43.5f, 44, 36.5f, 53, 35.5f, 70, 41.5f, 85);
                    sOut.AddBezier(41.5f, 85, 44.5f, 90.5f, 49.5f, 92.5f, 52.5f, 91);
                    sOut.AddBezier(52.5f, 91, 48.5f, 85.5f, 47.2f, 77.5f, 47.6f, 69);
                    sOut.AddBezier(47.6f, 69, 48.2f, 60, 50.2f, 51, 52.5f, 45);
                    sOut.CloseFigure();
                    g.FillPath(hairG, sOut);
                    g.DrawPath(pHair, sOut);
                }
                using (var sIn = new GraphicsPath())
                {
                    sIn.AddBezier(47.8f, 50, 44.2f, 59, 44.5f, 70.5f, 49.2f, 78.5f);
                    sIn.AddBezier(49.2f, 78.5f, 50.5f, 72.5f, 49.8f, 63, 52.8f, 53.5f);
                    sIn.CloseFigure();
                    g.FillPath(hairG, sIn);
                    g.DrawPath(pHair, sIn);
                }
                g.Restore(st);
            }

            // 7 缕精细 M 型空气刘海 + 饱满头顶发冠
            using (var bangs = new GraphicsPath())
            {
                bangs.AddBezier(38, 56, 38.5f, 36.5f, 51.5f, 27.5f, 70, 27.5f);
                bangs.AddBezier(70, 27.5f, 88.5f, 27.5f, 101.5f, 36.5f, 102, 56);
                bangs.AddBezier(102, 56, 98, 49.5f, 93, 45.5f, 89, 44.5f);
                bangs.AddBezier(89, 44.5f, 92, 50, 93.5f, 56, 91.5f, 62.5f);
                bangs.AddBezier(91.5f, 62.5f, 88.5f, 56.5f, 86, 52, 82.5f, 48);
                bangs.AddBezier(82.5f, 48, 84.5f, 53.5f, 84.5f, 58.5f, 82.2f, 62);
                bangs.AddBezier(82.2f, 62, 79.5f, 56.5f, 77.5f, 52, 74.5f, 48.5f);
                bangs.AddBezier(74.5f, 48.5f, 75.2f, 54.5f, 74.2f, 60.5f, 70.2f, 64.5f);
                bangs.AddBezier(70.2f, 64.5f, 66.2f, 60.5f, 65.2f, 54.5f, 65.8f, 48.5f);
                bangs.AddBezier(65.8f, 48.5f, 62.8f, 52, 60.8f, 56.5f, 58.0f, 62);
                bangs.AddBezier(58.0f, 62, 55.8f, 58.5f, 55.8f, 53.5f, 57.8f, 48);
                bangs.AddBezier(57.8f, 48, 54.2f, 52, 51.8f, 56.5f, 48.8f, 62.5f);
                bangs.AddBezier(48.8f, 62.5f, 46.8f, 56, 48.2f, 50, 51.2f, 44.5f);
                bangs.AddBezier(51.2f, 44.5f, 47, 45.5f, 42, 49.5f, 38, 56);
                bangs.CloseFigure();
                g.FillPath(hairG, bangs);
                g.DrawPath(pHair, bangs);
            }

            // 中心轻盈主缕
            using (var mid = new GraphicsPath())
            {
                mid.AddBezier(67.2f, 38, 63.8f, 46, 64.5f, 55.5f, 69.8f, 63.5f);
                mid.AddBezier(69.8f, 63.5f, 73.2f, 56.5f, 73.5f, 47.5f, 71.8f, 38.5f);
                g.FillPath(hairG, mid);
                g.DrawPath(pThin, mid);
            }

            // 细腻内部发丝线
            g.DrawBezier(pStrand, 55, 37, 52, 44, 50.8f, 50, 50.5f, 56);
            g.DrawBezier(pStrand, 62, 35, 59.5f, 43, 58.7f, 50, 58.5f, 58);
            g.DrawBezier(pStrand, 78, 35, 80.5f, 43, 81.3f, 50, 81.5f, 58);
            g.DrawBezier(pStrand, 85, 37, 88, 44, 89.2f, 50, 89.5f, 56);
            g.DrawBezier(pStrand, 43, 56, 41.5f, 65, 42.2f, 74, 44.5f, 83);
            g.DrawBezier(pStrand, 97, 56, 98.5f, 65, 97.8f, 74, 95.5f, 83);

            // 柔和 M 型波浪天使光环高光带
            using (var halo = new GraphicsPath())
            {
                halo.AddLines(new[]
                {
                    new PointF(49, 41), new PointF(53, 38.2f), new PointF(56, 40.5f), new PointF(61, 36.8f),
                    new PointF(65, 39.5f), new PointF(70, 36.3f), new PointF(75, 39.5f), new PointF(79, 36.8f),
                    new PointF(84, 40.5f), new PointF(87, 38.2f), new PointF(91, 41)
                });
                halo.AddBezier(91, 41, 86, 43, 82, 42.5f, 79, 41.5f);
                halo.AddBezier(79, 41.5f, 75, 43, 72, 42.2f, 70, 41);
                halo.AddBezier(70, 41, 68, 42.2f, 65, 43, 61, 41.5f);
                halo.AddBezier(61, 41.5f, 58, 42.5f, 54, 43, 49, 41);
                halo.CloseFigure();
                using var hBr = new SolidBrush(Color.FromArgb(132, 255, 255, 255));
                g.FillPath(hBr, halo);
            }
            using (var pPinkHi = RoundPen(Color.FromArgb(140, 248, 226, 238), 1.1f))
            {
                g.DrawBezier(pPinkHi, 53, 43.5f, 56, 42.4f, 59, 42.4f, 62, 43.5f);
                g.DrawBezier(pPinkHi, 78, 43.5f, 81, 42.4f, 84, 42.4f, 87, 43.5f);
            }
        }

        private static void DrawStarClip(Graphics g, float t)
        {
            using var starG = MakeGrad3(83, 39, 106, 61,
                Color.FromArgb(255, 150, 214, 227), 0f,
                Color.FromArgb(255, 184, 169, 224), 0.5f,
                Color.FromArgb(255, 230, 169, 202), 1f);
            using var pInk = RoundPen(Ink, 1.3f);
            using var pWhite = RoundPen(Color.FromArgb(184, 255, 255, 255), 0.9f);
            using var wBr = new SolidBrush(Color.FromArgb(235, 255, 255, 255));

            DrawFourStar(g, 94.5f, 50.2f, 11.4f, 3.4f, starG, pInk);
            g.DrawLine(pWhite, 94.5f, 42.5f, 94.5f, 57.9f);
            g.DrawLine(pWhite, 86.5f, 50.2f, 102.5f, 50.2f);
            g.FillEllipse(wBr, 94.5f - 2f, 50.2f - 2f, 4f, 4f);

            // 旁侧脉冲小闪星
            float pulse = (float)(Math.Sin(t * (Math.PI * 2.0 / 2.3)) * 0.5 + 0.5);
            float sc = 0.84f + 0.28f * pulse;
            using var spBr = new SolidBrush(Color.FromArgb((int)(110 + 130 * pulse), 255, 255, 255));
            var st = g.Save();
            g.TranslateTransform(84f, 64.7f);
            g.ScaleTransform(sc, sc);
            DrawFourStar(g, 0f, 0f, 3.7f, 1.1f, spBr, null);
            g.Restore(st);
        }

        // ================================================================
        //  6 态扁平清透天气前景特效
        // ================================================================

        private static void DrawWeatherEffects(Graphics g, HakimiWeatherKind kind, float t)
        {
            if (kind == HakimiWeatherKind.Sunny)
            {
                // 扁平奶油暖杏金旋转小太阳（无黑边，圆头短射线匀速轻转）
                var st = g.Save();
                g.TranslateTransform(117f, 21f);
                g.RotateTransform((t * 24f) % 360f);
                using (var rayPen = RoundPen(Color.FromArgb(255, 244, 213, 141), 2.6f))
                {
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI * 0.25;
                        float ca = (float)Math.Cos(a), sa = (float)Math.Sin(a);
                        g.DrawLine(rayPen, ca * 11f, sa * 11f, ca * 14.5f, sa * 14.5f);
                    }
                }
                g.Restore(st);

                using (var sunBr = new SolidBrush(Color.FromArgb(255, 240, 196, 107)))
                    g.FillEllipse(sunBr, 117f - 7.8f, 21f - 7.8f, 15.6f, 15.6f);

                DrawSparkle(g, 22f, 52.4f, 6.4f, t, 0f, Color.FromArgb(255, 245, 223, 152));
                DrawSparkle(g, 123f, 68.6f, 4.6f, t, 0.9f, Color.FromArgb(255, 247, 232, 181));
            }
            else if (kind == HakimiWeatherKind.Cloudy)
            {
                float dy = (float)(Math.Sin(t * (Math.PI * 2.0 / 3.2)) * 0.5 - 0.5) * 2.8f;
                var st = g.Save();
                g.TranslateTransform(0f, dy);
                using (var cl = new GraphicsPath())
                {
                    cl.AddBezier(12, 96, 6, 96, 2.5f, 91.5f, 4, 86);
                    cl.AddBezier(4, 86, 5, 82, 8.5f, 79.5f, 13, 79.5f);
                    cl.AddBezier(13, 79.5f, 15.5f, 72.5f, 23.5f, 69.5f, 31, 73);
                    cl.AddBezier(31, 73, 36, 68.5f, 46, 70.5f, 48.5f, 78);
                    cl.AddBezier(48.5f, 78, 54, 78.5f, 57.5f, 83.5f, 56.5f, 89);
                    cl.AddBezier(56.5f, 89, 55.5f, 93.5f, 51.5f, 96, 46.5f, 96);
                    cl.CloseFigure();
                    using var clBr = new LinearGradientBrush(new PointF(0, 69), new PointF(0, 96),
                        Color.FromArgb(255, 252, 252, 255), Color.FromArgb(255, 228, 231, 247));
                    using var clPen = RoundPen(Color.FromArgb(255, 140, 134, 184), 1.35f);
                    g.FillPath(clBr, cl);
                    g.DrawPath(clPen, cl);
                }
                using (var fPen = RoundPen(Color.FromArgb(255, 94, 85, 136), 1.6f))
                {
                    g.DrawBezier(fPen, 21, 86, 22.8f, 83.8f, 24.2f, 83.8f, 26, 86);
                    g.DrawBezier(fPen, 34, 86, 35.8f, 83.8f, 37.2f, 83.8f, 39, 86);
                    g.DrawBezier(fPen, 28.2f, 89.2f, 29.4f, 90.8f, 30.6f, 90.8f, 31.8f, 89.2f);
                }
                g.Restore(st);
            }
            else if (kind == HakimiWeatherKind.Rain)
            {
                // 半透明星空渐层小伞（随呼吸微晃）
                float sway = (float)Math.Sin(t * (Math.PI * 2.0 / 2.7)) * 2.1f;
                var st = g.Save();
                g.TranslateTransform(60f, 80f);
                g.RotateTransform(sway);
                g.TranslateTransform(-60f, -80f);

                using (var hPen = RoundPen(Ink, 2.2f))
                {
                    using var hp = new GraphicsPath();
                    hp.AddLine(35, 28, 55, 100);
                    hp.AddBezier(55, 100, 56.2f, 104.5f, 53.5f, 106, 51.5f, 105.8f);
                    hp.AddBezier(51.5f, 105.8f, 49.5f, 105.5f, 49, 104, 49, 102.5f);
                    g.DrawPath(hPen, hp);
                }
                using (var umb = new GraphicsPath())
                {
                    umb.AddBezier(8, 43, 15, 13, 54, 6, 77, 27);
                    umb.AddBezier(77, 27, 67, 28, 60, 31, 53, 35);
                    umb.AddBezier(53, 35, 45, 32, 37, 34, 30, 39);
                    umb.AddBezier(30, 39, 22, 37, 15, 39, 8, 43);
                    umb.CloseFigure();
                    using var uBr = MakeGrad3(8, 12, 77, 43,
                        Color.FromArgb(234, 198, 226, 245), 0f,
                        Color.FromArgb(224, 184, 192, 234), 0.52f,
                        Color.FromArgb(230, 226, 190, 232), 1f);
                    using var uPen = RoundPen(Ink, 1.45f);
                    g.FillPath(uBr, umb);
                    g.DrawPath(uPen, umb);
                }
                using (var ribPen = RoundPen(Color.FromArgb(152, 123, 130, 196), 0.95f))
                {
                    g.DrawBezier(ribPen, 40, 16, 32, 23, 29, 31, 30, 39);
                    g.DrawBezier(ribPen, 40, 16, 48, 21, 52, 28, 53, 35);
                    g.DrawBezier(ribPen, 40, 16, 23, 24, 16, 32, 13, 40);
                }
                using (var wStar = new SolidBrush(Color.FromArgb(224, 255, 255, 255)))
                    DrawFourStar(g, 24f, 35f, 4f, 1.2f, wStar, null);
                using (var yStar = new SolidBrush(Color.FromArgb(235, 248, 231, 162)))
                    DrawFourStar(g, 44f, 27f, 5f, 1.5f, yStar, null);
                using (var topBr = new SolidBrush(Color.FromArgb(255, 181, 191, 232)))
                using (var pTop = RoundPen(Ink, 1.0f))
                {
                    g.FillEllipse(topBr, 39f - 1.9f, 13.5f - 1.9f, 3.8f, 3.8f);
                    g.DrawEllipse(pTop, 39f - 1.9f, 13.5f - 1.9f, 3.8f, 3.8f);
                }
                // 握伞小手
                using (var skinBr = new SolidBrush(Color.FromArgb(255, 251, 229, 220)))
                using (var pHand = RoundPen(Ink, 1.25f))
                {
                    g.FillEllipse(skinBr, 53.5f - 3.2f, 95.5f - 3.2f, 6.4f, 6.4f);
                    g.DrawEllipse(pHand, 53.5f - 3.2f, 95.5f - 3.2f, 6.4f, 6.4f);
                }
                g.Restore(st);

                // 4 颗平滑渐隐斜落雨滴
                DrawRainDrop(g, 18f, 54f, t, 0.00f);
                DrawRainDrop(g, 120f, 26f, t, 0.34f);
                DrawRainDrop(g, 124f, 62f, t, 0.68f);
                DrawRainDrop(g, 25f, 84f, t, 0.16f);
            }
            else if (kind == HakimiWeatherKind.Storm)
            {
                float dy = (float)(Math.Sin(t * (Math.PI * 2.0 / 3.2)) * 0.5 - 0.5) * 2.5f;
                var st = g.Save();
                g.TranslateTransform(0f, dy);
                using (var cl = new GraphicsPath())
                {
                    cl.AddBezier(88, 26, 83, 26, 80, 23, 81, 19.5f);
                    cl.AddBezier(81, 19.5f, 81.6f, 16.5f, 84.5f, 15, 88, 15);
                    cl.AddBezier(88, 15, 90, 10.5f, 96.5f, 9, 102, 11.5f);
                    cl.AddBezier(102, 11.5f, 106, 9, 113, 10.5f, 115, 15.5f);
                    cl.AddBezier(115, 15.5f, 119, 16, 122, 19, 121.5f, 22.5f);
                    cl.AddBezier(121.5f, 22.5f, 121, 25, 118, 26, 115, 26);
                    cl.CloseFigure();
                    using var clBr = new SolidBrush(Color.FromArgb(245, 110, 118, 158));
                    g.FillPath(clBr, cl);
                }
                g.Restore(st);

                // 偶发闪烁小闪电
                float bp = (t % 3.2f) / 3.2f;
                if ((bp >= 0.74f && bp <= 0.80f) || (bp >= 0.82f && bp <= 0.86f))
                {
                    using var boltBr = new SolidBrush(Color.FromArgb(245, 244, 220, 130));
                    g.FillPolygon(boltBr, new[]
                    {
                        new PointF(107, 23), new PointF(100, 36), new PointF(105, 36),
                        new PointF(101, 49), new PointF(113, 33), new PointF(107.5f, 33), new PointF(111.5f, 23)
                    });
                }

                DrawRainDrop(g, 19f, 42f, t, 0.00f);
                DrawRainDrop(g, 123f, 56f, t, 0.45f);
            }
            else if (kind == HakimiWeatherKind.Snow)
            {
                // 画布内平滑渐隐飘雪（绝不触边裁断！）
                DrawSnowflake(g, 22f, 41f, 5.0f, t, 0.0f, 3.0f);
                DrawSnowflake(g, 118f, 33f, 5.0f, t, 1.1f, 3.4f);
                DrawSnowDot(g, 116f, 64f, 2.3f, t, 2.0f, 2.8f);
                DrawSnowDot(g, 24f, 70f, 1.9f, t, 0.7f, 2.9f);
            }
            else if (kind == HakimiWeatherKind.Night)
            {
                // 扁平柔和弯月 + 闪星 + 飘动 Zzz
                using (var moon = new GraphicsPath())
                {
                    moon.AddArc(107.5f, 11.5f, 21f, 21f, -65f, 250f);
                    moon.AddArc(112.5f, 10.2f, 16.5f, 16.5f, 165f, -195f);
                    moon.CloseFigure();
                    using var mBr = new SolidBrush(Color.FromArgb(255, 242, 222, 152));
                    g.FillPath(mBr, moon);
                }
                DrawSparkle(g, 22f, 34.3f, 6.3f, t, 0f, Color.FromArgb(255, 245, 230, 176));
                DrawFloatingZ(g, "z", 103f, 48f, 11.5f, t, 0f);
                DrawFloatingZ(g, "Z", 113f, 38f, 13.5f, t, 1.2f);
            }
        }

        private static void DrawRainDrop(Graphics g, float bx, float by, float t, float delay)
        {
            float p = ((t + delay) % 1.05f) / 1.05f;
            float alpha = p < 0.2f ? (p / 0.2f) : (p > 0.78f ? (1f - p) / 0.22f : 1f);
            int a = Math.Clamp((int)Math.Round(alpha * 230), 0, 255);
            if (a <= 2) return;
            float dx = 3f - 10f * p;
            float dy = -12f + 36f * p;
            float x = bx + dx, y = by + dy;
            using var dp = new GraphicsPath();
            dp.AddBezier(x, y, x - 2f, y + 4.5f, x - 2f, y + 8f, x, y + 8f);
            dp.AddBezier(x, y + 8f, x + 2f, y + 8f, x + 2f, y + 4.5f, x, y);
            dp.CloseFigure();
            using var br = new SolidBrush(Color.FromArgb(a, 154, 204, 240));
            g.FillPath(br, dp);
        }

        private static void DrawSnowflake(Graphics g, float bx, float by, float r, float t, float delay, float period)
        {
            float p = ((t + delay) % period) / period;
            float alpha = p < 0.2f ? (p / 0.2f) : (p > 0.72f ? (1f - p) / 0.28f : 1f);
            int a = Math.Clamp((int)Math.Round(alpha * 232), 0, 255);
            if (a <= 2) return;
            float x = bx + (float)Math.Sin(p * Math.PI * 2.0) * 2.5f - p * 2.5f;
            float y = by - 8f + 26f * p;
            using var pen = RoundPen(Color.FromArgb(a, 228, 240, 250), 1.75f);
            float d = r * 0.72f;
            g.DrawLine(pen, x, y - r, x, y + r);
            g.DrawLine(pen, x - r, y, x + r, y);
            g.DrawLine(pen, x - d, y - d, x + d, y + d);
            g.DrawLine(pen, x + d, y - d, x - d, y + d);
        }

        private static void DrawSnowDot(Graphics g, float bx, float by, float r, float t, float delay, float period)
        {
            float p = ((t + delay) % period) / period;
            float alpha = p < 0.2f ? (p / 0.2f) : (p > 0.72f ? (1f - p) / 0.28f : 1f);
            int a = Math.Clamp((int)Math.Round(alpha * 225), 0, 255);
            if (a <= 2) return;
            float x = bx - p * 2.5f;
            float y = by - 8f + 24f * p;
            using var br = new SolidBrush(Color.FromArgb(a, 255, 255, 255));
            g.FillEllipse(br, x - r, y - r, r * 2f, r * 2f);
        }

        private static void DrawSparkle(Graphics g, float cx, float cy, float r, float t, float delay, Color col)
        {
            float pulse = (float)(Math.Sin((t + delay) * (Math.PI * 2.0 / 2.3)) * 0.5 + 0.5);
            float sc = 0.84f + 0.28f * pulse;
            int a = Math.Clamp((int)Math.Round((0.42f + 0.54f * pulse) * 255f), 0, 255);
            using var br = new SolidBrush(Color.FromArgb(a, col.R, col.G, col.B));
            var st = g.Save();
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(sc, sc);
            DrawFourStar(g, 0f, 0f, r, r * 0.28f, br, null);
            g.Restore(st);
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, Font> ZFontCache =
            new System.Collections.Concurrent.ConcurrentDictionary<int, Font>();

        private static void DrawFloatingZ(Graphics g, string ch, float bx, float by, float fontSize, float t, float delay)
        {
            float p = ((t + delay) % 2.6f) / 2.6f;
            float alpha = p < 0.3f ? (p / 0.3f) : (1f - p) / 0.7f;
            int a = Math.Clamp((int)Math.Round(alpha * 225), 0, 255);
            if (a <= 2) return;
            float x = bx + 8f * p;
            float y = by + 4f - 18f * p;
            int key = Math.Clamp((int)Math.Round(fontSize * 2f), 8, 96);
            Font f = ZFontCache.GetOrAdd(key, k => new Font("Segoe UI", k * 0.5f, FontStyle.Bold, GraphicsUnit.Pixel));
            using var br = new SolidBrush(Color.FromArgb(a, 220, 227, 250));
            g.DrawString(ch, f, br, x, y - fontSize);
        }

        // ================================================================
        //  绘图基础工具
        // ================================================================

        private static void DrawFourStar(Graphics g, float cx, float cy, float rOut, float rIn, Brush fill, Pen stroke)
        {
            var pts = new[]
            {
                new PointF(cx, cy - rOut),
                new PointF(cx + rIn, cy - rIn),
                new PointF(cx + rOut, cy),
                new PointF(cx + rIn, cy + rIn),
                new PointF(cx, cy + rOut),
                new PointF(cx - rIn, cy + rIn),
                new PointF(cx - rOut, cy),
                new PointF(cx - rIn, cy - rIn)
            };
            using var gp = new GraphicsPath();
            gp.AddPolygon(pts);
            if (fill != null) g.FillPath(fill, gp);
            if (stroke != null) g.DrawPath(stroke, gp);
        }

        private static void DrawRadialBlush(Graphics g, float cx, float cy, float rx, float ry, Color center)
        {
            using var gp = new GraphicsPath();
            gp.AddEllipse(cx - rx, cy - ry, rx * 2f, ry * 2f);
            using var pg = new PathGradientBrush(gp)
            {
                CenterColor = center,
                SurroundColors = new[] { Color.FromArgb(0, center.R, center.G, center.B) }
            };
            g.FillPath(pg, gp);
        }

        private static Pen RoundPen(Color c, float width) => new Pen(c, width)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        private static Pen RoundPen(Brush b, float width) => new Pen(b, width)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        private static LinearGradientBrush MakeGrad3(float x1, float y1, float x2, float y2,
            Color c0, float p0, Color c1, float p1, Color c2, float p2)
        {
            var br = new LinearGradientBrush(new PointF(x1, y1), new PointF(x2, y2), c0, c2);
            br.InterpolationColors = new ColorBlend
            {
                Colors = new[] { c0, c1, c2 },
                Positions = new[] { p0, p1, p2 }
            };
            return br;
        }

        private static LinearGradientBrush MakeGrad4(float x1, float y1, float x2, float y2,
            Color c0, float p0, Color c1, float p1, Color c2, float p2, Color c3, float p3)
        {
            var br = new LinearGradientBrush(new PointF(x1, y1), new PointF(x2, y2), c0, c3);
            br.InterpolationColors = new ColorBlend
            {
                Colors = new[] { c0, c1, c2, c3 },
                Positions = new[] { p0, p1, p2, p3 }
            };
            return br;
        }

        private static GraphicsPath RoundedRect(RectangleF rc, float r)
        {
            var gp = new GraphicsPath();
            float d = Math.Min(r * 2f, Math.Min(rc.Width, rc.Height));
            if (d <= 0.5f) { gp.AddRectangle(rc); return gp; }
            gp.AddArc(rc.X, rc.Y, d, d, 180, 90);
            gp.AddArc(rc.Right - d, rc.Y, d, d, 270, 90);
            gp.AddArc(rc.Right - d, rc.Bottom - d, d, d, 0, 90);
            gp.AddArc(rc.X, rc.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }
    }
}
