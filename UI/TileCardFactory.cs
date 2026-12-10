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
        /// <summary>构建 2×3 迷你缩略图分组网格（可选排除正被拖出在手里的成员，避免重复显示）。</summary>
        public static Grid BuildGroupMiniGrid(TileEntry group, TileEntry excludeMember = null)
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

            var rawMembers = group.GroupMembers;
            if (rawMembers == null || rawMembers.Count == 0) return grid;

            var members = excludeMember == null
                ? rawMembers
                : rawMembers.FindAll(x => !ReferenceEquals(x, excludeMember) &&
                    !string.Equals(x.Path, excludeMember.Path, StringComparison.OrdinalIgnoreCase));
            if (members.Count == 0) return grid;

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

        /// <summary>被拖卡片松手飞入目标卡片中心：从指定起始缩放无缝承接悬浮卡，同步位移、缩小并淡出（120Hz GPU Composition）。</summary>
        public static void AnimateAbsorbIntoTarget(UIElement element, float dx, float dy, int durationMs = 185, float startScale = 0.92f)
        {
            try
            {
                Visual v = ElementCompositionPreview.GetElementVisual(element);
                Compositor comp = v.Compositor;
                ElementCompositionPreview.SetIsTranslationEnabled(element, true);

                if (element is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
                    v.CenterPoint = new Vector3((float)(fe.ActualWidth * 0.5), (float)(fe.ActualHeight * 0.5), 0f);

                var ease = comp.CreateCubicBezierEasingFunction(new Vector2(0.32f, 0.0f), new Vector2(0.20f, 1.0f));
                var dur = TimeSpan.FromMilliseconds(durationMs);

                var trans = comp.CreateVector3KeyFrameAnimation();
                trans.InsertKeyFrame(0f, Vector3.Zero);
                trans.InsertKeyFrame(1f, new Vector3(dx, dy, 0f), ease);
                trans.Duration = dur;
                v.StartAnimation("Translation", trans);

                var scale = comp.CreateVector3KeyFrameAnimation();
                scale.InsertKeyFrame(0f, new Vector3(startScale, startScale, 1f));
                scale.InsertKeyFrame(1f, new Vector3(0.24f, 0.24f, 1f), ease);
                scale.Duration = dur;
                v.StartAnimation("Scale", scale);

                var op = comp.CreateScalarKeyFrameAnimation();
                op.InsertKeyFrame(0f, 1f);
                op.InsertKeyFrame(0.68f, 0.80f);
                op.InsertKeyFrame(1f, 0f, ease);
                op.Duration = dur;
                v.StartAnimation("Opacity", op);
            }
            catch { }
        }

        /// <summary>分组卡片接收成员后的清脆弹性落定（120Hz GPU 弹簧回弹）。</summary>
        public static void AnimatePopBounce(UIElement element, float fromScale = 0.90f, float widthHint = 0f, float heightHint = 0f)
        {
            try
            {
                Visual v = ElementCompositionPreview.GetElementVisual(element);
                Compositor comp = v.Compositor;
                float w = widthHint;
                float h = heightHint;
                if (element is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
                {
                    w = (float)fe.ActualWidth;
                    h = (float)fe.ActualHeight;
                }
                if (w > 0 && h > 0) v.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);

                var anim = comp.CreateSpringVector3Animation();
                anim.Target = "Scale";
                anim.InitialValue = new Vector3(fromScale, fromScale, 1f);
                anim.FinalValue = Vector3.One;
                anim.DampingRatio = 0.58f;
                anim.Period = TimeSpan.FromMilliseconds(44);
                v.StartAnimation("Scale", anim);
            }
            catch { }
        }

        /// <summary>120Hz GPU 弹簧位移（供桌面网格与分组弹窗内部卡片让位复用）。</summary>
        public static void AnimateSlotPosition(UIElement el, double targetX, double targetY, float damping = 0.76f, int periodMs = 46)
        {
            double curX = Canvas.GetLeft(el);
            double curY = Canvas.GetTop(el);
            if (double.IsNaN(curX)) curX = targetX;
            if (double.IsNaN(curY)) curY = targetY;
            Canvas.SetLeft(el, targetX);
            Canvas.SetTop(el, targetY);
            float dx = (float)(curX - targetX);
            float dy = (float)(curY - targetY);
            if (Math.Abs(dx) < 0.5f && Math.Abs(dy) < 0.5f) return;

            try
            {
                Visual v = ElementCompositionPreview.GetElementVisual(el);
                Compositor comp = v.Compositor;
                ElementCompositionPreview.SetIsTranslationEnabled(el, true);
                var anim = comp.CreateSpringVector3Animation();
                anim.Target = "Translation";
                anim.InitialValue = new Vector3(dx, dy, 0f);
                anim.FinalValue = Vector3.Zero;
                anim.DampingRatio = damping;
                anim.Period = TimeSpan.FromMilliseconds(periodMs);
                v.StartAnimation("Translation", anim);
            }
            catch { }
        }
    }
}
