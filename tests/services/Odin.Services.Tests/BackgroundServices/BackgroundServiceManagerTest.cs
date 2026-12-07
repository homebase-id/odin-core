using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using NUnit.Framework.Legacy;
using Odin.Core.Logging.CorrelationId;
using Odin.Core.Logging.Hostname;
using Odin.Core.Logging.Statistics.Serilog;
using Odin.Services.Background;
using Odin.Services.Background.BackgroundServices;
using Odin.Test.Helpers;
using Odin.Test.Helpers.Logging;
using Serilog.Events;

namespace Odin.Services.Tests.BackgroundServices;

public class BackgroundServiceManagerTest
{
    private readonly Odin.Services.Tenant.Tenant _tenant = new ("frodo.hobbit");

    private ILifetimeScope _container = null!;
    private LogEventMemoryStore _logEventMemoryStore = null!;
    private ILogger _logger = null!;

    [SetUp]
    public void Setup()
    {
        _logEventMemoryStore = new LogEventMemoryStore();
        _logger = TestLogFactory.CreateConsoleLogger<BackgroundServiceManager>(_logEventMemoryStore);
        
        var builder = new ContainerBuilder();
        
        builder.RegisterType<CorrelationUniqueIdGenerator>().As<ICorrelationIdGenerator>().SingleInstance();
        builder.RegisterType<CorrelationContext>().As<ICorrelationContext>().SingleInstance();
        builder.RegisterType<StickyHostnameGenerator>().As<IStickyHostnameGenerator>().SingleInstance();
        builder.RegisterType<StickyHostname>().As<IStickyHostname>().SingleInstance();
        
        builder.RegisterInstance(_logger).As<ILogger<BackgroundServiceManager>>();
        builder.RegisterInstance(TestLogFactory.CreateConsoleLogger(_logEventMemoryStore)).As<ILogger>();

        builder.RegisterType<BackgroundServiceManager>()
            .WithParameter(new TypedParameter(typeof(string), _tenant.ToString()))
            .As<IBackgroundServiceManager>()
            .SingleInstance();

        builder.RegisterType<ThrowingBackgroundService>().InstancePerDependency();
        builder.RegisterType<NoOpBackgroundService>().InstancePerDependency();
        builder.RegisterType<FailsThenFinishesBackgroundService>().InstancePerDependency();
        builder.RegisterType<ThrowsWhenStoppedBackgroundService>().InstancePerDependency();
        builder.RegisterType<LoopingBackgroundService>().InstancePerDependency();
        builder.RegisterType<NotifySiblingWhenStoppingBackgroundService>().InstancePerDependency();
        builder.RegisterType<SlowToStopBackgroundService>().InstancePerDependency();
        builder.RegisterType<LoopingBackgroundServiceWithSleepAndWakeUp>().InstancePerDependency();
        builder.RegisterType<ResetEventDemo>().InstancePerDependency();
        builder.RegisterType<BackgroundServiceWithBadSleep>().InstancePerDependency();

        builder.RegisterType<ScopedTestValue>().InstancePerLifetimeScope();
        builder.RegisterType<ScopeTestBackgroundService>().InstancePerDependency();

        builder.RegisterType<NotifyTestBackgroundService>().InstancePerDependency();
        builder.RegisterType<BackgroundServiceNotifier<NotifyTestBackgroundService>>()
            .As<IBackgroundServiceNotifier<NotifyTestBackgroundService>>()
            .SingleInstance();

        _container = builder.Build();
    }

    private void AssertLogEvents()
    {
        LogEvents.AssertEvents(_logEventMemoryStore.GetLogEvents());
    }

    [Test]
    public async Task ItShouldLogUnhandledExceptions()
    {
        var manager = _container.Resolve<IBackgroundServiceManager>();
        await manager.StartAsync<ThrowingBackgroundService>("dummy-service");
        await Poll.UntilAsync(() => Task.FromResult(_logEventMemoryStore.GetLogEvents()[LogEventLevel.Error].Count > 0),
            TimeSpan.FromSeconds(10), () => "the service has not thrown yet");
        await manager.StopAsync("dummy-service");

        var logEvents = _logEventMemoryStore.GetLogEvents();
        Assert.That(logEvents[LogEventLevel.Error].Count, Is.EqualTo(1));
        LogEvents.AssertLogMessageExists(logEvents[LogEventLevel.Error],
            "BackgroundService \"ThrowingBackgroundService\" stopped on an unhandled exception and restarts in 00:00:05: \"crash and burn!\"");
    }

