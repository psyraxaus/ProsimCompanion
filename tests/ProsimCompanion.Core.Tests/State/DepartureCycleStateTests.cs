using ProsimCompanion.Core.State;
using Xunit;

namespace ProsimCompanion.Core.Tests.State;

public sealed class DepartureCycleStateTests
{
    [Fact]
    public void MarkStarted_SetsStarted_AndClearsAStaleComplete()
    {
        var cycle = new DepartureCycleState();
        cycle.MarkStarted();
        cycle.MarkComplete();

        // A restart mid-cycle (Started already true) is a no-op…
        cycle.MarkStarted();
        Assert.True(cycle.Complete);

        // …but a fresh start after a cycle reset clears Complete.
        cycle.BeginTurnaroundCycle();
        cycle.MarkComplete();
        cycle.MarkStarted();
        Assert.True(cycle.Started);
        Assert.False(cycle.Complete);
    }

    [Fact]
    public void Changed_FiresOnlyOnActualTransitions()
    {
        var cycle = new DepartureCycleState();
        var changes = 0;
        cycle.Changed += () => changes++;

        cycle.MarkStarted();
        cycle.MarkStarted(); // no-op
        cycle.MarkPrepComplete();
        cycle.MarkPrepComplete(); // no-op
        cycle.ResetPrep();
        cycle.ResetPrep(); // no-op

        Assert.Equal(3, changes);
    }

    [Fact]
    public void BeginTurnaroundCycle_ResetsFlags_LatchesTurnaround_AndFiresCycleReset()
    {
        var cycle = new DepartureCycleState();
        cycle.MarkStarted();
        cycle.MarkComplete();
        cycle.MarkPrepComplete();
        var order = new List<string>();
        cycle.Changed += () => order.Add("changed");
        cycle.CycleReset += () => order.Add("reset");

        cycle.BeginTurnaroundCycle();

        Assert.False(cycle.Started);
        Assert.False(cycle.Complete);
        Assert.False(cycle.PrepComplete);
        Assert.True(cycle.IsTurnaround);
        // Flags settle (Changed) before feature latches reset (CycleReset) — a latch handler
        // reading the store must see the fresh cycle.
        Assert.Equal(["changed", "reset"], order);
    }

    // Flight of 2026-12-19 (rc.20, finding E1): a stale duty day was closed as abandoned at
    // the start of the app, the end-of-duty reset used the turnaround reset, and the first leg
    // of the new session was a turnaround: 'aircraft-state-check' Skipped ("departure already
    // underway this cycle"), 'gsx-departure-started' {turnaround: true}, no reposition.
    [Fact]
    public void BeginCycleAfterDuty_OnAFreshSession_IsNoTurnaround_SoTheColdAndDarkCheckIsNotSkipped()
    {
        var cycle = new DepartureCycleState();

        cycle.BeginCycleAfterDuty();

        Assert.False(cycle.IsTurnaround);
        // What AircraftStateCheckService reads as "departure already underway".
        Assert.False(cycle.IsTurnaround || cycle.Started || cycle.Complete);
    }

    [Fact]
    public void BeginCycleAfterDuty_ResetsStartedCompleteAndPrep_KeepsTheTurnaroundFlag_AndFiresCycleReset()
    {
        var cycle = new DepartureCycleState();
        cycle.MarkStarted();
        cycle.MarkComplete();
        cycle.MarkPrepComplete();
        var order = new List<string>();
        cycle.Changed += () => order.Add("changed");
        cycle.CycleReset += () => order.Add("reset");

        cycle.BeginCycleAfterDuty();

        Assert.False(cycle.Started);
        Assert.False(cycle.Complete);
        Assert.False(cycle.PrepComplete); // ground preparation waits for the new plan (ADR-0019 §8)
        Assert.False(cycle.IsTurnaround); // the end of a day is no arrival
        Assert.Equal(["changed", "reset"], order);

        // After an arrival in this session the next departure is a turnaround, as before.
        cycle.BeginTurnaroundCycle();
        cycle.MarkStarted();
        cycle.BeginCycleAfterDuty();
        Assert.True(cycle.IsTurnaround);
        Assert.False(cycle.Started);
    }

    // EGLL 2026-11-06: the new-plan reset used the turnaround reset, cleared the prep flag that
    // nobody re-sets and flagged a first leg as a turnaround — the pump held on "waiting for
    // ground preparation" for the rest of the flight.
    [Fact]
    public void BeginNewLegCycle_KeepsPrepAndTheTurnaroundFlag_ResetsStartedAndComplete()
    {
        var cycle = new DepartureCycleState();
        cycle.MarkStarted();
        cycle.MarkComplete();
        cycle.MarkPrepComplete();
        var order = new List<string>();
        cycle.Changed += () => order.Add("changed");
        cycle.CycleReset += () => order.Add("reset");

        cycle.BeginNewLegCycle();

        Assert.False(cycle.Started);
        Assert.False(cycle.Complete);
        Assert.True(cycle.PrepComplete);
        Assert.False(cycle.IsTurnaround); // a first leg stays a first leg
        Assert.Equal(["changed", "reset"], order);

        cycle.MarkTurnaround();
        cycle.BeginNewLegCycle();
        Assert.True(cycle.IsTurnaround); // and a turnaround stays one
    }

    [Fact]
    public void Turnaround_IsStickyAcrossCycles()
    {
        var cycle = new DepartureCycleState();
        cycle.MarkTurnaround();
        cycle.BeginTurnaroundCycle();

        Assert.True(cycle.IsTurnaround);
    }
}
