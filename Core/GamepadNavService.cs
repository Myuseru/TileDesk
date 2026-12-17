using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace TileDesk
{
    /// <summary>
    /// 掌机 / Xbox 手柄（XInput）轻量桌面导航服务：
    ///   · 纯内存 P/Invoke XInputGetState（xinput1_4 -> xinput9_1_0 自动降级），0 句柄分配、0 后台线程；
    ///   · 无手柄连接时自动 1200ms 休眠，检测到手柄即时切回 16ms（60Hz）零延迟响应；
    ///   · 仅当 CanAcceptInput() 返回 true（桌面/磁贴墙前台可见且非游戏占用）时响应，切回桌面附 280ms 防误触冷静期。
    /// </summary>
    internal sealed class GamepadNavService : IDisposable
    {
        private const uint ERROR_SUCCESS = 0;
        private const ushort DPAD_UP = 0x0001;
        private const ushort DPAD_DOWN = 0x0002;
        private const ushort DPAD_LEFT = 0x0004;
        private const ushort DPAD_RIGHT = 0x0008;
        private const ushort BTN_START = 0x0010;
        private const ushort BTN_BACK = 0x0020; // Xbox View 键
        private const ushort BTN_LB = 0x0100;
        private const ushort BTN_RB = 0x0200;
        private const ushort BTN_A = 0x1000;
        private const ushort BTN_B = 0x2000;
        private const ushort BTN_X = 0x4000;
        private const ushort BTN_Y = 0x8000;

        private const int LeftStickDeadzone = 9000;
        private const int RightStickDeadzone = 8689;

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_GAMEPAD
        {
            public ushort wButtons;
            public byte bLeftTrigger;
            public byte bRightTrigger;
            public short sThumbLX;
            public short sThumbLY;
            public short sThumbRX;
            public short sThumbRY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_STATE
        {
            public uint dwPacketNumber;
            public XINPUT_GAMEPAD Gamepad;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInputGetState14(uint dwUserIndex, out XINPUT_STATE pState);

        [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInputGetState91(uint dwUserIndex, out XINPUT_STATE pState);

        private int xinputBackend; // 0=未探测, 1=xinput1_4, 2=xinput9_1_0, -1=不可用
        private readonly DispatcherTimer pollTimer;
        private bool enabled;
        private bool disposed;
        private bool connected;
        private long lastConnectedMs;
        private bool prevAllowed;
        private long resumeCooldownUntilMs;

        private ushort prevButtons;
        private int heldDirX;
        private int heldDirY;
        private long nextRepeatMs;
        private long lastErrLogMs;

        public Func<bool> CanAcceptInput;
        public Func<ushort, int, int, bool> TryHandleTaskbarAssist; // 仅在任务栏前台时处理 B 回桌面 / LB,RB 切开始按钮与任务栏区，绝不截获原生 ←→A
        public Action<int, int> OnNavigate;
        public Action OnConfirm;
        public Action OnCancel;
        public Action OnContextMenu;
        public Action OnOpenSettings;
        public Action OnStartMenu;
        public Action OnViewButton;
        public Action<int> OnPage;
        public Action<double> OnScroll;

        public GamepadNavService()
        {
            pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            pollTimer.Tick += OnPollTick;
        }

        public void SetEnabled(bool enable)
        {
            if (disposed) return;
            enabled = enable;
            if (enabled)
            {
                prevButtons = 0;
                heldDirX = 0;
                heldDirY = 0;
                if (!pollTimer.IsEnabled) pollTimer.Start();
            }
            else
            {
                pollTimer.Stop();
                pollTimer.Interval = TimeSpan.FromMilliseconds(1200);
                connected = false;
                prevAllowed = false;
            }
        }

        private bool TryPollAnyPad(out XINPUT_GAMEPAD pad)
        {
            pad = default;
            if (xinputBackend < 0) return false;
            for (uint i = 0; i < 4; i++)
            {
                if (TryGetState(i, out XINPUT_STATE st) == ERROR_SUCCESS)
                {
                    pad = st.Gamepad;
                    return true;
                }
            }
            return false;
        }

        private uint TryGetState(uint index, out XINPUT_STATE state)
        {
            state = default;
            if (xinputBackend == 0 || xinputBackend == 1)
            {
                try
                {
                    uint r = XInputGetState14(index, out state);
                    xinputBackend = 1;
                    return r;
                }
                catch (DllNotFoundException) { xinputBackend = 2; }
                catch (EntryPointNotFoundException) { xinputBackend = 2; }
                catch { xinputBackend = -1; return 1167; }
            }
            if (xinputBackend == 2)
            {
                try { return XInputGetState91(index, out state); }
                catch { xinputBackend = -1; return 1167; }
            }
            return 1167;
        }

        private void OnPollTick(object sender, object e)
        {
            if (disposed || !enabled) { pollTimer.Stop(); return; }
            try
            {
                PollTickCore();
            }
            catch (Exception ex)
            {
                // 严禁未处理异常冲出 WinUI DispatcherTimer.Tick 导致整条手柄轮询永久停摆
                long now = Environment.TickCount64;
                if (now - lastErrLogMs >= 5000)
                {
                    lastErrLogMs = now;
                    Config.LogEvent($"GamepadNavService 轮询异常（已自动恢复）: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        private void PollTickCore()
        {
            long now = Environment.TickCount64;
            if (!TryPollAnyPad(out XINPUT_GAMEPAD pad))
            {
                if (connected && now - lastConnectedMs >= 2000)
                {
                    connected = false;
                    pollTimer.Interval = TimeSpan.FromMilliseconds(1200);
                }
                prevButtons = 0;
                heldDirX = 0;
                heldDirY = 0;
                return;
            }

            lastConnectedMs = now;
            if (!connected)
            {
                connected = true;
                pollTimer.Interval = TimeSpan.FromMilliseconds(16);
                prevButtons = pad.wButtons;
                return;
            }

            // 先提升为 int 再求绝对值：XInput 摇杆推到底为 short.MinValue (-32768)，直接 Math.Abs(short) 会抛出 OverflowException！
            int lx = pad.sThumbLX;
            int ly = pad.sThumbLY;
            int ry = pad.sThumbRY;
            int absLx = Math.Abs(lx);
            int absLy = Math.Abs(ly);
            int absRy = Math.Abs(ry);

            bool allowed = CanAcceptInput == null || CanAcceptInput();
            if (!allowed)
            {
                // 若当前焦点在 Windows 原生任务栏：不拦截原生 ←/→/A，但允许 B/LB/RB/离栏方向键协助在开始按钮、任务栏与桌面卡片间无死角穿行
                if (TryHandleTaskbarAssist != null)
                {
                    ushort tbBtns = pad.wButtons;
                    ushort tbPressed = (ushort)(tbBtns & ~prevButtons);
                    int tbDy = 0;
                    if ((tbPressed & DPAD_UP) != 0) tbDy = -1;
                    else if ((tbPressed & DPAD_DOWN) != 0) tbDy = 1;
                    else if (absLy >= LeftStickDeadzone && absLy > absLx && heldDirY == 0)
                    {
                        tbDy = ly > 0 ? -1 : 1;
                        heldDirY = tbDy;
                    }
                    else if (absLy < LeftStickDeadzone)
                    {
                        heldDirY = 0;
                    }

                    if (tbPressed != 0 || tbDy != 0)
                    {
                        if (TryHandleTaskbarAssist(tbPressed, 0, tbDy))
                        {
                            prevButtons = tbBtns;
                            prevAllowed = false;
                            return;
                        }
                    }
                }

                prevAllowed = false;
                prevButtons = pad.wButtons;
                heldDirX = 0;
                if (absLy < LeftStickDeadzone) heldDirY = 0;
                return;
            }

            // 从游戏/其他窗口刚切回桌面：同步按键基线并静默 280ms 避免残余按键误触发
            if (!prevAllowed)
            {
                prevAllowed = true;
                prevButtons = pad.wButtons;
                heldDirX = 0;
                heldDirY = 0;
                resumeCooldownUntilMs = now + 280;
                return;
            }
            if (now < resumeCooldownUntilMs)
            {
                prevButtons = pad.wButtons;
                return;
            }

            ushort btns = pad.wButtons;
            ushort pressed = (ushort)(btns & ~prevButtons);
            prevButtons = btns;

            // 1) 十字键 + 左摇杆方向解析（主轴优先防斜向误触）
            int dirX = 0, dirY = 0;
            if ((btns & DPAD_LEFT) != 0) dirX = -1;
            else if ((btns & DPAD_RIGHT) != 0) dirX = 1;
            if ((btns & DPAD_UP) != 0) dirY = -1;
            else if ((btns & DPAD_DOWN) != 0) dirY = 1;

            if (dirX == 0 && dirY == 0)
            {
                if (absLx >= LeftStickDeadzone || absLy >= LeftStickDeadzone)
                {
                    if (absLx >= absLy) dirX = lx > 0 ? 1 : -1;
                    else dirY = ly > 0 ? -1 : 1; // XInput Y 轴向上为正，UI 向下为正
                }
            }

            if (dirX != 0 || dirY != 0)
            {
                if (dirX != heldDirX || dirY != heldDirY)
                {
                    heldDirX = dirX;
                    heldDirY = dirY;
                    nextRepeatMs = now + 340;
                    OnNavigate?.Invoke(dirX, dirY);
                }
                else if (now >= nextRepeatMs)
                {
                    nextRepeatMs = now + 115;
                    OnNavigate?.Invoke(dirX, dirY);
                }
            }
            else
            {
                heldDirX = 0;
                heldDirY = 0;
            }

            // 2) 右摇杆平滑滚动
            if (absRy > RightStickDeadzone)
            {
                double norm = (ry > 0 ? (ry - RightStickDeadzone) : (ry + RightStickDeadzone))
                    / (double)(32767 - RightStickDeadzone);
                OnScroll?.Invoke(-norm * 18.0);
            }

            // 3) 功能键（上升沿触发）
            if ((pressed & BTN_A) != 0) OnConfirm?.Invoke();
            else if ((pressed & BTN_B) != 0) OnCancel?.Invoke();
            else if ((pressed & BTN_X) != 0) OnContextMenu?.Invoke();
            else if ((pressed & BTN_Y) != 0) OnOpenSettings?.Invoke();
            else if ((pressed & BTN_START) != 0) OnStartMenu?.Invoke();
            else if ((pressed & BTN_BACK) != 0) OnViewButton?.Invoke();
            else if ((pressed & BTN_LB) != 0) OnPage?.Invoke(-1);
            else if ((pressed & BTN_RB) != 0) OnPage?.Invoke(1);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            enabled = false;
            try { pollTimer.Stop(); } catch { }
            pollTimer.Tick -= OnPollTick;
            CanAcceptInput = null;
            TryHandleTaskbarAssist = null;
            OnNavigate = null;
            OnConfirm = null;
            OnCancel = null;
            OnContextMenu = null;
            OnOpenSettings = null;
            OnStartMenu = null;
            OnViewButton = null;
            OnPage = null;
            OnScroll = null;
        }
    }
}
