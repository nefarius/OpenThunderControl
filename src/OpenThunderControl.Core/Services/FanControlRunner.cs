using OpenThunderControl.Models;

namespace OpenThunderControl.Services;

public sealed class FanControlRunner
{
    private readonly Func<NvFanController> _createController;
    private readonly Action<string>? _log;
    private readonly Func<TimeSpan, CancellationToken, bool>? _wait;
    private readonly Action<FanControlSession>? _onSessionStarted;
    private readonly Action? _beforeSession;

    public FanControlRunner(
        Func<NvFanController> createController,
        Action<string>? log = null,
        Func<TimeSpan, CancellationToken, bool>? wait = null,
        Action<FanControlSession>? onSessionStarted = null,
        Action? beforeSession = null)
    {
        _createController = createController ?? throw new ArgumentNullException(nameof(createController));
        _log = log;
        _wait = wait;
        _onSessionStarted = onSessionStarted;
        _beforeSession = beforeSession;
    }

    public void Run(ServiceConfig config, CancellationToken cancellationToken, bool restoreAutomatic = false)
    {
        ServiceConfig.Validate(config);
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(config.StartupRetrySeconds);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Runs before every startup attempt, including one that follows a retry delay.
            // A refusal here is not an NVAPI retry.
            _beforeSession?.Invoke();
            try
            {
                using NvFanController controller = _createController();
                RunAttached(controller, config, cancellationToken, restoreAutomatic);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (FanRestoreException)
            {
                throw;
            }
            catch (Exception ex) when (ex is NvApiException or PlatformNotSupportedException
                && ex is not ThunderMasterRunningException)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw;
                }

                _log?.Invoke($"NVAPI is not ready ({ex.Message}); retrying.");
                if (Wait(TimeSpan.FromSeconds(1), cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return;
                }
            }
        }
    }

    private void RunAttached(
        NvFanController controller,
        ServiceConfig config,
        CancellationToken cancellationToken,
        bool restoreAutomatic)
    {
        using FanControlSession session = controller.BeginSession(
            config.GpuIndex,
            config.CoolerId,
            restoreArbiters: config.FanStop is not null);
        _onSessionStarted?.Invoke(session);
        try
        {
            if (config.FanStop is bool fanStop)
            {
                _ = controller.SetFanStop(fanStop, config.GpuIndex, config.CoolerId, session);
                _log?.Invoke($"Fan Stop {(fanStop ? "on" : "off")}.");
            }

            IReadOnlyList<int> gpuIndexes = controller.GetGpuIndexes(config.GpuIndex);
            int[] previous = Enumerable.Repeat(-1, gpuIndexes.Count).ToArray();
            DateTimeOffset?[] failingSince = new DateTimeOffset?[gpuIndexes.Count];
            int intervalMs = Math.Max(500, config.IntervalSeconds * 1000);
            while (!cancellationToken.IsCancellationRequested && !session.WritesClosed)
            {
                for (int i = 0; i < gpuIndexes.Count; i++)
                {
                    if (session.WritesClosed)
                    {
                        break;
                    }

                    int gpuIndex = gpuIndexes[i];
                    try
                    {
                        int? temp = controller.ReadTemperatureC(gpuIndex, session);
                        if (temp is null)
                        {
                            throw new NvApiException($"GPU {gpuIndex} temperature is not available.");
                        }

                        int duty = controller.ApplyCurveDuty(
                            config.Curve,
                            temp.Value,
                            previous[i],
                            gpuIndex,
                            config.CoolerId,
                            session);
                        if (duty != previous[i])
                        {
                            _log?.Invoke($"GPU {gpuIndex}  {temp} C -> {duty}%");
                        }

                        previous[i] = duty;
                        failingSince[i] = null;
                    }
                    catch (NvApiException ex)
                    {
                        failingSince[i] ??= DateTimeOffset.UtcNow;
                        _log?.Invoke($"GPU {gpuIndex} fan update failed ({ex.Message}); retrying on the next interval.");
                        if (DateTimeOffset.UtcNow - failingSince[i]!.Value >= TimeSpan.FromSeconds(config.StartupRetrySeconds))
                        {
                            throw;
                        }
                    }
                }

                if (Wait(TimeSpan.FromMilliseconds(intervalMs), cancellationToken))
                {
                    break;
                }
            }
        }
        finally
        {
            RestoreResult result = session.Restore(restoreAutomatic);
            if (result.Failed)
            {
                _log?.Invoke(result.Error is string error ? $"Fan restore failed: {error}" : "Fan restore failed.");
                throw new FanRestoreException(result.Error ?? "Fan restore failed.");
            }

            if (restoreAutomatic)
            {
                if (result.AutoFallback)
                {
                    _log?.Invoke("Restored automatic fan control.");
                }
            }
            else if (result.AutoFallback)
            {
                _log?.Invoke("Previous fan policy restore failed; fell back to automatic control.");
            }
            else if (result.PreviousPolicy)
            {
                _log?.Invoke("Restored the previous fan policy.");
            }
        }
    }

    private bool Wait(TimeSpan delay, CancellationToken cancellationToken)
    {
        if (_wait is not null)
        {
            return _wait(delay, cancellationToken);
        }

        return cancellationToken.WaitHandle.WaitOne(delay);
    }
}

internal sealed class FanRestoreException : NvApiException
{
    public FanRestoreException(string message)
        : base(message)
    {
    }
}
