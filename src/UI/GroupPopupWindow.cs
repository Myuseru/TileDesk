using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TileDesk
{
    /// <summary>
    /// Win11 开始菜单风格虚拟分组展开浮窗（纯 DWM 系统亚克力 + 行内重命名 + 组内拖拽排序 + 拖出移出分组）：
    ///   · 与 WpfMenu 同源的纯 DWM 实体命中架构（无 WindowChrome，无点击穿透）；
    ///   · 点击标题可直接行内编辑分组名称；
    ///   · 点击子卡直接启动，右键子卡弹出完整成员菜单（弹出期间自动暂停外部点击关窗）；
    ///   · 按住子卡在弹窗内拖拽可调整组内顺序，拖出弹窗外松手则移出分组并精准落到桌面对应格子。
    /// </summary>
    internal sealed class GroupPopupWindow : Window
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
        private const int FallbackAcrylicTint = unchecked((int)0xCC181A22);

        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_NCCALCSIZE = 0x0083;
        private const int WM_NCHITTEST = 0x0084;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int HTCLIENT = 1;
        private const int MA_ACTIVATE = 1;

        private const double CardDipW = 94;
        private const double CardDipH = 136;
        private const double CardGap = 10;
        private const double DragThreshold = 8.0;

        private static readonly Brush RootBg = WpfHost.FrozenBrush(0x36, 0x14, 0x16, 0x1F);
        private static readonly Brush RootBorderNormal = WpfHost.FrozenBrush(0x2E, 0xFF, 0xFF, 0xFF);
        private static readonly Brush TileGlassBg = WpfHost.FrozenBrush(0x20, 0xFF, 0xFF, 0xFF);
        private static readonly Brush TileGlassHoverBg = WpfHost.FrozenBrush(0x34, 0xFF, 0xFF, 0xFF);
        private static readonly Brush TileBorderIdle = WpfHost.FrozenBrush(0x22, 0xFF, 0xFF, 0xFF);
        private static readonly Brush TileBorderHover = WpfHost.FrozenBrush(0x52, 0xFF, 0xFF, 0xFF);
        private static readonly Brush BadgeBg = WpfHost.FrozenBrush(0x22, 0xFF, 0xFF, 0xFF);
        private static readonly Brush HeaderBtnIdle = WpfHost.FrozenBrush(0x01, 0xFF, 0xFF, 0xFF);
        private static readonly Brush HeaderBtnHover = WpfHost.FrozenBrush(0x28, 0xFF, 0xFF, 0xFF);
        private static readonly Brush DangerHoverBg = WpfHost.FrozenBrush(0x42, 0xFF, 0x55, 0x55);
        private static readonly Brush FgPrimary = WpfHost.FrozenBrush(0xFA, 0xF5, 0xF7, 0xFC);
        private static readonly Brush FgSecondary = WpfHost.FrozenBrush(0xB8, 0xC8, 0xD0, 0xDC);
        private static readonly Brush FgHint = WpfHost.FrozenBrush(0x8E, 0xB8, 0xC2, 0xD2);
        private static readonly Brush SepBrush = WpfHost.FrozenBrush(0x1E, 0xFF, 0xFF, 0xFF);
        private static readonly FontFamily IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        private static readonly FontFamily TextFont = new FontFamily("Microsoft YaHei UI");

        private readonly TileWallForm wall;
        private string groupId;
        public string GroupId => groupId;
        public void UpdateGroupId(string newGroupId)
        {
            if (!string.IsNullOrWhiteSpace(newGroupId)) groupId = newGroupId;
        }
        private readonly System.Drawing.Point anchorScreen;
        private readonly Brush accentBrush;
        private readonly Brush accentBorderBrush;

        private Border rootBorder;
        private TextBlock titleText;
        private Border titleHitBox;
        private TextBox titleEditor;
        private TextBlock countText;
        private TextBlock hintText;
        private UniformGrid memberGrid;
        private ScrollViewer scrollViewer;

        private readonly List<TileItem> currentMembers = new List<TileItem>();
        private readonly List<Border> memberCards = new List<Border>();

        private bool isClosing;
        private bool isEditingTitle;
        private bool suppressOutsideClose;
        private bool armed;
        private DispatcherTimer graceTimer;

        // 组内排序 / 拖出移出分组交互状态
        private bool pressDown;
        private bool isDraggingMember;
        private int dragMemberIdx = -1;
        private int dropSlotIdx = -1;
        private bool dragOutsidePopup;
        private Point pressStartPt;
        private UIElement dragCaptureElement;

        // 全局外部点击检测钩子
        private IntPtr mouseHook;
        private Native.HookProc mouseProc;
        private IntPtr myHwnd;

        private double waL, waT, waR, waB;

        public GroupPopupWindow(TileWallForm wall, TileItem groupTile, System.Drawing.Point anchorScreen, System.Drawing.Color accent)
        {
            this.wall = wall;
            this.groupId = groupTile.GroupId;
            this.anchorScreen = anchorScreen;
            this.accentBrush = WpfHost.FrozenBrush(accent);
            this.accentBorderBrush = WpfHost.FrozenBrush(accent, 0xE6);

            WindowStyle = WindowStyle.None;
            AllowsTransparency = false;
            Background = Brushes.Transparent;
            SnapsToDevicePixels = true;
            UseLayoutRounding = true;
            ShowInTaskbar = false;
            Topmost = true;
            SizeToContent = SizeToContent.WidthAndHeight;
            ResizeMode = ResizeMode.NoResize;
            ShowActivated = true;

            WpfHost.ApplyFluentControlsTheme(this, accent);
            BuildUi(groupTile);
            PopulateMembers(groupTile);
            ComputeInitialPosition();
            WireLifecycleEvents();
        }

        private void BuildUi(TileItem groupTile)
        {
            rootBorder = new Border
            {
                CornerRadius = new CornerRadius(12),
                Background = RootBg,
                BorderBrush = RootBorderNormal,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 12, 14, 11),
                RenderTransformOrigin = new Point(0.5, 0.5)
            };

            var stack = new StackPanel();
            rootBorder.Child = stack;

            // ---- 顶部标题栏 ----
            var header = new Grid { Margin = new Thickness(2, 0, 2, 10) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            // 标题点击进入行内编辑
            titleText = new TextBlock
            {
                Text = groupTile.Name ?? "新建分组",
                FontFamily = TextFont,
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                Foreground = FgPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 220,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var editGlyph = new TextBlock
            {
                Text = "\uE70F",
                FontFamily = IconFont,
                FontSize = 11,
                Foreground = FgHint,
                Margin = new Thickness(6, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.65
            };

            var titleInner = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleInner.Children.Add(titleText);
            titleInner.Children.Add(editGlyph);

            titleHitBox = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 3, 7, 3),
                Margin = new Thickness(-6, -2, 6, -2),
                Background = HeaderBtnIdle,
                Cursor = Cursors.IBeam,
                ToolTip = "点击重命名分组",
                Child = titleInner
            };
            titleHitBox.MouseEnter += (s, e) => { titleHitBox.Background = HeaderBtnHover; editGlyph.Opacity = 1.0; };
            titleHitBox.MouseLeave += (s, e) => { titleHitBox.Background = HeaderBtnIdle; editGlyph.Opacity = 0.65; };
            titleHitBox.MouseLeftButtonDown += (s, e) => { e.Handled = true; BeginEditTitle(); };

            titleEditor = new TextBox
            {
                FontFamily = TextFont,
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = FgPrimary,
                CaretBrush = FgPrimary,
                Background = WpfHost.FrozenBrush(0x30, 0xFF, 0xFF, 0xFF),
                BorderBrush = accentBorderBrush,
                BorderThickness = new Thickness(1.2),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(-6, -2, 6, -2),
                MinWidth = 140,
                MaxWidth = 220,
                MaxLength = 32,
                Visibility = Visibility.Collapsed,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            titleEditor.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; CommitEditTitle(true); }
                else if (e.Key == Key.Escape) { e.Handled = true; CommitEditTitle(false); }
            };
            titleEditor.LostKeyboardFocus += (s, e) => { if (isEditingTitle) CommitEditTitle(true); };

            countText = new TextBlock
            {
                FontFamily = TextFont,
                FontSize = 11.2,
                Foreground = FgSecondary,
                VerticalAlignment = VerticalAlignment.Center
            };
            var countBadge = new Border
            {
                CornerRadius = new CornerRadius(9),
                Background = BadgeBg,
                Padding = new Thickness(7, 2, 7, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = countText
            };

            leftBar.Children.Add(titleHitBox);
            leftBar.Children.Add(titleEditor);
            leftBar.Children.Add(countBadge);
            Grid.SetColumn(leftBar, 0);
            header.Children.Add(leftBar);

            // 右侧操作按钮：在资源管理器中打开 + 解散分组 + 关闭
            var rightBar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            rightBar.Children.Add(MakeHeaderIconButton("\uE8DA", "在资源管理器中打开", false, () =>
            {
                string path = groupId;
                SafeClose();
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true }); } catch { }
            }));
            rightBar.Children.Add(MakeHeaderIconButton("\uE89F", "解散分组（将文件移回桌面）", true, () =>
            {
                SafeClose();
                try { wall.BeginInvoke((System.Windows.Forms.MethodInvoker)delegate { wall.DissolveGroup(groupId); }); } catch { }
            }));
            rightBar.Children.Add(MakeHeaderIconButton("\uE8BB", "关闭 (Esc)", false, SafeClose));
            Grid.SetColumn(rightBar, 1);
            header.Children.Add(rightBar);

            stack.Children.Add(header);

            // 分隔细线
            stack.Children.Add(new Border
            {
                Height = 1,
                Background = SepBrush,
                Margin = new Thickness(0, 0, 0, 10)
            });

            // ---- 成员网格 ----
            memberGrid = new UniformGrid { Columns = 3 };
            scrollViewer = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = 460,
                Padding = new Thickness(0, 0, 2, 0),
                Content = memberGrid
            };
            stack.Children.Add(scrollViewer);

            // ---- 底部微交互提示条 ----
            hintText = new TextBlock
            {
                Text = "拖出弹窗可移出分组 · 组内拖拽可排序 · 点击标题可重命名",
                FontFamily = TextFont,
                FontSize = 11,
                Foreground = FgHint,
                Margin = new Thickness(2, 9, 2, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            stack.Children.Add(hintText);

            Content = rootBorder;
        }

        private Border MakeHeaderIconButton(string glyph, string tooltip, bool dangerHover, Action onClick)
        {
            var btn = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(7),
                Background = HeaderBtnIdle,
                Margin = new Thickness(4, 0, 0, 0),
                Cursor = Cursors.Hand,
                ToolTip = tooltip,
                Child = new TextBlock
                {
                    Text = glyph,
                    FontFamily = IconFont,
                    FontSize = 12.5,
                    Foreground = FgSecondary,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            btn.MouseEnter += (s, e) =>
            {
                btn.Background = dangerHover ? DangerHoverBg : HeaderBtnHover;
                ((TextBlock)btn.Child).Foreground = FgPrimary;
            };
            btn.MouseLeave += (s, e) =>
            {
                btn.Background = HeaderBtnIdle;
                ((TextBlock)btn.Child).Foreground = FgSecondary;
            };
            btn.MouseLeftButtonDown += (s, e) => { e.Handled = true; };
            btn.MouseLeftButtonUp += (s, e) => { e.Handled = true; onClick?.Invoke(); };
            return btn;
        }

        private void BeginEditTitle()
        {
            if (isEditingTitle) return;
            isEditingTitle = true;
            titleEditor.Text = titleText.Text;
            titleHitBox.Visibility = Visibility.Collapsed;
            titleEditor.Visibility = Visibility.Visible;
            titleEditor.Focus();
            titleEditor.SelectAll();
        }

        private void CommitEditTitle(bool save)
        {
            if (!isEditingTitle) return;
            isEditingTitle = false;
            string next = (titleEditor.Text ?? "").Trim();
            titleEditor.Visibility = Visibility.Collapsed;
            titleHitBox.Visibility = Visibility.Visible;

            if (save && !string.IsNullOrEmpty(next) && next != titleText.Text)
            {
                titleText.Text = next;
                try
                {
                    wall.BeginInvoke((System.Windows.Forms.MethodInvoker)delegate
                    {
                        wall.RenameGroup(groupId, next);
                    });
                }
                catch { }
            }
        }

        /// <summary>同步刷新弹窗内的分组标题与成员卡片列表（成员被移出、改封面、排序或外部同步后调用）。</summary>
        public void RefreshMembers(TileItem updatedGroup)
        {
            if (isClosing) return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke((Action)(() => RefreshMembers(updatedGroup)));
                return;
            }
            if (updatedGroup == null || !updatedGroup.IsGroup || updatedGroup.GroupMembers == null)
            {
                SafeClose();
                return;
            }
            groupId = updatedGroup.GroupId;
            if (!isEditingTitle) titleText.Text = updatedGroup.Name ?? "新建文件夹";
            PopulateMembers(updatedGroup);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)ClampToWorkingArea);
        }

        private void PopulateMembers(TileItem groupTile)
        {
            memberGrid.Children.Clear();
            currentMembers.Clear();
            memberCards.Clear();
            ResetDragVisuals();

            var list = groupTile.GroupMembers;
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                    if (list[i] != null) currentMembers.Add(list[i]);
            }

            int n = currentMembers.Count;
            countText.Text = n + " 项";
            if (n == 0)
            {
                memberGrid.Columns = 1;
                memberGrid.Width = 280;
                var emptyBox = new StackPanel
                {
                    Margin = new Thickness(0, 26, 0, 22),
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                emptyBox.Children.Add(new TextBlock
                {
                    Text = "\uE8B7",
                    FontFamily = IconFont,
                    FontSize = 30,
                    Foreground = FgHint,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 8)
                });
                emptyBox.Children.Add(new TextBlock
                {
                    Text = "空文件夹",
                    FontFamily = TextFont,
                    FontSize = 13,
                    Foreground = FgSecondary,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                memberGrid.Children.Add(emptyBox);
                hintText.Text = "可将桌面磁贴拖到文件夹图标上直接放入";
                return;
            }

            int cols = n <= 6 ? Math.Max(2, Math.Min(3, n)) : 4;
            memberGrid.Columns = cols;
            memberGrid.Width = cols * (CardDipW + CardGap);

            for (int i = 0; i < n; i++)
            {
                Border card = CreateMemberCard(currentMembers[i], i);
                memberCards.Add(card);
                memberGrid.Children.Add(card);
            }
        }

        private Border CreateMemberCard(TileItem member, int idx)
        {
            bool hasArt = member.Art != null;

            var card = new Border
            {
                Width = CardDipW,
                Height = CardDipH,
                Margin = new Thickness(CardGap * 0.5),
                CornerRadius = new CornerRadius(9),
                Background = hasArt ? Brushes.Black : TileGlassBg,
                BorderBrush = TileBorderIdle,
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Cursor = Cursors.Hand,
                ToolTip = member.Name,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(1, 1)
            };

            var inner = new Grid { ClipToBounds = true };

            if (hasArt)
            {
                ImageSource artSrc = ToFrozenBitmapSource(member.Art);
                if (artSrc != null)
                {
                    var img = new Image
                    {
                        Source = artSrc,
                        Stretch = Stretch.UniformToFill,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    inner.Children.Add(img);
                }

                // 底部暗色渐变护底，保证封面上的标题依然清晰可读
                var scrim = new Border
                {
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Height = 44,
                    IsHitTestVisible = false,
                    Background = new LinearGradientBrush(
                        Color.FromArgb(0x00, 0x08, 0x0A, 0x10),
                        Color.FromArgb(0xD8, 0x08, 0x0A, 0x10),
                        new Point(0.5, 0), new Point(0.5, 1))
                };
                inner.Children.Add(scrim);

                var lbl = new TextBlock
                {
                    Text = member.Name ?? "",
                    FontFamily = TextFont,
                    FontSize = 11.2,
                    Foreground = FgPrimary,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(5, 0, 5, 6),
                    MaxHeight = 18,
                    IsHitTestVisible = false
                };
                inner.Children.Add(lbl);
            }
            else
            {
                // 无封面卡：柔和玻璃 + 居中高清图标 + 底部两行居中标题
                var contentGrid = new Grid { IsHitTestVisible = false };
                contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) });

                ImageSource icoSrc = ToFrozenBitmapSource(member.Icon);
                if (icoSrc != null)
                {
                    var img = new Image
                    {
                        Source = icoSrc,
                        Width = 44,
                        Height = 44,
                        Stretch = Stretch.Uniform,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 8, 0, 0)
                    };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    Grid.SetRow(img, 0);
                    contentGrid.Children.Add(img);
                }

                var lbl = new TextBlock
                {
                    Text = member.Name ?? "",
                    FontFamily = TextFont,
                    FontSize = 11.2,
                    Foreground = FgPrimary,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(6, 0, 6, 5),
                    MaxHeight = 32
                };
                Grid.SetRow(lbl, 1);
                contentGrid.Children.Add(lbl);
                inner.Children.Add(contentGrid);
            }

            card.Child = inner;

            // 悬停质感
            card.MouseEnter += (s, e) =>
            {
                if (isDraggingMember) return;
                if (!hasArt) card.Background = TileGlassHoverBg;
                card.BorderBrush = TileBorderHover;
                AnimateCardScale(card, 1.035);
            };
            card.MouseLeave += (s, e) =>
            {
                if (isDraggingMember) return;
                if (!hasArt) card.Background = TileGlassBg;
                card.BorderBrush = TileBorderIdle;
                AnimateCardScale(card, 1.0);
            };

            // 左键按下：启动点击或拖拽判定
            card.MouseLeftButtonDown += (s, e) =>
            {
                if (isEditingTitle) CommitEditTitle(true);
                e.Handled = true;
                pressDown = true;
                isDraggingMember = false;
                dragMemberIdx = idx;
                dropSlotIdx = -1;
                dragOutsidePopup = false;
                pressStartPt = e.GetPosition(this);
                dragCaptureElement = card;
            };

            card.MouseMove += (s, e) =>
            {
                if (!pressDown || dragMemberIdx != idx) return;
                if (e.LeftButton != MouseButtonState.Pressed)
                {
                    CancelMemberDrag();
                    return;
                }

                Point cur = e.GetPosition(this);
                if (!isDraggingMember)
                {
                    if (Math.Abs(cur.X - pressStartPt.X) >= DragThreshold ||
                        Math.Abs(cur.Y - pressStartPt.Y) >= DragThreshold)
                    {
                        isDraggingMember = true;
                        try { card.CaptureMouse(); } catch { }
                        card.Opacity = 0.36;
                        AnimateCardScale(card, 0.94);
                        Mouse.OverrideCursor = Cursors.SizeAll;
                    }
                    else return;
                }

                UpdateMemberDragFeedback();
            };

            card.MouseLeftButtonUp += (s, e) =>
            {
                if (!pressDown || dragMemberIdx != idx) return;
                e.Handled = true;
                bool wasDrag = isDraggingMember;
                bool outPopup = dragOutsidePopup;
                int targetSlot = dropSlotIdx;
                TileItem targetMember = (idx >= 0 && idx < currentMembers.Count) ? currentMembers[idx] : null;

                Native.GetCursorPos(out Native.POINT scrPt);
                CancelMemberDrag();

                if (targetMember == null) return;

                if (!wasDrag)
                {
                    SafeClose();
                    try
                    {
                        wall.BeginInvoke((System.Windows.Forms.MethodInvoker)delegate
                        {
                            wall.LaunchItem(targetMember);
                        });
                    }
                    catch { }
                    return;
                }

                if (outPopup)
                {
                    var dropPt = new System.Drawing.Point(scrPt.X, scrPt.Y);
                    try
                    {
                        wall.BeginInvoke((System.Windows.Forms.MethodInvoker)delegate
                        {
                            wall.RemoveFromGroup(groupId, targetMember, dropPt);
                        });
                    }
                    catch { }
                }
                else if (targetSlot >= 0 && targetSlot < currentMembers.Count && targetSlot != idx)
                {
                    int fromI = idx;
                    int toI = targetSlot;
                    try
                    {
                        wall.BeginInvoke((System.Windows.Forms.MethodInvoker)delegate
                        {
                            wall.ReorderGroupMember(groupId, fromI, toI);
                        });
                    }
                    catch { }
                }
            };

            card.LostMouseCapture += (s, e) =>
            {
                if (isDraggingMember) CancelMemberDrag();
            };

            // 右键成员卡：暂停外部关窗钩子后弹出完整成员菜单
            card.MouseRightButtonDown += (s, e) => { e.Handled = true; };
            card.MouseRightButtonUp += (s, e) =>
            {
                e.Handled = true;
                if (isEditingTitle) CommitEditTitle(true);
                if (idx < 0 || idx >= currentMembers.Count) return;
                TileItem clickedMember = currentMembers[idx];
                Native.GetCursorPos(out Native.POINT scrPt);
                var sp = new System.Drawing.Point(scrPt.X, scrPt.Y);

                suppressOutsideClose = true;
                try
                {
                    wall.ShowMemberMenu(groupId, clickedMember, sp);
                }
                finally
                {
                    suppressOutsideClose = false;
                    if (!isClosing && IsLoaded)
                    {
                        try
                        {
                            Activate();
                            if (myHwnd != IntPtr.Zero) Native.ForceForeground(myHwnd);
                        }
                        catch { }
                    }
                }
            };

            return card;
        }

        private void UpdateMemberDragFeedback()
        {
            if (myHwnd == IntPtr.Zero || dragMemberIdx < 0 || dragMemberIdx >= currentMembers.Count) return;
            Native.GetCursorPos(out Native.POINT pt);
            bool inside = Native.GetWindowRect(myHwnd, out RECT wr) &&
                          pt.X >= wr.Left && pt.X < wr.Right && pt.Y >= wr.Top && pt.Y < wr.Bottom;

            dragOutsidePopup = !inside;

            // 先清掉旧目标槽位高亮
            for (int i = 0; i < memberCards.Count; i++)
            {
                if (i == dragMemberIdx) continue;
                memberCards[i].BorderBrush = TileBorderIdle;
                memberCards[i].BorderThickness = new Thickness(1);
            }

            if (dragOutsidePopup)
            {
                dropSlotIdx = -1;
                rootBorder.BorderBrush = accentBorderBrush;
                hintText.Text = $"松手将「{currentMembers[dragMemberIdx].Name}」移出分组并放回桌面";
                hintText.Foreground = accentBrush;
                return;
            }

            rootBorder.BorderBrush = RootBorderNormal;
            // 在弹窗内部命中目标成员卡
            int hit = -1;
            Point relToGrid = Mouse.GetPosition(memberGrid);
            for (int i = 0; i < memberCards.Count; i++)
            {
                if (i == dragMemberIdx) continue;
                Border b = memberCards[i];
                Point tl = b.TranslatePoint(new Point(0, 0), memberGrid);
                var r = new Rect(tl, new Size(b.ActualWidth, b.ActualHeight));
                if (r.Contains(relToGrid)) { hit = i; break; }
            }

            dropSlotIdx = hit;
            if (hit >= 0 && hit < memberCards.Count)
            {
                memberCards[hit].BorderBrush = accentBorderBrush;
                memberCards[hit].BorderThickness = new Thickness(2);
                hintText.Text = $"松手调整到第 {hit + 1} 位";
                hintText.Foreground = FgPrimary;
            }
            else
            {
                hintText.Text = "继续拖出弹窗外可移出分组 · 拖到其他卡片上可排序";
                hintText.Foreground = FgSecondary;
            }
        }

        private void CancelMemberDrag()
        {
            if (dragCaptureElement != null && dragCaptureElement.IsMouseCaptured)
            {
                try { dragCaptureElement.ReleaseMouseCapture(); } catch { }
            }
            dragCaptureElement = null;
            pressDown = false;
            isDraggingMember = false;
            dragMemberIdx = -1;
            dropSlotIdx = -1;
            dragOutsidePopup = false;
            Mouse.OverrideCursor = null;
            ResetDragVisuals();
        }

        private void ResetDragVisuals()
        {
            if (rootBorder != null) rootBorder.BorderBrush = RootBorderNormal;
            if (hintText != null)
            {
                hintText.Text = "拖出弹窗可移出分组 · 组内拖拽可排序 · 点击标题可重命名";
                hintText.Foreground = FgHint;
            }
            for (int i = 0; i < memberCards.Count; i++)
            {
                memberCards[i].Opacity = 1.0;
                memberCards[i].BorderBrush = TileBorderIdle;
                memberCards[i].BorderThickness = new Thickness(1);
                AnimateCardScale(memberCards[i], 1.0);
            }
        }

        private static void AnimateCardScale(Border card, double target)
        {
            var st = card.RenderTransform as ScaleTransform;
            if (st == null) return;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(110);
            st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(target, dur) { EasingFunction = ease });
            st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(target, dur) { EasingFunction = ease });
        }

        /// <summary>将 GDI+ Bitmap 零泄漏转换为冻结的 WPF BitmapSource。</summary>
        private static BitmapSource ToFrozenBitmapSource(System.Drawing.Bitmap bmp)
        {
            if (bmp == null) return null;
            IntPtr hBmp = IntPtr.Zero;
            try
            {
                hBmp = bmp.GetHbitmap();
                var src = Imaging.CreateBitmapSourceFromHBitmap(
                    hBmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            catch { return null; }
            finally
            {
                if (hBmp != IntPtr.Zero)
                {
                    try { Native.DeleteObject(hBmp); } catch { }
                }
            }
        }

        private void ComputeInitialPosition()
        {
            rootBorder.Measure(new Size(680, 720));
            Size est = rootBorder.DesiredSize;
            var scr = System.Windows.Forms.Screen.FromPoint(anchorScreen);
            double dpiScale = Native.GetWindowDpi(IntPtr.Zero) / 96.0;
            if (dpiScale < 0.5) dpiScale = 1.0;

            waL = scr.WorkingArea.Left / dpiScale;
            waT = scr.WorkingArea.Top / dpiScale;
            waR = scr.WorkingArea.Right / dpiScale;
            waB = scr.WorkingArea.Bottom / dpiScale;

            double cx = anchorScreen.X / dpiScale;
            double cy = anchorScreen.Y / dpiScale;
            double lx = cx - est.Width * 0.5;
            double ly = cy - est.Height * 0.5;

            if (lx + est.Width + 10 > waR) lx = waR - est.Width - 10;
            if (ly + est.Height + 10 > waB) ly = waB - est.Height - 10;
            if (lx < waL + 10) lx = waL + 10;
            if (ly < waT + 10) ly = waT + 10;

            Left = lx;
            Top = ly;
        }

        private void ClampToWorkingArea()
        {
            if (isClosing) return;
            double aw = ActualWidth, ah = ActualHeight;
            if (aw < 10 || ah < 10) return;
            double nx = Left, ny = Top;
            if (nx + aw + 10 > waR) nx = Math.Max(waL + 10, waR - aw - 10);
            if (ny + ah + 10 > waB) ny = Math.Max(waT + 10, waB - ah - 10);
            if (nx < waL + 10) nx = waL + 10;
            if (ny < waT + 10) ny = waT + 10;
            if (Math.Abs(nx - Left) > 0.5) Left = nx;
            if (Math.Abs(ny - Top) > 0.5) Top = ny;
        }

        private void WireLifecycleEvents()
        {
            var tg = new TransformGroup();
            var st = new ScaleTransform(0.94, 0.94);
            var tt = new TranslateTransform(0, 6);
            tg.Children.Add(st);
            tg.Children.Add(tt);
            rootBorder.RenderTransform = tg;
            rootBorder.Opacity = 0.18;

            KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    if (isEditingTitle) { CommitEditTitle(false); e.Handled = true; }
                    else { SafeClose(); e.Handled = true; }
                }
            };

            graceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
            graceTimer.Tick += (s, e) => { graceTimer.Stop(); armed = true; };

            Closing += (s, e) =>
            {
                isClosing = true;
                CancelMemberDrag();
                RemoveOutsideHook();
            };

            Deactivated += (s, e) =>
            {
                if (!armed || isClosing || suppressOutsideClose || isDraggingMember) return;
                if (isEditingTitle) CommitEditTitle(true);
                Dispatcher.BeginInvoke((Action)SafeClose);
            };

            SourceInitialized += (s, e) =>
            {
                try
                {
                    myHwnd = new WindowInteropHelper(this).Handle;
                    var src = HwndSource.FromHwnd(myHwnd);
                    if (src != null)
                    {
                        if (src.CompositionTarget != null)
                            src.CompositionTarget.BackgroundColor = Colors.Transparent;

                        src.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                        {
                            if (msg == WM_NCCALCSIZE) { handled = true; return IntPtr.Zero; }
                            if (msg == WM_NCHITTEST) { handled = true; return new IntPtr(HTCLIENT); }
                            if (msg == WM_MOUSEACTIVATE) { handled = true; return new IntPtr(MA_ACTIVATE); }
                            return IntPtr.Zero;
                        });
                    }
                    ApplyPureDwmAcrylic(myHwnd);
                }
                catch { }
            };

            Loaded += (s, e) =>
            {
                graceTimer.Start();
                ClampToWorkingArea();
                try
                {
                    if (myHwnd == IntPtr.Zero) myHwnd = new WindowInteropHelper(this).Handle;
                    Activate();
                    Native.ForceForeground(myHwnd);
                    Native.SetWindowPos(myHwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
                }
                catch { }

                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var dur = TimeSpan.FromMilliseconds(155);
                rootBorder.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.18, 1.0, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease });
                st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1.0, dur) { EasingFunction = ease });
                st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1.0, dur) { EasingFunction = ease });
                tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, dur) { EasingFunction = ease });
            };

            Closed += (s, e) =>
            {
                isClosing = true;
                graceTimer?.Stop();
                CancelMemberDrag();
                RemoveOutsideHook();
            };
        }

        public void ShowPopup()
        {
            try { Native.ReleaseCapture(); } catch { }
            Show();
            InstallOutsideHook();
        }

        public void SafeClose()
        {
            if (isClosing) return;
            isClosing = true;
            CancelMemberDrag();
            RemoveOutsideHook();
            try { Close(); } catch { }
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

        private void InstallOutsideHook()
        {
            RemoveOutsideHook();
            try
            {
                if (myHwnd == IntPtr.Zero) myHwnd = new WindowInteropHelper(this).EnsureHandle();
                mouseProc = OutsideHookProc;
                mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseProc, Native.GetModuleHandle(null), 0);
            }
            catch { }
        }

        private void RemoveOutsideHook()
        {
            if (mouseHook != IntPtr.Zero)
            {
                try { Native.UnhookWindowsHookEx(mouseHook); } catch { }
                mouseHook = IntPtr.Zero;
            }
        }

        private IntPtr OutsideHookProc(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && !isClosing && !suppressOutsideClose && !isDraggingMember)
            {
                int msg = wParam.ToInt32();
                if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN)
                {
                    var info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                    bool inside = myHwnd != IntPtr.Zero && Native.GetWindowRect(myHwnd, out RECT wr) &&
                                  info.pt.X >= wr.Left && info.pt.X < wr.Right &&
                                  info.pt.Y >= wr.Top && info.pt.Y < wr.Bottom;
                    if (!inside)
                    {
                        RemoveOutsideHook();
                        Dispatcher.BeginInvoke((Action)(() =>
                        {
                            if (isEditingTitle) CommitEditTitle(true);
                            SafeClose();
                        }));
                    }
                }
            }
            return Native.CallNextHookEx(mouseHook, code, wParam, lParam);
        }
    }
}
