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
        private readonly HashSet<ulong> hiddenHandles = new HashSet<ulong>();

        private uint opacityPropIdx = uint.MaxValue;
        private uint fillPropIdx = uint.MaxValue;
        private ulong zeroDoubleHandle;
        private ulong transparentBrushHandle;
        private Thread watchThread;

        void IObjectWithSite.SetSite(object pUnkSite)
        {
            lock (sync)
            {
                if (pUnkSite == null)
                {
                    DetachLocked();
                    return;
                }

                try
                {
                    shuttingDown = false;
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
                        hiddenHandles.Remove(element.Handle);
                    }
                    return;
                }

                bool shouldHide = false;
                lock (sync)
                {
                    parentMap[element.Handle] = relation.Parent;
                    typeMap[element.Handle] = typeName;

                    if ((elemName == "BackgroundFill" || elemName == "BackgroundStroke" || elemName == "ScreenEdgeStroke") &&
                        (IsUnderTaskbarAncestorLocked(element.Handle) || typeName.EndsWith("Rectangle", StringComparison.OrdinalIgnoreCase)))
                    {
                        shouldHide = true;
                    }
                }

                // 关键：仅在 OnVisualTreeChange 原生 UI 线程中执行一次透明化，绝不跨线程高频调用！
                if (shouldHide)
                {
                    HideElementOnUiThread(element.Handle, elemName);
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

        private void HideElementOnUiThread(ulong handle, string elemName)
        {
            lock (sync)
            {
                if (shuttingDown || vts == null) return;
                try
                {
                    if (opacityPropIdx == uint.MaxValue) opacityPropIdx = FindPropertyIndexLocked(handle, "Opacity");
                    if (fillPropIdx == uint.MaxValue) fillPropIdx = FindPropertyIndexLocked(handle, "Fill");

                    ulong tb = GetTransparentBrushLocked();
                    if (tb != 0 && fillPropIdx != uint.MaxValue)
                        vts.SetProperty(handle, tb, fillPropIdx);

                    if (opacityPropIdx != uint.MaxValue)
                    {
                        if (zeroDoubleHandle == 0)
                            zeroDoubleHandle = CreatePrimitiveLocked("Windows.Foundation.Double", "0");
                        if (zeroDoubleHandle != 0)
                            vts.SetProperty(handle, zeroDoubleHandle, opacityPropIdx);
                    }

                    hiddenHandles.Add(handle);
                    Log($"已透明化任务栏节点: {elemName} (Handle=0x{handle:X})");
                    if (elemName == "BackgroundFill")
                        SignalEvent(TaskbarHitEventName);
                }
                catch (Exception ex)
                {
                    Log($"透明化 {elemName} 失败: " + ex.Message);
                }
            }
        }

        private ulong GetTransparentBrushLocked()
        {
            if (transparentBrushHandle != 0) return transparentBrushHandle;
            try
            {
                IntPtr bt = Marshal.StringToBSTR("Windows.UI.Xaml.Media.SolidColorBrush");
                try { transparentBrushHandle = vts.CreateInstance(new BSTR(bt), new BSTR((char*)null)); }
                finally { Marshal.FreeBSTR(bt); }
                if (transparentBrushHandle != 0)
                {
                    uint cIdx = FindPropertyIndexLocked(transparentBrushHandle, "Color");
                    if (cIdx != uint.MaxValue)
                    {
                        ulong cVal = CreatePrimitiveLocked("Windows.UI.Color", "#00000000");
                        if (cVal != 0) vts.SetProperty(transparentBrushHandle, cVal, cIdx);
                    }
                }
            }
            catch
            {
                transparentBrushHandle = 0;
            }
            return transparentBrushHandle;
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
                        if (System.Diagnostics.Process.GetProcessesByName("TileDesk").Length == 0) break;
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                stopEvt?.Dispose();
                lock (sync) { DetachLocked(); }
            }
        }

        private void DetachLocked()
        {
            if (shuttingDown && !advised && vts == null) return;
            shuttingDown = true;

            if (vts != null && advised)
            {
                try { vts.UnadviseVisualTreeChange(this); } catch { }
                advised = false;
            }
            hiddenHandles.Clear();
            parentMap.Clear();
            typeMap.Clear();
            vts = null;
            siteObj = null;
            Log("TAP 已安全解绑");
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
