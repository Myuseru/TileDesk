using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace TileDesk
{
    /// <summary>
    /// 纯 GPU WinUI 3 磁贴卡片工厂与 Microsoft.UI.Composition 硬件弹簧动画助手。
    /// </summary>
    internal static class TileCardFactory
    {
        /// <summary>构建 2×3 迷你缩略图分组网格（无底部暗影、不常显名称、完整利用整卡空间）。</summary>
        public static Grid BuildGroupMiniGrid(TileEntry group)
        {
            var grid = new Grid
            {
                Padding = new Thickness(9, 8, 9, 8),
                ColumnSpacing = 6,
                RowSpacing = 6
            };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var members = group.GroupMembers;
            if (members == null || members.Count == 0) return grid;

            int total = members.Count;
            int show = Math.Min(6, total);
            int overflow = total > 6 ? (total - 5) : 0;

            for (int i = 0; i < show; i++)
            {
                TileEntry m = members[i];
                var cell = new Grid
                {
                    CornerRadius = new CornerRadius(5)
                };

                if (m.ArtSource != null)
                {
                    cell.Children.Add(new Image
                    {
                        Source = m.ArtSource,
                        Stretch = Stretch.UniformToFill
                    });
                    cell.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 255, 255, 255));
                    cell.BorderThickness = new Thickness(0.8);
                }
                else if (m.IconSource != null)
                {
                    cell.Children.Add(new Image
                    {
                        Source = m.IconSource,
                        Stretch = Stretch.Uniform,
                        Margin = new Thickness(4)
                    });
                }

                if (i == 5 && overflow > 0)
                {
                    cell.Children.Add(new Border
                    {
                        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(160, 20, 22, 30)),
                        Child = new TextBlock
                        {
                            Text = "+" + overflow,
                            FontSize = 14,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(245, 255, 255, 255)),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    });
                }

                Grid.SetColumn(cell, i % 2);
                Grid.SetRow(cell, i / 2);
                grid.Children.Add(cell);
            }
            return grid;
        }

        /// <summary>在显卡独立合成线程启动硬件级物理弹簧缩放与位移（120Hz+，零 CPU 帧循环）。</summary>
        public static void AnimateSpringScale(UIElement element, float targetScale, float offsetY = 0f)
        {
            try
            {
                Visual visual = ElementCompositionPreview.GetElementVisual(element);
                Compositor comp = visual.Compositor;

                if (element is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
                    visual.CenterPoint = new Vector3((float)(fe.ActualWidth * 0.5), (float)(fe.ActualHeight * 0.5), 0f);

                var scaleAnim = comp.CreateSpringVector3Animation();
                scaleAnim.Target = "Scale";
                scaleAnim.FinalValue = new Vector3(targetScale, targetScale, 1f);
                scaleAnim.DampingRatio = 0.72f;
                scaleAnim.Period = TimeSpan.FromMilliseconds(42);
                visual.StartAnimation("Scale", scaleAnim);

                var offsetAnim = comp.CreateSpringVector3Animation();
                offsetAnim.Target = "Translation";
                offsetAnim.FinalValue = new Vector3(0f, offsetY, 0f);
                offsetAnim.DampingRatio = 0.74f;
                offsetAnim.Period = TimeSpan.FromMilliseconds(45);
                ElementCompositionPreview.SetIsTranslationEnabled(element, true);
                visual.StartAnimation("Translation", offsetAnim);
            }
            catch { }
        }
    }
}
