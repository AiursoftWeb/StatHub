namespace Aiursoft.StatHub.Client.Services;

public enum WatchdogAction
{
    None,
    RestartDstat,
    ReconnectWebSocket,
    AbortProcess
}

public readonly record struct WatchdogDecision(WatchdogAction Action, string Reason);

public class ReportingWatchdog(
    TimeProvider? timeProvider = null,
    TimeSpan? dstatStallTimeout = null,
    TimeSpan? reportHangTimeout = null,
    TimeSpan? connectedNoAckReconnectTimeout = null,
    TimeSpan? connectedNoAckAbortTimeout = null,
    TimeSpan? disconnectResetThreshold = null,
    int maxConsecutiveDstatRestarts = 3)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _dstatStallTimeout = dstatStallTimeout ?? TimeSpan.FromSeconds(60);
    private readonly TimeSpan _reportHangTimeout = reportHangTimeout ?? TimeSpan.FromSeconds(90);
    private readonly TimeSpan _connectedNoAckReconnectTimeout = connectedNoAckReconnectTimeout ?? TimeSpan.FromSeconds(90);
    private readonly TimeSpan _connectedNoAckAbortTimeout = connectedNoAckAbortTimeout ?? TimeSpan.FromSeconds(180);
    private readonly TimeSpan _disconnectResetThreshold = disconnectResetThreshold ?? TimeSpan.FromSeconds(30);
    private readonly int _maxConsecutiveDstatRestarts = maxConsecutiveDstatRestarts;
    private readonly object _sync = new();

    private long _lastDstatSampleAt;
    private long? _connectedSince;
    private long? _disconnectedSince;
    private long? _connectedStallSince;
    private int _consecutiveDstatRestarts;
    private bool _reconnectRequestedForCurrentStall;
    private bool _initialized;

    public void Start()
    {
        lock (_sync)
        {
            var now = _timeProvider.GetTimestamp();
            _lastDstatSampleAt = now;
            _connectedSince = null;
            _disconnectedSince = null;
            _connectedStallSince = null;
            _consecutiveDstatRestarts = 0;
            _reconnectRequestedForCurrentStall = false;
            _initialized = true;
        }
    }

    public void RecordDstatSample()
    {
        lock (_sync)
        {
            _lastDstatSampleAt = _timeProvider.GetTimestamp();
            _consecutiveDstatRestarts = 0;
            _initialized = true;
        }
    }

    public WatchdogDecision Evaluate(
        bool isConnected,
        TimeSpan? timeSinceLastSuccess,
        TimeSpan? currentReportElapsed)
    {
        lock (_sync)
        {
            var now = _timeProvider.GetTimestamp();
            if (!_initialized)
            {
                _lastDstatSampleAt = now;
                _initialized = true;
            }

            if (currentReportElapsed.HasValue && currentReportElapsed.Value >= _reportHangTimeout)
            {
                return new WatchdogDecision(
                    WatchdogAction.AbortProcess,
                    $"A metrics report has been stuck in flight for {currentReportElapsed.Value.TotalSeconds:F0}s (limit {_reportHangTimeout.TotalSeconds:F0}s).");
            }

            var dstatIdle = _timeProvider.GetElapsedTime(_lastDstatSampleAt, now);
            if (dstatIdle >= _dstatStallTimeout)
            {
                _consecutiveDstatRestarts++;
                if (_consecutiveDstatRestarts > _maxConsecutiveDstatRestarts)
                {
                    return new WatchdogDecision(
                        WatchdogAction.AbortProcess,
                        $"dstat stalled {dstatIdle.TotalSeconds:F0}s after {_maxConsecutiveDstatRestarts} consecutive restart attempts.");
                }

                _lastDstatSampleAt = now;
                return new WatchdogDecision(
                    WatchdogAction.RestartDstat,
                    $"dstat emitted no valid samples for {dstatIdle.TotalSeconds:F0}s (restart attempt {_consecutiveDstatRestarts}/{_maxConsecutiveDstatRestarts}).");
            }

            // While waiting for a restarted dstat to emit its first valid sample, do not blame the WebSocket.
            if (_consecutiveDstatRestarts > 0)
            {
                return new WatchdogDecision(WatchdogAction.None, string.Empty);
            }

            if (!isConnected)
            {
                _connectedSince = null;
                _disconnectedSince ??= now;
                if (_timeProvider.GetElapsedTime(_disconnectedSince.Value, now) >= _disconnectResetThreshold)
                {
                    // Sustained disconnect (e.g., server maintenance) resets any prior connected-stall state.
                    _connectedStallSince = null;
                    _reconnectRequestedForCurrentStall = false;
                }

                return new WatchdogDecision(WatchdogAction.None, string.Empty);
            }

            if (_disconnectedSince.HasValue &&
                _timeProvider.GetElapsedTime(_disconnectedSince.Value, now) >= _disconnectResetThreshold)
            {
                _connectedStallSince = null;
                _reconnectRequestedForCurrentStall = false;
            }

            _disconnectedSince = null;
            _connectedSince ??= now;
            var connectedDuration = _timeProvider.GetElapsedTime(_connectedSince.Value, now);
            var effectiveNoAck = timeSinceLastSuccess.HasValue
                ? TimeSpan.FromTicks(Math.Min(timeSinceLastSuccess.Value.Ticks, connectedDuration.Ticks))
                : connectedDuration;

            if (timeSinceLastSuccess.HasValue && timeSinceLastSuccess.Value < _connectedNoAckReconnectTimeout)
            {
                _connectedStallSince = null;
                _reconnectRequestedForCurrentStall = false;
                return new WatchdogDecision(WatchdogAction.None, string.Empty);
            }

            if (_connectedStallSince.HasValue)
            {
                var totalStall = _timeProvider.GetElapsedTime(_connectedStallSince.Value, now);
                if (totalStall >= _connectedNoAckAbortTimeout)
                {
                    return new WatchdogDecision(
                        WatchdogAction.AbortProcess,
                        $"Connected reporting remained without acknowledgement for {totalStall.TotalSeconds:F0}s even after reconnect.");
                }
            }

            if (effectiveNoAck >= _connectedNoAckAbortTimeout)
            {
                return new WatchdogDecision(
                    WatchdogAction.AbortProcess,
                    $"WebSocket stayed connected with no acknowledged metrics for {effectiveNoAck.TotalSeconds:F0}s.");
            }

            if (effectiveNoAck >= _connectedNoAckReconnectTimeout && !_reconnectRequestedForCurrentStall)
            {
                _reconnectRequestedForCurrentStall = true;
                _connectedStallSince ??= _connectedSince.Value;
                return new WatchdogDecision(
                    WatchdogAction.ReconnectWebSocket,
                    $"WebSocket stayed connected with no acknowledged metrics for {effectiveNoAck.TotalSeconds:F0}s; forcing reconnect.");
            }

            return new WatchdogDecision(WatchdogAction.None, string.Empty);
        }
    }
}
