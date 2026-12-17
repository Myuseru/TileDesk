using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using WinRT.Interop;

namespace TileDesk
{
    /// <summary>
    /// 原生 WinUI 3 DesktopAcrylic 本地多厂商 AI 会话浮动大窗（替代 Windows Copilot）：
    ///   · 顶栏支持拖拽移动、图钉常驻切换（非常驻时点外部失焦或拖至屏幕任意边缘松手自动收起）；
    ///   · 左侧会话列表（新建/切换/重命名/删除）+ 右侧 Gemini App 风格流式聊天区（思考过程折叠块 + 代码块一键复制 + 图片多模态）；
    ///   · 底部支持跨方案切换、模型选择与自动拉取、推理强度（关/低/中/高）、自定义系统提示词；
    ///   · 内置无限自定义多方案管理面板（OpenAI / Claude / Gemini），密钥仅本地 Windows DPAPI 加密保存。
    /// </summary>
    internal sealed class AiChatWindow : Window
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr hwnd);

        [StructLayout(LayoutKind.Sequential)]
        private struct FLASHWINFO
        {
            public uint cbSize;
            public IntPtr hwnd;
            public uint dwFlags;
            public uint uCount;
            public uint dwTimeout;
        }

        [DllImport("user32.dll")]
        private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        private const uint MONITOR_DEFAULTTONULL = 0;

        private readonly Config cfg;
        private readonly IntPtr hwnd;
        private readonly AppWindow appWin;
        private readonly AcrylicBackdropHandle backdrop;

        private Windows.UI.Color accentColor;
        private List<AiProfile> profiles;
        private List<AiSession> sessions;
        private AiSession activeSession;
        private readonly List<AiAttachment> pendingAttachments = new List<AiAttachment>();

        private bool isVisible;
        private bool isHiding;
        private bool forceClosing;
        private bool suppressDeactivateHide;
        private bool pinned;
        private long touchKeyboardGraceUntilTick;
        private ScrollViewer profilesFormScroll;
        private ContentControl gamepadFocusSink;
        private sealed class SessionStreamState
        {
            public CancellationTokenSource Cts;
            public AiMessage AssistantMsg;
            public readonly StringBuilder ThinkSb = new StringBuilder();
            public readonly StringBuilder TextSb = new StringBuilder();
            public string ModelName;
            public Border ThinkCard;
            public TextBlock ThinkHeader;
            public TextBlock ThinkBody;
            public TextBlock ContentBody;
        }

        private long shownTick;
        private bool uiSyncing;
        private readonly Dictionary<string, SessionStreamState> activeStreams = new Dictionary<string, SessionStreamState>(StringComparer.OrdinalIgnoreCase);
        private DispatcherTimer settleFocusTimer;
        private DispatcherTimer blurGuardTimer;

        /// <summary>会话在后台（窗口隐藏或当前正看其他会话）完成回复时触发：(sessionId, usedModelName, sessionTitle)。</summary>
        public Action<string, string, string> OnBackgroundReplyReady;
        /// <summary>用户查看了指定会话时触发，用于自动收起该会话在屏幕边缘的 Chibi 提醒。</summary>
        public Action<string> OnSessionViewed;

        // VSync 整窗边缘抽屉滑入/滑出状态（纯 SWP_NOSIZE GPU 平移，0 重排、0 闪烁、不碰亚克力材质）
        private ScreenEdge lastOpenEdge = ScreenEdge.Bottom;
        private int slideFromX, slideFromY, slideToX, slideToY;
        private int slideDurationMs;
        private bool slideClosing;
        private bool slideActive;
        private Stopwatch slideWatch;
        private DispatcherTimer slideFallbackTimer;

        // 顶栏拖动移动窗口状态
        private bool draggingWindow;
        private POINT dragStartCursor;
        private int dragStartWinX, dragStartWinY;

        // UI 核心元素
        private readonly Grid rootGrid;
        private readonly Grid mainBody;
        private readonly Border outerFrame;
        private readonly Button pinBtn;
        private readonly FontIcon pinIcon;
        private readonly TextBlock topSubTitle;
        private readonly Button configToggleBtn;

        private readonly Grid chatLayoutGrid;
        private readonly StackPanel sessionListPanel;
        private readonly ScrollViewer messagesScroller;
        private readonly StackPanel messagesPanel;
        private readonly StackPanel pendingImagesPanel;
        private readonly TextBox inputBox;
        private readonly ComboBox profileCombo;
        private readonly ComboBox modelCombo;
        private readonly Button refreshModelsBtn;
        private readonly ComboBox effortCombo;
        private readonly Button webSearchBtn;
        private readonly Border webSearchBg;
        private readonly FontIcon webSearchIcon;
        private bool webSearchHovered;
        private readonly Button sysPromptBtn;
        private readonly Button sendBtn;
        private readonly FontIcon sendBtnIcon;

        // 内置多方案配置面板
        private readonly Grid profilesOverlay;
        private readonly StackPanel profileListPanel;
        private readonly TextBox profNameBox;
        private readonly ComboBox profProtocolCombo;
        private readonly TextBox profBaseUrlBox;
        private readonly PasswordBox profApiKeyBox;
        private readonly TextBox profSysPromptBox;
        private readonly TextBlock profStatusText;
        private readonly Button profFetchBtn;
        private AiProfile editingProfile;

        public bool IsShown => isVisible;
        public IntPtr Hwnd => hwnd;
        public bool IsProfilesOpen => profilesOverlay.Visibility == Visibility.Visible;
        private int gamepadChatIdx = -1;
        private int gamepadProfIdx = -1;

        public AiChatWindow(Config config, Windows.UI.Color accent)
        {
            cfg = config;
            accentColor = accent;
            pinned = cfg.aiWindowPinned;
            Title = "TileDesk AI";

            profiles = AiDataStore.LoadProfiles();
            sessions = AiDataStore.LoadSessions();
            if (sessions.Count == 0) sessions.Add(CreateBlankSession());
            activeSession = sessions[0];

            backdrop = AcrylicBackdropHandle.Attach(
                this,
                kind: DesktopAcrylicKind.Thin,
                tintOpacity: 0.34f,
                luminosityOpacity: 0.80f,
                tintR: 22, tintG: 24, tintB: 32);

            // ============================================================
            //  顶栏（可拖拽移动、图钉常驻、配置方案、关闭收起）
            // ============================================================
            var topBar = new Grid
            {
                Height = 46,
                Padding = new Thickness(14, 0, 10, 0),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 255, 255, 255))
            };
            topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9, VerticalAlignment = VerticalAlignment.Center };
            titleLeft.Children.Add(new FontIcon { Glyph = "\uE99A", FontSize = 15, Foreground = new SolidColorBrush(accentColor) });
            topSubTitle = new TextBlock
            {
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            titleLeft.Children.Add(topSubTitle);
            Grid.SetColumn(titleLeft, 0);
            topBar.Children.Add(titleLeft);

            var topRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };

            pinIcon = new FontIcon { Glyph = "\uE718", FontSize = 13 };
            pinBtn = new Button
            {
                Content = pinIcon,
                Width = 32,
                Height = 32,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent)
            };
            pinBtn.Click += (s, e) => TogglePinned();

            configToggleBtn = MakeTopIconBtn("\uE713", "管理 API 接口方案（OpenAI / Claude / Gemini）", () => ToggleProfilesPanel());
            var closeBtn = MakeTopIconBtn("\uE8BB", "收起窗口 (Esc)", () => HidePopup());

            topRight.Children.Add(pinBtn);
            topRight.Children.Add(configToggleBtn);
            topRight.Children.Add(closeBtn);
            Grid.SetColumn(topRight, 1);
            topBar.Children.Add(topRight);

            // 顶栏拖拽：移动窗口，且非常驻时拖到屏幕任意边缘松手自动收起
            topBar.PointerPressed += OnTopBarPointerPressed;
            topBar.PointerMoved += OnTopBarPointerMoved;
            topBar.PointerReleased += OnTopBarPointerReleased;
            topBar.PointerCaptureLost += (s, e) => draggingWindow = false;

            // ============================================================
            //  左侧会话列表 + 右侧主聊天区
            // ============================================================
            var leftSidebar = new Grid
            {
                Width = 224,
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(20, 0, 0, 0)),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(26, 255, 255, 255)),
                BorderThickness = new Thickness(0, 0, 1, 0),
                Padding = new Thickness(10, 10, 10, 10),
                RowSpacing = 10
            };
            leftSidebar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            leftSidebar.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var newChatBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 36,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(36, accentColor.R, accentColor.G, accentColor.B)),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(85, accentColor.R, accentColor.G, accentColor.B)),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 7,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE710", FontSize = 12 },
                        new TextBlock { Text = "新建对话", FontSize = 13, FontWeight = FontWeights.SemiBold }
                    }
                }
            };
            newChatBtn.Click += (s, e) => CreateAndSelectNewSession();
            Grid.SetRow(newChatBtn, 0);
            leftSidebar.Children.Add(newChatBtn);

            sessionListPanel = new StackPanel { Spacing = 4 };
            var sessionScroller = new ScrollViewer
            {
                Content = sessionListPanel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            Grid.SetRow(sessionScroller, 1);
            leftSidebar.Children.Add(sessionScroller);

            // 右侧主区域（消息区 + 底部 Gemini 胶囊输入区）
            var rightArea = new Grid { Padding = new Thickness(18, 12, 18, 14), RowSpacing = 12 };
            rightArea.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            rightArea.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            messagesPanel = new StackPanel { Spacing = 14, Padding = new Thickness(2, 4, 10, 12) };
            messagesScroller = new ScrollViewer
            {
                Content = messagesPanel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            Grid.SetRow(messagesScroller, 0);
            rightArea.Children.Add(messagesScroller);

            // 底部输入胶囊底座
            var composerCard = new Border
            {
                CornerRadius = new CornerRadius(14),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(38, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(44, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 10)
            };
            var composerSp = new StackPanel { Spacing = 8 };

            pendingImagesPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Visibility = Visibility.Collapsed
            };
            composerSp.Children.Add(pendingImagesPanel);

            inputBox = new TextBox
            {
                PlaceholderText = "输入消息（Enter 发送，Shift+Enter 换行，Ctrl+V 可直接粘贴截图）…",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 132,
                MinHeight = 42,
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                FontSize = 14
            };
            inputBox.PreviewKeyDown += OnInputPreviewKeyDown;
            composerSp.Children.Add(inputBox);

            // 底部控制条：图片 + 方案 + 模型 + 刷新 + 推理强度 + 系统提示词 + 发送
            var controlsGrid = new Grid { ColumnSpacing = 6 };
            controlsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            controlsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftTools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

            var attachBtn = MakeMiniToolBtn("\uEB9F", "添加图片（支持多模态对话，也可直接 Ctrl+V 粘贴截图）", async () => await PickImageAttachmentsAsync());
            leftTools.Children.Add(attachBtn);

            profileCombo = new ComboBox { Width = 128, FontSize = 12, PlaceholderText = "选择方案" };
            profileCombo.SelectionChanged += OnProfileComboChanged;
            leftTools.Children.Add(profileCombo);

            modelCombo = new ComboBox { Width = 172, FontSize = 12, IsEditable = false, PlaceholderText = "请先拉取模型" };
            modelCombo.SelectionChanged += OnModelComboChanged;
            leftTools.Children.Add(modelCombo);

            refreshModelsBtn = MakeMiniToolBtn("\uE72C", "从接口自动拉取模型列表", async () => await FetchCurrentProfileModelsAsync());
            leftTools.Children.Add(refreshModelsBtn);

            effortCombo = new ComboBox { Width = 92, FontSize = 12 };
            effortCombo.Items.Add(new ComboBoxItem { Tag = "Off", Content = "推理: 关" });
            effortCombo.Items.Add(new ComboBoxItem { Tag = "Low", Content = "推理: 低" });
            effortCombo.Items.Add(new ComboBoxItem { Tag = "Medium", Content = "推理: 中" });
            effortCombo.Items.Add(new ComboBoxItem { Tag = "High", Content = "推理: 高" });
            effortCombo.SelectionChanged += OnEffortComboChanged;
            leftTools.Children.Add(effortCombo);

            webSearchIcon = new FontIcon { Glyph = "\uE774", FontSize = 13 };
            webSearchBg = new Border
            {
                Width = 32, Height = 32,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Child = webSearchIcon
            };
            webSearchBtn = new Button
            {
                Content = webSearchBg,
                Width = 32, Height = 32, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0)
            };
            // 屏蔽 WinUI 默认 PointerOver/Pressed 灰色覆盖，交由内部 webSearchBg 实时响应开关与悬停态
            var clearBrush = new SolidColorBrush(Colors.Transparent);
            webSearchBtn.Resources["ButtonBackgroundPointerOver"] = clearBrush;
            webSearchBtn.Resources["ButtonBackgroundPressed"] = clearBrush;
            webSearchBtn.Resources["ButtonBorderBrushPointerOver"] = clearBrush;
            webSearchBtn.Resources["ButtonBorderBrushPressed"] = clearBrush;
            webSearchBtn.PointerEntered += (s, e) => { webSearchHovered = true; UpdateWebSearchButtonVisual(); };
            webSearchBtn.PointerExited += (s, e) => { webSearchHovered = false; UpdateWebSearchButtonVisual(); };
            webSearchBtn.Click += (s, e) => ToggleWebSearch();
            leftTools.Children.Add(webSearchBtn);

            sysPromptBtn = MakeMiniToolBtn("\uE8BD", "设置系统提示词 (System Prompt)", OpenSystemPromptFlyout);
            leftTools.Children.Add(sysPromptBtn);

            Grid.SetColumn(leftTools, 0);
            controlsGrid.Children.Add(leftTools);

            sendBtnIcon = new FontIcon { Glyph = "\uE724", FontSize = 14 };
            sendBtn = new Button
            {
                Content = sendBtnIcon,
                Width = 38,
                Height = 34,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(220, accentColor.R, accentColor.G, accentColor.B)),
                Foreground = new SolidColorBrush(Colors.White),
                BorderThickness = new Thickness(0)
            };
            ToolTipService.SetToolTip(sendBtn, "发送 / 停止生成");
            sendBtn.Click += async (s, e) =>
            {
                if (activeSession != null && activeStreams.TryGetValue(activeSession.Id, out var running))
                {
                    try { running.Cts?.Cancel(); } catch { }
                    return;
                }
                await SendCurrentMessageAsync();
            };
            Grid.SetColumn(sendBtn, 1);
            controlsGrid.Children.Add(sendBtn);

            composerSp.Children.Add(controlsGrid);
            composerCard.Child = composerSp;
            Grid.SetRow(composerCard, 1);
            rightArea.Children.Add(composerCard);

            chatLayoutGrid = new Grid();
            chatLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            chatLayoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(leftSidebar, 0);
            Grid.SetColumn(rightArea, 1);
            chatLayoutGrid.Children.Add(leftSidebar);
            chatLayoutGrid.Children.Add(rightArea);

            // ============================================================
            //  内置 API 接口方案管理面板（无限新增/编辑/删除多中转方案）
            // ============================================================
            profilesOverlay = BuildProfilesOverlay(
                out profileListPanel, out profNameBox, out profProtocolCombo,
                out profBaseUrlBox, out profApiKeyBox, out profSysPromptBox,
                out profStatusText, out profFetchBtn);

            mainBody = new Grid();
            mainBody.Children.Add(chatLayoutGrid);
            mainBody.Children.Add(profilesOverlay);

            gamepadFocusSink = new ContentControl { Width = 1, Height = 1, Opacity = 0, IsHitTestVisible = false, IsTabStop = true };
            rootGrid = new Grid { RequestedTheme = ElementTheme.Dark };
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(topBar, 0);
            Grid.SetRow(mainBody, 1);
            rootGrid.Children.Add(gamepadFocusSink);
            rootGrid.Children.Add(topBar);
            rootGrid.Children.Add(mainBody);

            rootGrid.KeyDown += (s, e) =>
            {
                if (e.Key == VirtualKey.Escape)
                {
                    e.Handled = true;
                    if (profilesOverlay.Visibility == Visibility.Visible) HideProfilesPanel();
                    else HidePopup();
                }
            };

            outerFrame = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(28, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = rootGrid
            };
            Content = outerFrame;

            hwnd = WindowNative.GetWindowHandle(this);
            appWin = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
            ConfigureWindow();
            UpdatePinVisual();

            Activated += (s, e) =>
            {
                if (e.WindowActivationState == WindowActivationState.Deactivated)
                {
                    if (!Native.KeyDown(Native.VK_LBUTTON)) StopSettleFocusTimer();
                    if (CanAutoHideOnBlur() && Environment.TickCount64 - shownTick > 140 && !IsTouchKeyboardActive())
                    {
                        HidePopup();
                    }
                }
            };

            blurGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            blurGuardTimer.Tick += (s, e) =>
            {
                if (!isVisible || isHiding) { blurGuardTimer.Stop(); return; }
                if (!CanAutoHideOnBlur()) return;
                // 等待拉出手势的左键松开并度过极短 150ms 稳定期；之后只要前台已切走（且非触摸键盘）就自动收起，杜绝失焦滞留
                if (settleFocusTimer != null && settleFocusTimer.IsEnabled) return;
                if (Environment.TickCount64 - shownTick <= 150) return;

                IntPtr fg = GetForegroundWindow();
                if (fg != hwnd && !IsTouchKeyboardActive(fg))
                {
                    HidePopup();
                }
            };

            Closed += (s, e) =>
            {
                StopSettleFocusTimer();
                blurGuardTimer?.Stop();
                StopSlideAnim();
                CancelAllStreams();
                backdrop?.Dispose();
            };

            RefreshSessionListUI();
            SyncControlsFromSession();
            RenderMessages();
        }

        private void ConfigureWindow()
        {
            if (appWin.Presenter is OverlappedPresenter p)
            {
                p.SetBorderAndTitleBar(false, false);
                p.IsResizable = false;
                p.IsMinimizable = false;
                p.IsMaximizable = false;
                p.IsAlwaysOnTop = true;
            }
            try { appWin.IsShownInSwitchers = false; } catch { }

            // 关键：必须同时移除 WS_CAPTION | WS_THICKFRAME | WS_BORDER，彻底消除 Win11 顶部 6px 非客户区诡异黑边！
            int style = Native.GetWindowLong(hwnd, Native.GWL_STYLE);
            Native.SetWindowLong(hwnd, Native.GWL_STYLE, (style & ~(Native.WS_CAPTION | Native.WS_THICKFRAME | Native.WS_BORDER)) | Native.WS_POPUP);
            int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, (ex | Native.WS_EX_TOOLWINDOW) & ~Native.WS_EX_APPWINDOW);

            Native.SetImmersiveDarkMode(hwnd, true);
            Native.SetCornerPreference(hwnd, Native.DWMWCP_ROUND);
            Native.SetBorderColorNone(hwnd);

            PositionWindowForEdge(ScreenEdge.Bottom);
            appWin.Hide();
        }

        private (int x, int y, int w, int h) CalcRestRectForEdge(ScreenEdge edge)
        {
            double sc = Native.GetWindowScale(hwnd);
            var wa = Native.PrimaryWorkingArea();
            int pxW = Math.Min((int)Math.Round(980 * sc), Math.Max(680, wa.Width - 64));
            int pxH = Math.Min((int)Math.Round(680 * sc), Math.Max(480, wa.Height - 64));

            int x = wa.Left + (wa.Width - pxW) / 2;
            int y = wa.Top + (wa.Height - pxH) / 2;
            int margin = (int)Math.Round(22 * sc);

            if (edge == ScreenEdge.Bottom) y = Math.Max(wa.Top + margin, wa.Bottom - pxH - margin);
            else if (edge == ScreenEdge.Top) y = wa.Top + margin;
            else if (edge == ScreenEdge.Left) x = wa.Left + margin;
            else if (edge == ScreenEdge.Right) x = Math.Max(wa.Left + margin, wa.Right - pxW - margin);

            return (x, y, pxW, pxH);
        }

        private (int x, int y) CalcOffscreenPosForEdge(ScreenEdge edge, int curX, int curY, int pxW, int pxH)
        {
            var scr = Native.PrimaryScreenBounds();
            // 检查目标边缘外侧是否接有副屏：无副屏则完整滑出屏幕边缘，有副屏则温和短距离滑退避免串屏
            POINT probe = edge switch
            {
                ScreenEdge.Top => new POINT(scr.Left + scr.Width / 2, scr.Top - 16),
                ScreenEdge.Left => new POINT(scr.Left - 16, scr.Top + scr.Height / 2),
                ScreenEdge.Right => new POINT(scr.Right + 16, scr.Top + scr.Height / 2),
                _ => new POINT(scr.Left + scr.Width / 2, scr.Bottom + 16)
            };
            bool hasAdjacentMonitor = MonitorFromPoint(probe, MONITOR_DEFAULTTONULL) != IntPtr.Zero;
            int shortSlide = (int)Math.Round(120 * Native.GetWindowScale(hwnd));

            return edge switch
            {
                ScreenEdge.Top => (curX, hasAdjacentMonitor ? curY - shortSlide : scr.Top - pxH - 12),
                ScreenEdge.Left => (hasAdjacentMonitor ? curX - shortSlide : scr.Left - pxW - 12, curY),
                ScreenEdge.Right => (hasAdjacentMonitor ? curX + shortSlide : scr.Right + 12, curY),
                _ => (curX, hasAdjacentMonitor ? curY + shortSlide : scr.Bottom + 12)
            };
        }

        private void PositionWindowForEdge(ScreenEdge edge)
        {
            var (x, y, pxW, pxH) = CalcRestRectForEdge(edge);
            appWin.MoveAndResize(new RectInt32(x, y, pxW, pxH));
        }

        public void SetAccent(Windows.UI.Color accent)
        {
            accentColor = accent;
            sendBtn.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(220, accentColor.R, accentColor.G, accentColor.B));
            UpdatePinVisual();
            UpdateWebSearchButtonVisual();
        }

        private bool CanAutoHideOnBlur() =>
            isVisible && !isHiding && !pinned && !suppressDeactivateHide && !draggingWindow;

        private bool IsTouchKeyboardActive(IntPtr fg = default)
        {
            if (Native.IsTouchKeyboardVisibleOrGrace()) return true;
            if (Environment.TickCount64 < touchKeyboardGraceUntilTick) return true;
            IntPtr h = fg != IntPtr.Zero ? fg : GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            var sb = new StringBuilder(64);
            if (Native.GetClassName(h, sb, sb.Capacity) <= 0) return false;
            string cls = sb.ToString();
            return string.Equals(cls, "IPTip_Main_Window", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cls, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase);
        }

        private void StopSettleFocusTimer()
        {
            if (settleFocusTimer != null)
            {
                settleFocusTimer.Stop();
                settleFocusTimer = null;
            }
        }

        private void CancelAllStreams()
        {
            foreach (var st in activeStreams.Values)
            {
                try { st.Cts?.Cancel(); } catch { }
            }
            activeStreams.Clear();
        }

        private bool IsSessionStreaming(AiSession s) =>
            s != null && !string.IsNullOrEmpty(s.Id) && activeStreams.ContainsKey(s.Id);

        public void ShowSessionFromEdge(ScreenEdge edge, string sessionId)
        {
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                var target = sessions.Find(x => string.Equals(x.Id, sessionId, StringComparison.OrdinalIgnoreCase));
                if (target != null && !ReferenceEquals(target, activeSession))
                    SelectSession(target);
            }
            ShowFromEdge(edge, openProfilesManager: false);
            if (activeSession != null) OnSessionViewed?.Invoke(activeSession.Id);
            ScrollToBottom();
        }

        public void ShowFromEdge(ScreenEdge edge, bool openProfilesManager = false, bool openedByGamepad = false)
        {
            if (forceClosing) return;
            StopSettleFocusTimer();
            bool wasMidHide = isHiding && slideActive;
            StopSlideAnim();
            isHiding = false;
            lastOpenEdge = edge;

            if (openProfilesManager) ShowProfilesPanel();
            else HideProfilesPanel();

            var (targetX, targetY, pxW, pxH) = CalcRestRectForEdge(edge);
            int startX, startY;
            if (wasMidHide && Native.GetWindowRect(hwnd, out RECT curRc))
            {
                startX = curRc.Left;
                startY = curRc.Top;
            }
            else
            {
                (startX, startY) = CalcOffscreenPosForEdge(edge, targetX, targetY, pxW, pxH);
                appWin.MoveAndResize(new RectInt32(startX, startY, pxW, pxH));
            }

            shownTick = Environment.TickCount64;
            isVisible = true;
            appWin.Show();
            ForceForegroundNoFlash();
            StartWindowSlide(startX, startY, targetX, targetY, durationMs: 260, closing: false);
            blurGuardTimer?.Start();
            if (!openProfilesManager && activeSession != null)
                OnSessionViewed?.Invoke(activeSession.Id);

            // 鼠标/手势唤出立即聚焦输入框方便打字；手柄唤出则只画白框不激活输入框，待用户按 A 再开虚拟键盘
            if (openedByGamepad)
                DispatcherQueue.TryEnqueue(() => { if (isVisible && !isHiding) { ForceForegroundNoFlash(); FocusFirstControlForGamepad(); } });
            else if (!openProfilesManager)
                DispatcherQueue.TryEnqueue(() => { if (isVisible && !isHiding && GetForegroundWindow() == hwnd) inputBox.Focus(FocusState.Programmatic); });

            // 若是从边缘按住左键拉出，待本次拉出松手瞬间补一次防丢失激活（绝不拉长失焦豁免期，若用户已点击外部则立刻放手让其收起）
            if (Native.KeyDown(Native.VK_LBUTTON))
            {
                var settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                settleFocusTimer = settle;
                int ticks = 0;
                settle.Tick += (s, e) =>
                {
                    ticks++;
                    if (!ReferenceEquals(settleFocusTimer, settle) || !isVisible || isHiding)
                    {
                        settle.Stop();
                        return;
                    }
                    if (!Native.KeyDown(Native.VK_LBUTTON) || ticks > 28)
                    {
                        StopSettleFocusTimer();
                        // 松手瞬间补回前台与输入框焦点（仅当窗口尚未隐藏且未因用户点击外部失焦）
                        if (isVisible && !isHiding)
                        {
                            ForceForegroundNoFlash();
                            if (!openProfilesManager) inputBox.Focus(FocusState.Programmatic);
                        }
                    }
                };
                settle.Start();
            }
        }

        /// <summary>绕开 Windows 后台进程防抢焦拦截：可靠置顶并激活前台，彻底杜绝系统触发外阴影闪烁。</summary>
        private void ForceForegroundNoFlash()
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                uint fgTid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
                uint curTid = GetCurrentThreadId();
                bool attached = fgTid != 0 && fgTid != curTid && AttachThreadInput(curTid, fgTid, true);
                try
                {
                    Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_SHOWWINDOW);
                    BringWindowToTop(hwnd);
                    Activate();
                    Native.SetForegroundWindow(hwnd);
                    SetFocus(hwnd);
                }
                finally
                {
                    if (attached) AttachThreadInput(curTid, fgTid, false);
                }

                // 强制清除系统可能挂上的窗口闪烁标志
                var fwi = new FLASHWINFO { cbSize = (uint)Marshal.SizeOf(typeof(FLASHWINFO)), hwnd = hwnd, dwFlags = 0, uCount = 0, dwTimeout = 0 };
                FlashWindowEx(ref fwi);
            }
            catch
            {
                try { Activate(); Native.SetForegroundWindow(hwnd); } catch { }
            }
        }

        public void HidePopup(bool immediate = false, ScreenEdge? exitEdge = null)
        {
            if (!isVisible || forceClosing) return;
            StopSettleFocusTimer();
            blurGuardTimer?.Stop();
            if (isHiding)
            {
                if (immediate) FinishHideNow();
                return;
            }
            draggingWindow = false;

            if (immediate || !Native.GetWindowRect(hwnd, out RECT rc))
            {
                FinishHideNow();
                return;
            }

            isHiding = true;
            ScreenEdge edge = exitEdge ?? lastOpenEdge;
            int w = rc.Right - rc.Left;
            int h = rc.Bottom - rc.Top;
            var (offX, offY) = CalcOffscreenPosForEdge(edge, rc.Left, rc.Top, w, h);
            StartWindowSlide(rc.Left, rc.Top, offX, offY, durationMs: 190, closing: true);
        }

        private void StartWindowSlide(int fromX, int fromY, int toX, int toY, int durationMs, bool closing)
        {
            StopSlideAnim();
            slideFromX = fromX;
            slideFromY = fromY;
            slideToX = toX;
            slideToY = toY;
            slideDurationMs = Math.Max(60, durationMs);
            slideClosing = closing;
            slideActive = true;
            slideWatch = Stopwatch.StartNew();
            CompositionTarget.Rendering += OnWindowSlideFrame;

            if (closing)
            {
                slideFallbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(slideDurationMs + 70) };
                slideFallbackTimer.Tick += (s, e) => FinishHideNow();
                slideFallbackTimer.Start();
            }
        }

        private void StopSlideAnim()
        {
            if (slideActive)
            {
                slideActive = false;
                CompositionTarget.Rendering -= OnWindowSlideFrame;
            }
            slideFallbackTimer?.Stop();
            slideFallbackTimer = null;
        }

        private void OnWindowSlideFrame(object sender, object e)
        {
            if (!slideActive || forceClosing) { StopSlideAnim(); return; }
            double t = Math.Clamp((slideWatch?.Elapsed.TotalMilliseconds ?? 999.0) / slideDurationMs, 0.0, 1.0);
            // 打开用 Quintic EaseOut（起速干脆、落地丝绸般柔和刹车），收起用 Cubic EaseIn（顺势加速滑出边缘）
            double eased = slideClosing
                ? (t * t * t)
                : (1.0 - Math.Pow(1.0 - t, 5.0));

            int x = slideFromX + (int)Math.Round((slideToX - slideFromX) * eased);
            int y = slideFromY + (int)Math.Round((slideToY - slideFromY) * eased);
            Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);

            if (t >= 1.0)
            {
                bool wasClosing = slideClosing;
                StopSlideAnim();
                if (wasClosing) FinishHideNow();
            }
        }

        private void FinishHideNow()
        {
            StopSettleFocusTimer();
            blurGuardTimer?.Stop();
            StopSlideAnim();
            isHiding = false;
            isVisible = false;
            appWin.Hide();
        }

        public void ForceClose()
        {
            forceClosing = true;
            isVisible = false;
            isHiding = false;
            StopSettleFocusTimer();
            blurGuardTimer?.Stop();
            StopSlideAnim();
            CancelAllStreams();
            try { Close(); } catch { }
        }

        private void TogglePinned()
        {
            pinned = !pinned;
            cfg.aiWindowPinned = pinned;
            cfg.Save();
            UpdatePinVisual();
        }

        private void UpdatePinVisual()
        {
            if (appWin.Presenter is OverlappedPresenter p) p.IsAlwaysOnTop = true;
            pinBtn.Background = pinned
                ? new SolidColorBrush(Windows.UI.Color.FromArgb(65, accentColor.R, accentColor.G, accentColor.B))
                : new SolidColorBrush(Colors.Transparent);
            pinIcon.Foreground = pinned
                ? new SolidColorBrush(accentColor)
                : new SolidColorBrush(Windows.UI.Color.FromArgb(200, 225, 232, 245));
            ToolTipService.SetToolTip(pinBtn, pinned
                ? "已图钉常驻（点击取消常驻；非常驻时点击外部或拖至屏幕边缘自动收起）"
                : "未常驻（点击钉住保持窗口常驻；非常驻时点击外部或拖至屏幕任意边缘松手自动收起）");
            UpdateTopSubtitle();
        }

        private void UpdateTopSubtitle()
        {
            string mName = string.IsNullOrWhiteSpace(activeSession?.Model) ? "未选择模型" : activeSession.Model;
            topSubTitle.Text = mName;
        }

        // ============================================================
        //  顶栏拖拽移动 + 非常驻时推到屏幕任意边缘自动收起
        // ============================================================
        private void OnTopBarPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            var pt = e.GetCurrentPoint(rootGrid);
            if (!pt.Properties.IsLeftButtonPressed) return;
            if (!Native.GetCursorPos(out dragStartCursor)) return;
            if (!Native.GetWindowRect(hwnd, out RECT rc)) return;
            dragStartWinX = rc.Left;
            dragStartWinY = rc.Top;
            draggingWindow = true;
            ((UIElement)sender).CapturePointer(e.Pointer);
        }

        private void OnTopBarPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!draggingWindow) return;
            if (!Native.GetCursorPos(out POINT cur)) return;
            int nx = dragStartWinX + (cur.X - dragStartCursor.X);
            int ny = dragStartWinY + (cur.Y - dragStartCursor.Y);
            Native.SetWindowPos(hwnd, IntPtr.Zero, nx, ny, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }

        private void OnTopBarPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!draggingWindow) return;
            draggingWindow = false;
            try { ((UIElement)sender).ReleasePointerCapture(e.Pointer); } catch { }

            if (!pinned && Native.GetCursorPos(out POINT cur) && Native.GetWindowRect(hwnd, out RECT rc))
            {
                var scr = Native.PrimaryScreenBounds();
                if (cur.X <= scr.Left + 14 || rc.Left <= scr.Left - 32) HidePopup(exitEdge: ScreenEdge.Left);
                else if (cur.X >= scr.Right - 15 || rc.Right >= scr.Right + 32) HidePopup(exitEdge: ScreenEdge.Right);
                else if (cur.Y <= scr.Top + 14 || rc.Top <= scr.Top - 24) HidePopup(exitEdge: ScreenEdge.Top);
                else if (cur.Y >= scr.Bottom - 15 || rc.Bottom >= scr.Bottom + 32) HidePopup(exitEdge: ScreenEdge.Bottom);
            }
        }

        // ============================================================
        //  会话管理（左侧列表）
        // ============================================================
        private AiSession CreateBlankSession()
        {
            var defProf = profiles.FirstOrDefault(p => !string.IsNullOrEmpty(p.EncryptedApiKey)) ?? profiles.FirstOrDefault();
            string defModel = defProf?.DefaultModel;
            if (string.IsNullOrWhiteSpace(defModel) && defProf?.CachedModels != null && defProf.CachedModels.Count > 0)
                defModel = defProf.CachedModels[0];
            return new AiSession
            {
                Title = "新对话",
                ProfileId = defProf?.Id ?? "",
                Model = defModel ?? "",
                ReasoningEffort = "Medium",
                SystemPrompt = ""
            };
        }

        private void CreateAndSelectNewSession()
        {
            // 不打断正在后台思考的其他会话，支持多会话并发生成
            var s = CreateBlankSession();
            sessions.Insert(0, s);
            activeSession = s;
            pendingAttachments.Clear();
            RefreshPendingImagesUI();
            AiDataStore.SaveSessions(sessions);
            RefreshSessionListUI();
            SyncControlsFromSession();
            SetStreamingButtonState(IsSessionStreaming(activeSession));
            RenderMessages();
            HideProfilesPanel();
            inputBox.Focus(FocusState.Programmatic);
        }

        private void SelectSession(AiSession s)
        {
            if (s == null || ReferenceEquals(s, activeSession)) return;
            // 不打断原会话的后台思考任务
            activeSession = s;
            pendingAttachments.Clear();
            RefreshPendingImagesUI();
            RefreshSessionListUI();
            SyncControlsFromSession();
            SetStreamingButtonState(IsSessionStreaming(activeSession));
            RenderMessages();
            HideProfilesPanel();
            if (isVisible && !isHiding) OnSessionViewed?.Invoke(activeSession.Id);
        }

        private void RefreshSessionListUI()
        {
            sessionListPanel.Children.Clear();
            foreach (var s in sessions)
            {
                AiSession cap = s;
                bool sel = ReferenceEquals(cap, activeSession);
                var row = new Grid
                {
                    Padding = new Thickness(10, 8, 8, 8),
                    CornerRadius = new CornerRadius(8),
                    Background = sel
                        ? new SolidColorBrush(Windows.UI.Color.FromArgb(46, accentColor.R, accentColor.G, accentColor.B))
                        : new SolidColorBrush(Colors.Transparent),
                    BorderBrush = sel
                        ? new SolidColorBrush(Windows.UI.Color.FromArgb(95, accentColor.R, accentColor.G, accentColor.B))
                        : new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(1)
                };
                var sp = new StackPanel { Spacing = 2 };
                sp.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(cap.Title) ? "新对话" : cap.Title,
                    FontSize = 13,
                    FontWeight = sel ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = new SolidColorBrush(Colors.White),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                bool isThinking = IsSessionStreaming(cap);
                sp.Children.Add(new TextBlock
                {
                    Text = isThinking
                        ? "正在后台思考…"
                        : cap.UpdatedUtc.ToLocalTime().ToString("MM-dd HH:mm") + (cap.Messages.Count > 0 ? $" · {cap.Messages.Count} 条" : ""),
                    FontSize = 11,
                    Foreground = isThinking
                        ? new SolidColorBrush(accentColor)
                        : new SolidColorBrush(Windows.UI.Color.FromArgb(145, 200, 208, 224))
                });
                row.Children.Add(sp);

                row.PointerEntered += (o, e) => { if (!ReferenceEquals(cap, activeSession)) row.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(22, 255, 255, 255)); };
                row.PointerExited += (o, e) => { if (!ReferenceEquals(cap, activeSession)) row.Background = new SolidColorBrush(Colors.Transparent); };
                row.PointerPressed += (o, e) =>
                {
                    if (e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) SelectSession(cap);
                };
                row.RightTapped += (o, e) =>
                {
                    e.Handled = true;
                    suppressDeactivateHide = true;
                    AcrylicMenuWindow.ShowAtCursor(new List<AcrylicMenuItem>
                    {
                        AcrylicMenuItem.Action("重命名会话…", "\uE8AC", async () =>
                        {
                            suppressDeactivateHide = true;
                            try
                            {
                                string name = await InputDialogWindow.AskAsync("重命名会话", "输入新的会话标题：", cap.Title ?? "");
                                if (!string.IsNullOrWhiteSpace(name))
                                {
                                    cap.Title = name.Trim();
                                    AiDataStore.SaveSessions(sessions);
                                    RefreshSessionListUI();
                                }
                            }
                            finally { suppressDeactivateHide = false; }
                        }),
                        AcrylicMenuItem.Action("删除会话", "\uE74D", () =>
                        {
                            if (activeStreams.TryGetValue(cap.Id, out var running))
                            {
                                try { running.Cts?.Cancel(); } catch { }
                                activeStreams.Remove(cap.Id);
                            }
                            OnSessionViewed?.Invoke(cap.Id);
                            sessions.Remove(cap);
                            if (sessions.Count == 0) sessions.Add(CreateBlankSession());
                            if (ReferenceEquals(activeSession, cap)) activeSession = sessions[0];
                            AiDataStore.SaveSessions(sessions);
                            RefreshSessionListUI();
                            SyncControlsFromSession();
                            SetStreamingButtonState(IsSessionStreaming(activeSession));
                            RenderMessages();
                        }, danger: true)
                    }, () => suppressDeactivateHide = false);
                };

                sessionListPanel.Children.Add(row);
            }
        }

        // ============================================================
        //  方案 / 模型 / 推理强度 / 系统提示词 控制栏联动
        // ============================================================
        private AiProfile GetActiveProfile()
        {
            if (activeSession != null && !string.IsNullOrEmpty(activeSession.ProfileId))
            {
                var found = profiles.Find(p => p.Id == activeSession.ProfileId);
                if (found != null) return found;
            }
            return profiles.FirstOrDefault();
        }

        private void SyncControlsFromSession()
        {
            uiSyncing = true;
            try
            {
                profileCombo.Items.Clear();
                AiProfile curProf = GetActiveProfile();
                int profSel = -1;
                for (int i = 0; i < profiles.Count; i++)
                {
                    var p = profiles[i];
                    profileCombo.Items.Add(new ComboBoxItem { Tag = p.Id, Content = $"{p.Name} ({p.Protocol})" });
                    if (curProf != null && p.Id == curProf.Id) profSel = i;
                }
                if (profSel >= 0) profileCombo.SelectedIndex = profSel;

                PopulateModelCombo(curProf, activeSession?.Model);

                string eff = activeSession?.ReasoningEffort ?? "Medium";
                for (int i = 0; i < effortCombo.Items.Count; i++)
                {
                    if (effortCombo.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag as string, eff, StringComparison.OrdinalIgnoreCase))
                    {
                        effortCombo.SelectedIndex = i;
                        break;
                    }
                }
                UpdateWebSearchButtonVisual();
                UpdateTopSubtitle();
            }
            finally { uiSyncing = false; }
        }

        private void ToggleWebSearch()
        {
            if (activeSession == null) return;
            activeSession.EnableWebSearch = !activeSession.EnableWebSearch;
            AiDataStore.SaveSessions(sessions);
            UpdateWebSearchButtonVisual();
        }

        private void UpdateWebSearchButtonVisual()
        {
            if (webSearchBtn == null || webSearchBg == null || webSearchIcon == null) return;
            bool on = activeSession?.EnableWebSearch == true;
            if (on)
            {
                webSearchBg.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(webSearchHovered ? (byte)235 : (byte)195, accentColor.R, accentColor.G, accentColor.B));
                webSearchBg.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(webSearchHovered ? (byte)245 : (byte)205, 255, 255, 255));
                webSearchIcon.Foreground = new SolidColorBrush(Colors.White);
            }
            else
            {
                webSearchBg.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(webSearchHovered ? (byte)48 : (byte)24, 255, 255, 255));
                webSearchBg.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(webSearchHovered ? (byte)55 : (byte)0, 255, 255, 255));
                webSearchIcon.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(webSearchHovered ? (byte)245 : (byte)215, 232, 238, 248));
            }
            ToolTipService.SetToolTip(webSearchBtn, on
                ? "联网搜索：已开启（自动调用模型原生联网搜索与网页读取）"
                : "联网搜索：已关闭（点击开启模型原生联网搜索）");
        }

        private void PopulateModelCombo(AiProfile prof, string selectedModel)
        {
            modelCombo.Items.Clear();
            var list = prof?.CachedModels ?? new List<string>();
            foreach (string m in list) modelCombo.Items.Add(m);

            if (list.Count == 0)
            {
                modelCombo.SelectedIndex = -1;
                if (activeSession != null) activeSession.Model = "";
                return;
            }

            // 严格仅从拉取到的模型列表中择一选中，绝不插入手填或未拉取的模型名
            int selIdx = -1;
            if (!string.IsNullOrWhiteSpace(selectedModel))
                selIdx = list.FindIndex(m => string.Equals(m, selectedModel, StringComparison.OrdinalIgnoreCase));
            if (selIdx < 0 && !string.IsNullOrWhiteSpace(prof?.DefaultModel))
                selIdx = list.FindIndex(m => string.Equals(m, prof.DefaultModel, StringComparison.OrdinalIgnoreCase));
            if (selIdx < 0) selIdx = 0;

            modelCombo.SelectedIndex = selIdx;
            if (activeSession != null) activeSession.Model = list[selIdx];
        }

        private void OnProfileComboChanged(object sender, SelectionChangedEventArgs e)
        {
            if (uiSyncing || activeSession == null) return;
            if (profileCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string pid)
            {
                activeSession.ProfileId = pid;
                var prof = GetActiveProfile();
                uiSyncing = true;
                PopulateModelCombo(prof, prof?.DefaultModel);
                uiSyncing = false;
                AiDataStore.SaveSessions(sessions);
                UpdateTopSubtitle();
            }
        }

        private void OnModelComboChanged(object sender, SelectionChangedEventArgs e)
        {
            if (uiSyncing || activeSession == null) return;
            if (modelCombo.SelectedItem is string m && !string.IsNullOrWhiteSpace(m))
            {
                activeSession.Model = m.Trim();
                var prof = GetActiveProfile();
                if (prof != null) { prof.DefaultModel = activeSession.Model; AiDataStore.SaveProfiles(profiles); }
                AiDataStore.SaveSessions(sessions);
                UpdateTopSubtitle();
            }
        }

        private void OnEffortComboChanged(object sender, SelectionChangedEventArgs e)
        {
            if (uiSyncing || activeSession == null) return;
            if (effortCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string eff)
            {
                activeSession.ReasoningEffort = eff;
                AiDataStore.SaveSessions(sessions);
            }
        }

        private async Task FetchCurrentProfileModelsAsync()
        {
            var prof = GetActiveProfile();
            if (prof == null) return;
            refreshModelsBtn.IsEnabled = false;
            topSubTitle.Text = $"正在从「{prof.Name}」拉取模型列表…";
            var (ok, models, err) = await AiApiClient.FetchModelsAsync(prof);
            refreshModelsBtn.IsEnabled = true;

            if (ok)
            {
                prof.CachedModels = models;
                if (string.IsNullOrWhiteSpace(prof.DefaultModel) && models.Count > 0) prof.DefaultModel = models[0];
                AiDataStore.SaveProfiles(profiles);
                uiSyncing = true;
                PopulateModelCombo(prof, activeSession?.Model);
                uiSyncing = false;
                UpdateTopSubtitle();
            }
            else
            {
                topSubTitle.Text = $"拉取失败：{err}";
            }
        }

        private void OpenSystemPromptFlyout()
        {
            if (activeSession == null) return;
            var prof = GetActiveProfile();
            var tb = new TextBox
            {
                Width = 380,
                Height = 130,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                PlaceholderText = string.IsNullOrWhiteSpace(prof?.SystemPrompt)
                    ? "输入当前会话的系统提示词（System Prompt）…"
                    : $"留空将使用方案默认提示词：{prof.SystemPrompt}",
                Text = activeSession.SystemPrompt ?? ""
            };
            var saveBtn = new Button { Content = "保存", HorizontalAlignment = HorizontalAlignment.Right };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = "系统提示词（当前会话）", FontSize = 13.5, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(tb);
            panel.Children.Add(saveBtn);

            var flyout = new Flyout { Content = panel };
            saveBtn.Click += (s, e) =>
            {
                activeSession.SystemPrompt = (tb.Text ?? "").Trim();
                AiDataStore.SaveSessions(sessions);
                flyout.Hide();
            };
            flyout.Opened += (s, e) => suppressDeactivateHide = true;
            flyout.Closed += (s, e) => suppressDeactivateHide = false;
            flyout.ShowAt(sysPromptBtn);
        }

        // ============================================================
        //  图片附件（选择文件 + Ctrl+V 直接粘贴截图）
        // ============================================================
        private async void OnInputPreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter && !Native.KeyDown(0x10)) // 未按 Shift
            {
                e.Handled = true;
                if (!IsSessionStreaming(activeSession)) await SendCurrentMessageAsync();
                return;
            }
            if (e.Key == VirtualKey.V && Native.KeyDown(Native.VK_CONTROL))
            {
                if (await TryPasteClipboardImageAsync()) e.Handled = true;
            }
        }

        private async Task<bool> TryPasteClipboardImageAsync()
        {
            try
            {
                var pkg = Clipboard.GetContent();
                if (pkg == null) return false;

                if (pkg.Contains(StandardDataFormats.Bitmap))
                {
                    var streamRef = await pkg.GetBitmapAsync();
                    using var ras = await streamRef.OpenReadAsync();
                    byte[] bytes = await ReadStreamBytesAsync(ras);
                    var att = AiDataStore.SaveAttachmentBytes(bytes, "image/png");
                    if (att != null) { pendingAttachments.Add(att); RefreshPendingImagesUI(); return true; }
                }
                else if (pkg.Contains(StandardDataFormats.StorageItems))
                {
                    var items = await pkg.GetStorageItemsAsync();
                    bool added = false;
                    foreach (var it in items)
                    {
                        if (it is Windows.Storage.StorageFile sf && IsImageExt(sf.FileType))
                        {
                            byte[] bytes = File.ReadAllBytes(sf.Path);
                            var att = AiDataStore.SaveAttachmentBytes(bytes, MimeFromExt(sf.FileType));
                            if (att != null) { pendingAttachments.Add(att); added = true; }
                        }
                    }
                    if (added) { RefreshPendingImagesUI(); return true; }
                }
            }
            catch { }
            return false;
        }

        private async Task PickImageAttachmentsAsync()
        {
            suppressDeactivateHide = true;
            try
            {
                var picker = new FileOpenPicker();
                InitializeWithWindow.Initialize(picker, hwnd);
                picker.FileTypeFilter.Add(".png");
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".webp");
                picker.FileTypeFilter.Add(".gif");
                var files = await picker.PickMultipleFilesAsync();
                if (files == null || files.Count == 0) return;
                foreach (var f in files)
                {
                    byte[] bytes = File.ReadAllBytes(f.Path);
                    var att = AiDataStore.SaveAttachmentBytes(bytes, MimeFromExt(f.FileType));
                    if (att != null) pendingAttachments.Add(att);
                }
                RefreshPendingImagesUI();
            }
            catch { }
            finally { suppressDeactivateHide = false; }
        }

        private void RefreshPendingImagesUI()
        {
            pendingImagesPanel.Children.Clear();
            pendingImagesPanel.Visibility = pendingAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var att in pendingAttachments)
            {
                AiAttachment cap = att;
                var box = new Grid { Width = 58, Height = 58, CornerRadius = new CornerRadius(8) };
                string path = AiDataStore.GetAttachmentPath(cap);
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    box.Children.Add(new Image { Source = new BitmapImage(new Uri(path)), Stretch = Stretch.UniformToFill });
                var del = new Button
                {
                    Content = new FontIcon { Glyph = "\uE711", FontSize = 9 },
                    Width = 20, Height = 20, Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(10),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(190, 20, 22, 28)),
                    BorderThickness = new Thickness(0)
                };
                del.Click += (s, e) => { pendingAttachments.Remove(cap); RefreshPendingImagesUI(); };
                box.Children.Add(del);
                pendingImagesPanel.Children.Add(box);
            }
        }

        // ============================================================
        //  发送消息与流式渲染（思考折叠块 + Markdown 代码块一键复制）
        // ============================================================
        private async Task SendCurrentMessageAsync()
        {
            string text = (inputBox.Text ?? "").Trim();
            if (string.IsNullOrEmpty(text) && pendingAttachments.Count == 0) return;

            var prof = GetActiveProfile();
            if (prof == null || string.IsNullOrWhiteSpace(AiDataStore.UnprotectSecret(prof.EncryptedApiKey)))
            {
                ShowProfilesPanel();
                profStatusText.Text = "请先填写 API 密钥并保存方案后再开始对话";
                return;
            }
            if (string.IsNullOrWhiteSpace(activeSession?.Model))
            {
                topSubTitle.Text = "请先点击刷新按钮拉取并选择模型";
                return;
            }

            if (activeSession.Messages.Count == 0 && !string.IsNullOrEmpty(text))
                activeSession.Title = text.Length > 18 ? text.Substring(0, 18) + "…" : text;

            var userMsg = new AiMessage
            {
                Role = "user",
                Content = text,
                Attachments = new List<AiAttachment>(pendingAttachments)
            };
            activeSession.Messages.Add(userMsg);
            activeSession.UpdatedUtc = DateTime.UtcNow;

            inputBox.Text = "";
            pendingAttachments.Clear();
            RefreshPendingImagesUI();

            // 把当前会话置顶并刷新
            sessions.Remove(activeSession);
            sessions.Insert(0, activeSession);
            AiDataStore.SaveSessions(sessions);
            RefreshSessionListUI();

            await RunAssistantTurnAsync(activeSession, prof);
        }

        private async Task RunAssistantTurnAsync(AiSession targetSession, AiProfile prof)
        {
            if (targetSession == null || prof == null) return;
            if (activeStreams.ContainsKey(targetSession.Id)) return;

            string usedModel = targetSession.Model ?? "";
            var assistantMsg = new AiMessage { Role = "assistant", Content = "", Reasoning = "" };
            targetSession.Messages.Add(assistantMsg);

            var state = new SessionStreamState
            {
                Cts = new CancellationTokenSource(),
                AssistantMsg = assistantMsg,
                ModelName = usedModel
            };
            activeStreams[targetSession.Id] = state;
            RefreshSessionListUI();

            if (ReferenceEquals(activeSession, targetSession))
            {
                SetStreamingButtonState(true);
                RenderMessages();
            }

            long lastUiFlushMs = 0;
            bool wasCancelled = false;

            void FlushLiveUI(bool force = false)
            {
                long now = Environment.TickCount64;
                if (!force && now - lastUiFlushMs < 40) return;
                lastUiFlushMs = now;
                string th = state.ThinkSb.ToString();
                string tx = state.TextSb.ToString();
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!ReferenceEquals(activeSession, targetSession) || state.ContentBody == null) return;
                    if (!string.IsNullOrEmpty(th) && state.ThinkCard != null)
                    {
                        state.ThinkCard.Visibility = Visibility.Visible;
                        state.ThinkHeader.Text = string.IsNullOrEmpty(tx) ? $"正在思考… ({th.Length} 字)" : $"思考过程（{th.Length} 字 · 点击展开/收起）";
                        state.ThinkBody.Text = th;
                    }
                    state.ContentBody.Text = string.IsNullOrEmpty(tx) && string.IsNullOrEmpty(th) ? "正在连接模型…" : tx;
                    ScrollToBottom();
                });
            }

            try
            {
                var historyToSend = targetSession.Messages.Take(targetSession.Messages.Count - 1).ToList();
                string effectiveSys = !string.IsNullOrWhiteSpace(targetSession.SystemPrompt)
                    ? targetSession.SystemPrompt
                    : (prof.SystemPrompt ?? "");

                await AiApiClient.StreamChatAsync(
                    prof,
                    usedModel,
                    targetSession.ReasoningEffort,
                    effectiveSys,
                    historyToSend,
                    delta => { state.ThinkSb.Append(delta); FlushLiveUI(); },
                    delta => { state.TextSb.Append(delta); FlushLiveUI(); },
                    state.Cts.Token,
                    enableWebSearch: targetSession.EnableWebSearch,
                    sessionId: targetSession.Id);

                FlushLiveUI(force: true);
                assistantMsg.Reasoning = state.ThinkSb.ToString();
                assistantMsg.Content = state.TextSb.ToString();
                if (string.IsNullOrWhiteSpace(assistantMsg.Content) && !string.IsNullOrWhiteSpace(assistantMsg.Reasoning))
                    assistantMsg.Content = "（模型仅输出了思考过程）";
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
                assistantMsg.Reasoning = state.ThinkSb.ToString();
                assistantMsg.Content = state.TextSb.Length > 0 ? state.TextSb.ToString() + "\n\n*（已手动停止生成）*" : "（已停止生成）";
            }
            catch (Exception ex)
            {
                assistantMsg.Reasoning = state.ThinkSb.ToString();
                assistantMsg.Content = $"请求失败：{ex.Message}";
            }
            finally
            {
                try { state.Cts?.Dispose(); } catch { }
                activeStreams.Remove(targetSession.Id);
                targetSession.UpdatedUtc = DateTime.UtcNow;
                AiDataStore.SaveSessions(sessions);
                RefreshSessionListUI();

                bool viewingTarget = isVisible && !isHiding && ReferenceEquals(activeSession, targetSession);
                if (ReferenceEquals(activeSession, targetSession))
                {
                    SetStreamingButtonState(false);
                    RenderMessages();
                    ScrollToBottom();
                }

                // 当窗口已关闭/隐藏或用户正查看其他会话时，触发桌面边缘 Chibi 模型娘探头举手提醒！
                if (!wasCancelled && !forceClosing && !viewingTarget && sessions.Contains(targetSession))
                {
                    OnBackgroundReplyReady?.Invoke(targetSession.Id, usedModel, targetSession.Title ?? "新对话");
                }
            }
        }

        private void SetStreamingButtonState(bool streaming)
        {
            sendBtnIcon.Glyph = streaming ? "\uE71A" : "\uE724";
            sendBtn.Background = streaming
                ? new SolidColorBrush(Windows.UI.Color.FromArgb(220, 224, 72, 88))
                : new SolidColorBrush(Windows.UI.Color.FromArgb(220, accentColor.R, accentColor.G, accentColor.B));
        }

        private void RenderMessages()
        {
            messagesPanel.Children.Clear();
            if (activeSession == null || activeSession.Messages.Count == 0)
            {
                messagesPanel.Children.Add(BuildWelcomeView());
                return;
            }

            activeStreams.TryGetValue(activeSession.Id, out var runningState);
            for (int i = 0; i < activeSession.Messages.Count; i++)
            {
                var m = activeSession.Messages[i];
                if (runningState != null && ReferenceEquals(m, runningState.AssistantMsg))
                {
                    var liveBlock = BuildLiveStreamingMessageUI(out Border tc, out TextBlock th, out TextBlock tb, out TextBlock cb);
                    runningState.ThinkCard = tc;
                    runningState.ThinkHeader = th;
                    runningState.ThinkBody = tb;
                    runningState.ContentBody = cb;
                    string curTh = runningState.ThinkSb.ToString();
                    string curTx = runningState.TextSb.ToString();
                    if (!string.IsNullOrEmpty(curTh))
                    {
                        tc.Visibility = Visibility.Visible;
                        th.Text = string.IsNullOrEmpty(curTx) ? $"正在思考… ({curTh.Length} 字)" : $"思考过程（{curTh.Length} 字 · 点击展开/收起）";
                        tb.Text = curTh;
                    }
                    cb.Text = string.IsNullOrEmpty(curTx) && string.IsNullOrEmpty(curTh) ? "正在连接模型…" : curTx;
                    messagesPanel.Children.Add(liveBlock);
                    continue;
                }
                bool isLastAssistant = (i == activeSession.Messages.Count - 1) && m.Role == "assistant";
                messagesPanel.Children.Add(m.Role == "user" ? BuildUserMessageCard(m) : BuildAssistantMessageCard(m, isLastAssistant));
            }
            ScrollToBottom();
        }

        private UIElement BuildWelcomeView()
        {
            var sp = new StackPanel
            {
                Spacing = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 56, 0, 20)
            };
            sp.Children.Add(new TextBlock
            {
                Text = "你好，随时问我任何问题",
                FontSize = 24,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(Colors.White)
            });

            var prof = GetActiveProfile();
            bool hasKey = prof != null && !string.IsNullOrWhiteSpace(AiDataStore.UnprotectSecret(prof.EncryptedApiKey));
            sp.Children.Add(new TextBlock
            {
                Text = hasKey
                    ? "支持 OpenAI / Claude / Gemini 本地直连 · 密钥仅用本机 DPAPI 加密保存"
                    : "尚未填写 API 密钥，先点击下方按钮配置你的 OpenAI / Claude / Gemini 接口",
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(175, 210, 218, 232))
            });

            if (!hasKey)
            {
                var goCfg = new Button
                {
                    Content = "配置 API 密钥与拉取模型",
                    HorizontalAlignment = HorizontalAlignment.Center,
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(18, 8, 18, 8),
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(215, accentColor.R, accentColor.G, accentColor.B)),
                    Foreground = new SolidColorBrush(Colors.White)
                };
                goCfg.Click += (s, e) => ShowProfilesPanel();
                sp.Children.Add(goCfg);
            }
            else
            {
                var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
                foreach (string prompt in new[] { "帮我润色这段文字", "解释一下这段报错原因", "写一个 PowerShell 批量重命名脚本" })
                {
                    string cap = prompt;
                    var btn = new Button
                    {
                        Content = cap,
                        FontSize = 12.5,
                        CornerRadius = new CornerRadius(14),
                        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(28, 255, 255, 255))
                    };
                    btn.Click += (s, e) => { inputBox.Text = cap; inputBox.Focus(FocusState.Programmatic); };
                    chips.Children.Add(btn);
                }
                sp.Children.Add(chips);
            }
            return sp;
        }

        private UIElement BuildUserMessageCard(AiMessage m)
        {
            var bubble = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                MaxWidth = 540,
                CornerRadius = new CornerRadius(14, 14, 4, 14),
                Padding = new Thickness(14, 10, 14, 10),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(52, accentColor.R, accentColor.G, accentColor.B)),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(95, accentColor.R, accentColor.G, accentColor.B)),
                BorderThickness = new Thickness(1)
            };
            var sp = new StackPanel { Spacing = 8 };
            if (m.Attachments != null && m.Attachments.Count > 0)
            {
                var imgRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                foreach (var att in m.Attachments)
                {
                    string path = AiDataStore.GetAttachmentPath(att);
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
                    imgRow.Children.Add(new Border
                    {
                        Width = 96, Height = 96, CornerRadius = new CornerRadius(8),
                        Child = new Image { Source = new BitmapImage(new Uri(path)), Stretch = Stretch.UniformToFill }
                    });
                }
                sp.Children.Add(imgRow);
            }
            if (!string.IsNullOrEmpty(m.Content))
            {
                sp.Children.Add(new TextBlock
                {
                    Text = m.Content,
                    FontSize = 14,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    Foreground = new SolidColorBrush(Colors.White)
                });
            }
            bubble.Child = sp;
            return bubble;
        }

        private UIElement BuildLiveStreamingMessageUI(out Border thinkCard, out TextBlock thinkHeader, out TextBlock thinkBody, out TextBlock contentBody)
        {
            var root = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch };
            thinkBody = new TextBlock
            {
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(185, 200, 210, 228))
            };
            thinkHeader = new TextBlock
            {
                Text = "正在思考…",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(215, accentColor.R, accentColor.G, accentColor.B))
            };
            var thinkSp = new StackPanel { Spacing = 6 };
            thinkSp.Children.Add(thinkHeader);
            thinkSp.Children.Add(thinkBody);
            thinkCard = new Border
            {
                Visibility = Visibility.Collapsed,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 8, 12, 8),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(32, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = thinkSp
            };
            root.Children.Add(thinkCard);

            contentBody = new TextBlock
            {
                Text = "正在连接模型…",
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(245, 242, 245, 252))
            };
            root.Children.Add(contentBody);
            return root;
        }

        private UIElement BuildAssistantMessageCard(AiMessage m, bool allowRegenerate)
        {
            var root = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch };

            // 可折叠思考过程块
            if (!string.IsNullOrWhiteSpace(m.Reasoning))
            {
                var bodyTb = new TextBlock
                {
                    Text = m.Reasoning.Trim(),
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    Visibility = Visibility.Collapsed,
                    Margin = new Thickness(0, 6, 0, 0),
                    Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(185, 200, 210, 228))
                };
                var arrow = new FontIcon { Glyph = "\uE76C", FontSize = 10, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(170, 200, 210, 228)) };
                var headRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                headRow.Children.Add(arrow);
                headRow.Children.Add(new TextBlock
                {
                    Text = $"思考过程（{m.Reasoning.Length} 字 · 点击展开）",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(210, accentColor.R, accentColor.G, accentColor.B))
                });
                var thinkSp = new StackPanel();
                thinkSp.Children.Add(headRow);
                thinkSp.Children.Add(bodyTb);
                var thinkCard = new Border
                {
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(12, 8, 12, 8),
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(22, 255, 255, 255)),
                    BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(30, 255, 255, 255)),
                    BorderThickness = new Thickness(1),
                    Child = thinkSp
                };
                thinkCard.Tapped += (s, e) =>
                {
                    bool expand = bodyTb.Visibility == Visibility.Collapsed;
                    bodyTb.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
                    arrow.Glyph = expand ? "\uE70D" : "\uE76C";
                };
                root.Children.Add(thinkCard);
            }

            // Markdown 块级渲染（独立深色代码块 + 一键复制 + 粗体/行内代码/标题）
            foreach (var block in BuildMarkdownBlocks(m.Content ?? ""))
                root.Children.Add(block);

            // 底部轻量操作行
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 2, 0, 0) };
            var copyAll = MakeTinyTextBtn("\uE8C8", "复制", () => CopyTextToClipboard(m.Content ?? ""));
            actions.Children.Add(copyAll);
            if (allowRegenerate && !IsSessionStreaming(activeSession))
            {
                var regen = MakeTinyTextBtn("\uE72C", "重新生成", async () =>
                {
                    var prof = GetActiveProfile();
                    if (prof == null || activeSession == null || activeSession.Messages.Count == 0) return;
                    activeSession.Messages.RemoveAt(activeSession.Messages.Count - 1);
                    await RunAssistantTurnAsync(activeSession, prof);
                });
                actions.Children.Add(regen);
            }
            root.Children.Add(actions);
            return root;
        }

        private static readonly Regex FenceRegex = new Regex(@"```([a-zA-Z0-9_+#\-\.]*)[ \t]*\r?\n([\s\S]*?)```", RegexOptions.Compiled);

        private List<UIElement> BuildMarkdownBlocks(string md)
        {
            var blocks = new List<UIElement>();
            int lastIdx = 0;

            foreach (Match match in FenceRegex.Matches(md))
            {
                if (match.Index > lastIdx)
                    AddRichParagraphs(blocks, md.Substring(lastIdx, match.Index - lastIdx));
                blocks.Add(BuildCodeBlockCard(match.Groups[1].Value.Trim(), match.Groups[2].Value.TrimEnd('\r', '\n')));
                lastIdx = match.Index + match.Length;
            }
            if (lastIdx < md.Length)
                AddRichParagraphs(blocks, md.Substring(lastIdx));

            if (blocks.Count == 0)
                blocks.Add(new TextBlock { Text = "", FontSize = 14 });
            return blocks;
        }

        private void AddRichParagraphs(List<UIElement> blocks, string segment)
        {
            string trimmed = segment.Trim();
            if (string.IsNullOrEmpty(trimmed)) return;

            var tb = new TextBlock
            {
                FontSize = 14,
                LineHeight = 23,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(245, 240, 244, 252))
            };

            string[] lines = trimmed.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0) tb.Inlines.Add(new LineBreak());
                string line = lines[i];
                if (line.StartsWith("### "))
                    tb.Inlines.Add(new Run { Text = line.Substring(4), FontWeight = FontWeights.SemiBold, FontSize = 15.5 });
                else if (line.StartsWith("## "))
                    tb.Inlines.Add(new Run { Text = line.Substring(3), FontWeight = FontWeights.SemiBold, FontSize = 17 });
                else if (line.StartsWith("# "))
                    tb.Inlines.Add(new Run { Text = line.Substring(2), FontWeight = FontWeights.Bold, FontSize = 18.5 });
                else
                    AppendInlineFormatted(tb.Inlines, line);
            }
            blocks.Add(tb);
        }

        private static readonly Regex InlineRegex = new Regex(@"(\*\*[^*]+\*\*|`[^`]+`)", RegexOptions.Compiled);

        private void AppendInlineFormatted(InlineCollection inlines, string line)
        {
            int pos = 0;
            foreach (Match m in InlineRegex.Matches(line))
            {
                if (m.Index > pos) inlines.Add(new Run { Text = line.Substring(pos, m.Index - pos) });
                string tok = m.Value;
                if (tok.StartsWith("**") && tok.EndsWith("**") && tok.Length > 4)
                    inlines.Add(new Run { Text = tok.Substring(2, tok.Length - 4), FontWeight = FontWeights.SemiBold });
                else if (tok.StartsWith("`") && tok.EndsWith("`") && tok.Length > 2)
                    inlines.Add(new Run
                    {
                        Text = " " + tok.Substring(1, tok.Length - 2) + " ",
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 165, 214, 255))
                    });
                else
                    inlines.Add(new Run { Text = tok });
                pos = m.Index + m.Length;
            }
            if (pos < line.Length) inlines.Add(new Run { Text = line.Substring(pos) });
        }

        private UIElement BuildCodeBlockCard(string lang, string code)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(165, 12, 14, 20)),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(38, 255, 255, 255)),
                BorderThickness = new Thickness(1)
            };
            var sp = new StackPanel();

            var header = new Grid
            {
                Padding = new Thickness(12, 6, 8, 6),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(22, 255, 255, 255))
            };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            header.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(lang) ? "code" : lang,
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(165, 205, 214, 230)),
                VerticalAlignment = VerticalAlignment.Center
            });

            var copyLbl = new TextBlock { Text = "复制代码", FontSize = 11.5 };
            var copyBtn = new Button
            {
                Content = copyLbl,
                Padding = new Thickness(8, 3, 8, 3),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0)
            };
            copyBtn.Click += async (s, e) =>
            {
                CopyTextToClipboard(code);
                copyLbl.Text = "已复制 ✓";
                await Task.Delay(1400);
                copyLbl.Text = "复制代码";
            };
            Grid.SetColumn(copyBtn, 1);
            header.Children.Add(copyBtn);
            sp.Children.Add(header);

            var codeScroller = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Padding = new Thickness(12, 10, 12, 10),
                Content = new TextBlock
                {
                    Text = code,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 12.5,
                    IsTextSelectionEnabled = true,
                    Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(242, 230, 236, 248))
                }
            };
            sp.Children.Add(codeScroller);
            card.Child = sp;
            return card;
        }

        // ============================================================
        //  内置多接口方案管理界面（无限添加 / 本地 DPAPI 加密）
        // ============================================================
        private Grid BuildProfilesOverlay(
            out StackPanel listPanel, out TextBox nameBox, out ComboBox protoCombo,
            out TextBox urlBox, out PasswordBox keyBox, out TextBox sysBox,
            out TextBlock statusTxt, out Button fetchBtn)
        {
            var overlay = new Grid
            {
                Visibility = Visibility.Collapsed,
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(225, 20, 22, 30)),
                Padding = new Thickness(18, 14, 18, 16),
                ColumnSpacing = 16
            };
            overlay.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
            overlay.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // 左侧方案列表
            var leftGrid = new Grid { RowSpacing = 10 };
            leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var addBtn = new Button
            {
                Content = "+ 新增接口方案",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 36,
                CornerRadius = new CornerRadius(9)
            };
            addBtn.Click += (s, e) =>
            {
                var p = new AiProfile { Name = $"自定义方案 {profiles.Count + 1}", Protocol = "OpenAI", BaseUrl = "https://api.openai.com/v1" };
                profiles.Add(p);
                AiDataStore.SaveProfiles(profiles);
                SelectEditingProfile(p);
                RefreshProfileListUI();
                SyncControlsFromSession();
            };
            Grid.SetRow(addBtn, 0);
            leftGrid.Children.Add(addBtn);

            listPanel = new StackPanel { Spacing = 4 };
            var listScroller = new ScrollViewer { Content = listPanel };
            Grid.SetRow(listScroller, 1);
            leftGrid.Children.Add(listScroller);
            Grid.SetColumn(leftGrid, 0);
            overlay.Children.Add(leftGrid);

            // 右侧方案编辑表单
            var formSp = new StackPanel { Spacing = 10 };
            formSp.Children.Add(new TextBlock { Text = "API 接口方案配置（密钥仅本地 DPAPI 加密存储）", FontSize = 16, FontWeight = FontWeights.SemiBold });

            nameBox = new TextBox { Header = "方案名称", PlaceholderText = "例如：OpenAI 官方 / DeepSeek / 自建中转" };
            protoCombo = new ComboBox { Header = "接口协议类型", Width = 240 };
            protoCombo.Items.Add(new ComboBoxItem { Tag = "OpenAI", Content = "OpenAI 兼容（含中转/DeepSeek/OpenRouter）" });
            protoCombo.Items.Add(new ComboBoxItem { Tag = "Claude", Content = "Claude (Anthropic Messages)" });
            protoCombo.Items.Add(new ComboBoxItem { Tag = "Gemini", Content = "Gemini (Google AI)" });
            protoCombo.Items.Add(new ComboBoxItem { Tag = "OpenCodeGo", Content = "OpenCode Go 订阅（自动按模型适配协议 + 会话头）" });

            urlBox = new TextBox { Header = "Base URL（接口地址）", PlaceholderText = "https://api.openai.com/v1" };
            keyBox = new PasswordBox { Header = "API 密钥（仅本机当前 Windows 用户可解密）", PlaceholderText = "sk-... / AIza..." };
            sysBox = new TextBox
            {
                Header = "默认系统提示词（可选）",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 76,
                PlaceholderText = "为空时使用通用助手风格"
            };
            statusTxt = new TextBlock
            {
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(190, 200, 215, 238))
            };

            TextBox capUrl = urlBox;
            ComboBox capProto = protoCombo;
            protoCombo.SelectionChanged += (s, e) =>
            {
                if (uiSyncing || capProto.SelectedItem is not ComboBoxItem ci) return;
                string nextProto = ci.Tag as string ?? "OpenAI";
                string cur = (capUrl.Text ?? "").Trim();
                if (string.IsNullOrEmpty(cur) ||
                    cur == AiProfile.DefaultBaseUrlFor("OpenAI") ||
                    cur == AiProfile.DefaultBaseUrlFor("Claude") ||
                    cur == AiProfile.DefaultBaseUrlFor("Gemini") ||
                    cur == AiProfile.DefaultBaseUrlFor("OpenCodeGo") ||
                    (nextProto == "OpenCodeGo" && cur.Contains("opencode.ai", StringComparison.OrdinalIgnoreCase) && !cur.Contains("/go/", StringComparison.OrdinalIgnoreCase)))
                    capUrl.Text = AiProfile.DefaultBaseUrlFor(nextProto);
            };

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
            var saveBtn = new Button { Content = "保存方案" };
            saveBtn.Click += (s, e) => SaveEditingProfile();

            fetchBtn = new Button { Content = "保存并拉取模型列表" };
            fetchBtn.Click += async (s, e) => await SaveAndFetchEditingProfileModelsAsync();

            var delBtn = new Button { Content = "删除方案" };
            delBtn.Click += (s, e) => DeleteEditingProfile();

            var backBtn = new Button { Content = "返回对话" };
            backBtn.Click += (s, e) => { SaveEditingProfile(silent: true); HideProfilesPanel(); };

            btnRow.Children.Add(saveBtn);
            btnRow.Children.Add(fetchBtn);
            btnRow.Children.Add(delBtn);
            btnRow.Children.Add(backBtn);

            formSp.Children.Add(nameBox);
            formSp.Children.Add(protoCombo);
            formSp.Children.Add(urlBox);
            formSp.Children.Add(keyBox);
            formSp.Children.Add(sysBox);
            formSp.Children.Add(btnRow);
            formSp.Children.Add(statusTxt);

            profilesFormScroll = new ScrollViewer { Content = formSp };
            Grid.SetColumn(profilesFormScroll, 1);
            overlay.Children.Add(profilesFormScroll);

            return overlay;
        }

        private void ToggleProfilesPanel()
        {
            if (profilesOverlay.Visibility == Visibility.Visible) { SaveEditingProfile(silent: true); HideProfilesPanel(); }
            else ShowProfilesPanel();
        }

        private void ShowProfilesPanel()
        {
            profilesOverlay.Visibility = Visibility.Visible;
            SelectEditingProfile(GetActiveProfile() ?? profiles.FirstOrDefault());
            RefreshProfileListUI();
        }

        private void HideProfilesPanel()
        {
            profilesOverlay.Visibility = Visibility.Collapsed;
            SyncControlsFromSession();
            RenderMessages();
        }

        private void RefreshProfileListUI()
        {
            profileListPanel.Children.Clear();
            foreach (var p in profiles)
            {
                AiProfile cap = p;
                bool sel = ReferenceEquals(cap, editingProfile);
                bool hasKey = !string.IsNullOrWhiteSpace(cap.EncryptedApiKey);
                var row = new Grid
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(8),
                    Background = sel
                        ? new SolidColorBrush(Windows.UI.Color.FromArgb(46, accentColor.R, accentColor.G, accentColor.B))
                        : new SolidColorBrush(Windows.UI.Color.FromArgb(14, 255, 255, 255))
                };
                var sp = new StackPanel { Spacing = 2 };
                sp.Children.Add(new TextBlock { Text = cap.Name, FontSize = 13, FontWeight = sel ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis });
                sp.Children.Add(new TextBlock
                {
                    Text = $"{cap.Protocol} · {(hasKey ? "已填密钥" : "未填密钥")} · {cap.CachedModels?.Count ?? 0} 模型",
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(160, 200, 210, 226))
                });
                row.Children.Add(sp);
                row.Tapped += (s, e) => { SaveEditingProfile(silent: true); SelectEditingProfile(cap); RefreshProfileListUI(); };
                profileListPanel.Children.Add(row);
            }
        }

        private void SelectEditingProfile(AiProfile p)
        {
            editingProfile = p;
            if (p == null) return;
            uiSyncing = true;
            try
            {
                profNameBox.Text = p.Name ?? "";
                profBaseUrlBox.Text = p.BaseUrl ?? AiProfile.DefaultBaseUrlFor(p.Protocol);
                profApiKeyBox.Password = AiDataStore.UnprotectSecret(p.EncryptedApiKey);
                profSysPromptBox.Text = p.SystemPrompt ?? "";
                for (int i = 0; i < profProtocolCombo.Items.Count; i++)
                {
                    if (profProtocolCombo.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag as string, p.Protocol, StringComparison.OrdinalIgnoreCase))
                    {
                        profProtocolCombo.SelectedIndex = i;
                        break;
                    }
                }
                profStatusText.Text = p.CachedModels != null && p.CachedModels.Count > 0
                    ? $"已缓存 {p.CachedModels.Count} 个模型（点击「保存并拉取模型列表」可刷新）"
                    : "填写密钥后点击「保存并拉取模型列表」自动获取可用模型";
            }
            finally { uiSyncing = false; }
        }

        private void SaveEditingProfile(bool silent = false)
        {
            if (editingProfile == null) return;
            editingProfile.Name = string.IsNullOrWhiteSpace(profNameBox.Text) ? "未命名方案" : profNameBox.Text.Trim();
            if (profProtocolCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string proto)
                editingProfile.Protocol = proto;
            editingProfile.BaseUrl = string.IsNullOrWhiteSpace(profBaseUrlBox.Text)
                ? AiProfile.DefaultBaseUrlFor(editingProfile.Protocol)
                : profBaseUrlBox.Text.Trim();
            string rawKey = (profApiKeyBox.Password ?? "").Trim();
            editingProfile.EncryptedApiKey = string.IsNullOrEmpty(rawKey) ? "" : AiDataStore.ProtectSecret(rawKey);
            editingProfile.SystemPrompt = (profSysPromptBox.Text ?? "").Trim();

            AiDataStore.SaveProfiles(profiles);
            RefreshProfileListUI();
            SyncControlsFromSession();
            if (!silent) profStatusText.Text = "已加密保存到本机 ✓";
        }

        private async Task SaveAndFetchEditingProfileModelsAsync()
        {
            if (editingProfile == null) return;
            SaveEditingProfile(silent: true);
            profFetchBtn.IsEnabled = false;
            profStatusText.Text = "正在连接接口并自动拉取模型列表…";
            var (ok, models, err) = await AiApiClient.FetchModelsAsync(editingProfile);
            profFetchBtn.IsEnabled = true;

            if (ok)
            {
                editingProfile.CachedModels = models;
                if (string.IsNullOrWhiteSpace(editingProfile.DefaultModel) && models.Count > 0)
                    editingProfile.DefaultModel = models[0];
                if (activeSession != null && activeSession.ProfileId == editingProfile.Id && string.IsNullOrWhiteSpace(activeSession.Model))
                    activeSession.Model = editingProfile.DefaultModel;
                AiDataStore.SaveProfiles(profiles);
                AiDataStore.SaveSessions(sessions);
                RefreshProfileListUI();
                SyncControlsFromSession();
                profStatusText.Text = $"拉取成功 ✓ 共获取 {models.Count} 个模型（前几个：{string.Join(", ", models.Take(4))}）";
            }
            else
            {
                profStatusText.Text = $"拉取失败：{err}";
            }
        }

        private void DeleteEditingProfile()
        {
            if (editingProfile == null || profiles.Count <= 1)
            {
                profStatusText.Text = "至少保留一个接口方案";
                return;
            }
            profiles.Remove(editingProfile);
            AiDataStore.SaveProfiles(profiles);
            SelectEditingProfile(profiles[0]);
            RefreshProfileListUI();
            SyncControlsFromSession();
        }

        // ============================================================
        //  工具方法
        // ============================================================
        private static Button MakeTopIconBtn(string glyph, string tip, Action onClick)
        {
            var btn = new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 13 },
                Width = 32, Height = 32, Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0)
            };
            ToolTipService.SetToolTip(btn, tip);
            btn.Click += (s, e) => onClick?.Invoke();
            return btn;
        }

        private static Button MakeMiniToolBtn(string glyph, string tip, Action onClick)
        {
            var btn = new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 13 },
                Width = 32, Height = 32, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 255, 255, 255)),
                BorderThickness = new Thickness(0)
            };
            ToolTipService.SetToolTip(btn, tip);
            btn.Click += (s, e) => onClick?.Invoke();
            return btn;
        }

        private static Button MakeTinyTextBtn(string glyph, string label, Action onClick)
        {
            var btn = new Button
            {
                Padding = new Thickness(8, 3, 8, 3),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new FontIcon { Glyph = glyph, FontSize = 11, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(165, 210, 218, 232)) },
                        new TextBlock { Text = label, FontSize = 11.5, Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(175, 210, 218, 232)) }
                    }
                }
            };
            btn.Click += (s, e) => onClick?.Invoke();
            return btn;
        }

        private static void CopyTextToClipboard(string text)
        {
            try
            {
                var dp = new DataPackage();
                dp.SetText(text ?? "");
                Clipboard.SetContent(dp);
            }
            catch { }
        }

        private void ScrollToBottom()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                try { messagesScroller.ChangeView(null, messagesScroller.ScrollableHeight + 200, null, true); } catch { }
            });
        }

        private static async Task<byte[]> ReadStreamBytesAsync(IRandomAccessStream ras)
        {
            using var ms = new MemoryStream();
            using var s = ras.AsStreamForRead();
            await s.CopyToAsync(ms);
            return ms.ToArray();
        }

        private static bool IsImageExt(string ext) =>
            ext != null && (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                            ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                            ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                            ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) ||
                            ext.Equals(".gif", StringComparison.OrdinalIgnoreCase));

        private static string MimeFromExt(string ext) => (ext ?? "").ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => "image/png"
        };

        // ================================================================
        //  掌机 / Xbox 手柄全界面控制（对话页 + 接口方案配置页 + 虚拟键盘）
        // ================================================================

        private Control[] GetGamepadChatControls() =>
            new Control[] { inputBox, sendBtn, profileCombo, modelCombo, effortCombo, webSearchBtn, pinBtn, configToggleBtn };

        private Control[] GetGamepadProfileControls() =>
            new Control[] { profNameBox, profProtocolCombo, profBaseUrlBox, profApiKeyBox, profSysPromptBox, profFetchBtn };

        private static void PaintWhiteFocus(Control ctl, bool focused)
        {
            if (ctl == null) return;
            ctl.BorderBrush = new SolidColorBrush(focused ? Colors.White : Windows.UI.Color.FromArgb(46, 255, 255, 255));
            ctl.BorderThickness = new Thickness(focused ? 2.2 : 1);
        }

        private static void InvokeAiButton(Button btn)
        {
            if (btn == null || !btn.IsEnabled) return;
            try
            {
                var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(btn)
                    ?? new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(btn);
                var invoker = peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)
                    as Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider;
                invoker?.Invoke();
            }
            catch { }
        }

        private void ClearAiGamepadHighlights()
        {
            foreach (var c in GetGamepadChatControls()) PaintWhiteFocus(c, false);
            foreach (var c in GetGamepadProfileControls()) PaintWhiteFocus(c, false);
        }

        private void FocusControlWithoutActivatingText(Control ctl)
        {
            if (ctl == null) return;
            // 手柄导航切到文字输入框时仅保留白色外框，不自动激活输入光标，避免抢占或默认激活；仅按 A 时才激活输入并弹虚拟键盘
            if (ctl is TextBox || ctl is PasswordBox)
                gamepadFocusSink?.Focus(FocusState.Programmatic);
            else
                ctl.Focus(FocusState.Programmatic);
        }

        public void FocusFirstControlForGamepad()
        {
            ClearAiGamepadHighlights();
            if (IsProfilesOpen)
            {
                gamepadProfIdx = 0;
                var first = GetGamepadProfileControls()[0];
                PaintWhiteFocus(first, true);
                FocusControlWithoutActivatingText(first);
            }
            else
            {
                gamepadChatIdx = 0;
                var first = GetGamepadChatControls()[0];
                PaintWhiteFocus(first, true);
                FocusControlWithoutActivatingText(first);
            }
        }

        public void MoveGamepadFocus(int dx, int dy)
        {
            if (!isVisible) return;
            int step = dy != 0 ? (dy > 0 ? 1 : -1) : (dx > 0 ? 1 : -1);
            if (IsProfilesOpen)
            {
                var list = GetGamepadProfileControls();
                if (dx != 0 && gamepadProfIdx == 1 && profProtocolCombo.Items.Count > 0)
                {
                    profProtocolCombo.SelectedIndex = (profProtocolCombo.SelectedIndex + (dx > 0 ? 1 : -1) + profProtocolCombo.Items.Count) % profProtocolCombo.Items.Count;
                    return;
                }
                ClearAiGamepadHighlights();
                gamepadProfIdx = gamepadProfIdx < 0 ? 0 : (gamepadProfIdx + step + list.Length) % list.Length;
                PaintWhiteFocus(list[gamepadProfIdx], true);
                FocusControlWithoutActivatingText(list[gamepadProfIdx]);
                return;
            }

            var chatList = GetGamepadChatControls();
            // 当焦点位于接口/模型/推理强度下拉框时，左右方向键直接切换选项
            if (dx != 0 && gamepadChatIdx >= 0 && gamepadChatIdx < chatList.Length && chatList[gamepadChatIdx] is ComboBox cb && cb.Items.Count > 0)
            {
                cb.SelectedIndex = (cb.SelectedIndex + (dx > 0 ? 1 : -1) + cb.Items.Count) % cb.Items.Count;
                return;
            }
            ClearAiGamepadHighlights();
            gamepadChatIdx = gamepadChatIdx < 0 ? 0 : (gamepadChatIdx + step + chatList.Length) % chatList.Length;
            PaintWhiteFocus(chatList[gamepadChatIdx], true);
            FocusControlWithoutActivatingText(chatList[gamepadChatIdx]);
        }

        public void ActivateGamepadFocus()
        {
            if (!isVisible) return;
            if (IsProfilesOpen)
            {
                var list = GetGamepadProfileControls();
                if (gamepadProfIdx < 0 || gamepadProfIdx >= list.Length) { FocusFirstControlForGamepad(); return; }
                Control cur = list[gamepadProfIdx];
                if (cur is TextBox tb) { touchKeyboardGraceUntilTick = Environment.TickCount64 + 1200; tb.Focus(FocusState.Programmatic); DispatcherQueue.TryEnqueue(() => Native.ShowTouchKeyboard(hwnd)); }
                else if (cur is PasswordBox pb) { touchKeyboardGraceUntilTick = Environment.TickCount64 + 1200; pb.Focus(FocusState.Programmatic); DispatcherQueue.TryEnqueue(() => Native.ShowTouchKeyboard(hwnd)); }
                else if (cur is ComboBox cb && cb.Items.Count > 0) cb.SelectedIndex = (cb.SelectedIndex + 1) % cb.Items.Count;
                else if (cur is Button b) { SaveEditingProfile(silent: true); InvokeAiButton(b); }
                return;
            }

            var chatList = GetGamepadChatControls();
            if (gamepadChatIdx < 0 || gamepadChatIdx >= chatList.Length) { FocusFirstControlForGamepad(); return; }
            Control target = chatList[gamepadChatIdx];
            if (target is TextBox itb)
            {
                touchKeyboardGraceUntilTick = Environment.TickCount64 + 1200;
                itb.Focus(FocusState.Programmatic);
                DispatcherQueue.TryEnqueue(() => Native.ShowTouchKeyboard(hwnd));
            }
            else if (target is ComboBox cb && cb.Items.Count > 0)
            {
                cb.SelectedIndex = (cb.SelectedIndex + 1) % cb.Items.Count;
            }
            else if (target is Button btn)
            {
                InvokeAiButton(btn);
            }
        }

        public void MoveGamepadSessionOrProfile(int dir)
        {
            if (!isVisible) return;
            if (IsProfilesOpen)
            {
                if (profiles.Count <= 1) return;
                SaveEditingProfile(silent: true);
                int idx = profiles.FindIndex(p => ReferenceEquals(p, editingProfile));
                if (idx < 0) idx = 0;
                int next = (idx + (dir >= 0 ? 1 : -1) + profiles.Count) % profiles.Count;
                SelectEditingProfile(profiles[next]);
                RefreshProfileListUI();
                return;
            }

            if (sessions.Count <= 1) return;
            int sIdx = sessions.FindIndex(s => ReferenceEquals(s, activeSession));
            if (sIdx < 0) sIdx = 0;
            int sNext = (sIdx + (dir >= 0 ? 1 : -1) + sessions.Count) % sessions.Count;
            SelectSession(sessions[sNext]);
        }

        public void TriggerGamepadSecondaryAction()
        {
            if (!isVisible) return;
            if (IsProfilesOpen)
            {
                SaveEditingProfile(silent: true);
                InvokeAiButton(profFetchBtn);
            }
            else
            {
                CreateAndSelectNewSession();
                FocusFirstControlForGamepad();
            }
        }

        public void ToggleProfilesFromGamepad()
        {
            if (!isVisible) return;
            ToggleProfilesPanel();
            FocusFirstControlForGamepad();
        }

        /// <summary>返回 true 表示整个 AI 窗口已收起（可交还桌面焦点），false 表示仅从配置页返回对话页。</summary>
        public bool CancelFromGamepad()
        {
            if (!isVisible) return true;
            if (IsProfilesOpen)
            {
                SaveEditingProfile(silent: true);
                HideProfilesPanel();
                FocusFirstControlForGamepad();
                return false;
            }
            ClearAiGamepadHighlights();
            HidePopup();
            return true;
        }

        public void ScrollByGamepad(double deltaY)
        {
            if (!isVisible) return;
            ScrollViewer sc = IsProfilesOpen ? profilesFormScroll : messagesScroller;
            if (sc == null) return;
            double target = Math.Clamp(sc.VerticalOffset + deltaY, 0, Math.Max(0, sc.ScrollableHeight));
            sc.ChangeView(null, target, null, true);
        }

        public System.Drawing.Rectangle GetFocusScreenRect()
        {
            if (!Native.GetWindowRect(hwnd, out RECT wr)) return System.Drawing.Rectangle.Empty;
            Control cur = null;
            if (IsProfilesOpen)
            {
                var list = GetGamepadProfileControls();
                if (gamepadProfIdx >= 0 && gamepadProfIdx < list.Length) cur = list[gamepadProfIdx];
            }
            else
            {
                var list = GetGamepadChatControls();
                if (gamepadChatIdx >= 0 && gamepadChatIdx < list.Length) cur = list[gamepadChatIdx];
            }
            if (cur != null)
            {
                try
                {
                    var xform = cur.TransformToVisual(Content);
                    var p = xform.TransformPoint(new Windows.Foundation.Point(0, 0));
                    double sc = Native.GetWindowScale(hwnd);
                    return new System.Drawing.Rectangle(
                        wr.Left + (int)Math.Round(p.X * sc),
                        wr.Top + (int)Math.Round(p.Y * sc),
                        Math.Max(40, (int)Math.Round(cur.ActualWidth * sc)),
                        Math.Max(32, (int)Math.Round(cur.ActualHeight * sc)));
                }
                catch { }
            }
            return new System.Drawing.Rectangle(wr.Left, wr.Top, wr.Right - wr.Left, wr.Bottom - wr.Top);
        }
    }
}
