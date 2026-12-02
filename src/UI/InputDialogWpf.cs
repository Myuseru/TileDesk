using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace TileDesk
{
    /// <summary>Win11 Fluent 亚克力风格文本输入弹窗（取代旧版 WinForms InputDialog）。</summary>
    internal static class InputDialogWpf
    {
        public static string Ask(string title, string prompt, string initial, System.Drawing.Color accent)
        {
            WpfHost.EnsureApplication();
            string result = null;

            var win = new Window
            {
                Title = title,
                Icon = WpfHost.AppIconImage,
                Width = 420,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ShowInTaskbar = false,
                Topmost = true
            };
            WpfHost.PrepareFluentWindow(win, captionHeight: 36);

            var root = new Border
            {
                Padding = new Thickness(22, 18, 22, 18),
                Background = WpfHost.FrozenBrush(0x36, 0x16, 0x18, 0x1E),
                CornerRadius = new CornerRadius(10)
            };

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = title,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                Margin = new Thickness(0, 0, 0, 6)
            });
            stack.Children.Add(new TextBlock
            {
                Text = prompt,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 12.5,
                Foreground = WpfHost.FrozenBrush(0xC8, 0xDC, 0xE2, 0xEE),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 14)
            });

            var boxBorder = new Border
            {
                Background = WpfHost.FrozenBrush(0x28, 0xFF, 0xFF, 0xFF),
                BorderBrush = WpfHost.FrozenBrush(accent, 0xCC),
                BorderThickness = new Thickness(1, 1, 1, 2),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 18)
            };
            var tb = new TextBox
            {
                Text = initial ?? "",
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 13.5,
                Foreground = Brushes.White,
                CaretBrush = Brushes.White,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0)
            };
            boxBorder.Child = tb;
            stack.Children.Add(boxBorder);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnCancel = MakeBtn("取消", WpfHost.FrozenBrush(0x20, 0xFF, 0xFF, 0xFF), Brushes.White);
            var btnOk = MakeBtn("确定", WpfHost.FrozenBrush(accent), WpfHost.OnAccentBrush(accent));
            btnCancel.Margin = new Thickness(0, 0, 10, 0);

            btnCancel.Click += (s, e) => { result = null; win.Close(); };
            btnOk.Click += (s, e) => { result = tb.Text; win.Close(); };

            btns.Children.Add(btnCancel);
            btns.Children.Add(btnOk);
            stack.Children.Add(btns);

            root.Child = stack;
            win.Content = root;

            win.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape) { result = null; win.Close(); }
                else if (e.Key == Key.Enter) { result = tb.Text; win.Close(); }
            };
            win.Loaded += (s, e) =>
            {
                WpfHost.ApplySystemBackdrop(win, Native.DWMSBT_TRANSIENTWINDOW, forceForeground: true);
                tb.Focus();
                tb.SelectAll();
                root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
            };

            win.ShowDialog();
            return result;
        }

        private static Button MakeBtn(string text, Brush bg, Brush fg)
        {
            var b = new Button
            {
                Content = text,
                MinWidth = 84,
                Height = 32,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 13,
                Foreground = fg,
                Background = bg,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand
            };
            var tpl = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            bd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;
            b.Template = tpl;
            return b;
        }
    }
}
