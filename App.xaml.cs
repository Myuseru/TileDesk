using System;
using System.Threading;
using Microsoft.UI.Xaml;

namespace TileDesk
{
    public partial class App : Application
    {
        private Mutex singleMutex;
        private TileWallWindow wallWindow;
        public static bool PreviewWindowed { get; private set; }

        public App()
        {
            RequestedTheme = ApplicationTheme.Dark;
            UnhandledException += (s, e) =>
            {
                Config.LogEvent("WinUI 未处理异常: " + e.Exception);
                e.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                Config.LogEvent("AppDomain 未处理异常: " + e.ExceptionObject);
            };
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            bool multi = false;
            bool openSettings = false;
            bool openAi = false;
            string[] cmd = Environment.GetCommandLineArgs();
            for (int i = 1; i < cmd.Length; i++)
            {
                string a = cmd[i].ToLowerInvariant();
                if (a == "--multi") multi = true;
                else if (a == "--windowed" || a == "-w") PreviewWindowed = true;
                else if (a == "--settings" || a == "--test-settings") openSettings = true;
                else if (a == "--ai" || a == "--test-ai") openAi = true;
                else if (a == "--data" && i + 1 < cmd.Length) Config.SetDataOverride(cmd[++i]);
            }

            try { Resources.MergedDictionaries.Add(new Microsoft.UI.Xaml.Controls.XamlControlsResources()); }
            catch (Exception ex) { Config.LogEvent("加载 XamlControlsResources 失败: " + ex); }

            if (!multi)
            {
                singleMutex = new Mutex(true, "Local\\TileDesk_v5_SingleInstance_Mutex", out bool created);
                if (!created)
                {
                    singleMutex.Dispose();
                    singleMutex = null;
                    Exit();
                    return;
                }
            }

            Config cfg = Config.Load();
            Config.LogEvent($"=== TileDesk v{AppVersion.Text} ({AppVersion.Codename}) 启动 === windowed={PreviewWindowed} mode={cfg.windowMode}");

            wallWindow = new TileWallWindow(cfg, PreviewWindowed);
            wallWindow.Activate();
            if (openSettings)
                wallWindow.DispatcherQueue.TryEnqueue(() => wallWindow.OpenSettings());
            if (openAi)
                wallWindow.DispatcherQueue.TryEnqueue(() => wallWindow.OpenAiChat());
        }
    }
}
