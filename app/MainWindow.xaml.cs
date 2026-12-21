using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using Brush = System.Windows.Media.Brush;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using System.Windows.Threading;

namespace Mastermind;

public partial class MainWindow : Window
{
    private readonly SessionStore _store;
    private readonly LogStore _log;
    private readonly WindowReconciler _reconciler;
    private readonly PromptStore _prompts;
    private readonly PromptDispatcher _dispatcher;
    /// <summary>The VS Code windows' shells — App sets it once the listener exists.</summary>
    internal ClientHub Clients { get; set; }
    private readonly DispatcherTimer _ticker;
    private DispatcherTimer _saveTimer;
    private DispatcherTimer _pollTimer;
    private bool _restored;   // suppress saves until the startup restore has finished
    private double? _userCardWidth, _userCardHeight;   // the corner handle's size; null = the design size
    private bool _allowClose;
    private int _lastNeed;    // the big count pops only on a rise
    private readonly System.Collections.ObjectModel.ObservableCollection<string> _toasts = new();   // transient Warn banners

    internal MainWindow(SessionStore store, WindowReconciler reconciler, LogStore log, PromptStore prompts, PromptDispatcher dispatcher)
    {
        _store = store;
        _reconciler = reconciler;
        _log = log;
        _prompts = prompts;
        _dispatcher = dispatcher;

        InitializeComponent();
        // The prompt inbox is the FIRST card in the SAME wrap flow as the session cards: a CompositeCollection
        // puts the PromptStore singleton ahead of the live Events. Two type-keyed DataTemplates (MainWindow.xaml
        // EventList.Resources) render each — the amber inbox card vs the session card. The inbox binds its inner
        // list to Items and the checkbox TwoWay to AutoMove, so no x:Name wiring is needed here.
        EventList.ItemsSource = new System.Windows.Data.CompositeCollection
        {
            _prompts,
            new System.Windows.Data.CollectionContainer { Collection = _store.Events },
        };
        ApplyListLayout();                     // normal = rows; fullscreen = column-major (set on toggle)
        LogList.ItemsSource = _log.Lines;
        _log.Added += () => LogScroller.ScrollToEnd();   // keep the newest line in view
        ToastHost.ItemsSource = _toasts;
        _log.Toast += ShowToast;                         // Warn lines also pop a transient banner

        // The view no longer owns the collection/reconcile logic — it just reacts to the store + reconciler.
        _store.Changed += UpdateCount;                        // counts + empty/degraded banner choice
        _reconciler.DegradedChanged += UpdateCount;           // blind-spot banner toggle
        // A card the registry's busy / idle state corrected: persist the status it now carries (a rescan restores
        // it) and say so in the log. Quiet on purpose — a turn YOU stopped in VS Code is no reason to pop the panel.
        _reconciler.RunStateCorrected += fixes =>
        {
            foreach (var (fresh, raw) in fixes)
            {
                StatusCache.Record(fresh.SessionId, raw);
                _log.Add(LogKind.Event, $"registry · {fresh.DisplayTitle} → {fresh.StatusText.ToLowerInvariant()}");
            }
        };

        _ticker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _ticker.Tick += (_, _) => { foreach (var e in _store.Events) e.RefreshTime(); RefreshWorkingMeta(); };
        _ticker.Start();

        // A prompts.json save that moves heavy_match re-lights and relabels every card's model toggle — raised on the UI thread.
        PromptPresets.HeavyMatchChanged += () => { foreach (var e in _store.Events) e.RefreshHeavy(); };

        // Debounced placement save: dragging/resizing fires a burst of events; persist once it settles.
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveWindowState(); };
        LocationChanged += (_, _) => ScheduleSave();
        SizeChanged += (_, _) => ScheduleSave();

        // A window shorter than its floor (UpdateMinHeight) grows upward, so one parked in a corner keeps its bottom edge
        // on the screen — up to its monitor's work-area top, past which it grows down, so one saved near the top keeps
        // its header, the drag handle, on the screen.
        Loaded += (_, _) =>
        {
            UpdateMinHeight();
            if (!_full && Height < MinHeight)
            {
                Top = Math.Max(Top - (MinHeight - Height), CurrentWorkArea().Top);
                Height = MinHeight;
            }
        };

