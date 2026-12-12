using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Stash.Capture;
using Stash.Clipboard;

namespace Stash
{
    public partial class App : Application
    {
        static Mutex singleInstance;
        static HistoryStore store;
        static ClipboardWatcher watcher;
        static GlobalHotkeys hotkeys;
        static Tray tray;
        static HistoryWindow history;

        public static HistoryStore Store => store;

        protected override void OnStartup(StartupEventArgs e)
        {
            if (Array.IndexOf(e.Args, "--scheduled") < 0)
            {
                // A second launch (Start menu, taskbar pin) opens the running instance's history instead of doing nothing.
                if (!GlobalHotkeys.ShowRunningInstance()) StartupRegistration.LaunchThroughTask();
                Shutdown();
                return;
            }
            singleInstance = new Mutex(true, @"Local\Stash.SingleInstance", out bool first);
            if (!first)
            {
                Shutdown();
                return;
            }
            base.OnStartup(e);

            // Never take the whole app down over one bad clipboard item or capture.
            DispatcherUnhandledException += (s, a) => { Log.Error(a.Exception, "UI"); a.Handled = true; };
            AppDomain.CurrentDomain.UnhandledException += (s, a) => Log.Error(a.ExceptionObject as Exception ?? new Exception("unknown"), "unhandled");
            TaskScheduler.UnobservedTaskException += (s, a) => { Log.Error(a.Exception, "task"); a.SetObserved(); };

            Paths.Ensure();
            StartupRegistration.EnsureConfigured();
            Theme.Apply(Resources);
            store = HistoryStore.Load();
            watcher = new ClipboardWatcher(store);
            hotkeys = new GlobalHotkeys();
            hotkeys.CaptureRequested += CaptureSession.Toggle;
            hotkeys.HistoryRequested += () => ToggleHistory(Native.GetForegroundWindow());
            tray = new Tray();

            Log.Info($"Stash started; user={System.Security.Principal.WindowsIdentity.GetCurrent().Name}; session={System.Diagnostics.Process.GetCurrentProcess().SessionId}; exe={Environment.ProcessPath}; data={Paths.Data}");
        }

        public static void ToggleHistory(IntPtr pasteTarget) => (history ??= new HistoryWindow(store)).Toggle(pasteTarget);

        public static void Quit() => Current.Shutdown();

        protected override void OnExit(ExitEventArgs e)
        {
            hotkeys?.Dispose();
            watcher?.Dispose();
            CaptureSession.FinishCopy();
            tray?.Dispose();
            store?.SaveNow();
            base.OnExit(e);
        }
    }
}