    [Test]
    public async Task ItShouldRestartAServiceThatThrows()
    {
        var manager = _container.Resolve<IBackgroundServiceManager>();
        var service = manager.Create<FailsThenFinishesBackgroundService>("fails-once");
        service.FirstRestartDelay = TimeSpan.FromMilliseconds(10);
        await manager.StartAsync(service);

        await Poll.UntilAsync(() => Task.FromResult(service.DidFinish), TimeSpan.FromSeconds(10),
            () => $"the service ran {service.Runs} time(s) and did not finish");

        // A run that returns is not run again: give it ten restart delays to show otherwise
        await Task.Delay(100);
        Assert.That(service.Runs, Is.EqualTo(2));
        var logEvents = _logEventMemoryStore.GetLogEvents();
        Assert.That(logEvents[LogEventLevel.Error].Select(e => e.RenderMessage()), Is.EqualTo(new[]
        {
            "BackgroundService \"FailsThenFinishesBackgroundService\" stopped on an unhandled exception and restarts in 00:00:00.0100000: \"the database is down\""
        }));
    }

    [Test]
    public async Task ItShouldDoubleTheRestartDelayAndWarnWhileAServiceKeepsThrowing()
    {
        var manager = _container.Resolve<IBackgroundServiceManager>();
        var service = manager.Create<FailsThenFinishesBackgroundService>("fails-three-times");
        service.Failures = 3;
        service.FirstRestartDelay = TimeSpan.FromMilliseconds(10);
        await manager.StartAsync(service);

        await Poll.UntilAsync(() => Task.FromResult(service.DidFinish), TimeSpan.FromSeconds(10),
            () => $"the service ran {service.Runs} time(s) and did not finish");

        // The first failure is an error, the repeats are warnings, and each wait is twice the one before
        var logEvents = _logEventMemoryStore.GetLogEvents();
        Assert.That(logEvents[LogEventLevel.Error].Select(e => e.RenderMessage()), Is.EqualTo(new[]
        {
            "BackgroundService \"FailsThenFinishesBackgroundService\" stopped on an unhandled exception and restarts in 00:00:00.0100000: \"the database is down\""
        }));
        Assert.That(logEvents[LogEventLevel.Warning].Select(e => e.RenderMessage()), Is.EqualTo(new[]
        {
            "BackgroundService \"FailsThenFinishesBackgroundService\" stopped again on an unhandled exception and restarts in 00:00:00.0200000: \"the database is down\"",
            "BackgroundService \"FailsThenFinishesBackgroundService\" stopped again on an unhandled exception and restarts in 00:00:00.0400000: \"the database is down\""
        }));
    }

    [Test]
    public async Task ItShouldLogADifferentFailureAsAnErrorAgain()
    {
        var manager = _container.Resolve<IBackgroundServiceManager>();
        var service = manager.Create<FailsThenFinishesBackgroundService>("fails-differently");
        service.Failures = 2;
        service.NewErrorEachRun = true;
        service.FirstRestartDelay = TimeSpan.FromMilliseconds(10);
        await manager.StartAsync(service);

        await Poll.UntilAsync(() => Task.FromResult(service.DidFinish), TimeSpan.FromSeconds(10),
            () => $"the service ran {service.Runs} time(s) and did not finish");

        var logEvents = _logEventMemoryStore.GetLogEvents();
        Assert.That(logEvents[LogEventLevel.Error].Select(e => e.RenderMessage()), Is.EqualTo(new[]
        {
            "BackgroundService \"FailsThenFinishesBackgroundService\" stopped on an unhandled exception and restarts in 00:00:00.0100000: \"failure 1\"",
            "BackgroundService \"FailsThenFinishesBackgroundService\" stopped on an unhandled exception and restarts in 00:00:00.0200000: \"failure 2\""
        }));
        Assert.That(logEvents[LogEventLevel.Warning].Select(e => e.RenderMessage()), Is.Empty);
    }

