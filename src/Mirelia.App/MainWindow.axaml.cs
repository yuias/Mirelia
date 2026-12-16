using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mirelia.App.Dialogs;
using Mirelia.App.Models;
using Mirelia.App.Services;
using Mirelia.App.ViewModels;
using Mirelia.Library;
using Mirelia.Library.Playlists;

namespace Mirelia.App;

/// <summary>Main shell window; UI-only glue lives here, state in the view-model.</summary>
public partial class MainWindow : Window
{
    private static readonly DataFormat<long[]> TrackIdsFormat =
        DataFormat.CreateInProcessFormat<long[]>("mirelia/track-ids");

    // In-process formats require a reference type; a single-element array
    // carries the one entry id being dragged (mirrors TrackIdsFormat).
    private static readonly DataFormat<long[]> QueueEntryIdFormat =
        DataFormat.CreateInProcessFormat<long[]>("mirelia/queue-entry-id");

    // 6% gray banding reads correctly on both light and dark themes.
    private static readonly Avalonia.Media.IBrush BandingBrush =
        new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromArgb(0x0F, 0x80, 0x80, 0x80));

    // Looked up once; the brush follows the accent colour by itself.
    private readonly Avalonia.Media.IBrush? _nowPlayingRowBrush;

    private Point _dragOrigin;
    private PointerPressedEventArgs? _dragPress;

    // Row under the initial press, and its index once a reorder-eligible
    // drag is armed (null otherwise, including once a drop consumes it).
    private TrackRow? _dragSourceRow;
    private int? _dragSourceIndex;

    // Row whose plain press on an existing multi-selection was withheld from
    // the grid; collapsing to it waits for a release that did not become a drag.
    private TrackRow? _collapseSelectionOnRelease;

    private bool _removingEntries;

    private Point _queueDragOrigin;
    private PointerPressedEventArgs? _queueDragPress;
    private long? _queueDragEntryId;

    // Entry the queue pane last auto-scrolled to. Refreshes rebuild the row
    // objects, so this keys off the entry id to scroll only when playback
    // actually moves — a manual reorder must not yank the scroll position.
    private long? _autoScrolledEntryId;

    // Last known bounds while WindowState was Normal, so a maximized (or
    // minimized) window's transient bounds never get saved in place of the
    // real normal-state geometry to restore next launch.
    private PixelPoint? _normalPosition;
    private Size? _normalClientSize;

    // DataGrid exposes no resize-committed event, so column widths are
    // captured off LayoutUpdated (which fires on every resize drag frame)
    // and debounced: only the settled width, once layout goes quiet, is
    // written through to view settings.
    private readonly DispatcherTimer _columnWidthDebounce;

    // The grid's columns lag the view-model during a view switch (settings
    // load asynchronously), so the scope whose widths the grid currently
    // shows is tracked separately: captures are taken only while grid and
    // view-model agree on the scope, and a capture still pending when the
    // scope flips is flushed to the scope it was taken under — never the
    // one just navigated to.
    private string? _gridScope;
    private IReadOnlyDictionary<string, double> _gridStoredWidths = new Dictionary<string, double>();
    private Dictionary<string, double>? _pendingWidths;

    // The queue pane's column collapses to zero width while the pane is
    // hidden, so the width the user dragged it to is remembered here to be
    // restored on reopen and persisted at exit.
    private double _queuePaneWidth;

    // RowHeight is not an inherited property, unlike FontFamily/FontSize, so
    // it needs to be recomputed and pushed explicitly whenever the font size
    // setting changes.
    private const double BaseFontSize = 14;
    private const double BaseRowHeight = 26;

    /// <summary>Initializes the window.</summary>
    /// <summary>
    /// The toggle-selection modifier the DataGrid itself uses: Cmd on macOS,
    /// Ctrl elsewhere.
    /// </summary>
    private KeyModifiers CommandModifiers =>
        this.GetPlatformSettings()?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;

    public MainWindow()
    {
        InitializeComponent();
        _nowPlayingRowBrush = this.TryFindResource("NowPlayingRowBrush", ActualThemeVariant, out object? tint)
            ? tint as Avalonia.Media.IBrush
            : null;
        RestoreWindowPlacement();
        RestorePaneWidths();

        ApplyFontScaledRowHeight(App.Settings?.Current.FontSize ?? BaseFontSize);
        if (App.Settings is { } settings)
        {
            settings.Changed += s => ApplyFontScaledRowHeight(s.FontSize);
        }

        _columnWidthDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _columnWidthDebounce.Tick += async (_, _) => await FlushPendingWidthsAsync();
        Grid.LayoutUpdated += (_, _) =>
        {
            // No capture while the grid does not represent the view-model's
            // scope (mid view-switch); OnViewSettingsApplied resumes it.
            if (_rebuildingColumns || ViewModel is not { } vm || _gridScope != vm.CurrentScopeKey)
            {
                return;
            }

            _pendingWidths = CaptureColumnWidths();
            _columnWidthDebounce.Stop();
            _columnWidthDebounce.Start();
        };

        // Track normal-state geometry as the window moves/resizes, and
        // persist it (plus maximized state) on close.
        PositionChanged += (_, e) =>
        {
            if (WindowState == WindowState.Normal)
            {
                _normalPosition = e.Point;
            }
        };
        Resized += (_, e) =>
        {
            if (WindowState == WindowState.Normal)
            {
                _normalClientSize = e.ClientSize;
            }
        };
        Closing += OnWindowClosing;

        // Visibility-driven hydration: rows realized by the grid pull their
        // page from the database (see VirtualTrackList). The same hook does
        // row banding by data index — reliable under row recycling, where
        // positional CSS selectors are not.
        Grid.LoadingRow += (_, e) =>
        {
            if (e.Row.DataContext is TrackRow row)
            {
                ViewModel?.Tracks?.NotifyVisible(row.Index);
                ApplyRowBackground(e.Row);
            }
        };

        // Drag source: selected grid rows. The DataGrid marks pointer events
        // handled for its own selection gestures, so observe them anyway.
        Grid.AddHandler(PointerPressedEvent, OnGridPointerPressed, RoutingStrategies.Tunnel);
        Grid.AddHandler(PointerMovedEvent, OnTrackListPointerMoved, RoutingStrategies.Tunnel);
        Grid.AddHandler(PointerReleasedEvent, OnGridPointerReleased, RoutingStrategies.Tunnel);
        BlockList.AddHandler(PointerPressedEvent, OnBlockListPointerPressed, RoutingStrategies.Tunnel);
        BlockList.AddHandler(PointerMovedEvent, OnTrackListPointerMoved, RoutingStrategies.Tunnel);
        BlockList.AddHandler(PointerReleasedEvent, OnBlockListPointerReleased, RoutingStrategies.Tunnel);

        // Tunnel so Delete is seen before the list's own key handling.
        Grid.AddHandler(KeyDownEvent, OnTrackListKeyDown, RoutingStrategies.Tunnel);
        BlockList.AddHandler(KeyDownEvent, OnTrackListKeyDown, RoutingStrategies.Tunnel);

        // Drop targets: playlists take track ids and files, the window takes files.
        PlaylistTreeView.AddHandler(DragDrop.DragOverEvent, OnPlaylistDragOver);
        PlaylistTreeView.AddHandler(DragDrop.DropEvent, OnPlaylistDrop);
        AddHandler(DragDrop.DragOverEvent, OnWindowDragOver);
        AddHandler(DragDrop.DropEvent, OnWindowDrop);

        // The grid is also a drop target on itself: a static playlist in
        // "Playlist Order" accepts its own drag-selected row back to
        // reorder it (see OnTrackListPointerMoved for the gate).
        Grid.AddHandler(DragDrop.DragOverEvent, OnGridDragOver);
        Grid.AddHandler(DragDrop.DropEvent, OnGridDrop);

        // The whole track pane takes Explorer files, so a drop still lands
        // when the grid is empty or the grouped layout is showing.
        TrackPane.AddHandler(DragDrop.DragOverEvent, OnTrackPaneDragOver);
        TrackPane.AddHandler(DragDrop.DropEvent, OnTrackPaneDrop);

        // Queue pane: drag source and drop target are the same list, for
        // in-place reordering.
        QueueList.AddHandler(PointerPressedEvent, OnQueuePointerPressed, RoutingStrategies.Tunnel);
        QueueList.AddHandler(PointerMovedEvent, OnQueuePointerMoved, RoutingStrategies.Tunnel);
        QueueList.AddHandler(DragDrop.DragOverEvent, OnQueueDragOver);
        QueueList.AddHandler(DragDrop.DropEvent, OnQueueDrop);

        // Tree context menus are built in code: the "Move to" submenu is
        // per-node and data-driven, which XAML templates handle poorly.
        PlaylistTreeView.AddHandler(ContextRequestedEvent, OnTreeContextRequested);

        // handledEventsToo: TreeViewItem marks the double tap handled for its
        // own expand/collapse gesture, which would otherwise swallow it.
        PlaylistTreeView.AddHandler(
            DoubleTappedEvent, OnPlaylistTreeDoubleTapped, handledEventsToo: true);

        // Wheel volume. Slider does not handle the wheel itself, so hovering
        // is a plain subscription; the focused-but-elsewhere case has to be
        // caught on the way down, before whatever is under the pointer
        // scrolls instead.
        VolumeSlider.AddHandler(PointerWheelChangedEvent, OnVolumeWheel);
        AddHandler(PointerWheelChangedEvent, OnWindowWheel, RoutingStrategies.Tunnel);

        UpdateLibraryTitle();

        // Columns are data-driven from per-view settings.
        DataContextChanged += (_, _) =>
        {
            if (ViewModel is { } vm)
            {
                RebuildColumns();
                vm.ViewSettingsApplied += OnViewSettingsApplied;
                // LoadingRow does not re-fire for a row that is already
                // realized when its now-playing flag flips.
                vm.NowPlayingTrackChanged += (previous, current) =>
                {
                    RefreshRowBackgrounds();
                    FollowNowPlaying(vm, previous, current);
                };
                vm.LocateRowRequested += index => RevealRow(index, select: true);
                ApplyQueuePaneWidth();
                vm.Queue.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(QueueViewModel.CurrentRow))
                    {
                        ScrollQueueToCurrent(onlyIfNewEntry: true);
                    }
                    else if (args.PropertyName == nameof(QueueViewModel.IsOpen))
                    {
                        CaptureQueuePaneWidth();
                        ApplyQueuePaneWidth();
                        if (vm.Queue.IsOpen)
                        {
                            ScrollQueueToCurrent(onlyIfNewEntry: false);
                        }
                    }
                };
                vm.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MainViewModel.CurrentColumns))
                    {
                        RebuildColumns();
                    }
                    else if (args.PropertyName is nameof(MainViewModel.SortColumnKey)
                        or nameof(MainViewModel.SortDescending))
                    {
                        UpdateSortGlyphs();
                    }
                };
            }
        };
        Grid.ColumnReordered += async (_, _) => await PersistColumnOrderAsync();
    }

    // Banding by data index is reliable under row recycling; the now-playing
    // tint takes precedence over it.
    private void ApplyRowBackground(DataGridRow row)
    {
        row.Background = row.DataContext switch
        {
            TrackRow { IsNowPlaying: true } => _nowPlayingRowBrush,
            TrackRow { Index: var index } when index % 2 == 1 => BandingBrush,
            _ => null,
        };
    }

    private void RefreshRowBackgrounds()
    {
        foreach (DataGridRow row in Grid.GetVisualDescendants().OfType<DataGridRow>())
        {
            ApplyRowBackground(row);
        }
    }

    /// <summary>
    /// Scales the grid row height with the font size so larger text does not
    /// clip, keeping the 26px row height at the default 14pt font size.
    /// </summary>
    private void ApplyFontScaledRowHeight(double fontSize)
        => Grid.RowHeight = Math.Max(BaseRowHeight, Math.Round(BaseRowHeight * fontSize / BaseFontSize));

    // ---- pane widths -----------------------------------------------------

    private const double MinPaneWidth = 150;

    // x:Name on a ColumnDefinition generates no field, so the two resizable
    // pane columns are reached by index (see the note in MainWindow.axaml).
    private ColumnDefinition LeftPaneColumn => PanesGrid.ColumnDefinitions[0];

    private ColumnDefinition QueuePaneColumn => PanesGrid.ColumnDefinitions[4];

    /// <summary>Applies the saved pane widths over the XAML defaults.</summary>
    private void RestorePaneWidths()
    {
        AppSettings settings = App.Settings?.Current ?? new AppSettings();
        LeftPaneColumn.Width = new GridLength(Math.Max(settings.LeftPaneWidth, MinPaneWidth));
        _queuePaneWidth = Math.Max(settings.QueuePaneWidth, MinPaneWidth);
    }

    /// <summary>
    /// Gives the queue column its width while the pane is shown and collapses
    /// it to nothing while it is hidden — a hidden pane must not leave a gap.
    /// The minimum goes with it, since a floored column cannot collapse.
    /// </summary>
    private void ApplyQueuePaneWidth()
    {
        bool open = ViewModel?.Queue.IsOpen ?? false;
        QueuePaneColumn.MinWidth = open ? MinPaneWidth : 0;
        QueuePaneColumn.Width = new GridLength(open ? _queuePaneWidth : 0);
    }

    // Remembers the current queue-pane width, unless the pane is collapsed
    // (its column is zero then, which is not a width worth keeping).
    private void CaptureQueuePaneWidth()
    {
        if (QueuePaneColumn.Width is { IsAbsolute: true, Value: > 0 } width)
        {
            _queuePaneWidth = width.Value;
        }
    }

    // ---- window placement persistence -----------------------------------

    private const double MinNormalWidth = 400;
    private const double MinNormalHeight = 300;

    /// <summary>
    /// Applies saved window geometry over the XAML defaults (first-run
    /// values). Saved bounds are only trusted if they still land on a
    /// connected screen, so an unplugged monitor cannot strand the window
    /// off-screen.
    /// </summary>
    private void RestoreWindowPlacement()
    {
        if (App.Settings?.Current is not
            {
                WindowX: int x, WindowY: int y,
                WindowWidth: double width, WindowHeight: double height,
            } settings)
        {
            return;
        }

        width = Math.Max(width, MinNormalWidth);
        height = Math.Max(height, MinNormalHeight);
        var position = new PixelPoint(x, y);

        if (FitsOnAnyScreen(position, width, height))
        {
            Position = position;
            Width = width;
            Height = height;
            _normalPosition = position;
            _normalClientSize = new Size(width, height);
        }

        // Maximize on top of the restored (or default) normal bounds so
        // un-maximizing later lands on a sane rectangle.
        if (settings.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private bool FitsOnAnyScreen(PixelPoint position, double width, double height)
    {
        IReadOnlyList<Screen>? screens = Screens?.All;
        if (screens is null || screens.Count == 0)
        {
            return true; // No screen info available yet; trust the saved value.
        }

        return screens.Any(screen =>
        {
            var size = new PixelSize(
                (int)Math.Round(width * screen.Scaling),
                (int)Math.Round(height * screen.Scaling));
            return screen.WorkingArea.Intersects(new PixelRect(position, size));
        });
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        // Flush any width resized within the last debounce window; best
        // effort since the process may exit before this write lands.
        _ = FlushPendingWidthsAsync();

        if (App.Settings is not { } settings)
        {
            return;
        }

        // A volume change still inside its debounce window would otherwise be
        // overwritten by the geometry save below with the stale level.
        ViewModel?.Transport.FlushVolume();
        CaptureQueuePaneWidth();

        // Fall back to the current bounds if the window never reported a
        // Normal-state PositionChanged/Resized (e.g. it launched maximized).
        PixelPoint position = _normalPosition ?? Position;
        Size size = _normalClientSize ?? ClientSize;

        settings.Save(settings.Current with
        {
            WindowX = position.X,
            WindowY = position.Y,
            WindowWidth = size.Width,
            WindowHeight = size.Height,
            WindowMaximized = WindowState == WindowState.Maximized,
            LeftPaneWidth = LeftPaneColumn.Width.IsAbsolute
                ? LeftPaneColumn.Width.Value
                : settings.Current.LeftPaneWidth,
            QueuePaneWidth = _queuePaneWidth,
        });
    }

    private bool _rebuildingColumns;

    private void RebuildColumns()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        IReadOnlyList<string> keys = vm.CurrentColumns;

        // Skip no-op rebuilds so a reorder-persist round trip does not reset
        // the grid's column state mid-drag.
        var currentKeys = Grid.Columns
            .OrderBy(c => c.DisplayIndex)
            .Select(c => c.Tag as string)
            .ToList();
        if (currentKeys.SequenceEqual(keys))
        {
            return;
        }

        IReadOnlyDictionary<string, double> widths = vm.CurrentColumnWidths;

        _rebuildingColumns = true;
        try
        {
            Grid.Columns.Clear();
            foreach (string key in keys)
            {
                if (Models.TrackColumns.Find(key) is not { } spec)
                {
                    continue;
                }

                // Once a column has been user-resized it is pinned to that
                // pixel width, even if the registry defines it as star-sized;
                // untouched columns keep following the registry.
                bool resized = widths.TryGetValue(key, out double savedWidth);
                double width = resized ? savedWidth : spec.Width;
                bool isStar = spec.IsStar && !resized;
                DataGridLength gridWidth = isStar
                    ? new DataGridLength(width, DataGridLengthUnitType.Star)
                    : new DataGridLength(width);

                if (spec.Key == "trackno")
                {
                    // SortMemberPath keeps the header sortable: template
                    // columns have no binding to derive it from.
                    Grid.Columns.Add(new DataGridTemplateColumn
                    {
                        Header = spec.Header,
                        Width = gridWidth,
                        Tag = spec.Key,
                        SortMemberPath = spec.Property,
                        CellTemplate = FlatTrackNoCellTemplate,
                    });
                    continue;
                }

                if (spec.Key == "rating")
                {
                    Grid.Columns.Add(new DataGridTemplateColumn
                    {
                        Header = spec.Header,
                        Width = gridWidth,
                        Tag = spec.Key,
                        CellTemplate = RatingCellTemplate,
                    });
                    continue;
                }

                Grid.Columns.Add(new DataGridTextColumn
                {
                    Header = spec.Header,
                    Binding = new Avalonia.Data.Binding(spec.Property),
                    Width = gridWidth,
                    Tag = spec.Key,
                });
            }
        }
        finally
        {
            _rebuildingColumns = false;
        }

        UpdateSortGlyphs();
    }

    // Built once and shared by every rating cell: each star's glyph is a
    // property binding (not a value captured at build time), so recycled
    // cells stay correct across virtualization and an in-place rating edit
    // repaints through TrackRow's own INPC rather than needing a rebuild.
    private static readonly IDataTemplate RatingCellTemplate = BuildRatingCellTemplate();

    /// <summary>
    /// The rating cell template, exposed so the grouped layout's row template
    /// can reuse it instead of growing a second star cell that drifts from
    /// this one.
    /// </summary>
    public static IDataTemplate RatingCell => RatingCellTemplate;

    private static readonly IDataTemplate GroupedTrackNoCellTemplate =
        BuildTrackNoCellTemplate(
            HorizontalAlignment.Right, new Thickness(0, 0, 10, 0),
            textOpacity: 0.5, iconOpacity: 0.85, fontSize: 12);

    // The flat grid's "#" column.
    private static readonly IDataTemplate FlatTrackNoCellTemplate =
        BuildTrackNoCellTemplate(HorizontalAlignment.Left, new Thickness(12, 0, 12, 0));

    /// <summary>
    /// The grouped layout's "#" cell: the track number, or a play/pause glyph
    /// while the row holds the audible track. Exposed for the row template in
    /// XAML, like <see cref="RatingCell"/>.
    /// </summary>
    public static IDataTemplate TrackNoCell => GroupedTrackNoCellTemplate;

    private const string PlayIconData = "M6,4 L20,12 6,20 Z";
    private const string PauseIconData = "M5,4 H9.5 V20 H5 Z M14.5,4 H19 V20 H14.5 Z";

    // One builder for both layouts so the glyph swap cannot drift between
    // them. Visibility comes from TrackRow's own flags, so recycled cells stay
    // correct without a rebuild.
    private static IDataTemplate BuildTrackNoCellTemplate(
        HorizontalAlignment alignment, Thickness margin,
        double textOpacity = 1, double iconOpacity = 1, double? fontSize = null)
    {
        return new FuncDataTemplate<TrackRow>((_, _) =>
        {
            var number = new TextBlock
            {
                HorizontalAlignment = alignment,
                Margin = margin,
                Opacity = textOpacity,
            };
            if (fontSize is { } size)
            {
                number.FontSize = size;
            }

            number.Bind(TextBlock.TextProperty, new Binding(nameof(TrackRow.TrackNo)));
            number.Bind(
                Visual.IsVisibleProperty,
                new Binding(nameof(TrackRow.IsNowPlaying)) { Converter = Avalonia.Data.Converters.BoolConverters.Not });

            var panel = new Panel { VerticalAlignment = VerticalAlignment.Center };
            panel.Children.Add(number);
            panel.Children.Add(BuildNowPlayingIcon(
                PlayIconData, nameof(TrackRow.IsNowPlayingActive), alignment, margin, iconOpacity));
            panel.Children.Add(BuildNowPlayingIcon(
                PauseIconData, nameof(TrackRow.IsNowPlayingPaused), alignment, margin, iconOpacity));
            return panel;
        });
    }

    private static PathIcon BuildNowPlayingIcon(
        string data, string visibleProperty, HorizontalAlignment alignment,
        Thickness margin, double opacity)
    {
        var icon = new PathIcon
        {
            Data = Avalonia.Media.Geometry.Parse(data),
            Width = 10,
            Height = 10,
            HorizontalAlignment = alignment,
            Margin = margin,
            Opacity = opacity,
        };
        icon.Bind(Visual.IsVisibleProperty, new Binding(visibleProperty));
        return icon;
    }

    // Unrated cells render as empty text, so the glyphs carry a fixed width
    // to keep both the hover target and the column alignment.
    private const double RatingStarWidth = 14;

    private static IDataTemplate BuildRatingCellTemplate()
    {
        return new FuncDataTemplate<TrackRow>((_, _) =>
        {
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,

                // A panel without a background is not hit-testable, and the
                // cell's hover state is what reveals an unrated row's stars.
                Background = Avalonia.Media.Brushes.Transparent,
            };
            for (int star = 1; star <= 5; star++)
            {
                var glyph = new TextBlock
                {
                    FontSize = 13,
                    Width = RatingStarWidth,
                    TextAlignment = Avalonia.Media.TextAlignment.Center,
                    Tag = star,
                    Cursor = new Cursor(StandardCursorType.Hand),
                };

                // The cell's own hover state is a second input: it is what
                // reveals the stars of an unrated row (see the converter).
                var text = new MultiBinding
                {
                    Converter = RatingStarConverter.Instance,
                    ConverterParameter = star,
                    Bindings =
                    {
                        new Binding(nameof(TrackRow.Rating)),
                        new Binding(nameof(InputElement.IsPointerOver)) { Source = panel },
                    },
                };
                glyph.Bind(TextBlock.TextProperty, text);
                glyph.PointerPressed += OnRatingStarPressed;
                panel.Children.Add(glyph);
            }

            return panel;
        });
    }

    /// <summary>
    /// Click on star N sets the row's rating to N stars; clicking the
    /// currently-set star again clears it to unrated. Writes go straight to
    /// <see cref="App.Library"/> from here (not through the view-model) per
    /// the "UI-only glue in code-behind" rule at the top of this class.
    /// </summary>
    private static async void OnRatingStarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: TrackRow row, Tag: int clicked }
            || App.Library is not { } library)
        {
            return;
        }

        // Consume the press so it neither arms the grid's row-drag gesture
        // nor reaches the DataGrid's own row-selection handling.
        e.Handled = true;

        int newStars = row.Rating == clicked ? 0 : clicked;

        // Optimistic: TrackRow.Rating is an [ObservableProperty], so this
        // repaints the bound star glyphs immediately, in place, without
        // waiting on the write or reloading the page.
        row.Rating = newStars;
        await library.SetTrackRatingAsync(row.Id, newStars == 0 ? null : newStars * 20);
    }

    /// <summary>
    /// A group block was realized: hydrate its rows. This is the grouped
    /// layout's counterpart to the grid's LoadingRow hook — recycled
    /// containers get a fresh block here, which an attach event would miss.
    /// </summary>
    private void OnBlockPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (ViewModel?.GroupedTracks is { } blocks && e.Index < blocks.Count)
        {
            blocks[e.Index].NotifyVisible();
        }
    }

    /// <summary>
    /// A block scrolled out and its container is being recycled: free the
    /// cover. Skia's pixel buffers are native memory the GC cannot size, so
    /// without this every block ever shown keeps its pixels for the life of
    /// the view.
    /// </summary>
    private void OnBlockClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (e.Container.DataContext is TrackGroupBlock block)
        {
            block.ReleaseCover();
        }
    }

    /// <summary>
    /// Header click: sorting is routed through SQL (§7.2), never the
    /// grid's collection view — Handled suppresses the in-memory sort.
    /// </summary>
    private void OnGridSorting(object? sender, DataGridColumnEventArgs e)
    {
        e.Handled = true;
        if (e.Column.Tag is string key && ViewModel is { } vm)
        {
            _ = vm.CycleColumnSortAsync(key);
        }
    }

    private void UpdateSortGlyphs()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        foreach (DataGridColumn column in Grid.Columns)
        {
            if (column.Tag is not string key || Models.TrackColumns.Find(key) is not { } spec)
            {
                continue;
            }

            column.Header = key == vm.SortColumnKey
                ? spec.Header + (vm.SortDescending ? " ▼" : " ▲")
                : spec.Header;
        }
    }

    private async Task PersistColumnOrderAsync()
    {
        if (_rebuildingColumns || ViewModel is not { } vm)
        {
            return;
        }

        var keys = Grid.Columns
            .OrderBy(c => c.DisplayIndex)
            .Select(c => c.Tag as string)
            .OfType<string>()
            .ToList();
        if (keys.Count > 0)
        {
            await vm.SetColumnsAsync(keys);
        }
    }

    // A user resize turns a column's Width into a pixel DataGridLength, so
    // still-star columns are ones the user never touched: skip them,
    // otherwise the first settle would pin them at the current window width
    // and they would stop stretching.
    private Dictionary<string, double> CaptureColumnWidths()
        => Grid.Columns
            .Where(c => c.Tag is string && c.ActualWidth > 0
                && c.Width.UnitType != DataGridLengthUnitType.Star)
            .ToDictionary(c => (string)c.Tag!, c => c.ActualWidth);

    /// <summary>
    /// Persists the pending width capture under the scope it was taken for,
    /// merged over that scope's stored widths so columns hidden from the
    /// current view keep their saved width.
    /// </summary>
    private async Task FlushPendingWidthsAsync()
    {
        _columnWidthDebounce.Stop();
        if (_pendingWidths is not { } pending)
        {
            return;
        }

        _pendingWidths = null;
        if (_gridScope is not { } scope || ViewModel is not { } vm)
        {
            return;
        }

        var merged = new Dictionary<string, double>(_gridStoredWidths);
        foreach ((string key, double width) in pending)
        {
            merged[key] = width;
        }

        if (!WidthsEqual(merged, _gridStoredWidths))
        {
            _gridStoredWidths = merged;
            await vm.SaveColumnWidthsAsync(scope, merged);
        }
    }

    /// <summary>
    /// Re-syncs grid column state after a view's settings were applied:
    /// flushes any capture still owed to the previous view, rebuilds or
    /// re-widths the columns, and re-arms capture for the new scope.
    /// </summary>
    private async void OnViewSettingsApplied()
    {
        await FlushPendingWidthsAsync();
        RebuildColumns();
        ApplyColumnWidths();
        if (ViewModel is { } vm)
        {
            _gridScope = vm.CurrentScopeKey;
            _gridStoredWidths = vm.CurrentColumnWidths;
        }
    }

    /// <summary>
    /// Applies the view-model's widths to the existing columns without a
    /// rebuild: saved widths pin columns to pixels, unsaved columns return
    /// to registry sizing. Needed on view switches where the column set is
    /// unchanged and <see cref="RebuildColumns"/> short-circuits.
    /// </summary>
    private void ApplyColumnWidths()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        IReadOnlyDictionary<string, double> widths = vm.CurrentColumnWidths;
        _rebuildingColumns = true;
        try
        {
            foreach (DataGridColumn column in Grid.Columns)
            {
                if (column.Tag is not string key || Models.TrackColumns.Find(key) is not { } spec)
                {
                    continue;
                }

                bool resized = widths.TryGetValue(key, out double saved);
                DataGridLength target = resized || !spec.IsStar
                    ? new DataGridLength(resized ? saved : spec.Width)
                    : new DataGridLength(spec.Width, DataGridLengthUnitType.Star);
                if (column.Width.UnitType != target.UnitType
                    || Math.Abs(column.Width.Value - target.Value) > 0.5)
                {
                    column.Width = target;
                }
            }
        }
        finally
        {
            _rebuildingColumns = false;
        }
    }

    private static bool WidthsEqual(IReadOnlyDictionary<string, double> a, IReadOnlyDictionary<string, double> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        // Sub-pixel drift from layout rounding should not trigger a write.
        const double tolerance = 0.5;
        return a.All(pair => b.TryGetValue(pair.Key, out double other)
            && Math.Abs(pair.Value - other) < tolerance);
    }

    private void OnGridMenuOpened(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        RemoveFromPlaylistMenu.IsVisible = vm.IsStaticPlaylistView;
        RemoveFromPlaylistMenu.IsEnabled = Grid.SelectedItems is { Count: > 0 };

        ColumnsMenu.Items.Clear();
        foreach (Models.ColumnSpec spec in Models.TrackColumns.All)
        {
            bool visible = vm.CurrentColumns.Contains(spec.Key);
            var item = new MenuItem
            {
                Header = spec.Header,
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = visible,
                StaysOpenOnClick = true,
            };
            string key = spec.Key;
            item.Click += async (_, _) =>
            {
                List<string> keys = [.. vm.CurrentColumns];
                if (!keys.Remove(key))
                {
                    keys.Add(key); // new columns append at the end
                }

                await vm.SetColumnsAsync(keys);
                item.IsChecked = vm.CurrentColumns.Contains(key);
            };
            ColumnsMenu.Items.Add(item);
        }

        // "Default" is the Music view's state (the built-in registry for
        // the Music view itself); resetting clears this view's saved
        // columns and widths so it falls back to that. Only this view —
        // View ▸ Columns has the all-views reset.
        ColumnsMenu.Items.Add(new Separator());
        var reset = new MenuItem { Header = "Reset This View to Default" };
        reset.Click += async (_, _) =>
        {
            DiscardPendingWidths();
            await vm.ResetColumnsToDefaultAsync();
        };
        ColumnsMenu.Items.Add(reset);
    }

    private async void OnClearCoverCacheClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            await vm.DiscardCoverCacheAsync();
        }
    }

    private async void OnResetAllColumnsClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            DiscardPendingWidths();
            await vm.ResetAllColumnsToDefaultAsync();
        }
    }

    private async void OnApplyMusicColumnsClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            DiscardPendingWidths();
            await vm.ApplyMusicColumnsEverywhereAsync();
        }
    }

    // A capture still pending from a just-made resize would be re-persisted
    // right after a reset; the reset supersedes it.
    private void DiscardPendingWidths()
    {
        _pendingWidths = null;
        _columnWidthDebounce.Stop();
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    // Both layouts answer "what is selected" through these two, so the
    // context-menu handlers below work in either without knowing which is up.
    private long[] SelectedTrackIds()
        => ViewModel is { IsFlatLayout: false } grouped
            ? grouped.BlockSelectedIds
            : Grid.SelectedItems is { } items
                ? [.. items.OfType<TrackRow>().OrderBy(r => r.Index).Select(r => r.Id)]
                : [];

    private int SelectedRowIndex()
        => ViewModel is { IsFlatLayout: false } grouped
            ? grouped.BlockSelectedIndex
            : Grid.SelectedIndex;

    // The flat grid in Playlist Order removes by entry position. Every other
    // view of a static playlist has rows that carry track ids only, so it
    // removes by id.
    private async Task RemoveSelectedFromPlaylistAsync()
    {
        // A repeated Delete would otherwise resend this selection against the
        // list the first removal is about to replace.
        if (_removingEntries || ViewModel is not { IsStaticPlaylistView: true } vm)
        {
            return;
        }

        _removingEntries = true;
        try
        {
            if (vm.CanRemoveFromStaticPlaylist)
            {
                await RemoveSelectedByPositionAsync(vm);
            }
            else
            {
                await RemoveSelectedByIdAsync(vm);
            }
        }
        finally
        {
            _removingEntries = false;
        }
    }

    /// <summary>
    /// Scrolls the current view to the row at <paramref name="rowIndex"/>,
    /// optionally making it the only selected row.
    /// </summary>
    private void RevealRow(int rowIndex, bool select)
    {
        if (ViewModel is not { Tracks: { } tracks } vm || rowIndex < 0 || rowIndex >= tracks.Count)
        {
            return;
        }

        TrackRow row = tracks[rowIndex];
        if (vm.IsFlatLayout)
        {
            if (select)
            {
                // Assigning the current SelectedItem again is a no-op and would
                // keep the rest of a multi-row selection.
                Grid.SelectedItems.Clear();
                Grid.SelectedItem = row;
                Grid.Focus();
            }

            // The selection may have just changed and the grid has not laid out yet.
            Dispatcher.UIThread.Post(
                () =>
                {
                    if (ReferenceEquals(ViewModel?.Tracks, tracks))
                    {
                        Grid.ScrollIntoView(row, null);
                    }
                },
                DispatcherPriority.Loaded);
            return;
        }

        if (vm.GroupedTracks is not { } blocks)
        {
            return;
        }

        int blockIndex = TrackGroupBlocks.IndexOfBlockContaining(blocks, rowIndex);
        if (blockIndex < 0)
        {
            return;
        }

        if (select)
        {
            vm.SelectBlockRow(rowIndex, toggle: false, extend: false);
            BlockList.Focus();
        }

        Avalonia.Controls.Grid? FindRealizedRow() => BlockList.GetVisualDescendants()
            .OfType<Avalonia.Controls.Grid>()
            .FirstOrDefault(g => g.Classes.Contains("trackrow") && ReferenceEquals(g.DataContext, row));

        // A realized row is scrolled to directly: scrolling to the block first
        // would align a tall album's top to the viewport and then jump back.
        if (FindRealizedRow() is { } realized)
        {
            realized.BringIntoView();
            return;
        }

        // Only the block's top comes into view, and an album can be taller
        // than the viewport, so the row itself is brought in once the block
        // has been realized.
        BlockList.ScrollIntoView(blockIndex);
        Dispatcher.UIThread.Post(
            () =>
            {
                if (ReferenceEquals(ViewModel?.Tracks, tracks))
                {
                    FindRealizedRow()?.BringIntoView();
                }
            },
            DispatcherPriority.Background);
    }

    private void FollowNowPlaying(MainViewModel vm, long? previous, long? current)
    {
        if (previous is not { } previousId || current is not { } currentId || previousId == currentId)
        {
            return;
        }

        // Follow only when the old row was on screen, so a user who scrolled
        // away is not pulled back. The rows are already re-flagged here, so
        // the old row is found by id and position, never by its flag.
        int at = FindVisibleRowIndex(previousId);
        if (at < 0 || vm.Tracks is not { } tracks)
        {
            return;
        }

        // A copy of the new track that is already on screen needs no scrolling,
        // and the nearest-copy search below could pick one far away.
        if (FindVisibleRowIndex(currentId) >= 0)
        {
            return;
        }

        int target = tracks.IndexOf(currentId, at);
        if (target >= 0)
        {
            RevealRow(target, select: false);
        }
    }

    /// <summary>
    /// Returns the index of a realized row showing <paramref name="trackId"/>
    /// that lies inside the viewport of the current layout, or -1.
    /// </summary>
    private int FindVisibleRowIndex(long trackId)
    {
        if (ViewModel is not { Tracks: { } tracks } vm)
        {
            return -1;
        }

        Visual? viewport;
        IEnumerable<Control> candidates;
        if (vm.IsFlatLayout)
        {
            viewport = Grid.GetVisualDescendants().OfType<DataGridRowsPresenter>().FirstOrDefault();
            candidates = Grid.GetVisualDescendants().OfType<DataGridRow>();
        }
        else
        {
            viewport = BlockList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            candidates = BlockList.GetVisualDescendants()
                .OfType<Avalonia.Controls.Grid>()
                .Where(g => g.Classes.Contains("trackrow"));
        }

        if (viewport is null)
        {
            return -1;
        }

        var viewportRect = new Rect(viewport.Bounds.Size);
        int found = -1;
        foreach (Control candidate in candidates)
        {
            // Recycled DataGrid rows can linger detached or hidden, and
            // containers may still hold rows from a previous list.
            if (candidate.DataContext is not TrackRow row
                || row.Id != trackId
                || row.Index >= tracks.Count
                || !ReferenceEquals(tracks[row.Index], row)
                || !candidate.IsEffectivelyVisible
                || candidate.TransformToVisual(viewport) is not { } transform)
            {
                continue;
            }

            Rect visible = new Rect(candidate.Bounds.Size).TransformToAABB(transform).Intersect(viewportRect);
            if (visible.Width * visible.Height > 0 && (found < 0 || row.Index < found))
            {
                found = row.Index;
            }
        }

        return found;
    }

    // Rows are read straight from the grid rather than through SelectedTrackIds,
    // which drops the row index that identifies a duplicate entry.
    private async Task RemoveSelectedByPositionAsync(MainViewModel vm)
    {
        if (Grid.SelectedItems is not { } items)
        {
            return;
        }

        List<PlaylistEntryRef> entries =
            [.. items.OfType<TrackRow>()
                .Select(r => new PlaylistEntryRef(r.Index, r.Id))
                .OrderBy(e => e.Position)];
        if (entries.Count == 0)
        {
            return;
        }

        int first = entries[0].Position;
        bool removed = await vm.RemoveStaticPlaylistEntriesAsync(entries);
        if (removed && vm.Tracks is { Count: > 0 } tracks)
        {
            int index = Math.Min(first, tracks.Count - 1);
            Grid.SelectedIndex = index;

            // The grid has not laid out the replaced list yet.
            TrackRow row = tracks[index];
            Dispatcher.UIThread.Post(() => Grid.ScrollIntoView(row, null), DispatcherPriority.Loaded);
        }

        // Keeps the next Delete press working after the list was replaced.
        Grid.Focus();
    }

    // SelectedTrackIds yields one id per selected row in both layouts, so
    // duplicate rows count separately, as the store's multiset expects.
    private async Task RemoveSelectedByIdAsync(MainViewModel vm)
    {
        long[] ids = SelectedTrackIds();
        if (ids.Length == 0)
        {
            return;
        }

        await vm.RemoveStaticPlaylistOccurrencesAsync(ids);

        // The replaced list starts with no selection; focus keeps Delete working.
        if (vm.IsFlatLayout)
        {
            Grid.Focus();
        }
        else
        {
            BlockList.Focus();
        }
    }

    private async void OnRemoveFromPlaylistClick(object? sender, RoutedEventArgs e)
        => await RemoveSelectedFromPlaylistAsync();

    private void OnBlockMenuOpened(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        RemoveFromBlockPlaylistMenu.IsVisible = vm.IsStaticPlaylistView;
        RemoveFromBlockPlaylistMenu.IsEnabled = vm.BlockSelectedIds.Length > 0;
    }

    /// <summary>
    /// Whether <paramref name="key"/> is the key that deletes the selection.
    /// The key labelled "delete" on a Mac keyboard sends Backspace.
    /// </summary>
    private static bool IsDeleteKey(Key key) =>
        key == Key.Delete || (OperatingSystem.IsMacOS() && key == Key.Back);

    // Shared by the grid and the grouped block list; the search box and the
    // queue have their own key handling and never reach this.
    private async void OnTrackListKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsDeleteKey(e.Key)
            || e.KeyModifiers != KeyModifiers.None
            || ViewModel is not { IsStaticPlaylistView: true })
        {
            return;
        }

        e.Handled = true;
        await RemoveSelectedFromPlaylistAsync();
    }

    // ---- playback ------------------------------------------------------

    private async void OnGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        // A double-click on a column header is never a "play" gesture; on a
        // resize edge it auto-fits the adjacent column instead.
        if (e.Source is Visual source
            && source.FindAncestorOfType<DataGridColumnHeader>(includeSelf: true) is { } header)
        {
            e.Handled = true;
            AutoFitColumnFromHeaderEdge(header, e.GetPosition(header).X);
            return;
        }

        if (ViewModel is { } vm && Grid.SelectedIndex >= 0)
        {
            await vm.PlayRowAsync(Grid.SelectedIndex);
        }
    }

    /// <summary>
    /// Explorer-style auto-fit: a double-click near a header's right edge
    /// (or the left edge, meaning the previous column's right edge) sizes
    /// that column to its realized content and pins the result as a pixel
    /// width, which the normal capture path then persists.
    /// </summary>
    private void AutoFitColumnFromHeaderEdge(DataGridColumnHeader header, double x)
    {
        // Match the header's resize hot zone so the same spot that starts a
        // resize drag also accepts the double-click.
        const double edgeSlop = 6;

        var ordered = Grid.Columns.OrderBy(c => c.DisplayIndex).ToList();
        int index = ordered.FindIndex(c => Equals(c.Header, header.Content));
        DataGridColumn? column = index < 0
            ? null
            : x >= header.Bounds.Width - edgeSlop
                ? ordered[index]
                : x <= edgeSlop && index > 0
                    ? ordered[index - 1]
                    : null;
        if (column is null)
        {
            return;
        }

        // Let Auto sizing measure the realized cells, then freeze the result
        // as a pixel width so virtualization cannot re-grow it later.
        column.Width = DataGridLength.Auto;
        Grid.UpdateLayout();
        column.Width = new DataGridLength(Math.Max(column.ActualWidth, 24));
    }

    private async void OnPlaySelectedClick(object? sender, RoutedEventArgs e)
    {
        int index = SelectedRowIndex();
        if (ViewModel is { } vm && index >= 0)
        {
            await vm.PlayRowAsync(index);
        }
    }

    // ---- grouped layout --------------------------------------------------

    private void OnBlockRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is not { } vm || sender is not Control { DataContext: TrackRow row } control)
        {
            return;
        }

        // A right-click inside an existing selection opens the menu for all
        // of it rather than collapsing it to the row under the pointer.
        PointerPointProperties button = e.GetCurrentPoint(control).Properties;
        if (button.IsRightButtonPressed && vm.IsBlockRowSelected(row.Index))
        {
            return;
        }

        ArmBlockDrag(e, row);

        // As in the flat grid: collapsing on press would leave a drag of
        // several rows carrying only one, so a plain press inside a
        // multi-selection collapses on release instead.
        if (button.IsLeftButtonPressed
            && (e.KeyModifiers & (CommandModifiers | KeyModifiers.Shift)) == 0
            && vm.IsBlockRowSelected(row.Index)
            && vm.BlockSelectedIds.Length > 1)
        {
            _collapseSelectionOnRelease = row;
            return;
        }

        vm.SelectBlockRow(
            row.Index,
            e.KeyModifiers.HasFlag(CommandModifiers),
            e.KeyModifiers.HasFlag(KeyModifiers.Shift));
    }

    private async void OnBlockRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is { } vm && sender is Control { DataContext: TrackRow row })
        {
            e.Handled = true;
            await vm.PlayRowAsync(row.Index);
        }
    }

    private void OnBlockHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is { } vm && sender is Control { DataContext: TrackGroupBlock block })
        {
            vm.SelectBlockRange(block.StartIndex, block.Count);
            ArmBlockDrag(e, row: null);
        }
    }

    private void ArmBlockDrag(PointerPressedEventArgs e, TrackRow? row)
    {
        _dragSourceRow = row;
        _dragOrigin = e.GetPosition(this);
        _dragPress = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ? e : null;
    }

    private async void OnBlockHeaderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is { } vm && sender is Control { DataContext: TrackGroupBlock block })
        {
            e.Handled = true;
            await vm.PlayRowAsync(block.StartIndex);
        }
    }

    private async void OnPlayNextClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            await vm.PlayNextAsync(SelectedTrackIds());
        }
    }

    private async void OnAddToQueueClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            await vm.AddToQueueAsync(SelectedTrackIds());
        }
    }

    // ---- queue pane ------------------------------------------------------

    private async void OnClearQueueClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            await vm.Queue.ClearAsync();
        }
    }

    /// <summary>
    /// Keeps the audible entry visible in the queue pane. With
    /// <paramref name="onlyIfNewEntry"/>, refreshes that merely rebuild the
    /// rows (reorder, remove) do not yank the user's scroll position.
    /// </summary>
    private void ScrollQueueToCurrent(bool onlyIfNewEntry)
    {
        if (ViewModel?.Queue is not { IsOpen: true, CurrentRow: { } row })
        {
            return;
        }

        if (onlyIfNewEntry && _autoScrolledEntryId == row.EntryId)
        {
            return;
        }

        _autoScrolledEntryId = row.EntryId;

        // The rows were only just added (or the pane only just shown), so the
        // list has no realized containers to scroll to yet — scrolling now is
        // silently dropped when the pane was empty beforehand. Background
        // priority runs after the pending layout pass.
        Dispatcher.UIThread.Post(
            () =>
            {
                // Playback may have moved on again while this was queued.
                if (ViewModel?.Queue is { IsOpen: true, CurrentRow: { } target }
                    && target.EntryId == row.EntryId)
                {
                    QueueList.ScrollIntoView(target);
                }
            },
            DispatcherPriority.Background);
    }

    /// <summary>
    /// A queue row was realized: hydrate its page. The queue pane virtualizes
    /// the same way the track grid does, because a queue is as long as the
    /// view it was started from.
    /// </summary>
    private void OnQueueRowPrepared(object? sender, ContainerPreparedEventArgs e)
        => ViewModel?.Queue.Rows?.NotifyVisible(e.Index);

    private async void OnQueueDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is { } vm && QueueList.SelectedItem is QueueRowViewModel row)
        {
            await vm.Queue.PlayAsync(row.EntryId);
        }
    }

    private async void OnQueuePlayClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && QueueList.SelectedItem is QueueRowViewModel row)
        {
            await vm.Queue.PlayAsync(row.EntryId);
        }
    }

    private async void OnQueueRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm || QueueList.SelectedItems is not { } items)
        {
            return;
        }

        foreach (QueueRowViewModel row in items.OfType<QueueRowViewModel>().ToList())
        {
            await vm.Queue.RemoveAsync(row.EntryId);
        }
    }

    private async void OnQueueKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsDeleteKey(e.Key) || ViewModel is not { } vm || QueueList.SelectedItems is not { } items)
        {
            return;
        }

        e.Handled = true;
        foreach (QueueRowViewModel row in items.OfType<QueueRowViewModel>().ToList())
        {
            await vm.Queue.RemoveAsync(row.EntryId);
        }
    }

    // Drag source: the row under the initial press, identified by its
    // stable entry id (not its position, which is about to move).
    private void OnQueuePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        QueueRowViewModel? row = (e.Source as Visual)?
            .GetSelfAndVisualAncestors()
            .OfType<ListBoxItem>()
            .FirstOrDefault()?
            .DataContext as QueueRowViewModel;

        _queueDragOrigin = e.GetPosition(this);
        _queueDragEntryId = row?.EntryId;
        _queueDragPress = row is not null && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            ? e
            : null;
    }

    private async void OnQueuePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_queueDragPress is null || _queueDragEntryId is not { } entryId
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        Point delta = e.GetPosition(this) - _queueDragOrigin;
        if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6)
        {
            return;
        }

        PointerPressedEventArgs press = _queueDragPress;
        _queueDragPress = null;
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(QueueEntryIdFormat, [entryId]));
        await DragDrop.DoDragDropAsync(press, transfer, DragDropEffects.Move);
    }

    private void OnQueueDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(QueueEntryIdFormat)
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnQueueDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is not { } vm
            || e.DataTransfer.TryGetValue(QueueEntryIdFormat) is not { Length: 1 } ids)
        {
            return;
        }

        e.Handled = true;
        await vm.Queue.MoveAsync(ids[0], QueueDropIndex(e, vm));
    }

    // Drops on the top half of a row insert before it, the bottom half
    // insert after; drops past the last row (or on empty space) append.
    private int QueueDropIndex(DragEventArgs e, MainViewModel vm)
    {
        var item = (e.Source as Visual)?
            .GetSelfAndVisualAncestors()
            .OfType<ListBoxItem>()
            .FirstOrDefault();
        if (item?.DataContext is not QueueRowViewModel row)
        {
            return (vm.Queue.Rows?.Count ?? 0) - 1;
        }

        bool before = e.GetPosition(item).Y < item.Bounds.Height / 2;
        return before ? row.Index : row.Index + 1;
    }

    // ---- library scan --------------------------------------------------

    private async void OnOpenLibraryClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = "Open library",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Mirelia library") { Patterns = ["*.db"] },
                ],
            });
        if (files.Count != 1 || files[0].TryGetLocalPath() is not { } path)
        {
            return;
        }

        if (await vm.OpenLibraryAsync(path) is { } problem)
        {
            vm.StatusText = problem;
            return;
        }

        UpdateLibraryTitle();
        if (App.Settings is { } settings)
        {
            settings.Save(settings.Current with { LibraryPath = path });
        }
    }

    /// <summary>
    /// Names the open library in the title bar. The default library stays
    /// anonymous — its name only matters once there is more than one.
    /// </summary>
    private void UpdateLibraryTitle()
    {
        string? path = App.Library?.DatabasePath;
        Title = path is null
            || string.Equals(
                Path.GetFullPath(path),
                Path.GetFullPath(LibraryPaths.DefaultDatabasePath),
                StringComparison.OrdinalIgnoreCase)
            ? "Mirelia"
            : $"Mirelia — {Path.GetFileNameWithoutExtension(path)}";
    }

    private async void OnAddFolderClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = "Add music folder",
                AllowMultiple = false,
            });
        if (folders.Count == 1 && folders[0].TryGetLocalPath() is { } path)
        {
            await vm.AddFolderAsync(path);
        }
    }

    private void OnWindowDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles() is not null)
        {
            e.DragEffects = DragDropEffects.Copy;
        }
    }

    private async void OnWindowDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is { } vm && e.DataTransfer.TryGetFiles() is { } files)
        {
            string[] paths = LocalPaths(files);
            if (paths.Length > 0)
            {
                await vm.AddDroppedPathsAsync(paths);
            }
        }
    }

    private static string[] LocalPaths(IEnumerable<IStorageItem> items)
        => [.. items.Select(f => f.TryGetLocalPath()).OfType<string>()];

    // ---- grid → playlist drag & drop -----------------------------------

    private void OnGridPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Arm row-dragging only for presses that land on an actual row.
        // Without this check, scrollbar-thumb and header drags get hijacked
        // into a drag&drop gesture and the grid stops scrolling.
        _dragSourceRow = (e.Source as Visual)?
            .GetSelfAndVisualAncestors()
            .OfType<DataGridRow>()
            .FirstOrDefault()?
            .DataContext as TrackRow;

        _dragOrigin = e.GetPosition(this);
        _dragPress = _dragSourceRow is not null && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            ? e
            : null;

        // The grid collapses a multi-selection to the pressed row on press,
        // before a drag can start, so dragging several rows would carry only
        // one. Withhold the press and collapse on release instead, as
        // Explorer does. Command (Ctrl or Cmd) and Shift presses still go to
        // the grid.
        _collapseSelectionOnRelease = null;
        if (_dragPress is not null
            && (e.KeyModifiers & (CommandModifiers | KeyModifiers.Shift)) == 0
            && Grid.SelectedItems is { Count: > 1 } selected
            && selected.Contains(_dragSourceRow))
        {
            _collapseSelectionOnRelease = _dragSourceRow;
            e.Handled = true;
            Grid.Focus();
        }
    }

    private void OnGridPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_collapseSelectionOnRelease is { } row)
        {
            _collapseSelectionOnRelease = null;
            Grid.SelectedItem = row;
        }
    }

    // Tunnels ahead of the rows' own press handlers, so a press that lands on
    // the scrollbar cannot inherit the drag an earlier row press armed.
    private void OnBlockListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _dragPress = null;
        _collapseSelectionOnRelease = null;
    }

    private void OnBlockListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_collapseSelectionOnRelease is { } row)
        {
            _collapseSelectionOnRelease = null;
            ViewModel?.SelectBlockRow(row.Index, toggle: false, extend: false);
        }
    }

    private async void OnTrackListPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragPress is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        Point delta = e.GetPosition(this) - _dragOrigin;
        if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6)
        {
            return;
        }

        long[] ids = SelectedTrackIds();
        if (ids.Length == 0)
        {
            return;
        }

        // Reordering only ever applies to a lone dragged row (queue-pane
        // parity, kept simple for v1), in a view where grid rows are
        // playlist positions, and only when the press actually landed on
        // the row that ended up selected — guards against a stale
        // _dragSourceRow if selection changed without a fresh press.
        bool reorderEligible = ids.Length == 1
            && ViewModel is { CanReorderStaticPlaylist: true }
            && _dragSourceRow?.Id == ids[0];
        _dragSourceIndex = reorderEligible ? _dragSourceRow!.Index : null;

        PointerPressedEventArgs press = _dragPress;
        _dragPress = null;
        _collapseSelectionOnRelease = null;
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(TrackIdsFormat, ids));
        DragDropEffects allowed = DragDropEffects.Copy
            | (reorderEligible ? DragDropEffects.Move : DragDropEffects.None);
        await DragDrop.DoDragDropAsync(press, transfer, allowed);
    }

    private void OnGridDragOver(object? sender, DragEventArgs e)
    {
        // File drops are the track pane's to judge.
        if (e.DataTransfer.TryGetFiles() is not null)
        {
            return;
        }

        bool ok = _dragSourceIndex is not null
            && ViewModel is { CanReorderStaticPlaylist: true }
            && e.DataTransfer.Contains(TrackIdsFormat);
        e.DragEffects = ok ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnTrackPaneDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles() is not null)
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void OnTrackPaneDrop(object? sender, DragEventArgs e)
    {
        // Files dropped anywhere in the track pane, including an empty
        // view's placeholder, go into the static playlist on screen, or into
        // the library alone for any other view.
        if (ViewModel is { } viewModel && e.DataTransfer.TryGetFiles() is { } files)
        {
            // Set before the await, or the drop also bubbles to OnWindowDrop.
            e.Handled = true;
            string[] paths = LocalPaths(files);
            if (paths.Length == 0)
            {
                return;
            }

            if (viewModel.SelectedPlaylist is { Kind: PlaylistKind.Static } playlist)
            {
                await viewModel.AddDroppedPathsToPlaylistAsync(playlist, paths);
            }
            else
            {
                await viewModel.AddDroppedPathsAsync(paths);
            }
        }
    }

    private async void OnGridDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is not { } vm
            || _dragSourceIndex is not { } from
            || !vm.CanReorderStaticPlaylist
            || vm.Tracks is not { } tracks
            || !e.DataTransfer.Contains(TrackIdsFormat))
        {
            return;
        }

        e.Handled = true;
        _dragSourceIndex = null;

        int to = GridDropIndex(e, from, tracks.Count);
        if (to == from)
        {
            return; // dropped back where it started
        }

        if (await vm.MoveStaticPlaylistEntryAsync(from, to))
        {
            Grid.SelectedIndex = to;
        }
    }

    // Drops on the top half of a row insert before it, the bottom half
    // insert after; drops past the last row (or on empty space) append.
    // The result is converted from that pre-drag position to
    // PlaylistStore.Move's post-removal index convention — the same
    // adjustment PlayQueue.Move applies internally for the queue pane.
    private static int GridDropIndex(DragEventArgs e, int from, int rowCount)
    {
        var row = (e.Source as Visual)?
            .GetSelfAndVisualAncestors()
            .OfType<DataGridRow>()
            .FirstOrDefault();
        int preDrag = row?.DataContext is TrackRow track
            ? (e.GetPosition(row).Y < row.Bounds.Height / 2 ? track.Index : track.Index + 1)
            : rowCount;

        return preDrag > from ? preDrag - 1 : preDrag;
    }

    private void OnVolumeWheel(object? sender, PointerWheelEventArgs e)
        => e.Handled = AdjustVolume(e.Delta.Y);

    private void OnWindowWheel(object? sender, PointerWheelEventArgs e)
    {
        // Hovering is already covered by the slider's own handler; without
        // this guard the two would both fire and double the step.
        if (VolumeSlider.IsFocused && !VolumeSlider.IsPointerOver)
        {
            e.Handled = AdjustVolume(e.Delta.Y);
        }
    }

    /// <summary>
    /// Nudges the volume by whole wheel notches. Writing through the slider
    /// rather than the view model keeps the value inside the control's own
    /// range — the view model clamps only on its way to the engine, so a raw
    /// write could persist an out-of-range volume.
    /// </summary>
    private bool AdjustVolume(double notches)
    {
        if (notches == 0)
        {
            return false;
        }

        VolumeSlider.Value += notches * VolumeSlider.SmallChange;
        return true;
    }

    private static PlaylistNode? NodeUnder(RoutedEventArgs e)
        => (e.Source as Visual)?
            .GetSelfAndVisualAncestors()
            .OfType<TreeViewItem>()
            .FirstOrDefault()?
            .DataContext as PlaylistNode;

    private static PlaylistInfo? PlaylistUnder(RoutedEventArgs e) => NodeUnder(e)?.Info;

    private async void OnPlaylistTreeDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Folders are left alone: a double tap on one is the tree's own
        // expand/collapse gesture. They play from the context menu instead.
        if (ViewModel is { } vm && NodeUnder(e) is { IsPlaylist: true } node)
        {
            e.Handled = true;
            await vm.PlayNodeAsync(node);
        }
    }

    private void OnPlaylistDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(TrackIdsFormat))
        {
            bool ok = PlaylistUnder(e) is { Kind: PlaylistKind.Static };
            e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        }
        else
        {
            e.DragEffects = e.DataTransfer.TryGetFiles() is not null
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        }

        e.Handled = true;
    }

    private async void OnPlaylistDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        if (e.DataTransfer.TryGetValue(TrackIdsFormat) is { } ids)
        {
            if (PlaylistUnder(e) is { Kind: PlaylistKind.Static } target)
            {
                e.Handled = true;
                await vm.AddTracksToPlaylistAsync(target, ids);
            }

            return;
        }

        if (e.DataTransfer.TryGetFiles() is { } files)
        {
            // An async void handler returns to the event system at its first
            // await, so Handled must be set now or the drop bubbles to
            // OnWindowDrop and scans twice; e must not be read after the await.
            e.Handled = true;
            string[] paths = LocalPaths(files);
            PlaylistInfo? playlist = PlaylistUnder(e);
            if (paths.Length == 0)
            {
                return;
            }

            if (playlist is { Kind: PlaylistKind.Static })
            {
                await vm.AddDroppedPathsToPlaylistAsync(playlist, paths);
            }
            else
            {
                await vm.AddDroppedPathsAsync(paths);
            }
        }
    }

    // ---- playlist management -------------------------------------------

    private async void OnNewPlaylistClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            await new NewPlaylistDialog(vm).ShowDialog<bool>(this);
        }
    }

    private async void OnAddToPlaylistClick(object? sender, RoutedEventArgs e)
    {
        // Click bubbles from the generated child item; its DataContext is
        // the target playlist. Clicks on the parent header carry the VM.
        if (ViewModel is { } vm
            && e.Source is MenuItem { DataContext: PlaylistInfo playlist })
        {
            long[] ids = SelectedTrackIds();
            await vm.AddTracksToPlaylistAsync(playlist, ids);
        }
    }

    private async void OnSaveSearchAsPlaylistClick(object? sender, RoutedEventArgs e)
    {
        // Promote the query-bar DSL to a saved smart playlist (§7.3).
        if (ViewModel is { CanPromoteSearch: true } vm)
        {
            string query = vm.SearchText.Trim();
            var dialog = new InputDialog(
                "Save as Smart Playlist", "Playlist name", string.Empty,
                name => vm.CreatePlaylistAsync(name, query));
            await dialog.ShowDialog<string?>(this);
        }
    }

    private async void OnPinSearchAsTemporaryClick(object? sender, RoutedEventArgs e)
    {
        // Pin the query-bar DSL as an in-memory playlist that lives until
        // exit — the ephemeral counterpart of OnSaveSearchAsPlaylistClick.
        if (ViewModel is { CanPromoteSearch: true } vm)
        {
            string query = vm.SearchText.Trim();
            var dialog = new InputDialog(
                "Pin as Temporary Playlist", "Playlist name", string.Empty,
                name =>
                {
                    vm.PinSearchAsTemporaryPlaylist(name, query);
                    return Task.FromResult<string?>(null);
                });
            await dialog.ShowDialog<string?>(this);
        }
    }

    private void OnExitClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnRescanClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            await vm.RescanLibraryAsync();
        }
    }

    private async void OnRgScanClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            await vm.ScanReplayGainAsync();
        }
    }

    private async void OnSyncClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            await new SyncDialog(vm.Library).ShowDialog(this);
        }
    }

    private async void OnPreferencesClick(object? sender, RoutedEventArgs e)
    {
        if (App.Settings is { } settings)
        {
            await new PreferencesDialog(settings).ShowDialog<bool>(this);
        }
    }

    private async void OnSortOrdersClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            await new SortOrderEditorDialog(vm).ShowDialog<bool>(this);
        }
    }

    private async void OnAboutClick(object? sender, RoutedEventArgs e)
    {
        await new AboutDialog().ShowDialog(this);
    }

    private async void OnNewFolderClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
        {
            var dialog = new InputDialog(
                "New Folder", "Folder name", string.Empty, vm.CreateFolderAsync);
            await dialog.ShowDialog<string?>(this);
        }
    }

    private void OnTreeContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (ViewModel is not { } vm || NodeUnder(e) is not { } node)
        {
            return;
        }

        PlaylistInfo playlist = node.Info;
        e.Handled = true;
        var menu = new ContextMenu();

        var play = new MenuItem { Header = "Play" };
        play.Click += async (_, _) => await vm.PlayNodeAsync(node);
        menu.Items.Add(play);
        menu.Items.Add(new Separator());

        if (playlist.Id < 0)
        {
            // Ephemeral search playlists have no store row: no rename, edit,
            // move, or export — the only action is dropping it from memory.
            var remove = new MenuItem { Header = "Remove" };
            remove.Click += async (_, _) => await vm.RemoveEphemeralPlaylistAsync(playlist);
            menu.Items.Add(remove);
            menu.Open(PlaylistTreeView);
            return;
        }

        var rename = new MenuItem { Header = "Rename…" };
        rename.Click += async (_, _) =>
        {
            var dialog = new InputDialog(
                "Rename", "New name", playlist.Name,
                value => vm.RenamePlaylistAsync(playlist, value));
            await dialog.ShowDialog<string?>(this);
        };
        menu.Items.Add(rename);

        if (playlist.Kind == PlaylistKind.Smart)
        {
            var editQuery = new MenuItem { Header = "Edit Query…" };
            editQuery.Click += async (_, _) =>
            {
                var editor = new SmartPlaylistEditorDialog(
                    playlist.QueryText, vm.CountQueryMatchesAsync);
                if (await editor.ShowDialog<string?>(this) is { } dsl
                    && await vm.UpdateSmartQueryAsync(playlist, dsl) is { } error)
                {
                    // The editor validated parse/compile; what lands here is
                    // store-side (e.g. a playlist-reference cycle).
                    vm.StatusText = error;
                }
            };
            menu.Items.Add(editQuery);
        }

        if (playlist.Kind != PlaylistKind.Folder)
        {
            var export = new MenuItem { Header = "Export as .m3u8…" };
            export.Click += async (_, _) => await ExportPlaylistAsync(vm, playlist);
            menu.Items.Add(export);
        }

        var moveTo = new MenuItem { Header = "Move to" };
        var topLevel = new MenuItem { Header = "(Top level)" };
        topLevel.Click += async (_, _) => await vm.MovePlaylistAsync(playlist, null);
        moveTo.Items.Add(topLevel);
        foreach (Library.Playlists.PlaylistInfo folder in vm.Folders)
        {
            if (folder.Id == playlist.Id)
            {
                continue;
            }

            var item = new MenuItem { Header = folder.Name };
            long target = folder.Id;
            item.Click += async (_, _) => await vm.MovePlaylistAsync(playlist, target);
            moveTo.Items.Add(item);
        }

        menu.Items.Add(moveTo);
        menu.Items.Add(new Separator());

        var delete = new MenuItem { Header = "Delete" };
        delete.Click += async (_, _) => await vm.DeletePlaylistAsync(playlist);
        menu.Items.Add(delete);

        menu.Open(PlaylistTreeView);
    }

    private async Task ExportPlaylistAsync(MainViewModel vm, PlaylistInfo playlist)
    {
        IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export playlist",
            SuggestedFileName = playlist.Name + ".m3u8",
            FileTypeChoices =
            [
                new FilePickerFileType("M3U8 playlist") { Patterns = ["*.m3u8"] },
            ],
        });
        if (file?.TryGetLocalPath() is { } path)
        {
            await vm.ExportPlaylistAsync(playlist, path);
        }
    }
}
