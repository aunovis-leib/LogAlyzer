using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using LogAlyzer.Collections;
using Xunit;

namespace LogAlyzer.Tests
{
    public class RangeObservableCollectionTests
    {
        [Fact]
        public void AddRange_RaisesSingleReset()
        {
            var collection = new RangeObservableCollection<int>([1]);
            var events = new List<NotifyCollectionChangedAction>();
            collection.CollectionChanged += (_, e) => events.Add(e.Action);

            collection.AddRange([2, 3, 4]);

            Assert.Equal([1, 2, 3, 4], collection);
            Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        }

        [Fact]
        public void ReplaceAll_ReplacesContent_WithSingleReset()
        {
            var collection = new RangeObservableCollection<int>([1, 2, 3]);
            var events = new List<NotifyCollectionChangedAction>();
            collection.CollectionChanged += (_, e) => events.Add(e.Action);

            collection.ReplaceAll([7, 8]);

            Assert.Equal([7, 8], collection);
            Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        }

        [Fact]
        public void ReplaceAll_AcceptsLazyQueryOverItself()
        {
            var collection = new RangeObservableCollection<int>([1, 2, 3, 4]);

            collection.ReplaceAll(collection.Where(x => x % 2 == 0));

            Assert.Equal([2, 4], collection);
        }

        [Fact]
        public void ReplaceAll_EmptyWithEmpty_RaisesNothing()
        {
            var collection = new RangeObservableCollection<int>();
            var raised = false;
            collection.CollectionChanged += (_, _) => raised = true;

            collection.ReplaceAll([]);

            Assert.False(raised);
        }
    }
}