    [Test]
    public async Task ItShouldSayAServiceThrewWhileStopping()
    {
        var manager = _container.Resolve<IBackgroundServiceManager>();
        await manager.StartAsync<ThrowsWhenStoppedBackgroundService>("throws-when-stopped");
        await manager.StopAsync("throws-when-stopped");

        var logEvents = _logEventMemoryStore.GetLogEvents();
        Assert.That(logEvents[LogEventLevel.Error].Select(e => e.RenderMessage()), Is.EqualTo(new[]
        {
            "BackgroundService \"ThrowsWhenStoppedBackgroundService\" threw an exception while stopping: \"could not stop cleanly\""
        }));
    }

    [Test]
    public async Task ItShouldStopAServiceWaitingToRestart()
    {
        var manager = _container.Resolve<IBackgroundServiceManager>();
        var service = await manager.StartAsync<ThrowingBackgroundService>("throwing-service");
        await Poll.UntilAsync(() => Task.FromResult(_logEventMemoryStore.GetLogEvents()[LogEventLevel.Error].Count > 0),
            TimeSpan.FromSeconds(10), () => "the service has not thrown yet");

        // It now waits 5 s to restart: stopping must not wait for that
        var sw = Stopwatch.StartNew();
        await manager.StopAsync("throwing-service");

        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
        Assert.That(service.DidShutdown, Is.True);
    }

    [Test]
    public void ItShouldThrowOnUnknownService()
    {
        var manager = _container.Resolve<IBackgroundServiceManager>();
        
        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () => 
            await manager.StartAsync(_container.Resolve<NoOpBackgroundService>())); 
        
