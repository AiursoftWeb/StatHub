using Aiursoft.StatHub.Client.Services;

namespace Aiursoft.StatHub.Tests.UnitTests;

[TestClass]
public class ReportingWatchdogTests
{
    [TestMethod]
    public void WatchdogRestartsDstatOnStallAndAbortsAfterMaxConsecutiveRestarts()
    {
        var clock = new TestClock();
        var watchdog = new ReportingWatchdog(clock);
        watchdog.Start();

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, TimeSpan.FromSeconds(5), null).Action);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            clock.Advance(TimeSpan.FromSeconds(60));
            Assert.AreEqual(WatchdogAction.RestartDstat, watchdog.Evaluate(true, TimeSpan.FromSeconds(5), null).Action);
        }

        // 4th consecutive stall exceeds maxConsecutiveDstatRestarts (3) -> abort.
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.AreEqual(WatchdogAction.AbortProcess, watchdog.Evaluate(true, TimeSpan.FromSeconds(5), null).Action);

        // Recording a sample resets the consecutive restart counter.
        watchdog.RecordDstatSample();
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.AreEqual(WatchdogAction.RestartDstat, watchdog.Evaluate(true, TimeSpan.FromSeconds(5), null).Action);
    }

    [TestMethod]
    public void WatchdogDoesNotBlameWebSocketWhileDstatIsRecovering()
    {
        var clock = new TestClock();
        var watchdog = new ReportingWatchdog(clock);
        watchdog.Start();

        // dstat stalls -> RestartDstat.
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.AreEqual(WatchdogAction.RestartDstat, watchdog.Evaluate(true, null, null).Action);

        // 40s later (100s total without ack, past 90s reconnect threshold), dstat still hasn't produced a sample.
        // Watchdog should NOT spuriously reconnect the WebSocket while dstat is recovering.
        clock.Advance(TimeSpan.FromSeconds(40));
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, null, null).Action);
    }

    [TestMethod]
    public void WatchdogAbortsWhenInFlightReportHangs()
    {
        var clock = new TestClock();
        var watchdog = new ReportingWatchdog(clock);
        watchdog.Start();

        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(89)).Action);
        Assert.AreEqual(WatchdogAction.AbortProcess, watchdog.Evaluate(true, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(90)).Action);
    }

    [TestMethod]
    public void WatchdogReconnectsThenAbortsOnConnectedNoAckStall()
    {
        var clock = new TestClock();
        var watchdog = new ReportingWatchdog(clock);
        watchdog.Start();

        // Keep dstat healthy while simulating a connected WebSocket that never receives acks.
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, null, null).Action);

        clock.Advance(TimeSpan.FromSeconds(50));
        watchdog.RecordDstatSample();
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, null, null).Action);

        clock.Advance(TimeSpan.FromSeconds(45));
        watchdog.RecordDstatSample();
        Assert.AreEqual(WatchdogAction.ReconnectWebSocket, watchdog.Evaluate(true, null, null).Action);

        // Reconnect requested once; does not spam reconnect before abort threshold.
        clock.Advance(TimeSpan.FromSeconds(30));
        watchdog.RecordDstatSample();
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, null, null).Action);

        // Brief flap (5s < 30s disconnect reset threshold) from ForceReconnect still counts toward the 180s abort budget.
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(false, null, null).Action);
        clock.Advance(TimeSpan.FromSeconds(5));
        watchdog.RecordDstatSample();
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, null, null).Action);

        clock.Advance(TimeSpan.FromSeconds(55));
        watchdog.RecordDstatSample();
        Assert.AreEqual(WatchdogAction.AbortProcess, watchdog.Evaluate(true, null, null).Action);
    }

    [TestMethod]
    public void WatchdogResetsStallStateWhenServerOutageFollowsForcedReconnect()
    {
        var clock = new TestClock();
        var watchdog = new ReportingWatchdog(clock);
        watchdog.Start();

        // Trigger a forced WebSocket reconnect after 95s without ack.
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, null, null).Action);
        clock.Advance(TimeSpan.FromSeconds(50));
        watchdog.RecordDstatSample();
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, null, null).Action);
        clock.Advance(TimeSpan.FromSeconds(45));
        watchdog.RecordDstatSample();
        Assert.AreEqual(WatchdogAction.ReconnectWebSocket, watchdog.Evaluate(true, null, null).Action);

        // Immediately afterwards, the server goes down for 10 minutes of maintenance.
        for (var i = 0; i < 20; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            watchdog.RecordDstatSample();
            Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(false, null, null).Action);
        }

        // Server recovers and client reconnects: watchdog must NOT immediately abort before the first ack arrives.
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, null, null).Action);
        clock.Advance(TimeSpan.FromSeconds(10));
        watchdog.RecordDstatSample();
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, TimeSpan.FromSeconds(1), null).Action);
    }

    [TestMethod]
    public void WatchdogDoesNotFalselyAbortAfterLegitimateServerDowntime()
    {
        var clock = new TestClock();
        var watchdog = new ReportingWatchdog(clock);
        watchdog.Start();

        // Healthy initial connection.
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, TimeSpan.FromSeconds(2), null).Action);

        // Server is unreachable for 10 minutes; dstat stays alive and WebSocket is disconnected.
        for (var i = 0; i < 20; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            watchdog.RecordDstatSample();
            Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(false, TimeSpan.FromSeconds(2 + (i + 1) * 30), null).Action);
        }

        // Server comes back up and WebSocket reconnects: timeSinceLastSuccess is still 602s,
        // but connectedDuration is 0s, so the watchdog must give the fresh connection time to ack.
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, TimeSpan.FromSeconds(602), null).Action);

        clock.Advance(TimeSpan.FromSeconds(10));
        watchdog.RecordDstatSample();
        Assert.AreEqual(WatchdogAction.None, watchdog.Evaluate(true, TimeSpan.FromSeconds(1), null).Action);
    }

    private sealed class TestClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }
}
