// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using WindowsCM.Core.Actions;
using WindowsCM.Core.Diagnostics;
using WindowsCM.Core.History;
using WindowsCM.Core.Popup;
using WindowsCM.Core.Previews;
using WindowsCM.Core.Settings;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

using Key = System.Windows.Input.Key;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using MouseWheelEventArgs = System.Windows.Input.MouseWheelEventArgs;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using Separator = System.Windows.Controls.Separator;
using MessageBox = System.Windows.MessageBox;

namespace WindowsCM.App;

public partial class CompactPopupWindow : Window
{
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private static readonly System.Windows.Media.Brush IncognitoFallbackBrush = FreezeBrush(0x7C, 0x3A, 0xED);
    private static readonly System.Windows.Media.Brush IncognitoFallbackBorderBrush = FreezeBrush(0x93, 0x33, 0xEA);

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly PopupViewModel _model;
    private readonly App _app;
    private bool _isActivating;
    private long _lastHideTimestamp;
    private readonly System.Windows.Threading.DispatcherTimer _searchTimer;
    private readonly SmoothWheelScroller _scroller;
    private int _opens;
    private DialogOrientation? _appliedOrientation;
    private ResourceDictionary? _appliedThemeDict;
    private ObservableCollection<ClipboardItem> _boundItems = [];
    private ScrollViewer? _cachedScrollViewer;
    private long _lastRelativeTimeTick;
    // Card width + right margin (CompactHorizontalCardItemStyle).
    private const double HorizontalCardPitch = 208;