        ClassicAssert.AreEqual("Background service not found. Did you forget to call Create?", exception?.Message);
    }

    [Test]
    public void ItShouldThrowOnDuplicateServiceIdentifier()
    {
        var manager = _container.Resolve<IBackgroundServiceManager>();

        manager.Create<NoOpBackgroundService>("asdasdasd");
        
        var exception = Assert.Throws<InvalidOperationException>(() => 
             manager.Create<NoOpBackgroundService>("asdasdasd")); 
        
        ClassicAssert.AreEqual("Background service 'asdasdasd' already exists.", exception?.Message);
    }
    
    [Test]
    public async Task ItShouldStartAndStopAServiceWithoutLoop()
    {
        var manager = _container.Resolve<IBackgroundServiceManager>();

        var service = await manager.StartAsync<NoOpBackgroundService>("dummy-service");
        await Task.Delay(1);

        ClassicAssert.True(service.DidInitialize);
        ClassicAssert.True(service.DidFinish);
        ClassicAssert.False(service.DidShutdown);
        ClassicAssert.False(service.DidDispose);

        await manager.StopAsync("dummy-service");
        ClassicAssert.True(service.DidInitialize);
        ClassicAssert.True(service.DidFinish);
        ClassicAssert.True(service.DidShutdown);
        ClassicAssert.True(service.DidDispose);

        AssertLogEvents();
    }

    [Test]
    public async Task ItShouldStartAndStopAServiceWithLoop()
    {
        var manager = _container.Resolve<IBackgroundServiceManager>();

        var sw = Stopwatch.StartNew();

        var service = await manager.StartAsync<LoopingBackgroundService>("dummy-service");
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));

        await Task.Delay(1);
        ClassicAssert.True(service.DidInitialize);
        ClassicAssert.False(service.DidFinish);
        ClassicAssert.False(service.DidShutdown);
        ClassicAssert.False(service.DidDispose);

        await manager.StopAsync("dummy-service");
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
        ClassicAssert.True(service.DidInitialize);
        ClassicAssert.True(service.DidFinish);
        ClassicAssert.True(service.DidShutdown);
        ClassicAssert.True(service.DidDispose);

        AssertLogEvents();
    }

    [Test]
    public async Task ItShouldRestartServicesAfterStopAll()
    {
        // Pausing a tenant relies on this: StopAllAsync must leave the manager usable
        var manager = _container.Resolve<IBackgroundServiceManager>();

        var first = await manager.StartAsync<LoopingBackgroundService>("service-a");
        await manager.StartAsync<LoopingBackgroundService>("service-b");

        await manager.StopAllAsync();
        ClassicAssert.True(first.DidShutdown);
        ClassicAssert.True(first.DidDispose);

        var second = await manager.StartAsync<LoopingBackgroundService>("service-a");
        await manager.StartAsync<LoopingBackgroundService>("service-b");
        await Task.Delay(1);
        Assert.That(second, Is.Not.SameAs(first));
        ClassicAssert.True(second.DidInitialize);
        ClassicAssert.False(second.DidShutdown);

        await manager.StopAllAsync();
        ClassicAssert.True(second.DidShutdown);

        AssertLogEvents();
    }

    [Test]
    public async Task ItShouldNotWaitToNotifyAServiceStoppedByStopAll()
    {
        // A paused tenant's services are gone on purpose; notifying one must neither block nor throw
        var manager = _container.Resolve<IBackgroundServiceManager>();
        await manager.StartAsync<LoopingBackgroundService>("service-a");
        await manager.StopAllAsync();

        var sw = Stopwatch.StartNew();
        await manager.NotifyWorkAvailableAsync("service-a");
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));

        await manager.StartAsync<LoopingBackgroundService>("service-a");
        await manager.NotifyWorkAvailableAsync("service-a");
        await manager.StopAllAsync();
    }

    [Test]
    public async Task ItShouldWakeAServiceNotifiedBeforeItStarted()
    {
        // A tenant's services start before the system ones, and may notify one (e.g. the job runner) first.
        // The notify must not wait for it, and the wake-up must not be lost.
        var manager = _container.Resolve<IBackgroundServiceManager>();

        var sw = Stopwatch.StartNew();
        await manager.NotifyWorkAvailableAsync(nameof(NotifyTestBackgroundService));
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));

        // Sleeps an hour before doing anything, unless woken
        var service = await manager.StartAsync<NotifyTestBackgroundService>();
        await Poll.UntilAsync(() => Task.FromResult(service.Notified), TimeSpan.FromSeconds(5),
            () => "the service started after the notify was never woken");

        await manager.StopAsync<NotifyTestBackgroundService>();
        AssertLogEvents();
    }

    [Test]
    public async Task ItShouldNotWaitToNotifyWhenStopAllRanBeforeAnythingStarted()
    {
        // A node that loads an already paused tenant never starts its services, only marks them stopped
        var manager = _container.Resolve<IBackgroundServiceManager>();
        await manager.StopAllAsync();

        var sw = Stopwatch.StartNew();
        await manager.NotifyWorkAvailableAsync("never-started");
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
    }

    [Test]
    public async Task ItShouldNotStallStopAllWhenAStoppingServiceNotifiesAStoppedSibling()
    {
        // A service finishing in-flight work while being stopped may notify a sibling already removed;
        // that must not wait for the sibling to come back
        var manager = _container.Resolve<IBackgroundServiceManager>();
        var service = await manager.StartAsync<NotifySiblingWhenStoppingBackgroundService>("notifier");
        await Task.Delay(50);

        var sw = Stopwatch.StartNew();
        await manager.StopAllAsync();
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
        Assert.That(service.DidNotify, Is.True);
    }

    [Test]
    public async Task ItShouldNotWaitToNotifyAServiceStoppedByStopAsync()
    {
        // A service stopped on its own is gone on purpose, like one stopped by StopAllAsync. The job runner
        // notifies itself at the end of every job, so stopping it mid-job used to stall 30 s and log an error.
        var manager = _container.Resolve<IBackgroundServiceManager>();
        await manager.StartAsync<LoopingBackgroundService>("already-stopped-sibling");
        await manager.StartAsync<NotifySiblingWhenStoppingBackgroundService>("notifier");
        await manager.StopAsync("already-stopped-sibling");

        var sw = Stopwatch.StartNew();
        await manager.StopAsync("notifier");
        await manager.NotifyWorkAvailableAsync("already-stopped-sibling");
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));

        // Starting again restores the wait-for-startup behaviour
        await manager.StartAsync<LoopingBackgroundService>("already-stopped-sibling");
        await manager.NotifyWorkAvailableAsync("already-stopped-sibling");
        await manager.StopAllAsync();
        AssertLogEvents();
    }

    [Test]
    public async Task ItShouldReportRunningUntilEveryStopHasCompleted()
    {
        // Pausing a tenant relies on this: "not running" must mean no service is doing work anymore
        var manager = _container.Resolve<IBackgroundServiceManager>();
        Assert.That(manager.IsRunning, Is.False, "nothing started");

        var service = await manager.StartAsync<SlowToStopBackgroundService>("slow");
        Assert.That(manager.IsRunning, Is.True, "started");

        var stopping = manager.StopAllAsync();
        await service.StopRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(manager.IsRunning, Is.True, "still finishing its work");

        service.AllowFinish.SetResult();
        await stopping;
        Assert.That(manager.IsRunning, Is.False, "stopped");
    }

    [Test]
    public async Task ItShouldRefuseToStartServicesAfterShutdown()
    {
        // Why pausing a tenant must not use ShutdownAsync: it cannot be undone
        var manager = _container.Resolve<IBackgroundServiceManager>();
        await manager.StartAsync<LoopingBackgroundService>("service-a");

        await manager.ShutdownAsync();

        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await manager.StartAsync<LoopingBackgroundService>("service-a"));
        ClassicAssert.AreEqual("The background service manager is stopping.", exception?.Message);
    }

     [Test]
     public async Task ItShouldStartAndStopManyServicesWithLoop()
     {
         var manager = _container.Resolve<IBackgroundServiceManager>();
         
         const int serviceCount = 100;
         var services = new List<Task<LoopingBackgroundService>>();
         for (var i = 0; i < serviceCount; i++)
         {
             var service = manager.StartAsync<LoopingBackgroundService>(Guid.NewGuid().ToString());
             services.Add(service);
         }

         var sw = Stopwatch.StartNew();

         await Task.WhenAll(services);

         Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));

         await Task.Delay(1);
         foreach (var service in services.Select(s => s.Result))
         {
             ClassicAssert.True(service.DidInitialize);
             ClassicAssert.False(service.DidFinish);
             ClassicAssert.False(service.DidShutdown);
             ClassicAssert.False(service.DidDispose);
         }

         await manager.ShutdownAsync();
         Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
         foreach (var service in services.Select(s => s.Result))
         {
             ClassicAssert.True(service.DidInitialize);
             ClassicAssert.True(service.DidFinish);
             ClassicAssert.True(service.DidShutdown);
             ClassicAssert.True(service.DidDispose);
         }

         AssertLogEvents();
     }

