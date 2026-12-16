using System.Threading.Channels;
using CombatTelemetry.OpenCloud;

namespace CombatTelemetry.Draining;

public sealed class DrainerService(Drainer drainer, DrainerStatus status, DrainGate gate, ProfileService profiles, TimeProvider time, ILogger<DrainerService> log) : BackgroundService
{
    private readonly Channel<bool> _trigger = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private int _failures;

    /// <summary>Run a cycle as soon as possible (settings saved, "Drain now" clicked).</summary>
    public void Trigger() => _trigger.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                using var turn = await gate.BeginCycleAsync(stoppingToken);
                delay = await RunActiveAsync(turn.Token);
                await profiles.RunBackgroundAsync(turn.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // A profile switch asked this cycle to stop; the next one starts on the new profile.
                delay = TimeSpan.FromMilliseconds(100);
            }

            await WaitAsync(delay, stoppingToken);
        }
    }

    private async Task<TimeSpan> RunActiveAsync(CancellationToken ct)
    {
        try
        {
            var result = await drainer.RunCycleAsync(ct);
            _failures = 0;
            return result.Outcome switch
            {
                CycleOutcome.NotConfigured => TimeSpan.FromSeconds(30),
                CycleOutcome.LeaseHeldElsewhere => TimeSpan.FromSeconds(60),
                _ when result.OutOfTime => TimeSpan.FromSeconds(1), // backlog: continue right away
                _ when result.OpenStudioKeys > 0 => TimeSpan.FromSeconds(10),
                _ => TimeSpan.FromSeconds(30),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (OpenCloudException ex) when (ex.IsAuth)
        {
            status.Set(DrainerStates.Error, ex.Message, DrainerErrorKinds.Auth);
            log.LogWarning("Open Cloud rejected the API key: {Message}", ex.Message);
            return TimeSpan.FromMinutes(5);
        }
        catch (OpenCloudException ex)
        {
            _failures++;
            status.Set(DrainerStates.Backoff, ex.Message, DrainerErrorKinds.Transient);
            var delay = ex.RetryAfter is { } ra && ra > TimeSpan.Zero
                ? ra
                : TimeSpan.FromSeconds(Math.Min(600, 15 * Math.Pow(2, Math.Min(_failures, 6))));
            log.LogWarning("Drain cycle failed ({Message}); retrying in {Delay}.", ex.Message, delay);
            return delay;
        }
        catch (Exception ex)
        {
            _failures++;
            status.Set(DrainerStates.Error, ex.Message, DrainerErrorKinds.Unexpected);
            var delay = TimeSpan.FromSeconds(Math.Min(600, 30 * Math.Pow(2, Math.Min(_failures, 5))));
            log.LogError(ex, "Unexpected drain failure; retrying in {Delay}.", delay);
            return delay;
        }
    }

    private async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delayTask = Task.Delay(delay, time, cts.Token);
        var triggerTask = _trigger.Reader.ReadAsync(cts.Token).AsTask();
        try
        {
            await Task.WhenAny(delayTask, triggerTask);
        }
        finally
        {
            await cts.CancelAsync();
        }

        // Observe cancellations so they never surface as unobserved task exceptions.
        try
        {
            await Task.WhenAll(delayTask, triggerTask);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
    }
}
