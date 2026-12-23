using LogAlyzer.Models;
using LogAlyzer.Services;
using LogAlyzer.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace LogAlyzer.Tests
{
    [Collection("AppSettingsManagerSerial")]
    public class MainViewModelTests
    {
        private static string CreateTempDir(string name)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "LogAlyzerTests", name + "_" + Guid.NewGuid().ToString());
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            Directory.CreateDirectory(tempDir);
            return tempDir;
        }

        private static async Task WaitForSearchResultsAsync(MainViewModel vm, int expectedCount)
        {
            var timeout = DateTime.UtcNow.AddSeconds(2);
            while (vm.SearchResults.Count != expectedCount && DateTime.UtcNow < timeout)
            {
                await Task.Delay(25).ConfigureAwait(false);
            }

            Assert.Equal(expectedCount, vm.SearchResults.Count);
        }

        [Fact]
        public void Constructor_SelectsFirstParserProfileByDefault()
        {
            StaTestHelper.Run(() =>
            {
                var temp = CreateTempDir("main_profile_default_selection");
                AppSettingsManager.Initialize(temp);
                var manager = AppSettingsManager.Instance;
                manager.Settings.ParserProfiles.Add(new ParserProfile
                {
                    Name = "CustomProfile"
                });
                manager.Save();

                var vm = new MainViewModel(manager);

                Assert.NotNull(vm.SelectedProfile);
                Assert.Equal("CustomProfile", vm.SelectedProfile!.Name);
            });
        }

        [Fact]
        public void ShowSearchResultsTab_Is_True_Only_With_SearchText()
        {
            StaTestHelper.Run(() =>
            {
                var temp = CreateTempDir("main_search_visibility");
                AppSettingsManager.Initialize(temp);
                var vm = new MainViewModel(AppSettingsManager.Instance);

                Assert.False(vm.ShowSearchResultsTab);

                vm.GlobalSearchText = "error";
                Assert.True(vm.ShowSearchResultsTab);

                vm.GlobalSearchText = "   ";
                Assert.False(vm.ShowSearchResultsTab);
            });
        }

        [Fact]
        public void Search_Finds_Matches_In_Text_RawLine_And_Detail_Across_Lists()
        {
            StaTestHelper.Run(async () =>
            {
                var temp = CreateTempDir("main_search_results");
                AppSettingsManager.Initialize(temp);
                var vm = new MainViewModel(AppSettingsManager.Instance);

                var list1 = vm.Lists[0];
                var entryByText = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 10, 0, 0),
                    Type = LogType.Info,
                    Text = "contains needle",
                    RawLine = "raw 1"
                };
                list1.LogFilesEntries.Add(entryByText);

                vm.AddListCommand.Execute(null);
                var list2 = vm.Lists[1];
                var entryByRawLine = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 10, 1, 0),
                    Type = LogType.Warning,
                    Text = "other",
                    RawLine = "RAW Needle line"
                };
                var entryByDetail = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 10, 2, 0),
                    Type = LogType.Error,
                    Text = "different",
                    RawLine = "raw 3",
                    Detail = new[] { "first", "detail has needle value" }
                };
                list2.LogFilesEntries.Add(entryByRawLine);
                list2.LogFilesEntries.Add(entryByDetail);

                vm.GlobalSearchText = "needle";

                await WaitForSearchResultsAsync(vm, 3);

                Assert.Equal(3, vm.SearchResults.Count);
                Assert.Contains(entryByText, vm.SearchResults);
                Assert.Contains(entryByRawLine, vm.SearchResults);
                Assert.Contains(entryByDetail, vm.SearchResults);
            });
        }

        [Fact]
        public void Selecting_Search_Result_Synchronizes_Global_SelectedEntry()
        {
            StaTestHelper.Run(async () =>
            {
                var temp = CreateTempDir("main_search_selection");
                AppSettingsManager.Initialize(temp);
                var vm = new MainViewModel(AppSettingsManager.Instance);

                var entry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 0, 0),
                    Type = LogType.Info,
                    Text = "needle"
                };
                vm.Lists[0].LogFilesEntries.Add(entry);

                vm.GlobalSearchText = "needle";
                await WaitForSearchResultsAsync(vm, 1);
                var result = vm.SearchResults.Single();

                vm.SelectedSearchResult = result;

                Assert.Same(result, vm.SelectedEntryGlobal);
            });
        }

        [Fact]
        public void List_Context_Action_Can_Set_GlobalSearchText()
        {
            StaTestHelper.Run(() =>
            {
                var temp = CreateTempDir("main_search_context_action");
                AppSettingsManager.Initialize(temp);
                var vm = new MainViewModel(AppSettingsManager.Instance);

                vm.Lists[0].ApplyGlobalSearchTextCommand.Execute("timeout");

                Assert.Equal("timeout", vm.GlobalSearchText);
                Assert.True(vm.ShowSearchResultsTab);
            });
        }

        [Fact]
        public void List_Context_Action_Can_Set_GlobalSearchText_From_Entry()
        {
            StaTestHelper.Run(() =>
            {
                var temp = CreateTempDir("main_search_context_action_entry");
                AppSettingsManager.Initialize(temp);
                var vm = new MainViewModel(AppSettingsManager.Instance);

                var entry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 0, 0),
                    Type = LogType.Info,
                    Text = "timeout from entry"
                };

                vm.Lists[0].ApplyGlobalSearchTextCommand.Execute(entry);

                Assert.Equal("timeout from entry", vm.GlobalSearchText);
                Assert.True(vm.ShowSearchResultsTab);
            });
        }

        [Fact]
        public void NavigateToSearchResult_Selects_Entry_In_Owning_List()
        {
            StaTestHelper.Run(() =>
            {
                var temp = CreateTempDir("main_search_navigate_to_result");
                AppSettingsManager.Initialize(temp);
                var vm = new MainViewModel(AppSettingsManager.Instance);

                vm.SettingsVM!.SyncSelectionAcrossLists = false;

                vm.AddListCommand.Execute(null);
                var firstList = vm.Lists[0];
                var secondList = vm.Lists[1];

                var firstEntry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 0, 0),
                    Type = LogType.Info,
                    Text = "first"
                };

                var secondEntry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 1, 0),
                    Type = LogType.Warning,
                    Text = "second"
                };

                firstList.LogFilesEntries.Add(firstEntry);
                secondList.LogFilesEntries.Add(secondEntry);

                var navigated = vm.NavigateToSearchResult(secondEntry);

                Assert.True(navigated);
                Assert.Same(secondEntry, vm.SelectedEntryGlobal);
                Assert.Same(secondEntry, secondList.SelectedEntry);
                Assert.NotSame(secondEntry, firstList.SelectedEntry);
                Assert.True(secondEntry.IsDetailVisible);
            });
        }

        [Fact]
        public void RuleMatchResults_Are_Isolated_Per_List()
        {
            StaTestHelper.Run(() =>
            {
                var temp = CreateTempDir("main_rule_matches_per_list");
                AppSettingsManager.Initialize(temp);
                var vm = new MainViewModel(AppSettingsManager.Instance);
                var firstList = vm.Lists[0];

                vm.AddListCommand.Execute(null);
                var secondList = vm.Lists[1];

                var firstEntry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 0, 0),
                    Type = LogType.Error,
                    Text = "timeout in first log"
                };
                var secondEntry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 1, 0),
                    Type = LogType.Error,
                    Text = "timeout in second log"
                };

                firstList.LogFilesEntries.Add(firstEntry);
                secondList.LogFilesEntries.Add(secondEntry);

                vm.SettingsVM!.HighlightSearchText = "timeout";
                vm.SettingsVM.HighlightColor = "#FFFF00";
                vm.SettingsVM.AddHighlightRuleCommand.Execute(null);

                Assert.Contains(firstEntry, firstList.RuleMatchResults);
                Assert.DoesNotContain(secondEntry, firstList.RuleMatchResults);
                Assert.Contains(secondEntry, secondList.RuleMatchResults);
                Assert.DoesNotContain(firstEntry, secondList.RuleMatchResults);
                Assert.Contains(firstEntry, vm.RuleMatchResults);
                Assert.Contains(secondEntry, vm.RuleMatchResults);
            });
        }

        [Fact]
        public void LogLists_CanUseDifferentHighlightRuleProfiles()
        {
            StaTestHelper.Run(() =>
            {
                var temp = CreateTempDir("main_highlight_profiles_per_list");
                AppSettingsManager.Initialize(temp);
                var vm = new MainViewModel(AppSettingsManager.Instance);
                var settings = vm.SettingsVM!;
                var firstList = vm.Lists[0];

                vm.AddListCommand.Execute(null);
                var secondList = vm.Lists[1];

                settings.HighlightSearchText = "first-only";
                settings.HighlightColor = "#FFFF00";
                settings.AddHighlightRuleCommand.Execute(null);
                var firstProfile = settings.SelectedHighlightRuleProfile!;

                settings.AddHighlightRuleProfileCommand.Execute(null);
                settings.HighlightSearchText = "second-only";
                settings.HighlightColor = "#00FF00";
                settings.AddHighlightRuleCommand.Execute(null);
                var secondProfile = settings.SelectedHighlightRuleProfile!;

                firstList.SelectedHighlightRuleProfile = firstProfile;
                secondList.SelectedHighlightRuleProfile = secondProfile;

                var firstListFirstEntry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 0, 0),
                    Type = LogType.Error,
                    Text = "first-only entry"
                };
                var firstListSecondEntry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 1, 0),
                    Type = LogType.Warning,
                    Text = "second-only entry"
                };
                var secondListFirstEntry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 0, 0),
                    Type = LogType.Error,
                    Text = "first-only entry"
                };
                var secondListSecondEntry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 1, 0),
                    Type = LogType.Warning,
                    Text = "second-only entry"
                };

                firstList.LogFilesEntries.Add(firstListFirstEntry);
                firstList.LogFilesEntries.Add(firstListSecondEntry);
                secondList.LogFilesEntries.Add(secondListFirstEntry);
                secondList.LogFilesEntries.Add(secondListSecondEntry);

                Assert.Equal("#FFFF00", firstListFirstEntry.HighlightColor);
                Assert.Null(firstListSecondEntry.HighlightColor);
                Assert.Null(secondListFirstEntry.HighlightColor);
                Assert.Equal("#00FF00", secondListSecondEntry.HighlightColor);
                Assert.Equal("first-only", firstListFirstEntry.MatchedHighlightRule);
                Assert.Null(firstListSecondEntry.MatchedHighlightRule);
                Assert.Null(secondListFirstEntry.MatchedHighlightRule);
                Assert.Equal("second-only", secondListSecondEntry.MatchedHighlightRule);
            });
        }

        [Fact]
        public void LogList_CanSelectNoHighlightRuleProfile()
        {
            StaTestHelper.Run(() =>
            {
                var temp = CreateTempDir("main_no_highlight_profile");
                AppSettingsManager.Initialize(temp);
                var vm = new MainViewModel(AppSettingsManager.Instance);
                var settings = vm.SettingsVM!;
                var list = vm.Lists[0];

                settings.HighlightSearchText = "timeout";
                settings.HighlightColor = "#FFFF00";
                settings.AddHighlightRuleCommand.Execute(null);

                var entry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 0, 0),
                    Type = LogType.Error,
                    Text = "timeout detected"
                };
                list.LogFilesEntries.Add(entry);

                Assert.Equal("#FFFF00", entry.HighlightColor);
                Assert.Contains(entry, list.RuleMatchResults);
                var noProfileOption = list.HighlightRuleProfileOptions[0];

                list.SelectedHighlightRuleProfileOption = noProfileOption;

                Assert.Null(entry.HighlightColor);
                Assert.Null(entry.MatchedHighlightRule);
                Assert.DoesNotContain(entry, list.RuleMatchResults);
                Assert.DoesNotContain(entry, vm.RuleMatchResults);
            });
        }

        [Fact]
        public void RuleMatchResults_Respect_The_List_Filter()
        {
            StaTestHelper.Run(() =>
            {
                var temp = CreateTempDir("main_rule_matches_filter");
                AppSettingsManager.Initialize(temp);
                var vm = new MainViewModel(AppSettingsManager.Instance);
                var list = vm.Lists[0];

                var matchingEntry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 0, 0),
                    Type = LogType.Error,
                    Text = "timeout detected"
                };
                var otherEntry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 1, 0),
                    Type = LogType.Info,
                    Text = "normal operation"
                };

                list.LogFilesEntries.Add(matchingEntry);
                list.LogFilesEntries.Add(otherEntry);

                vm.SettingsVM!.HighlightSearchText = "timeout";
                vm.SettingsVM.HighlightColor = "#FFFF00";
                vm.SettingsVM.AddHighlightRuleCommand.Execute(null);

                Assert.Contains(matchingEntry, vm.RuleMatchResults);

                list.SelectedType = LogType.Info;

                Assert.Contains(matchingEntry, vm.RuleMatchResults);

                vm.SettingsVM.LimitRuleResultsToFilteredEntries = true;

                Assert.DoesNotContain(matchingEntry, vm.RuleMatchResults);

                list.SelectedType = LogType.All;

                Assert.Contains(matchingEntry, vm.RuleMatchResults);
            });
        }

        /// <summary>
        /// Every log list has its own rule match tab. A match that disappears from one list must
        /// not clear the match the user selected in another list.
        /// </summary>
        [Fact]
        public void RuleMatchSelection_IsKept_WhenAMatchDisappearsInAnotherList()
        {
            StaTestHelper.Run(() =>
            {
                var (vm, firstList, secondList, firstMatch, secondMatch) = CreateTwoListsWithRuleMatches("main_rule_match_selection_other_list");

                // What clicking a match in the rule match tab of a list does.
                secondList.SelectedRuleMatchResult = secondMatch;
                firstList.SelectedRuleMatchResult = firstMatch;

                Assert.Same(firstMatch, vm.SelectedRuleMatchResult);
                Assert.Same(firstMatch, firstList.SelectedRuleMatchResult);
                Assert.Null(secondList.SelectedRuleMatchResult);

                secondList.SelectedHighlightRuleProfileOption = NoHighlightRuleProfile(secondList);

                Assert.DoesNotContain(secondMatch, secondList.RuleMatchResults);
                Assert.Same(firstMatch, firstList.SelectedRuleMatchResult);
                Assert.Same(firstMatch, vm.SelectedRuleMatchResult);
            });
        }

        [Fact]
        public void RuleMatchSelection_IsCleared_WhenTheSelectedMatchDisappears()
        {
            StaTestHelper.Run(() =>
            {
                var (vm, firstList, _, firstMatch, _) = CreateTwoListsWithRuleMatches("main_rule_match_selection_gone");
                firstList.SelectedRuleMatchResult = firstMatch;

                firstList.SelectedHighlightRuleProfileOption = NoHighlightRuleProfile(firstList);

                Assert.Null(firstList.SelectedRuleMatchResult);
                Assert.Null(vm.SelectedRuleMatchResult);
            });
        }

        [Fact]
        public void SelectingAMatchInTheLogList_SelectsItInTheRuleMatchesOfItsOwnList()
        {
            StaTestHelper.Run(() =>
            {
                var (vm, firstList, secondList, firstMatch, secondMatch) = CreateTwoListsWithRuleMatches("main_rule_match_selection_from_log");
                secondList.SelectedRuleMatchResult = secondMatch;

                // What clicking the entry in the log list does. The second list then drops its
                // selection, which must not clear the new one.
                firstList.SelectEntryCommand.Execute(firstMatch);

                Assert.Same(firstMatch, vm.SelectedRuleMatchResult);
                Assert.Same(firstMatch, firstList.SelectedRuleMatchResult);
                Assert.Null(secondList.SelectedRuleMatchResult);
            });
        }

        /// <summary>
        /// Loading files into a list replaces all of its matches. The match the user selected in
        /// another list stays selected, and stays one of the rule matches.
        /// </summary>
        [Fact]
        public void RuleMatchSelection_IsKept_WhenAnotherListLoadsFiles()
        {
            StaTestHelper.RunOnDispatcher(async () =>
            {
                var (vm, firstList, secondList, firstMatch, secondMatch) = CreateTwoListsWithRuleMatches("main_rule_match_selection_load");
                firstList.SelectedRuleMatchResult = firstMatch;

                var logDir = CreateTempDir("main_rule_match_selection_load_files");
                var logPath = Path.Combine(logDir, "second.log");
                File.WriteAllText(logPath,
                    "01.01.2024 10:00:00.000 | ERROR | timeout in loaded log\n" +
                    "01.01.2024 10:00:01.000 | INFO | normal operation\n");

                var selectionLostWhileLoading = false;
                firstList.RuleMatchSelectionChanged += (_, e) => selectionLostWhileLoading |= e.Current is null;

                await secondList.LoadFilesFromExternalAsync([logPath]);
                await WaitUntilAsync(() => secondList.RuleMatchResults.Count == 1
                    && vm.RuleMatchResults.Count == 2
                    && !vm.RuleMatchResults.Contains(secondMatch));

                Assert.False(selectionLostWhileLoading);
                Assert.Same(firstMatch, firstList.SelectedRuleMatchResult);
                Assert.Same(firstMatch, vm.SelectedRuleMatchResult);
                Assert.Contains(firstMatch, vm.RuleMatchResults);
            });
        }

        /// <summary>
        /// A rebuild of the rule matches reads every entry of a list, and auto-reload appends to a
        /// list several times a second. A pass must rebuild them once, and only for that list.
        /// </summary>
        [Fact]
        public void AutoReloadPass_RebuildsTheRuleMatchesOnce_OnlyForTheListThatChanged()
        {
            StaTestHelper.RunOnDispatcher(async () =>
            {
                var (vm, firstList, secondList, _, _) = CreateTwoListsWithRuleMatches("main_rule_matches_auto_reload");
                var logPath = Path.Combine(CreateTempDir("main_rule_matches_auto_reload_files"), "first.log");
                File.WriteAllText(logPath, "01.01.2024 10:00:00.000 | ERROR | timeout in loaded log\n");
                await firstList.LoadFilesFromExternalAsync([logPath]);
                Assert.Single(firstList.RuleMatchResults);

                var firstListRebuilds = 0;
                var secondListRebuilds = 0;
                var mergedRebuilds = 0;
                firstList.RuleMatchResults.CollectionChanged += (_, _) => firstListRebuilds++;
                secondList.RuleMatchResults.CollectionChanged += (_, _) => secondListRebuilds++;
                vm.RuleMatchResults.CollectionChanged += (_, _) => mergedRebuilds++;

                File.AppendAllText(logPath, "01.01.2024 10:00:01.000 | ERROR | timeout in appended line\n");
                RunAutoReloadPass(firstList, logPath);
                await WaitUntilAsync(() => firstList.LogFilesEntries.Count == 2 && !IsAutoReloadPassRunning(firstList));

                Assert.Equal(2, firstList.RuleMatchResults.Count);
                Assert.Equal(3, vm.RuleMatchResults.Count);
                Assert.Equal(1, firstListRebuilds);
                Assert.Equal(0, secondListRebuilds);
                Assert.Equal(1, mergedRebuilds);
            });
        }

        /// <summary>
        /// The live tools name an entry by its line in the file as well. Auto-reload counts on from
        /// where the load stopped, across the detail lines of a stack trace.
        /// </summary>
        [Fact]
        public void LiveQuerySource_NumbersTheFileLines_AlsoOfAppendedEntries()
        {
            StaTestHelper.RunOnDispatcher(async () =>
            {
                AppSettingsManager.Initialize(CreateTempDir("main_live_file_lines"));
                var vm = new MainViewModel(AppSettingsManager.Instance);
                var list = vm.Lists[0];
                var logPath = Path.Combine(CreateTempDir("main_live_file_lines_files"), "first.log");
                File.WriteAllText(logPath,
                    "01.01.2024 10:00:00.000 | ERROR | first\n   at Stack.Frame()\n01.01.2024 10:00:01.000 | INFO | second\n");
                await list.LoadFilesFromExternalAsync([logPath]);

                File.AppendAllText(logPath, "   at Stack.Frame()\n01.01.2024 10:00:02.000 | INFO | appended\n");
                RunAutoReloadPass(list, logPath);
                await WaitUntilAsync(() => list.LogFilesEntries.Count == 3 && !IsAutoReloadPassRunning(list));

                var source = vm.GetLiveQuerySource(0);
                Assert.Equal([1, 2, 3], source.Entries.Select(entry => entry.LineNumber));
                Assert.Equal([1, 3, 5], source.Entries.Select(entry => entry.FileLineNumber));
            });
        }

        /// <summary>
        /// A list added with the plus button must be subscribed once, like the first list.
        /// Subscribed twice, every event of the list ran its handler twice.
        /// </summary>
        [Fact]
        public void AddedList_ReachesTheMainViewModelAsOftenAsTheFirstList()
        {
            StaTestHelper.Run(() =>
            {
                var (vm, firstList, secondList, _, _) = CreateTwoListsWithRuleMatches("main_added_list_subscribed_once");
                var refreshes = 0;
                vm.RuleMatchResults.CollectionChanged += (_, _) => refreshes++;

                // A filter change of a list refreshes the rule matches of the main view model.
                firstList.SelectedType = LogType.Error;
                var firstListRefreshes = refreshes;
                refreshes = 0;
                secondList.SelectedType = LogType.Error;

                Assert.True(firstListRefreshes > 0);
                Assert.Equal(firstListRefreshes, refreshes);
            });
        }

        [Fact]
        public void RemovedList_NoLongerReachesTheMainViewModel()
        {
            StaTestHelper.Run(() =>
            {
                AppSettingsManager.Initialize(CreateTempDir("main_removed_list_unsubscribed"));
                var vm = new MainViewModel(AppSettingsManager.Instance);
                vm.AddListCommand.Execute(null);
                var removedList = vm.Lists[1];
                vm.RemoveListCommand.Execute(removedList);
                Assert.DoesNotContain(removedList, vm.Lists);
                var typeToShow = vm.ChartVM.TypeToShow;

                var entry = new LogFileEntry
                {
                    Date = new DateTime(2024, 1, 1, 9, 0, 0),
                    Type = LogType.Warning,
                    Text = "warning in removed list"
                };
                removedList.LogFilesEntries.Add(entry);
                removedList.SelectedType = LogType.Warning;
                removedList.SelectEntryCommand.Execute(entry);

                Assert.Equal(typeToShow, vm.ChartVM.TypeToShow);
                Assert.Null(vm.SelectedEntryGlobal);
            });
        }

        /// <summary>
        /// Pattern matches only feed the pattern match panel. With the panel off, a reload must not
        /// match all entries of all lists again: auto-reload does that on every tick.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Reloading_MatchesThePatterns_OnlyWhileThePatternPanelIsOn(bool showPatternMatchPanel)
        {
            StaTestHelper.RunOnDispatcher(async () =>
            {
                var patternService = new LogPatternService(CreateTempDir("main_pattern_panel_patterns"));
                await patternService.SavePatternAsync(new LogPattern { Id = "timeout", Name = "Timeout", RegexPattern = "timeout" });
                var matches = 0;
                patternService.PatternMatched += (_, _) => Interlocked.Increment(ref matches);

                var previousPatternService = App.PatternService;
                App.PatternService = patternService;
                try
                {
                    AppSettingsManager.Initialize(CreateTempDir("main_pattern_panel"));
                    var vm = new MainViewModel(AppSettingsManager.Instance);
                    vm.SettingsVM!.ShowPatternMatchPanel = showPatternMatchPanel;

                    var logPath = Path.Combine(CreateTempDir("main_pattern_panel_files"), "app.log");
                    File.WriteAllText(logPath, "01.01.2024 10:00:00.000 | ERROR | timeout in loaded log\n");
                    vm.GlobalSearchText = "loaded";

                    await vm.Lists[0].LoadFilesFromExternalAsync([logPath]);
                    // The search results are refreshed after the pattern pass.
                    await WaitUntilAsync(() => vm.SearchResults.Count == 1);

                    Assert.Equal(showPatternMatchPanel, Volatile.Read(ref matches) > 0);
                }
                finally
                {
                    App.PatternService = previousPatternService;
                }
            });
        }

        /// <summary>
        /// A reload cancels the pattern pass still running for the previous one. That pass must end
        /// quietly; an exception would leave the async void reload handler and close the app.
        /// </summary>
        [Fact]
        public void Reloading_WhileAPatternPassRuns_CancelsItWithoutAnException()
        {
            StaTestHelper.RunOnDispatcher(async () =>
            {
                var patternService = new LogPatternService(CreateTempDir("main_pattern_overlap_patterns"));
                await patternService.SavePatternAsync(new LogPattern { Id = "timeout", Name = "Timeout", RegexPattern = "timeout" });
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                using var firstPassHeld = new ManualResetEventSlim();
                using var releaseFirstPass = new ManualResetEventSlim();
                var held = 0;
                patternService.PatternMatched += (_, _) =>
                {
                    // Loading matches on the UI thread; hold the first pass off it, on its first entry.
                    if (!dispatcher.CheckAccess() && Interlocked.Exchange(ref held, 1) == 0)
                    {
                        firstPassHeld.Set();
                        releaseFirstPass.Wait();
                    }
                };

                var previousPatternService = App.PatternService;
                App.PatternService = patternService;
                try
                {
                    AppSettingsManager.Initialize(CreateTempDir("main_pattern_overlap"));
                    var vm = new MainViewModel(AppSettingsManager.Instance);
                    vm.SettingsVM!.ShowPatternMatchPanel = true;

                    var logPath = Path.Combine(CreateTempDir("main_pattern_overlap_files"), "app.log");
                    File.WriteAllText(logPath,
                        "01.01.2024 10:00:00.000 | ERROR | timeout 1\n" +
                        "01.01.2024 10:00:01.000 | ERROR | timeout 2\n" +
                        "01.01.2024 10:00:02.000 | ERROR | timeout 3\n");

                    await vm.Lists[0].LoadFilesFromExternalAsync([logPath]);
                    await WaitUntilAsync(() => firstPassHeld.IsSet);

                    await vm.Lists[0].LoadFilesFromExternalAsync([logPath]);
                    releaseFirstPass.Set();

                    // The first pass checks its token on the next entry; an exception from it would
                    // reach this dispatcher and fail the test.
                    await Task.Delay(100);
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                }
                finally
                {
                    releaseFirstPass.Set();
                    App.PatternService = previousPatternService;
                }
            });
        }

        // Two log lists with one rule match each, found by the same highlight rule.
        private static (MainViewModel Vm, LogListViewModel FirstList, LogListViewModel SecondList, LogFileEntry FirstMatch, LogFileEntry SecondMatch)
            CreateTwoListsWithRuleMatches(string name)
        {
            AppSettingsManager.Initialize(CreateTempDir(name));
            var vm = new MainViewModel(AppSettingsManager.Instance);
            var firstList = vm.Lists[0];
            vm.AddListCommand.Execute(null);
            var secondList = vm.Lists[1];

            var firstMatch = new LogFileEntry
            {
                LineNumber = 5,
                Date = new DateTime(2024, 1, 1, 9, 0, 0),
                Type = LogType.Error,
                Text = "timeout in first log"
            };
            var secondMatch = new LogFileEntry
            {
                LineNumber = 7,
                Date = new DateTime(2024, 1, 1, 9, 1, 0),
                Type = LogType.Error,
                Text = "timeout in second log"
            };
            firstList.LogFilesEntries.Add(firstMatch);
            secondList.LogFilesEntries.Add(secondMatch);

            vm.SettingsVM!.HighlightSearchText = "timeout";
            vm.SettingsVM.HighlightColor = "#FFFF00";
            vm.SettingsVM.AddHighlightRuleCommand.Execute(null);

            Assert.Contains(firstMatch, firstList.RuleMatchResults);
            Assert.Contains(secondMatch, secondList.RuleMatchResults);
            return (vm, firstList, secondList, firstMatch, secondMatch);
        }

        // What the auto-reload debounce timer does when the file watcher reported a change of the file.
        private static void RunAutoReloadPass(LogListViewModel list, string path)
        {
            var changeSync = typeof(LogListViewModel)
                .GetField("_changeSync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(list)!;
            var pendingFileChanges = (HashSet<string>)typeof(LogListViewModel)
                .GetField("_pendingFileChanges", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(list)!;
            lock (changeSync)
            {
                pendingFileChanges.Add(path);
            }

            typeof(LogListViewModel)
                .GetMethod("DebounceTimer_Tick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(list, [null, EventArgs.Empty]);
        }

        private static bool IsAutoReloadPassRunning(LogListViewModel list) =>
            (int)typeof(LogListViewModel)
                .GetField("_isProcessingAutoReload", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(list)! != 0;

        // "Keine" in the highlight profile box of a list.
        private static LogListViewModel.HighlightRuleProfileOption NoHighlightRuleProfile(LogListViewModel list) =>
            list.HighlightRuleProfileOptions.First(option => option.Profile is null);

        // Polls on the dispatcher thread, so queued dispatcher work keeps running.
        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the rule matches.");
                await Task.Delay(10);
            }
        }
    }
}