#if !CI_GITHUB
    [Test]
    public async Task ItShouldStartAndStopManyServicesWithLoopSleepAndWakeUpManyTimes()
    {
        var manager = _container.Resolve<IBackgroundServiceManager>();

        for (var iteration = 0; iteration < 3; iteration++)
        {
            const int serviceCount = 100;
            
            var services = new List<Task<LoopingBackgroundServiceWithSleepAndWakeUp>>();
            for (var i = 0; i < serviceCount; i++)
            {
                var service = manager.StartAsync<LoopingBackgroundServiceWithSleepAndWakeUp>($"instance{i*(iteration+1)}");
                services.Add(service);
            }

            var sw = Stopwatch.StartNew();

            await Task.WhenAll(services);

            // NotifyWorkAvailableAsync 3 times
            for (var idx = 0; idx < 3; idx++)
            {
                for (var i = 0; i < serviceCount; i++)
                {
                    await manager.NotifyWorkAvailableAsync($"instance{i*(iteration+1)}");
                }
                await Task.Delay(200);
            }

            Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
            foreach (var service in services.Select(s => s.Result))
            {
                ClassicAssert.True(service.DidInitialize);
                ClassicAssert.False(service.DidFinish);
                ClassicAssert.False(service.DidShutdown);
                ClassicAssert.False(service.DidDispose);
                ClassicAssert.AreEqual(3, service.Counter);
            }

            await manager.StopAllAsync();
            Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
            foreach (var service in services.Select(s => s.Result))
            {
                ClassicAssert.True(service.DidInitialize);
                ClassicAssert.True(service.DidFinish);
                ClassicAssert.True(service.DidShutdown);
                ClassicAssert.True(service.DidDispose);
                ClassicAssert.AreEqual(3, service.Counter);
            }
        }

        await manager.ShutdownAsync();

        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await manager.StartAsync<LoopingBackgroundServiceWithSleepAndWakeUp>(Guid.NewGuid().ToString());
        });
        ClassicAssert.AreEqual("The background service manager is stopping.", exception?.Message);

        AssertLogEvents();
    }
