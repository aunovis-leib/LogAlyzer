using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogAlyzer.Collections;
using LogAlyzer.Models;
using LogAlyzer.Services;
using LogAlyzer.Services.Parsing;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Diagnostics;
using LogAlyzer.Views;
using System.Windows;
using System.Windows.Threading;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace LogAlyzer.ViewModels;

public partial class LogListViewModel : ObservableObject, INotifyDataErrorInfo
{
    public sealed class HighlightRuleProfileOption
    {
        public HighlightRuleProfileOption(HighlightRuleProfile? profile)
        {
            Profile = profile;
        }

        public HighlightRuleProfile? Profile { get; }

        public string Name => Profile?.Name ?? "Keine";
    }

    private readonly AppSettingsManager _appSettings;
    private readonly ILogger<LogListViewModel> _logger = AppServices.CreateLogger<LogListViewModel>();
    private CancellationTokenSource? _loadCancellation;
    private readonly SemaphoreSlim _loadSemaphore = new(1, 1);
    private readonly LogPatternService? _patternService;
    private string[] _currentLoadedFiles = [];
    private FileSystemWatcher? _fileSystemWatcher;
    private DispatcherTimer? _debounceTimer;
    private DispatcherTimer? _filterDebounceTimer;
    private readonly Dictionary<string, long> _filePositions = new(StringComparer.OrdinalIgnoreCase);

    // Lines read per file up to _filePositions, so that auto-reload numbers the lines it appends.
    private readonly Dictionary<string, int> _fileLineCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _partialLineBuffers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LogFileEntry> _incompleteEntryPerFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _incompleteEntryDetailsPerFile = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasHighlightsApplied;
    private ILogParser? _activeParser;

    /// <summary>Raised after loading when the CSV display columns may have changed.</summary>
    public event EventHandler? CsvColumnsChanged;

    /// <summary>True when the currently loaded files are displayed as CSV.</summary>
    public bool IsCsvMode { get; private set; }

    /// <summary>Column names to display when in CSV mode (excluding the fixed # and Date columns).</summary>
    public IReadOnlyList<string> CsvDisplayColumns { get; private set; } = [];

    public FileExplorerViewModel FileExplorerVM { get; } = new();

    public SettingsViewModel? Settings { get; private set; }

    /// <summary>Parser profiles available for selection in this view.</summary>
    public ObservableCollection<ParserProfile> Profiles { get; } = [];

    /// <summary>Highlight rule profiles available for selection in this view.</summary>
    public ObservableCollection<HighlightRuleProfile> HighlightRuleProfiles => Settings?.HighlightRuleProfiles ?? [];
    public ObservableCollection<HighlightRuleProfileOption> HighlightRuleProfileOptions { get; } = [];

    [ObservableProperty]
    private ParserProfile? _selectedProfile;

    private HighlightRuleProfile? _selectedHighlightRuleProfile;

    private HighlightRuleProfileOption? _selectedHighlightRuleProfileOption;

    public HighlightRuleProfileOption? SelectedHighlightRuleProfileOption
    {
        get => _selectedHighlightRuleProfileOption;
        set
        {
            if (SetProperty(ref _selectedHighlightRuleProfileOption, value)
                && value is not null)
            {
                SelectedHighlightRuleProfile = value.Profile;
            }
        }
    }

    public HighlightRuleProfile? SelectedHighlightRuleProfile
    {
        get => _selectedHighlightRuleProfile;
        set
        {
            if (SetProperty(ref _selectedHighlightRuleProfile, value))
            {
                var selectedOption = HighlightRuleProfileOptions.FirstOrDefault(option =>
                    ReferenceEquals(option.Profile, value));
                if (!ReferenceEquals(_selectedHighlightRuleProfileOption, selectedOption))
                {
                    SelectedHighlightRuleProfileOption = selectedOption;
                }

                UpdateHighlights();
            }
        }
    }

    public event EventHandler? EntriesReloaded;
    public event EventHandler? EntriesReloading;

    /// <summary>
    /// Raised when the highlight colors of the entries change. Loading and auto-reload color the
    /// entries they add beforehand and report them with <see cref="FilterChanged"/> alone, so
    /// that the rule matches are rebuilt once.
    /// </summary>
    public event EventHandler? HighlightsUpdated;

    /// <summary>
    /// Raised when the entries the view shows may have changed: a filter change, a load or an
    /// auto-reload append.
    /// </summary>
    public event EventHandler? FilterChanged;
    public event EventHandler<LogFileEntry?>? EntrySelected;
    public event EventHandler<RuleMatchSelectionChangedEventArgs>? RuleMatchSelectionChanged;
    public event EventHandler<string>? GlobalSearchRequested;
    public event EventHandler<LogType>? TypesChanged;
    public event EventHandler? OpenSettingsRequested;
    public Action<string>? SetGlobalSearchText { get; set; }
    private bool _suppressAvailableTypesUpdate;

    // The first and last day of LogFilesEntries, kept up to date as entries are added, so that an
    // auto-reload append does not scan all entries again. It describes the collection only while
    // _entryDayRangeCount equals its count; any other change than an Add drops it.
    private (DateTime First, DateTime Last)? _entryDayRange;
    private int _entryDayRangeCount;

    private RangeObservableCollection<LogFileEntry> _logFilesEntries = [];
    public RangeObservableCollection<LogFileEntry> LogFilesEntries
    {
        get => _logFilesEntries;
        set
        {
            SetProperty(ref _logFilesEntries, value);
        }
    }

    public IReadOnlyList<string> GetLoadedFilesSnapshot()
    {
        return [.. _currentLoadedFiles];
    }

    /// <summary>
    /// The entries selected in the list view: its live SelectedItems, which the view sets here.
    /// Read it on the UI thread only.
    /// </summary>
    public IList? SelectedItems { get; set; }

    public bool TrySelectEntryByLineNumber(int lineNumber)
    {
        if (lineNumber <= 0)
        {
            return false;
        }

        var foundEntry = LogFilesEntries.FirstOrDefault(x => x.LineNumber == lineNumber);
        if (foundEntry is null)
        {
            return false;
        }

        foundEntry.IsDetailVisible = true;
        SelectedEntry = foundEntry;
        EntrySelected?.Invoke(this, foundEntry);
        return true;
    }

    public async Task LoadFilesFromExternalAsync(IReadOnlyList<string> filePaths)
    {
        if (filePaths is null || filePaths.Count == 0)
        {
            return;
        }

        await LoadFilesAsync(filePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray());
    }

    public int ReapplyPatternToLoadedEntries(string patternId)
    {
        if (_patternService == null || string.IsNullOrWhiteSpace(patternId))
        {
            return 0;
        }

        var matchCount = 0;
        foreach (var entry in LogFilesEntries)
        {
            try
            {
                var matches = _patternService.MatchLine(entry, patternId);
                matchCount += matches.Count;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fehler beim erneuten Anwenden des Patterns {PatternId}", patternId);
            }
        }

        return matchCount;
    }
    public ICollectionView LogFilesView { get; }

    // LogFilesView as the ListCollectionView it always is (the source is an IList), for CustomSort.
    private readonly ListCollectionView _logFilesListView;

    // The view model and its collection view are created on the UI thread, so this is the UI
    // dispatcher. Unlike Application.Current it also exists where no application runs (tests).
    private Dispatcher UiDispatcher => _logFilesListView.Dispatcher;

    private LogSortOrder? _sortOrder;

