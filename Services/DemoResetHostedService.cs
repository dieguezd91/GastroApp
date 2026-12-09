namespace GastroApp.Services;

/// <summary>Seeds the demo tenant on startup and restores it periodically when Demo mode is enabled.</summary>
public sealed class DemoResetHostedService : BackgroundService
{
    private readonly DemoModeService _demoMode;
    private readonly DemoTenantService _demoTenantService;
    private readonly ILogger<DemoResetHostedService> _logger;
    private readonly bool _isPostgresConfigured;

    public DemoResetHostedService(
        DemoModeService demoMode,
        DemoTenantService demoTenantService,
        ILogger<DemoResetHostedService> logger,
        bool isPostgresConfigured = true)
    {
        _demoMode = demoMode;
        _demoTenantService = demoTenantService;
        _logger = logger;
        _isPostgresConfigured = isPostgresConfigured;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_demoMode.IsEnabled || !_isPostgresConfigured)
        {
            return;
        }

        try
        {
            await _demoTenantService.EnsureDemoReadyAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not pre-seed demo tenant during startup; it will initialize on first demo visit.");
        }

        var intervalMinutes = _demoMode.Options.ResetIntervalMinutes;
        if (intervalMinutes <= 0)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(5, intervalMinutes)));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await _demoTenantService.ResetDemoAsync(enforceCooldown: false, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Scheduled demo tenant reset failed.");
            }
        }
    }
}