#endif

#if !CI_GITHUB    
    [Test]
    public async Task WillFailIfBackgroundServiceManagerUsesAutoResetEventInsteadOfManualResetEvent()
    {
        var manager = _container.Resolve<IBackgroundServiceManager>();
        var service = await manager.StartAsync<ResetEventDemo>("foo");

        var sw = Stopwatch.StartNew();
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)));
        
        await Task.Delay(200);
        ClassicAssert.AreEqual(1, service.Counter);
        
        await manager.NotifyWorkAvailableAsync("foo");
        await Task.Delay(200);
        
        ClassicAssert.AreEqual(2, service.Counter);

        AssertLogEvents();
    }
#endif

     [Test]
     public async Task ItShouldResetDurationOnBadSleepDuration()
     {
         var manager = _container.Resolve<IBackgroundServiceManager>();

         // Good sleep
         {
             var sleep = TimeSpan.Zero;

             var service = manager.Create<BackgroundServiceWithBadSleep>(Guid.NewGuid().ToString());
             service.Duration1 = sleep;
             service.Duration2 = sleep;
             var sw = Stopwatch.StartNew();
         
             await manager.StartAsync(service);
             Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
             
             AssertLogEvents();
         }
         
         // Good sleep
         {
             var sleep = TimeSpan.FromMilliseconds(1);
 
             var service = manager.Create<BackgroundServiceWithBadSleep>(Guid.NewGuid().ToString());
             service.Duration1 = sleep;
             service.Duration2 = sleep;
             var sw = Stopwatch.StartNew();
         
             await manager.StartAsync(service);
             Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
             
             AssertLogEvents();
         }
         
         // Bad sleep
         {
             _logEventMemoryStore.Clear();
             
             var sleep = TimeSpan.FromMilliseconds(-1); // -1 means "infinite" when calling Task.Delay

             var service = manager.Create<BackgroundServiceWithBadSleep>(Guid.NewGuid().ToString());
             service.Duration1 = sleep;
             service.Duration2 = sleep;
         
             await manager.StartAsync(service);
 
             var logEvents = _logEventMemoryStore.GetLogEvents();
             LogEvents.AssertLogMessageExists(logEvents[LogEventLevel.Error], $"Invalid duration1 {sleep.TotalMilliseconds}ms. Resetting to min.");
         
             LogEvents.AssertCount(logEvents, LogEventLevel.Error, 2);
         }
         
         // Bad sleep
         {
             _logEventMemoryStore.Clear();
             
             var sleep = AbstractBackgroundService.MaxSleepDuration.Add(TimeSpan.FromMilliseconds(1));

             var service = manager.Create<BackgroundServiceWithBadSleep>(Guid.NewGuid().ToString());
             service.Duration1 = sleep;
             service.Duration2 = sleep;
             await manager.StartAsync(service);

             var logEvents = _logEventMemoryStore.GetLogEvents();
             LogEvents.AssertLogMessageExists(logEvents[LogEventLevel.Error], $"Invalid duration1 {sleep.TotalMilliseconds}ms. Resetting to max.");
             
             LogEvents.AssertCount(logEvents, LogEventLevel.Error, 2);
         }
         
         // Bad sleep
         {
             _logEventMemoryStore.Clear();

             var sleep1 = TimeSpan.FromMilliseconds(2);
             var sleep2 = TimeSpan.FromMilliseconds(1);

             var service = manager.Create<BackgroundServiceWithBadSleep>(Guid.NewGuid().ToString());
             service.Duration1 = sleep1;
             service.Duration2 = sleep2;
             await manager.StartAsync(service);

             var logEvents = _logEventMemoryStore.GetLogEvents();
             Assert.That(logEvents[LogEventLevel.Error].Count, Is.EqualTo(1));
         
             var error = logEvents[LogEventLevel.Error][0].RenderMessage();
             Assert.That(error, Is.EqualTo($"BackgroundService \"BackgroundServiceWithBadSleep\" stopped on an unhandled exception and restarts in 00:00:05: \"duration1 must be less than or equal to duration2\""));
         }

         // The last service waits to restart: don't leave it running after the test
         await manager.StopAllAsync();
     }
     
     [Test]
     public async Task ItShouldCreateChildScopeInServices()
     {
         //
         // NOTE:
         //
         // To see this test fail because of wrong scope:
         // - go to BackgroundServiceManager::Create<T>
         // - change the line
         //     var backgroundService = serviceScope.Resolve<T>();
         //   to
         //     var backgroundService = lifetimeScope.Resolve<T>();
         //   this will cause the test to fail because the ScopedTestValue will be resolved from the parent scope
         //   and not the child scope.
         //
         
         var manager = _container.Resolve<IBackgroundServiceManager>();
         
         // Sanity
         var scopedTestValue = _container.Resolve<ScopedTestValue>();
         scopedTestValue.Value = "sanity";
         scopedTestValue = _container.Resolve<ScopedTestValue>();
         Assert.That(scopedTestValue.Value, Is.EqualTo("sanity"));

         var service =  manager.Create<ScopeTestBackgroundService>("scope-test");

         ClassicAssert.False(service.DidInitialize);
         ClassicAssert.False(service.DidFinish);
         ClassicAssert.False(service.DidShutdown);
         ClassicAssert.False(service.DidDispose);
         ClassicAssert.AreEqual("new born", service.ScopedTestValue.Value);
         
         await manager.StartAsync(service);
         await Task.Delay(1);

         ClassicAssert.True(service.DidInitialize);
         ClassicAssert.True(service.DidFinish);
         ClassicAssert.False(service.DidShutdown);
         ClassicAssert.False(service.DidDispose);
         ClassicAssert.AreEqual("ExecuteAsync", service.ScopedTestValue.Value);
        
         await manager.StopAsync("scope-test");
         ClassicAssert.True(service.DidInitialize);
         ClassicAssert.True(service.DidFinish);
         ClassicAssert.True(service.DidShutdown);
         ClassicAssert.True(service.DidDispose);
         ClassicAssert.AreEqual("StoppedAsync", service.ScopedTestValue.Value);
         
         scopedTestValue = _container.Resolve<ScopedTestValue>();
         Assert.That(scopedTestValue.Value, Is.EqualTo("sanity"));

         AssertLogEvents();
     }

     [Test]
     public async Task ItShouldWakeSleepingBackgroundService()
     {
         var manager = _container.Resolve<IBackgroundServiceManager>();

         var service = await manager.StartAsync<NotifyTestBackgroundService>();
         await Task.Delay(1);

         ClassicAssert.True(service.DidInitialize);
         ClassicAssert.False(service.DidFinish);
         ClassicAssert.False(service.DidShutdown);
         ClassicAssert.False(service.DidDispose);

         ClassicAssert.False(service.Notified);

         var otherService = _container.Resolve<NotifyTestBackgroundService>();
         var notifier = _container.Resolve<IBackgroundServiceNotifier<NotifyTestBackgroundService>>();
         await notifier.NotifyWorkAvailableAsync();
         await Task.Delay(100);
         ClassicAssert.True(service.Notified);
         ClassicAssert.False(otherService.Notified);

         await manager.StopAsync<NotifyTestBackgroundService>();
         ClassicAssert.True(service.DidInitialize);
         ClassicAssert.True(service.DidFinish);
         ClassicAssert.True(service.DidShutdown);
         ClassicAssert.True(service.DidDispose);

         AssertLogEvents();
     }

}

