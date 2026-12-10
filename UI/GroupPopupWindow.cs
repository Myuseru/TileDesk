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
    /// <summary>
    /// 100% 原生 WinUI 3 DesktopAcrylic 分组文件夹展开浮窗：
    ///   · 微软官方 DesktopAcrylicBackdrop（与 Win11 26H2 系统菜单/开始菜单文件夹同源 GPU 亚克力）；
    ///   · 支持行内重命名、组内拖拽排序、按住子卡拖出弹窗外松手精准移回桌面、原生 MenuFlyout 完整成员右键菜单。
    /// </summary>
    internal sealed class GroupPopupWindow : Window
    {
        private readonly TileWallWindow wall;
        private readonly IntPtr hwnd;
        private readonly AcrylicBackdropHandle backdrop;
        private TileEntry group;
        private readonly TextBlock titleText;
        private readonly TextBox titleEditor;
        private readonly TextBlock countBadge;
        private readonly TextBlock hintText;
        private readonly VariableSizedWrapGrid itemsGrid;
        private readonly List<Grid> memberCards = new List<Grid>();

        private bool isClosing;
        private bool suppressDeactivateClose;
        private readonly long openedTick;
        private readonly DispatcherTimer dismissTimer;
        private bool prevAnyMouseDown;

        // 组内排序 / 拖出浮窗移回桌面状态
        private bool pressDown;
        private bool draggingMember;
        private int dragIdx = -1;
        private int dropIdx = -1;
        private bool dragOutside;
        private Windows.Foundation.Point pressStart;

        public string GroupPath => group?.Path;

        public GroupPopupWindow(TileWallWindow wall, TileEntry groupEntry, int anchorScreenX, int anchorScreenY)
        {
            this.wall = wall;
            this.group = groupEntry;
            openedTick = Environment.TickCount64;

            backdrop = AcrylicBackdropHandle.Attach(
                this,
                kind: DesktopAcrylicKind.Thin,
                tintOpacity: 0.30f,
                luminosityOpacity: 0.72f,
                tintR: 28, tintG: 30, tintB: 36);

            var root = new Grid
            {
                Padding = new Thickness(16, 14, 16, 12),
                RowSpacing = 10,
                RequestedTheme = ElementTheme.Dark
            };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // 顶部标题栏
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            titleText = new TextBlock
            {
                Text = group.Name ?? "新建文件夹",
                FontSize = 16,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 220,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var titleBtn = new Button
            {
                Content = titleText,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 3, 6, 3)
            };
            ToolTipService.SetToolTip(titleBtn, "点击重命名文件夹");
            titleBtn.Click += (s, e) => BeginRename();

            titleEditor = new TextBox
            {
                MinWidth = 150,
                MaxWidth = 220,
                Visibility = Visibility.Collapsed
            };
            titleEditor.KeyDown += (s, e) =>
            {
                if (e.Key == VirtualKey.Enter) { e.Handled = true; CommitRename(true); }
                else if (e.Key == VirtualKey.Escape) { e.Handled = true; CommitRename(false); }
            };
            titleEditor.LostFocus += (s, e) => CommitRename(true);

            countBadge = new TextBlock
            {
                FontSize = 12,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(190, 220, 226, 238)),
                VerticalAlignment = VerticalAlignment.Center
            };

            left.Children.Add(titleBtn);
            left.Children.Add(titleEditor);
            left.Children.Add(countBadge);
            Grid.SetColumn(left, 0);
            header.Children.Add(left);

            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            right.Children.Add(MakeIconBtn("\uE8DA", "在资源管理器中打开", () =>
            {
                string p = group.Path;
                SafeClose();
                Native.OpenFileOrFolder(p);
            }));
            right.Children.Add(MakeIconBtn("\uE89F", "解散分组（将文件移回桌面）", () =>
            {
                string p = group.Path;
                SafeClose();
                wall.DissolveFolder(p);
            }));
            right.Children.Add(MakeIconBtn("\uE8BB", "关闭 (Esc)", SafeClose));
            Grid.SetColumn(right, 1);
            header.Children.Add(right);

            Grid.SetRow(header, 0);
            root.Children.Add(header);

            itemsGrid = new VariableSizedWrapGrid
            {
                Orientation = Orientation.Horizontal,
                ItemWidth = 104,
                ItemHeight = 148,
                MaximumRowsOrColumns = 3
            };
            var scroller = new ScrollViewer
            {
                Content = itemsGrid,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = 460
            };
            Grid.SetRow(scroller, 1);
            root.Children.Add(scroller);

            hintText = new TextBlock
            {
                Text = "拖出弹窗可移回桌面 · 组内拖拽可排序 · 点击标题重命名",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(155, 210, 218, 232)),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            Grid.SetRow(hintText, 2);
            root.Children.Add(hintText);

            root.KeyDown += (s, e) =>
            {
                if (e.Key == VirtualKey.Escape && titleEditor.Visibility != Visibility.Visible)
                {
                    e.Handled = true;
                    SafeClose();
                }
            };

            var outerFrame = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(26, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = root
            };

            Content = outerFrame;
            hwnd = WindowNative.GetWindowHandle(this);

            PopulateMembers();
            ConfigureWindow(anchorScreenX, anchorScreenY);

            Activated += (s, e) =>
            {
                if (e.WindowActivationState == WindowActivationState.Deactivated &&
                    Environment.TickCount64 - openedTick > 180 &&
                    !suppressDeactivateClose && !draggingMember)
                    SafeClose();
            };

            // 外部点击兜底关闭（与 AcrylicMenuWindow 一致：点击桌面空白或任务栏也能可靠收起）
            prevAnyMouseDown = IsAnyMouseButtonDown();
            dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(32) };
            dismissTimer.Tick += (s, e) =>
            {
                if (isClosing) { dismissTimer.Stop(); return; }
                bool down = IsAnyMouseButtonDown();
                if (down && !prevAnyMouseDown &&
                    Environment.TickCount64 - openedTick > 180 &&
                    !suppressDeactivateClose && !draggingMember)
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
                backdrop?.Dispose();
            };
        }

        private static bool IsAnyMouseButtonDown() =>
            Native.KeyDown(Native.VK_LBUTTON) || Native.KeyDown(Native.VK_RBUTTON) || Native.KeyDown(Native.VK_MBUTTON);

        public void ShowAndFocus()
        {
            Activate();
            Native.SetForegroundWindow(hwnd);
        }

        private static Button MakeIconBtn(string glyph, string tip, Action onClick)
        {
            var btn = new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 13 },
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0)
            };
            ToolTipService.SetToolTip(btn, tip);
            btn.Click += (s, e) => onClick?.Invoke();
            return btn;
        }

        private void BeginRename()
        {
            titleEditor.Text = titleText.Text;
            titleText.Visibility = Visibility.Collapsed;
            titleEditor.Visibility = Visibility.Visible;
            titleEditor.Focus(FocusState.Programmatic);
            titleEditor.SelectAll();
        }

        private void CommitRename(bool save)
        {
            if (titleEditor.Visibility != Visibility.Visible) return;
            string next = (titleEditor.Text ?? "").Trim();
            titleEditor.Visibility = Visibility.Collapsed;
            titleText.Visibility = Visibility.Visible;
            if (save && !string.IsNullOrEmpty(next) && next != titleText.Text)
            {
                if (wall.RenameFolder(group.Path, next, out string newPath))
                {
                    group.Path = newPath;
                    group.Name = next;
                    titleText.Text = next;
                }
            }
        }

        public void RefreshGroup(TileEntry updated)
        {
            if (isClosing) return;
            if (updated == null) { SafeClose(); return; }
            group = updated;
            if (titleEditor.Visibility != Visibility.Visible) titleText.Text = group.Name ?? "新建文件夹";
            PopulateMembers();
        }

        public void PopulateMembers()
        {
            itemsGrid.Children.Clear();
            memberCards.Clear();
            var list = group.GroupMembers ?? new List<TileEntry>();
            countBadge.Text = list.Count + " 项";
            itemsGrid.MaximumRowsOrColumns = list.Count <= 6 ? Math.Max(2, Math.Min(3, list.Count)) : 4;

            if (list.Count == 0)
            {
                itemsGrid.ItemWidth = 260;
                itemsGrid.ItemHeight = 110;
                itemsGrid.Children.Add(new TextBlock
                {
                    Text = "空文件夹（可将桌面磁贴拖入）",
                    FontSize = 13,
                    Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(170, 220, 225, 235)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
                return;
            }

            itemsGrid.ItemWidth = 104;
            itemsGrid.ItemHeight = 148;

            for (int idx = 0; idx < list.Count; idx++)
            {
                TileEntry m = list[idx];
                int capIdx = idx;
                var card = new Grid
                {
                    Width = 94,
                    Height = 138,
                    Margin = new Thickness(5),
                    CornerRadius = new CornerRadius(9),
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 255, 255, 255)),
                    BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(30, 255, 255, 255)),
                    BorderThickness = new Thickness(1)
                };

                if (m.ArtSource != null)
                {
                    card.Children.Add(new Image { Source = m.ArtSource, Stretch = Stretch.UniformToFill });
                    card.Children.Add(new Border
                    {
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Height = 36,
                        Background = new LinearGradientBrush
                        {
                            StartPoint = new Windows.Foundation.Point(0.5, 0),
                            EndPoint = new Windows.Foundation.Point(0.5, 1),
                            GradientStops =
                            {
                                new GradientStop { Color = Windows.UI.Color.FromArgb(0, 0, 0, 0), Offset = 0 },
                                new GradientStop { Color = Windows.UI.Color.FromArgb(205, 0, 0, 0), Offset = 1 }
                            }
                        }
                    });
                }
                else if (m.IconSource != null)
                {
                    card.Children.Add(new Image
                    {
                        Source = m.IconSource,
                        Width = 44,
                        Height = 44,
                        Margin = new Thickness(0, 0, 0, 24),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                }

                card.Children.Add(new TextBlock
                {
                    Text = m.Name ?? "",
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    TextAlignment = TextAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(6, 0, 6, 6),
                    MaxLines = 2
                });

                card.RightTapped += (s, e) =>
                {
                    e.Handled = true;
                    suppressDeactivateClose = true;
                    AcrylicMenuWindow.ShowAtCursor(BuildMemberMenuItems(m), () => suppressDeactivateClose = false);
                };

                card.PointerEntered += (s, e) => { if (!draggingMember) TileCardFactory.AnimateSpringScale(card, 1.045f, -2f); };
                card.PointerExited += (s, e) => { if (!draggingMember) TileCardFactory.AnimateSpringScale(card, 1.0f, 0f); };

                card.PointerPressed += (s, e) =>
                {
                    var pt = e.GetCurrentPoint(itemsGrid);
                    if (!pt.Properties.IsLeftButtonPressed) return;
                    pressDown = true;
                    draggingMember = false;
                    dragIdx = capIdx;
                    dropIdx = -1;
                    dragOutside = false;
                    pressStart = pt.Position;
                    card.CapturePointer(e.Pointer);
                };

                card.PointerMoved += (s, e) =>
                {
                    if (!pressDown || dragIdx != capIdx) return;
                    var pt = e.GetCurrentPoint(itemsGrid);
                    if (!pt.Properties.IsLeftButtonPressed) { ResetMemberDrag(card, e.Pointer); return; }

                    if (!draggingMember)
                    {
                        if (Math.Abs(pt.Position.X - pressStart.X) < 8 && Math.Abs(pt.Position.Y - pressStart.Y) < 8) return;
                        draggingMember = true;
                        card.Opacity = 0.35;
                    }

                    Native.GetCursorPos(out POINT scrPt);
                    bool inside = Native.GetWindowRect(hwnd, out RECT wr) &&
                                  scrPt.X >= wr.Left && scrPt.X < wr.Right && scrPt.Y >= wr.Top && scrPt.Y < wr.Bottom;
                    dragOutside = !inside;

                    for (int k = 0; k < memberCards.Count; k++)
                    {
                        if (k == dragIdx) continue;
                        memberCards[k].BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(30, 255, 255, 255));
                        memberCards[k].BorderThickness = new Thickness(1);
                    }

                    if (dragOutside)
                    {
                        dropIdx = -1;
                        hintText.Text = $"松手将「{m.Name}」移出分组并放回桌面";
                    }
                    else
                    {
                        int hit = HitMemberSlot(pt.Position);
                        dropIdx = hit;
                        if (hit >= 0 && hit != dragIdx && hit < memberCards.Count)
                        {
                            memberCards[hit].BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(235, 76, 154, 255));
                            memberCards[hit].BorderThickness = new Thickness(2);
                            hintText.Text = $"松手调整到第 {hit + 1} 位";
                        }
                        else
                        {
                            hintText.Text = "继续拖出弹窗外可移回桌面 · 拖到其他卡片可排序";
                        }
                    }
                };

                card.PointerReleased += (s, e) =>
                {
                    if (!pressDown || dragIdx != capIdx) return;
                    bool wasDrag = draggingMember;
                    bool outWin = dragOutside;
                    int targetI = dropIdx;
                    Native.GetCursorPos(out POINT scrPt);
                    ResetMemberDrag(card, e.Pointer);

                    if (!wasDrag)
                    {
                        SafeClose();
                        Native.OpenFileOrFolder(m.Path);
                        return;
                    }

                    if (outWin)
                    {
                        if (wall.MoveOutOfFolder(group.Path, m.Path, scrPt))
                        {
                            group.GroupMembers?.Remove(m);
                            if (group.GroupMembers == null || group.GroupMembers.Count == 0) SafeClose();
                            else PopulateMembers();
                        }
                    }
                    else if (targetI >= 0 && targetI != capIdx && group.GroupMembers != null && targetI < group.GroupMembers.Count)
                    {
                        wall.ReorderFolderMember(group, capIdx, targetI);
                        PopulateMembers();
                    }
                };

                memberCards.Add(card);
                itemsGrid.Children.Add(card);
            }
        }

        private int HitMemberSlot(Windows.Foundation.Point gridPos)
        {
            for (int i = 0; i < memberCards.Count; i++)
            {
                if (i == dragIdx) continue;
                var gt = memberCards[i].TransformToVisual(itemsGrid);
                var tl = gt.TransformPoint(new Windows.Foundation.Point(0, 0));
                if (gridPos.X >= tl.X && gridPos.X <= tl.X + memberCards[i].ActualWidth &&
                    gridPos.Y >= tl.Y && gridPos.Y <= tl.Y + memberCards[i].ActualHeight)
                    return i;
            }
            return -1;
        }

        private void ResetMemberDrag(Grid card, Pointer ptr)
        {
            try { card.ReleasePointerCapture(ptr); } catch { }
            pressDown = false;
            draggingMember = false;
            dragIdx = -1;
            dropIdx = -1;
            dragOutside = false;
            hintText.Text = "拖出弹窗可移回桌面 · 组内拖拽可排序 · 点击标题重命名";
            for (int k = 0; k < memberCards.Count; k++)
            {
                memberCards[k].Opacity = 1.0;
                memberCards[k].BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(30, 255, 255, 255));
                memberCards[k].BorderThickness = new Thickness(1);
            }
        }

        private List<AcrylicMenuItem> BuildMemberMenuItems(TileEntry member)
        {
            var items = new List<AcrylicMenuItem>
            {
                AcrylicMenuItem.Action("打开", "\uE8A7", () => { SafeClose(); Native.OpenFileOrFolder(member.Path); }),
                AcrylicMenuItem.Action("移出分组（放回桌面）", "\uE89E", () =>
                {
                    if (wall.MoveOutOfFolder(group.Path, member.Path, null))
                    {
                        group.GroupMembers?.Remove(member);
                        if (group.GroupMembers == null || group.GroupMembers.Count == 0) SafeClose();
                        else PopulateMembers();
                    }
                }),
                AcrylicMenuItem.Separator(),
                AcrylicMenuItem.Action("打开文件所在位置", "\uE8DA", () => { SafeClose(); Native.ShowInExplorer(member.Path); }),
                AcrylicMenuItem.Action("属性", "\uE946", () => Native.ShowProperties(hwnd, member.Path)),
                AcrylicMenuItem.Separator(),
                AcrylicMenuItem.Action("设置自定义封面…", "\uE91B", async () => { suppressDeactivateClose = true; await wall.PickCustomCoverAsync(member); suppressDeactivateClose = false; }),
                AcrylicMenuItem.Action("用 Steam AppID 设置封面…", "\uE91B", async () => { suppressDeactivateClose = true; await wall.SetCoverBySteamIdAsync(member); suppressDeactivateClose = false; })
            };

            if (DesktopScanner.FindCustomCover(member) != null)
                items.Add(AcrylicMenuItem.Action("清除自定义封面", "\uE74D", () => { DesktopScanner.DeleteCustomCovers(member); wall.ReloadDesktopAsync(); }));

            items.Add(AcrylicMenuItem.Separator());
            items.Add(AcrylicMenuItem.Action("重命名…", "\uE8AC", async () => { suppressDeactivateClose = true; await wall.RenameEntryAsync(member); suppressDeactivateClose = false; }));
            items.Add(AcrylicMenuItem.Action("删除", "\uE74D", () =>
            {
                if (Native.SendToRecycleBin(hwnd, member.Path))
                {
                    group.GroupMembers?.Remove(member);
                    wall.ReloadDesktopAsync();
                    if (group.GroupMembers == null || group.GroupMembers.Count == 0) SafeClose();
                    else PopulateMembers();
                }
            }));
            return items;
        }

        private void ConfigureWindow(int anchorX, int anchorY)
        {
            double sc = Native.GetWindowScale(hwnd);
            int n = group.GroupMembers?.Count ?? 0;
            int cols = n == 0 ? 1 : (n <= 6 ? Math.Max(2, Math.Min(3, n)) : 4);
            int rows = n == 0 ? 1 : Math.Min(3, (int)Math.Ceiling(n / (double)cols));
            int dipW = n == 0 ? 310 : cols * 106 + 38;
            int dipH = n == 0 ? 195 : rows * 150 + 96;
            int pxW = (int)Math.Round(dipW * sc);
            int pxH = (int)Math.Round(dipH * sc);

            var wa = Native.PrimaryWorkingArea();
            int x = Math.Clamp(anchorX - pxW / 2, wa.Left + 12, Math.Max(wa.Left + 12, wa.Right - pxW - 12));
            int y = Math.Clamp(anchorY - pxH / 2, wa.Top + 12, Math.Max(wa.Top + 12, wa.Bottom - pxH - 12));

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

            // 与 AcrylicMenuWindow 完全同源的无框圆角弹出窗样式，彻底消除 Win11 残留的亮白 1px 怪异边框
            int style = Native.GetWindowLong(hwnd, Native.GWL_STYLE);
            Native.SetWindowLong(hwnd, Native.GWL_STYLE, (style & ~(Native.WS_CAPTION | Native.WS_THICKFRAME | Native.WS_BORDER)) | Native.WS_POPUP);
            int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, (ex | Native.WS_EX_TOOLWINDOW) & ~Native.WS_EX_APPWINDOW);

            Native.SetImmersiveDarkMode(hwnd, true);
            Native.SetCornerPreference(hwnd, Native.DWMWCP_ROUND);
            Native.SetBorderColorNone(hwnd);

            appWin.MoveAndResize(new RectInt32(x, y, pxW, pxH));
        }

        public void SafeClose()
        {
            if (isClosing) return;
            isClosing = true;
            dismissTimer?.Stop();
            backdrop?.Dispose();
            try { Close(); } catch { }
        }
    }
}
