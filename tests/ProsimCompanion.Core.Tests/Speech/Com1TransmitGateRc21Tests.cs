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

    [Fact]
    public async Task TwoThatWaitForAStuckHolder_AreStillOneAfterTheOther()
    {
        using var gate = new Com1TransmitGate { MaxWait = TimeSpan.FromMilliseconds(300) };
        _ = await gate.EnterAsync("read-back");                            // never disposed
        var inside = 0;
        var most = 0;

        async Task Transmission()
        {
            InterlockedMax(ref most, Interlocked.Increment(ref inside));
            await Task.Delay(150);
            Interlocked.Decrement(ref inside);
        }

        await Task.WhenAll(
            gate.RunAsync("request", Transmission),
            gate.RunAsync("check-in", Transmission)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, most);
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