public abstract class BaseBackgroundService(ILogger logger)
    : AbstractBackgroundService(logger), IDisposable
{
    public volatile bool DidInitialize;
    public volatile bool DidFinish;
    public volatile bool DidShutdown;
    public volatile bool DidDispose;

    public void Dispose()
    {
        DidDispose = true;
        GC.SuppressFinalize(this);
    }

    protected override Task StartingAsync(CancellationToken stoppingToken)
    {
        DidInitialize = true;
        return Task.CompletedTask;
    }

    protected override Task StoppedAsync(CancellationToken stoppingToken)
    {
        DidShutdown = true;
        return Task.CompletedTask;
    }
}

public class ThrowingBackgroundService(ILogger logger) : BaseBackgroundService(logger)
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        throw new Exception("crash and burn!");
    }
}

public class FailsThenFinishesBackgroundService(ILogger logger) : BaseBackgroundService(logger)
{
    // How many runs throw before one finishes
    public int Failures = 1;
    // Each failing run throws an error of its own, instead of the same one
    public bool NewErrorEachRun;
    public volatile int Runs;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Only the service's own task writes Runs, one run at a time
        Runs++;
        if (Runs <= Failures)
        {
            throw new Exception(NewErrorEachRun ? $"failure {Runs}" : "the database is down");
        }
        DidFinish = true;
        return Task.CompletedTask;
    }
}

