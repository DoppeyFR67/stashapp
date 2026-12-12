using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Stash.Capture;
using Stash.Clipboard;

namespace Stash
{
    public partial class HistoryWindow : Window
    {
        readonly HistoryStore store;
        readonly ListCollectionView view;
        readonly DispatcherTimer clearDisarm;
        string filter = "All";
        string query = "";
        IntPtr pasteTarget;
        IntPtr hwnd;
        bool clearArmed;

        public HistoryWindow(HistoryStore store)
        {
            InitializeComponent();
            this.store = store;
            view = new ListCollectionView(store.Items) { Filter = Matches };
            store.Items.CollectionChanged += (s, e) => { if (IsVisible) UpdateCount(); };
            clearDisarm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            clearDisarm.Tick += (s, e) => DisarmClear();

            SourceInitialized += (s, e) =>
            {
                hwnd = new WindowInteropHelper(this).Handle;
                if (!Backdrop.Apply(this)) RootGrid.Background = new SolidColorBrush(Color.FromRgb(0x24, 0x24, 0x24));
            };
            Deactivated += (s, e) => Hide();
            IsVisibleChanged += (s, e) => { if (!IsVisible) List.ItemsSource = null; };
            PreviewKeyDown += OnKey;
        }

        public void Toggle(IntPtr target)
        {
            if (IsVisible)
            {
                Hide();
                return;
            }
            pasteTarget = target;
            ShowFlyout();
        }

        void ShowFlyout()
        {
            List.ItemsSource = view;
            Search.Text = "";
            ((RadioButton)Tabs.Children[0]).IsChecked = true;
            foreach (var item in store.Items) item.RefreshTime();
            view.Refresh();
            UpdateCount();
            DisarmClear();
            List.SelectedIndex = view.IsEmpty ? -1 : 0;
            if (List.SelectedItem != null) List.ScrollIntoView(List.SelectedItem);

            new WindowInteropHelper(this).EnsureHandle();
            Place();
            Body.Opacity = 0;
            Show();
            Place(); // again now that the window has the target monitor's DPI
            Activate();
            Native.SetForegroundWindow(hwnd);
            Search.Focus();
            Keyboard.Focus(Search);

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            Body.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
            Slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        }

        // Open next to the text caret when the app exposes one (like Win+V does), otherwise by the mouse.
        void Place()
        {
            if (hwnd == IntPtr.Zero) return;
            bool caret = TryGetCaret(out var anchor, out int caretHeight);
            if (!caret) Native.GetCursorPos(out anchor);
            var mon = ScreenMonitor.FromPoint(anchor.X, anchor.Y);
            double s = mon.Scale;
            int w = (int)Math.Round(Width * s), h = (int)Math.Round(Height * s), margin = (int)(10 * s);
            int x = caret ? anchor.X - (int)(18 * s) : anchor.X - w / 2;
            int y = caret ? anchor.Y + caretHeight + (int)(6 * s) : anchor.Y + (int)(14 * s);
            var wa = mon.WorkArea;
            if (y + h > wa.Y + wa.Height - margin) y = anchor.Y - h - (int)(10 * s);
            x = Math.Clamp(x, wa.X + margin, Math.Max(wa.X + margin, wa.X + wa.Width - w - margin));
            y = Math.Clamp(y, wa.Y + margin, Math.Max(wa.Y + margin, wa.Y + wa.Height - h - margin));
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        bool TryGetCaret(out Native.POINT p, out int height)
        {
            p = default;
            height = 0;
            if (pasteTarget == IntPtr.Zero) return false;
            uint thread = Native.GetWindowThreadProcessId(pasteTarget, out _);
            var info = new Native.GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.GUITHREADINFO>() };
            if (!Native.GetGUIThreadInfo(thread, ref info) || info.hwndCaret == IntPtr.Zero) return false;
            if (info.rcCaret.Height <= 0 && info.rcCaret.Width <= 0) return false;
            p = new Native.POINT { X = info.rcCaret.Left, Y = info.rcCaret.Top };
            if (!Native.ClientToScreen(info.hwndCaret, ref p)) return false;
            height = info.rcCaret.Height;
            return p.X != 0 || p.Y != 0;
        }

        bool Matches(object o)
        {
            var item = (ClipItem)o;
            bool kind = filter switch
            {
                "Pinned" => item.Pinned,
                "Text" => item.Kind == ClipKind.Text,
                "Images" => item.HasThumbnail,
                "Files" => item.Kind == ClipKind.Files,
                _ => true,
            };
            if (!kind) return false;
            return item.MatchesSearch(query);
        }

        void UpdateCount()
        {
            int n = store.Items.Count;
            if (!clearArmed) CountText.Text = n == 0 ? "" : n == 1 ? "1 item" : $"{n} items";
            bool empty = view.IsEmpty;
            Empty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            if (empty)
            {
                bool searching = Search.Text.Trim().Length > 0 || filter != "All";
                EmptyGlyph.Text = searching ? "" : "";
                EmptyTitle.Text = searching ? "No matches" : "Nothing here yet";
                EmptySub.Text = searching ? "Try a different search or filter." : "Copy something and it'll show up here.";
            }
        }

