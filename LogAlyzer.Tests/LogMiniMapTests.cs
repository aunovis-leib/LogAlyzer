#nullable enable
using LogAlyzer.Controls;
using LogAlyzer.Models;
using System;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Xunit;

namespace LogAlyzer.Tests
{
    public class LogMiniMapTests
    {
        /// <summary>
        /// The minimap sits in the scroll bar, which is not visible while the list fits on screen.
        /// A render pass in that state must still draw: when the scroll bar comes back without a
        /// change of the entries, nothing renders again, and an empty map takes no clicks.
        /// </summary>
        [Fact]
        public void RenderedWhileNotVisible_IsDrawnOnceShown()
        {
            StaTestHelper.Run(() =>
            {
                var entries = new ObservableCollection<LogFileEntry>
                {
                    new() { Date = new DateTime(2024, 1, 1), Text = "error", HighlightColor = "#FF0000" }
                };
                var map = new LogMiniMap { Entries = entries, Width = 10, Height = 100 };
                var parent = new Border { Child = map, Visibility = Visibility.Hidden };
                var window = new Window
                {
                    Content = parent,
                    Left = -10000,
                    Top = -10000,
                    Width = 100,
                    Height = 200,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    ShowActivated = false
                };

                try
                {
                    window.Show();
                    window.UpdateLayout();

                    parent.Visibility = Visibility.Visible;
                    window.UpdateLayout();

                    Assert.NotNull(VisualTreeHelper.GetDrawing(map));
                }
                finally
                {
                    window.Close();
                }
            });
        }
    }
}
