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
        private readonly TaskCompletionSource<string> tcs = new TaskCompletionSource<string>();
        private readonly AcrylicBackdropHandle backdrop;
        private readonly TextBox box;
        private bool resolved;

        private InputDialogWindow(string title, string prompt, string initial)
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
            var cancelBtn = new Button { Content = "取消", MinWidth = 84 };
            cancelBtn.Click += (s, e) => Finish(null);
            var okBtn = new Button
            {
                Content = "确定",
                MinWidth = 84,
                Style = Application.Current.Resources["AccentButtonStyle"] as Style
            };
            okBtn.Click += (s, e) => Finish(box.Text);
            btns.Children.Add(cancelBtn);
            btns.Children.Add(okBtn);
            root.Children.Add(btns);

            Content = root;

            IntPtr hwnd = WindowNative.GetWindowHandle(this);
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

            Closed += (s, e) => { if (!resolved) { resolved = true; tcs.TrySetResult(null); } };
            Activated += (s, e) =>
            {
                box.Focus(FocusState.Programmatic);
                box.SelectAll();
            };
        }

        private void Finish(string val)
        {
            if (resolved) return;
            resolved = true;
            tcs.TrySetResult(val);
            try { Close(); } catch { }
        }

        public static Task<string> AskAsync(string title, string prompt, string initial)
        {
            var dlg = new InputDialogWindow(title, prompt, initial);
            dlg.Activate();
            return dlg.tcs.Task;
        }
    }
}
