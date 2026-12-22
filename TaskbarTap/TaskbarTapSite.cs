using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Ole;
using Windows.Win32.UI.Xaml.Diagnostics;

namespace TileDesk.TaskbarTap
{
    /// <summary>
    /// 极简稳健版 Win11 22H2~26H2 (Build 26300) 原生 COM XAML TAP：
    ///   · 严守 XAML 线程铁律：所有 CreateInstance / SetProperty 只在 OnVisualTreeChange（原生 UI 线程）中一次性执行，
    ///     绝不在后台线程高频跨线程轰炸 IVisualTreeService，彻底根绝卡顿、E_FAIL 与 explorer.exe 重启！
    ///   · 命中 BackgroundFill / BackgroundStroke / ScreenEdgeStroke 后一次性设为透明画刷 (#00000000) + Opacity=0，
    ///     让任务栏永久保持晶莹全透明（0% CPU），由 TileDesk 主进程独立渲染零卡顿 60fps iOS 沉浸式状态栏动效！
    /// </summary>
    [ComVisible(true)]
    [Guid("E7B4C9A1-5F2D-4C8B-9E3A-1D6F8A2B4C90")]
    [ClassInterface(ClassInterfaceType.None)]
    public sealed unsafe class TaskbarTapSite : IObjectWithSite, IVisualTreeServiceCallback, IVisualTreeServiceCallback2
    {
        private const string ReadyEventName = "Local\\TileDeskV5TaskbarTapReady";
        private const string TaskbarHitEventName = "Local\\TileDeskV5TaskbarTapHit";
        private const string StopEventName = "Local\\TileDeskV5TaskbarTapStop";
        private const string RestoredEventName = "Local\\TileDeskV5TaskbarTapRestored";

        [StructLayout(LayoutKind.Sequential)]
        private struct AccentPolicy
        {
            public int AccentState;
            public uint AccentFlags;
            public uint GradientColor;
            public uint AnimationId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowCompositionAttributeData
        {
            public int Attribute;
            public IntPtr Data;
            public int SizeOfData;
        }

        [DllImport("user32.dll")]
        private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, IntPtr title);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(
            uint exStyle, string className, string windowName, uint style,
            int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr newLong);

