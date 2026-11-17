namespace CatStream.Api;

public sealed class PushWorker : BackgroundService
{
    private readonly PushNotifier _notifier;
    private readonly CatStreamSettings _settings;
    private readonly ILogger<PushWorker> _logger;

    public PushWorker(PushNotifier notifier, CatStreamSettings settings, ILogger<PushWorker> logger)
    {
        _notifier = notifier;
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _notifier.PollAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "push poll failed");
            }

            try
            {
                await Task.Delay(_settings.Push.PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