        UpdateChrome();
    }

    /// <summary>Pop a transient Warn banner (top of the LogStore funnel). Auto-dismisses after a few seconds and
    /// caps the stack so a burst can't pile up. Marshals to the UI thread in case a Warn is ever logged off it.</summary>
    private void ShowToast(string text)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => ShowToast(text)); return; }
        _toasts.Add(text);
        while (_toasts.Count > 4) _toasts.RemoveAt(0);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        timer.Tick += (_, _) => { timer.Stop(); _toasts.Remove(text); };
        timer.Start();
    }

    // ---- DWM: dark mode + Win11 acrylic + rounded corners ------------------
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var h = new WindowInteropHelper(this).Handle;
        int on = 1, round = 2, acrylic = 3;
        Native.DwmSetWindowAttribute(h, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, 4);
        Native.DwmSetWindowAttribute(h, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);
        Native.DwmSetWindowAttribute(h, Native.DWMWA_SYSTEMBACKDROP_TYPE, ref acrylic, 4);
    }

    // ---- background reconcile (window lifecycle) ---------------------------
    /// <summary>
    /// Start the poll: every few seconds the <see cref="WindowReconciler"/> diffs the live-agent set
    /// (<c>~/.claude/sessions</c>) + the open VS Code window set, pruning what left and pulling what
    /// arrived. The view just owns the timer; the diff→store logic lives in the reconciler. Session
    /// create/end is also pushed by hooks — this poll is the backstop for a hard-killed agent / a window
    /// that closed without a SessionEnd.
    /// </summary>
    public void StartAutoRefresh()
    {
        _reconciler.Seed();   // seed last-seen sets + initial degraded so the first tick is a clean diff
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        // RAW live ids for the prompt scan's owner-alive check — the filtered ActiveIds excludes hidden
        // sessions, and a trashed-but-running owner must NOT orphan its in-flight prompt (see RawActiveIds).
        _pollTimer.Tick += (_, _) => { _reconciler.Tick(); _prompts.Tick(VsCode.OpenProjectKeys(), LiveSessions.RawActiveIds()); };
        _pollTimer.Start();
    }

    public void StopAutoRefresh() { try { _pollTimer?.Stop(); } catch { } }

    /// <summary>
    /// Re-read the transcript meta for every WORKING card (off the UI thread) so its TODO list (#3) and context
    /// bar stay fresh DURING a turn — the per-tool Pre/PostToolUse pings deliberately
    /// skip the transcript read (too hot), so this 15s sweep is where a working card's progress updates. Cheap:
    /// ReadMeta is a head+tail read cached on (path, mtime, length), and only working cards are swept.
    /// </summary>
    private void RefreshWorkingMeta()
    {
        var working = new List<AgentEvent>();
        foreach (var e in _store.Events)
            if (e.Status == AgentStatus.Working && !string.IsNullOrEmpty(e.SessionId)) working.Add(e);

        foreach (var ev in working)
        {
            string sid = ev.SessionId, cwd = ev.Cwd;
            Task.Run(() =>
            {
                SessionMeta m;
                try { m = Sessions.MetaForSession(sid, cwd); } catch { return; }
                Dispatcher.Invoke(() =>
                {
                    if (_store.ApplyMeta(ev, m))
                        _log.Add(LogKind.Warn, $"context compacted · {ev.DisplayTitle} — marker observed live");
                    _store.Resort();
                });
            });
        }
    }

    /// <summary>Re-scan the live agents + open VS Code windows (manual refresh). Scan off the UI
    /// thread, then apply on it.</summary>
    public void RefreshBaseline()
    {
        SetStatus("refreshing…", true);
        VsCodeState.InvalidateHidden();   // pick up a just-hidden / un-hidden session now, not after the TTL
        Task.Run(() =>
        {
            try { return Sessions.ScanActive(); } catch { return new List<AgentEvent>(); }
        }).ContinueWith(t =>
        {
            var items = t.Result;
            Dispatcher.Invoke(() =>
            {
                _store.Sync(items);            // in-place reconcile (no full teardown) -> fires Changed
                _reconciler.Seed();            // reseed last-sets + degraded after a full rescan
                SetStatus($"listening on 127.0.0.1:{EventHub.Port}", true);
            });
        });
    }

    private void UpdateCount()
    {
        bool any = !_store.IsEmpty;
        // Empty has two meanings: genuine quiet vs. "VS Code is open but unreadable". Never show the
        // cheerful "all quiet" for the blind case — that's the confident-but-wrong panel we're killing.
        bool blind = !any && _reconciler.Degraded;
        EmptyState.Visibility    = (!any && !blind) ? Visibility.Visible : Visibility.Collapsed;
        DegradedState.Visibility = blind ? Visibility.Visible : Visibility.Collapsed;

        // The badge counts who NEEDS you (permission / waiting for you / finished) — not working or idle rows.
        // Hidden when nobody does.
        int need = _store.NeedCount;
        CountBadge.Visibility = need > 0 ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = need.ToString();

        // The badge and the big count where the hidden log sits: amber while a session waits on a permission (the
        // NEEDS PERMISSION pill's colour, and the tray disc's), else blue. Zero fades the big one out holding its last
        // number; a rise pops it.
        bool permission = _store.Events.Any(e => e.Status == AgentStatus.NeedsPermission);
        var ink = (System.Windows.Media.SolidColorBrush)FindResource(permission ? "Amber" : "Blue");
        CountText.Foreground = ink;
        CountBadge.Background = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb(0x22, ink.Color.R, ink.Color.G, ink.Color.B));
        if (need > 0) BigCountText.Text = need.ToString();
        BigCountText.Foreground = ink;
        BigCountBody.BeginAnimation(OpacityProperty, new DoubleAnimation(need > 0 ? 1 : 0, TimeSpan.FromMilliseconds(180)));
        if (need > _lastNeed)
        {
            var pop = new DoubleAnimation(1.18, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            BigCountScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, pop);
            BigCountScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, pop);
        }
        _lastNeed = need;
    }

    public void SetStatus(string text, bool ok)
    {
        StatusLine.Text = text;
        StatusLine.Foreground = ok ? (Brush)FindResource("TextLo") : (Brush)FindResource("Amber");
    }

    // ---- show / position ---------------------------------------------------
    // Named ShowPanel (not ShowAtCorner): placement is owned by RestoreWindowState + the user's drag, so
    // showing no longer corners the window — PlaceAtCorner is only the off-screen fallback.
    // force: a deliberate user action (tray click / menu Show) — raise to the front even in fullscreen.
    // Without force, an incoming hook event won't steal focus off a fullscreen dashboard (the _full guard).
    public void ShowPanel(bool bringToFront = true, bool force = false)
    {
        // Position is owned by RestoreWindowState / the user's own drag — we no longer
        // snap to the corner on every event (that fought "remember where I left it").
        // Show() activates a hidden window unless told not to, and once the foreground lock times out (a few idle
        // minutes) Windows lets that through — so a show that must not take the focus never activates.
        ShowActivated = bringToFront;
        Show();
        if (!bringToFront) return;       // startup: appear without stealing focus
        if (_full && !force) return;     // fullscreen dashboard: incoming events don't steal focus
        Activate();
        var h = new WindowInteropHelper(this).Handle;
        Native.ForceForeground(h);
    }

    /// <summary>Default placement (first run, or when the saved spot is off-screen): bottom-right corner.</summary>
    private void PlaceAtCorner()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - Width - 12;
        Top = wa.Bottom - Height - 12;
    }

    /// <summary>True if enough of the window's top strip lands inside the virtual desktop to be reachable.</summary>
    private bool IsOnAnyScreen()
    {
        double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
        double vw = SystemParameters.VirtualScreenWidth, vh = SystemParameters.VirtualScreenHeight;
        bool xOk = Left + Width - 80 > vl && Left + 80 < vl + vw;
        bool yOk = Top + 40 > vt && Top + 20 < vt + vh;
        return xOk && yOk;
    }

    /// <summary>
    /// Restore the last placement (normal bounds + pin + fullscreen-on-its-monitor). Called once
    /// at startup before the window is shown. Falls back to the corner on first run or if the saved
    /// rect would land off-screen (e.g. a monitor was unplugged).
    /// </summary>
    public void RestoreWindowState()
    {
        var st = WindowStateStore.Load();
        // Log strip: shown unless a saved state explicitly hid it (null = pre-existing state / first run = shown).
        ApplyLogVisible(st?.LogVisible != false);
        if (st == null) { PlaceAtCorner(); _restored = true; return; }

        _userCardWidth = st.CardWidth;
        _userCardHeight = st.CardHeight;
        UpdateCardHeight();   // the constructor's layout sized the cards before the saved size was read
        if (st.Width > 120 && st.Height > 160) { Width = st.Width; Height = st.Height; }
        Left = st.Left; Top = st.Top;
        Topmost = st.Topmost;
        UpdateChrome();
        if (!IsOnAnyScreen()) PlaceAtCorner();

        if (st.Full)
        {
            // Re-enter fullscreen after the window is shown (needs an hwnd + PresentationSource).
            double fl = st.FullLeft, ft = st.FullTop;
            var normal = new Rect(st.Left, st.Top, Width, Height);
            bool ntop = st.Topmost;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Left = fl; Top = ft;                                   // land on the saved monitor
                // A start that keeps the panel hidden (--background, --hidden) has no hwnd yet, and
                // FillCurrentMonitor's Screen.FromHandle reads a missing handle as the PRIMARY monitor — so the
                // dashboard refilled the wrong screen. Create the handle here, on the saved monitor, first.
                new WindowInteropHelper(this).EnsureHandle();
                if (!_full) Fullscreen_Click(this, new RoutedEventArgs());
                _restoreBounds = normal; _restoreTopmost = ntop;       // correct the Exit-fullscreen target
                _restored = true;
            }), DispatcherPriority.Loaded);
        }
        else _restored = true;
    }

    private void ScheduleSave()
    {
        if (!_restored) return;          // ignore the placement churn during restore
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void SaveWindowState()
    {
        if (!_restored) return;
        // While fullscreen, the live bounds ARE the monitor fill — persist the stashed normal
        // bounds as the restore target and the fill origin as the monitor hint.
        var normal = _full ? _restoreBounds : new Rect(Left, Top, Width, Height);
        WindowStateStore.Save(new WindowState
        {
            Left = normal.X, Top = normal.Y, Width = normal.Width, Height = normal.Height,
            Topmost = _full ? _restoreTopmost : Topmost,
            Full = _full,
            FullLeft = _full ? Left : 0,
            FullTop = _full ? Top : 0,
            LogVisible = LogPanel.Visibility == Visibility.Visible,
            CardWidth = _userCardWidth,
            CardHeight = _userCardHeight,
        });
    }

    // ---- chrome / buttons --------------------------------------------------
    private void UpdateChrome()
    {
        PinButton.Content = Topmost ? "Unpin" : "Pin on top";
        ResizeGrips.Visibility = _full ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>An edge or corner thumb's drag (MainWindow.xaml RESIZE GRIPS): a left or top edge moves the window as
    /// it resizes, so the opposite edge stays put; never below MinWidth / MinHeight. SizeChanged saves the placement.</summary>
    private void Grip_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        string edge = (string)((FrameworkElement)sender).Tag;
        if (edge.Contains("Left"))
        {
            double w = Math.Max(MinWidth, Width - e.HorizontalChange);
            Left += Width - w;
            Width = w;
        }
        else if (edge.Contains("Right")) Width = Math.Max(MinWidth, Width + e.HorizontalChange);
        if (edge.Contains("Top"))
        {
            double h = Math.Max(MinHeight, Height - e.VerticalChange);
            Top += Height - h;
            Height = h;
        }
        else if (edge.Contains("Bottom")) Height = Math.Max(MinHeight, Height + e.VerticalChange);
    }

    // A card handle's drag: the pointer and the cards' size at the press, the card it moves, that card's top-left in the
    // list at the press, how many times the pointer's pace its handle moves on each axis, and the scrollbar modes the
    // drag hides.
    private Point _gripPress;
    private Size _gripPressSize;
    private FrameworkElement _gripCard;
    private Point _gripCardAt;
    private double _gripPushX = 1, _gripPushY = 1;
    private ScrollBarVisibility _gripBarV, _gripBarH;
    private const double SnapPx = 6;

    /// <summary>A card's corner handle (App.xaml CardSizeGrip). The size follows the pointer's movement since the press,
    /// measured against the window, never the handle's own delta — every card resizes, so the cards above push the
    /// dragged one, and its handle, further than the pointer moved. The list scrolls to keep the dragged card where it
    /// was, its scrollbar hidden for the drag; on the axis it cannot scroll the movement is divided by the push the
    /// cards before the dragged one add. Grey guides mark the limits and a count says how many cards fit. The
    /// release saves the size with the placement; a double-click puts the design size back.</summary>
    private void CardGrip_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
    {
        _gripPress = Mouse.GetPosition(this);
        _gripPressSize = new Size((double)Resources["CardWidth"], (double)Resources["CardHeight"]);
        _gripCard = sender as FrameworkElement;
        while (_gripCard != null && _gripCard is not Border)
            _gripCard = UiTree.Parent(_gripCard) as FrameworkElement;
        _gripCardAt = CardTopLeft() ?? default;
        // The k cards before it on the axis the list cannot scroll grow with it, moving its handle k+1 times the pointer.
        _gripPushX = _full ? 1 : CardsBefore(_gripCardAt.X - ListScroller.Padding.Left, _gripPressSize.Width + CardGapX) + 1;
        _gripPushY = _full ? CardsBefore(_gripCardAt.Y - ListScroller.Padding.Top, _gripPressSize.Height + CardGap) + 1 : 1;
        _gripBarV = ListScroller.VerticalScrollBarVisibility;
        _gripBarH = ListScroller.HorizontalScrollBarVisibility;
        if (_gripBarV == ScrollBarVisibility.Auto) ListScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        if (_gripBarH == ScrollBarVisibility.Auto) ListScroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
        GuideRight.Visibility = GripCountBox.Visibility = Visibility.Visible;
        UpdateGripGuides(_gripPress);
    }

    private void CardGrip_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        var at = Mouse.GetPosition(this);
        _userCardWidth = SnapCardWidth(_gripPressSize.Width + (at.X - _gripPress.X) / _gripPushX);   // floor: UserCardWidth
        _userCardHeight = _gripPressSize.Height + (at.Y - _gripPress.Y) / _gripPushY;
        UpdateCardHeight();
        UpdateLayout();
        if (CardTopLeft() is Point now)
        {
            if (_full) ListScroller.ScrollToHorizontalOffset(ListScroller.HorizontalOffset + now.X - _gripCardAt.X);
            else ListScroller.ScrollToVerticalOffset(ListScroller.VerticalOffset + now.Y - _gripCardAt.Y);
        }
        UpdateGripGuides(at);
    }

    private void CardGrip_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        ListScroller.VerticalScrollBarVisibility = _gripBarV;
        ListScroller.HorizontalScrollBarVisibility = _gripBarH;
        GuideRight.Visibility = GuideBottom.Visibility = GripCountBox.Visibility = Visibility.Collapsed;
        _gripCard = null;
        ScheduleSave();
    }

    /// <summary>The dragged card's top-left in the list, or null once it has left the list — its session ended.</summary>
    private Point? CardTopLeft()
        => _gripCard != null && _gripCard.IsDescendantOf(ListScroller)
            ? BoxInList(_gripCard).TopLeft
            : null;

    /// <summary>How many cards sit before one at this offset from the list's padding, at this card pitch.</summary>
    private static double CardsBefore(double offset, double pitch) => Math.Max(0, Math.Round(offset / pitch));

    /// <summary>An element's box in the list's own coordinates — where the guide canvas draws.</summary>
    private Rect BoxInList(FrameworkElement e) => e.TransformToAncestor(ListScroller).TransformBounds(new Rect(e.RenderSize));

    /// <summary>The width at which a whole number of cards fills a row exactly, when one is within SnapPx of the drag's;
    /// else the drag's own.</summary>
    private double SnapCardWidth(double w)
    {
        double area = CardAreaWidth;
        for (int n = 1; area / n - CardGapX >= MinCardWidth; n++)
        {
            double fill = Math.Floor(area / n - CardGapX);
            if (Math.Abs(w - fill) <= SnapPx) return fill;
        }
        return w;
    }

    /// <summary>The drag's guides, in the list's own coordinates: the right line where a card's width stops (one card
    /// filling a row), the bottom line in fullscreen where the dragged card's height stops (two per column), and beside
    /// the pointer the cards that fit across and down the list at the size shown.</summary>
    private void UpdateGripGuides(Point at)
    {
        double left = ListScroller.Padding.Left, top = ListScroller.Padding.Top;
        GuideRight.X1 = GuideRight.X2 = left + MaxCardWidth;
        GuideRight.Y1 = top;
        GuideRight.Y2 = top + CardAreaHeight;
        var card = _full ? CardTopLeft() : null;
        GuideBottom.Visibility = card.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (card is Point c)
        {
            GuideBottom.Y1 = GuideBottom.Y2 = c.Y + FullscreenMaxCardHeight;
            GuideBottom.X1 = left;
            GuideBottom.X2 = left + CardAreaWidth;
        }
        double w = (double)Resources["CardWidth"], h = (double)Resources["CardHeight"];
        int across = Math.Max(1, (int)(CardAreaWidth / (w + CardGapX)));
        int down = Math.Max(1, (int)(CardAreaHeight / (h + CardGap)));
        GripCount.Text = $"{across} × {down}";
        var p = TranslatePoint(at, ListGuides);
        Canvas.SetLeft(GripCountBox, p.X + 14);
        Canvas.SetTop(GripCountBox, p.Y + 14);
    }

    // A session card's drag to a new place: the card pressed and where, in the list's coordinates; the card in flight;
    // the index among the session cards it would land at.
    private const string CardFormat = "Mastermind.Card";
    private const double EdgeScroll = 40;   // the band at the list's edges that scrolls it during a drag
    private const double CardDragStart = 10;   // past a click's wobble, which the system's few pixels turn into a drag
    private AgentEvent _cardPressed;
    private Point _cardPress;
    private AgentEvent _cardDragged;
    private int? _cardDropAt;

    /// <summary>A press on a session card arms its drag — anywhere but a control, whose press is its own click. The
    /// incoming-prompts card never arms one, so it stays first.</summary>
    private void EventList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _cardPressed = DraggableCard(e.OriginalSource as DependencyObject);
        _cardPress = e.GetPosition(ListScroller);
    }

    /// <summary>A release ends the press, so a later drag that starts outside the list never picks this card up.</summary>
    private void EventList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _cardPressed = null;

    /// <summary>Past the drag distance (<see cref="CardDragStart"/>, or the system's when larger) the armed card's drag
    /// starts; short of it the press stays a click, so the title, chip and project name still navigate. The drag is
    /// modal: the dragged card dims until it ends.</summary>
    private void EventList_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var at = e.GetPosition(ListScroller);
        if (_cardPressed != null && e.LeftButton == MouseButtonState.Pressed
            && (Math.Abs(at.X - _cardPress.X) >= Math.Max(CardDragStart, SystemParameters.MinimumHorizontalDragDistance)
                || Math.Abs(at.Y - _cardPress.Y) >= Math.Max(CardDragStart, SystemParameters.MinimumVerticalDragDistance)))
        {
            _cardDragged = _cardPressed;
            _cardPressed = null;
            var container = EventList.ItemContainerGenerator.ContainerFromItem(_cardDragged) as UIElement;
            if (container != null) container.Opacity = 0.45;
            try
            {
                System.Windows.DragDrop.DoDragDrop(EventList, new System.Windows.DataObject(CardFormat, _cardDragged),
                    System.Windows.DragDropEffects.Move);
            }
            finally
            {
                if (container != null) container.Opacity = 1;
                _cardDragged = null;
                DropBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    /// <summary>The session card a press inside it would drag, or null when the press is on a control — a button, a
    /// toggle, a text box, the size handle, a scrollbar — or outside a session card.</summary>
    private AgentEvent DraggableCard(DependencyObject d) => CardAt(d, x => x is System.Windows.Controls.Primitives.ButtonBase
        or System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.Primitives.Thumb
        or System.Windows.Controls.Primitives.ScrollBar);

    /// <summary>The session card <paramref name="d"/> sits in, or null when it sits outside one or inside an element
    /// <paramref name="keeps"/> says keeps the pointer for itself.</summary>
    private AgentEvent CardAt(DependencyObject d, Func<DependencyObject, bool> keeps)
    {
        for (; d != null; d = UiTree.Parent(d))
        {
            if (keeps(d)) return null;
            if (ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(d), EventList))
                return EventList.ItemContainerGenerator.ItemFromContainer(d) as AgentEvent;
        }
        return null;
    }

    /// <summary>A right-click on a session card opens its glow menu — the palette, then None, the current pick checked.
    /// One in a text box keeps that box's own copy menu, and the incoming-prompts card has none.</summary>
    private void EventList_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var card = CardAt(e.OriginalSource as DependencyObject, x => x is System.Windows.Controls.Primitives.TextBoxBase);
        if (card != null)
        {
            var key = SessionStore.CardKey(card);
            var current = CardStore.Glow(key);
            var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = EventList };
            foreach (var (name, colour) in CardPalette.Colours) menu.Items.Add(GlowItem(key, name, colour, current == name));
            menu.Items.Add(new Separator());
            menu.Items.Add(GlowItem(key, null, null, current == null));
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    // One row of a card's glow menu: a swatch and the colour's name in a TextBlock — a MenuItem header eats the first
    // underscore — or None. The pick saves, then repaints the card the store holds now, since a hook event may have
    // replaced the one right-clicked.
    private System.Windows.Controls.MenuItem GlowItem(string key, string? name, System.Windows.Media.Color? colour, bool picked)
    {
        var label = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        if (colour is System.Windows.Media.Color c)
            label.Children.Add(new Border
            {
                Width = 12, Height = 12, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 0, 8, 0),
                Background = new System.Windows.Media.SolidColorBrush(c), BorderThickness = new Thickness(1),
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x40, 0, 0, 0)),
            });
        label.Children.Add(new TextBlock { Text = name ?? "None" });
        var item = new System.Windows.Controls.MenuItem { Header = label, IsChecked = picked };
        item.Click += (_, _) =>
        {
            CardStore.SetGlow(key, name);
            var card = _store.Card(key);
            card?.GlowChanged();
            _log.Add(LogKind.Info, $"glow · {name ?? "none"} on {card?.DisplayTitle ?? key}");
        };
        return item;
    }

    /// <summary>Over the list, a card in flight shows where it would land and scrolls the list near its edges. It handles
    /// DragEnter too: every child is a drop target, and crossing into one raises DragLeave — which hides the bar — then
    /// DragEnter with no DragOver, so the enter puts the bar back before a frame shows it gone.</summary>
    private void List_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = System.Windows.DragDropEffects.None;
        if (_cardDragged != null && e.Data.GetDataPresent(CardFormat))
        {
            e.Effects = System.Windows.DragDropEffects.Move;
            var at = e.GetPosition(ListScroller);
            _cardDropAt = CardDropAt(at);
            if (_full)
            {
                if (at.X < EdgeScroll) ListScroller.ScrollToHorizontalOffset(ListScroller.HorizontalOffset - EdgeScroll / 2);
                else if (at.X > ListScroller.ActualWidth - EdgeScroll) ListScroller.ScrollToHorizontalOffset(ListScroller.HorizontalOffset + EdgeScroll / 2);
            }
            else if (at.Y < EdgeScroll) ListScroller.ScrollToVerticalOffset(ListScroller.VerticalOffset - EdgeScroll / 2);
            else if (at.Y > ListScroller.ActualHeight - EdgeScroll) ListScroller.ScrollToVerticalOffset(ListScroller.VerticalOffset + EdgeScroll / 2);
        }
        e.Handled = true;
    }

    private void List_DragLeave(object sender, System.Windows.DragEventArgs e) => DropBar.Visibility = Visibility.Collapsed;

    /// <summary>The drop hangs the dragged card on the card it lands after (<see cref="SessionStore.MoveCard"/>); every
    /// other card keeps the default order, and a drop back on its own place changes nothing.</summary>
    private void List_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (_cardDragged != null && _cardDropAt is int at && _store.MoveCard(_cardDragged, at))
            _log.Add(LogKind.Info, $"order · moved {_cardDragged.DisplayTitle}");
        DropBar.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    /// <summary>
    /// Where a card dropped at <paramref name="at"/> lands: before the session card under the pointer — or the nearest
    /// one, past the last card or in a gap — when the pointer is on its leading half (left in normal mode, top in
    /// fullscreen), else after it; the bar goes in the gap on that side. Null with no session card in the list.
    /// </summary>
    private int? CardDropAt(Point at)
    {
        int best = -1;
        double bestDist = double.MaxValue;
        Rect bestBox = Rect.Empty;
        for (int i = 0; i < _store.Events.Count; i++)
        {
            if (EventList.ItemContainerGenerator.ContainerFromItem(_store.Events[i]) is FrameworkElement c && c.IsVisible)
            {
                var box = BoxInList(c);
                double dx = Math.Max(0, Math.Max(box.Left - at.X, at.X - box.Right));
                double dy = Math.Max(0, Math.Max(box.Top - at.Y, at.Y - box.Bottom));
                double dist = dx * dx + dy * dy;
                if (dist < bestDist) { best = i; bestDist = dist; bestBox = box; }
            }
        }
        DropBar.Visibility = best < 0 ? Visibility.Collapsed : Visibility.Visible;
        if (best < 0) return null;

        // The container's box holds the card and its right / bottom margin, so a gap's centre is half a gap in.
        bool before = _full ? at.Y < bestBox.Top + bestBox.Height / 2 : at.X < bestBox.Left + bestBox.Width / 2;
        if (_full)
        {
            DropBar.Width = bestBox.Width - CardGapX;
            DropBar.Height = 3;
            Canvas.SetLeft(DropBar, bestBox.Left);
            Canvas.SetTop(DropBar, (before ? bestBox.Top : bestBox.Bottom) - CardGap / 2 - 1.5);
        }
        else
        {
            DropBar.Width = 3;
            DropBar.Height = bestBox.Height - CardGap;
            Canvas.SetLeft(DropBar, (before ? bestBox.Left : bestBox.Right) - CardGapX / 2 - 1.5);
            Canvas.SetTop(DropBar, bestBox.Top);
        }
        return before ? best : best + 1;
    }

    private void CardGrip_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _userCardWidth = null;
        _userCardHeight = null;
        UpdateCardHeight();
        ScheduleSave();
        e.Handled = true;
    }

    // Fullscreen is pinned to its monitor's work area: a header drag there only knocks the dashboard off its fill
    // (a stray hand on the mouse), and the way back was exit + re-enter fullscreen.
    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_full && e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    /// <summary>
    /// Bring the panel onto the PRIMARY monitor: fullscreen refills its work area (and Exit-fullscreen then lands
    /// in its corner), normal mode parks in its bottom-right corner — the first-run spot. Driven from the TRAY menu,
    /// never a panel button: the case it exists for is a panel sitting on a monitor you can't see. A two-step
    /// move: hop onto the primary first, then lay out once WPF has settled the hop, because crossing to a monitor
    /// with a different scale re-scales the window and the fill must be measured on the monitor it now sits on.
    /// </summary>
    public void MoveToPrimary()
    {
        var wa = SystemParameters.WorkArea;   // the PRIMARY monitor's work area, in DIPs
        Left = wa.Left + 40; Top = wa.Top + 40;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_full)
            {
                FillCurrentMonitor();
                var pw = SystemParameters.WorkArea;
                _restoreBounds = new Rect(pw.Right - _restoreBounds.Width - 12, pw.Bottom - _restoreBounds.Height - 12,
                                          _restoreBounds.Width, _restoreBounds.Height);
            }
            else PlaceAtCorner();
            SaveWindowState();
        }), DispatcherPriority.Background);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => Hide();
    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshBaseline();

    // ---- activity log ------------------------------------------------------
    private void ToggleLog_Click(object sender, RoutedEventArgs e)
    {
        ApplyLogVisible(LogPanel.Visibility != Visibility.Visible);
        SaveWindowState();   // persist the choice
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e) => _log.Clear();

    /// <summary>Show/hide the log strip + sync the footer button label. No save here — callers decide
    /// (the toggle persists; restore/seed just apply the loaded state).</summary>
    private void ApplyLogVisible(bool visible)
    {
        LogPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        BigCount.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        LogButton.Content = visible ? "Hide log" : "Log";
    }

    /// <summary>
    /// Delete every hidden ("done with this one") Claude session from disk + clear the hidden set. Invoked
    /// from the tray menu (no on-panel button). The safety gate lives here, not in visibility: hiddenSessionIds
    /// written while an editor runs is overwritten on its quit, so it refuses while any IDE lock is live or any
    /// editor process runs (IProcesses.RunningEditors — the configured name and the known look-alikes), naming them.
    /// </summary>
    public void CleanHiddenSessions()
    {
        // Named in the box: a windowless leftover (the editor's CLI, a language server) blocks it with no window to
        // close, and so does another IDE's Claude lock.
        var editors = Platform.Processes.RunningEditors();
        var liveLock = IdeRegistry.LiveLock();
        if (liveLock != null || editors.Count > 0)
        {
            MastermindDialog.Notice(this, "Mastermind — clean hidden sessions",
                "Close every editor window first — the archived list can't be safely rewritten while an editor runs."
                + (editors.Count > 0 ? $"\n\nStill running: {string.Join(", ", editors)}" : "")
                + (liveLock != null ? $"\n\nLive IDE lock: {liveLock}" : ""));
            return;
        }

        HashSet<string> hidden;
        try { hidden = VsCodeState.HiddenSessionIds(); } catch { return; }
        if (hidden.Count == 0)
        {
            MastermindDialog.Notice(this, "Mastermind — clean hidden sessions", "No hidden sessions to clean.");
            return;
        }

        if (!MastermindDialog.Ask(this, "Mastermind — clean hidden sessions",
                $"Permanently delete {hidden.Count} hidden (stale) Claude sessions from disk and clear the list?\n\nThis cannot be undone.",
                "Delete")) return;

        int deleted = 0;
        try { deleted = Sessions.DeleteSessions(hidden); } catch { }
        try { VsCodeState.ClearHiddenSessionIds(hidden); } catch { }
        SetStatus($"deleted {deleted} stale sessions", true);
    }

    /// <summary>
    /// Reap TRASHED-but-still-running Claude agents whose turn has ended / gone idle (working ones are spared
    /// — see <see cref="Sessions.LooksWorking"/> — and so is one whose last turn before the archive ended holding
    /// background work, its remembered status <c>StopWaiting</c>). Kill-only — transcripts kept, so a reaped session still
    /// opens if un-trashed. Writes no state.vscdb, so it runs with VS Code open. Reaped sessions are hidden
    /// (no cards) — the confirm dialog + log + status line are the feedback. Invoked from the tray menu.
    /// </summary>
    public void ReapBackgroundAgents()
    {
        SetStatus("scanning for trashed agents…", true);
        Task.Run(() =>
        {
            var reap = new List<(int Pid, string SessionId, string Cwd, string FilePath)>();
            int spared = 0, holding = 0;
            foreach (var t in LiveSessions.HiddenLive())
            {
                // Its last turn before the archive ended holding background tasks or crons — the registry and the
                // transcript both read that as idle, and the extension keeps such a session running on purpose.
                if (StatusCache.Get(t.SessionId) == nameof(RawKind.StopWaiting)) holding++;
                else if (Sessions.LooksWorking(t.SessionId, t.Cwd)) spared++;
                else reap.Add(t);
            }
            return (reap, spared, holding);
        }).ContinueWith(scan =>
        {
            Dispatcher.Invoke(() =>
            {
                SetStatus($"listening on 127.0.0.1:{EventHub.Port}", true);
                if (scan.IsFaulted)   // observe the fault (the scan body is best-effort, so this is defensive)
                {
                    _log.Add(LogKind.Warn, "reap scan failed: " + scan.Exception?.GetBaseException().Message);
                    return;
                }
                var (reap, spared, holding) = scan.Result;
                string sparedNote = (spared > 0 ? $"\n\n{spared} still-working trashed agent(s) will be SPARED." : "")
                    + (holding > 0 ? $"\n\n{holding} trashed agent(s) holding background work (shells, monitors, scheduled tasks) will be SPARED." : "");
                if (reap.Count == 0)
                {
                    MastermindDialog.Notice(this, "Mastermind — reap background agents",
                        spared + holding > 0
                            ? "Nothing idle to reap." + sparedNote
                            : "No trashed-but-running Claude agents to reap.");
                    return;
                }
                var msg = $"Kill {reap.Count} idle/finished trashed Claude agent(s)?"
                        + sparedNote
                        + "\n\nTheir processes (and the RAM they hold) are freed now. Session history is KEPT — "
                        + "a reaped session still opens if you un-trash it.";
                if (MastermindDialog.Ask(this, "Mastermind — reap background agents", msg, "Reap")) KillReaped(reap);
            });
        });
    }

    /// <summary>Off-thread kill loop for the confirmed reap set: re-verify each pid is still a trashed claude,
    /// tree-kill it, sweep its registry file, and do the SessionEnd cleanup a hard kill skips
    /// (StatusCache + AutoAllow — both thread-safe/locked). Per-reap and per-skip lines to the log.</summary>
    private void KillReaped(List<(int Pid, string SessionId, string Cwd, string FilePath)> reap)
    {
        SetStatus($"reaping {reap.Count} background agents…", true);
        Task.Run(() =>
        {
            var hidden = VsCodeState.HiddenSessionIds();   // fresh, for the kill-time re-verify
            int killed = 0, skipped = 0;
            foreach (var t in reap)
            {
                if (!LiveSessions.StillTrashed(t.Pid, t.FilePath, hidden))
                {
                    skipped++;
                    Dispatcher.Invoke(() => _log.Add(LogKind.Drop, $"reap skipped · pid {t.Pid} — no longer a trashed claude"));
                    continue;
                }
                var r = Platform.Processes.KillClaude(t.Pid);
                if (r == Proc.KillResult.Killed)
                {
                    killed++;
                    try { System.IO.File.Delete(t.FilePath); } catch { }
                    // Hard kill fires NO SessionEnd — do its cleanup here, else auto-allow resurrects
                    // safety-off (and a stale status shows a false "needs you") when the session is un-trashed.
                    StatusCache.Remove(t.SessionId);
                    AutoAllowStore.Remove(t.SessionId);
                    string who = Paths.Leaf(t.Cwd);
                    string label = string.IsNullOrEmpty(who) ? t.SessionId : who;
                    Dispatcher.Invoke(() => _log.Add(LogKind.Info, $"reaped · {label} (pid {t.Pid})"));
                }
                else
                {
                    skipped++;
                    string note = r switch
                    {
                        Proc.KillResult.AccessDenied => "access denied (VS Code elevated?)",
                        Proc.KillResult.NotClaude    => "pid no longer a claude",
                        _                            => "already gone",
                    };
                    Dispatcher.Invoke(() => _log.Add(LogKind.Warn, $"reap skipped · pid {t.Pid} — {note}"));
                }
            }
            Dispatcher.Invoke(() => SetStatus(
                $"reaped {killed} background agents" + (skipped > 0 ? $" ({skipped} skipped)" : ""), true));
        });
    }

    /// <summary>
    /// The card's archive: put the session away through the extension's own archive (<see cref="CdpInjector.TryArchive"/>),
    /// then stop its process unless the extension ended it. Two-click guarded (<see cref="ArmOrFire"/>).
    /// All or nothing on idleness — the card's status can lag, so the click re-checks the registry's busy / waiting
    /// state and the reaper's transcript test, and a busy session is neither archived nor stopped. Neighbour titles
    /// are captured here, on the UI thread, for the log line.
    /// </summary>
    private void Archive_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not System.Windows.Controls.Button b || b.DataContext is not AgentEvent ev
            || string.IsNullOrEmpty(ev.SessionId) || !ArmOrFire(b)) return;
        string sid = ev.SessionId, cwd = ev.Cwd, label = ev.DisplayTitle;
        var neighbours = _store.NeighbourIds(sid);
        var names = neighbours.ToDictionary(id => id, id => _store.TitleFor(id));
        _log.Add(LogKind.Info, $"archive → {label} …");
        Task.Run(() => ArchiveAndStop(sid, cwd, neighbours, names)).ContinueWith(t =>
        {
            var (archived, kind, note, why, next) = t.IsFaulted
                ? (false, LogKind.Warn, "failed — " + t.Exception?.GetBaseException().Message,
                   "Something went wrong: " + t.Exception?.GetBaseException().Message, "Try again; Mastermind's crash log has the details.")
                : t.Result;
            Dispatcher.Invoke(() =>
            {
                _log.Add(kind, $"archive → {label} : {note}");
                if (why != null) Failed("archive", label, note, why, next);
                if (!archived) return;
                VsCodeState.InvalidateHidden();
                _store.RemoveSession(sid);
            });
        });
    }

    /// <summary>Off-thread body of <see cref="Archive_Click"/>. The kill waits until the archive is readable in
    /// <c>state.vscdb</c> and for the extension to end the process itself, then runs the reaper's own guards
    /// (<see cref="LiveSessions.StillTrashed"/>, a last <see cref="Sessions.LooksWorking"/>,
    /// <see cref="IProcesses.KillClaude"/>), so a session the extension did not archive is never killed. A hard kill
    /// fires no SessionEnd, so its cleanup runs here, as in the reaper.</summary>
    private static async Task<(bool Archived, LogKind Kind, string Note, string Why, string Next)> ArchiveAndStop(
        string sid, string cwd, List<string> neighbours, Dictionary<string, string> names)
    {
        var held = LiveSessions.Find(sid);
        if ((held?.Run.Status ?? "") is "busy" or "waiting" || Sessions.LooksWorking(sid, cwd))
            return (false, LogKind.Drop, "still working — not archived",
                "The session is working, and an archived session's work runs on unseen.", "Archive it once it finishes.");

        var o = await CdpInjector.TryArchive(sid, cwd, neighbours);
        string movedName = o.SwitchedTo is null ? null : names.GetValueOrDefault(o.SwitchedTo, "another session");
        switch (o.Result)
        {
            case CdpInjector.ArchiveResult.PortOff:      return (false, LogKind.Warn, "debug port off — can't archive",
                PortOffWhy("archive"), PortOffNext);
            case CdpInjector.ArchiveResult.NotFound:     return (false, LogKind.Drop, "session not found in any sidebar — is its project window open?",
                "No open Claude panel lists that session.", "Open its project window in VS Code, then archive again.");
            case CdpInjector.ArchiveResult.NoButton:     return (false, LogKind.Drop, "archive button not found (selector drift?)",
                "Claude's panel changed, and Mastermind can't find the archive button.", "Archive it from the panel's session list until Mastermind is updated.");
            case CdpInjector.ArchiveResult.SwitchFailed: return (false, LogKind.Drop, "couldn't move the sidebar off it — not archived",
                "The panel showing it could not be moved to another session first, and archiving the session a panel shows opens a blank one there.",
                "Switch that panel to another session, then archive again.");
            case CdpInjector.ArchiveResult.ReopenFailed: return (false, LogKind.Drop,
                $"sidebar moved to {movedName}, but its session list didn't reopen — not archived",
                "The panel showing it was moved to another session first, then its session list did not open again.",
                "Archive again — the panel no longer shows it.");
        }

        string moved = movedName is null ? "" : $" · sidebar moved to {movedName}";
        if (held is not { } h) return (true, LogKind.Info, "archived" + moved, null, null);

        // The extension ends an idle archived session's process itself, pruning its registry file on the way out — the
        // kill waits for that and runs only on a process still registered.
        bool Ended() => !System.IO.File.Exists(h.FilePath) || !Platform.Processes.IsAlive(h.Pid);
        HashSet<string> hidden = new();
        for (int i = 0; i < 20 && !hidden.Contains(sid) && !Ended(); i++)
        {
            if (i > 0) await Task.Delay(250);
            try { hidden = VsCodeState.HiddenSessionIdsAny(); } catch { }
        }
        for (int i = 0; i < 20 && !Ended(); i++) await Task.Delay(250);
        if (Ended())
            return (true, LogKind.Info, "archived · VS Code ended its process" + moved, null, null);
        if (!LiveSessions.StillTrashed(h.Pid, h.FilePath, hidden))
            return (true, LogKind.Warn, "archived, not on disk yet — process left running (Reap background agents stops it)" + moved,
                "The archive had not reached VS Code's state file in time, so the process was left running rather than stop a session VS Code may still show.",
                "Reap background agents, in the tray menu, stops it later.");
        if (Sessions.LooksWorking(sid, cwd))
            return (true, LogKind.Warn, "archived, but it started working — process left running" + moved,
                "The session started working after the archive, so its process was left running.",
                "Reap background agents stops it once it is idle.");

        var r = Platform.Processes.KillClaude(h.Pid);
        if (r != Proc.KillResult.Killed)
        {
            string cause = r switch
            {
                Proc.KillResult.AccessDenied => "access denied (VS Code elevated?)",
                Proc.KillResult.NotClaude    => "pid no longer a claude",
                _                            => "already gone",
            };
            return (true, LogKind.Warn, $"archived · process not stopped — {cause}" + moved,
                $"Its process could not be stopped — {cause}.", "Close the session in VS Code, or run Reap background agents later.");
        }
        try { System.IO.File.Delete(h.FilePath); } catch { }
        StatusCache.Remove(sid);
        AutoAllowStore.Remove(sid);
        return (true, LogKind.Info, "archived · process stopped" + moved, null, null);
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        UpdateChrome();
        SaveWindowState();
    }

    // ---- fullscreen (fills the current monitor's work area, unpins) --------
    private bool _full;
    private Rect _restoreBounds;
    private bool _restoreTopmost;

    // (The old IsFullscreenMode DependencyProperty + ReserveInFullscreenConverter pair is gone: card rows no
    // longer reserve blank space per mode — the card's bottom-anchored grid pins the control rows to the
    // bottom edge and lets the * detail row absorb whatever the optional rows don't use, in BOTH modes.)

    private void Fullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (!_full)
        {
            _restoreBounds = new Rect(Left, Top, Width, Height);
            _restoreTopmost = Topmost;
            FillCurrentMonitor();
            Topmost = false;                 // unpin so it can sit on a second monitor
            _full = true;
            FullscreenButton.Content = ""; // back-to-window glyph
            FullscreenButton.ToolTip = "Exit fullscreen";
        }
        else
        {
            Left = _restoreBounds.X; Top = _restoreBounds.Y;
            Width = _restoreBounds.Width; Height = _restoreBounds.Height;
            Topmost = _restoreTopmost;
            _full = false;
            FullscreenButton.Content = "";
            FullscreenButton.ToolTip = "Fullscreen";
        }
        ApplyListLayout();   // switch the card flow to match the new mode
        UpdateChrome();
        SaveWindowState();   // persist immediately — a toggle is a deliberate placement choice
    }

    /// <summary>Size the window to the work area of the monitor it sits on.</summary>
    private void FillCurrentMonitor()
    {
        var wa = CurrentWorkArea();
        Left = wa.Left; Top = wa.Top;
        Width = wa.Width; Height = wa.Height;
    }

    /// <summary>The work area of the monitor the window sits on, in DIPs (device px through this window's own
    /// transform, so a scaled monitor measures exactly).</summary>
    private Rect CurrentWorkArea()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var wa = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea; // device px
        double dx = 1, dy = 1;
        var src = PresentationSource.FromVisual(this);
        if (src?.CompositionTarget != null)
        {
            dx = src.CompositionTarget.TransformFromDevice.M11;
            dy = src.CompositionTarget.TransformFromDevice.M22;
        }
        return new Rect(wa.Left * dx, wa.Top * dy, wa.Width * dx, wa.Height * dy);
    }

    // Card design height (App.xaml CardHeight), the card's bottom margin, and the horizontal scrollbar's band —
    // RESERVED always, so the bar appearing or vanishing can never re-trigger the height it depends on.
    private const double CardDesignHeight = 372;
    private const double CardDesignWidth = 344;   // App.xaml CardWidth
    // The card's floor: every row shown, two detail lines. Mastermind.UiProbe measures it and fails when either stops
    // covering the card it lays out.
    public const double MinCardHeight = 312;
    public const double MinCardWidth = 256;
    private const double CardGap = 6;
    private const double CardGapX = 8;            // EventCard's right margin

    // The user's card size from the corner handle, else the design size — never under the floor.
    private double UserCardHeight => Math.Max(_userCardHeight ?? CardDesignHeight, MinCardHeight);
    private double UserCardWidth => Math.Max(_userCardWidth ?? CardDesignWidth, MinCardWidth);

    // The room the cards flow in: the list less its padding and the host's scrollbar gutter — the vertical column in
    // normal mode, the horizontal band in fullscreen, never the bar's drawn thickness — reserved always, so a bar
    // appearing or vanishing never re-flows the cards, and a width that fills a row exactly still fits once it shows.
    private double CardAreaWidth => ListScroller.ActualWidth - ListScroller.Padding.Left - ListScroller.Padding.Right
                                    - (_full ? 0 : SystemParameters.VerticalScrollBarWidth);
    private double CardAreaHeight => ListScroller.ActualHeight - ListScroller.Padding.Top - ListScroller.Padding.Bottom
                                     - (_full ? SystemParameters.HorizontalScrollBarHeight : 0);
    // The widest a card may be — one card filling a row — and fullscreen's tallest — two cards per column.
    private double MaxCardWidth => Math.Floor(CardAreaWidth - CardGapX);
    private double FullscreenMaxCardHeight => Math.Floor(CardAreaHeight / 2 - CardGap);

    /// <summary>
    /// Every card takes the user's size (<see cref="UserCardWidth"/> / <see cref="UserCardHeight"/>). The width is
    /// held to the card area (<see cref="CardAreaWidth"/>), so a card is never cut off — the floor still winning.
    /// Fullscreen always fits TWO cards per column: a height over half the list's height (a 768px laptop, the log
    /// strip open) is capped at half — only the * detail row gives up height, the pinned rows stay put. Driven off the
    /// list's own size, so it follows fullscreen toggles, the log strip and monitor moves alike.
    /// </summary>
    private void UpdateCardHeight()
    {
        double h = UserCardHeight, w = UserCardWidth;
        UpdateMinHeight();
        if (_full && CardAreaHeight > 0) h = Math.Min(h, FullscreenMaxCardHeight);
        if (CardAreaWidth > 0) w = Math.Max(Math.Min(w, MaxCardWidth), MinCardWidth);
        if (!(Resources["CardHeight"] is double cur && cur == h)) Resources["CardHeight"] = h;
        if (!(Resources["CardWidth"] is double curW && curW == w)) Resources["CardWidth"] = w;
    }

    /// <summary>
    /// The panel's floor, once laid out: its fixed rows — the band under the list counted at its full height whether
    /// the big count or the log shows, since both can start hidden — and one whole card, at the smaller of the user's
    /// card height and the design height, so a tall card scrolls rather than forcing a tall window.
    /// </summary>
    private void UpdateMinHeight()
    {
        if (IsLoaded)
            MinHeight = TitleBar.ActualHeight + ListScroller.Padding.Top + Math.Min(UserCardHeight, CardDesignHeight) + CardGap
                        + ListScroller.Padding.Bottom + Math.Max(BigCount.Height, LogPanel.Height) + Footer.ActualHeight;
    }

    private void ListScroller_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateCardHeight();

    /// <summary>
    /// The card flow depends on the mode. Normal: rows (WrapPanel Horizontal) — one card per row in a narrow
    /// window — that scroll down. Fullscreen: column-major (WrapPanel Vertical) — cards fill top→bottom then
    /// spill into the next column, the panel bounded to the viewport height, scrolling sideways. Paired with
    /// the urgency sort this packs the cards that need you into the top-left first.
    /// </summary>
    private void ApplyListLayout()
    {
        bool cols = _full;
        var panel = new FrameworkElementFactory(typeof(WrapPanel));
        panel.SetValue(WrapPanel.OrientationProperty,
            cols ? System.Windows.Controls.Orientation.Vertical : System.Windows.Controls.Orientation.Horizontal);
        EventList.ItemsPanel = new ItemsPanelTemplate(panel);
        ListScroller.VerticalScrollBarVisibility   = cols ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        ListScroller.HorizontalScrollBarVisibility = cols ? ScrollBarVisibility.Auto      : ScrollBarVisibility.Disabled;
        // The viewer draws its bars outside its Padding, so the sideways bar ran window edge to edge while the
        // cards sit inset; its ends take the list's own left and right padding, lining up with the cards.
        ListScroller.ApplyTemplate();
        if (ListScroller.Template.FindName("PART_HorizontalScrollBar", ListScroller)
            is System.Windows.Controls.Primitives.ScrollBar bar)
            bar.Margin = new Thickness(ListScroller.Padding.Left, 0, ListScroller.Padding.Right, 0);
        UpdateCardHeight();
    }

    /// <summary>
    /// Wheel → SIDEWAYS scroll in fullscreen's column-major layout. Normal (single-column) mode is left alone:
    /// it scrolls down, where the default wheel handling is already correct. The why, the tunnelling
    /// requirement and the nested-scroller carve-out all live in <see cref="WheelScroll"/>, which owns the
    /// logic; this is just the wiring.
    /// </summary>
    private void ListScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_full) return;   // normal mode — never read off a scrollbar's mode, which a card handle's drag hides
        if (e.OriginalSource is DependencyObject src
            && WheelScroll.HasScrollableInnerScroller(src, ListScroller)) return;
        ListScroller.ScrollToHorizontalOffset(
            WheelScroll.NextHorizontalOffset(ListScroller.HorizontalOffset, e.Delta));
        e.Handled = true;
    }

    /// <summary>
    /// Navigate to a session: focus its VS Code window + CDP-switch the sidebar. Wired to the card's TITLE
    /// (and the project-name line as the fallback for title-less / placeholder cards) — NOT the whole card,
    /// so reaching into the detail/checkbox/dropdown can't teleport you. e.Handled stops the click from
    /// also reaching anything underneath.
    /// </summary>
    private void Navigate_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AgentEvent ev) return;
        e.Handled = true;
        // We DON'T clear the status here — clicking only sends you there; it clears on a real reply (→ WORKING).

        // We're foreground right now (you just clicked the card), so we're the only one allowed to lift the
        // foreground lock. Grant it to every process BEFORE the async raise: the CDP `Page.bringToFront` runs
        // inside Code.exe, which is NOT foreground while you're in another app, so without this it can only
        // flash the taskbar. The grant stays valid until the foreground changes — long enough for the switch
        // (a few hundred ms out) to land. Covers the title-match fallback path below too.
        Platform.EditorWindows.GrantForeground();

        // Primary path (CDP): match THIS exact session's sidebar, raise its EXACT host window
        // (webview parentId → page target → Page.bringToFront — session-precise, fixes the
        // wrong-same-project-window bug), and switch the sidebar to it. Only when CDP can't see the session
        // (port off, window not open, or an untitled/placeholder row) do we fall back to title-match focus —
        // which is project-precise at best and never deep-links the session as an editor tab.
        if (!string.IsNullOrEmpty(ev.SessionId))
        {
            string sid = ev.SessionId, title = ev.Title, cwd = ev.Cwd, label = ev.DisplayTitle;
            // The session's own window switches its sidebar first — no debug port needed — and the CDP path waits for
            // its answer, at most 2 s (OpenSession's deadline): after a switch it finds the sidebar already there and
            // only raises the window (exact with the port on, by title without it); after none it switches as it
            // always has.
            var host = Clients?.OpenSession(sid);
            var answer = host ?? Task.FromResult<string>(null);
            answer.ContinueWith(a =>
            {
                bool switched = host != null && a.Result == null;
                if (host != null && !switched)
                    Dispatcher.Invoke(() => _log.Add(LogKind.Warn, $"sidebar → {label} : its window did not switch ({a.Result})"));
                CdpSwitcher.TrySwitch(sid, title, focusWindow: true, cwd: cwd).ContinueWith(t =>
                {
                    var o = t.IsFaulted ? new CdpSwitcher.Outcome(CdpSwitcher.Result.NotFound, false) : t.Result;
                    // CDP didn't reach the session (port off / no matching sidebar) → best-effort title focus.
                    // The raise marshals to the UI thread itself; only the log line needs the dispatcher.
                    if (o.Result is CdpSwitcher.Result.PortOff or CdpSwitcher.Result.NotFound)
                    {
                        var raise = Platform.EditorWindows.RaiseProject(cwd);
                        if (raise != RaiseResult.Raised) Dispatcher.Invoke(() => _log.Add(LogKind.Warn, RaiseNote(raise, label)));
                    }
                    var kind = o.Result switch
                    {
                        CdpSwitcher.Result.Switched or CdpSwitcher.Result.AlreadyThere => LogKind.Info,
                        CdpSwitcher.Result.PortOff => switched ? LogKind.Info : LogKind.Warn,
                        _ => LogKind.Drop,
                    };
                    var note = o.Result == CdpSwitcher.Result.PortOff
                        ? (switched ? "switched by its window — raised by title" : "debug port off — focus only")
                        : o.Result.ToString();
                    Dispatcher.Invoke(() =>
                    {
                        _log.Add(kind, $"sidebar → {label} : {note}");
                        LogTitleFallback(o, label);
                    });
                });
            });
        }
        else
        {
            var raise = Platform.EditorWindows.RaiseProject(ev.Cwd);   // untitled / placeholder card — title focus is all we have
            if (raise != RaiseResult.Raised) _log.Add(LogKind.Warn, RaiseNote(raise, ev.DisplayTitle));
        }
    }

    /// <summary>The log line for a window raise that did not land: none matched, or Windows kept it back.</summary>
    internal static string RaiseNote(RaiseResult raise, string label) => raise == RaiseResult.Refused
        ? $"Windows kept the VS Code window back (taskbar flash) · {label}"
        : $"no VS Code window matched · {label}";

    /// <summary>
    /// A session was identified by NAME instead of by id — meaning the React fiber path
    /// (<see cref="CdpJs.SidOf"/>) resolved nothing, i.e. a Claude update moved it. Name matching still works
    /// but is neither rename-proof nor duplicate-proof, so this must never be silent. Logged from the navigate
    /// path only (the most-used action); <see cref="SelectorSelfCheck"/> catches the same drift at startup and on each window's connect, so the
    /// write-side actions don't each re-report it.
    /// </summary>
    private void LogTitleFallback(CdpSwitcher.Outcome outcome, string label)
    {
        if (!outcome.ViaTitle) return;
        _log.Add(LogKind.Warn, $"sidebar → {label} : matched by NAME, not session id — "
                             + "Claude Code changed its panel — update Mastermind");
    }

    /// <summary>
    /// The card's "send a prompt" button → the canned-prompt PICKER (<see cref="PickerWindow"/>): one click only
    /// selects, Send (or Enter) acts, any click outside dismisses — so a slipped click never fires a prompt. The
    /// chosen text is injected into the session's composer and submitted over CDP — no window focus (reply to an
    /// agent without leaving where you are), a hand-typed draft kept and appended to. The session's own
    /// UserPromptSubmit flips the card to WORKING. Session fields are captured at the click, not at the pick.
    /// </summary>
    private void SendMenu_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe || fe.DataContext is not AgentEvent ev || string.IsNullOrEmpty(ev.SessionId)) return;

        string sid = ev.SessionId, title = ev.Title, label = ev.DisplayTitle, cwd = ev.Cwd;
        var picker = new PickerWindow($"Send to {label}", PromptPresets.All, "Send", preset =>
        {
            _log.Add(LogKind.Info, $"send → {label} : \"{preset.Label}\"…");
            CdpInjector.TrySend(sid, title, preset.Text, cwd: cwd).ContinueWith(t =>
            {
                var (kind, note, why, next) = SendOutcome(t.IsFaulted ? CdpInjector.Result.NotFound : t.Result, "send");
                Dispatcher.Invoke(() =>
                {
                    _log.Add(kind, $"send → {label} : {note}");
                    if (why != null) Failed("send", label, note, why, next);
                });
            });
        }) { Owner = this };
        picker.PlaceNear(fe);
        picker.Show();
    }

    // ---- incoming-prompt inbox-card handlers ------------------------------
    private void PromptMove_Click(object s, RoutedEventArgs e) { if (Ctx(s) is {} it) _dispatcher.Transport(it); }
    // Multi-window-same-project: DispatchNew → TryCreateAndSend acts on the FIRST cwd-matching sidebar and logs
    // it. Single window is the normal case. A confirm guards it: the receiving agent reads the file and deletes
    // it, so a slipped click is not undoable.
    private void PromptNew_Click(object s, RoutedEventArgs e)
    {
        if (Ctx(s) is not {} it) return;
        if (!MastermindDialog.Ask(this, "Mastermind — dispatch to a new agent",
                $"Start a new {Paths.Leaf(it.DestRoot)} session and hand it\n\n{it.FileName} ?", "Dispatch")) return;
        _log.Add(LogKind.Info, $"dispatch new · {it.FileName} …");
        Fire(_dispatcher.DispatchNew(it), it);
    }

    // Fire-and-forget a dispatch but OBSERVE faults (finding F): the dispatcher logs its own outcomes; this only
    // surfaces an unexpected throw so it never goes silently unobserved, matching the .ContinueWith pattern the
    // other CDP handlers (SendMenu_Click, Go_Click, …) already use.
    private void Fire(Task t, PromptItem it) => t.ContinueWith(x =>
        { if (x.IsFaulted) Dispatcher.Invoke(() => _log.Add(LogKind.Warn, $"dispatch faulted · {it.FileName} — {x.Exception?.GetBaseException().Message}")); },
        TaskScheduler.Default);
    private void PromptDelete_Click(object s, RoutedEventArgs e) { if (Ctx(s) is {} it) _dispatcher.DeleteInProcess(it); }
    private void PromptBack_Click(object s, RoutedEventArgs e) { if (Ctx(s) is {} it) _dispatcher.BackToInbox(it); }

    /// <summary>Pick one of the dest project's idle agents (not WORKING, not WAITING) in the confirm-before-act
    /// <see cref="PickerWindow"/>, then dispatch to it — the same slip guard as the prompt picker, since the agent
    /// reads the file and deletes it.</summary>
    private void PromptSendMenu_Click(object s, RoutedEventArgs e)
    {
        if (Ctx(s) is not {} it || s is not FrameworkElement fe) return;
        var agents = _store.OpenAgentsForProject(Paths.Key(it.DestRoot));
        if (agents.Count == 0) { _log.Add(LogKind.Drop, $"dispatch · {it.FileName} — no idle agent in {Paths.Leaf(it.DestRoot)}"); return; }

        // One row per agent, matched back by REFERENCE (rows[i] ↔ agents[i]) — never by title, which two agents can
        // share. The preview says what the pick does; the session id is never displayed.
        var rows = agents.Select(x => new PromptPreset(x.DisplayTitle,
            $"{x.DisplayTitle}\n{x.ProjectName} · {x.StatusText.ToLowerInvariant()} · {x.TimeText}\n\n"
            + $"receives: {PromptRoute.DispatchText(it.FileName)}")).ToList();
        var picker = new PickerWindow($"Hand {it.FileName} to…", rows, "Dispatch", pick =>
        {
            int i = rows.FindIndex(r => ReferenceEquals(r, pick));
            if (i < 0) return;
            var a = agents[i];
            _log.Add(LogKind.Info, $"dispatch → {a.DisplayTitle} · {it.FileName} …");
            Fire(_dispatcher.DispatchTo(it, a.SessionId, a.Title), it);
        }) { Owner = this };
        picker.PlaceNear(fe);
        picker.Show();
    }

    private static PromptItem Ctx(object s) => (s as FrameworkElement)?.DataContext as PromptItem;

    /// <summary>
    /// The card's quick replies — `go` (prompts.json <c>go</c>) and `rec` (<c>rec</c>, "as you recommend") — on a card
    /// whose agent has handed you the turn. Two-click guarded (<see cref="ArmOrFire"/>): a slipped click only arms
    /// the button. Sent WHOLE (appendable:false): a hand-typed draft in that composer refuses the send rather than
    /// going out with the reply tacked onto it. The session's own UserPromptSubmit flips the card to WORKING.
    /// </summary>
    private void Go_Click(object sender, RoutedEventArgs e) => SendReply(sender, e, "go", PromptPresets.Go);
    private void Rec_Click(object sender, RoutedEventArgs e) => SendReply(sender, e, "rec", PromptPresets.Rec);

    private void SendReply(object sender, RoutedEventArgs e, string name, string text)
    {
        e.Handled = true;
        if (sender is not System.Windows.Controls.Button b || b.DataContext is not AgentEvent ev
            || string.IsNullOrEmpty(ev.SessionId) || !ArmOrFire(b)) return;
        string sid = ev.SessionId, title = ev.Title, label = ev.DisplayTitle;
        _log.Add(LogKind.Info, $"{name} → {label} …");
        CdpInjector.TrySend(sid, title, text, appendable: false, cwd: ev.Cwd).ContinueWith(t =>
        {
            var (kind, note, why, next) = SendOutcome(t.IsFaulted ? CdpInjector.Result.NotFound : t.Result, "send");
            Dispatcher.Invoke(() =>
            {
                _log.Add(kind, $"{name} → {label} : {note}");
                if (why != null) Failed(name, label, note, why, next);
            });
        });
    }

    // An armed quick-reply button: its disarm timer plus the label + colour to restore — the colour as its LOCAL value,
    // unset when the style supplies it, so a restore never pins a colour over the style's hover.
    private sealed record Armed(DispatcherTimer Timer, object Content, object Foreground);

    /// <summary>
    /// The two-click guard on the one-click senders: the FIRST click arms the button (bright, "go?") for a few seconds
    /// and sends nothing; only a second click on the armed button returns true (fire). Left alone it disarms itself.
    /// Inline rather than a dialog — a deliberate send stays two quick clicks on the same spot, a slip sends nothing.
    /// State lives on the button (<c>Tag</c>), so a card swapped out by a status change simply starts disarmed.
    /// </summary>
    private bool ArmOrFire(System.Windows.Controls.Button b)
    {
        if (b.Tag is Armed armed) { Disarm(b, armed); return true; }
        var a = new Armed(new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) }, b.Content,
            b.ReadLocalValue(System.Windows.Controls.Control.ForegroundProperty));
        a.Timer.Tick += (_, _) => Disarm(b, a);
        b.Tag = a;
        b.Content = $"{a.Content}?";
        b.Foreground = (Brush)FindResource("TextHi");
        a.Timer.Start();
        return false;
    }

    private static void Disarm(System.Windows.Controls.Button b, Armed a)
    {
        a.Timer.Stop();
        if (!ReferenceEquals(b.Tag, a)) return;
        b.Tag = null;
        b.Content = a.Content;
        if (a.Foreground == DependencyProperty.UnsetValue) b.ClearValue(System.Windows.Controls.Control.ForegroundProperty);
        else b.SetValue(System.Windows.Controls.Control.ForegroundProperty, a.Foreground);
    }

    /// <summary>The log line for a composer send — shared by every card action that types into a session (prompt,
    /// go, model switch) — and, for one that did not go, why and what to do next, which the dialog shows.
    /// <paramref name="verb"/> names what a closed debug port stopped.</summary>
    private static (LogKind kind, string note, string why, string next) SendOutcome(CdpInjector.Result r, string verb) => r switch
    {
        CdpInjector.Result.Sent         => (LogKind.Info, "sent", null, null),
        CdpInjector.Result.PortOff      => (LogKind.Warn, $"debug port off — can't {verb}", PortOffWhy(verb), PortOffNext),
        CdpInjector.Result.SwitchFailed => (LogKind.Drop, "session not found in any sidebar",
            "No open Claude panel shows that session.", "Open the session's project window in VS Code, then try again."),
        CdpInjector.Result.NoInput      => (LogKind.Drop, "composer not found (selector drift?)",
            "Claude's panel changed, and Mastermind can't find its message box.", "Type it in the panel yourself until Mastermind is updated."),
        CdpInjector.Result.DraftInWay   => (LogKind.Warn, "unsent text in that composer — send or clear it first",
            "Something is typed in that session's message box, and Mastermind never overwrites it.", "Send or clear what is typed there, then try again."),
        _                                => (LogKind.Drop, "not sent",
            "The send did not go through.", "Try again; if it keeps failing, open the session in VS Code."),
    };

    private static string PortOffWhy(string verb) => $"Mastermind needs VS Code's debug port to {verb}, and it is off.";
    private const string PortOffNext =
        "Turn it on: run the walkthrough Set up Agent Mastermind in VS Code, or set Mastermind: Debug Port, then restart VS Code.";
    private const string NoSessionWhy = "That card has no session id yet.";
    private const string NoSessionNext = "Wait for the session's first event, then try again.";

    /// <summary>A click refused or failed, on screen until read; its log line went first. Queued behind the rest
    /// of the click's work, so a card update lands first and no worker thread waits on the dialog.</summary>
    private void Failed(string action, string label, string note, string why, string next) =>
        Dispatcher.InvokeAsync(() => MastermindDialog.Tell(this, $"{action} → {label}: {note}", why, next));

    /// <summary>#5 — answer one pending permission from the card. allow-once / deny over CDP.</summary>
    private void Allow_Click(object sender, RoutedEventArgs e) => AnswerPermission(sender, e, allow: true);
    private void Deny_Click(object sender, RoutedEventArgs e) => AnswerPermission(sender, e, allow: false);

    /// <summary>
    /// Click the dialog's allow-once (first) or deny (last) button over CDP. A backgrounded permission session
    /// isn't in CDP's target list (see the draft constraint) → fall back to OS-focusing its window so you can
    /// answer it there. Fire-and-forget; outcome to the log. The card flips on its own via the resulting hook
    /// (PostToolUse on allow → WORKING; the next turn on deny).
    /// </summary>
    private void AnswerPermission(object sender, RoutedEventArgs e, bool allow)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not AgentEvent ev) return;
        AnswerPermissionFor(ev, allow);
    }

    /// <summary>Answer a card's pending permission over CDP (shared by the allow/deny buttons and the
    /// auto-allow toggle). No-ops with a log line when the card has no resolved title to match the sidebar by.</summary>
    private void AnswerPermissionFor(AgentEvent ev, bool allow, bool quiet = false)
    {
        if (string.IsNullOrEmpty(ev.SessionId)) { _log.Add(LogKind.Warn, $"can't answer — no session · {ev.ProjectName}"); if (!quiet) Failed(allow ? "allow" : "deny", ev.ProjectName, "no session", NoSessionWhy, NoSessionNext); return; }

        string sid = ev.SessionId, title = ev.Title, cwd = ev.Cwd, label = ev.DisplayTitle, verb = allow ? "allow" : "deny";
        _log.Add(LogKind.Info, $"{verb} → {label} …");
        CdpInjector.TryAnswerPermission(sid, title, allow, cwd).ContinueWith(t =>
        {
            var r = t.IsFaulted ? CdpInjector.PermissionResult.NoDialog : t.Result;
            var (kind, note, why, next) = r switch
            {
                CdpInjector.PermissionResult.Answered     => (LogKind.Info, allow ? "allowed once" : "denied", (string)null, (string)null),
                CdpInjector.PermissionResult.PortOff      => (LogKind.Warn, "debug port off — can't answer", PortOffWhy("answer a permission"), PortOffNext),
                // Log-only: the raised window is the on-screen signal, and a topmost dialog would take the foreground back.
                CdpInjector.PermissionResult.SwitchFailed => (LogKind.Drop, "session not reachable (window backgrounded?) — raising it", (string)null, (string)null),
                _                                          => (LogKind.Drop, "no pending dialog found",
                    "No permission dialog is open in that session — it was answered or closed already.", "Nothing to do; the card catches up on the session's next event."),
            };
            Dispatcher.Invoke(() =>
            {
                if (r == CdpInjector.PermissionResult.SwitchFailed) Platform.EditorWindows.RaiseProject(cwd);
                _log.Add(kind, $"{verb} → {label} : {note}");
                if (why != null && !quiet) Failed(verb, label, note, why, next);
            });
        });
    }

    /// <summary>
    /// The card's auto-allow CheckBox was toggled. The two-way binding has already flipped
    /// <see cref="AgentEvent.AutoAllow"/> (whose setter persisted it to <see cref="AutoAllowStore"/>) by the
    /// time this fires, so the real work here is logging the new state (ON as a warn, since it's a safety-off
    /// switch) plus the already-pending-dialog catch-up below. The <c>e.Handled</c> is the house pattern every
    /// card handler follows, NOT a live guard: navigation moved off the card root onto the title / chip /
    /// project-name elements, none of which is an ancestor of this checkbox, so nothing bubbles anywhere.
    /// </summary>
    private void AutoAllow_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not AgentEvent ev) return;
        _log.Add(ev.AutoAllow ? LogKind.Warn : LogKind.Info,
            $"auto-allow {(ev.AutoAllow ? "ON" : "off")} · {ev.DisplayTitle}");
        // Turning auto-allow ON while a permission is ALREADY pending: the hook can't retro-answer a dialog
        // that's already open, and the manual allow/deny buttons are hidden once auto-allow is ON — so clear
        // the pending one over CDP here, or the card sticks at NEEDS PERMISSION with no way to act from the panel.
        if (ev.AutoAllow && ev.Status == AgentStatus.NeedsPermission)
            AnswerPermissionFor(ev, allow: true, quiet: true);   // the toggle succeeded — a catch-up that cannot answer stays a log line
    }

    /// <summary>
    /// The card's model toggle: inject <c>/model …</c> into this session's composer over CDP — onto the heavy model,
    /// or back to the default. The direction is decided by the model the card shows, so one button is a genuine
    /// two-state control instead of two competing ones. The switch fires PostModelSwitch, whose <c>to_model</c> moves
    /// the card (App.OnEvent → SessionStore.SetHookModel); nothing here flips it, so a send that silently did nothing
    /// leaves the card as it was.
    /// </summary>
    private void ModelToggle_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not AgentEvent ev) return;
        if (string.IsNullOrEmpty(ev.SessionId))
        { _log.Add(LogKind.Warn, $"can't switch model — no session · {ev.ProjectName}"); Failed("model", ev.ProjectName, "no session", NoSessionWhy, NoSessionNext); return; }

        bool toHeavy = !ev.IsHeavy;
        string cmd = toHeavy ? PromptPresets.ModelOn : PromptPresets.ModelOff;
        string sid = ev.SessionId, title = ev.Title, label = ev.DisplayTitle;
        // Going heavy is logged as a Warn so it also pops a toast — it costs real money and is easy to forget.
        _log.Add(toHeavy ? LogKind.Warn : LogKind.Info, $"model → {label} : {cmd} …");

        // appendable:false — /model is a BUILT-IN client command with no prose form (the agent can't switch its
        // own model), so it must go as the whole message: a hand-typed draft in the composer refuses the send
        // (DraftInWay) instead of being overwritten or turning the command into prose.
        CdpInjector.TrySend(sid, title, cmd, appendable: false, cwd: ev.Cwd).ContinueWith(t =>
        {
            var r = t.IsFaulted ? CdpInjector.Result.NotFound : t.Result;
            var (kind, note, why, next) = SendOutcome(r, "switch model");
            Dispatcher.Invoke(() =>
            {
                _log.Add(kind, $"model → {label} : {note}");
                if (why != null) Failed("model", label, note, why, next);
            });
        });
    }

    // ---- close => hide, unless the app is really exiting -------------------
    public void PrepareExit() { _allowClose = true; StopAutoRefresh(); SaveWindowState(); }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }
}
