using System.Threading.Channels;
using CombatTelemetry.OpenCloud;

namespace CombatTelemetry.Draining;

/// <summary>Runs <see cref="Drainer"/> forever with sensible pacing and exponential backoff.</summary>
public sealed class DrainerService(Drainer drainer, DrainerStatus status, TimeProvider time, ILogger<DrainerService> log) : BackgroundService
{
    private readonly Channel<bool> _trigger = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>Run a cycle as soon as possible (settings saved, "Drain now" clicked).</summary>
    public void Trigger() => _trigger.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                var result = await drainer.RunCycleAsync(stoppingToken);
                failures = 0;
                delay = result.Outcome switch
                {
                    CycleOutcome.NotConfigured => TimeSpan.FromSeconds(30),
                    CycleOutcome.LeaseHeldElsewhere => TimeSpan.FromSeconds(60),
                    _ when result.OutOfTime => TimeSpan.FromSeconds(1), // backlog: continue right away
                    _ when result.OpenStudioKeys > 0 => TimeSpan.FromSeconds(10),
                    _ => TimeSpan.FromSeconds(30),
                };
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OpenCloudException ex) when (ex.IsAuth)
            {
                status.Set(DrainerStates.Error, ex.Message, DrainerErrorKinds.Auth);
                log.LogWarning("Open Cloud rejected the API key: {Message}", ex.Message);
                delay = TimeSpan.FromMinutes(5);
            }
            catch (OpenCloudException ex)
            {
                failures++;
                status.Set(DrainerStates.Backoff, ex.Message, DrainerErrorKinds.Transient);
                delay = ex.RetryAfter is { } ra && ra > TimeSpan.Zero
                    ? ra
                    : TimeSpan.FromSeconds(Math.Min(600, 15 * Math.Pow(2, Math.Min(failures, 6))));
                log.LogWarning("Drain cycle failed ({Message}); retrying in {Delay}.", ex.Message, delay);
            }
            catch (Exception ex)
            {
                failures++;
                status.Set(DrainerStates.Error, ex.Message, DrainerErrorKinds.Unexpected);
                delay = TimeSpan.FromSeconds(Math.Min(600, 30 * Math.Pow(2, Math.Min(failures, 5))));
                log.LogError(ex, "Unexpected drain failure; retrying in {Delay}.", delay);
            }

            await WaitAsync(delay, stoppingToken);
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
