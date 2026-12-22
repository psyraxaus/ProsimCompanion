using Microsoft.Extensions.Logging;
using Moq;
using ProsimCompanion.Speech.SayIntentions;
using Xunit;

namespace ProsimCompanion.Core.Tests.Speech;

/// <summary>
/// rc.21, DO (architecture review 2026-12-20): one lock for a transmission on COM1, shared by
/// the requests of SayIntentionsService and the read-backs and check-ins of FoRadiosService.
/// The two services have no test rig (static HTTP), so the tests here are of the gate, of the
/// composition (the same instance in the two services: ServiceCompositionTests) and of the
/// source (each file that sends sayAs has the gate).
/// </summary>
public sealed class Com1TransmitGateRc21Tests
{
    [Fact]
    public async Task TwoConcurrentTransmissions_AreOneAfterTheOther()
    {
        using var gate = new Com1TransmitGate();
        var log = new List<string>();
        var firstIsIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var letFirstEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var readBack = gate.RunAsync("read-back", async () =>
        {
            lock (log) { log.Add("read-back voice"); }
            firstIsIn.SetResult();
            await letFirstEnd.Task;
            lock (log) { log.Add("read-back sayAs"); }
        });
        await firstIsIn.Task;

        var request = gate.RunAsync("request", () =>
        {
            lock (log) { log.Add("request voice"); log.Add("request sayAs"); }
            return Task.CompletedTask;
        });

        await Task.Delay(150);
        Assert.False(request.IsCompleted);                     // the request waits for the read-back
        Assert.Equal("read-back", gate.Holder);
        lock (log) { Assert.Equal(["read-back voice"], log); }

        letFirstEnd.SetResult();
        await Task.WhenAll(readBack, request);
        Assert.Equal(["read-back voice", "read-back sayAs", "request voice", "request sayAs"], log);
        Assert.Equal("", gate.Holder);
    }

