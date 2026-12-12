extern alias app;

using System;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

internal static class UiChecks
{
    public static void Run()
    {
        // Use a plain Application: WPF queues App.OnStartup even without Run.
        // Load production resources without launching the app or touching its data.
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("/StashClipboard;component/Theme.xaml", UriKind.Relative) });
        var store = (app::Stash.Clipboard.HistoryStore)Activator.CreateInstance(typeof(app::Stash.Clipboard.HistoryStore), true);
        store.Items.Add(new app::Stash.Clipboard.ClipItem { Text = "alpha synthetic", SourceApp = "Editor", Pinned = true });
        store.Items.Add(new app::Stash.Clipboard.ClipItem { Text = "beta synthetic", SourceApp = "Browser" });
        var window = new app::Stash.HistoryWindow(store);
        var search = (TextBox)window.FindName("Search");
        var list = (ListBox)window.FindName("List");
        var tabs = (StackPanel)window.FindName("Tabs");
        var empty = (StackPanel)window.FindName("Empty");
        Check(list.ItemsSource == null, "Hidden window retains item visuals");
        list.ItemsSource = (System.Collections.IEnumerable)typeof(app::Stash.HistoryWindow).GetField("view", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(window);
        window.Measure(new Size(384, 560));
        window.Arrange(new Rect(0, 0, 384, 560));
        window.UpdateLayout();
        Check(list.Items.Count == 2, "Initial items");
        search.Text = "  BETA  ";
        Check(list.Items.Count == 1 && ReferenceEquals(list.SelectedItem, store.Items[1]), "Trimmed case-insensitive search/selection");
        search.Text = "editor";
        Check(list.Items.Count == 1 && ReferenceEquals(list.Items[0], store.Items[0]), "Source app search");
        search.Text = "absent";
        Check(list.Items.Count == 0 && empty.Visibility == Visibility.Visible, "Empty search state");
        search.Text = "";
        ((RadioButton)tabs.Children[1]).IsChecked = true;
        Check(list.Items.Count == 1 && ReferenceEquals(list.Items[0], store.Items[0]), "Pinned filter");
        ((RadioButton)tabs.Children[0]).IsChecked = true;
        Check(list.Items.Count == 2 && empty.Visibility == Visibility.Collapsed, "Clear filters");
        window.ShowActivated = false;
        window.Left = -32000;
        window.Top = -32000;
        window.Show();
        window.Hide();
        Check(list.ItemsSource == null && list.Items.Count == 0, "Hidden window retained bound rows");
        store.Items.Add(new app::Stash.Clipboard.ClipItem { Text = "background copy" });
        Check(list.Items.Count == 0, "Background copy rebuilt hidden rows");
        window.Close();
        ScreenshotChecks.Run();
        PointerStickChecks.Run();
        application.Shutdown();
        Console.WriteLine("PASS: built WPF resources, layout, search, selection, pinned filter, and empty states (no live clipboard access).");
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("UI: " + message);
    }
}
