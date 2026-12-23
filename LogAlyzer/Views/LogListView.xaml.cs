using LogAlyzer.Models;
using LogAlyzer.ViewModels;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace LogAlyzer.Views;

public partial class LogListView : UserControl
{
    private LogListViewModel? _viewModel;
    private MainViewModel? _mainViewModel;
    private Window? _ownerWindow;

    public LogListView()
    {
        InitializeComponent();
        DataContextChanged += LogListView_DataContextChanged;
        Loaded += LogListView_Loaded;
        Unloaded += LogListView_Unloaded;
    }

    private void LogListView_Loaded(object sender, RoutedEventArgs e)
    {
        _ownerWindow = Window.GetWindow(this);
        if (_ownerWindow is null)
        {
            return;
        }

        _ownerWindow.DataContextChanged -= OwnerWindow_DataContextChanged;
        _ownerWindow.DataContextChanged += OwnerWindow_DataContextChanged;
        AttachMainViewModel(_ownerWindow.DataContext as MainViewModel);
    }

    private void LogListView_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_ownerWindow is not null)
        {
            _ownerWindow.DataContextChanged -= OwnerWindow_DataContextChanged;
        }

        AttachMainViewModel(null);
        _ownerWindow = null;
    }

    private void OwnerWindow_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        AttachMainViewModel(e.NewValue as MainViewModel);
    }

    private void AttachMainViewModel(MainViewModel? vm)
    {
        if (ReferenceEquals(_mainViewModel, vm))
        {
            SelectFirstVisibleBottomTab();
            return;
        }

        if (_mainViewModel is not null)
        {
            _mainViewModel.PropertyChanged -= MainViewModel_PropertyChanged;
        }

        _mainViewModel = vm;

        if (_mainViewModel is not null)
        {
            _mainViewModel.PropertyChanged += MainViewModel_PropertyChanged;
        }

        SelectFirstVisibleBottomTab();
    }

    private void LogListView_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CsvColumnsChanged -= OnCsvColumnsChanged;

            // A rebuilt host may already show the view model in another view.
            if (ReferenceEquals(_viewModel.SelectedItems, LogsListView.SelectedItems))
            {
                _viewModel.SelectedItems = null;
            }
        }

        _viewModel = DataContext as LogListViewModel;

        if (_viewModel is not null)
        {
            _viewModel.CsvColumnsChanged += OnCsvColumnsChanged;
            _viewModel.SelectedItems = LogsListView.SelectedItems;
            RebuildColumns(_viewModel);
        }
    }

    private void OnCsvColumnsChanged(object? sender, System.EventArgs e)
    {
        if (_viewModel is not null)
        {
            RebuildColumns(_viewModel);
        }
    }

    /// <summary>
    /// Rebuilds the GridView columns. The fixed "#" (LineNumber) and "Date" columns are always kept.
    /// In CSV mode the remaining columns are generated dynamically from the profile configuration;
    /// otherwise the default Type/Text columns are restored.
    /// </summary>
    private void RebuildColumns(LogListViewModel vm)
    {
        var gridView = LogGridView;
        if (gridView is null)
        {
            return;
        }

        // Keep the first two fixed columns (# and Date), drop the rest.
        // The sort order belongs to the view model, which drops a sort by a CSV column that is gone.
        while (gridView.Columns.Count > 2)
        {
            gridView.Columns.RemoveAt(gridView.Columns.Count - 1);
        }

        if (vm.IsCsvMode)
        {
            foreach (var columnName in vm.CsvDisplayColumns)
            {
                gridView.Columns.Add(CreateDynamicColumn(columnName));
            }
        }
        else
        {
            gridView.Columns.Add(TypeColumn);
            gridView.Columns.Add(TextColumn);
        }
    }

    private GridViewColumn CreateDynamicColumn(string columnName)
    {
        var header = new GridViewColumnHeader
        {
            Content = columnName,
            Tag = columnName
        };
        header.Click += CsvColumnHeader_Click;

        return new GridViewColumn
        {
            Header = header,
            DisplayMemberBinding = new Binding($"[{columnName}]")
        };
    }

    /// <summary>Header click on a fixed column; its Tag names a <see cref="LogSortColumn"/>.</summary>
    private void GridViewColumnHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is GridViewColumnHeader { Tag: string tag }
            && System.Enum.TryParse<LogSortColumn>(tag, out var column)
            && column != LogSortColumn.CsvField)
        {
            _viewModel?.SortByColumn(column);
        }
    }

    /// <summary>Header click on a dynamic CSV column; its Tag is the column name.</summary>
    private void CsvColumnHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is GridViewColumnHeader { Tag: string columnName })
        {
            _viewModel?.SortByCsvColumn(columnName);
        }
    }

    private void ListViewItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListViewItem item)
        {
            return;
        }

        if (!item.IsSelected)
        {
            item.IsSelected = true;
        }

        item.Focus();
    }

    private void ListViewItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListViewItem item || item.DataContext is not LogFileEntry entry)
        {
            return;
        }

        if (DataContext is LogListViewModel vm && vm.SelectEntryCommand.CanExecute(entry))
        {
            vm.SelectEntryCommand.Execute(entry);
            e.Handled = true;
        }
    }

    private void DetailTextBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void BottomTabs_Loaded(object sender, RoutedEventArgs e)
    {
        SelectFirstVisibleBottomTab();
    }

    private void BottomTab_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        SelectFirstVisibleBottomTab();
    }

    private void MainViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ShowSearchResultsTab)
            || e.PropertyName == nameof(MainViewModel.ShowRuleMatchesTab))
        {
            SelectFirstVisibleBottomTab();
        }
    }

    private void SelectFirstVisibleBottomTab()
    {
        if (!IsLoaded || BottomTabs is null || !BottomTabs.IsVisible)
        {
            return;
        }

        if (BottomTabs.SelectedItem is TabItem selectedTab && selectedTab.Visibility == Visibility.Visible)
        {
            return;
        }

        if (PatternMatchTab is not null && PatternMatchTab.Visibility == Visibility.Visible)
        {
            BottomTabs.SelectedItem = PatternMatchTab;
            return;
        }

        if (LiveChartTab is not null && LiveChartTab.Visibility == Visibility.Visible)
        {
            BottomTabs.SelectedItem = LiveChartTab;
            return;
        }

        if (SearchTab is not null && SearchTab.Visibility == Visibility.Visible)
        {
            BottomTabs.SelectedItem = SearchTab;
            return;
        }

        if (RuleMatchesTab is not null && RuleMatchesTab.Visibility == Visibility.Visible)
        {
            BottomTabs.SelectedItem = RuleMatchesTab;
        }
    }

    private void SearchResultsListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_mainViewModel is null || SearchResultsListView.SelectedItem is not LogFileEntry entry)
        {
            return;
        }

        if (_mainViewModel.NavigateToSearchResult(entry))
        {
            e.Handled = true;
        }
    }

    private void RuleMatchResultsListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_mainViewModel is null || RuleMatchResultsListView.SelectedItem is not LogFileEntry entry)
        {
            return;
        }

        if (_mainViewModel.NavigateToSearchResult(entry))
        {
            e.Handled = true;
        }
    }

    private void ApplyGlobalSearchFromSelection_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not LogListViewModel vm)
        {
            return;
        }

        var selectedEntries = LogsListView.SelectedItems
            .Cast<object>()
            .OfType<LogFileEntry>()
            .ToList();

        object? parameter = selectedEntries.Count switch
        {
            0 => LogsListView.SelectedItem as LogFileEntry,
            1 => selectedEntries[0],
            _ => selectedEntries
        };

        if (vm.ApplyGlobalSearchTextCommand.CanExecute(parameter))
        {
            vm.ApplyGlobalSearchTextCommand.Execute(parameter);
        }
    }

    // Programmatically select an entry and scroll it into view
    public void SelectAndScrollTo(LogFileEntry entry)
    {
        if (entry == null) return;

        // Update selection via binding and control
        LogsListView.SelectedItem = entry;

        void Scroll()
        {
            LogsListView.ScrollIntoView(entry);
            var container = LogsListView.ItemContainerGenerator.ContainerFromItem(entry) as ListViewItem;
            container?.BringIntoView();
        }

        if (LogsListView.ItemContainerGenerator.Status == System.Windows.Controls.Primitives.GeneratorStatus.ContainersGenerated)
        {
            Scroll();
        }
        else
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new System.Action(Scroll));
        }
    }
}
