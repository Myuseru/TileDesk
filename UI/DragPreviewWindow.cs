using System;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace TileDesk
{
    /// <summary>
    /// 独立纯 GPU 拖拽悬浮卡片（与未拖拽桌面卡片 100% 同源模糊度与透明度）：
    ///   · 不再使用系统写死 ~30px 重模糊的 DesktopAcrylicController，而是与桌面卡片共享同一套
    ///     全屏原图/磨砂壁纸显存纹理（严格遵循你的 acrylicBlur/acrylicSaturation/acrylicTintOpacity/cardOpacity/coverOpacity）；
    ///   · 随光标每帧零拷贝平移 TranslateTransform，120Hz+ 实时严丝合缝对齐背后壁纸，抓起前后模糊度与透明度 100% 零跳变！
    /// </summary>
    internal sealed class DragPreviewWindow : Window
    {
        private readonly IntPtr hwnd;
        private readonly Grid cardRoot;
        private readonly Canvas bgCanvas;
        private readonly Image rawBgImg;
        private readonly TranslateTransform rawBgShift;
        private readonly Image blurBgImg;
        private readonly TranslateTransform blurBgShift;
        private readonly Grid contentHost;
        private readonly Border mergeOverlay;

        private int curPxW = 120, curPxH = 180;
        private double curScale = 1.0;
        private bool mergeHoverActive;

        public DragPreviewWindow()
        {
            SystemBackdrop = null;

            rawBgShift = new TranslateTransform();
            rawBgImg = new Image
            {
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                RenderTransform = rawBgShift,
                IsHitTestVisible = false
            };

            blurBgShift = new TranslateTransform();
            blurBgImg = new Image
            {
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                RenderTransform = blurBgShift,
                IsHitTestVisible = false
            };

            bgCanvas = new Canvas { IsHitTestVisible = false };
            bgCanvas.Children.Add(rawBgImg);
            bgCanvas.Children.Add(blurBgImg);

            contentHost = new Grid();

            mergeOverlay = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(2.2),
                Opacity = 0,
                OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(130) },
                IsHitTestVisible = false
            };

            cardRoot = new Grid
            {
                RequestedTheme = ElementTheme.Dark,
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1.5),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(190, 255, 255, 255))
            };
            cardRoot.Children.Add(bgCanvas);
            cardRoot.Children.Add(contentHost);
            cardRoot.Children.Add(mergeOverlay);
            Content = cardRoot;

            hwnd = WindowNative.GetWindowHandle(this);
            ConfigureBorderlessTopmost();
        }

        private void ConfigureBorderlessTopmost()
        {
            var appWin = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
            if (appWin.Presenter is OverlappedPresenter p)
            {
                p.SetBorderAndTitleBar(false, false);
                p.IsResizable = false;
                p.IsMinimizable = false;
                p.IsMaximizable = false;
                p.IsAlwaysOnTop = true;
            }
            try { appWin.IsShownInSwitchers = false; } catch { }

            int style = Native.GetWindowLong(hwnd, Native.GWL_STYLE);
            Native.SetWindowLong(hwnd, Native.GWL_STYLE, (style & ~(Native.WS_CAPTION | Native.WS_THICKFRAME | Native.WS_BORDER)) | Native.WS_POPUP);
            int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE,
                (ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT) & ~Native.WS_EX_APPWINDOW);

            Native.SetImmersiveDarkMode(hwnd, true);
            Native.SetCornerPreference(hwnd, Native.DWMWCP_DONOTROUND);
            Native.SetBorderColorNone(hwnd);
        }

        public void BeginDrag(
            TileEntry entry,
            double cardWdip, double cardHdip, double scale,
            Config cfg, Windows.UI.Color accent,
            ImageSource rawSource, ImageSource blurSource, double wallDipW, double wallDipH)
        {
            curScale = Math.Max(1.0, scale);
            double dipW = Math.Max(48, cardWdip * 1.04);
            double dipH = Math.Max(48, cardHdip * 1.04);
            curPxW = (int)Math.Round(dipW * curScale);
            curPxH = (int)Math.Round(dipH * curScale);

            bgCanvas.Width = dipW;
            bgCanvas.Height = dipH;

            rawBgImg.Width = wallDipW;
            rawBgImg.Height = wallDipH;
            rawBgImg.Source = rawSource;

            bool hasCover = entry.ArtSource != null;
            blurBgImg.Width = wallDipW;
            blurBgImg.Height = wallDipH;
            blurBgImg.Source = hasCover ? null : blurSource;
            blurBgImg.Opacity = hasCover ? 0.0 : Math.Clamp(cfg.cardOpacity, 0.1, 1.0);

            double rad = Math.Clamp(cfg.cornerRadius, 0, 26);
            cardRoot.CornerRadius = new CornerRadius(rad);
            cardRoot.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(200, accent.R, accent.G, accent.B));
            mergeOverlay.CornerRadius = new CornerRadius(rad);
            mergeOverlay.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(245, accent.R, accent.G, accent.B));
            mergeOverlay.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(42, accent.R, accent.G, accent.B));
            mergeOverlay.Opacity = 0;
            mergeHoverActive = false;
            TileCardFactory.AnimateSpringScale(contentHost, 1.0f, 0f);

            // 用与 cardRoot 完全一致的圆角半径裁切窗口物理区域，彻底消除 DWMWCP_ROUND (8px) 与大圆角之间的四个小黑角！
            int rr = Math.Max(2, (int)Math.Round(rad * 2.0 * curScale));
            IntPtr rgn = Native.CreateRoundRectRgn(0, 0, curPxW + 1, curPxH + 1, rr, rr);
            if (rgn != IntPtr.Zero) Native.SetWindowRgn(hwnd, rgn, true);

            contentHost.Children.Clear();

            if (hasCover)
            {
                contentHost.Children.Add(new Image
                {
                    Source = entry.ArtSource,
                    Stretch = Stretch.UniformToFill,
                    Opacity = Math.Clamp(cfg.coverOpacity, 0.15, 1.0)
                });
            }
            else
            {
                // 与未拖拽桌面卡片 100% 相同的着色明度、浓度与淡淡主题微光
                byte tintV = (byte)Math.Clamp((int)Math.Round(cfg.acrylicBrightness * 255.0), 0, 255);
                byte tintA = (byte)Math.Clamp((int)Math.Round(cfg.acrylicTintOpacity * 255.0 * cfg.cardOpacity), 0, 235);
                if (tintA > 0)
                {
                    contentHost.Children.Add(new Border
                    {
                        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(tintA, tintV, tintV, tintV)),
                        IsHitTestVisible = false
                    });
                }

                contentHost.Children.Add(new Border
                {
                    IsHitTestVisible = false,
                    Background = new RadialGradientBrush
                    {
                        GradientStops =
                        {
                            new GradientStop { Color = Windows.UI.Color.FromArgb(26, entry.Tint.R, entry.Tint.G, entry.Tint.B), Offset = 0 },
                            new GradientStop { Color = Windows.UI.Color.FromArgb(0, entry.Tint.R, entry.Tint.G, entry.Tint.B), Offset = 1 }
                        }
                    }
                });

                if (entry.IsGroup && entry.GroupMembers != null && entry.GroupMembers.Count > 0)
                {
                    contentHost.Children.Add(TileCardFactory.BuildGroupMiniGrid(entry));
                }
                else if (entry.IconSource != null)
                {
                    double iconDip = Math.Max(28, cardWdip * 0.44);
                    contentHost.Children.Add(new Image
                    {
                        Source = entry.IconSource,
                        Width = iconDip,
                        Height = iconDip,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }
            }

            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, -9999, -9999, curPxW, curPxH,
                Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        }

        public void MoveToScreenCenter(int screenX, int screenY)
        {
            int x = screenX - curPxW / 2;
            int y = screenY - curPxH / 2;

            // 每帧 1:1 对齐物理屏幕绝对坐标，抓起与静止模糊度、透明度完全零误差一致！
            double ox = -(x / curScale);
            double oy = -(y / curScale);
            rawBgShift.X = ox;
            rawBgShift.Y = oy;
            blurBgShift.X = ox;
            blurBgShift.Y = oy;

            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, curPxW, curPxH,
                Native.SWP_NOACTIVATE | Native.SWP_NOSIZE);
        }

        /// <summary>悬停在可合并目标上方时，缩小内容并亮起主题色光晕，提示松手即可吸入分组。</summary>
        public void SetMergeHover(bool active)
        {
            if (mergeHoverActive == active) return;
            mergeHoverActive = active;
            mergeOverlay.Opacity = active ? 1.0 : 0.0;
            TileCardFactory.AnimateSpringScale(contentHost, active ? 0.87f : 1.0f, 0f);
        }

        public void EndDrag()
        {
            SetMergeHover(false);
            Native.SetWindowPos(hwnd, IntPtr.Zero, -9999, -9999, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            var appWin = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
            appWin?.Hide();
        }
    }
}
