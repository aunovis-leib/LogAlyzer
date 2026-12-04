#nullable enable
using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace LogAlyzer.Tests
{
    internal static class StaTestHelper
    {
        /// <summary>
        /// Runs an async test body on an STA thread with a running dispatcher, so that awaits
        /// resume on the thread that owns the collection view, as they do in the application.
        /// </summary>
        public static void RunOnDispatcher(Func<Task> body)
        {
            Run(() =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                var frame = new DispatcherFrame();
                ExceptionDispatchInfo? failure = null;

                async Task RunBodyAsync()
                {
                    try
                    {
                        await body();
                    }
                    catch (Exception ex)
                    {
                        failure = ExceptionDispatchInfo.Capture(ex);
                    }
                    finally
                    {
                        frame.Continue = false;
                    }
                }

                _ = RunBodyAsync();
                Dispatcher.PushFrame(frame);
                dispatcher.InvokeShutdown();
                failure?.Throw();
            });
        }

        public static void Run(Action action)
        {
            Exception? ex = null;
            var thread = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    ex = e;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (ex is not null)
                throw new AggregateException(ex);
        }

        public static T Run<T>(Func<T> func)
        {
            Exception? ex = null;
            T? result = default;
            var thread = new Thread(() =>
            {
                try
                {
                    result = func();
                }
                catch (Exception e)
                {
                    ex = e;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (ex is not null)
                throw new AggregateException(ex);
            return result!;
        }

        public static void Run(Func<Task> func)
        {
            Exception? ex = null;
            var thread = new Thread(() =>
            {
                try
                {
                    func().GetAwaiter().GetResult();
                }
                catch (Exception e)
                {
                    ex = e;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (ex is not null)
                throw new AggregateException(ex);
        }
    }
}
