using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

namespace TileDesk
{
    /// <summary>
    /// 统一 WPF Application 宿主与 Win11 DWM Mica / Acrylic 系统材质封装。
    /// </summary>
    internal static class WpfHost
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ACCENTPOLICY { public int AccentState, AccentFlags, GradientColor, AnimationId; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINCOMPATTRDATA { public int Attribute; public IntPtr Data; public int SizeOfData; }

        [DllImport("user32.dll")]
        private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WINCOMPATTRDATA data);

        private const int WCA_ACCENT_POLICY = 19;
        private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
        private const int FallbackAcrylicTint = unchecked((int)0xC41C1E24);

        private static bool createdByUs;
        private static ImageSource cachedAppIconImage;
        private static ImageSource cachedSettingsBgImage;

        /// <summary>加载内嵌统一程序图标（WPF 高清冻结 ImageSource，供设置窗口任务栏图标与弹窗使用）。</summary>
        public static ImageSource AppIconImage => LoadEmbeddedImage("TileDesk.app-icon.png", ref cachedAppIconImage);

        /// <summary>加载内嵌设置中心叠底背景图（无边框高清哈基米角色画，配合 OpacityMask 淡入毛玻璃）。</summary>
        public static ImageSource SettingsBgImage => LoadEmbeddedImage("TileDesk.settings-bg.jpg", ref cachedSettingsBgImage);

        private static ImageSource LoadEmbeddedImage(string resourceName, ref ImageSource cache)
        {
            if (cache != null) return cache;
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream s = asm.GetManifestResourceStream(resourceName))
                {
                    if (s != null)
                    {
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.StreamSource = s;
                        bi.EndInit();
                        bi.Freeze();
                        cache = bi;
                        return bi;
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>加载内嵌统一程序图标（WinForms System.Drawing.Icon，供系统托盘与主窗体共享）。</summary>
        public static System.Drawing.Icon LoadAppDrawingIcon(int sizePx)
        {
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream s = asm.GetManifestResourceStream("TileDesk.app.ico"))
                {
                    if (s != null)
                        return new System.Drawing.Icon(s, new System.Drawing.Size(sizePx, sizePx));
                }
            }
            catch { }
            try
            {
                return System.Drawing.Icon.ExtractAssociatedIcon(System.Windows.Forms.Application.ExecutablePath);
            }
            catch { return System.Drawing.SystemIcons.Application; }
        }