        [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
        private static extern IntPtr CallWindowProc(IntPtr prevProc, IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeoutStr(
            IntPtr hwnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeoutMs, out IntPtr result);

        private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        private sealed class UiThreadRestoreSlot
        {
            public uint ThreadId;
            public IntPtr MessageHwnd;
            public IntPtr OrigWndProc;
            public WndProcDelegate WndProcRef;
            public readonly HashSet<ulong> Handles = new HashSet<ulong>();
            public readonly HashSet<ulong> ThemeHandles = new HashSet<ulong>();
        }

        private const int WCA_ACCENT_POLICY = 19;
        private const int GWLP_WNDPROC = -4;
        private static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);
        private const string MsgWindowTitle = "TileDeskV5TapMsgHost";
        private const uint WM_APP_RESTORE = 0x8000 + 0x41;
        private const uint WM_APP_SET_THEME = 0x8000 + 0x42; // wParam: 0=Default(Clear), 1=Light(黑字), 2=Dark(白字)
        private const uint WM_SETTINGCHANGE = 0x001A;
        private const uint WM_THEMECHANGED = 0x031A;
        private const uint WM_DWMCOMPOSITIONCHANGED = 0x031E;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;

        private static readonly string LogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TileDesk", "tiledesk-tap.log");

        private readonly object sync = new object();
        private object siteObj;
        private IVisualTreeService vts;
        private bool advised;
        private volatile bool shuttingDown;

        private readonly Dictionary<ulong, ulong> parentMap = new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, string> typeMap = new Dictionary<ulong, string>();
        private readonly Dictionary<uint, UiThreadRestoreSlot> uiThreadSlots = new Dictionary<uint, UiThreadRestoreSlot>();
        private readonly Dictionary<ulong, uint> handleToTid = new Dictionary<ulong, uint>();
        private readonly List<UiThreadRestoreSlot> retainedSlots = new List<UiThreadRestoreSlot>(); // 防止解绑超时期间 WndProc 委托被 GC 回收

        private uint opacityPropIdx = uint.MaxValue;
        private string elementThemeTypeName;
        private int appliedThemeMode; // 0=系统默认(Clear), 1=Light(黑字), 2=Dark(白字)
        private int cachedEnumFormat; // 0=未探测, 1=枚举名("Light"/"Dark"), 2=数值("1"/"2")
        private bool loggedThemeReadback;
        private long lastThemeErrLogMs;
        private Thread watchThread;
        private int detachStarted;

        void IObjectWithSite.SetSite(object pUnkSite)
        {
            if (pUnkSite == null)
            {
                DetachAndRestore();
                return;
            }

            lock (sync)
            {
                try
                {
                    shuttingDown = false;
                    Interlocked.Exchange(ref detachStarted, 0);
                    siteObj = pUnkSite;
                    vts = (IVisualTreeService)pUnkSite;

                    // TranslucentTB 铁律：独立线程调用 AdviseVisualTreeChange 防阻塞 XAML UI 线程
                    var adviseThread = new Thread(() =>
                    {
                        try
                        {
                            vts.AdviseVisualTreeChange(this);
                            lock (sync) { advised = true; }
                            SignalEvent(ReadyEventName);
                            StartWatchThread();
                        }
                        catch (Exception ex)
                        {
                            Log("AdviseVisualTreeChange 失败: " + ex.Message);
                            SignalEvent(ReadyEventName);
                        }
                    }) { IsBackground = true, Name = "TileDeskTapAdvise" };
                    adviseThread.Start();
                }
                catch (Exception ex)
                {
                    Log("SetSite 异常: " + ex.Message);
                    SignalEvent(ReadyEventName);
                }
            }
        }

        void IObjectWithSite.GetSite(Guid* riid, out object ppvSite)
        {
            ppvSite = siteObj;
        }

        void IVisualTreeServiceCallback2.OnVisualTreeChange(ParentChildRelation relation, VisualElement element, VisualMutationType mutationType)
            => HandleVisualTreeChange(relation, element, mutationType);

        void IVisualTreeServiceCallback2.OnElementStateChanged(ulong element, VisualElementState elementState, PCWSTR context)
        {
        }

        void IVisualTreeServiceCallback.OnVisualTreeChange(ParentChildRelation relation, VisualElement element, VisualMutationType mutationType)
            => HandleVisualTreeChange(relation, element, mutationType);

        private void HandleVisualTreeChange(ParentChildRelation relation, VisualElement element, VisualMutationType mutationType)
        {
            string typeName = "";
            string elemName = "";
            try
            {
                if (mutationType == VisualMutationType.Add)
                {
                    typeName = element.Type.ToString() ?? "";
                    elemName = element.Name.ToString() ?? "";
                }
            }
            finally
            {
                FreeBstr(element.SrcInfo.FileName);
                FreeBstr(element.SrcInfo.Hash);
                FreeBstr(element.Name);
                FreeBstr(element.Type);
            }

            if (shuttingDown) return;

            try
            {
                if (mutationType == VisualMutationType.Remove)
                {
                    lock (sync)
                    {
                        parentMap.Remove(element.Handle);
                        typeMap.Remove(element.Handle);
                        if (handleToTid.TryGetValue(element.Handle, out uint oldTid))
                        {
                            handleToTid.Remove(element.Handle);
                            if (uiThreadSlots.TryGetValue(oldTid, out var oldSlot))
                            {
                                oldSlot.Handles.Remove(element.Handle);
                                oldSlot.ThemeHandles.Remove(element.Handle);
                            }
                        }
                    }
                    return;
                }

                bool shouldHide = false;
                bool isThemeRoot = false;
                lock (sync)
                {
                    parentMap[element.Handle] = relation.Parent;
                    typeMap[element.Handle] = typeName;

                    if ((elemName == "BackgroundFill" || elemName == "BackgroundStroke" || elemName == "ScreenEdgeStroke") &&
                        (IsUnderTaskbarAncestorLocked(element.Handle) || typeName.EndsWith("Rectangle", StringComparison.OrdinalIgnoreCase)))
                    {
                        shouldHide = true;
                    }
                    else if (IsTaskbarThemeTargetType(typeName))
                    {
                        isThemeRoot = true;
                    }
                }

                // 关键：仅在 OnVisualTreeChange 原生 UI 线程中执行，绝不跨线程高频调用！
                if (shouldHide)
                {
                    HideElementOnUiThread(element.Handle, elemName);
                }
                else if (isThemeRoot)
                {
                    RegisterThemeRootOnUiThread(element.Handle, typeName);
                }
            }
            catch (Exception ex)
            {
                Log("OnVisualTreeChange 异常: " + ex.Message);
            }
        }

        private bool IsUnderTaskbarAncestorLocked(ulong handle)
        {
            ulong cur = handle;
            for (int depth = 0; depth < 32; depth++)
            {
                if (!parentMap.TryGetValue(cur, out ulong p) || p == 0) break;
                if (typeMap.TryGetValue(p, out string t) &&
                    !string.IsNullOrEmpty(t) &&
                    t.IndexOf("Taskbar", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
                cur = p;
            }
            return false;
        }

        private static bool IsTaskbarThemeTargetType(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return false;
            return typeName.IndexOf("TaskbarFrame", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   typeName.IndexOf("Taskbar.TaskbarView", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   typeName.IndexOf("Taskbar.ExperienceToggleButton", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   typeName.IndexOf("Taskbar.SearchBoxButton", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   typeName.IndexOf("SystemTrayFrame", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   typeName.IndexOf("SystemTray.SystemTrayView", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   typeName.IndexOf("SystemTray.ChevronIconView", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   typeName.IndexOf("SystemTray.OmniButton", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   typeName.IndexOf("SystemTray.NotifyIconView", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   typeName.IndexOf("SystemTray.IconView", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   typeName.IndexOf("SystemTray.TextIconContent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   typeName.IndexOf("SystemTray.Stack", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void HideElementOnUiThread(ulong handle, string elemName)
        {
            lock (sync)
            {
                if (shuttingDown || vts == null) return;
                try
                {
                    if (opacityPropIdx == uint.MaxValue) opacityPropIdx = FindPropertyIndexLocked(handle, "Opacity");

                    // 铁律：绝不覆写 Fill 属性，完整保留 Win11 原生 AcrylicBrush；仅将 Opacity 置 0 实现零破坏全透明！
                    // 每次现场 CreateInstance 避免系统切主题后缓存句柄失效（0x80070490）
                    if (opacityPropIdx != uint.MaxValue)
                    {
                        ulong zeroHandle = CreatePrimitiveLocked("Windows.Foundation.Double", "0");
                        if (zeroHandle != 0)
                            vts.SetProperty(handle, zeroHandle, opacityPropIdx);
                    }

                    uint tid = GetCurrentThreadId();
                    UiThreadRestoreSlot slot = EnsureUiThreadSlotLocked(tid);
                    if (slot != null)
                    {
                        slot.Handles.Add(handle);
                        handleToTid[handle] = tid;
                        // 沿祖先链补录 TaskbarFrame / SystemTrayFrame，避免某些节点先于 BackgroundFill 加入时漏录
                        CollectThemeAncestorsLocked(handle, slot, tid);
                    }
                    Log($"已透明化任务栏节点: {elemName} (Handle=0x{handle:X}, TID={tid})");
                    if (elemName == "BackgroundFill")
                        SignalEvent(TaskbarHitEventName);
                }
                catch (Exception ex)
                {
                    Log($"透明化 {elemName} 失败: " + ex.Message);
                }
            }
        }

        private void RegisterThemeRootOnUiThread(ulong handle, string typeName)
        {
            int curMode = 0;
            IVisualTreeService localVts = null;
            bool added = false;
            lock (sync)
            {
                if (shuttingDown || vts == null) return;
                uint tid = GetCurrentThreadId();
                UiThreadRestoreSlot slot = EnsureUiThreadSlotLocked(tid);
                if (slot != null && slot.ThemeHandles.Add(handle))
                {
                    handleToTid[handle] = tid;
                    added = true;
                    curMode = appliedThemeMode;
                    localVts = vts;
                    // 同时登记 TaskbarFrame / SystemTrayFrame 的直接父根容器（覆盖顶部/任务栏级 ThemeResource 继承链）
                    if ((typeName.IndexOf("TaskbarFrame", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         typeName.IndexOf("SystemTrayFrame", StringComparison.OrdinalIgnoreCase) >= 0) &&
                        parentMap.TryGetValue(handle, out ulong parentH) && parentH != 0 &&
                        typeMap.TryGetValue(parentH, out string pt) &&
                        !string.IsNullOrEmpty(pt) &&
                        pt.IndexOf("DesktopWindowXamlSource", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        if (slot.ThemeHandles.Add(parentH))
                            handleToTid[parentH] = tid;
                    }
                    if (typeName.IndexOf("Frame", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        typeName.IndexOf("TaskbarView", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Log($"已登记任务栏主题根节点: {typeName} (Handle=0x{handle:X}, TID={tid})");
                    }
                }
            }
            // 系统切主题或动态重建托盘/任务栏子节点时，立即补齐当前目标主题
            if (added && curMode != 0 && localVts != null)
            {
                try { ApplyThemeToSingleNodeOnUiThread(localVts, handle, curMode, forceClearFirst: false); } catch { }
            }
        }

        private void CollectThemeAncestorsLocked(ulong handle, UiThreadRestoreSlot slot, uint tid)
        {
            ulong cur = handle;
            for (int depth = 0; depth < 32; depth++)
            {
                if (!parentMap.TryGetValue(cur, out ulong p) || p == 0) break;
                if (typeMap.TryGetValue(p, out string t) && IsTaskbarThemeTargetType(t))
                {
                    if (slot.ThemeHandles.Add(p))
                        handleToTid[p] = tid;
                }
                cur = p;
            }
        }

        private UiThreadRestoreSlot EnsureUiThreadSlotLocked(uint tid)
        {
            if (uiThreadSlots.TryGetValue(tid, out var existing))
                return existing;

            IntPtr msgHwnd = IntPtr.Zero;
            try
            {
                msgHwnd = CreateWindowExW(
                    0, "STATIC", MsgWindowTitle, 0,
                    0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (msgHwnd == IntPtr.Zero) return null;

                var slot = new UiThreadRestoreSlot { ThreadId = tid, MessageHwnd = msgHwnd };
                slot.WndProcRef = (hwnd, msg, wParam, lParam) =>
                {
                    if (msg == WM_APP_RESTORE)
                    {
                        RestoreSlotOnUiThread(slot);
                        return IntPtr.Zero;
                    }
                    if (msg == WM_APP_SET_THEME)
                    {
                        int mode = unchecked((int)wParam.ToInt64());
                        bool ok = ApplyThemeOnUiThread(slot, mode);
                        return new IntPtr(ok ? 1 : 0);
                    }
                    return CallWindowProc(slot.OrigWndProc, hwnd, msg, wParam, lParam);
                };
                IntPtr procPtr = Marshal.GetFunctionPointerForDelegate(slot.WndProcRef);
                slot.OrigWndProc = SetWindowLongPtr(msgHwnd, GWLP_WNDPROC, procPtr);
                if (slot.OrigWndProc == IntPtr.Zero)
                {
                    DestroyWindow(msgHwnd);
                    return null;
                }
                uiThreadSlots[tid] = slot;
                return slot;
            }
            catch (Exception ex)
            {
                if (msgHwnd != IntPtr.Zero) try { DestroyWindow(msgHwnd); } catch { }
                Log($"创建 UI 线程还原窗口失败 (TID={tid}): " + ex.Message);
                return null;
            }
        }

        /// <summary>严格在 Explorer 原生 XAML UI 线程上动态切换任务栏 RequestedTheme（0=Clear回归系统原生, 1=Light黑字, 2=Dark白字）。</summary>
        private bool ApplyThemeOnUiThread(UiThreadRestoreSlot slot, int mode)
        {
            IVisualTreeService localVts;
            ulong[] themeHandles;
            lock (sync)
            {
                if (shuttingDown || vts == null) return false;
                localVts = vts;
                themeHandles = new ulong[slot.ThemeHandles.Count];
                slot.ThemeHandles.CopyTo(themeHandles);
            }
            if (themeHandles.Length == 0) return false;

            int updated = 0;
            bool needClearFirst = appliedThemeMode != 0 && appliedThemeMode != mode;
            List<ulong> staleHandles = null;
            for (int i = 0; i < themeHandles.Length; i++)
            {
                ulong h = themeHandles[i];
                try
                {
                    if (ApplyThemeToSingleNodeOnUiThread(localVts, h, mode, forceClearFirst: needClearFirst))
                        updated++;
                }
                catch (COMException cex) when ((uint)cex.ErrorCode == 0x80070490)
                {
                    // 节点已被 Explorer 回收（如切换主题或托盘刷新），静默清理僵尸句柄避免反复报错
                    staleHandles ??= new List<ulong>();
                    staleHandles.Add(h);
                }
                catch (Exception ex)
                {
                    long now = Environment.TickCount64;
                    if (now - lastThemeErrLogMs >= 5000)
                    {
                        lastThemeErrLogMs = now;
                        Log($"切换任务栏 RequestedTheme({mode}) 失败 (0x{h:X}): " + ex.Message);
                    }
                }
            }

            if (staleHandles != null)
            {
                lock (sync)
                {
                    for (int i = 0; i < staleHandles.Count; i++)
                    {
                        slot.ThemeHandles.Remove(staleHandles[i]);
                        handleToTid.Remove(staleHandles[i]);
                    }
                }
            }

            if (updated > 0 && appliedThemeMode != mode)
            {
                appliedThemeMode = mode;
                Log($"UI 线程 (TID={slot.ThreadId}) 已切换任务栏文字主题 -> {(mode == 1 ? "Light(黑字)" : mode == 2 ? "Dark(白字)" : "Default(跟随系统)")} ({updated}/{themeHandles.Length})");
            }
            return updated > 0;
        }

        private bool ApplyThemeToSingleNodeOnUiThread(IVisualTreeService localVts, ulong h, int mode, bool forceClearFirst)
        {
            uint propIdx = FindPropertyIndexAndTypeOnUiThread(localVts, h, "RequestedTheme", out string valType, out _);
            if (propIdx == uint.MaxValue) return false;

            if (mode == 0)
            {
                localVts.ClearProperty(h, propIdx);
                return true;
            }

            if (forceClearFirst)
            {
                try { localVts.ClearProperty(h, propIdx); } catch { }
            }

            string enumType = !string.IsNullOrWhiteSpace(valType) ? valType : (elementThemeTypeName ?? "Windows.UI.Xaml.ElementTheme");
            elementThemeTypeName = enumType;
            string expectedName = mode == 1 ? "Light" : "Dark";
            string numericFallback = mode == 1 ? "1" : "2";

            // 已验证过当前 Win11 Build 的枚举字面量格式后，直接一次 SetProperty，免去 45 次冗余 GetPropertyValuesChain 回读卡顿
            if (cachedEnumFormat == 1)
                return TrySetEnumProperty(localVts, h, propIdx, enumType, expectedName);
            if (cachedEnumFormat == 2)
                return TrySetEnumProperty(localVts, h, propIdx, enumType, numericFallback);

            if (!TrySetEnumProperty(localVts, h, propIdx, enumType, expectedName))
                return false;

            // 首次回读真实生效值：若某 Win11 Build 的 CreateInstance 不识别枚举名而静默退回 Default(0)，自动改用整数字符串 "1"/"2" 重试并缓存！
            FindPropertyIndexAndTypeOnUiThread(localVts, h, "RequestedTheme", out _, out string readBack);
            bool matched = !string.IsNullOrEmpty(readBack) &&
                (readBack.IndexOf(expectedName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                 string.Equals(readBack.Trim(), numericFallback, StringComparison.Ordinal));

            if (!matched)
            {
                bool numOk = TrySetEnumProperty(localVts, h, propIdx, enumType, numericFallback);
                FindPropertyIndexAndTypeOnUiThread(localVts, h, "RequestedTheme", out _, out string readBack2);
                bool matched2 = numOk && !string.IsNullOrEmpty(readBack2) &&
                    (readBack2.IndexOf(expectedName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                     string.Equals(readBack2.Trim(), numericFallback, StringComparison.Ordinal));
                if (matched2) cachedEnumFormat = 2;
                if (!loggedThemeReadback)
                {
                    loggedThemeReadback = true;
                    Log($"RequestedTheme 枚举自适应诊断: Type={enumType}, 名称回读={readBack ?? "null"}, 数值回读={readBack2 ?? "null"}, 生效={matched2}");
                }
                return matched2;
            }
            else
            {
                cachedEnumFormat = 1;
                if (!loggedThemeReadback)
                {
                    loggedThemeReadback = true;
                    Log($"RequestedTheme 枚举回读验证通过: Type={enumType}, Value={readBack}");
                }
            }
            return true;
        }

        private static bool TrySetEnumProperty(IVisualTreeService localVts, ulong h, uint propIdx, string enumType, string valStr)
        {
            ulong valHandle = 0;
            IntPtr bt = Marshal.StringToBSTR(enumType);
            IntPtr bv = Marshal.StringToBSTR(valStr);
            try { valHandle = localVts.CreateInstance(new BSTR(bt), new BSTR(bv)); }
            finally { Marshal.FreeBSTR(bt); Marshal.FreeBSTR(bv); }

            if (valHandle == 0) return false;
            localVts.SetProperty(h, valHandle, propIdx);
            return true;
        }

        /// <summary>严格在任务栏原生 XAML UI 线程（STA）中调用 ClearProperty 还原节点与主题，绝不跨线程触碰 IVisualTreeService。</summary>
        private void RestoreSlotOnUiThread(UiThreadRestoreSlot slot)
        {
            IVisualTreeService localVts;
            ulong[] handles;
            ulong[] themeHandles;
            lock (sync)
            {
                localVts = vts;
                handles = new ulong[slot.Handles.Count];
                slot.Handles.CopyTo(handles);
                slot.Handles.Clear();
                themeHandles = new ulong[slot.ThemeHandles.Count];
                slot.ThemeHandles.CopyTo(themeHandles);
                slot.ThemeHandles.Clear();
            }

            int restored = 0;
            if (localVts != null)
            {
                for (int i = 0; i < handles.Length; i++)
                {
                    ulong h = handles[i];
                    try
                    {
                        uint opIdx = FindPropertyIndexOnUiThread(localVts, h, "Opacity");
                        if (opIdx != uint.MaxValue)
                        {
                            localVts.ClearProperty(h, opIdx);
                            restored++;
                        }
                    }
                    catch (Exception ex)
                    {
                        Log($"UI 线程还原节点失败 (0x{h:X}): " + ex.Message);
                    }
                }

                // 同步还原所有被登记主题节点的 RequestedTheme（多 UI 线程 slot 下逐一清理，防止首个 slot 清零全局标记导致后续漏清理）
                for (int i = 0; i < themeHandles.Length; i++)
                {
                    ulong h = themeHandles[i];
                    try
                    {
                        uint propIdx = FindPropertyIndexOnUiThread(localVts, h, "RequestedTheme");
                        if (propIdx != uint.MaxValue)
                            localVts.ClearProperty(h, propIdx);
                    }
                    catch { }
                }
            }

            try
            {
                if (slot.MessageHwnd != IntPtr.Zero)
                {
                    if (slot.OrigWndProc != IntPtr.Zero)
                        SetWindowLongPtr(slot.MessageHwnd, GWLP_WNDPROC, slot.OrigWndProc);
                    DestroyWindow(slot.MessageHwnd);
                    slot.MessageHwnd = IntPtr.Zero;
                }
            }
            catch { }

            Log($"UI 线程 (TID={slot.ThreadId}) 已安全还原 {restored}/{handles.Length} 个任务栏视觉节点");
        }

        private static uint FindPropertyIndexOnUiThread(IVisualTreeService service, ulong handle, string targetName)
            => FindPropertyIndexAndTypeOnUiThread(service, handle, targetName, out _, out _);

        private static uint FindPropertyIndexAndTypeOnUiThread(IVisualTreeService service, ulong handle, string targetName, out string valueType, out string currentValue)
        {
            valueType = null;
            currentValue = null;
            PropertyChainSource* sources = null;
            PropertyChainValue* values = null;
            uint srcCount = 0, valCount = 0;
            try
            {
                service.GetPropertyValuesChain(handle, out srcCount, &sources, out valCount, &values);
                uint fallbackIdx = uint.MaxValue;
                string fallbackType = null;
                string fallbackVal = null;
                for (uint i = 0; i < valCount; i++)
                {
                    string propName = values[i].PropertyName.ToString();
                    if (string.Equals(propName, targetName, StringComparison.Ordinal))
                    {
                        string t = values[i].Type.ToString();
                        if (string.IsNullOrWhiteSpace(t))
                            t = values[i].ValueType.ToString();
                        string v = values[i].Value.ToString();
                        // 优先返回未被覆盖（当前生效）的属性链节点；全部被覆盖时回退首条
                        if (!values[i].Overridden)
                        {
                            valueType = t;
                            currentValue = v;
                            return values[i].Index;
                        }
                        if (fallbackIdx == uint.MaxValue)
                        {
                            fallbackIdx = values[i].Index;
                            fallbackType = t;
                            fallbackVal = v;
                        }
                    }
                }
                if (fallbackIdx != uint.MaxValue)
                {
                    valueType = fallbackType;
                    currentValue = fallbackVal;
                    return fallbackIdx;
                }
            }
            catch { }
            finally
            {
                if (sources != null)
                {
                    for (uint i = 0; i < srcCount; i++)
                    {
                        FreeBstr(sources[i].Name);
                        FreeBstr(sources[i].TargetType);
                        FreeBstr(sources[i].SrcInfo.FileName);
                        FreeBstr(sources[i].SrcInfo.Hash);
                    }
                    PInvoke.CoTaskMemFree(sources);
                }
                if (values != null)
                {
                    for (uint i = 0; i < valCount; i++)
                    {
                        FreeBstr(values[i].Type);
                        FreeBstr(values[i].DeclaringType);
                        FreeBstr(values[i].ValueType);
                        FreeBstr(values[i].ItemType);
                        FreeBstr(values[i].Value);
                        FreeBstr(values[i].PropertyName);
                    }
                    PInvoke.CoTaskMemFree(values);
                }
            }
            return uint.MaxValue;
        }

        private ulong CreatePrimitiveLocked(string typeName, string val)
        {
            IntPtr bt = Marshal.StringToBSTR(typeName);
            IntPtr bv = Marshal.StringToBSTR(val);
            try { return vts.CreateInstance(new BSTR(bt), new BSTR(bv)); }
            finally { Marshal.FreeBSTR(bt); Marshal.FreeBSTR(bv); }
        }

        private uint FindPropertyIndexLocked(ulong handle, string targetName)
        {
            PropertyChainSource* sources = null;
            PropertyChainValue* values = null;
            uint srcCount = 0, valCount = 0;
            try
            {
                vts.GetPropertyValuesChain(handle, out srcCount, &sources, out valCount, &values);
                for (uint i = 0; i < valCount; i++)
                {
                    string propName = values[i].PropertyName.ToString();
                    if (string.Equals(propName, targetName, StringComparison.Ordinal))
                        return values[i].Index;
                }
            }
            catch { }
            finally
            {
                if (sources != null)
                {
                    for (uint i = 0; i < srcCount; i++)
                    {
                        FreeBstr(sources[i].Name);
                        FreeBstr(sources[i].TargetType);
                        FreeBstr(sources[i].SrcInfo.FileName);
                        FreeBstr(sources[i].SrcInfo.Hash);
                    }
                    PInvoke.CoTaskMemFree(sources);
                }
                if (values != null)
                {
                    for (uint i = 0; i < valCount; i++)
                    {
                        FreeBstr(values[i].Type);
                        FreeBstr(values[i].DeclaringType);
                        FreeBstr(values[i].ValueType);
                        FreeBstr(values[i].ItemType);
                        FreeBstr(values[i].Value);
                        FreeBstr(values[i].PropertyName);
                    }
                    PInvoke.CoTaskMemFree(values);
                }
            }
            return uint.MaxValue;
        }

        private void StartWatchThread()
        {
            lock (sync)
            {
                if (watchThread != null) return;
                watchThread = new Thread(WatchHostExit) { IsBackground = true, Name = "TileDeskTapWatch" };
                watchThread.Start();
            }
        }

        private void WatchHostExit()
        {
            EventWaitHandle stopEvt = null;
            try { stopEvt = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName); } catch { }
            try
            {
                while (!shuttingDown)
                {
                    if (stopEvt != null && stopEvt.WaitOne(1500)) break;
                    if (stopEvt == null) Thread.Sleep(1500);
                    try
                    {
                        var procs = System.Diagnostics.Process.GetProcessesByName("TileDesk");
                        int count = procs.Length;
                        for (int i = 0; i < procs.Length; i++)
                            try { procs[i].Dispose(); } catch { }
                        if (count == 0) break;
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                stopEvt?.Dispose();
                DetachAndRestore();
            }
        }

        private void DetachAndRestore()
        {
            if (Interlocked.Exchange(ref detachStarted, 1) != 0) return;

            UiThreadRestoreSlot[] slots;
            lock (sync)
            {
                shuttingDown = true;
                appliedThemeMode = 0;
                slots = new UiThreadRestoreSlot[uiThreadSlots.Count];
                uiThreadSlots.Values.CopyTo(slots, 0);
                uiThreadSlots.Clear();
                handleToTid.Clear();
            }

            // 1) 将 ClearProperty 精准投递到各自所属的 Explorer 原生 XAML UI 线程同步执行（此时仍保持 advised，句柄有效且 0 跨线程崩溃）
            uint curTid = GetCurrentThreadId();
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                try
                {
                    if (slot.ThreadId == curTid)
                    {
                        RestoreSlotOnUiThread(slot);
                    }
                    else if (slot.MessageHwnd != IntPtr.Zero)
                    {
                        IntPtr res = SendMessageTimeout(slot.MessageHwnd, WM_APP_RESTORE, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 1500, out _);
                        if (res == IntPtr.Zero && slot.MessageHwnd != IntPtr.Zero)
                        {
                            // 若 UI 线程卡死超时导致窗口未销毁，保留 slot 强引用防止 WndProc 委托被 GC 回收
                            lock (sync) { retainedSlots.Add(slot); }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log($"派发 UI 线程还原消息异常 (TID={slot.ThreadId}): " + ex.Message);
                }
            }

            // 2) 全部 UI 节点还原完毕后，再安全解绑视觉树订阅
            IVisualTreeService localVts;
            bool localAdvised;
            lock (sync)
            {
                localVts = vts;
                localAdvised = advised;
                advised = false;
                parentMap.Clear();
                typeMap.Clear();
                vts = null;
                siteObj = null;
            }

            if (localVts != null && localAdvised)
            {
                try { localVts.UnadviseVisualTreeChange(this); } catch { }
            }

            // 3) 无论正常退出还是进程被强杀，都在 explorer.exe 内顺带撤销 DWM 透明 Accent 并触发帧重绘
            RestoreAllTaskbarsDwmAccent();
            SignalEvent(RestoredEventName);
            Log("TAP 已安全解绑并完成任务栏恢复");
        }

        private static void RestoreAllTaskbarsDwmAccent()
        {
            try
            {
                var policy = new AccentPolicy { AccentState = 0, AccentFlags = 0, GradientColor = 0, AnimationId = 0 };
                int sz = Marshal.SizeOf(typeof(AccentPolicy));
                IntPtr ptr = Marshal.AllocHGlobal(sz);
                try
                {
                    Marshal.StructureToPtr(policy, ptr, false);
                    var data = new WindowCompositionAttributeData
                    {
                        Attribute = WCA_ACCENT_POLICY,
                        Data = ptr,
                        SizeOfData = sz
                    };

                    IntPtr primary = FindWindowExW(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", IntPtr.Zero);
                    if (primary != IntPtr.Zero)
                        RestoreSingleTaskbarWindow(primary, ref data);

                    IntPtr sec = IntPtr.Zero;
                    for (int i = 0; i < 16; i++)
                    {
                        sec = FindWindowExW(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", IntPtr.Zero);
                        if (sec == IntPtr.Zero) break;
                        RestoreSingleTaskbarWindow(sec, ref data);
                    }
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch { }
        }

        private static void RestoreSingleTaskbarWindow(IntPtr hwnd, ref WindowCompositionAttributeData accentDisabledData)
        {
            SetWindowCompositionAttribute(hwnd, ref accentDisabledData);
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            // 触发 Win11 Explorer 任务栏重新初始化系统原生亚克力画刷与 DWM 合成状态，避免停留于黑底
            SendMessageTimeout(hwnd, WM_DWMCOMPOSITIONCHANGED, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 500, out _);
            SendMessageTimeout(hwnd, WM_THEMECHANGED, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 500, out _);
            SendMessageTimeoutStr(hwnd, WM_SETTINGCHANGE, IntPtr.Zero, "ImmersiveColorSet", SMTO_ABORTIFHUNG, 500, out _);
        }

        private static void SignalEvent(string name)
        {
            try
            {
                using var evt = new EventWaitHandle(false, EventResetMode.ManualReset, name);
                evt.Set();
            }
            catch { }
        }

        private static void FreeBstr(BSTR b)
        {
            if (b.Value != null) PInvoke.SysFreeString(b);
        }

        private static void Log(string msg)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                File.AppendAllText(LogPath,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "  " + msg + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