    [Fact]
    public async Task ManyTransmissionsAtTheSameTime_NeverTwoInside()
    {
        using var gate = new Com1TransmitGate();
        var inside = 0;
        var most = 0;
        var done = 0;

        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => gate.RunAsync(i % 2 == 0 ? "request" : "read-back", async () =>
        {
            var now = Interlocked.Increment(ref inside);
            InterlockedMax(ref most, now);
            await Task.Yield();
            await Task.Delay(1);
            Interlocked.Decrement(ref inside);
            Interlocked.Increment(ref done);
        }))));

        Assert.Equal(1, most);
        Assert.Equal(40, done);
    }

    [Fact]
    public async Task ATransmissionThatThrows_ReleasesTheGate()
    {
        using var gate = new Com1TransmitGate();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gate.RunAsync("request", () => throw new InvalidOperationException("the radio is gone")));

        Assert.Equal("", gate.Holder);
        var ran = false;
        await gate.RunAsync("check-in", () => { ran = true; return Task.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(ran);
    }

    [Fact]
    public async Task AWaitThatIsCancelled_DoesNotTakeTheGate()
    {
        using var gate = new Com1TransmitGate();
        var readBack = await gate.EnterAsync("read-back");
        using var stop = new CancellationTokenSource();
        var waiting = gate.EnterAsync("request", stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal("read-back", gate.Holder);                // the holder is not changed

        readBack.Dispose();
        using var checkIn = await gate.EnterAsync("check-in").WaitAsync(TimeSpan.FromSeconds(2));   // and the gate is free for the next one
        Assert.Equal("check-in", gate.Holder);
    }

    [Fact]
    public async Task AWaitBehindATransmission_IsWrittenToTheLog_WithTheTwoNames()
    {
        var logger = new Mock<ILogger<Com1TransmitGate>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        using var gate = new Com1TransmitGate(logger.Object);

        var readBack = await gate.EnterAsync("read-back");
        var request = gate.EnterAsync("request");
        await Task.Delay(Com1TransmitGate.LoggedWait + TimeSpan.FromMilliseconds(150));
        readBack.Dispose();
        (await request).Dispose();

        var line = Assert.Single(logger.Invocations, call => call.Method.Name == nameof(ILogger.Log));
        var text = line.Arguments[2].ToString()!;
        Assert.StartsWith("COM1 transmit: 'request' waited ", text, StringComparison.Ordinal);
        Assert.EndsWith(" ms for 'read-back' to end", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoWait_NoLogLine()
    {
        var logger = new Mock<ILogger<Com1TransmitGate>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        using var gate = new Com1TransmitGate(logger.Object);
        await gate.RunAsync("request", () => Task.CompletedTask);
        Assert.DoesNotContain(logger.Invocations, call => call.Method.Name == nameof(ILogger.Log));
    }

    [Fact]
    public async Task ARelease_AfterTheAppRemovedTheGate_DoesNotThrow()
    {
        var gate = new Com1TransmitGate();
        var lease = await gate.EnterAsync("request");
        gate.Dispose();
        lease.Dispose();
    }

    // ---- The safety net: a holder that never ends ----

    [Fact]
    public async Task AHolderThatNeverEnds_DoesNotBlockTheNextTransmission_LongerThanTheCap()
    {
        var logger = new Mock<ILogger<Com1TransmitGate>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        using var gate = new Com1TransmitGate(logger.Object) { MaxWait = TimeSpan.FromMilliseconds(1000) };
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuck = gate.RunAsync("read-back", () => never.Task);          // never ends

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var transmitted = false;
        await gate.RunAsync("request", () => { transmitted = true; return Task.CompletedTask; }).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(transmitted);                                         // it transmits, it is not dropped
        Assert.InRange(watch.ElapsedMilliseconds, 900, 4000);             // after the cap, not before, not much later
        var warn = Assert.Single(logger.Invocations, call => call.Method.Name == nameof(ILogger.Log) && (LogLevel)call.Arguments[0] == LogLevel.Warning);
        var text = warn.Arguments[2].ToString()!;
        Assert.Contains("'request' waited ", text, StringComparison.Ordinal);
        Assert.Contains("'read-back' did not end", text, StringComparison.Ordinal);

        // The gate works again: the next one does not wait for the cap.
        watch.Restart();
        await gate.RunAsync("check-in", () => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(watch.ElapsedMilliseconds, 0, 600);
        Assert.Equal("", gate.Holder);

        // The stuck holder comes back late: its lease is void and it does not open the gate
        // for two at the same time.
        using var held = await gate.EnterAsync("request");
        never.SetResult();
        await stuck;
        Assert.Equal("request", gate.Holder);
        var third = gate.EnterAsync("check-in");
        await Task.Delay(100);
        Assert.False(third.IsCompleted);
        held.Dispose();
        (await third.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    /// <summary>The waits of a gate, with "the time ran out" as a signal of the test (rc.22,
    /// EG). No real time: the test says when a wait is at its limit.</summary>
    private sealed class SignalledWaits
    {
        private readonly List<CancellationTokenSource> _open = [];
        private readonly SemaphoreSlim _started = new(0);

        public async Task<bool> WaitAsync(SemaphoreSlim one, TimeSpan longest, CancellationToken cancellationToken)
        {
            var limit = new CancellationTokenSource();
            using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
            lock (_open)
            {
                _open.Add(limit);
            }

            _started.Release();
            try
            {
                await one.WaitAsync(either.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return false; // the time of this wait ran out
            }
            finally
            {
                lock (_open)
                {
                    _open.Remove(limit);
                }
            }
        }

        /// <summary>This many waits started (a wait that enters at once counts too).</summary>
        public async Task StartedAsync(int count)
        {
            for (var i = 0; i < count; i++)
            {
                Assert.True(await _started.WaitAsync(TimeSpan.FromSeconds(30)), "a wait for the gate did not start");
            }
        }

        /// <summary>The time runs out for each wait that is open now, and only for those: a
        /// wait that starts after this call has its own time.</summary>
        /// <param name="atTheSameTime">Each wait gets its signal from its own thread.</param>
        public void TimeRunsOut(bool atTheSameTime = false)
        {
            CancellationTokenSource[] open;
            lock (_open)
            {
                open = [.. _open];
            }

            if (atTheSameTime)
            {
                Parallel.ForEach(open, new ParallelOptions { MaxDegreeOfParallelism = open.Length }, limit => limit.Cancel());
                return;
            }

            foreach (var limit in open)
            {
                limit.Cancel();
            }
        }

        public int Open
        {
            get
            {
                lock (_open)
                {
                    return _open.Count;
                }
            }
        }
    }

    /// <summary>rc.22, EG: the test of rc.21 with real time (MaxWait 300 ms, a transmission of
    /// 150 ms) failed 1 time in about 25 runs of the whole project: on a busy machine the
    /// first transmission was inside for more than 300 ms, so the second took the gate from
    /// it - which is the rule of the gate, not a fault. Here the time is a signal.</summary>
    [Fact]
    public async Task TwoThatWaitForAStuckHolder_AreStillOneAfterTheOther()
    {
        var waits = new SignalledWaits();
        using var gate = new Com1TransmitGate { TimedWait = waits.WaitAsync };
        var stuck = await gate.EnterAsync("read-back");                    // never disposed in time
        await waits.StartedAsync(1);

        var request = gate.EnterAsync("request");
        var checkIn = gate.EnterAsync("check-in");
        await waits.StartedAsync(2);
        Assert.False(request.IsCompleted || checkIn.IsCompleted);
        Assert.Equal("read-back", gate.Holder);

        waits.TimeRunsOut();                                               // for the two at the same moment

        // One takes the gate. The other sees a new holder and waits again: it is not inside.
        var first = await Task.WhenAny(request, checkIn).WaitAsync(TimeSpan.FromSeconds(30));
        var second = first == request ? checkIn : request;
        await waits.StartedAsync(1);                                       // the new wait of the other one
        Assert.False(second.IsCompleted);
        Assert.Equal(1, waits.Open);
        Assert.Equal(first == request ? "request" : "check-in", gate.Holder);

        // The stuck holder comes back late: its lease is void, the second stays outside.
        stuck.Dispose();
        Assert.False(second.IsCompleted);
        Assert.Equal(first == request ? "request" : "check-in", gate.Holder);

        // The first ends: now the second is inside, with no time-out.
        (await first).Dispose();
        using var lease = await second.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(second == request ? "request" : "check-in", gate.Holder);
        Assert.Equal(0, waits.Open);
    }

    /// <summary>Many wait for a stuck holder and the time runs out for all of them at one
    /// moment, 200 rounds: in each round one is inside and each other one waits again.</summary>
    [Fact]
    public async Task ManyThatWaitForAStuckHolder_OnlyOneTakesTheGate_EachRound()
    {
        const int waiters = 8;
        for (var round = 0; round < 200; round++)
        {
            var waits = new SignalledWaits();
            using var gate = new Com1TransmitGate { TimedWait = waits.WaitAsync };
            _ = await gate.EnterAsync("read-back");                        // stuck
            await waits.StartedAsync(1);
            var all = Enumerable.Range(0, waiters).Select(i => Task.Run(() => gate.EnterAsync("request-" + i))).ToList();
            await waits.StartedAsync(waiters);

            waits.TimeRunsOut(atTheSameTime: true);                        // each wait from its own thread

            var inside = await Task.WhenAny(all).WaitAsync(TimeSpan.FromSeconds(30));
            await waits.StartedAsync(waiters - 1);                         // each other one waits again
            Assert.Single(all, task => task.IsCompleted);
            Assert.Equal(waiters - 1, waits.Open);

            // They leave one after the other, never two inside.
            var left = 1;
            (await inside).Dispose();
            all.Remove(inside);
            while (all.Count > 0)
            {
                var next = await Task.WhenAny(all).WaitAsync(TimeSpan.FromSeconds(30));
                Assert.Equal(waiters - left - 1, waits.Open);              // each other one still waits
                Assert.Single(all, task => task.IsCompleted);
                (await next).Dispose();
                all.Remove(next);
                left++;
            }

            Assert.Equal("", gate.Holder);
        }
    }

    /// <summary>The rule that made the old test fail on a busy machine, as a rule: a holder
    /// that is inside for longer than the limit is taken as stuck, also when it took the gate
    /// from a stuck holder itself. Its late Dispose releases nothing.</summary>
    [Fact]
    public async Task TheOneThatTookTheGate_AndIsInsideLongerThanTheLimit_LosesItToTheNext()
    {
        var waits = new SignalledWaits();
        using var gate = new Com1TransmitGate { TimedWait = waits.WaitAsync };
        _ = await gate.EnterAsync("read-back");
        var request = gate.EnterAsync("request");
        var checkIn = gate.EnterAsync("check-in");
        await waits.StartedAsync(3);
        waits.TimeRunsOut();
        var first = await Task.WhenAny(request, checkIn).WaitAsync(TimeSpan.FromSeconds(30));
        var second = first == request ? checkIn : request;
        await waits.StartedAsync(1);

        waits.TimeRunsOut();                                               // the first is still inside at the limit

        using var lease = await second.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(second == request ? "request" : "check-in", gate.Holder);
        (await first).Dispose();                                           // late: void
        Assert.Equal(second == request ? "request" : "check-in", gate.Holder);
        var third = gate.EnterAsync("request");
        await waits.StartedAsync(1);
        Assert.False(third.IsCompleted);                                   // the gate is still held by the second
        lease.Dispose();
        (await third.WaitAsync(TimeSpan.FromSeconds(30))).Dispose();
    }
    [Fact]
    public async Task ALease_DisposedTwoTimes_ReleasesOneTime()
    {
        using var gate = new Com1TransmitGate();
        var first = await gate.EnterAsync("request");
        first.Dispose();
        using var second = await gate.EnterAsync("read-back");
        first.Dispose();                                                  // must not open the gate of the second
        var third = gate.EnterAsync("check-in");
        await Task.Delay(100);
        Assert.False(third.IsCompleted);
        second.Dispose();
        (await third.WaitAsync(TimeSpan.FromSeconds(2))).Dispose();
    }

    [Fact]
    public void TheCapIsSixtySeconds_AndTheTwoHttpClientsHaveATenSecondTimeout()
    {
        using var gate = new Com1TransmitGate();
        Assert.Equal(TimeSpan.FromSeconds(60), gate.MaxWait);

        // sayAs and setVar go through these two clients only (their fields are private and static).
        var folder = Path.Combine(RepoRoot(), "src", "ProsimCompanion.Speech", "SayIntentions");
        foreach (var file in new[] { "SapiClient.cs", "SayIntentionsService.cs" })
        {
            Assert.Contains("HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };", File.ReadAllText(Path.Combine(folder, file)), StringComparison.Ordinal);
        }
    }

    /// <summary>Each source file of the app that sends sayAs (the text that ATC hears) has the
    /// gate. SapiClient is the sender itself; its callers are in this check.</summary>
    [Fact]
    public void EachFileThatSendsSayAs_HasTheGate()
    {
        var src = Path.Combine(RepoRoot(), "src");
        var senders = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(file => Path.GetFileName(file) is not "SapiClient.cs")
            .Select(file => (File: Path.GetFileName(file), Text: File.ReadAllText(file)))
            .Where(file => file.Text.Contains("/sayAs?", StringComparison.Ordinal) || file.Text.Contains("SapiClient.SayAsAsync(", StringComparison.Ordinal))
            .ToList();

        Assert.Equal(["FoRadiosService.cs", "SayIntentionsService.cs"], senders.Select(file => file.File).Order(StringComparer.Ordinal));
        Assert.All(senders, file => Assert.Contains("_transmitGate.", file.Text, StringComparison.Ordinal));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        do
        {
            seen = Volatile.Read(ref target);
        }
        while (value > seen && Interlocked.CompareExchange(ref target, value, seen) != seen);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
