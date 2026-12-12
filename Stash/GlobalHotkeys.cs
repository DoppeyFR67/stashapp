using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Stash
{
    /// <summary>
    /// Win+V and Win+Shift+S are registered directly when Windows allows it. Registered hotkeys still fire while an
    /// elevated (admin) window has focus; a normal keyboard hook never sees keys typed into one.
    ///
    /// Explorer normally owns both combos, so registering them fails. Win+V is freed by listing "V" in Explorer's
    /// DisabledHotkeys setting. For any combo still owned elsewhere, a low-level keyboard hook swallows it and taps
    /// Win+Shift+F17 / Win+Shift+F18 instead, which we do register. That fallback works everywhere except over admin
    /// windows. Going through a real hotkey gives us foreground rights when it fires, and the injected key stops the
    /// Start menu from opening when Win is released. Direct registration is retried every minute, so freeing a combo
    /// later (Explorer restart) is picked up without restarting Stash.
    /// </summary>
    internal sealed class GlobalHotkeys : IDisposable
    {
        public const string WindowName = "Stash.Hotkeys";
        public const uint WM_SHOW_HISTORY = Native.WM_APP + 2; // posted by a second launch, e.g. from the Start menu
        const int IdCapture = 1, IdHistory = 2, IdCaptureDirect = 3, IdHistoryDirect = 4;
        const byte VkCaptureProxy = 0x80; // F17
        const byte VkHistoryProxy = 0x81; // F18
        const uint WM_TAP = Native.WM_APP + 1;
        const uint WM_QUIT = 0x0012;

        public event Action CaptureRequested;
        public event Action HistoryRequested;

        readonly HwndSource window;
        readonly Native.LowLevelProc proc;
        readonly Thread hookThread;
        readonly DispatcherTimer retry;
        uint hookThreadId;
        int swallowUp; // key whose repeats and key-up we keep eating after a match
        volatile bool directCapture, directHistory; // read by the hook thread: a direct hotkey must not be swallowed

        public GlobalHotkeys()
        {
            window = new HwndSource(new HwndSourceParameters(WindowName) { ParentWindow = Native.HWND_MESSAGE, WindowStyle = 0 });
            window.AddHook(WndProc);
            uint mods = Native.MOD_WIN | Native.MOD_SHIFT | Native.MOD_NOREPEAT;
            if (!Native.RegisterHotKey(window.Handle, IdCapture, mods, VkCaptureProxy)) Log.Info("Could not register capture proxy hotkey");
            if (!Native.RegisterHotKey(window.Handle, IdHistory, mods, VkHistoryProxy)) Log.Info("Could not register history proxy hotkey");
            RegisterDirect();
            Log.Info($"Hotkeys: Win+V {(directHistory ? "direct" : "via keyboard hook (not over admin windows)")}, Win+Shift+S {(directCapture ? "direct" : "via keyboard hook (not over admin windows)")}");
            retry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            retry.Tick += (s, e) => RegisterDirect();
            if (!directCapture || !directHistory) retry.Start();

            proc = OnKey;
            var ready = new ManualResetEventSlim();
            // The hook lives on its own thread so a busy UI thread never stalls typing system-wide.
            hookThread = new Thread(() =>
            {
                hookThreadId = Native.GetCurrentThreadId();
                IntPtr hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
                if (hook == IntPtr.Zero) Log.Info("Keyboard hook failed: " + Marshal.GetLastWin32Error());
                ready.Set();
                while (Native.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    if (msg.message == WM_TAP) Tap((byte)msg.wParam, msg.lParam != IntPtr.Zero);
                }
                if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
            })
            { IsBackground = true, Name = "Stash keyboard hook" };
            hookThread.Start();
            ready.Wait(2000);
        }

        void RegisterDirect()
        {
            if (!directHistory && Native.RegisterHotKey(window.Handle, IdHistoryDirect, Native.MOD_WIN | Native.MOD_NOREPEAT, 'V'))
            {
                directHistory = true;
                if (retry != null) Log.Info("Win+V is now registered directly");
            }
            if (!directCapture && Native.RegisterHotKey(window.Handle, IdCaptureDirect, Native.MOD_WIN | Native.MOD_SHIFT | Native.MOD_NOREPEAT, 'S'))
            {
                directCapture = true;
                if (retry != null) Log.Info("Win+Shift+S is now registered directly");
            }
            if (directCapture && directHistory) retry?.Stop();
        }

        /// <summary>Asks an already running Stash to open its history. Returns false when none is running.</summary>
        public static bool ShowRunningInstance()
        {
            IntPtr hwnd = Native.FindWindowEx(Native.HWND_MESSAGE, IntPtr.Zero, null, WindowName);
            if (hwnd == IntPtr.Zero) return false;
            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            Native.AllowSetForegroundWindow(pid); // we were just launched by the user, so we may pass on foreground rights
            return Native.PostMessage(hwnd, WM_SHOW_HISTORY, IntPtr.Zero, IntPtr.Zero);
        }

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Native.WM_HOTKEY || msg == WM_SHOW_HISTORY)
            {
                handled = true;
                int id = msg == WM_SHOW_HISTORY ? IdHistory : wParam.ToInt32();
                try
                {
                    if (id == IdCapture || id == IdCaptureDirect) CaptureRequested?.Invoke();
                    else if (id == IdHistory || id == IdHistoryDirect) HistoryRequested?.Invoke();
                }
                catch (Exception ex) { Log.Error(ex, "hotkey handler"); }
            }
            return IntPtr.Zero;
        }

        IntPtr OnKey(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                var k = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
                int vk = (int)k.vkCode;
                int m = wParam.ToInt32();
                bool down = m == Native.WM_KEYDOWN || m == Native.WM_SYSKEYDOWN;

                if (vk == swallowUp)
                {
                    if (!down) swallowUp = 0;
                    return (IntPtr)1;
                }

                if (down && (vk == 'S' || vk == 'V'))
                {
                    bool win = Native.IsKeyDown(Native.VK_LWIN) || Native.IsKeyDown(Native.VK_RWIN);
                    bool shift = Native.IsKeyDown(Native.VK_SHIFT);
                    bool ctrl = Native.IsKeyDown(Native.VK_CONTROL);
                    bool alt = Native.IsKeyDown(Native.VK_MENU);
                    byte proxy = 0;
                    bool addShift = false;
                    // A directly registered combo must reach Windows' hotkey handling, so leave it alone.
                    if (vk == 'S' && win && shift && !ctrl && !alt && !directCapture) proxy = VkCaptureProxy;
                    else if (vk == 'V' && win && !shift && !ctrl && !alt && !directHistory) { proxy = VkHistoryProxy; addShift = true; }

                    if (proxy != 0)
                    {
                        swallowUp = vk;
                        // Inject after the hook returns rather than from inside it.
                        Native.PostThreadMessage(hookThreadId, WM_TAP, (IntPtr)proxy, (IntPtr)(addShift ? 1 : 0));
                        return (IntPtr)1;
                    }
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        static void Tap(byte vk, bool addShift)
        {
            if (addShift) Native.keybd_event((byte)Native.VK_SHIFT, 0, 0, UIntPtr.Zero);
            Native.keybd_event(vk, 0, 0, UIntPtr.Zero);
            Native.keybd_event(vk, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
            if (addShift) Native.keybd_event((byte)Native.VK_SHIFT, 0, Native.KEYEVENTF_KEYUP, UIntPtr.Zero);
        }

        public void Dispose()
        {
            retry.Stop();
            Native.PostThreadMessage(hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            Native.UnregisterHotKey(window.Handle, IdCapture);
            Native.UnregisterHotKey(window.Handle, IdHistory);
            if (directCapture) Native.UnregisterHotKey(window.Handle, IdCaptureDirect);
            if (directHistory) Native.UnregisterHotKey(window.Handle, IdHistoryDirect);
            window.Dispose();
        }
    }
}
