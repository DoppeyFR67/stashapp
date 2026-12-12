using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        var assembly = Assembly.LoadFrom(Path.GetFullPath(args[0]));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("/StashClipboard;component/Theme.xaml", UriKind.Relative) });
        // Warm resources/constructors before measuring equivalent synthetic displays.
        var warm = Overlay(assembly, 32, 32);
        warm.Close();
        Collect();
        var before = Sample();
        var windows = new[] { Overlay(assembly, 2560, 1440), Overlay(assembly, 3840, 2160) };
        Collect();
        var open = Sample();
        foreach (var window in windows) window.Close();
        // Keep closed windows reachable, as pending dispatcher callbacks can do.
        Collect();
        var closed = Sample();
        GC.KeepAlive(windows);
        Console.WriteLine(JsonSerializer.Serialize(new { assembly = assembly.Location, before, open, closed }));
        app.Shutdown();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Window Overlay(Assembly assembly, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        // Touch every page so working-set figures include the full allocation.
        for (int i = 0; i < pixels.Length; i += 4096) pixels[i] = 123;
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
        bitmap.Freeze();
        var monitorType = assembly.GetType("Stash.Capture.ScreenMonitor", true);
        var monitor = Activator.CreateInstance(monitorType);
        monitorType.GetField("Bounds").SetValue(monitor, new Int32Rect(0, 0, width, height));
        var session = Activator.CreateInstance(assembly.GetType("Stash.Capture.CaptureSession", true));
        var constructor = assembly.GetType("Stash.Capture.OverlayWindow", true).GetConstructors().Single();
        object[] parameters = constructor.GetParameters().Length == 4
            ? new[] { session, monitor, bitmap, pixels }
            : new[] { session, monitor, bitmap };
        return (Window)constructor.Invoke(parameters);
    }

    static void Collect() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
    static object Sample()
    {
        using var process = Process.GetCurrentProcess();
        return new { privateBytes = process.PrivateMemorySize64, workingSetBytes = process.WorkingSet64, managedBytes = GC.GetTotalMemory(false) };
    }
}
