using System;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace TileDesk
{
    /// <summary>
    /// 双模式亚克力拖拽悬浮卡片（与主墙 100% 同源）：
    ///   · 经典亚克力（默认 Acrylic）：复用主墙 1:1 物理对齐磨砂壁纸纹理随光标 120Hz 平移，抓起前后画质、大圆角与透明度零跳变；
    ///   · 亚克力性能模式（AcrylicPerformance）：零壁纸绘制，使用 CustomHostBlurBackdrop（0..32px GPU 实时模糊，支持动态壁纸）；
    ///   · 有封面卡片：统一使用 TransparentBackdrop 直透底层。
    /// </summary>
    internal sealed class DragPreviewWindow : Window
    {
        private readonly IntPtr hwnd;
        private readonly Grid cardRoot;
        private readonly Canvas bgCanvas;
        private readonly Image blurBgImg;
        private readonly TranslateTransform blurBgShift;
        private readonly Grid contentHost;
        private readonly Border mergeOverlay;
        private AcrylicBackdropHandle nativeBackdrop;
        private string activeBackdropMode;

        private int curPxW = 120, curPxH = 180;
        private double curScale = 1.0;
        private bool useWallpaperDragBg;
        private bool mergeHoverActive;

        public DragPreviewWindow()
        {
            blurBgShift = new TranslateTransform();
            blurBgImg = new Image
            {
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                RenderTransform = blurBgShift,
                IsHitTestVisible = false
            };
            bgCanvas = new Canvas { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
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
                Background = new SolidColorBrush(Colors.Transparent),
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
            AcrylicBackdropHandle.EnableTransparentWindow(this, hwnd);
            activeBackdropMode = "Transparent";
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
                (ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT) & ~(Native.WS_EX_APPWINDOW | Native.WS_EX_LAYERED));

            Native.SetImmersiveDarkMode(hwnd, true);
            Native.SetCornerPreference(hwnd, Native.DWMWCP_ROUND);
            Native.SetBorderColorNone(hwnd);
        }

        private void ApplyDragBackdrop(bool usePerfNativeBlur, Config cfg)
        {
            if (!usePerfNativeBlur)
            {
                if (!string.Equals(activeBackdropMode, "Transparent", StringComparison.Ordinal))
                {
                    nativeBackdrop?.Dispose(); nativeBackdrop = null;
                    AcrylicBackdropHandle.EnableTransparentWindow(this, hwnd);
                    Native.SetCornerPreference(hwnd, Native.DWMWCP_DONOTROUND);
                    activeBackdropMode = "Transparent";
                }
                return;
            }

            byte tintV = (byte)Math.Clamp((int)Math.Round(cfg.perfAcrylicBrightness * 255.0), 8, 245);
            float lumOp = (float)Math.Clamp(cfg.perfAcrylicLuminosity, 0.0, 0.95);
            float tintOp = Math.Clamp(lumOp * 0.45f, 0f, 0.55f);

            Native.SetCornerPreference(hwnd, DwmBackdropTilePool.CornerPreferenceForDip(cfg.perfCornerRadius));
            Native.SetImmersiveDarkMode(hwnd, tintV <= 155);

            if (string.Equals(activeBackdropMode, "AcrylicPerformance", StringComparison.Ordinal) && nativeBackdrop != null)
            {
                nativeBackdrop.UpdateParams(DesktopAcrylicKind.Thin, tintOp, lumOp, tintV, tintV, tintV);
                return;
            }

            nativeBackdrop?.Dispose(); nativeBackdrop = null;
            try { SystemBackdrop = null; } catch { }
            nativeBackdrop = AcrylicBackdropHandle.Attach(this, DesktopAcrylicKind.Thin, tintOp, lumOp, tintV, tintV, tintV);
            activeBackdropMode = "AcrylicPerformance";
        }

        public void BeginDrag(
            TileEntry entry,
            double cardWdip, double cardHdip, double scale,
            Config cfg, Windows.UI.Color accent,
            ImageSource blurSource = null, double wallDipW = 1920, double wallDipH = 1080)
        {
            curScale = Math.Max(1.0, scale);
            double dipW = Math.Max(48, cardWdip * 1.04);
            double dipH = Math.Max(48, cardHdip * 1.04);
            curPxW = (int)Math.Round(dipW * curScale);
            curPxH = (int)Math.Round(dipH * curScale);

            bool hasCover = entry.ArtSource != null;
            bool perfMode = DwmBackdropTilePool.IsPerformanceMode(cfg.wallBackdropMode);
            bool usePerfNativeBlur = !hasCover && perfMode;
            ApplyDragBackdrop(usePerfNativeBlur, cfg);

            useWallpaperDragBg = !hasCover && !perfMode && blurSource != null;
            if (useWallpaperDragBg)
            {
                blurBgImg.Width = wallDipW;
                blurBgImg.Height = wallDipH;
                blurBgImg.Source = blurSource;
                bgCanvas.Width = dipW;
                bgCanvas.Height = dipH;
                bgCanvas.Opacity = Math.Clamp(cfg.cardOpacity, 0.1, 1.0);
                bgCanvas.Visibility = Visibility.Visible;
            }
            else
            {
                blurBgImg.Source = null;
                bgCanvas.Visibility = Visibility.Collapsed;
            }

            double rad = usePerfNativeBlur
                ? DwmBackdropTilePool.EffectiveCornerDip(cfg)
                : Math.Clamp(cfg.cornerRadius, 0, 32);
            cardRoot.CornerRadius = new CornerRadius(rad);
            cardRoot.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(200, accent.R, accent.G, accent.B));
            mergeOverlay.CornerRadius = new CornerRadius(rad);
            mergeOverlay.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(245, accent.R, accent.G, accent.B));
            mergeOverlay.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(42, accent.R, accent.G, accent.B));
            mergeOverlay.Opacity = 0;
            mergeHoverActive = false;
            TileCardFactory.AnimateSpringScale(contentHost, 1.0f, 0f);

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
                if (!perfMode)
                {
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
            if (useWallpaperDragBg)
            {
                blurBgShift.X = -x / curScale;
                blurBgShift.Y = -y / curScale;
            }

            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, curPxW, curPxH,
                Native.SWP_NOACTIVATE | Native.SWP_NOSIZE);
        }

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