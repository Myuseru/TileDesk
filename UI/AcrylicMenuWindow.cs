using System;
using System.Collections.Generic;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace TileDesk
{
    internal sealed class AcrylicMenuItem
    {
        public bool IsSeparator;
        public string Text;
        public string Glyph;
        public bool IsChecked;
        public bool IsToggle;
        public bool IsDanger;
        public bool IsEnabled = true;
        public Action OnClick;

        public static AcrylicMenuItem Separator() => new AcrylicMenuItem { IsSeparator = true };
        public static AcrylicMenuItem Action(string text, string glyph, Action onClick, bool danger = false, bool enabled = true) =>
            new AcrylicMenuItem { Text = text, Glyph = glyph, OnClick = onClick, IsDanger = danger, IsEnabled = enabled };
        public static AcrylicMenuItem Toggle(string text, bool isChecked, Action<bool> onToggle) =>
            new AcrylicMenuItem { Text = text, IsToggle = true, IsChecked = isChecked, OnClick = () => onToggle?.Invoke(!isChecked) };
    }

    /// <summary>
    /// 与 Windows 11 26H2 原生桌面右键菜单 100% 同源的真·GPU DesktopAcrylic 右键菜单窗口：
    ///   · 独立顶层 WinUI 3 窗口 + DesktopAcrylicController（含 TintLuminosityOpacity 且锁定 IsInputActive=true），
    ///     彻底摆脱 WS_EX_NOACTIVATE / SetWindowRgn / In-App Acrylic 导致的菜单不透明发灰问题；
    ///   · DWM 原生 8px 圆角 + 原生柔和投影 + 16px Segoe Fluent Icons + 32px 紧凑 Fluent 2 行高；
    ///   · 屏幕边缘自动避让，点击条目/外部或按 Esc 立即关闭。
    /// </summary>
    internal sealed class AcrylicMenuWindow : Window
    {
        private static AcrylicMenuWindow activeMenu;
        private readonly IntPtr hwnd;
        private readonly AcrylicBackdropHandle backdrop;
        private readonly DispatcherTimer dismissTimer;
        private readonly List<(Grid Row, Action OnClick)> actionRows = new List<(Grid, Action)>();
        private readonly SolidColorBrush hoverRowBg = new SolidColorBrush(Windows.UI.Color.FromArgb(30, 255, 255, 255));
        private readonly SolidColorBrush focusRowBg = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 255, 255, 255));
        private readonly SolidColorBrush focusRowBorder = new SolidColorBrush(Colors.White);
        private readonly SolidColorBrush transparentBrush = new SolidColorBrush(Colors.Transparent);
        private int selectedIdx = -1;
        private readonly long openedTick;
        private bool prevAnyMouseDown;
        private bool closing;

        public static void CloseActive()
        {
            if (activeMenu != null)
            {
                var m = activeMenu;
                activeMenu = null;
                m.SafeClose();
            }
        }

        public static bool IsOpen => activeMenu != null && !activeMenu.closing;
        public static IntPtr ActiveHwnd => activeMenu?.hwnd ?? IntPtr.Zero;

        public static System.Drawing.Rectangle GetActiveScreenRect()
        {
            var m = activeMenu;
            if (m != null && Native.GetWindowRect(m.hwnd, out RECT rc))
                return new System.Drawing.Rectangle(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
            return System.Drawing.Rectangle.Empty;
        }

        public static void MoveGamepadSelection(int dy)
        {
            var m = activeMenu;
            if (m == null || m.closing || m.actionRows.Count == 0) return;
            int n = m.actionRows.Count;
            int next;
            if (m.selectedIdx < 0) next = dy >= 0 ? 0 : n - 1;
            else next = (m.selectedIdx + (dy >= 0 ? 1 : -1) + n) % n;
            m.SetSelectedIndex(next);
        }

        public static void ConfirmGamepadSelection()
        {
            var m = activeMenu;
            if (m == null || m.closing || m.actionRows.Count == 0) return;
            if (m.selectedIdx < 0 || m.selectedIdx >= m.actionRows.Count)
            {
                m.SetSelectedIndex(0);
                return;
            }
            var act = m.actionRows[m.selectedIdx].OnClick;
            m.SafeClose();
            try { act?.Invoke(); } catch { }
        }

        private void SetSelectedIndex(int idx)
        {
            if (selectedIdx >= 0 && selectedIdx < actionRows.Count)
            {
                var prev = actionRows[selectedIdx].Row;
                prev.Background = transparentBrush;
                prev.BorderBrush = transparentBrush;
                prev.BorderThickness = new Thickness(0);
            }
            selectedIdx = (idx >= 0 && idx < actionRows.Count) ? idx : -1;
            if (selectedIdx >= 0)
            {
                var cur = actionRows[selectedIdx].Row;
                cur.Background = focusRowBg;
                cur.BorderBrush = focusRowBorder;
                cur.BorderThickness = new Thickness(1.8);
            }
        }

        public static void ShowAtCursor(List<AcrylicMenuItem> items, Action onClosed = null)
        {
            if (items == null || items.Count == 0) return;
            Native.GetCursorPos(out POINT pt);
            ShowAt(pt.X, pt.Y, items, onClosed, selectFirst: false);
        }

        public static void ShowAt(int screenX, int screenY, List<AcrylicMenuItem> items, Action onClosed = null, bool selectFirst = false)
        {
            if (items == null || items.Count == 0) return;
            CloseActive();
            var win = new AcrylicMenuWindow(items, screenX, screenY, onClosed);
            activeMenu = win;
            if (selectFirst && win.actionRows.Count > 0) win.SetSelectedIndex(0);
            win.Activate();
            Native.ActivatePopupWindow(win.hwnd);
            win.DispatcherQueue.TryEnqueue(() => { if (ReferenceEquals(activeMenu, win)) Native.ActivatePopupWindow(win.hwnd); });
        }

        private AcrylicMenuWindow(List<AcrylicMenuItem> items, int screenX, int screenY, Action onClosed)
        {
            openedTick = Environment.TickCount64;

            // 像素级对齐 Win11 26H2 深色原生右键菜单：DesktopAcrylicKind.Base + 深炭黑高 LuminosityOpacity
            backdrop = AcrylicBackdropHandle.Attach(
                this,
                kind: DesktopAcrylicKind.Base,
                tintOpacity: 0.42f,
                luminosityOpacity: 0.90f,
                tintR: 38, tintG: 38, tintB: 40);

            var panel = new StackPanel
            {
                Padding = new Thickness(4, 4, 4, 4),
                Spacing = 2,
                RequestedTheme = ElementTheme.Dark
            };

            double maxTextDip = 136;
            double totalHeightDip = 10;

            foreach (var it in items)
            {
                if (it.IsSeparator)
                {
                    // 与 Win11 原生菜单一致的通栏分割线
                    panel.Children.Add(new Border
                    {
                        Height = 1,
                        Margin = new Thickness(-4, 4, -4, 4),
                        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(22, 255, 255, 255))
                    });
                    totalHeightDip += 11;
                    continue;
                }

                // 估算中英文宽度（14px 字号：中文字 ~14.8dip，ASCII ~8.4dip）
                double estW = 64;
                if (!string.IsNullOrEmpty(it.Text))
                {
                    foreach (char ch in it.Text) estW += ch > 127 ? 15.0 : 8.5;
                }
                if (estW > maxTextDip) maxTextDip = estW;

                var row = new Grid
                {
                    Height = 34,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(11, 0, 14, 0),
                    Background = new SolidColorBrush(Colors.Transparent),
                    Opacity = it.IsEnabled ? 1.0 : 0.45
                };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var fgColor = it.IsDanger
                    ? Windows.UI.Color.FromArgb(255, 255, 146, 158)
                    : Windows.UI.Color.FromArgb(250, 255, 255, 255);

                string iconGlyph = it.IsToggle ? (it.IsChecked ? "\uE73E" : "") : (it.Glyph ?? "");
                if (!string.IsNullOrEmpty(iconGlyph))
                {
                    var icon = new FontIcon
                    {
                        Glyph = iconGlyph,
                        FontSize = 16,
                        Foreground = new SolidColorBrush(fgColor),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(icon, 0);
                    row.Children.Add(icon);
                }

                var label = new TextBlock
                {
                    Text = it.Text ?? "",
                    FontSize = 14,
                    Foreground = new SolidColorBrush(fgColor),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(label, 1);
                row.Children.Add(label);

                if (it.IsEnabled)
                {
                    int rowIdx = actionRows.Count;
                    actionRows.Add((row, it.OnClick));
                    row.PointerEntered += (s, e) =>
                    {
                        if (selectedIdx >= 0 && selectedIdx != rowIdx) SetSelectedIndex(-1);
                        if (selectedIdx != rowIdx) row.Background = hoverRowBg;
                    };
                    row.PointerExited += (s, e) =>
                    {
                        if (selectedIdx != rowIdx) row.Background = transparentBrush;
                    };
                    row.PointerPressed += (s, e) =>
                    {
                        if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
                        var act = it.OnClick;
                        SafeClose();
                        try { act?.Invoke(); } catch { }
                    };
                }

                panel.Children.Add(row);
                totalHeightDip += 36;
            }

            var rootBorder = new Border
            {
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(18, 255, 255, 255)),
                CornerRadius = new CornerRadius(8),
                Child = panel
            };

            rootBorder.KeyDown += (s, e) =>
            {
                if (e.Key == VirtualKey.Escape)
                {
                    e.Handled = true;
                    SafeClose();
                }
            };

            Content = rootBorder;
            hwnd = WindowNative.GetWindowHandle(this);

            double sc = Native.GetWindowScale(hwnd);
            int dipW = (int)Math.Clamp(Math.Ceiling(maxTextDip + 22), 184, 340);
            int dipH = (int)Math.Ceiling(totalHeightDip + 2);
            int pxW = (int)Math.Round(dipW * sc);
            int pxH = (int)Math.Round(dipH * sc);

            var wa = Native.PrimaryWorkingArea();
            int x = screenX + 2;
            int y = screenY + 2;
            if (x + pxW > wa.Right - 6) x = Math.Max(wa.Left + 6, screenX - pxW - 2);
            if (y + pxH > wa.Bottom - 6) y = Math.Max(wa.Top + 6, screenY - pxH - 2);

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
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, (ex | Native.WS_EX_TOOLWINDOW) & ~Native.WS_EX_APPWINDOW);

            Native.SetImmersiveDarkMode(hwnd, true);
            Native.SetCornerPreference(hwnd, Native.DWMWCP_ROUND);
            Native.SetBorderColorNone(hwnd);

            appWin.MoveAndResize(new RectInt32(x, y, pxW, pxH));

            Activated += (s, e) =>
            {
                if (e.WindowActivationState == WindowActivationState.Deactivated &&
                    Environment.TickCount64 - openedTick > 140)
                    SafeClose();
            };

            // 外部点击兜底监视：无论点击桌面空白、任务栏还是其他无焦点区域，只要在菜单矩形外按下鼠标立刻干脆关闭！
            prevAnyMouseDown = IsAnyMouseButtonDown();
            dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(28) };
            dismissTimer.Tick += (s, e) =>
            {
                if (closing) { dismissTimer.Stop(); return; }
                bool down = IsAnyMouseButtonDown();
                if (down && !prevAnyMouseDown)
                {
                    if (Native.GetCursorPos(out POINT cur) && Native.GetWindowRect(hwnd, out RECT rc))
                    {
                        bool inside = cur.X >= rc.Left && cur.X < rc.Right && cur.Y >= rc.Top && cur.Y < rc.Bottom;
                        if (!inside) SafeClose();
                    }
                }
                prevAnyMouseDown = down;
            };
            dismissTimer.Start();

            Closed += (s, e) =>
            {
                dismissTimer?.Stop();
                if (ReferenceEquals(activeMenu, this)) activeMenu = null;
                backdrop?.Dispose();
                try { onClosed?.Invoke(); } catch { }
            };
        }

        private static bool IsAnyMouseButtonDown() =>
            Native.KeyDown(Native.VK_LBUTTON) || Native.KeyDown(Native.VK_RBUTTON) || Native.KeyDown(Native.VK_MBUTTON);

        public void SafeClose()
        {
            if (closing) return;
            closing = true;
            if (ReferenceEquals(activeMenu, this)) activeMenu = null;
            dismissTimer?.Stop();
            try { Close(); } catch { }
        }
    }
}