    /// <summary>
    /// The sort order of <see cref="LogFilesView"/>; null shows the entries in file order.
    /// Change it through <see cref="SortByColumn"/> and <see cref="SortByCsvColumn"/>.
    /// </summary>
    public LogSortOrder? SortOrder
    {
        get => _sortOrder;
        private set => SetProperty(ref _sortOrder, value);
    }

    public RangeObservableCollection<LogFileEntry> RuleMatchResults { get; } = [];

    /// <summary>
    /// The match selected in the rule match tab of this list, always one of <see cref="RuleMatchResults"/>.
    /// <see cref="MainViewModel"/> sets it to the selected rule match when that match belongs to this
    /// list and to null otherwise; every change is reported through <see cref="RuleMatchSelectionChanged"/>.
    /// </summary>
    [ObservableProperty]
    private LogFileEntry? _selectedRuleMatchResult;

    private int _highlightsVersion;

    /// <summary>
    /// Incremented whenever the highlight colors of the entries change, so that views (the minimap)
    /// can redraw without subscribing to every single entry.
    /// </summary>
    public int HighlightsVersion
    {
        get => _highlightsVersion;
        private set => SetProperty(ref _highlightsVersion, value);
    }

    // Counts full highlight passes; lets a running load detect that the rules changed meanwhile.
    private int _highlightPassCount;

    // Up to this many auto-reloaded entries are inserted one by one (the view places each at its
    // sorted position); larger batches are added in one go, which re-sorts the whole view once.
    private const int IncrementalAppendLimit = 1000;

    // Smallest batch committed to the visible collection while loading progressively.
    private const int MinProgressiveCommitSize = 2000;

    // While loading, the UI thread repaints and takes input at least this often.
    private const int UiYieldIntervalMs = 50;

    public bool ShowRuleMatchesTab => RuleMatchResults.Count > 0;

    [ObservableProperty]
    private LogType _selectedType = LogType.All;

    public ObservableCollection<LogType> AvailableTypes { get; } = [];

    [ObservableProperty]
    private LogFileEntry? _selectedEntry;

    [ObservableProperty]
    private string _text1 = string.Empty;

    [ObservableProperty]
    private string _text2 = string.Empty;

    [ObservableProperty]
    private string _filterText = string.Empty;

    [ObservableProperty]
    private TimeOnly? _filterFromTime;

    [ObservableProperty]
    private TimeOnly? _filterToTime;

    [ObservableProperty]
    private string _filterFromTimeText = string.Empty;

    [ObservableProperty]
    private string _filterToTimeText = string.Empty;

    [ObservableProperty]
    private DateTime? _filterFromDate = null;

    [ObservableProperty]
    private DateTime? _filterToDate = null;

