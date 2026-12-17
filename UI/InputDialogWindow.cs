using System;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace TileDesk
{
    /// <summary>100% 原生 WinUI 3 DesktopAcrylic 文本输入弹窗（用于重命名与 Steam AppID 封面设置）。</summary>
    internal sealed class InputDialogWindow : Window
    {
        private static InputDialogWindow activeDialog;
        private readonly TaskCompletionSource<string> tcs = new TaskCompletionSource<string>();
        private readonly AcrylicBackdropHandle backdrop;
        private readonly ContentControl focusSink;
        private readonly TextBox box;
        private readonly Button cancelBtn;
        private readonly Button okBtn;
        private readonly IntPtr hwnd;
        private int focusSlot; // 0=输入框, 1=取消, 2=确定
        private bool firstActivated;
        private bool resolved;

        public static bool IsOpen => activeDialog != null && !activeDialog.resolved;
        public static IntPtr ActiveHwnd => activeDialog?.hwnd ?? IntPtr.Zero;

        public static void CloseActive()
        {
            var cur = activeDialog;
            activeDialog = null;
            cur?.Finish(null);
        }

        public static System.Drawing.Rectangle GetActiveScreenRect()
        {
            var cur = activeDialog;
            if (cur != null && Native.GetWindowRect(cur.hwnd, out RECT rc))
                return new System.Drawing.Rectangle(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
            return System.Drawing.Rectangle.Empty;
        }

        public static void MoveGamepadFocus(int dx, int dy)
        {
            var d = activeDialog;
            if (d == null || d.resolved) return;
            int next = d.focusSlot;
            if (dy > 0 && d.focusSlot == 0) next = 2; // 从输入框向下直接落到「确定」
            else if (dy < 0 && d.focusSlot != 0) next = 0;
            else if (dx != 0)
            {
                if (d.focusSlot == 0) next = dx > 0 ? 2 : 1;
                else next = d.focusSlot == 1 ? 2 : 1;
            }
            d.ApplyFocusSlot(next, activateInput: false);
        }

        public static void ActivateGamepadFocus()
        {
            var d = activeDialog;
            if (d == null || d.resolved) return;
            if (d.focusSlot == 0)
            {
                d.box.Focus(FocusState.Programmatic);
                d.box.SelectAll();
                d.DispatcherQueue.TryEnqueue(() => { if (!d.resolved) Native.ShowTouchKeyboard(d.hwnd); });
            }
            else if (d.focusSlot == 1) d.Finish(null);
            else d.Finish(d.box.Text);
        }

        public static void CancelGamepad() => activeDialog?.Finish(null);

        private void ApplyFocusSlot(int slot, bool activateInput = false)
        {
            focusSlot = Math.Clamp(slot, 0, 2);
            var normalBorder = new SolidColorBrush(Windows.UI.Color.FromArgb(60, 255, 255, 255));
            var whiteBorder = new SolidColorBrush(Colors.White);

            box.BorderBrush = focusSlot == 0 ? whiteBorder : normalBorder;
            box.BorderThickness = new Thickness(focusSlot == 0 ? 2.2 : 1);
            cancelBtn.BorderBrush = focusSlot == 1 ? whiteBorder : normalBorder;
            cancelBtn.BorderThickness = new Thickness(focusSlot == 1 ? 2.2 : 1);
            okBtn.BorderBrush = focusSlot == 2 ? whiteBorder : normalBorder;
            okBtn.BorderThickness = new Thickness(focusSlot == 2 ? 2.2 : 1);

            if (focusSlot == 0)
            {
                // 手柄导航切到输入框时仅画白框，不自动激活输入光标；仅鼠标打开或用户按 A 编辑时才真正激活 TextBox
                if (activateInput) box.Focus(FocusState.Programmatic);
                else focusSink.Focus(FocusState.Programmatic);
            }
            else if (focusSlot == 1) cancelBtn.Focus(FocusState.Programmatic);
            else okBtn.Focus(FocusState.Programmatic);
        }

        private InputDialogWindow(string title, string prompt, string initial, bool openedByGamepad = false)
        {
            backdrop = AcrylicBackdropHandle.Attach(
                this,
                kind: DesktopAcrylicKind.Thin,
                tintOpacity: 0.34f,
                luminosityOpacity: 0.78f,
                tintR: 28, tintG: 30, tintB: 36);

            var root = new StackPanel
            {
                Padding = new Thickness(22, 18, 22, 18),
                Spacing = 12,
                RequestedTheme = ElementTheme.Dark
            };
            root.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 17,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            root.Children.Add(new TextBlock
            {
                Text = prompt,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(200, 220, 226, 238))
            });

            box = new TextBox { Text = initial ?? "" };
            box.KeyDown += (s, e) =>
            {
                if (e.Key == VirtualKey.Enter) { e.Handled = true; Finish(box.Text); }
                else if (e.Key == VirtualKey.Escape) { e.Handled = true; Finish(null); }
            };
            root.Children.Add(box);

            var btns = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8,
                Margin = new Thickness(0, 4, 0, 0)
            };
            cancelBtn = new Button { Content = "取消", MinWidth = 84 };
            cancelBtn.Click += (s, e) => Finish(null);
            okBtn = new Button
            {
                Content = "确定",
                MinWidth = 84,
                Style = Application.Current.Resources["AccentButtonStyle"] as Style
            };
            okBtn.Click += (s, e) => Finish(box.Text);
            btns.Children.Add(cancelBtn);
            btns.Children.Add(okBtn);
            root.Children.Add(btns);

            focusSink = new ContentControl { Width = 1, Height = 1, Opacity = 0, IsHitTestVisible = false, IsTabStop = true };
            var hostGrid = new Grid();
            hostGrid.Children.Add(focusSink);
            hostGrid.Children.Add(root);
            Content = hostGrid;

            hwnd = WindowNative.GetWindowHandle(this);
            double sc = Native.GetWindowScale(hwnd);
            int pxW = (int)Math.Round(420 * sc);
            int pxH = (int)Math.Round(200 * sc);
            var wa = Native.PrimaryWorkingArea();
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
            appWin.MoveAndResize(new RectInt32(wa.Left + (wa.Width - pxW) / 2, wa.Top + (wa.Height - pxH) / 2, pxW, pxH));
            Native.SetImmersiveDarkMode(hwnd, true);
            Native.SetCornerPreference(hwnd, Native.DWMWCP_ROUND);

            Closed += (s, e) =>
            {
                if (ReferenceEquals(activeDialog, this)) activeDialog = null;
                try { backdrop?.Dispose(); } catch { }
                if (!resolved) { resolved = true; tcs.TrySetResult(null); }
            };
            Activated += (s, e) =>
            {
                if (e.WindowActivationState == WindowActivationState.Deactivated || firstActivated) return;
                firstActivated = true;
                if (openedByGamepad)
                {
                    // 手柄打开时默认白框选中输入框（非激活态），待用户按 A 再聚焦并弹出虚拟键盘
                    ApplyFocusSlot(0, activateInput: false);
                }
                else
                {
                    ApplyFocusSlot(0, activateInput: true);
                    box.SelectAll();
                }
            };
        }

        private void Finish(string val)
        {
            if (resolved) return;
            resolved = true;
            if (ReferenceEquals(activeDialog, this)) activeDialog = null;
            tcs.TrySetResult(val);
            try { Close(); } catch { }
        }

        public static Task<string> AskAsync(string title, string prompt, string initial, bool openedByGamepad = false)
        {
            CloseActive();
            var dlg = new InputDialogWindow(title, prompt, initial, openedByGamepad);
            activeDialog = dlg;
            try
            {
                dlg.Activate();
                Native.ActivatePopupWindow(dlg.hwnd);
                dlg.DispatcherQueue.TryEnqueue(() => { if (!dlg.resolved) Native.ActivatePopupWindow(dlg.hwnd); });
            }
            catch
            {
                dlg.Finish(null);
            }
            return dlg.tcs.Task;
        }
    }
}