public class ThrowsWhenStoppedBackgroundService(ILogger logger) : BaseBackgroundService(logger)
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            throw new Exception("could not stop cleanly");
        }
    }
}

public class NoOpBackgroundService(ILogger logger) : BaseBackgroundService(logger)
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DidFinish = true;
        return Task.CompletedTask;
    }
}

public class LoopingBackgroundService(ILogger logger) : BaseBackgroundService(logger)
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
        finally
        {
            DidFinish = true;
        }
    }
}

public class NotifySiblingWhenStoppingBackgroundService(ILogger logger, IBackgroundServiceManager manager)
    : BaseBackgroundService(logger)
{
    public bool DidNotify { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // stopping
        }

        await manager.NotifyWorkAvailableAsync("already-stopped-sibling");
        DidNotify = true;
    }
}

public class SlowToStopBackgroundService(ILogger logger) : BaseBackgroundService(logger)
{
    public TaskCompletionSource StopRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource AllowFinish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // stopping: finish the "in-flight work" only when the test says so
        }

        StopRequested.SetResult();
        await AllowFinish.Task;
    }
}

public class LoopingBackgroundServiceWithSleepAndWakeUp(ILogger logger)
    : BaseBackgroundService(logger)
{
    public int Counter  { get; private set; }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await SleepAsync(TimeSpan.FromSeconds(10), stoppingToken);
                if (!stoppingToken.IsCancellationRequested)
                {
                    // Simulate some work
                    Counter++;
                }
            }
        }
        finally
        {
            DidFinish = true;
        }
    }
}

public class ResetEventDemo(ILogger logger) : BaseBackgroundService(logger)
{
    private int _counter;
    public int Counter
    {
        get => Interlocked.Exchange(ref _counter, _counter);
        // private set => Interlocked.Exchange(ref _counter, value);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await SleepAsync(TimeSpan.FromMilliseconds(100), stoppingToken);
            Interlocked.Increment(ref _counter);
            await SleepAsync(TimeSpan.FromMilliseconds(2000), stoppingToken);
            Interlocked.Increment(ref _counter);
        }
        finally
        {
            DidFinish = true;
        }
    }
}

public class BackgroundServiceWithBadSleep(ILogger logger) : BaseBackgroundService(logger)
{
    public TimeSpan Duration1 { get; set; }
    public TimeSpan Duration2 { get; set; }
    
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await SleepAsync(Duration1, Duration2, stoppingToken);
    }
}

public class ScopedTestValue
{
    public string Value { get; set; } = "new born";
}

public class ScopeTestBackgroundService(ILogger logger, ScopedTestValue scopedTestValue) : BaseBackgroundService(logger)
{
    public ScopedTestValue ScopedTestValue { get; } = scopedTestValue;

    protected override Task StartingAsync(CancellationToken stoppingToken)
    {
        ScopedTestValue.Value = "StartingAsync";
        return base.StartingAsync(stoppingToken);
    }
    
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ScopedTestValue.Value = "ExecuteAsync";
        DidFinish = true;
        return Task.CompletedTask;
    }
    
    protected override Task StoppedAsync(CancellationToken stoppingToken)
    {
        ScopedTestValue.Value = "StoppedAsync";
        return base.StoppedAsync(stoppingToken);
    }
}

public class NotifyTestBackgroundService(ILogger logger) : BaseBackgroundService(logger)
{
    private volatile bool _notified;
    public bool Notified => _notified;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await SleepAsync(TimeSpan.FromHours(1), stoppingToken);
                if (!stoppingToken.IsCancellationRequested)
                {
                    _notified = true;
                }
            }
        }
        finally
        {
            DidFinish = true;
        }
    }
}
