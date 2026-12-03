using System;
using System.Net;
using System.Threading;
using System.Windows.Forms;

namespace TileDesk
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool doInstall = false, doUninstall = false, purge = false;
            bool multi = false, windowed = false, openSettings = false, npTest = false;
            int npSecs = 10;
            string modeOverride = null;

            // 先统一解析全部命令行参数（修复旧版 --data 晚于 --install/--np-test 的顺序 Bug）
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--install") doInstall = true;
                else if (a == "--uninstall") doUninstall = true;
                else if (a == "--purge") purge = true;
                else if (a == "--multi") multi = true;
                else if (a == "--windowed" || a == "-w") windowed = true;
                else if (a == "--settings") openSettings = true;
                else if (a == "--mode" && i + 1 < args.Length) modeOverride = args[++i];
                else if (a.StartsWith("--mode=")) modeOverride = args[i].Substring(7);
                else if (a == "--data" && i + 1 < args.Length) Config.SetDataOverride(args[++i]);
                else if (a.StartsWith("--data=")) Config.SetDataOverride(args[i].Substring(7));
                else if (a == "--np-test")
                {
                    npTest = true;
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], out int s) && s > 0) npSecs = s;
                }
            }

            if (doInstall) { try { SystemIntegration.InstallSelf(); } catch { } return; }
            if (doUninstall) { try { SystemIntegration.UninstallSelf(purge); } catch { } return; }
            if (npTest) { RunNowPlayingSelfTest(npSecs); return; }

            // --multi 允许真正多实例预览调试，不与主进程冲突
            Mutex singleMutex = null;
            if (!multi)
            {
                singleMutex = new Mutex(true, "Local\\TileDesk_SingleInstance_Mutex_v1", out bool created);
                if (!created)
                {
                    singleMutex.Dispose();
                    MessageBox.Show("TileDesk 已在运行中。\n请在右下角控制按钮或系统托盘图标中打开设置。",
                        "TileDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
            }

            try
            {
                Native.EnableDarkMenus();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    ServicePointManager.DefaultConnectionLimit = 8;
                    ServicePointManager.Expect100Continue = false;
                }
                catch { }

                Application.ThreadException += (s, e) => Config.LogEvent("UI 异常: " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Config.LogEvent("未处理异常: " + e.ExceptionObject);

                Config cfg = Config.Load();
                if (modeOverride != null) cfg.windowMode = modeOverride;
                AudioSpectrum.FallSec = (float)Math.Max(0.03, cfg.spectrumFall);
                if (cfg.showSpectrum) { try { AudioSpectrum.Start(); } catch { } }

                Config.LogEvent($"=== TileDesk v{AppVersion.Text} ({AppVersion.Codename}) 启动 === windowed={windowed} mode={cfg.windowMode} UI_TID={Native.GetCurrentThreadId()}");
                Config.LogEvent("环境: " + Native.DescribeEnvironment());
                Config.Log("数据目录: " + Config.DataDir);

                using (var form = new TileWallForm(cfg, windowed))
                {
                    if (openSettings) form.Shown += delegate { form.OpenSettings(); };
                    Application.Run(new ApplicationContext(form));
                }

                AudioSpectrum.Stop();
                WpfHost.ShutdownIfCreated();
                Config.LogEvent("=== TileDesk 正常退出 ===");
            }
            catch (Exception ex)
            {
                Config.LogEvent("致命错误: " + ex);
                MessageBox.Show(ex.ToString(), "TileDesk 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                try { singleMutex?.ReleaseMutex(); } catch { }
                singleMutex?.Dispose();
            }
        }

        private static void RunNowPlayingSelfTest(int secs)
        {
            Config.Verbose = true;
            Config.Log($"=== NowPlaying 自检 ({secs}s) ===");
            using (var mon = new NowPlayingMonitor())
            {
                mon.Start();
                int last = -1;
                DateTime end = DateTime.Now.AddSeconds(secs);
                while (DateTime.Now < end)
                {
                    var st = mon.Latest;
                    if (st.Version != last)
                    {
                        last = st.Version;
                        Config.Log($"SMTC: session={st.HasSession} playing={st.Playing} title=[{st.Title}] artist=[{st.Artist}] pos={st.PositionNow:mm\\:ss}/{st.Duration:mm\\:ss}");
                    }
                    mon.DrainRetired();
                    Thread.Sleep(200);
                }
            }
        }
    }
}
