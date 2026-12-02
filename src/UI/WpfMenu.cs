using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TileDesk
{
    /// <summary>
    /// Win11 亚克力弹出菜单（纯 DWM 实体命中架构）：
    ///   · 彻底移除抢占 WM_NCHITTEST 的 WindowChrome，在 SourceInitialized 中直接接管
    ///     WM_NCCALCSIZE=0 / WM_NCHITTEST=HTCLIENT / WM_MOUSEACTIVATE=MA_ACTIVATE + DwmExtendFrameIntoClientArea(-1)，
    ///     完整保留 Win11 原生系统亚克力、圆角与阴影；
    ///   · 打开前强制 ReleaseCapture，彻底杜绝宿主窗口残留鼠标捕获劫持菜单点击；
    ///   · 防 VerifyNotClosing 同步重入崩溃 + WH_MOUSE_LL 矩形外点关窗 + 真实尺寸工作区钳制。
    /// </summary>
    internal static class WpfMenu
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public Native.POINT pt;
            public uint mouseData, flags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ACCENTPOLICY { public int AccentState, AccentFlags, GradientColor, AnimationId; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINCOMPATTRDATA { public int Attribute; public IntPtr Data; public int SizeOfData; }

        [DllImport("user32.dll")]
        private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WINCOMPATTRDATA data);

        private const int WCA_ACCENT_POLICY = 19;
        private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
        private const int FallbackAcrylicTint = unchecked((int)0xC41C1E24);

        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_NCCALCSIZE = 0x0083;
        private const int WM_NCHITTEST = 0x0084;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int HTCLIENT = 1;
        private const int MA_ACTIVATE = 1;

        private static readonly Brush RootBg = WpfHost.FrozenBrush(0x2A, 0x16, 0x18, 0x1F);
        private static readonly Brush RootBorder = WpfHost.FrozenBrush(0x28, 0xFF, 0xFF, 0xFF);
        private static readonly Brush RowIdleBg = WpfHost.FrozenBrush(0x01, 0xFF, 0xFF, 0xFF);
        private static readonly Brush HoverBg = WpfHost.FrozenBrush(0x28, 0xFF, 0xFF, 0xFF);
        private static readonly Brush PressedBg = WpfHost.FrozenBrush(0x1C, 0xFF, 0xFF, 0xFF);
        private static readonly Brush DangerHoverBg = WpfHost.FrozenBrush(0x34, 0xFF, 0x55, 0x55);
        private static readonly Brush SepBrush = WpfHost.FrozenBrush(0x24, 0xFF, 0xFF, 0xFF);
        private static readonly Brush FgNormal = WpfHost.FrozenBrush(0xF5, 0xF4, 0xF6, 0xFA);
        private static readonly Brush FgDisabled = WpfHost.FrozenBrush(0x78, 0xA6, 0xAE, 0xBA);
        private static readonly Brush FgDanger = WpfHost.FrozenBrush(0xFF, 0xFF, 0x84, 0x84);
        private static readonly FontFamily IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        private static readonly FontFamily TextFont = new FontFamily("Microsoft YaHei UI");

        private static IntPtr mouseHook;
        private static Native.HookProc mouseProc;
        private static Action activeCloseAction;
        private static IntPtr hookHwnd;

        public static int Show(IList<MenuEntry> entries, System.Drawing.Point screenPt, System.Drawing.Color accent)
        {
            if (entries == null || entries.Count == 0) return -1;
            WpfHost.EnsureApplication();

            // 终极防线：确保同线程没有任何宿主 WinForms 窗口持有鼠标捕获
            try { Native.ReleaseCapture(); } catch { }

            // 若上一个菜单尚未完全关闭（连续右键两个磁贴的嵌套场景），先安全收起旧菜单
            var prevClose = activeCloseAction;
            if (prevClose != null)
            {
                try { prevClose(); } catch { }
            }

            int result = -1;
            int pressedIdx = -1;
            int activeRow = -1;
            bool isClosing = false;

            var win = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = false,
                Background = Brushes.Transparent,
                SnapsToDevicePixels = true,
                UseLayoutRounding = true,
                ShowInTaskbar = false,
                Topmost = true,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                ShowActivated = true
            };

            Action safeClose = () =>
            {
                if (isClosing) return;
                isClosing = true;
                RemoveOutsideHook();
                try { win.Close(); } catch { }
            };

            var accentBrush = WpfHost.FrozenBrush(accent);
            var root = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = RootBg,
                BorderBrush = RootBorder,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(5, 6, 5, 6),
                RenderTransformOrigin = new Point(0.5, 0.2)
            };

            var panel = new StackPanel();
            root.Child = panel;

            var rows = new List<Border>(entries.Count);
            var validMap = new List<MenuEntry>(entries.Count);

            Action<int> setHighlight = idx =>
            {
                if (activeRow == idx) return;
                if (activeRow >= 0 && activeRow < rows.Count && rows[activeRow] != null)
                    rows[activeRow].Background = RowIdleBg;
                activeRow = idx;
                if (activeRow >= 0 && activeRow < rows.Count && rows[activeRow] != null)
                    rows[activeRow].Background = validMap[activeRow].Danger ? DangerHoverBg : HoverBg;
            };

            for (int i = 0; i < entries.Count; i++)
            {
                MenuEntry e = entries[i];
                validMap.Add(e);
                if (e == null || e.Separator)
                {
                    panel.Children.Add(new Border
                    {
                        Height = 1,
                        Margin = new Thickness(10, 5, 10, 5),
                        Background = SepBrush,
                        IsHitTestVisible = false
                    });
                    rows.Add(null);
                    continue;
                }

                var row = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Height = 34,
                    MinWidth = 224,
                    Margin = new Thickness(1),
                    Background = RowIdleBg,
                    Focusable = false,
                    Cursor = e.Enabled ? Cursors.Hand : Cursors.Arrow
                };

                var grid = new Grid { IsHitTestVisible = false };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });

                Brush fg = !e.Enabled ? FgDisabled : (e.Danger ? FgDanger : FgNormal);

                var glyph = new TextBlock
                {
                    Text = e.Glyph ?? "",
                    FontFamily = IconFont,
                    FontSize = 13.5,
                    Foreground = fg,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(glyph, 0);
                grid.Children.Add(glyph);

                var label = new TextBlock
                {
                    Text = e.Text ?? "",
                    FontFamily = TextFont,
                    FontSize = 12.8,
                    Foreground = fg,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(label, 1);
                grid.Children.Add(label);

                if (e.Checkable && e.CheckedState)
                {
                    var chk = new TextBlock
                    {
                        Text = "\uE73E",
                        FontFamily = IconFont,
                        FontSize = 12,
                        Foreground = accentBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(chk, 2);
                    grid.Children.Add(chk);
                }

                row.Child = grid;
                int rowIdx = i;
                rows.Add(row);

                if (e.Enabled)
                {
                    row.MouseEnter += (s, ev) => setHighlight(rowIdx);
                    row.MouseLeave += (s, ev) =>
                    {
                        if (pressedIdx == rowIdx) pressedIdx = -1;
                        if (activeRow == rowIdx) setHighlight(-1);
                    };
                    row.MouseLeftButtonDown += (s, ev) =>
                    {
                        pressedIdx = rowIdx;
                        row.Background = validMap[rowIdx].Danger ? DangerHoverBg : PressedBg;
                        ev.Handled = true;
                    };
                    row.MouseLeftButtonUp += (s, ev) =>
                    {
                        if (pressedIdx != rowIdx) return;
                        pressedIdx = -1;
                        result = rowIdx;
                        ev.Handled = true;
                        safeClose();
                    };
                }

                panel.Children.Add(row);
            }

            win.Content = root;

            // 预测量精确尺寸并在 Show 前钳制坐标到当前显示器工作区，消除闪跳
            root.Measure(new Size(600, 1400));
            Size est = root.DesiredSize;
            var scr = System.Windows.Forms.Screen.FromPoint(screenPt);
            double dpiScale = Native.GetWindowDpi(IntPtr.Zero) / 96.0;
            if (dpiScale < 0.5) dpiScale = 1.0;

            double waL = scr.WorkingArea.Left / dpiScale;
            double waT = scr.WorkingArea.Top / dpiScale;
            double waR = scr.WorkingArea.Right / dpiScale;
            double waB = scr.WorkingArea.Bottom / dpiScale;

            double lx = screenPt.X / dpiScale;
            double ly = screenPt.Y / dpiScale;
            if (lx + est.Width + 12 > waR) lx = Math.Max(waL + 4, lx - est.Width - 6);
            if (ly + est.Height + 16 > waB) ly = Math.Max(waT + 4, waB - est.Height - 10);
            if (lx < waL + 4) lx = waL + 4;
            if (ly < waT + 4) ly = waT + 4;
            win.Left = lx;
            win.Top = ly;

            var tt = new TranslateTransform(0, 5);
            root.RenderTransform = tt;
            root.Opacity = 0.25;

            win.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape) { result = -1; safeClose(); return; }
                if (e.Key == Key.Enter)
                {
                    if (activeRow >= 0 && activeRow < validMap.Count && validMap[activeRow] != null && validMap[activeRow].Enabled)
                    {
                        result = activeRow;
                        safeClose();
                    }
                    return;
                }
                int dir = e.Key == Key.Down ? 1 : (e.Key == Key.Up ? -1 : 0);
                if (dir == 0) return;
                int start = activeRow < 0 ? (dir > 0 ? -1 : rows.Count) : activeRow;
                for (int step = 1; step <= rows.Count; step++)
                {
                    int idx = (start + dir * step + rows.Count * 2) % rows.Count;
                    if (rows[idx] != null && validMap[idx].Enabled) { setHighlight(idx); break; }
                }
            };

            bool armed = false;
            var grace = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            grace.Tick += (s, ev) => { grace.Stop(); armed = true; };
            win.Closing += (s, ev) => { isClosing = true; };
            win.Deactivated += (s, ev) =>
            {
                if (!armed || isClosing) return;
                result = -1;
                win.Dispatcher.BeginInvoke(safeClose);
            };

            win.SourceInitialized += (s, ev) =>
            {
                try
                {
                    IntPtr h = new WindowInteropHelper(win).Handle;
                    var src = HwndSource.FromHwnd(h);
                    if (src != null)
                    {
                        if (src.CompositionTarget != null)
                            src.CompositionTarget.BackgroundColor = Colors.Transparent;

                        src.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                        {
                            if (msg == WM_NCCALCSIZE)
                            {
                                handled = true;
                                return IntPtr.Zero;
                            }
                            if (msg == WM_NCHITTEST)
                            {
                                handled = true;
                                return new IntPtr(HTCLIENT);
                            }
                            if (msg == WM_MOUSEACTIVATE)
                            {
                                handled = true;
                                return new IntPtr(MA_ACTIVATE);
                            }
                            return IntPtr.Zero;
                        });
                    }

                    ApplyPureDwmAcrylic(h);
                }
                catch { }
            };

            win.Loaded += (s, ev) =>
            {
                grace.Start();
                try
                {
                    // 用布局完成后的真实宽高做一次终极工作区边界钳制，绝不压任务栏
                    double aw = win.ActualWidth, ah = win.ActualHeight;
                    if (aw > 10 && ah > 10)
                    {
                        double nx = win.Left, ny = win.Top;
                        if (nx + aw + 6 > waR) nx = Math.Max(waL + 4, waR - aw - 6);
                        if (ny + ah + 6 > waB) ny = Math.Max(waT + 4, waB - ah - 6);
                        if (Math.Abs(nx - win.Left) > 0.5) win.Left = nx;
                        if (Math.Abs(ny - win.Top) > 0.5) win.Top = ny;
                    }

                    IntPtr h = new WindowInteropHelper(win).Handle;
                    win.Activate();
                    Native.ForceForeground(h);
                    Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
                }
                catch { }

                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(115)) { EasingFunction = ease });
                tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(5, 0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease });
            };

            var frame = new DispatcherFrame();
            win.Closed += (s, ev) =>
            {
                isClosing = true;
                grace.Stop();
                if (ReferenceEquals(activeCloseAction, safeClose)) RemoveOutsideHook();
                frame.Continue = false;
            };

            win.Show();
            InstallOutsideHook(win, safeClose);
            Dispatcher.PushFrame(frame);
            return result;
        }

        private static void ApplyPureDwmAcrylic(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int style = Native.GetWindowLong(hwnd, Native.GWL_STYLE);
                if ((style & Native.WS_THICKFRAME) == 0)
                    Native.SetWindowLong(hwnd, Native.GWL_STYLE, style | Native.WS_THICKFRAME);

                var m = new Native.MARGINS(-1);
                Native.DwmExtendFrameIntoClientArea(hwnd, ref m);
                Native.SetCornerPreference(hwnd, Native.DWMWCP_ROUND);
                Native.SetImmersiveDarkMode(hwnd, true);

                bool ok = Native.SetBackdrop(hwnd, Native.DWMSBT_TRANSIENTWINDOW);
                if (!ok) ok = Native.SetBackdrop(hwnd, Native.DWMSBT_MAINWINDOW);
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

                Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER |
                    Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
            }
            catch { }
        }

        private static void InstallOutsideHook(Window win, Action closeAction)
        {
            RemoveOutsideHook();
            try
            {
                activeCloseAction = closeAction;
                hookHwnd = new WindowInteropHelper(win).EnsureHandle();
                mouseProc = OutsideHookProc;
                mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseProc, Native.GetModuleHandle(null), 0);
            }
            catch { }
        }

        private static void RemoveOutsideHook()
        {
            if (mouseHook != IntPtr.Zero)
            {
                try { Native.UnhookWindowsHookEx(mouseHook); } catch { }
                mouseHook = IntPtr.Zero;
            }
            activeCloseAction = null;
            hookHwnd = IntPtr.Zero;
        }

        private static IntPtr OutsideHookProc(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                int msg = wParam.ToInt32();
                if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN)
                {
                    var info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                    bool inside = false;
                    if (hookHwnd != IntPtr.Zero && Native.GetWindowRect(hookHwnd, out RECT wr))
                    {
                        inside = info.pt.X >= wr.Left && info.pt.X < wr.Right &&
                                 info.pt.Y >= wr.Top && info.pt.Y < wr.Bottom;
                    }
                    if (!inside)
                    {
                        var close = activeCloseAction;
                        if (close != null)
                        {
                            RemoveOutsideHook();
                            var disp = Application.Current?.Dispatcher;
                            if (disp != null) disp.BeginInvoke(close);
                        }
                    }
                }
            }
            return Native.CallNextHookEx(mouseHook, code, wParam, lParam);
        }
    }
}
