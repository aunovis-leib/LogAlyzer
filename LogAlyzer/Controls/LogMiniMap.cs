using LogAlyzer.Models;
using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace LogAlyzer.Controls;

public sealed class LogMiniMap : FrameworkElement
{
    public static readonly DependencyProperty EntriesProperty =
        DependencyProperty.Register(
            nameof(Entries),
            typeof(IEnumerable),
            typeof(LogMiniMap),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnEntriesChanged));

    public static readonly DependencyProperty MinimumMarkerHeightProperty =
        DependencyProperty.Register(
            nameof(MinimumMarkerHeight),
            typeof(double),
            typeof(LogMiniMap),
            new FrameworkPropertyMetadata(1.0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SourceListViewProperty =
        DependencyProperty.Register(
            nameof(SourceListView),
            typeof(ListView),
            typeof(LogMiniMap),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSourceListViewChanged));

    /// <summary>
    /// Bump this value whenever the highlight colors of the entries change. The minimap does not
    /// subscribe to every entry (that costs a delegate per entry and O(n) work on every reset),
    /// so this is its only signal that markers need to be redrawn without a collection change.
    /// </summary>
    public static readonly DependencyProperty HighlightsVersionProperty =
        DependencyProperty.Register(
            nameof(HighlightsVersion),
            typeof(int),
            typeof(LogMiniMap),
            new FrameworkPropertyMetadata(0, OnHighlightsVersionChanged));

    private INotifyCollectionChanged? _currentCollection;
    private ListView? _attachedListView;

    // Cached copy of the entries in display order. Rebuilt lazily after a collection change so
    // that rendering and mouse hover do not enumerate the whole (possibly huge) view each time.
    private LogFileEntry[]? _entriesSnapshot;
    private readonly Dictionary<string, SolidColorBrush?> _brushCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _renderRequested;
    private bool _isScrubbing;
    private readonly ToolTip _hoverToolTip = new()
    {
        Placement = PlacementMode.Mouse,
        StaysOpen = true
    };

    public IEnumerable? Entries
    {
        get => (IEnumerable?)GetValue(EntriesProperty);
        set => SetValue(EntriesProperty, value);
    }

    public double MinimumMarkerHeight
    {
        get => (double)GetValue(MinimumMarkerHeightProperty);
        set => SetValue(MinimumMarkerHeightProperty, value);
    }

    public ListView? SourceListView
    {
        get => (ListView?)GetValue(SourceListViewProperty);
        set => SetValue(SourceListViewProperty, value);
    }

    public int HighlightsVersion
    {
        get => (int)GetValue(HighlightsVersionProperty);
        set => SetValue(HighlightsVersionProperty, value);
    }

    public LogMiniMap()
    {
        SizeChanged += (_, _) => RequestRender();
        Loaded += (_, _) =>
        {
            // Unloaded detaches everything; re-attach when the control comes back into the tree.
            AttachToEntries(Entries);
            AttachListView(_attachedListView, SourceListView);
            RequestRender();
        };
        Unloaded += (_, _) => DetachAll();
    }

    /// <summary>
    /// Coalesces repeated invalidations (e.g. during bulk parsing/highlighting)
    /// into a single deferred render pass.
    /// </summary>
    private void RequestRender()
    {
        if (_renderRequested)
        {
            return;
        }

        _renderRequested = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _renderRequested = false;
            InvalidateVisual();
        }));
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        var width = ActualWidth;
        var height = ActualHeight;
        // Also draw while not visible: when the scroll bar shows again, nothing renders a second time.
        if (width <= 0 || height <= 0 || Entries is null)
        {
            return;
        }

        // Ensure the whole minimap area participates in hit testing,
        // even where no colored marker is drawn.
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        var entries = GetEntriesSnapshot();
        if (entries.Length == 0)
        {
            return;
        }

        var drawableHeight = height;
        if (drawableHeight <= 0)
        {
            return;
        }

        var slotHeight = drawableHeight / entries.Length;
        var markerHeight = Math.Max(MinimumMarkerHeight, slotHeight);

        if (slotHeight < 1d)
        {
            RenderDenseMarkers(drawingContext, entries, width, drawableHeight, slotHeight, markerHeight);
            return;
        }

        for (var i = 0; i < entries.Length; i++)
        {
            var colorHex = entries[i].HighlightColor;
            if (string.IsNullOrWhiteSpace(colorHex))
            {
                continue;
            }

            var brush = GetBrush(colorHex);
            if (brush is null)
            {
                continue;
            }

            var y = i * slotHeight;
            var marker = Math.Min(markerHeight, drawableHeight - y);
            if (marker <= 0)
            {
                continue;
            }

            drawingContext.DrawRectangle(brush, null, new Rect(0, y, width, marker));
        }
    }

    /// <summary>
    /// With more entries than pixel rows the markers overlap heavily, and one rectangle per
    /// highlighted entry costs a lot of UI and render thread time without any visible gain.
    /// Instead every pixel row takes the brush of the last marker covering it (the one that was
    /// painted on top before), and runs of equal rows are drawn as a single rectangle.
    /// </summary>
    private void RenderDenseMarkers(
        DrawingContext drawingContext,
        LogFileEntry[] entries,
        double width,
        double height,
        double slotHeight,
        double markerHeight)
    {
        var rowCount = (int)Math.Ceiling(height);
        var rows = new SolidColorBrush?[rowCount];
        string? lastColorHex = null;
        SolidColorBrush? lastBrush = null;

        for (var i = 0; i < entries.Length; i++)
        {
            var colorHex = entries[i].HighlightColor;
            if (string.IsNullOrWhiteSpace(colorHex))
            {
                continue;
            }

            if (!ReferenceEquals(colorHex, lastColorHex))
            {
                lastColorHex = colorHex;
                lastBrush = GetBrush(colorHex);
            }

            if (lastBrush is null)
            {
                continue;
            }

            var top = i * slotHeight;
            var bottom = Math.Min(top + markerHeight, height);
            var lastRow = Math.Min(rowCount - 1, (int)Math.Ceiling(bottom) - 1);
            for (var row = (int)top; row <= lastRow; row++)
            {
                rows[row] = lastBrush;
            }
        }

        var runStart = 0;
        for (var row = 1; row <= rowCount; row++)
        {
            if (row < rowCount && ReferenceEquals(rows[row], rows[runStart]))
            {
                continue;
            }

            if (rows[runStart] is { } runBrush)
            {
                var runBottom = Math.Min(row, height);
                drawingContext.DrawRectangle(runBrush, null, new Rect(0, runStart, width, runBottom - runStart));
            }

            runStart = row;
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);

        _isScrubbing = true;
        CaptureMouse();
        _hoverToolTip.IsOpen = false;

        NavigateToPosition(e.GetPosition(this), selectEntry: true);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (!_isScrubbing)
        {
            return;
        }

        _isScrubbing = false;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        NavigateToPosition(e.GetPosition(this), selectEntry: true);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _isScrubbing = false;
    }

    private void NavigateToPosition(Point position, bool selectEntry)
    {
        var listView = SourceListView ?? _attachedListView;
        if (listView is null)
        {
            return;
        }

        var entries = GetEntriesSnapshot();
        if (entries.Length == 0 || ActualHeight <= 0)
        {
            return;
        }

        var ratio = Math.Clamp(position.Y / ActualHeight, 0d, 1d);
        var targetIndex = (int)Math.Floor(ratio * entries.Length);
        targetIndex = Math.Clamp(targetIndex, 0, entries.Length - 1);
        var targetEntry = entries[targetIndex];

        var scrollViewer = FindVisualChild<ScrollViewer>(listView);
        if (scrollViewer is not null && scrollViewer.ScrollableHeight > 0)
        {
            var offset = ratio * scrollViewer.ScrollableHeight;
            scrollViewer.ScrollToVerticalOffset(offset);
        }
        else
        {
            listView.ScrollIntoView(targetEntry);
        }

        if (selectEntry)
        {
            listView.SelectedItem = targetEntry;
            listView.ScrollIntoView(targetEntry);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_isScrubbing && IsMouseCaptured)
        {
            _hoverToolTip.IsOpen = false;
            NavigateToPosition(e.GetPosition(this), selectEntry: false);
            e.Handled = true;
            return;
        }

        if (!TryGetEntryFromPosition(e.GetPosition(this), out var entry, requireHighlighted: true) || entry is null)
        {
            _hoverToolTip.IsOpen = false;
            return;
        }

        var textPreview = entry.Text;
        if (textPreview.Length > 120)
        {
            textPreview = textPreview[..120] + "…";
        }

        _hoverToolTip.Content = $"Line {entry.LineNumber}\n{entry.DateDisplay}\n{textPreview}";
        _hoverToolTip.PlacementTarget = this;
        _hoverToolTip.IsOpen = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverToolTip.IsOpen = false;
    }

    private bool TryGetEntryFromPosition(Point position, out LogFileEntry? entry, bool requireHighlighted)
    {
        entry = null;

        var entries = GetEntriesSnapshot();
        if (entries.Length == 0)
        {
            return false;
        }

        var topOffset = 0d;
        var drawableHeight = ActualHeight;
        if (drawableHeight <= 0)
        {
            return false;
        }

        var slotHeight = drawableHeight / entries.Length;
        if (slotHeight <= 0)
        {
            return false;
        }

        var relativeY = Math.Clamp(position.Y - topOffset, 0, Math.Max(0, drawableHeight - 0.0001d));

        if (!requireHighlighted)
        {
            var index = (int)(relativeY / slotHeight);
            index = Math.Clamp(index, 0, entries.Length - 1);
            entry = entries[index];
            return true;
        }

        var markerHeight = Math.Max(MinimumMarkerHeight, slotHeight);
        var estimatedIndex = (int)(relativeY / slotHeight);
        estimatedIndex = Math.Clamp(estimatedIndex, 0, entries.Length - 1);

        var searchStart = Math.Max(0, estimatedIndex - 2);
        var searchEnd = Math.Min(entries.Length - 1, estimatedIndex + 2);

        for (var i = searchStart; i <= searchEnd; i++)
        {
            var candidate = entries[i];
            if (string.IsNullOrWhiteSpace(candidate.HighlightColor) || GetBrush(candidate.HighlightColor) is null)
            {
                continue;
            }

            var markerY = i * slotHeight;
            var markerBottom = Math.Min(markerY + markerHeight, drawableHeight);
            if (relativeY >= markerY && relativeY <= markerBottom)
            {
                entry = candidate;
                return true;
            }
        }

        return false;
    }

    private SolidColorBrush? GetBrush(string colorHex)
    {
        if (_brushCache.TryGetValue(colorHex, out var cached))
        {
            return cached;
        }

        SolidColorBrush? brush = null;
        try
        {
            if (ColorConverter.ConvertFromString(colorHex) is Color color)
            {
                brush = new SolidColorBrush(color);
                brush.Freeze();
            }
        }
        catch
        {
        }

        _brushCache[colorHex] = brush;
        return brush;
    }

    private static void OnEntriesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not LogMiniMap miniMap)
        {
            return;
        }

        miniMap.AttachToEntries(e.NewValue as IEnumerable);
        miniMap.RequestRender();
    }

    private static void OnSourceListViewChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not LogMiniMap miniMap)
        {
            return;
        }

        miniMap.AttachListView(e.OldValue as ListView, e.NewValue as ListView);
        miniMap.RequestRender();
    }

    private static void OnHighlightsVersionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LogMiniMap miniMap)
        {
            miniMap.RequestRender();
        }
    }

    // Deliberately no LayoutUpdated subscription: LayoutUpdated fires after every layout pass in
    // the window, and InvalidateVisual itself causes a layout pass, so re-rendering from it formed
    // an endless render loop that kept the UI thread busy even while the application was idle.
    private void AttachListView(ListView? oldListView, ListView? newListView)
    {
        if (oldListView is not null)
        {
            oldListView.Loaded -= SourceListViewOnLayoutChanged;
            oldListView.SizeChanged -= SourceListViewOnLayoutChanged;
        }

        _attachedListView = newListView;

        if (newListView is not null)
        {
            newListView.Loaded += SourceListViewOnLayoutChanged;
            newListView.SizeChanged += SourceListViewOnLayoutChanged;
        }
    }

    private void SourceListViewOnLayoutChanged(object? sender, RoutedEventArgs e)
    {
        RequestRender();
    }

    private void SourceListViewOnLayoutChanged(object? sender, SizeChangedEventArgs e)
    {
        RequestRender();
    }

    private double GetTopOffset()
    {
        var listView = SourceListView ?? _attachedListView;
        if (listView is null)
        {
            return 0;
        }

        var presenter = FindVisualChild<GridViewHeaderRowPresenter>(listView);
        return (presenter?.ActualHeight ?? 0) + listView.BorderThickness.Top + listView.Padding.Top;
    }

    private double GetBottomOffset()
    {
        var listView = SourceListView ?? _attachedListView;
        if (listView is null)
        {
            return 0;
        }

        var horizontalScrollBarHeight = 0d;
        var horizontalScrollBar = FindVisibleHorizontalScrollBar(listView);
        if (horizontalScrollBar is not null)
        {
            horizontalScrollBarHeight = horizontalScrollBar.ActualHeight;
        }

        return horizontalScrollBarHeight + listView.BorderThickness.Bottom + listView.Padding.Bottom;
    }

    private static ScrollBar? FindVisibleHorizontalScrollBar(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollBar scrollBar
                && scrollBar.Orientation == Orientation.Horizontal
                && scrollBar.Visibility == Visibility.Visible
                && scrollBar.ActualHeight > 0)
            {
                return scrollBar;
            }

            var result = FindVisibleHorizontalScrollBar(child);
            if (result is not null)
            {
                return result;
            }
        }

        return null;
    }

    private void AttachToEntries(IEnumerable? entries)
    {
        DetachCollection();
        _entriesSnapshot = null;

        if (entries is INotifyCollectionChanged collectionChanged)
        {
            _currentCollection = collectionChanged;
            _currentCollection.CollectionChanged += OnCollectionChanged;
        }
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _entriesSnapshot = null;
        RequestRender();
    }

    /// <summary>
    /// Returns the entries in display order. The copy is cached while the source raises collection
    /// change notifications; sources that cannot notify are re-read on every call.
    /// </summary>
    private LogFileEntry[] GetEntriesSnapshot()
    {
        if (_entriesSnapshot is not null)
        {
            return _entriesSnapshot;
        }

        var entries = Entries;
        if (entries is null)
        {
            return [];
        }

        var snapshot = entries.OfType<LogFileEntry>().ToArray();
        if (_currentCollection is not null)
        {
            _entriesSnapshot = snapshot;
        }

        return snapshot;
    }

    private void DetachCollection()
    {
        if (_currentCollection is not null)
        {
            _currentCollection.CollectionChanged -= OnCollectionChanged;
            _currentCollection = null;
        }

        _entriesSnapshot = null;
    }

    private void DetachAll()
    {
        _hoverToolTip.IsOpen = false;
        AttachListView(_attachedListView, null);
        DetachCollection();
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed)
            {
                return typed;
            }

            var result = FindVisualChild<T>(child);
            if (result is not null)
            {
                return result;
            }
        }

        return null;
    }
}
