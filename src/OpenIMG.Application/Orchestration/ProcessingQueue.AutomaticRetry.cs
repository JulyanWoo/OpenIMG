namespace OpenIMG.Application.Orchestration;

public partial class ProcessingQueue
{
    private volatile bool _automaticRetryEnabled;
    private volatile bool _waitingForAutomaticRetry;
    private readonly int _automaticRetryDelaySeconds;
    private readonly Dictionary<Guid, long> _automaticRetryCounts = new();

    public async Task SetAutomaticRetryAsync(bool enabled)
    {
        await _loopLock.WaitAsync();
        try
        {
            _automaticRetryEnabled = enabled;
            if (_isRunning && enabled) _isPaused = false;
            if (!enabled && _waitingForAutomaticRetry) _isPaused = true;
            NotifyStateChanged(enabled
                ? "Reintento automático activado: recupera operaciones enviadas y reintenta fallos sin límite."
                : "Reintento automático desactivado.");
        }
        finally { _loopLock.Release(); }
    }

    private async Task<bool> WaitForAutomaticRetryAsync(Guid assetId, CancellationToken cancellationToken)
    {
        var count = _automaticRetryCounts.GetValueOrDefault(assetId);
        count = count < long.MaxValue ? count + 1 : count;
        _automaticRetryCounts[assetId] = count;
        var seconds = (int)Math.Min(60, _automaticRetryDelaySeconds * Math.Pow(2, Math.Min(count - 1, 6)));
        _waitingForAutomaticRetry = true;
        try
        {
            for (var remaining = seconds; remaining > 0;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_automaticRetryEnabled) return false;
                if (!_isPaused)
                    NotifyStateChanged($"Reintento automático #{count} en {remaining} s. Se conserva la operación GPT existente.");
                await Task.Delay(1000, cancellationToken);
                if (!_isPaused) remaining--;
            }
            while (_isPaused && _automaticRetryEnabled)
                await Task.Delay(100, cancellationToken);
            return _automaticRetryEnabled;
        }
        finally { _waitingForAutomaticRetry = false; }
    }
}