        public static void EnsureApplication()
        {
            if (Application.Current == null)
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                createdByUs = true;
            }
        }

        public static void ShutdownIfCreated()
        {
            if (createdByUs && Application.Current != null)
            {
                try { Application.Current.Shutdown(); } catch { }
            }
        }

        public static SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            br.Freeze();
            return br;
        }

        public static SolidColorBrush FrozenBrush(System.Drawing.Color c, byte? alpha = null) =>
            FrozenBrush(alpha ?? c.A, c.R, c.G, c.B);

        public static Color ToMediaColor(System.Drawing.Color c, byte? alpha = null) =>
            Color.FromArgb(alpha ?? c.A, c.R, c.G, c.B);

        public static SolidColorBrush OnAccentBrush(System.Drawing.Color accent)
        {
            var c = ColorUtils.OnColor(accent);
            return FrozenBrush(c.A, c.R, c.G, c.B);
        }

        /// <summary>配置无边框 WPF 窗体以支持 DWM 系统材质与原生圆角。</summary>
        public static void PrepareFluentWindow(Window win, double captionHeight = 0)
        {
            win.WindowStyle = WindowStyle.None;
            win.AllowsTransparency = false;
            win.Background = Brushes.Transparent;
            win.SnapsToDevicePixels = true;
            win.UseLayoutRounding = true;
            WindowChrome.SetWindowChrome(win, new WindowChrome
            {
                CaptionHeight = captionHeight,
                ResizeBorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                GlassFrameThickness = new Thickness(-1)
            });
        }

        /// <summary>为窗口激活 Win11 系统材质（Mica Alt / Acrylic）+ 系统圆角 + 暗色模式。</summary>
        public static bool ApplySystemBackdrop(Window win, int preferredBackdrop, bool forceForeground)
        {
            IntPtr hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd == IntPtr.Zero) return false;

            try
            {
                Native.SetCornerPreference(hwnd, Native.DWMWCP_ROUND);
                Native.SetImmersiveDarkMode(hwnd, true);

                // 必须保留 WS_THICKFRAME 否则无框 WPF 窗口 DWM 不绘制系统材质
                int style = Native.GetWindowLong(hwnd, Native.GWL_STYLE);
                if ((style & Native.WS_THICKFRAME) == 0)
                {
                    Native.SetWindowLong(hwnd, Native.GWL_STYLE, style | Native.WS_THICKFRAME);
                    Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER |
                        Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
                }

                bool ok = Native.SetBackdrop(hwnd, preferredBackdrop);
                if (!ok && preferredBackdrop != Native.DWMSBT_TRANSIENTWINDOW)
                    ok = Native.SetBackdrop(hwnd, Native.DWMSBT_TRANSIENTWINDOW);
                if (!ok)
                    ok = Native.SetBackdrop(hwnd, Native.DWMSBT_MAINWINDOW);

                if (!ok)
                {
                    var policy = new ACCENTPOLICY
                    {
                        AccentState = ACCENT_ENABLE_ACRYLICBLURBEHIND,
                        AccentFlags = 2,
                        GradientColor = FallbackAcrylicTint
                    };
                    IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(ACCENTPOLICY)));
                    try
                    {
                        Marshal.StructureToPtr(policy, ptr, false);
                        var data = new WINCOMPATTRDATA
                        {
                            Attribute = WCA_ACCENT_POLICY,
                            Data = ptr,
                            SizeOfData = Marshal.SizeOf(typeof(ACCENTPOLICY))
                        };
                        SetWindowCompositionAttribute(hwnd, ref data);
                    }
                    finally { Marshal.FreeHGlobal(ptr); }
                }

                if (forceForeground)
                {
                    try { win.Activate(); } catch { }
                    Native.ForceForeground(hwnd);
                    Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER |
                        Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
                }
                return ok;
            }
            catch { return false; }
        }

        private static ResourceDictionary fluentResources;

        /// <summary>
        /// 注入 Win11 Fluent 2 风格的 Slider（圆角强调色轨道 + 悬停缩放白环滑块）与纤细悬浮圆角 ScrollBar 样式。
        /// </summary>
        public static void ApplyFluentControlsTheme(FrameworkElement target, System.Drawing.Color accent)
        {
            if (fluentResources == null)
            {
                const string xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
    <Style TargetType='Slider'>
        <Setter Property='SnapsToDevicePixels' Value='True'/>
        <Setter Property='Height' Value='24'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Slider'>
                    <Grid VerticalAlignment='Center' Background='Transparent'>
                        <Border Height='4' CornerRadius='2' Background='#38FFFFFF' VerticalAlignment='Center'/>
                        <Track x:Name='PART_Track' VerticalAlignment='Center'>
                            <Track.DecreaseRepeatButton>
                                <RepeatButton Command='Slider.DecreaseLarge' Focusable='False'>
                                    <RepeatButton.Template>
                                        <ControlTemplate TargetType='RepeatButton'>
                                            <Border Height='4' CornerRadius='2,0,0,2' Background='{DynamicResource FluentAccentBrush}' VerticalAlignment='Center'/>
                                        </ControlTemplate>
                                    </RepeatButton.Template>
                                </RepeatButton>
                            </Track.DecreaseRepeatButton>
                            <Track.IncreaseRepeatButton>
                                <RepeatButton Command='Slider.IncreaseLarge' Focusable='False'>
                                    <RepeatButton.Template>
                                        <ControlTemplate TargetType='RepeatButton'>
                                            <Border Height='16' Background='Transparent'/>
                                        </ControlTemplate>
                                    </RepeatButton.Template>
                                </RepeatButton>
                            </Track.IncreaseRepeatButton>
                            <Track.Thumb>
                                <Thumb x:Name='Thumb' Width='18' Height='18' Cursor='Hand'>
                                    <Thumb.Template>
                                        <ControlTemplate TargetType='Thumb'>
                                            <Grid>
                                                <Ellipse x:Name='Outer' Width='18' Height='18' Fill='#FF3A3D45' Stroke='#44FFFFFF' StrokeThickness='1'/>
                                                <Ellipse x:Name='Inner' Width='10' Height='10' Fill='{DynamicResource FluentAccentBrush}'/>
                                            </Grid>
                                            <ControlTemplate.Triggers>
                                                <Trigger Property='IsMouseOver' Value='True'>
                                                    <Setter TargetName='Inner' Property='Width' Value='12'/>
                                                    <Setter TargetName='Inner' Property='Height' Value='12'/>
                                                </Trigger>
                                                <Trigger Property='IsDragging' Value='True'>
                                                    <Setter TargetName='Inner' Property='Width' Value='8'/>
                                                    <Setter TargetName='Inner' Property='Height' Value='8'/>
                                                </Trigger>
                                            </ControlTemplate.Triggers>
                                        </ControlTemplate>
                                    </Thumb.Template>
                                </Thumb>
                            </Track.Thumb>
                        </Track>
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
    <Style TargetType='ScrollBar'>
        <Setter Property='Width' Value='6'/>
        <Setter Property='MinWidth' Value='6'/>
        <Setter Property='Background' Value='Transparent'/>
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='ScrollBar'>
                    <Grid Background='Transparent'>
                        <Track x:Name='PART_Track' IsDirectionReversed='True'>
                            <Track.Thumb>
                                <Thumb>
                                    <Thumb.Template>
                                        <ControlTemplate TargetType='Thumb'>
                                            <Border x:Name='Bar' CornerRadius='3' Background='#48FFFFFF' Margin='0,2'/>
                                            <ControlTemplate.Triggers>
                                                <Trigger Property='IsMouseOver' Value='True'>
                                                    <Setter TargetName='Bar' Property='Background' Value='#88FFFFFF'/>
                                                </Trigger>
                                            </ControlTemplate.Triggers>
                                        </ControlTemplate>
                                    </Thumb.Template>
                                </Thumb>
                            </Track.Thumb>
                        </Track>
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
</ResourceDictionary>";
                fluentResources = (ResourceDictionary)XamlReader.Parse(xaml);
            }
            if (!target.Resources.MergedDictionaries.Contains(fluentResources))
                target.Resources.MergedDictionaries.Add(fluentResources);
            target.Resources["FluentAccentBrush"] = FrozenBrush(accent);
        }
    }
}
