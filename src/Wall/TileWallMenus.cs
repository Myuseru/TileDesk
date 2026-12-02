using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace TileDesk
{
    /// <summary>
    /// TileWallForm 的菜单、托盘图标、应用启动与项目操作部分（partial 分离职责）。
    /// </summary>
    public sealed partial class TileWallForm
    {
        private void OpenMenu(Point at, List<MenuEntry> items)
        {
            if (items == null || items.Count == 0) return;
            try
            {
                Point screenPt = PointToScreen(at);
                int idx = WpfMenu.Show(items, screenPt, accent);
                if (idx >= 0 && idx < items.Count)
                {
                    MenuEntry e = items[idx];
                    if (e != null && e.Enabled && !e.Separator && e.Action != null) e.Action();
                }
            }
            catch (Exception ex) { Config.Log("弹出菜单失败: " + ex.Message); }

            if (selIndex >= 0) { selIndex = -1; MarkDirtyAll(); Wake(250); }
        }

        private void ShowControlMenu(Point at)
        {
            var items = new List<MenuEntry>
            {
                MenuEntry.Item("设置…", OpenSettings),
                MenuEntry.Item("刷新磁贴", RefreshItems),
                MenuEntry.Check("自动排列卡片", cfg.autoArrange, ToggleAutoArrange)
            };
            if (!cfg.autoArrange) items.Add(MenuEntry.Item("重置卡片位置", ResetCardPositions));
            items.Add(MenuEntry.Check("现代物理动效", cfg.fluentMotion, () =>
            {
                cfg.fluentMotion = !cfg.fluentMotion;
                ApplySettings(SettingChangeFlags.Motion);
            }));
            items.Add(MenuEntry.Item("重新载入壁纸", () => { acrylicDirty = true; EnsureAcrylic(true); MarkDirtyAll(); Wake(300); }));
            items.Add(MenuEntry.Sep());
            items.Add(MenuEntry.Check("隐藏原生桌面图标", SystemIntegration.DesktopIconsHidden, () =>
            {
                if (!SystemIntegration.SetDesktopIcons(!SystemIntegration.DesktopIconsHidden))
                    MessageBox.Show("切换桌面图标未生效，可手动右键桌面 → 查看 → 显示桌面图标。",
                        "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }));
            items.Add(MenuEntry.Check("开机自动启动", SystemIntegration.AutoStartEnabled, () =>
            {
                SystemIntegration.SetAutoStart(!SystemIntegration.AutoStartEnabled);
                cfg.autoStartWithWindows = SystemIntegration.AutoStartEnabled;
                cfg.Save();
            }));
            items.Add(MenuEntry.Sep());
            items.Add(MenuEntry.Check("写详细日志", cfg.verboseLog, () =>
            {
                cfg.verboseLog = !cfg.verboseLog;
                Config.Verbose = cfg.verboseLog;
                cfg.Save();
            }));
            items.Add(MenuEntry.Sep());
            var ver = MenuEntry.Item($"TileDesk v{AppVersion.Text} · {AppVersion.Codename}", null);
            ver.Enabled = false;
            items.Add(ver);
            items.Add(MenuEntry.Item("退出 TileDesk", ExitApp));
            OpenMenu(at, items);
        }

        private void ShowItemMenu(int index, Point at)
        {
            TileItem it;
            lock (dataLock)
            {
                if (index < 0 || index >= view.Count) return;
                it = view[index];
            }
            bool hasCustom = FindCustomCover(it) != null;
            var items = new List<MenuEntry>
            {
                MenuEntry.Item("打开", () => Launch(index)),
                MenuEntry.Item("打开文件所在位置", () => Native.ShowInExplorer(it.Path)),
                MenuEntry.Item("属性", () => { try { Native.ShowProperties(Handle, it.Path); } catch { } }),
                MenuEntry.Sep(),
                MenuEntry.Item("设置自定义封面…", () => SetCustomCover(index)),
                MenuEntry.Item("用 Steam AppID 设置封面…", () => SetCoverByAppId(index))
            };
            if (hasCustom)
                items.Add(MenuEntry.Item("清除自定义封面", () => { DeleteCustomCoverFiles(it); RefreshItems(); }));
            items.Add(MenuEntry.Item("从磁贴中隐藏", () =>
            {
                string fn = Path.GetFileName(it.Path);
                if (!cfg.hidden.Contains(fn)) { cfg.hidden.Add(fn); cfg.Save(); }
                RefreshItems();
            }));
            items.Add(MenuEntry.Sep());
            items.Add(MenuEntry.Item("重命名…", () => RenameItem(index)));
            items.Add(MenuEntry.Item("删除", () => DeleteToRecycleBin(index)));
            items.Add(MenuEntry.DangerItem("永久删除", () => DeletePermanently(index)));
            items.Add(MenuEntry.Sep());
            items.Add(MenuEntry.Item("设置…", OpenSettings));
            OpenMenu(at, items);
        }

        private void ShowTrashMenu(Point at)
        {
            bool ok = Native.QueryRecycleBin(out long count, out long bytes);
            var list = new List<MenuEntry>();
            var head = MenuEntry.Item(ok ? $"回收站 · {count} 项 · {FormatSize(bytes)}" : "回收站：不可用", null);
            head.Enabled = false;
            list.Add(head);
            list.Add(MenuEntry.Sep());
            list.Add(MenuEntry.Item("打开回收站窗口", OpenRecycleBin));
            if (ok && count > 0) list.Add(MenuEntry.DangerItem("清空回收站…", EmptyRecycleBin));
            OpenMenu(at, list);
        }

        private void ShowTrayMenu()
        {
            Point sp = Cursor.Position;
            bool desktopMode = string.Equals(cfg.windowMode, "Desktop", StringComparison.OrdinalIgnoreCase);
            var list = new List<MenuEntry>
            {
                MenuEntry.Item(wallHidden ? "显示磁贴墙" : "隐藏磁贴墙", () => { wallHidden = !wallHidden; MarkDirtyAll(); Wake(350); }),
                MenuEntry.Item("刷新磁贴", RefreshItems),
                MenuEntry.Check("自动排列卡片", cfg.autoArrange, ToggleAutoArrange)
            };
            if (!cfg.autoArrange) list.Add(MenuEntry.Item("重置卡片位置", ResetCardPositions));
            list.Add(MenuEntry.Sep());
            list.Add(MenuEntry.Item("设置…", OpenSettings));
            list.Add(MenuEntry.Item("打开数据目录", () => Native.ShowInExplorer(Config.DataDir)));
            list.Add(MenuEntry.Item("查看日志", () => { try { Process.Start("notepad.exe", "\"" + Config.LogPath + "\""); } catch { } }));
            list.Add(MenuEntry.Sep());
            list.Add(MenuEntry.Check("隐藏原生桌面图标", SystemIntegration.DesktopIconsHidden,
                () => SystemIntegration.SetDesktopIcons(!SystemIntegration.DesktopIconsHidden)));
            list.Add(MenuEntry.Check("开机自动启动", SystemIntegration.AutoStartEnabled, () =>
            {
                SystemIntegration.SetAutoStart(!SystemIntegration.AutoStartEnabled);
                cfg.autoStartWithWindows = SystemIntegration.AutoStartEnabled;
                cfg.Save();
            }));
            list.Add(MenuEntry.Sep());
            list.Add(MenuEntry.Check("窗口停在桌面底层", !desktopMode, () => { ApplyWindowMode("Bottom"); cfg.Save(); }));
            list.Add(MenuEntry.Check("窗口停在壁纸层", desktopMode, () => { ApplyWindowMode("Desktop"); cfg.Save(); }));
            list.Add(MenuEntry.Sep());
            var ver = MenuEntry.Item($"TileDesk v{AppVersion.Text}", null);
            ver.Enabled = false;
            list.Add(ver);
            list.Add(MenuEntry.Item("退出 TileDesk", ExitApp));

            try
            {
                int idx = WpfMenu.Show(list, sp, accent);
                if (idx >= 0 && idx < list.Count && list[idx].Enabled && !list[idx].Separator)
                    list[idx].Action?.Invoke();
            }
            catch (Exception ex) { Config.Log("托盘菜单失败: " + ex.Message); }
        }

        private void BuildTray()
        {
            tray = new NotifyIcon
            {
                Icon = BuildTrayIcon(),
                Text = $"TileDesk v{AppVersion.Text} — Win11 桌面磁贴",
                Visible = true
            };
            tray.MouseUp += (s, e) => { if (e.Button == MouseButtons.Right) ShowTrayMenu(); };
            tray.DoubleClick += (s, e) => { wallHidden = !wallHidden; MarkDirtyAll(); Wake(350); };
        }

        private Icon BuildTrayIcon()
        {
            try
            {
                Icon ico = WpfHost.LoadAppDrawingIcon(32);
                if (ico != null) return ico;
            }
            catch { }
            return SystemIcons.Application;
        }

        private void ToggleAutoArrange()
        {
            cfg.autoArrange = !cfg.autoArrange;
            if (!cfg.autoArrange)
            {
                List<TileItem> snap;
                lock (dataLock) snap = view;
                TileLayoutEngine.SavePositions(cfg, snap, lay.CellCol, lay.CellRow);
            }
            Relayout(allowNudge: false);
            InvalidateAcrylicCards();
            cfg.Save();
            MarkDirtyAll();
            Wake(500);
        }

        private void ResetCardPositions()
        {
            List<TileItem> snap;
            lock (dataLock) snap = view;
            foreach (var it in snap) { it.CellCol = -1; it.CellRow = -1; }
            cfg.positions.Clear();
            Relayout(allowNudge: false);
            InvalidateAcrylicCards();
            cfg.Save();
            MarkDirtyAll();
            Wake(500);
        }

        public void OpenSettings()
        {
            try
            {
                WpfHost.EnsureApplication();
                if (settingsWin != null && settingsWin.IsLoaded)
                {
                    if (settingsWin.WindowState == System.Windows.WindowState.Minimized)
                        settingsWin.WindowState = System.Windows.WindowState.Normal;
                    settingsWin.Activate();
                    Native.ForceForeground(new System.Windows.Interop.WindowInteropHelper(settingsWin).Handle);
                    return;
                }
                settingsWin = new SettingsWindow(cfg, this, windowed);
                settingsWin.Closed += (s, e) => { settingsWin = null; };
                settingsWin.Show();
                settingsWin.Activate();
            }
            catch (Exception ex)
            {
                Config.Log("打开设置中心失败: " + ex.Message);
                MessageBox.Show("打开设置中心失败：\n" + ex.Message, "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void ExitApp()
        {
            if (tray != null) tray.Visible = false;
            Application.Exit();
        }

        // ================================================================
        //  应用启动 / 回收站 / 重命名 / 封面设置
        // ================================================================

        private void Launch(int index)
        {
            TileItem it;
            lock (dataLock) { if (index < 0 || index >= view.Count) return; it = view[index]; }

            // 经由正在运行的 explorer.exe 启动，获取完整前台激活权限（可唤起单实例后台窗口）
            try
            {
                if (File.Exists(it.Path) || Directory.Exists(it.Path))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", "\"" + it.Path + "\"") { UseShellExecute = true });
                    it.LaunchAnim = 1f;
                    Wake(600);
                    return;
                }
            }
            catch { }

            int err = Native.ShellExecuteOpen(Handle, it.Path);
            if (err == 0) { it.LaunchAnim = 1f; Wake(600); return; }
            MessageBox.Show($"打不开「{it.Name}」（错误码 {err}）。", "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void DeleteToRecycleBin(int index)
        {
            TileItem it;
            lock (dataLock) { if (index < 0 || index >= view.Count) return; it = view[index]; }
            if (!Native.SendToRecycleBin(Handle, it.Path))
            {
                MessageBox.Show("放入回收站失败，请检查文件权限。", "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            selIndex = -1;
            RefreshItems();
        }

        private void DeletePermanently(int index)
        {
            TileItem it;
            lock (dataLock) { if (index < 0 || index >= view.Count) return; it = view[index]; }
            if (MessageBox.Show($"确定永久删除「{it.Name}」吗？此操作无法撤销。", "TileDesk",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            try
            {
                if (Directory.Exists(it.Path)) Directory.Delete(it.Path, true);
                else File.Delete(it.Path);
                selIndex = -1;
                RefreshItems();
            }
            catch (Exception ex) { MessageBox.Show("删除失败：" + ex.Message, "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        private void RenameItem(int index)
        {
            TileItem it;
            lock (dataLock) { if (index < 0 || index >= view.Count) return; it = view[index]; }
            string ext = Path.GetExtension(it.Path) ?? "";
            string input = InputDialogWpf.Ask("重命名磁贴", $"输入新名称（保留扩展名 {ext}）", it.Name, accent);
            if (string.IsNullOrWhiteSpace(input)) return;
            input = input.Trim();
            if (input == it.Name) return;
            if (input.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                MessageBox.Show("名称包含非法字符。", "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string newPath = Path.Combine(Path.GetDirectoryName(it.Path), input + ext);
            if (File.Exists(newPath)) { MessageBox.Show("已存在同名文件。", "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            try
            {
                File.Move(it.Path, newPath);
                string oldKey = Path.GetFileName(it.Path), newKey = Path.GetFileName(newPath);
                for (int i = 0; i < cfg.positions.Count; i++)
                {
                    int bar = cfg.positions[i].IndexOf('|');
                    if (bar > 0 && string.Equals(cfg.positions[i].Substring(0, bar), oldKey, StringComparison.OrdinalIgnoreCase))
                    {
                        cfg.positions[i] = newKey + cfg.positions[i].Substring(bar);
                        break;
                    }
                }
                cfg.Save();
                selIndex = -1;
                RefreshItems();
            }
            catch (Exception ex) { MessageBox.Show("重命名失败：" + ex.Message, "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        private void SetCustomCover(int index)
        {
            TileItem it;
            lock (dataLock) { if (index < 0 || index >= view.Count) return; it = view[index]; }
            using (var dlg = new OpenFileDialog
            {
                Title = $"为「{it.Name}」选择自定义封面（建议 2:3 竖版）",
                Filter = "图片文件|*.jpg;*.jpeg;*.png;*.bmp;*.gif|所有文件|*.*"
            })
            {
                if (dlg.ShowDialog() != DialogResult.OK) return;
                try
                {
                    DeleteCustomCoverFiles(it);
                    string dest = Path.Combine(Config.CustomCoverDir, ArtKey(it) + Path.GetExtension(dlg.FileName).ToLowerInvariant());
                    File.Copy(dlg.FileName, dest, true);
                    it.ArtPath = dest;
                    it.Art = TileCardRenderer.LoadArtScaled(dest, lay.CardW);
                    it.DropCache();
                    MarkDirtyAll();
                    Wake(350);
                }
                catch (Exception ex) { MessageBox.Show("设置封面失败：" + ex.Message, "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            }
        }

        private void SetCoverByAppId(int index)
        {
            TileItem it;
            lock (dataLock) { if (index < 0 || index >= view.Count) return; it = view[index]; }
            string input = InputDialogWpf.Ask("Steam AppID 封面", "输入 Steam 商店数字 AppID（如 413150、730）：", it.SteamId ?? "", accent);
            if (string.IsNullOrWhiteSpace(input)) return;
            string id = input.Trim();
            if (id.Length < 2 || id.Length > 9) { MessageBox.Show("请输入 2~9 位纯数字 AppID。", "TileDesk"); return; }
            foreach (char c in id) if (!char.IsDigit(c)) { MessageBox.Show("AppID 必须为纯数字。", "TileDesk"); return; }

            Cursor = Cursors.WaitCursor;
            try
            {
                string file = SteamArt.CachedPortrait(id) ?? SteamArt.DownloadPortrait(id);
                if (file == null)
                {
                    MessageBox.Show($"未找到 AppID {id} 的官方竖版封面。", "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                DeleteCustomCoverFiles(it);
                string dest = Path.Combine(Config.CustomCoverDir, ArtKey(it) + (Path.GetExtension(file) ?? ".jpg"));
                File.Copy(file, dest, true);
                it.ArtPath = dest;
                it.Art = TileCardRenderer.LoadArtScaled(dest, lay.CardW);
                it.DropCache();
                MarkDirtyAll();
                Wake(350);
            }
            catch (Exception ex) { MessageBox.Show("下载封面失败：" + ex.Message, "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            finally { Cursor = Cursors.Default; }
        }

        private void OpenRecycleBin()
        {
            int err = Native.OpenRecycleBin(Handle);
            if (err != 0)
                MessageBox.Show($"无法打开回收站（0x{err:X8}）。\n运行环境：{Native.DescribeEnvironment()}", "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void EmptyRecycleBin()
        {
            Native.QueryRecycleBin(out long count, out long bytes);
            if (MessageBox.Show($"确定清空回收站中的 {count} 项（约 {FormatSize(bytes)}）？", "TileDesk",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            int hr = Native.EmptyRecycleBin(Handle);
            if (hr == 0) { recycleNonEmpty = false; MarkDirty(Rectangle.Inflate(lay.TrashRect, 14, 14)); Wake(200); }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.#") + " MB";
            return (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " GB";
        }
    }
}