    private int _filteredEntryCount;
    public int FilteredEntryCount
    {
        get => _filteredEntryCount;
        set => SetProperty(ref _filteredEntryCount, value);
    }

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        set => SetProperty(ref _isLoading, value);
    }

    private string _loadingStatus = string.Empty;
    public string LoadingStatus
    {
        get => _loadingStatus;
        set => SetProperty(ref _loadingStatus, value);
    }

    private bool _hasNewEntries = false;
    public bool HasNewEntries
    {
        get => _hasNewEntries;
        set => SetProperty(ref _hasNewEntries, value);
    }

    private int _newEntriesCount = 0;
    public int NewEntriesCount
    {
        get => _newEntriesCount;
        set => SetProperty(ref _newEntriesCount, value);
    }

    private readonly Dictionary<string, List<string>> _validationErrors = new();
    private static readonly string[] TimeInputFormats = ["HH:mm:ss", "HH:mm"];

    public bool HasErrors => _validationErrors.Count != 0;

    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

    public IEnumerable GetErrors(string? propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return _validationErrors.SelectMany(x => x.Value);
        }

        return _validationErrors.TryGetValue(propertyName, out var errors)
            ? errors
            : Enumerable.Empty<string>();
    }

    [RelayCommand]
    private void CancelLoading()
    {
        _loadCancellation?.Cancel();
    }

    [RelayCommand]
    private void ClearNewEntriesNotification()
    {
        HasNewEntries = false;
        NewEntriesCount = 0;
    }

    [RelayCommand]
    private void ApplyFilterText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        FilterText = text.Trim();
    }

    [RelayCommand]
    private void ApplyGlobalSearchText(object? value)
    {
        var text = value switch
        {
            string s => s,
            LogFileEntry entry => string.IsNullOrWhiteSpace(entry.Text) ? entry.RawLine : entry.Text,
            IEnumerable<LogFileEntry> entries => entries
                .Select(e => string.IsNullOrWhiteSpace(e.Text) ? e.RawLine : e.Text)
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)),
            IEnumerable enumerable => enumerable.Cast<object>()
                .OfType<LogFileEntry>()
                .Select(e => string.IsNullOrWhiteSpace(e.Text) ? e.RawLine : e.Text)
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)),
            _ => null
        };

        if (string.IsNullOrWhiteSpace(text) && SelectedEntry is not null)
        {
            text = string.IsNullOrWhiteSpace(SelectedEntry.Text) ? SelectedEntry.RawLine : SelectedEntry.Text;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var trimmed = text.Trim();
        SetGlobalSearchText?.Invoke(trimmed);
        GlobalSearchRequested?.Invoke(this, trimmed);
    }

    [RelayCommand]
    private void SelectEntry(LogFileEntry? entry)
    {
        if (entry is null) return;
        entry.IsDetailVisible = !entry.IsDetailVisible;
        SelectedEntry = entry;
        EntrySelected?.Invoke(this, entry);
    }

    [RelayCommand]
    private void AddHighlightRuleFromEntry(LogFileEntry? entry)
    {
        if (entry is null || Settings is null) return;
        if (string.IsNullOrWhiteSpace(entry.Text)) return;

        Settings.HighlightSearchText = entry.Text;
        Settings.AddHighlightRuleCommand.Execute(null);
        OpenSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void AddToPattern(object? selection)
    {
        var selectedEntries = GetSelectedEntries(selection);
        if (selectedEntries.Count == 0)
        {
            return;
        }

        var firstEntry = selectedEntries[0];

        var patternService = App.PatternService;
        if (patternService == null)
        {
            MessageBox.Show("Pattern Service not initialized.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var generatedId = $"pattern_{Guid.NewGuid().ToString()[..8]}";
        var editorVM = new PatternEditorViewModel(patternService);
        editorVM.CurrentPattern.Id = generatedId;
        editorVM.CurrentPattern.Name = generatedId;
        editorVM.CurrentPattern.Severity = firstEntry.Type switch
        {
            LogType.Error => "error",
            LogType.Warning => "warning",
            LogType.Debug => "debug",
            LogType.Info => "info",
            _ => "info"
        };

        var selectedMainLines = selectedEntries
            .Select(e => !string.IsNullOrWhiteSpace(e.RawLine) ? e.RawLine : e.Text)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var escapedPatterns = selectedMainLines
            .Select(Regex.Escape)
            .ToList();

        editorVM.CurrentPattern.RegexPattern = escapedPatterns.Count switch
        {
            0 => string.Empty,
            1 => escapedPatterns[0],
            _ => $"(?:{string.Join("|", escapedPatterns)})"
        };

        editorVM.TestLine = selectedMainLines.FirstOrDefault() ?? string.Empty;

        var editorWindow = new Window
        {
            Title = "Log Pattern Editor",
            Width = 1000,
            Height = 700,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new PatternEditorView { DataContext = editorVM }
        };

        editorWindow.ShowDialog();
    }

    [RelayCommand]
    private void CopyEntryText(object? selection)
    {
        var selectedEntries = GetSelectedEntries(selection);
        if (selectedEntries.Count == 0)
        {
            return;
        }

        var textToCopy = string.Join(Environment.NewLine, selectedEntries
            .Select(entry => string.IsNullOrWhiteSpace(entry.Text) ? entry.RawLine : entry.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text)));

        if (string.IsNullOrWhiteSpace(textToCopy))
        {
            return;
        }

        Clipboard.SetText(textToCopy);
    }

    private static List<LogFileEntry> GetSelectedEntries(object? selection)
    {
        if (selection is IEnumerable<LogFileEntry> typedSelection)
        {
            return typedSelection.Where(x => x is not null).ToList();
        }

        if (selection is IEnumerable enumerable)
        {
            return enumerable.Cast<object>()
                .OfType<LogFileEntry>()
                .ToList();
        }

        if (selection is LogFileEntry singleEntry)
        {
            return [singleEntry];
        }

        return [];
    }

    public void SelectEntryFromOutside(LogFileEntry? entry, TimeSpan syncTolerance)
    {
        if (entry is null) return;

        LogFileEntry? foundEntry;
        if (syncTolerance == TimeSpan.Zero)
        {
            foundEntry = LogFilesEntries.FirstOrDefault(x => x.Date == entry.Date);
        }
        else
        {
            var toleranceSeconds = syncTolerance.TotalSeconds;
            foundEntry = LogFilesEntries
                .Where(x => Math.Abs((x.Date - entry.Date).TotalSeconds) <= toleranceSeconds)
                .MinBy(x => Math.Abs((x.Date - entry.Date).TotalSeconds));
        }

        if (foundEntry is not null)
        {
            foundEntry.IsDetailVisible = true;
            SelectedEntry = foundEntry;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ChooseFile()
    {

        var dlg = new OpenFileDialog
        {
            Title = "Logdatei w�hlen",
            Filter = "Log & CSV Files (*.log;*.csv)|*.log;*.csv|Log Files (*.log)|*.log|CSV Files (*.csv)|*.csv|All Files (*.*)|*.*",
            Multiselect = true
        };

        if (dlg.ShowDialog() != true)
        {
            return;
        }

        // Setze Explorer auf das Verzeichnis der ersten gew�hlten Datei
        if (dlg.FileNames.Length > 0)
        {
            var dir = System.IO.Path.GetDirectoryName(dlg.FileNames[0]);
            if (!string.IsNullOrEmpty(dir))
                FileExplorerVM.LoadItems(dir);
            FileExplorerVM.SetLoadedFiles(dlg.FileNames);
        }

        await LoadFilesAsync(dlg.FileNames);
    }

    private ILogParser GetActiveParser()
    {
        if (_activeParser is not null)
        {
            return _activeParser;
        }

        if (ShouldUseCsv())
        {
            _activeParser = new CsvLogParser(SelectedProfile);
        }
        else if (SelectedProfile is not null)
        {
            _activeParser = new ProfileLogParser(SelectedProfile);
        }
        else
        {
            _activeParser = new LegacyLogParser();
        }

        return _activeParser;
    }

    private bool ShouldUseCsv()
    {
        if (SelectedProfile?.IsCsv == true)
        {
            return true;
        }

        return _currentLoadedFiles.Any(f => f.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Updates <see cref="IsCsvMode"/> and <see cref="CsvDisplayColumns"/> from the active parser
    /// and notifies the view so it can rebuild the dynamic columns.
    /// </summary>
    private void UpdateCsvColumns()
    {
        if (_activeParser is CsvLogParser csv && csv.HeaderParsed)
        {
            IsCsvMode = true;
            CsvDisplayColumns = csv.DisplayColumns.ToList();
        }
        else
        {
            IsCsvMode = false;
            CsvDisplayColumns = [];
        }

        CsvColumnsChanged?.Invoke(this, EventArgs.Empty);
    }

    public LogListViewModel(AppSettingsManager appSettings, ParserProfile? selectedProfile, SettingsViewModel? settingsViewModel = null)
    {
        _appSettings = appSettings;
        _patternService = App.PatternService;
        _selectedProfile = selectedProfile;
        Settings = settingsViewModel;
        _patternService = App.PatternService;  // Pattern Service laden

        _selectedHighlightRuleProfile = settingsViewModel?.SelectedHighlightRuleProfile
            ?? settingsViewModel?.HighlightRuleProfiles.FirstOrDefault();
        RefreshHighlightRuleProfileOptions();
        SelectedHighlightRuleProfileOption = HighlightRuleProfileOptions.FirstOrDefault(option =>
            ReferenceEquals(option.Profile, _selectedHighlightRuleProfile));

        RefreshProfiles();
        if (settingsViewModel != null)
        {
            settingsViewModel.ParserProfiles.CollectionChanged += (_, __) => RefreshProfiles();
        }

        LogFilesView = CollectionViewSource.GetDefaultView(LogFilesEntries);
        _logFilesListView = (ListCollectionView)LogFilesView;
        LogFilesView.Filter = FilterByType;
        RuleMatchResults.CollectionChanged += (_, __) => OnPropertyChanged(nameof(ShowRuleMatchesTab));
        FileExplorerVM.FilesSelected += OnExplorerFilesSelected;
        FileExplorerVM.FileCleared += OnExplorerFileCleared;
        UpdateFilteredEntryCount();

        // Abonniere Auto-Reload Toggle Events
        if (settingsViewModel != null)
        {
            settingsViewModel.AutoReloadToggled += (sender, enabled) =>
            {
                // Sorting does not change which entries are visible, so neither the filtered
                // count nor the rule matches (FilterChanged) need updating.
                if (enabled && _currentLoadedFiles.Length > 0)
                {
                    // Newest first; equal timestamps by descending line number.
                    ApplySortOrder(new LogSortOrder(LogSortColumn.Date, ListSortDirection.Descending));
                    StartAutoReload();
                }
                else
                {
                    ApplySortOrder(CreateDefaultSortOrder());
                    StopAutoReload();
                }
            };

            // Subscribe to HighlightRules collection changes
            settingsViewModel.HighlightRules.CollectionChanged += (sender, e) =>
            {
                UpdateHighlights();
            };

            // Subscribe to individual HighlightRule property changes
            settingsViewModel.HighlightRulesChanged += (sender, e) =>
            {
                UpdateHighlights();
            };

            settingsViewModel.HighlightRuleProfiles.CollectionChanged += (_, __) =>
            {
                RefreshHighlightRuleProfileOptions();

                if (SelectedHighlightRuleProfile is not null
                    && !settingsViewModel.HighlightRuleProfiles.Contains(SelectedHighlightRuleProfile))
                {
                    SelectedHighlightRuleProfile = settingsViewModel.HighlightRuleProfiles.FirstOrDefault();
                }
            };
        }

        // initialize available types with just 'Alle'
        UpdateAvailableTypes();
        // initialize available dates
        UpdateAvailableDates();

        // Initialize default sort by Date
        ApplySortOrder(CreateDefaultSortOrder());

        LogFilesEntries.CollectionChanged += (_, e) =>
        {
            TrackEntryDayRange(e);
            if (_suppressAvailableTypesUpdate) return;
            UpdateAvailableTypes();
            UpdateAvailableDates();
            UpdateFilteredEntryCount();
            UpdateHighlights();
        };
    }

    private void StartAutoReload()
    {
        if (_fileSystemWatcher != null) return;

        if (_currentLoadedFiles.Length == 0) return;

        var watcherDirectory = Path.GetDirectoryName(_currentLoadedFiles[0]);
        if (string.IsNullOrEmpty(watcherDirectory))
            return;

        try
        {
            _fileSystemWatcher = new FileSystemWatcher(watcherDirectory)
            {
                Filter = "*.log",
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = false
            };

            _fileSystemWatcher.Changed += FileSystemWatcher_Changed;
            _fileSystemWatcher.EnableRaisingEvents = true;
        }
        catch
        {
            _fileSystemWatcher?.Dispose();
            _fileSystemWatcher = null;
        }
    }

    private void StopAutoReload()
    {
        if (_fileSystemWatcher != null)
        {
            _fileSystemWatcher.EnableRaisingEvents = false;
            _fileSystemWatcher.Changed -= FileSystemWatcher_Changed;
            _fileSystemWatcher.Dispose();
            _fileSystemWatcher = null;
        }

        if (_debounceTimer != null)
        {
            _debounceTimer.Stop();
            _debounceTimer.Tick -= DebounceTimer_Tick;
            _debounceTimer = null;
        }

        // The filter debounce timer does not belong to auto-reload: stopping it here would drop a
        // pending filter refresh, leaving the filtered count and the rule matches out of date.
    }

    private HashSet<string> _pendingFileChanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _changeSync = new();
    private int _isProcessingAutoReload;

    private void FileSystemWatcher_Changed(object sender, FileSystemEventArgs e)
    {
        if (IsLoading || _currentLoadedFiles.Length == 0)
            return;

        lock (_changeSync)
        {
            _pendingFileChanges.Add(e.FullPath);
        }

        // Sicherstellen, dass die Timer-Erstellung auf dem UI-Thread erfolgt
        _ = UiDispatcher.InvokeAsync(() =>
        {
            if (_debounceTimer == null)
            {
                _debounceTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(500)
                };
                _debounceTimer.Tick += DebounceTimer_Tick;
            }

            _debounceTimer.Stop();
            _debounceTimer.Start();
        }, DispatcherPriority.Background);
    }

    private async void DebounceTimer_Tick(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _isProcessingAutoReload, 1) == 1)
        {
            return;
        }

        _debounceTimer?.Stop();

        // A running load reads the files itself and records their positions when it is done.
        // Appending here at the same time would add entries twice and use the parser alongside
        // the load, so try again later. Holding the semaphore also makes a load that starts
        // now wait until this pass is done.
        if (!_loadSemaphore.Wait(0))
        {
            Interlocked.Exchange(ref _isProcessingAutoReload, 0);
            _debounceTimer?.Start();
            return;
        }

        try
        {
            string[] filesToProcess;
            lock (_changeSync)
            {
                filesToProcess = _pendingFileChanges.ToArray();
                _pendingFileChanges.Clear();
            }

            if (filesToProcess.Length == 0)
                return;

            var token = _loadCancellation?.Token ?? CancellationToken.None;
            int totalNewEntries = 0;

            foreach (var filePath in filesToProcess)
            {
                if (!_currentLoadedFiles.Contains(filePath, StringComparer.OrdinalIgnoreCase))
                    continue;

                try
                {
                    if (!File.Exists(filePath))
                        continue;

                    var newEntries = await ReadAndParseAppendedEntriesAsync(filePath, token).ConfigureAwait(false);
                    if (newEntries is { Count: > 0 })
                    {
                        totalNewEntries += newEntries.Count;
                        await UiDispatcher.InvokeAsync(() =>
                        {
                            var maxEntries = Math.Max(1, _appSettings.Settings.SettingsView?.MaxEntriesPerList ?? int.MaxValue);
                            var remaining = Math.Max(0, maxEntries - LogFilesEntries.Count);
                            AppendReloadedEntries(newEntries.Take(remaining).ToList());

                            NewEntriesCount = totalNewEntries;
                            HasNewEntries = true;
                            EntriesReloaded?.Invoke(this, EventArgs.Empty);
                        }, DispatcherPriority.Background);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Fehler beim Verarbeiten der Datei {FilePath}", filePath);
                }
            }

            var hasPendingChanges = false;
            lock (_changeSync)
            {
                hasPendingChanges = _pendingFileChanges.Count > 0;
            }

            if (hasPendingChanges)
            {
                _ = UiDispatcher.InvokeAsync(() =>
                {
                    _debounceTimer?.Stop();
                    _debounceTimer?.Start();
                }, DispatcherPriority.Background);
            }
        }
        finally
        {
            _loadSemaphore.Release();
            Interlocked.Exchange(ref _isProcessingAutoReload, 0);
        }
    }

    /// <summary>
    /// Adds entries read by auto-reload with work proportional to the number of new entries:
    /// the per-entry collection handler (which rescans all loaded entries) is suppressed, highlight
    /// rules run only on the new entries, and the view is not refreshed as a whole.
    /// </summary>
    private void AppendReloadedEntries(List<LogFileEntry> entries)
    {
        var firstLineNumber = LogFilesEntries.Count + 1;
        for (var i = 0; i < entries.Count; i++)
        {
            entries[i].LineNumber = firstLineNumber + i;
        }

        var activeRules = GetActiveHighlightRules();
        var newEntriesHighlighted = activeRules is not null && ApplyHighlightRules(entries, activeRules);
        var hasNewType = entries.Exists(entry => !AvailableTypes.Contains(entry.Type));

        var wasSuppressed = _suppressAvailableTypesUpdate;
        _suppressAvailableTypesUpdate = true;
        try
        {
            if (entries.Count <= IncrementalAppendLimit)
            {
                // The view inserts each entry at its sorted, filtered position.
                foreach (var entry in entries)
                {
                    LogFilesEntries.Add(entry);
                }
            }
            else
            {
                LogFilesEntries.AddRange(entries);
            }
        }
        finally
        {
            _suppressAvailableTypesUpdate = wasSuppressed;
        }

        if (hasNewType)
        {
            UpdateAvailableTypes();
        }

        UpdateAvailableDates();

        if (Settings is not null)
        {
            // The new entries were colored before they were added, and FilterChanged below reports
            // them. HighlightsUpdated would rebuild the rule matches a second time.
            _hasHighlightsApplied |= newEntriesHighlighted;
            HighlightsVersion++;
        }

        UpdateFilteredEntryCount();
        FilterChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<List<LogFileEntry>> ReadAndParseAppendedEntriesAsync(string filePath, CancellationToken cancellationToken)
    {
        var result = new List<LogFileEntry>();
        try
        {
            if (!File.Exists(filePath)) return result;

            return await Task.Run(async () =>
            {
                var entries = new List<LogFileEntry>();
                try
                {
                    long lastPos = _filePositions.TryGetValue(filePath, out var p) ? p : 0L;
                    using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.SequentialScan);

                    if (fs.Length < lastPos)
                    {
                        // file truncated/rotated
                        lastPos = 0;
                        _fileLineCounts.Remove(filePath);
                        _partialLineBuffers[filePath] = string.Empty;
                        _incompleteEntryPerFile.Remove(filePath);
                        _incompleteEntryDetailsPerFile.Remove(filePath);
                    }

                    fs.Seek(lastPos, SeekOrigin.Begin);
                    using var sr = new StreamReader(fs);
                    var appended = await sr.ReadToEndAsync().ConfigureAwait(false);

                    // update stored position
                    _filePositions[filePath] = fs.Position;

                    if (string.IsNullOrEmpty(appended))
                    {
                        if (!_partialLineBuffers.TryGetValue(filePath, out var existingPrefix) || string.IsNullOrEmpty(existingPrefix))
                        {
                            return entries;
                        }
                    }

                    var prefix = _partialLineBuffers.TryGetValue(filePath, out var pref) ? pref : string.Empty;
                    var combined = (prefix ?? string.Empty) + appended;
                    var lines = combined.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                    var endsWithNewline = appended.EndsWith("\n") || appended.EndsWith("\r\n");

                    if (!endsWithNewline && lines.Length > 0)
                    {
                        _partialLineBuffers[filePath] = lines[^1];
                        lines = lines.Take(lines.Length - 1).ToArray();
                    }
                    else
                    {
                        _partialLineBuffers[filePath] = string.Empty;
                    }

                    // restore incomplete entry if present
                    LogFileEntry? currentEntry = null;
                    List<string>? currentDetail = null;
                    if (_incompleteEntryPerFile.TryGetValue(filePath, out var inc))
                    {
                        currentEntry = inc;
                        if (_incompleteEntryDetailsPerFile.TryGetValue(filePath, out var det))
                            currentDetail = new List<string>(det);
                    }

                    var parser = GetActiveParser();
                    var fileLine = _fileLineCounts.GetValueOrDefault(filePath);
                    var fileIndex = (ushort)Math.Max(0, Array.FindIndex(
                        _currentLoadedFiles,
                        loadedFile => string.Equals(loadedFile, filePath, StringComparison.OrdinalIgnoreCase)));

                    foreach (var ln in lines)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        fileLine++;
                        if (parser.TryParse(ln, out var entry))
                        {
                            entry.FileLineNumber = fileLine;
                            entry.FileIndex = fileIndex;
                            if (currentEntry is not null)
                            {
                                currentEntry.Detail = currentDetail is { Count: > 0 } ? [.. currentDetail] : [];
                                entries.Add(currentEntry);
                            }
                            currentEntry = entry;
                            currentDetail = null;
                        }
                        else if (currentEntry is not null)
                        {
                            currentDetail ??= new List<string>();
                            currentDetail.Add(ln);
                        }
                        // else: no current entry and line didn't parse -> ignore
                    }

                    _fileLineCounts[filePath] = fileLine;

                    // finalize or keep incomplete
                    if (currentEntry is not null)
                    {
                        if (endsWithNewline)
                        {
                            currentEntry.Detail = currentDetail is { Count: > 0 } ? [.. currentDetail] : [];
                            entries.Add(currentEntry);
                            _incompleteEntryPerFile.Remove(filePath);
                            _incompleteEntryDetailsPerFile.Remove(filePath);
                        }
                        else
                        {
                            // keep as incomplete for next tick
                            _incompleteEntryPerFile[filePath] = currentEntry;
                            _incompleteEntryDetailsPerFile[filePath] = currentDetail ?? new List<string>();
                        }
                    }
                }
                catch
                {
                    // ignore parse/read errors
                }

                return entries;
            }, cancellationToken).ConfigureAwait(false) ?? result;
        }
        catch
        {
            return result;
        }
    }

    private async void OnExplorerFilesSelected(object? sender, IReadOnlyList<string> filePaths)
    {
        if (filePaths is null || filePaths.Count == 0)
        {
            return;
        }

        await LoadFilesAsync(filePaths.ToArray());
    }

    private void OnExplorerFileCleared(object? sender, string clearedFilePath)
    {
        if (!_currentLoadedFiles.Contains(clearedFilePath, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        // Clear all entries since we don't have source file tracking
        // The Auto-Reload watcher will detect the file size change and handle it
        ClearRuleMatchResults();
        LogFilesEntries.Clear();

        // Reset file position tracking for this file
        _filePositions[clearedFilePath] = 0;
        _fileLineCounts.Remove(clearedFilePath);
        _partialLineBuffers[clearedFilePath] = string.Empty;
        _incompleteEntryPerFile.Remove(clearedFilePath);
        _incompleteEntryDetailsPerFile.Remove(clearedFilePath);

        UpdateAvailableTypes();
        UpdateAvailableDates();
        RefreshView();
    }

    private async Task LoadFilesAsync(string[] fileNames)
    {
        if (fileNames.Length == 0)
        {
            return;
        }

        var currentLoadCancellation = new CancellationTokenSource();
        var previousLoadCancellation = Interlocked.Exchange(ref _loadCancellation, currentLoadCancellation);
        previousLoadCancellation?.Cancel();
        previousLoadCancellation?.Dispose();

        await _loadSemaphore.WaitAsync();
        try
        {
            if (!ReferenceEquals(_loadCancellation, currentLoadCancellation))
            {
                return;
            }

            _currentLoadedFiles = fileNames;
            _activeParser = null;

            var autoReloadEnabled = _appSettings.Settings.SettingsView?.AutoReloadLogFiles ?? false;
            if (autoReloadEnabled)
            {
                StartAutoReload();
            }

            var dir = System.IO.Path.GetDirectoryName(fileNames[0]);
            if (!string.IsNullOrEmpty(dir))
            {
                FileExplorerVM.LoadItems(dir);
            }
            FileExplorerVM.SetLoadedFiles(fileNames);

            IsLoading = true;
            LoadingStatus = "Lade Logdateien...";
            var previousFilter = LogFilesView.Filter;

            DateTime? minDate = null;
            DateTime? maxDate = null;
            var observedTypes = new HashSet<LogType>();
            var token = currentLoadCancellation.Token;

            _suppressAvailableTypesUpdate = true;
            LogFilesView.Filter = null;
            EntriesReloading?.Invoke(this, EventArgs.Empty);
            ClearRuleMatchResults();
            LogFilesEntries.Clear();

            // Highlight rules are applied to each chunk before it reaches the collection, so no
            // second pass over all entries (with a change notification per entry) is needed.
            var highlightRules = GetActiveHighlightRules();
            var highlightPassCountAtStart = _highlightPassCount;
            var hasHighlights = false;

            // Entries parsed but not yet added to the visible collection.
            var pendingEntries = new List<LogFileEntry>();
            var fastLoadMode = _appSettings.Settings.SettingsView?.FastLoadMode ?? false;
            var loadCompleted = false;

            try
            {
                var parser = GetActiveParser();
                var maxEntries = Math.Max(1, _appSettings.Settings.SettingsView?.MaxEntriesPerList ?? int.MaxValue);
                var loadedEntries = 0;
                var linesReadPerFile = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                async Task LoadEntriesWithParserAsync(ILogParser effectiveParser)
                {
                    var loader = new LogFileChunkLoader(effectiveParser);
                    var sinceUiYield = Stopwatch.StartNew();
                    await foreach (var chunk in loader.LoadAsync(fileNames, 2000, token))
                    {
                        // Buffered chunks arrive without a real await, so while the parser stays ahead
                        // this loop would hold the UI thread: no repaint, no Cancel click.
                        if (sinceUiYield.ElapsedMilliseconds >= UiYieldIntervalMs)
                        {
                            await Dispatcher.Yield(DispatcherPriority.Background);
                            token.ThrowIfCancellationRequested();
                            sinceUiYield.Restart();
                        }

                        linesReadPerFile[chunk.FileName] = (int)chunk.LinesRead;
                        var batch = new List<LogFileEntry>(chunk.Entries.Count);
                        foreach (var e in chunk.Entries)
                        {
                            if (loadedEntries >= maxEntries)
                            {
                                break;
                            }

                            e.LineNumber = loadedEntries + 1;
                            ApplyPatternsToEntry(e);
                            batch.Add(e);

                            loadedEntries++;
                            observedTypes.Add(e.Type);

                            var day = e.Date.Date;
                            if (minDate is null || day < minDate.Value)
                            {
                                minDate = day;
                            }

                            if (maxDate is null || day > maxDate.Value)
                            {
                                maxDate = day;
                            }
                        }

                        if (highlightRules is not null && batch.Count > 0)
                        {
                            hasHighlights |= ApplyHighlightRules(batch, highlightRules);
                        }

                        pendingEntries.AddRange(batch);

                        // Progressive display commits in geometrically growing steps. Every commit
                        // re-sorts the whole view, so committing each chunk would make loading
                        // quadratic in the number of entries; doubling keeps it O(n log n).
                        if (!fastLoadMode
                            && pendingEntries.Count >= Math.Max(MinProgressiveCommitSize, LogFilesEntries.Count))
                        {
                            LogFilesEntries.AddRange(pendingEntries);
                            pendingEntries.Clear();
                        }

                        LoadingStatus = $"Geladen: {loadedEntries:N0} Eintr�ge";

                        if (loadedEntries >= maxEntries)
                        {
                            break;
                        }
                    }
                }

                await LoadEntriesWithParserAsync(parser);

                if (loadedEntries == 0
                    && parser is ProfileLogParser
                    && !ShouldUseCsv())
                {
                    LoadingStatus = "Kein Treffer mit Profilparser. Verwende Standardparser...";
                    _activeParser = new LegacyLogParser();
                    await LoadEntriesWithParserAsync(_activeParser);
                }

                loadCompleted = true;

                foreach (var filePath in fileNames)
                {
                    if (File.Exists(filePath))
                    {
                        _filePositions[filePath] = new FileInfo(filePath).Length;
                        _fileLineCounts[filePath] = linesReadPerFile.GetValueOrDefault(filePath);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                LoadingStatus = "Ladevorgang abgebrochen.";
            }
            finally
            {
                _suppressAvailableTypesUpdate = false;
                UpdateAvailableTypes(observedTypes);
                UpdateAvailableDates(minDate, maxDate);

                UpdateCsvColumns();

                // Add the remaining entries and restore the filter with a single re-sort/re-filter
                // of the view. Fast load mode discards the entries of an aborted load, the
                // progressive mode keeps what was already read (as it did before).
                var commitPending = pendingEntries.Count > 0 && (loadCompleted || !fastLoadMode);
                using (LogFilesView.DeferRefresh())
                {
                    // Inside the deferral, so a changed sort does not re-sort the view separately.
                    ResetSortIfCsvColumnMissing();

                    if (commitPending)
                    {
                        _suppressAvailableTypesUpdate = true;
                        try
                        {
                            LogFilesEntries.AddRange(pendingEntries);
                        }
                        finally
                        {
                            _suppressAvailableTypesUpdate = false;
                        }
                    }

                    LogFilesView.Filter = FilterByType;
                }

                UpdateFilteredEntryCount();
                FilterChanged?.Invoke(this, EventArgs.Empty);

                if (_highlightPassCount != highlightPassCountAtStart)
                {
                    // The rules changed while loading, so earlier chunks were matched with old rules.
                    // Record the colors those chunks got first: if highlighting is off now,
                    // UpdateHighlights only clears entries when it knows that some are colored.
                    _hasHighlightsApplied |= hasHighlights;
                    UpdateHighlights();
                }
                else if (Settings is not null)
                {
                    // The chunks were colored before they were added, and FilterChanged above
                    // reported them. HighlightsUpdated would rebuild the rule matches a second time.
                    _hasHighlightsApplied = hasHighlights;
                    HighlightsVersion++;
                }

                EntriesReloaded?.Invoke(this, EventArgs.Empty);

                if (LogFilesView.Filter is null)
                {
                    LogFilesView.Filter = previousFilter ?? FilterByType;
                    RefreshView();
                }

                if (ReferenceEquals(_loadCancellation, currentLoadCancellation))
                {
                    _loadCancellation = null;
                }

                IsLoading = false;
            }
        }
        finally
        {
            currentLoadCancellation.Dispose();
            _loadSemaphore.Release();
        }
    }

    /// <summary>
    /// Reloads the currently loaded files with a new max entries limit.
    /// Called when the MaxEntriesPerList setting changes.
    /// </summary>
    public async Task ReloadWithNewMaxEntriesAsync()
    {
        if (_currentLoadedFiles.Length == 0)
        {
            return;
        }

        await LoadFilesAsync(_currentLoadedFiles);
    }

    /// <summary>
    /// Reparses the currently loaded files when the parser profile for this view changes.
    /// Each log list keeps its own parser selection independently of the other lists.
    /// </summary>
    async partial void OnSelectedProfileChanged(ParserProfile? value)
    {
        _activeParser = null;

        if (_currentLoadedFiles.Length == 0)
        {
            return;
        }

        await LoadFilesAsync(_currentLoadedFiles);
    }

    /// <summary>
    /// Rebuilds the list of selectable parser profiles from the shared settings while
    /// preserving this view's current selection (matched by name).
    /// </summary>
    private void RefreshProfiles()
    {
        var source = Settings?.ParserProfiles is { Count: > 0 }
            ? (IEnumerable<ParserProfile>)Settings.ParserProfiles
            : _appSettings.ParserProfiles;

        var currentName = SelectedProfile?.Name;

        Profiles.Clear();
        foreach (var profile in source)
        {
            Profiles.Add(profile);
        }

        SelectedProfile = Profiles.FirstOrDefault(p => p.Name == currentName)
            ?? Profiles.FirstOrDefault(p => p == SelectedProfile)
            ?? SelectedProfile;
    }

    private void RefreshHighlightRuleProfileOptions()
    {
        HighlightRuleProfileOptions.Clear();
        HighlightRuleProfileOptions.Add(new HighlightRuleProfileOption(null));

        if (Settings is null)
        {
            return;
        }

        foreach (var profile in Settings.HighlightRuleProfiles)
        {
            HighlightRuleProfileOptions.Add(new HighlightRuleProfileOption(profile));
        }

        SelectedHighlightRuleProfileOption = HighlightRuleProfileOptions.FirstOrDefault(option =>
            ReferenceEquals(option.Profile, _selectedHighlightRuleProfile));
    }

    partial void OnSelectedTypeChanged(LogType value)
    {
        if (IsLoading) return;
        if (LogFilesView.Filter is null)
        {
            // Assigning the filter refreshes the view already; avoid a second full re-sort.
            LogFilesView.Filter = FilterByType;
            UpdateFilteredEntryCount();
            FilterChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            RefreshView();
        }

        UpdateAvailableTypes();
    }

    partial void OnFilterTextChanged(string value)
    {
        if (IsLoading) return;

        _filterDebounceTimer?.Stop();

        if (_filterDebounceTimer == null)
        {
            _filterDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _filterDebounceTimer.Tick += (s, e) =>
            {
                _filterDebounceTimer?.Stop();
                RefreshView();
            };
        }

        _filterDebounceTimer.Start();
    }

    partial void OnFilterFromTimeTextChanged(string value)
    {
        if (IsLoading) return;

        if (TryParseTimeInput(value, out var parsedTime, out var normalized))
        {
            ClearErrors(nameof(FilterFromTimeText));
            FilterFromTime = parsedTime;

            if (!string.IsNullOrWhiteSpace(value) && !string.Equals(value, normalized, StringComparison.Ordinal))
            {
                FilterFromTimeText = normalized;
            }

            return;
        }

        FilterFromTime = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            ClearErrors(nameof(FilterFromTimeText));
            return;
        }

        SetErrors(nameof(FilterFromTimeText), ["Ung�ltige Uhrzeit. Bitte HH:mm:ss verwenden."]);
    }

    partial void OnFilterToTimeTextChanged(string value)
    {
        if (IsLoading) return;

        if (TryParseTimeInput(value, out var parsedTime, out var normalized))
        {
            ClearErrors(nameof(FilterToTimeText));
            FilterToTime = parsedTime;

            if (!string.IsNullOrWhiteSpace(value) && !string.Equals(value, normalized, StringComparison.Ordinal))
            {
                FilterToTimeText = normalized;
            }

            return;
        }

        FilterToTime = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            ClearErrors(nameof(FilterToTimeText));
            return;
        }

        SetErrors(nameof(FilterToTimeText), ["Ung�ltige Uhrzeit. Bitte HH:mm:ss verwenden."]);
    }

    partial void OnFilterFromTimeChanged(TimeOnly? value)
    {
        if (IsLoading) return;
        RefreshView();
    }

    partial void OnFilterToTimeChanged(TimeOnly? value)
    {
        if (IsLoading) return;
        RefreshView();
    }

    partial void OnFilterFromDateChanged(DateTime? value)
    {
        if (IsLoading) return;
        RefreshView();
    }

    partial void OnFilterToDateChanged(DateTime? value)
    {
        if (IsLoading) return;
        RefreshView();
    }

    public void UpdateHighlights()
    {
        if (Settings is null)
        {
            return;
        }

        _highlightPassCount++;

        var activeRules = GetActiveHighlightRules();
        if (activeRules is null)
        {
            if (!_hasHighlightsApplied)
            {
                return;
            }

            foreach (var entry in LogFilesEntries)
            {
                entry.HighlightColor = null;
                entry.MatchedHighlightRule = null;
            }

            _hasHighlightsApplied = false;
            NotifyHighlightsChanged();
            return;
        }

        _hasHighlightsApplied = ApplyHighlightRules(LogFilesEntries, activeRules);
        NotifyHighlightsChanged();
    }

    /// <summary>
    /// Returns the enabled highlight rules of the selected profile, or null when highlighting is
    /// switched off or no rule is active.
    /// </summary>
    private HighlightRule[]? GetActiveHighlightRules()
    {
        if (Settings is not { ApplyHighlightRules: true })
        {
            return null;
        }

        var activeRules = SelectedHighlightRuleProfile?.Rules
            .Where(rule => rule.IsEnabled && !string.IsNullOrWhiteSpace(rule.SearchText))
            .ToArray();

        return activeRules is { Length: > 0 } ? activeRules : null;
    }

    /// <summary>
    /// Sets the highlight color of each entry from the first matching rule.
    /// Returns true when at least one entry got a highlight color.
    /// </summary>
    private static bool ApplyHighlightRules(IEnumerable<LogFileEntry> entries, HighlightRule[] rules)
    {
        var hasHighlights = false;

        foreach (var entry in entries)
        {
            HighlightRule? matchedRule = null;
            foreach (var rule in rules)
            {
                if (entry.Text.Contains(rule.SearchText, StringComparison.OrdinalIgnoreCase))
                {
                    matchedRule = rule;
                    break;
                }
            }

            entry.HighlightColor = matchedRule?.Color;
            entry.MatchedHighlightRule = matchedRule?.SearchText;
            hasHighlights |= entry.HighlightColor is not null;
        }

        return hasHighlights;
    }

    private void NotifyHighlightsChanged()
    {
        HighlightsVersion++;
        HighlightsUpdated?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshRuleMatchResults(bool limitToFilteredEntries)
    {
        var entries = limitToFilteredEntries
            ? LogFilesView.OfType<LogFileEntry>()
            : LogFilesEntries;

        var ruleMatches = entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.HighlightColor))
            .OrderBy(entry => entry.Date)
            .ThenBy(entry => entry.LineNumber)
            .ToList();

        // One Reset instead of a Remove/Add notification per match: the grouped view bound to
        // this collection would otherwise regroup on every single Add.
        RuleMatchResults.ReplaceAll(ruleMatches);

        // The rule match list drops a selected match that is gone. The tab may not be shown,
        // so the view model does not rely on the list to do it.
        if (SelectedRuleMatchResult is not null && !ruleMatches.Contains(SelectedRuleMatchResult))
        {
            SelectedRuleMatchResult = null;
        }
    }

    public void ClearRuleMatchResults()
    {
        RuleMatchResults.Clear();
        SelectedRuleMatchResult = null;
    }

    partial void OnSelectedRuleMatchResultChanged(LogFileEntry? oldValue, LogFileEntry? newValue)
    {
        RuleMatchSelectionChanged?.Invoke(this, new RuleMatchSelectionChangedEventArgs(oldValue, newValue));
    }

    private void RefreshView()
    {
        LogFilesView.Refresh();
        UpdateFilteredEntryCount();
        FilterChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateFilteredEntryCount()
    {
        FilteredEntryCount = LogFilesView is CollectionView collectionView
            ? collectionView.Count
            : LogFilesView.OfType<object>().Count();
    }

    private bool FilterByType(object obj)
    {
        if (obj is not LogFileEntry e) return false;
        var typeOk = SelectedType == LogType.All || e.Type == SelectedType;
        if (!typeOk) return false;
        if (FilterFromDate is not null && e.Date.Date < FilterFromDate.Value.Date) return false;
        if (FilterToDate is not null && e.Date.Date > FilterToDate.Value.Date) return false;

        // Time range filtering
        var entryTime = TimeOnly.FromDateTime(e.Date);
        if (FilterFromTime is not null && entryTime < FilterFromTime.Value) return false;
        if (FilterToTime is not null && entryTime > FilterToTime.Value) return false;

        if (string.IsNullOrWhiteSpace(FilterText))
            return true;

        // Use cached lowercase filter for comparison
        var filterLower = FilterText.Trim().ToLowerInvariant();
        return (e.Text?.Contains(filterLower, StringComparison.OrdinalIgnoreCase) ?? false) ||
               (e.Detail?.Any(d => d?.Contains(filterLower, StringComparison.OrdinalIgnoreCase) ?? false) ?? false);
    }

    /// <summary>
    /// Wendet alle definierten Log-Patterns auf einen einzelnen Log-Eintrag an.
    /// Dies wird automatisch aufgerufen, wenn ein neuer Eintrag hinzugef�gt wird.
    /// </summary>
    private void ApplyPatternsToEntry(LogFileEntry entry)
    {
        if (_patternService == null)
        {
            return;
        }

        // Pattern-Matching wird ausschlie�lich zur Speisung des Pattern-Match-Panels
        // ben�tigt. Ist das Panel deaktiviert, entf�llt die (teure) Auswertung pro Eintrag.
        if (Settings?.ShowPatternMatchPanel != true)
        {
            return;
        }

        try
        {
            var matches = _patternService.MatchLine(entry);

            if (matches.Any())
            {
                _logger.LogDebug("Patterns f�r einen Logeintrag gefunden");
                foreach (var match in matches)
                {
                    _logger.LogDebug("Pattern {PatternName} mit Schweregrad {Severity} gefunden", match.Pattern.Name, match.Pattern.Severity);
                    foreach (var field in match.ExtractedFields)
                    {
                        _logger.LogDebug("Extrahiertes Feld {FieldName} erkannt", field.Key);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fehler beim Anwenden von Patterns");
        }
    }

    private void UpdateAvailableTypes(IEnumerable<LogType>? observedTypes = null)
    {
        if (_suppressAvailableTypesUpdate) return;

        var types = (observedTypes ?? LogFilesEntries.Select(x => x.Type))
            .Distinct()
            .OrderBy(t => t)
            .ToList();

        AvailableTypes.Clear();
        AvailableTypes.Add(LogType.All);
        foreach (var t in types)
        {
            AvailableTypes.Add(t);
        }

        if (SelectedType != LogType.All && !types.Contains(SelectedType))
        {
            SelectedType = LogType.All;
        }

        OnPropertyChanged(nameof(SelectedType));
        TypesChanged?.Invoke(this, SelectedType);
    }

    private void UpdateAvailableDates(DateTime? minDate = null, DateTime? maxDate = null)
    {
        if (_suppressAvailableTypesUpdate) return;

        if (minDate is not null && maxDate is not null)
        {
            FilterFromDate = minDate;
            FilterToDate = maxDate;
            return;
        }

        if (LogFilesEntries == null || LogFilesEntries.Count == 0)
        {
            return;
        }

        var (first, last) = GetEntryDayRange();
        FilterFromDate = first;
        FilterToDate = last;
    }

    /// <summary>
    /// The first and last day of the entries. Scans all entries only when the range kept by
    /// <see cref="TrackEntryDayRange"/> does not describe them.
    /// </summary>
    private (DateTime First, DateTime Last) GetEntryDayRange()
    {
        if (_entryDayRange is { } kept && _entryDayRangeCount == LogFilesEntries.Count)
        {
            return kept;
        }

        var first = DateTime.MaxValue;
        var last = DateTime.MinValue;
        foreach (var entry in LogFilesEntries)
        {
            var day = entry.Date.Date;
            if (day < first) first = day;
            if (day > last) last = day;
        }

        _entryDayRange = (first, last);
        _entryDayRangeCount = LogFilesEntries.Count;
        return (first, last);
    }

    /// <summary>
    /// Widens the kept day range by added entries; drops it on any other change, or when it did not
    /// describe the entries before the change.
    /// </summary>
    private void TrackEntryDayRange(NotifyCollectionChangedEventArgs e)
    {
        if (_entryDayRange is not { } kept
            || e.Action != NotifyCollectionChangedAction.Add
            || e.NewItems is null
            || _entryDayRangeCount + e.NewItems.Count != LogFilesEntries.Count)
        {
            _entryDayRange = null;
            return;
        }

        var (first, last) = kept;
        foreach (LogFileEntry entry in e.NewItems)
        {
            var day = entry.Date.Date;
            if (day < first) first = day;
            if (day > last) last = day;
        }

        _entryDayRange = (first, last);
        _entryDayRangeCount = LogFilesEntries.Count;
    }

    /// <summary>
    /// Sorts by a fixed column (a column header click). Choosing the current sort column again
    /// reverses the direction; a newly chosen Date column starts in the direction from the
    /// settings, any other column ascending.
    /// </summary>
    public void SortByColumn(LogSortColumn column)
    {
        if (column == LogSortColumn.CsvField)
        {
            throw new ArgumentException($"Use {nameof(SortByCsvColumn)} for CSV columns.", nameof(column));
        }

        ApplySortOrder(new LogSortOrder(column, GetNextSortDirection(column, null)));
    }

    /// <summary>
    /// Sorts by a CSV column (a column header click); choosing the current sort column again
    /// reverses the direction. Ignored for columns that the loaded files do not have.
    /// </summary>
    public void SortByCsvColumn(string columnName)
    {
        if (!IsCsvMode || !CsvDisplayColumns.Contains(columnName))
        {
            return;
        }

        ApplySortOrder(new LogSortOrder(
            LogSortColumn.CsvField,
            GetNextSortDirection(LogSortColumn.CsvField, columnName),
            columnName));
    }

    private ListSortDirection GetNextSortDirection(LogSortColumn column, string? csvColumn)
    {
        if (SortOrder is { } current
            && current.Column == column
            && string.Equals(current.CsvColumn, csvColumn, StringComparison.Ordinal))
        {
            return current.Direction == ListSortDirection.Ascending
                ? ListSortDirection.Descending
                : ListSortDirection.Ascending;
        }

        return column == LogSortColumn.Date && Settings?.DateSortDescending == true
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;
    }

    /// <summary>Sort by date in the direction from the settings; without settings, file order.</summary>
    private LogSortOrder? CreateDefaultSortOrder()
    {
        if (Settings is null)
        {
            return null;
        }

        var direction = Settings.DateSortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        return new LogSortOrder(LogSortColumn.Date, direction);
    }

    /// <summary>
    /// Falls back to the default sort when the view is sorted by a CSV column that the loaded
    /// files no longer have.
    /// </summary>
    private void ResetSortIfCsvColumnMissing()
    {
        if (SortOrder is { Column: LogSortColumn.CsvField, CsvColumn: { } csvColumn }
            && (!IsCsvMode || !CsvDisplayColumns.Contains(csvColumn)))
        {
            ApplySortOrder(CreateDefaultSortOrder());
        }
    }

    /// <summary>
    /// Sorts the view with a typed comparer. Assigning CustomSort re-sorts the view once, while
    /// SortDescriptions use a reflection-based comparer and re-sort on every Clear and Add.
    /// </summary>
    private void ApplySortOrder(LogSortOrder? sortOrder)
    {
        SortOrder = sortOrder;
        _logFilesListView.CustomSort = sortOrder is null
            ? null
            : new LogFileEntryComparer(sortOrder, _logFilesListView.Culture);
    }

    private static bool TryParseTimeInput(string? value, out TimeOnly? parsed, out string normalized)
    {
        parsed = null;
        normalized = string.Empty;

        var input = value?.Trim();
        if (string.IsNullOrWhiteSpace(input))
        {
            return true;
        }

        if (!TimeOnly.TryParseExact(input, TimeInputFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return false;
        }

        parsed = time;
        normalized = time.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        return true;
    }

    private void SetErrors(string propertyName, List<string> errors)
    {
        _validationErrors[propertyName] = errors;
        ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(propertyName));
    }

    private void ClearErrors(string propertyName)
    {
        if (_validationErrors.Remove(propertyName))
        {
            ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(propertyName));
        }
    }

    ~LogListViewModel()
    {
        StopAutoReload();
        if (_filterDebounceTimer != null)
        {
            _filterDebounceTimer.Stop();
            _filterDebounceTimer = null;
        }
        _loadCancellation?.Dispose();
    }
}

/// <summary>The rule match selection of a log list changed from <see cref="Previous"/> to <see cref="Current"/>.</summary>
public sealed class RuleMatchSelectionChangedEventArgs(LogFileEntry? previous, LogFileEntry? current) : EventArgs
{
    public LogFileEntry? Previous { get; } = previous;

    public LogFileEntry? Current { get; } = current;
}