        void RefreshView()
        {
            var keep = List.SelectedItem;
            view.Refresh();
            if (keep != null && view.Contains(keep)) List.SelectedItem = keep;
            else List.SelectedIndex = view.IsEmpty ? -1 : 0;
            if (List.SelectedItem != null) List.ScrollIntoView(List.SelectedItem);
            UpdateCount();
        }

        void Search_TextChanged(object sender, TextChangedEventArgs e)
        {
            query = Search.Text.Trim();
            Placeholder.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (view == null) return;
            view.Refresh();
            List.SelectedIndex = view.IsEmpty ? -1 : 0;
            if (List.SelectedItem != null) List.ScrollIntoView(List.SelectedItem);
            UpdateCount();
        }

        void Tab_Checked(object sender, RoutedEventArgs e)
        {
            filter = (string)((FrameworkElement)sender).Tag;
            if (view != null) RefreshView();
        }

        void OnKey(object sender, KeyEventArgs e)
        {
            var mods = Keyboard.Modifiers;
            switch (e.Key)
            {
                case Key.Down: Move(1); e.Handled = true; break;
                case Key.Up: Move(-1); e.Handled = true; break;
                case Key.PageDown: Move(5); e.Handled = true; break;
                case Key.PageUp: Move(-5); e.Handled = true; break;
                case Key.Enter:
                    Paste(List.SelectedItem as ClipItem, (mods & ModifierKeys.Shift) != 0);
                    e.Handled = true;
                    break;
                case Key.Escape:
                    if (Search.Text.Length > 0) Search.Text = "";
                    else Hide();
                    e.Handled = true;
                    break;
                case Key.Delete when Search.Text.Length == 0 || mods == ModifierKeys.Control:
                    if (List.SelectedItem is ClipItem del) Remove(del);
                    e.Handled = true;
                    break;
                case Key.P when mods == ModifierKeys.Control:
                    if (List.SelectedItem is ClipItem pin) TogglePin(pin);
                    e.Handled = true;
                    break;
                case Key.Tab:
                    CycleTab((mods & ModifierKeys.Shift) != 0 ? -1 : 1);
                    e.Handled = true;
                    break;
                case >= Key.D1 and <= Key.D9 when mods == ModifierKeys.Control:
                    int index = e.Key - Key.D1;
                    if (index < List.Items.Count) Paste(List.Items[index] as ClipItem, false);
                    e.Handled = true;
                    break;
            }
        }

        void Move(int delta)
        {
            if (List.Items.Count == 0) return;
            List.SelectedIndex = Math.Clamp(List.SelectedIndex + delta, 0, List.Items.Count - 1);
            List.ScrollIntoView(List.SelectedItem);
        }

        void CycleTab(int dir)
        {
            var tabs = Tabs.Children.OfType<RadioButton>().ToList();
            int i = tabs.FindIndex(t => t.IsChecked == true);
            tabs[(i + dir + tabs.Count) % tabs.Count].IsChecked = true;
        }

        void Item_Click(object sender, MouseButtonEventArgs e)
        {
            if (((FrameworkElement)sender).DataContext is ClipItem item) Paste(item, false);
        }

        void Pin_Click(object sender, RoutedEventArgs e)
        {
            if (((FrameworkElement)sender).DataContext is ClipItem item) TogglePin(item);
            e.Handled = true;
        }

        void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (((FrameworkElement)sender).DataContext is ClipItem item) Remove(item);
            e.Handled = true;
        }

        void TogglePin(ClipItem item)
        {
            store.TogglePin(item);
            if (filter == "Pinned") RefreshView();
        }

        void Remove(ClipItem item)
        {
            int index = List.SelectedIndex;
            store.Remove(item);
            if (List.Items.Count > 0) List.SelectedIndex = Math.Min(Math.Max(0, index), List.Items.Count - 1);
            UpdateCount();
        }

        void Clear_Click(object sender, RoutedEventArgs e)
        {
            if (!clearArmed)
            {
                clearArmed = true;
                ClearButton.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x63));
                CountText.Text = "Click again to clear";
                clearDisarm.Start();
                return;
            }
            DisarmClear();
            store.ClearUnpinned();
            RefreshView();
        }

        void DisarmClear()
        {
            clearDisarm.Stop();
            clearArmed = false;
            ClearButton.ClearValue(ForegroundProperty);
            UpdateCount();
        }

        void Capture_Click(object sender, RoutedEventArgs e)
        {
            Hide();
            Dispatcher.BeginInvoke(new Action(CaptureSession.Toggle), DispatcherPriority.Background);
        }

        async void Paste(ClipItem item, bool plainText)
        {
            if (item == null) return;
            var target = pasteTarget;
            Hide();
            ClipboardWriter.Write(item, plainText);
            if (target == IntPtr.Zero || !Native.IsWindow(target))
            {
                Toast.Show("Copied to clipboard", item.ShortLabel, item.HasThumbnail ? item.Thumbnail : null);
                return;
            }
            await InputSim.WaitForModifiersReleased(800);
            Native.SetForegroundWindow(target);
            await Task.Delay(45);
            InputSim.CtrlV();
        }
    }
}
