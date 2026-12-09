#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Data;
using LogAlyzer.Collections;
using LogAlyzer.Models;
using LogAlyzer.Services;
using LogAlyzer.ViewModels;
using Xunit;

namespace LogAlyzer.Tests
{
    /// <summary>
    /// The sort order lives in the view model and is applied as a typed CustomSort comparer;
    /// SortDescriptions (reflection-based and much slower on large logs) must stay unused.
    /// </summary>
    [Collection("AppSettingsManagerSerial")]
    public class LogListViewModelSortingTests
    {
        private static readonly LogSortOrder DateAscending = new(LogSortColumn.Date, ListSortDirection.Ascending);
        private static readonly LogSortOrder DateDescending = new(LogSortColumn.Date, ListSortDirection.Descending);

        [Fact]
        public void HeaderClicks_ToggleDirection_AndStartDateInSettingsDirection()
        {
            StaTestHelper.Run(() =>
            {
                var temp = CreateTempDir("sort_header");
                try
                {
                    var (vm, _) = CreateViewModel(temp, dateSortDescending: true);
                    var view = (ListCollectionView)vm.LogFilesView;
                    Assert.Equal(DateDescending, vm.SortOrder);
                    Assert.IsType<LogFileEntryComparer>(view.CustomSort);

                    var start = new DateTime(2026, 12, 1, 8, 0, 0);
                    var a = new LogFileEntry { LineNumber = 1, Date = start, Type = LogType.Warning, Text = "bravo" };
                    var b = new LogFileEntry { LineNumber = 2, Date = start, Type = LogType.Error, Text = "alpha" };
                    var c = new LogFileEntry { LineNumber = 3, Date = start.AddSeconds(1), Type = LogType.Info, Text = "charlie" };
                    vm.LogFilesEntries.Add(a);
                    vm.LogFilesEntries.Add(b);
                    vm.LogFilesEntries.Add(c);

                    // Newest first; equal timestamps by descending line number.
                    Assert.Equal(new[] { c, b, a }, ViewOrder(vm));

                    vm.SortByColumn(LogSortColumn.Date);
                    Assert.Equal(DateAscending, vm.SortOrder);
                    Assert.Equal(new[] { a, b, c }, ViewOrder(vm));

                    vm.SortByColumn(LogSortColumn.Type);
                    Assert.Equal(new[] { b, c, a }, ViewOrder(vm));

                    vm.SortByColumn(LogSortColumn.Type);
                    Assert.Equal(new[] { a, c, b }, ViewOrder(vm));

                    vm.SortByColumn(LogSortColumn.Text);
                    Assert.Equal(new[] { b, a, c }, ViewOrder(vm));

                    // Without CSV columns a CSV sort request changes nothing.
                    vm.SortByCsvColumn("Text");
                    Assert.Equal(new LogSortOrder(LogSortColumn.Text, ListSortDirection.Ascending), vm.SortOrder);

                    vm.SortByColumn(LogSortColumn.Date);
                    Assert.Equal(DateDescending, vm.SortOrder);
                    Assert.Empty(view.SortDescriptions);
                }
                finally
                {
                    DeleteTempDir(temp);
                }
            });
        }

        [Fact]
        public void HeaderSort_IsKept_WhenTheFileIsLoadedAgain()
        {
            StaTestHelper.RunOnDispatcher(async () =>
            {
                var temp = CreateTempDir("sort_reload");
                try
                {
                    var logPath = Path.Combine(temp, "test.log");
                    WriteLog(logPath, "charlie", "alpha", "bravo");
                    var (vm, _) = CreateViewModel(temp, dateSortDescending: true);

                    await vm.LoadFilesFromExternalAsync([logPath]);
                    vm.SortByColumn(LogSortColumn.Text);
                    await vm.LoadFilesFromExternalAsync([logPath]);

                    Assert.Equal(new LogSortOrder(LogSortColumn.Text, ListSortDirection.Ascending), vm.SortOrder);
                    Assert.Equal(new[] { "alpha", "bravo", "charlie" }, ViewOrder(vm).Select(e => e.Text));
                }
                finally
                {
                    DeleteTempDir(temp);
                }
            });
        }

