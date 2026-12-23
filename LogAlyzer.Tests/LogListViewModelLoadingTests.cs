#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Threading;
using LogAlyzer.Models;
using LogAlyzer.Services;
using LogAlyzer.ViewModels;
using Xunit;

namespace LogAlyzer.Tests
{
    /// <summary>
    /// Loading and auto-reload must keep the number of whole-view refreshes small: each refresh
    /// re-sorts all entries, so a refresh per chunk or per appended entry makes large logs crawl.
    /// </summary>
    [Collection("AppSettingsManagerSerial")]
    public class LogListViewModelLoadingTests
    {
        private const string HighlightColor = "#FF0000";
        private const int LineCount = 20_000;

        [Theory]
        [InlineData(false, 8)]
        [InlineData(true, 3)]
        public void LoadFiles_LoadsAllEntries_WithFewViewResets(bool fastLoadMode, int maxViewResets)
        {
            RunOnDispatcher(async () =>
            {
                var temp = CreateTempDir("load_" + fastLoadMode);
                try
                {
                    var (vm, _) = CreateViewModel(temp, fastLoadMode);
                    var logPath = Path.Combine(temp, "test.log");
                    WriteLog(logPath, LineCount);

                    var viewResets = 0;
                    ((INotifyCollectionChanged)vm.LogFilesView).CollectionChanged += (_, e) =>
                    {
                        if (e.Action == NotifyCollectionChangedAction.Reset)
                        {
                            viewResets++;
                        }
                    };
                    var highlightsVersionBefore = vm.HighlightsVersion;

                    await vm.LoadFilesFromExternalAsync([logPath]);

                    Assert.Equal(LineCount, vm.LogFilesEntries.Count);
                    Assert.Equal(LineCount, vm.FilteredEntryCount);
                    Assert.Equal(Enumerable.Range(1, LineCount), vm.LogFilesEntries.Select(e => e.LineNumber));
                    Assert.InRange(viewResets, 1, maxViewResets);

                    // Highlights are applied while loading, without a separate pass afterwards.
                    Assert.All(vm.LogFilesEntries, entry => Assert.Equal(
                        entry.Text.Contains("needle") ? HighlightColor : null,
                        entry.HighlightColor));
                    Assert.True(vm.HighlightsVersion > highlightsVersionBefore);

                    vm.RefreshRuleMatchResults(false);
                    Assert.Equal(LineCount / 10, vm.RuleMatchResults.Count);
                }
                finally
                {
                    DeleteTempDir(temp);
                }
            });
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void LoadFiles_HighlightingSwitchedOffWhileLoading_LeavesNoHighlights(bool fastLoadMode, bool viaProfileSelection)
        {
            RunOnDispatcher(async () =>
            {
                var temp = CreateTempDir("highlight_off_" + fastLoadMode + "_" + viaProfileSelection);
                try
                {
                    var (vm, settings) = CreateViewModel(temp, fastLoadMode);
                    var logPath = Path.Combine(temp, "test.log");
                    WriteLog(logPath, LineCount);

                    // Chunks are highlighted while they are loaded. Switch highlighting off as soon
                    // as the first chunk is done, as a user could while a large file loads.
                    var switchedOffWhileLoading = false;
                    vm.PropertyChanged += (_, e) =>
                    {
                        if (switchedOffWhileLoading
                            || e.PropertyName != nameof(LogListViewModel.LoadingStatus)
                            || !vm.IsLoading
                            || vm.LoadingStatus is not string status
                            || !status.StartsWith("Geladen", StringComparison.Ordinal))
                        {
                            return;
                        }

                        switchedOffWhileLoading = true;
                        if (viaProfileSelection)
                        {
                            // What choosing "Keine" in the highlight profile box does.
                            vm.SelectedHighlightRuleProfileOption = vm.HighlightRuleProfileOptions.First(option => option.Profile is null);
                        }
                        else
                        {
                            settings.ApplyHighlightRules = false;
                        }
                    };

                    await vm.LoadFilesFromExternalAsync([logPath]);

                    Assert.True(switchedOffWhileLoading);
                    Assert.Equal(LineCount, vm.LogFilesEntries.Count);
                    Assert.All(vm.LogFilesEntries, entry => Assert.Null(entry.HighlightColor));

                    vm.RefreshRuleMatchResults(false);
                    Assert.Empty(vm.RuleMatchResults);
                }
                finally
                {
                    DeleteTempDir(temp);
                }
            });
        }

        /// <summary>
        /// A load reads the files itself and records how far it read when it is done. An
        /// auto-reload pass that runs during the load would read the same lines again and add
        /// them a second time, so it has to leave the change pending and try again when the
        /// debounce timer fires next, after the load.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AutoReloadPass_WhileLoading_WaitsUntilTheLoadIsDone(bool fastLoadMode)
        {
            const int AppendedLineCount = 1000;
            RunOnDispatcher(async () =>
            {
                var temp = CreateTempDir("reload_while_loading_" + fastLoadMode);
                try
                {
                    var (vm, _) = CreateViewModel(temp, fastLoadMode);
                    var logPath = Path.Combine(temp, "test.log");
                    WriteLog(logPath, LineCount);
                    await vm.LoadFilesFromExternalAsync([logPath]);

                    // Lines are written and the file watcher reports them. Before its debounce
                    // timer fires, the file is loaded again (another parser profile, for example).
                    File.AppendAllText(logPath, LogLines(LineCount, AppendedLineCount));
                    ReportFileChange(vm, logPath);
                    await WaitUntilAsync(() => GetDebounceTimer(vm) is { IsEnabled: true });

                    // The timer fires while the first chunks are being loaded. The change is
                    // recorded again in case the timer already fired before the load.
                    var passRanWhileLoading = false;
                    var changeStillPending = false;
                    var timerRestarted = false;
                    vm.PropertyChanged += (_, e) =>
                    {
                        if (passRanWhileLoading
                            || e.PropertyName != nameof(LogListViewModel.LoadingStatus)
                            || !vm.IsLoading
                            || vm.LoadingStatus is not string status
                            || !status.StartsWith("Geladen", StringComparison.Ordinal))
                        {
                            return;
                        }

                        AddPendingFileChange(vm, logPath);
                        RunAutoReloadPass(vm);
                        passRanWhileLoading = true;
                        changeStillPending = GetPendingFileChanges(vm).Contains(logPath);
                        timerRestarted = GetDebounceTimer(vm) is { IsEnabled: true };
                    };

                    await vm.LoadFilesFromExternalAsync([logPath]);

                    Assert.True(passRanWhileLoading);
                    Assert.True(changeStillPending);
                    Assert.True(timerRestarted);

                    // When the timer fires after the load, the pass starts where the load stopped
                    // reading, so it finds nothing new.
                    await WaitUntilAsync(() => GetPendingFileChanges(vm).Count == 0 && !IsAutoReloadPassRunning(vm));
                    Assert.Equal(
                        Enumerable.Range(1, LineCount + AppendedLineCount),
                        vm.LogFilesEntries.Select(entry => entry.LineNumber));
                }
                finally
                {
                    DeleteTempDir(temp);
                }
            });
        }

        /// <summary>
        /// The other way round: a load that starts while an auto-reload pass reads the file has to
        /// wait for the pass. Otherwise the pass adds what it read to the list the load fills, and
        /// the load reads those lines as well.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Load_WhileAnAutoReloadPassRuns_WaitsForThePass(bool fastLoadMode)
        {
            const int AppendedLineCount = 1000;
            RunOnDispatcher(async () =>
            {
                var temp = CreateTempDir("load_while_reloading_" + fastLoadMode);
                try
                {
                    var (vm, _) = CreateViewModel(temp, fastLoadMode);
                    var logPath = Path.Combine(temp, "test.log");
                    WriteLog(logPath, LineCount);
                    await vm.LoadFilesFromExternalAsync([logPath]);

                    File.AppendAllText(logPath, LogLines(LineCount, AppendedLineCount));
                    AddPendingFileChange(vm, logPath);
                    RunAutoReloadPass(vm);
                    await vm.LoadFilesFromExternalAsync([logPath]);
                    await WaitUntilAsync(() => !IsAutoReloadPassRunning(vm));

                    Assert.Equal(
                        Enumerable.Range(1, LineCount + AppendedLineCount),
                        vm.LogFilesEntries.Select(entry => entry.LineNumber));
                }
                finally
                {
                    DeleteTempDir(temp);
                }
            });
        }

        [Theory]
        [InlineData(3)]
        [InlineData(1500)]
        public void AppendReloadedEntries_AddsEntries_AndUpdatesState(int appendCount)
        {
            RunOnDispatcher(() =>
            {
                var temp = CreateTempDir("append_" + appendCount);
                try
                {
                    var (vm, _) = CreateViewModel(temp, fastLoadMode: false);
                    var start = new DateTime(2026, 12, 1, 8, 0, 0);
                    for (var i = 0; i < 10; i++)
                    {
                        vm.LogFilesEntries.Add(new LogFileEntry
                        {
                            LineNumber = i + 1,
                            Date = start.AddSeconds(i),
                            Type = LogType.Info,
                            Text = "existing " + i
                        });
                    }

                    var appended = Enumerable.Range(0, appendCount)
                        .Select(i => new LogFileEntry
                        {
                            Date = start.AddMinutes(1).AddSeconds(i),
                            Type = i == 0 ? LogType.Error : LogType.Info,
                            Text = i % 2 == 0 ? "appended needle " + i : "appended " + i
                        })
                        .ToList();
                    var highlightsVersionBefore = vm.HighlightsVersion;

                    typeof(LogListViewModel)
                        .GetMethod("AppendReloadedEntries", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(vm, [appended]);

                    Assert.Equal(10 + appendCount, vm.LogFilesEntries.Count);
                    Assert.Equal(10 + appendCount, vm.FilteredEntryCount);
                    Assert.Equal(Enumerable.Range(11, appendCount), appended.Select(e => e.LineNumber));
                    Assert.Contains(LogType.Error, vm.AvailableTypes);
                    Assert.All(appended, entry => Assert.Equal(
                        entry.Text.Contains("needle") ? HighlightColor : null,
                        entry.HighlightColor));
                    Assert.True(vm.HighlightsVersion > highlightsVersionBefore);

                    // Default sort is newest first: the view must place the new entries on top.
                    var newest = appended.MaxBy(e => e.Date);
                    Assert.Same(newest, vm.LogFilesView.Cast<LogFileEntry>().First());
                    return Task.CompletedTask;
                }
                finally
                {
                    DeleteTempDir(temp);
                }
            });
        }

        [Fact]
        public void DateRange_FollowsAppendedEntries_AndIsScannedAgainAfterOtherChanges()
        {
            RunOnDispatcher(() =>
            {
                var temp = CreateTempDir("date_range");
                try
                {
                    var (vm, _) = CreateViewModel(temp, fastLoadMode: false);
                    static LogFileEntry Entry(int day) => new()
                    {
                        Date = new DateTime(2026, 12, day, 12, 0, 0, DateTimeKind.Local),
                        Type = LogType.Info,
                        Text = "day " + day
                    };
                    void Append(params LogFileEntry[] entries) => typeof(LogListViewModel)
                        .GetMethod("AppendReloadedEntries", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(vm, [entries.ToList()]);
                    void AssertRange(int firstDay, int lastDay)
                    {
                        Assert.Equal(new DateTime(2026, 12, firstDay, 0, 0, 0, DateTimeKind.Local), vm.FilterFromDate);
                        Assert.Equal(new DateTime(2026, 12, lastDay, 0, 0, 0, DateTimeKind.Local), vm.FilterToDate);
                    }

                    var first = Entry(2);
                    vm.LogFilesEntries.Add(first);
                    vm.LogFilesEntries.Add(Entry(4));
                    AssertRange(2, 4);

                    // Appended entries widen the range at both ends.
                    var earlier = Entry(1);
                    Append(Entry(6), earlier);
                    AssertRange(1, 6);

                    // Removing entries can narrow the range, so it is scanned again.
                    vm.LogFilesEntries.Remove(earlier);
                    AssertRange(2, 6);
                    vm.LogFilesEntries.Remove(first);
                    AssertRange(4, 6);

                    // A bulk add (Reset) is scanned again too.
                    vm.LogFilesEntries.AddRange([Entry(8)]);
                    AssertRange(4, 8);
                    Append(Entry(9));
                    AssertRange(4, 9);
                    return Task.CompletedTask;
                }
                finally
                {
                    DeleteTempDir(temp);
                }
            });
        }

        private static (LogListViewModel ViewModel, SettingsViewModel Settings) CreateViewModel(string settingsDir, bool fastLoadMode)
        {
            AppSettingsManager.Initialize(settingsDir);
            var settingsVm = new SettingsViewModel
            {
                MaxEntriesPerList = 1_000_000,
                FastLoadMode = fastLoadMode,
                ApplyHighlightRules = true,
                DateSortDescending = true
            };

            var profile = new HighlightRuleProfile
            {
                Name = "Test",
                Rules = [new HighlightRule { SearchText = "needle", Color = HighlightColor, IsEnabled = true }]
            };
            settingsVm.HighlightRuleProfiles.Add(profile);

            var vm = new LogListViewModel(AppSettingsManager.Instance, null, settingsVm)
            {
                SelectedHighlightRuleProfile = profile
            };
            return (vm, settingsVm);
        }

        private static void WriteLog(string path, int lineCount) => File.WriteAllText(path, LogLines(0, lineCount));

        private static string LogLines(int firstLine, int lineCount)
        {
            var start = new DateTime(2026, 12, 1, 8, 0, 0);
            var builder = new StringBuilder();
            for (var i = firstLine; i < firstLine + lineCount; i++)
            {
                var text = i % 10 == 0 ? $"message {i} with needle" : $"message {i}";
                builder.Append(start.AddMilliseconds(i * 7L).ToString("dd.MM.yyyy HH:mm:ss.fff"))
                    .Append(" | INFO | ")
                    .Append(text)
                    .Append('\n');
            }

            return builder.ToString();
        }

        private static HashSet<string> GetPendingFileChanges(LogListViewModel vm) =>
            (HashSet<string>)typeof(LogListViewModel)
                .GetField("_pendingFileChanges", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(vm)!;

        // What the file watcher reports when a loaded file changes: the change is recorded and
        // the debounce timer is created or restarted.
        private static void ReportFileChange(LogListViewModel vm, string path) =>
            typeof(LogListViewModel)
                .GetMethod("FileSystemWatcher_Changed", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(vm, [null, new FileSystemEventArgs(WatcherChangeTypes.Changed, Path.GetDirectoryName(path)!, Path.GetFileName(path))]);

        // Records a change as the file watcher does, without touching the debounce timer.
        private static void AddPendingFileChange(LogListViewModel vm, string path)
        {
            var changeSync = typeof(LogListViewModel)
                .GetField("_changeSync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(vm)!;
            lock (changeSync)
            {
                GetPendingFileChanges(vm).Add(path);
            }
        }

        private static DispatcherTimer? GetDebounceTimer(LogListViewModel vm) =>
            (DispatcherTimer?)typeof(LogListViewModel)
                .GetField("_debounceTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(vm);

        // What the auto-reload debounce timer does when it fires.
        private static void RunAutoReloadPass(LogListViewModel vm) =>
            typeof(LogListViewModel)
                .GetMethod("DebounceTimer_Tick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(vm, [null, EventArgs.Empty]);

        private static bool IsAutoReloadPassRunning(LogListViewModel vm) =>
            (int)typeof(LogListViewModel)
                .GetField("_isProcessingAutoReload", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(vm)! != 0;

        // Polls on the dispatcher thread, so timers and queued dispatcher work keep running.
        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for auto-reload.");
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }

        private static void RunOnDispatcher(Func<Task> body) => StaTestHelper.RunOnDispatcher(body);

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
