#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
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

        private static void WriteLog(string path, int lineCount)
        {
            var start = new DateTime(2026, 12, 1, 8, 0, 0);
            var builder = new StringBuilder();
            for (var i = 0; i < lineCount; i++)
            {
                var text = i % 10 == 0 ? $"message {i} with needle" : $"message {i}";
                builder.Append(start.AddMilliseconds(i * 7L).ToString("dd.MM.yyyy HH:mm:ss.fff"))
                    .Append(" | INFO | ")
                    .Append(text)
                    .Append('\n');
            }

            File.WriteAllText(path, builder.ToString());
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