        [Fact]
        public void CsvSort_IsKeptWhileTheColumnExists_AndFallsBackToDefaultOtherwise()
        {
            StaTestHelper.RunOnDispatcher(async () =>
            {
                var temp = CreateTempDir("sort_csv");
                try
                {
                    var csvPath = Path.Combine(temp, "test.csv");
                    File.WriteAllText(csvPath,
                        "Timestamp,Level,Count\n"
                        + "01.12.2026 08:00:00.000,Info,100\n"
                        + "01.12.2026 08:00:01.000,Info,9\n"
                        + "01.12.2026 08:00:02.000,Info,10\n");
                    var logPath = Path.Combine(temp, "test.log");
                    WriteLog(logPath, "first", "second", "third");
                    var (vm, _) = CreateViewModel(temp, dateSortDescending: true);

                    await vm.LoadFilesFromExternalAsync([csvPath]);
                    Assert.True(vm.IsCsvMode);

                    vm.SortByCsvColumn("Count");
                    Assert.Equal(new[] { "9", "10", "100" }, ViewOrder(vm).Select(e => e["Count"]));
                    vm.SortByCsvColumn("Count");
                    Assert.Equal(new[] { "100", "10", "9" }, ViewOrder(vm).Select(e => e["Count"]));

                    await vm.LoadFilesFromExternalAsync([csvPath]);
                    Assert.Equal(new LogSortOrder(LogSortColumn.CsvField, ListSortDirection.Descending, "Count"), vm.SortOrder);
                    Assert.Equal(new[] { "100", "10", "9" }, ViewOrder(vm).Select(e => e["Count"]));

                    await vm.LoadFilesFromExternalAsync([logPath]);
                    Assert.False(vm.IsCsvMode);
                    Assert.Equal(DateDescending, vm.SortOrder);
                    Assert.Equal(new[] { "third", "second", "first" }, ViewOrder(vm).Select(e => e.Text));
                }
                finally
                {
                    DeleteTempDir(temp);
                }
            });
        }

        [Fact]
        public void AutoReloadToggle_SortsNewestFirst_AndRestoresTheDefaultSort()
        {
            StaTestHelper.RunOnDispatcher(async () =>
            {
                var temp = CreateTempDir("sort_autoreload");
                try
                {
                    var logPath = Path.Combine(temp, "test.log");
                    WriteLog(logPath, "first", "second", "third");
                    var (vm, settings) = CreateViewModel(temp, dateSortDescending: false);

                    await vm.LoadFilesFromExternalAsync([logPath]);
                    Assert.Equal(DateAscending, vm.SortOrder);

                    settings.AutoReloadLogFiles = true;
                    try
                    {
                        Assert.Equal(DateDescending, vm.SortOrder);
                        Assert.Equal(new[] { "third", "second", "first" }, ViewOrder(vm).Select(e => e.Text));
                    }
                    finally
                    {
                        settings.AutoReloadLogFiles = false;
                    }

                    Assert.Equal(DateAscending, vm.SortOrder);
                    Assert.Equal(new[] { "first", "second", "third" }, ViewOrder(vm).Select(e => e.Text));
                }
                finally
                {
                    DeleteTempDir(temp);
                }
            });
        }

        private static (LogListViewModel ViewModel, SettingsViewModel Settings) CreateViewModel(string settingsDir, bool dateSortDescending)
        {
            AppSettingsManager.Initialize(settingsDir);
            var settingsVm = new SettingsViewModel
            {
                MaxEntriesPerList = 1_000_000,
                DateSortDescending = dateSortDescending
            };

            return (new LogListViewModel(AppSettingsManager.Instance, null, settingsVm), settingsVm);
        }

        private static List<LogFileEntry> ViewOrder(LogListViewModel vm) => vm.LogFilesView.Cast<LogFileEntry>().ToList();

        /// <summary>Writes one entry per text, one second apart, in the given order.</summary>
        private static void WriteLog(string path, params string[] texts)
        {
            var start = new DateTime(2026, 12, 1, 8, 0, 0);
            var builder = new StringBuilder();
            for (var i = 0; i < texts.Length; i++)
            {
                builder.Append(start.AddSeconds(i).ToString("dd.MM.yyyy HH:mm:ss.fff"))
                    .Append(" | INFO | ")
                    .Append(texts[i])
                    .Append('\n');
            }

            File.WriteAllText(path, builder.ToString());
        }

        private static string CreateTempDir(string name)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "LogAlyzerTests", name + "_" + Guid.NewGuid());
            Directory.CreateDirectory(tempDir);
            return tempDir;
        }

        private static void DeleteTempDir(string path)
        {
            try
            {
                Directory.Delete(path, true);
            }
            catch (IOException)
            {
                // Best effort: a file handle may still be closing.
            }
        }
    }
}