    public CompactPopupWindow(PopupViewModel model, App app)
    {
        _model = model;
        _app = app;
        InitializeComponent();
        ItemsList.ItemsSource = _boundItems;
        // File facts, thumbnails and favicons land from background work:
        // only the cards they belong to are updated.
        _ = new CardRefreshQueue(this, ItemsList);
        _scroller = new SmoothWheelScroller(ItemsList,
            () => _app.Settings.Dialog.CompactOrientation == DialogOrientation.Horizontal,
            () => HorizontalCardPitch);
        // Each keystroke reloaded the history and rebuilt every visible card:
        // the search applies once typing pauses, and before any key that
        // acts on the list, so Enter never picks from a stale list.
        _searchTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Input, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(120),
        };
        _searchTimer.Tick += (_, _) => ApplyPendingSearch();
    }

    // The cards whose item matches re-read their converters (used by the
    // background-result queue and the perf harness).
    internal int RefreshRealizedCards(Func<ClipboardItem, bool> affected) =>
        CardRefreshQueue.RefreshRealized(ItemsList, affected);

    public bool WasRecentlyHidden => Environment.TickCount64 - _lastHideTimestamp < 350;

    public void ShowAtCursor(bool incognito)
    {
        var activity = UiActivity.Shared;
        using var stage = activity.Enter("compact.show");
        var timeline = new PhaseTimeline();
        EndWarmUp();
        var orientationChanged = false;
        using (timeline.Measure("orientation", activity))
        {
            orientationChanged = ApplyLayoutOrientation(_app.Settings.Dialog.CompactOrientation);
        }
        using (timeline.Measure("model", activity))
        {
            if (!_app.Settings.Behavior.RememberSearch && !string.IsNullOrEmpty(_model.SearchText))
            {
                _model.SetSearch("");
            }
            _model.Show(incognito);
        }
        var itemsChanged = false;
        using (timeline.Measure("view", activity))
        {
            if (SearchBox.Text != _model.SearchText)
            {
                SearchBox.Text = _model.SearchText;
            }
            UpdateSearchVisuals();
            itemsChanged = RefreshViewCore();
        }
        using (timeline.Measure("place", activity))
        {
            PlaceNearCursor();
            ResetScrollToInitial();
        }
        using (timeline.Measure("layout", activity))
        {
            if (!_warmedUp || orientationChanged || itemsChanged || !IsRecentAtStart())
            {
                UpdateLayout();
            }
        }
        using (timeline.Measure("show", activity))
        {
            Show();
        }
        using (timeline.Measure("focus", activity))
        {
            var handle = new WindowInteropHelper(this).EnsureHandle();
            SetForegroundWindow(handle);
            Activate();
            SearchBox.Focus();
            if (!string.IsNullOrEmpty(SearchBox.Text))
            {
                SearchBox.SelectAll();
            }

            if (ItemsList.Items.Count > 0 && ItemsList.SelectedIndex < 0)
            {
                ItemsList.SelectedIndex = _model.SelectedIndex >= 0 ? _model.SelectedIndex : 0;
            }
        }
        var nowTick = Environment.TickCount64;
        var staleTimes = !itemsChanged && _lastRelativeTimeTick != 0 && nowTick - _lastRelativeTimeTick >= 60_000;
        _lastRelativeTimeTick = nowTick;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (IsVisible && staleTimes)
            {
                CardRefreshQueue.RefreshRealized(ItemsList, _ => true);
            }
            _app.EnsureLinkPreviewsForRecentItems();
        });
        _app.ReportPopupOpen("compact", ++_opens, timeline, _warmedUp);
    }

    // Startup warm-up (App, once the tray is up and the UI is idle): the
    // first open paid for template and font loading, JIT, the first render
    // and the search box's first focus — ~0.4-0.6 s after every reboot, on
    // the first Ctrl+Shift+V. Here the window is shown off-screen and fully
    // transparent, never activated (ShowActivated is False and focus is only
    // logical), with one sample card of each kind, then populated with the
    // real history so the first open realizes zero new cards.
    private bool _warmingUp;
    private bool _warmedUp;
    private (double Left, double Top, double Opacity)? _beforeWarmUp;

    internal bool IsWarmedUp => _warmedUp;

    internal async Task WarmUpAsync()
    {
        if (_warmedUp || _warmingUp || IsVisible)
        {
            return;
        }
        _warmingUp = true;
        try
        {
            using (UiActivity.Shared.Enter("compact.warm-up"))
            {
                _beforeWarmUp = (Left, Top, Opacity);
                Opacity = 0;
                Left = -32000;
                Top = -32000;
                ApplyLayoutOrientation(_app.Settings.Dialog.CompactOrientation);
                ItemsList.ItemsSource = WarmUpSamples();
                Show();
                UpdateLayout();
                FocusManager.SetFocusedElement(this, SearchBox);
            }
            // Loaded handlers, the first render pass and the deferred work
            // of a new window run here, between the warm-up steps.
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            if (_warmingUp)
            {
                using (UiActivity.Shared.Enter("compact.warm-up.real"))
                {
                    // Warm WinForms.Screen static metadata off the user's click path.
                    _ = System.Windows.Forms.Screen.PrimaryScreen;
                    SyncItemsFromHistory(_model.VisibleItems);
                    ApplyScrollbarPosition();
                    ResetScrollToInitial();
                    UpdateLayout();
                }
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }
        finally
        {
            if (_warmingUp)
            {
                // Not claimed by a real open meanwhile.
                base.Hide();
                RestoreAfterWarmUp();
            }
            _warmingUp = false;
            _warmedUp = true;
            _lastRelativeTimeTick = Environment.TickCount64;
        }
    }

    internal void SyncHiddenFromStore(IReadOnlyList<ClipboardItem> orderedPersistent)
    {
        if (IsVisible || _warmingUp || !_warmedUp || _app.IsIncognito || !string.IsNullOrEmpty(_model.SearchText)
            || _model.PinsOnly || _model.TypeFilter.HasValue || !string.IsNullOrEmpty(_model.TagFilter))
        {
            return;
        }
        SyncItemsFromHistory(orderedPersistent);
    }

    private void SyncItemsFromHistory(IReadOnlyList<ClipboardItem> ordered)
    {
        var orderedForPopup = ItemOrderingPolicy.OrderItems(ordered, IsRecentAtStart());
        ObservableListSync.Sync(ItemsList, ref _boundItems, orderedForPopup);
    }

    private bool IsRecentAtStart()
    {
        var orientation = _app.Settings.Dialog.CompactOrientation;
        return orientation == DialogOrientation.Vertical
            ? _app.Settings.Dialog.CompactVerticalOrder == VerticalItemOrder.RecentOnTop
            : _app.Settings.Dialog.CompactHorizontalOrder == HorizontalItemOrder.RecentOnLeft;
    }

    // A real open during the warm-up takes the window over as it is.
    private void EndWarmUp()
    {
        if (!_warmingUp)
        {
            return;
        }
        _warmingUp = false;
        RestoreAfterWarmUp();
    }

    private void RestoreAfterWarmUp()
    {
        if (_beforeWarmUp is { } before)
        {
            Left = before.Left;
            Top = before.Top;
            Opacity = before.Opacity;
            _beforeWarmUp = null;
        }
    }

    internal static ClipboardItem[] WarmUpSamples()
    {
        var now = DateTime.UtcNow;
        var missingImage = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WindowsCM-warm-up-missing.png");
        var code = "public sealed class Sample\n{\n    private int _value = 42; // C#\n}\n";
        return
        [
            new(ItemKind.Text, "Warm-up", true, null, now, null, null, -1),
            new(ItemKind.Code, code, false, null, now, null, null, -2),
            new(ItemKind.Image, missingImage, false, null, now, null, null, -3),
            new(ItemKind.Link, "https://localhost/", false, null, now,
                ItemMetadataJson.EncodeLink("Warm-up", "Warm-up", null), null, -4),
            new(ItemKind.File, Environment.ProcessPath ?? missingImage, false, null, now, null, null, -5),
            new(ItemKind.File, System.IO.Path.ChangeExtension(missingImage, ".mp3"), false, null, now, null, null, -6),
            new(ItemKind.Character, "\U0001F600", false, null, now, null, null, -7),
            new(ItemKind.Color, "#0078D4", false, null, now, null, null, -8),
        ];
    }

    public bool ApplyLayoutOrientation(DialogOrientation orientation)
    {
        if (_appliedOrientation == orientation)
        {
            return false;
        }
        _appliedOrientation = orientation;
        _cachedScrollViewer = null;

        if (orientation == DialogOrientation.Horizontal)
        {
            Width = 540;
            Height = 240;

            if (TryFindResource("CompactHorizontalItemsPanelTemplate") is ItemsPanelTemplate hPanel)
            {
                ItemsList.ItemsPanel = hPanel;
            }
            if (TryFindResource("CompactHorizontalCardItemStyle") is Style hStyle)
            {
                ItemsList.ItemContainerStyle = hStyle;
            }
            ScrollViewer.SetHorizontalScrollBarVisibility(ItemsList, ScrollBarVisibility.Auto);
            ScrollViewer.SetVerticalScrollBarVisibility(ItemsList, ScrollBarVisibility.Disabled);
        }
        else
        {
            Width = 320;
            Height = 480;

            if (TryFindResource("CompactVerticalItemsPanelTemplate") is ItemsPanelTemplate vPanel)
            {
                ItemsList.ItemsPanel = vPanel;
            }
            if (TryFindResource("CompactVerticalCardItemStyle") is Style vStyle)
            {
                ItemsList.ItemContainerStyle = vStyle;
            }
            ScrollViewer.SetHorizontalScrollBarVisibility(ItemsList, ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(ItemsList, ScrollBarVisibility.Auto);
        }

        ApplyScrollbarPosition();
        return true;
    }

    public void ApplyScrollbarPosition()
    {
        var root = (DependencyObject?)_cachedScrollViewer ?? ItemsList;
        ScrollbarPositionHelper.ApplyPositions(
            root,
            _app.Settings.Dialog.VerticalScrollbarPosition,
            _app.Settings.Dialog.HorizontalScrollbarPosition);
    }

    public new void Hide()
    {
        if (_searchTimer.IsEnabled)
        {
            _searchTimer.Stop();
            // Kept for RememberSearch; otherwise forgotten just below, and
            // applying it first would only reload the history twice.
            if (_app.Settings.Behavior.RememberSearch)
            {
                ApplyPendingSearch();
            }
        }
        EndWarmUp();
        _isActivating = false;
        _lastHideTimestamp = Environment.TickCount64;
        ResetScrollToInitial();
        base.Hide();
        // Only when there is a search to forget: SetSearch reloads the whole
        // history, and a paste hides both popups on its way to the target.
        if (!_app.Settings.Behavior.RememberSearch && !string.IsNullOrEmpty(_model.SearchText))
        {
            _model.SetSearch("");
        }
        if (!_app.Settings.Behavior.RememberSearch && SearchBox.Text.Length > 0)
        {
            SearchBox.Text = "";
        }
    }

    // Built once for the app's lifetime: Alt+F4 (or any WM_CLOSE) only hides
    // it. A closed window can never be shown again, so every later hotkey
    // threw ("Cannot ... after a Window has closed") until the burst limit
    // ended the app.
    private bool _closingForExit;

    internal void CloseForExit()
    {
        _closingForExit = true;
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_closingForExit)
        {
            e.Cancel = true;
            // Also reached while the app shuts down (WPF closes every window
            // first, ignoring Cancel): nothing may throw here, or the exit
            // cleanup (settings save, tray icon, database) is skipped.
            try
            {
                Hide();
            }
            catch (Exception ex)
            {
                _app.LogError("popup-close", ex);
            }
        }
        base.OnClosing(e);
    }

    public void ResetScrollToInitial()
    {
        _scroller.Stop();
        var scrollViewer = _cachedScrollViewer ??= FindVisualChild<ScrollViewer>(ItemsList);
        if (scrollViewer != null)
        {
            var orientation = _app.Settings.Dialog.CompactOrientation;
            var recentAtStart = IsRecentAtStart();

            if (recentAtStart)
            {
                if (scrollViewer.HorizontalOffset != 0) scrollViewer.ScrollToHorizontalOffset(0);
                if (scrollViewer.VerticalOffset != 0) scrollViewer.ScrollToVerticalOffset(0);
            }
            else
            {
                if (orientation == DialogOrientation.Horizontal)
                {
                    scrollViewer.ScrollToRightEnd();
                }
                else
                {
                    scrollViewer.ScrollToBottom();
                }
            }
        }
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) return typed;
            var found = FindVisualChild<T>(child);
            if (found != null) return found;
        }
        return null;
    }

    public void RefreshView() => RefreshViewCore();

    private bool RefreshViewCore()
    {
        _model.SetItemOrdering(IsRecentAtStart());

        var changed = ObservableListSync.Sync(ItemsList, ref _boundItems, _model.VisibleItems);
        if (ItemsList.Items.Count > 0 && ItemsList.SelectedIndex < 0)
        {
            ItemsList.SelectedIndex = _model.SelectedIndex >= 0 ? _model.SelectedIndex : 0;
        }
        if (_model.SelectedItem is not null && changed)
        {
            ItemsList.ScrollIntoView(_model.SelectedItem);
        }
        UpdateIncognitoIndicator();
        ApplyScrollbarPosition();
        return changed;
    }

    private void PlaceNearCursor()
    {
        GetCursorPos(out var cursor);
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var transform = HwndSource.FromHwnd(handle)?.CompositionTarget?.TransformFromDevice
            ?? PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice
            ?? Matrix.Identity;
        var (dx, dy) = (transform.M11, transform.M22);

        var cursorDips = (X: cursor.X * dx, Y: cursor.Y * dy);
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(cursor.X, cursor.Y))
                     ?? System.Windows.Forms.Screen.PrimaryScreen;

        if (screen is null)
        {
            Left = cursorDips.X;
            Top = cursorDips.Y;
            return;
        }

        var areaDips = new WorkArea(
            screen.WorkingArea.Left * dx,
            screen.WorkingArea.Top * dy,
            screen.WorkingArea.Right * dx,
            screen.WorkingArea.Bottom * dy);

        var (left, top, width, height) = PopupPlacement.PlaceCompactPopup(
            _app.Settings.Dialog.CompactOrientation,
            cursorDips.X,
            cursorDips.Y,
            areaDips);

        Left = left;
        Top = top;
        Width = width;
        Height = height;
    }

    private ColorScheme _currentScheme = ColorScheme.Dark;
    public ColorScheme CurrentScheme => _currentScheme;

    public void ApplyTheme(ColorScheme scheme, ResourceDictionary? sharedDict = null)
    {
        var themeDict = sharedDict ?? PopupThemeBrushes.CreateThemeDictionary(scheme, _app.Settings.ItemColors);
        if (_currentScheme == scheme && ReferenceEquals(_appliedThemeDict, themeDict) && Resources.MergedDictionaries.Count == 1)
        {
            return;
        }
        _currentScheme = scheme;
        _appliedThemeDict = themeDict;
        Resources.MergedDictionaries.Clear();
        Resources.MergedDictionaries.Add(themeDict);
        UpdateIncognitoIndicator();
    }

    public void ApplyTheme(bool isLight) =>
        ApplyTheme(isLight ? ColorScheme.Light : ColorScheme.Dark);


    private void UpdateIncognitoIndicator()
    {
        var isIncognito = _app.IsIncognito;
        if (isIncognito)
        {
            IncognitoButton.Background = TryFindResource("IncognitoActiveButtonBrush") as System.Windows.Media.Brush
                ?? IncognitoFallbackBrush;
            IncognitoButton.Foreground = System.Windows.Media.Brushes.White;
            IncognitoButton.BorderBrush = TryFindResource("IncognitoActiveButtonBorderBrush") as System.Windows.Media.Brush
                ?? IncognitoFallbackBorderBrush;
            IncognitoButton.ToolTip = WindowsCM.Core.Localization.LocalizationManager.Strings.CompactIncognitoTooltipActive;

            if (IncognitoBanner is not null)
            {
                IncognitoBanner.Visibility = Visibility.Visible;
            }
            if (RootBorder is not null && TryFindResource("IncognitoBorderGlowBrush") is System.Windows.Media.Brush glow)
            {
                RootBorder.BorderBrush = glow;
            }
        }
        else
        {
            IncognitoButton.ClearValue(System.Windows.Controls.Button.BackgroundProperty);
            IncognitoButton.ClearValue(System.Windows.Controls.Button.ForegroundProperty);
            IncognitoButton.ClearValue(System.Windows.Controls.Button.BorderBrushProperty);
            IncognitoButton.ToolTip = WindowsCM.Core.Localization.LocalizationManager.Strings.CompactIncognitoTooltipInactive;

            if (IncognitoBanner is not null)
            {
                IncognitoBanner.Visibility = Visibility.Collapsed;
            }
            if (RootBorder is not null && TryFindResource("PopupBorderBrush") is System.Windows.Media.Brush normalBorder)
            {
                RootBorder.BorderBrush = normalBorder;
            }
        }
    }

    private void OnExitIncognitoClicked(object sender, RoutedEventArgs e) =>
        _app.SetIncognito(false);

    private void UpdateSearchVisuals()
    {
        if (SearchPlaceholder is not null)
        {
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        if (ClearSearchButton is not null)
        {
            ClearSearchButton.Visibility = string.IsNullOrEmpty(SearchBox.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsVisible)
        {
            return;
        }
        UpdateSearchVisuals();
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void ApplyPendingSearch()
    {
        _searchTimer.Stop();
        if (_model.SearchText == SearchBox.Text)
        {
            return;
        }
        _model.SetSearch(SearchBox.Text);
        RefreshView();
    }

    private void OnClearSearchClicked(object sender, RoutedEventArgs e)
    {
        _searchTimer.Stop();
        SearchBox.Text = "";
        _model.SetSearch("");
        UpdateSearchVisuals();
        RefreshView();
        SearchBox.Focus();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_warmingUp)
        {
            return;
        }
        RefreshView();
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (!IsVisible || _isActivating)
        {
            return;
        }
        Hide();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsVisible)
        {
            return;
        }

        // With Alt held WPF reports Key.System and the real key in
        // SystemKey: Alt+P/S/C never matched.
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_searchTimer.IsEnabled && PopupWindow.PendingSearchKeys(key))
        {
            ApplyPendingSearch();
        }

        if (key == Key.Escape)
        {
            e.Handled = true;
            Hide();
            return;
        }

        if (key is Key.Enter)
        {
            e.Handled = true;
            ActivateCurrentSelection();
            return;
        }

        if (key == Key.Down)
        {
            e.Handled = true;
            MoveSelection(1);
            return;
        }

        if (key == Key.Up)
        {
            e.Handled = true;
            MoveSelection(-1);
            return;
        }

        if (key == Key.PageDown)
        {
            e.Handled = true;
            MoveSelection(5);
            return;
        }

        if (key == Key.PageUp)
        {
            e.Handled = true;
            MoveSelection(-5);
            return;
        }

        if (key == Key.Delete)
        {
            if (ItemsList.IsKeyboardFocusWithin || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                e.Handled = true;
                DeleteSelected();
                return;
            }
        }

        if (key == Key.P && IsPlainAlt())
        {
            e.Handled = true;
            TogglePinSelected();
            return;
        }

        if (key == Key.S && IsPlainAlt())
        {
            e.Handled = true;
            OnSettingsClicked(this, new RoutedEventArgs());
            return;
        }

        if (key == Key.C && IsPlainAlt())
        {
            e.Handled = true;
            OnClearClicked(this, new RoutedEventArgs());
            return;
        }
    }

    // Alt alone: AltGr arrives as Ctrl+Alt, and typing ś or ć (AltGr+S/C on
    // a Polish layout) in the search box opened Settings or asked to clear
    // the history.
    private static bool IsPlainAlt() =>
        (Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Control)) == ModifierKeys.Alt;

    private void MoveSelection(int delta)
    {
        if (ItemsList.Items.Count == 0) return;
        var current = ItemsList.SelectedIndex;
        var next = Math.Clamp(current + delta, 0, ItemsList.Items.Count - 1);
        if (next != current)
        {
            _scroller.Stop();
            ItemsList.SelectedIndex = next;
            ItemsList.ScrollIntoView(ItemsList.SelectedItem);
        }
    }

    private void OnItemClicked(object sender, MouseButtonEventArgs e)
    {
        if (!IsVisible || _isActivating)
        {
            return;
        }
        var isInteractive = VisualTreeWalk.FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(e.OriginalSource as DependencyObject) is not null;
        var index = RowIndexAt(e.OriginalSource as DependencyObject);
        if (!PopupClickPolicy.ShouldActivate(IsVisible, index, isInteractive))
        {
            return;
        }

        var shiftHeld = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var request = _model.ActivateAt(index!.Value, runDefaultAction: false);
        if (request is not null)
        {
            StartActivation(request, shiftHeld);
        }
    }

    // A pick that fails before the popup hides (item gone, clipboard held
    // by another app) left _isActivating set: the popup then stayed on top,
    // ignored clicks and never hid on focus loss.
    private void StartActivation(ActivationRequest request, bool shiftHeld)
    {
        // Only a paste holds the popup (a copy-only or default-action pick
        // does not), and only the latest one releases it.
        var holds = !shiftHeld && !request.RunDefaultAction;
        if (holds)
        {
            _isActivating = true;
        }
        _ = ActivateThenSettleAsync(request, shiftHeld, holds ? ++_activationToken : 0);
    }

    private async Task ActivateThenSettleAsync(ActivationRequest request, bool shiftHeld, int token)
    {
        try
        {
            await _app.ActivateAsync(request, shiftHeld);
        }
        finally
        {
            if (token != 0 && token == _activationToken)
            {
                _isActivating = false;
            }
        }
    }

    private int _activationToken;

    private void OnItemDoubleClicked(object sender, MouseButtonEventArgs e)
    {
        if (!IsVisible || _isActivating)
        {
            return;
        }
        ActivateCurrentSelection();
    }

    private void ActivateCurrentSelection()
    {
        var shiftHeld = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var index = ItemsList.SelectedIndex;
        if (index < 0 || index >= ItemsList.Items.Count)
        {
            return;
        }

        var request = _model.ActivateAt(index, runDefaultAction: false);
        if (request is not null)
        {
            StartActivation(request, shiftHeld);
        }
    }

    private void OnItemsListPreviewMouseWheel(object sender, MouseWheelEventArgs e) =>
        _scroller.OnPreviewMouseWheel(e);

    // A click (the scrollbar, a card) takes the offset over from the wheel.
    private void OnItemsListPreviewMouseDown(object sender, MouseButtonEventArgs e) =>
        _scroller.Stop();

    private void OnCardPinButtonClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItem item })
        {
            TogglePinItem(item);
            e.Handled = true;
        }
    }

    private void OnCardDeleteButtonClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItem item })
        {
            DeleteItem(item);
            e.Handled = true;
        }
    }

    private void TogglePinSelected()
    {
        if (ItemsList.SelectedItem is ClipboardItem item)
        {
            TogglePinItem(item);
        }
    }

    private void DeleteSelected()
    {
        if (ItemsList.SelectedItem is ClipboardItem item)
        {
            DeleteItem(item);
        }
    }

    private void TogglePinItem(ClipboardItem item)
    {
        _app.Store.SetPinned(item.Id, !item.Pinned);
        _model.Refresh();
        RefreshView();
    }

    private void DeleteItem(ClipboardItem item)
    {
        _app.Store.Delete(item.Id);
        _model.Refresh();
        RefreshView();
    }

    private void OnCardQrButtonClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardItem item })
        {
            _app.ShowQr(item);
            e.Handled = true;
        }
    }

    private void OnReceiveMobileClicked(object sender, RoutedEventArgs e)
    {
        _app.ShowMobileTransfer();
    }

    private void OnCardMenuButtonClicked(object sender, RoutedEventArgs e)
    {

        if (sender is FrameworkElement element && element.DataContext is ClipboardItem item)
        {
            ShowCardContextMenu(item, element);
            e.Handled = true;
        }
    }

    private void OnCardMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is ClipboardItem item)
        {
            e.Handled = true;
            ShowCardContextMenu(item, element);
        }
    }

    private void ShowCardContextMenu(ClipboardItem item, FrameworkElement target)
    {
        var s = WindowsCM.Core.Localization.LocalizationManager.Strings;
        var menu = new ContextMenu();

        var pasteItem = new MenuItem { Header = s.ContextMenuPaste };
        pasteItem.Click += (_, _) =>
        {
            StartActivation(new ActivationRequest(item.Id, false), shiftHeld: false);
        };
        menu.Items.Add(pasteItem);

        var copyItem = new MenuItem { Header = s.ContextMenuCopy };
        copyItem.Click += (_, _) =>
        {
            StartActivation(new ActivationRequest(item.Id, false), shiftHeld: true);
        };
        menu.Items.Add(copyItem);

        var pinItem = new MenuItem { Header = item.Pinned ? s.ContextMenuUnpin : s.ContextMenuPin };
        pinItem.Click += (_, _) =>
        {
            TogglePinItem(item);
        };
        menu.Items.Add(pinItem);

        menu.Items.Add(new Separator());

        var applicable = _app.Executor.Applicable(_app.Actions, item);
        var commandActions = applicable.Where(a => a is not QrCodeAction && a.Id != BuiltinActions.QrCode && a is not ColorAction).ToList();
        var colorActions = applicable.OfType<ColorAction>().ToList();

        if (commandActions.Count > 0)
        {
            foreach (var action in commandActions)
            {
                var captured = action;
                var localized = BuiltinActions.GetLocalizedName(captured.Id, captured.Name);
                var actionEntry = new MenuItem { Header = localized };
                actionEntry.Click += (_, _) => _ = _app.RunActionAsync(captured, item);
                menu.Items.Add(actionEntry);
            }
        }

        if (colorActions.Count > 0)
        {
            var convertMenu = new MenuItem { Header = s.ContextMenuConvert };
            foreach (var colorAct in colorActions)
            {
                var captured = colorAct;
                var subHeader = captured.Name;
                if (subHeader.StartsWith("Converter para ", StringComparison.OrdinalIgnoreCase))
                {
                    subHeader = subHeader["Converter para ".Length..];
                }
                else if (subHeader.StartsWith("Convert to ", StringComparison.OrdinalIgnoreCase))
                {
                    subHeader = subHeader["Convert to ".Length..];
                }
                var colorEntry = new MenuItem { Header = subHeader.ToUpperInvariant() };
                colorEntry.Click += (_, _) => _ = _app.RunActionAsync(captured, item);
                convertMenu.Items.Add(colorEntry);
            }
            menu.Items.Add(convertMenu);
        }

        var qrItem = new MenuItem { Header = s.ContextMenuGenerateQr, InputGestureText = "Ctrl+Q" };
        qrItem.Click += (_, _) =>
        {
            _app.ShowQr(item);
        };
        menu.Items.Add(qrItem);

        menu.Items.Add(new Separator());

        var deleteItem = new MenuItem { Header = s.ContextMenuDelete };
        deleteItem.Click += (_, _) =>
        {
            DeleteItem(item);
        };
        menu.Items.Add(deleteItem);

        menu.PlacementTarget = target;
        menu.IsOpen = true;
    }

    private void OnSettingsClicked(object sender, RoutedEventArgs e)
    {
        Hide();
        _app.OpenSettings();
    }

    private void OnIncognitoClicked(object sender, RoutedEventArgs e)
    {
        _app.SetIncognito(!_app.IsIncognito);
        UpdateIncognitoIndicator();
    }

    private void OnClearClicked(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(
            WindowsCM.Core.Localization.LocalizationManager.Strings.CompactClearConfirm,
            "WindowsCM", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            _app.Store.Clear(
                keepProtected: true,
                protectPinned: _app.Settings.Behavior.ProtectPinned,
                protectTagged: _app.Settings.Behavior.ProtectTagged);
            _model.Refresh();
            RefreshView();
        }
    }

    public void UpdateLanguage()
    {
        UpdateIncognitoIndicator();
        RefreshView();
        CardRefreshQueue.RefreshRealized(ItemsList, _ => true);
    }

    private int? RowIndexAt(DependencyObject? source)
    {
        var item = VisualTreeWalk.FindAncestor<ListBoxItem>(source);
        if (item is null)
        {
            return null;
        }
        var index = ItemsList.ItemContainerGenerator.IndexFromContainer(item);
        return index >= 0 ? index : null;
    }
}
