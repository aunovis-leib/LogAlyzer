#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace LogAlyzer.Tests
{
    /// <summary>
    /// Checks settings in LogListView.xaml that a view model test cannot see. The view itself needs
    /// the application resources, so the markup is read from the source tree instead.
    /// </summary>
    public class LogListViewXamlTests
    {
        private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        /// <summary>
        /// The rule matches are replaced with a single Reset notification. A list that follows the
        /// current item of its view would then select the first match whenever the selected one
        /// disappears (a rule is switched off, a filter hides the entry), and through the global
        /// selection the log list would scroll to that match.
        /// </summary>
        [Fact]
        public void RuleMatchResultsListView_DoesNotFollowTheCurrentItem()
        {
            Assert.Equal("False", (string?)LoadRuleMatchResultsListView().Attribute("IsSynchronizedWithCurrentItem"));
        }

        /// <summary>
        /// Every log list has its own rule match list. Bound to one selection shared by all lists, a
        /// list whose selected match disappears would clear the selection shown by the other lists.
        /// </summary>
        [Fact]
        public void RuleMatchResultsListView_BindsTheSelectionOfItsOwnList()
        {
            Assert.Equal(
                "{Binding SelectedRuleMatchResult, Mode=TwoWay}",
                (string?)LoadRuleMatchResultsListView().Attribute("SelectedItem"));
        }

        private static XElement LoadRuleMatchResultsListView()
        {
            var document = XDocument.Load(FindSourceFile("LogAlyzer", "Views", "LogListView.xaml"));
            return document.Descendants(Presentation + "ListView")
                .Single(element => (string?)element.Attribute(Xaml + "Name") == "RuleMatchResultsListView");
        }

        private static string FindSourceFile(params string[] relativePath)
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine([directory.FullName, .. relativePath]);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new FileNotFoundException("Source file not found above the test output directory.", Path.Combine(relativePath));
        }
    }
}
