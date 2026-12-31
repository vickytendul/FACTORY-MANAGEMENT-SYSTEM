namespace FactoryManagementSystem.Services.Layouts
{
    /// Keeps the day's layout, on a timer.
    ///
    /// The floor is only ever stored as it is now, so the day it was has
    /// to be written down while it is still today. A day that goes
    /// uncaptured can never be captured afterwards - unlike payroll,
    /// which this is modelled on, there is not even a vendor to ask.
    ///
    /// It runs through the day rather than once at a chosen hour, for the
    /// same reason PayrollCaptureService does: writing over the same day
    /// costs one statement, the last writing before midnight is the one
    /// worth having, and an application that restarted at four o'clock
    /// repairs the run it missed on its next tick instead of losing the
    /// day. Nothing has to pick the right moment.
    ///
    /// The statement never sends a row over the wire - see
    /// LayoutHistoryRepository.CaptureTodayAsync - so running it often is
    /// close to free, which is the point on a plan that stops serving
    /// requests when its egress quota runs out.
    public sealed class LayoutHistoryService : BackgroundService
    {
        private readonly IServiceProvider _services;
        private readonly IConfiguration _configuration;
        private readonly ILogger<LayoutHistoryService> _logger;

        public LayoutHistoryService(
            IServiceProvider services,
            IConfiguration configuration,
            ILogger<LayoutHistoryService> logger)
        {
            _services = services;
            _configuration = configuration;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var minutes = int.TryParse(
                _configuration["LayoutHistory:IntervalMinutes"], out var m) && m > 0
                ? m
                : 60;
            var interval = TimeSpan.FromMinutes(minutes);

            _logger.LogInformation(
                "Layout history capture every {Minutes} minute(s).", minutes);

            // A moment after start, so it does not compete with the rest
            // of the application coming up.
            try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); }
            catch (OperationCanceledException) { return; }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _services.CreateScope();
                    var history = scope.ServiceProvider
                        .GetService<LayoutHistoryRepository>();
                    if (history != null) await history.CaptureTodayAsync();
                }
                catch (Exception ex)
                {
                    // Nothing downstream is waiting on this. A failure
                    // costs nothing yet - the next tick writes the same
                    // day again - and only becomes a lost day if every
                    // run until midnight fails the same way.
                    _logger.LogError(ex, "Layout history capture failed.");
                }

                try { await Task.Delay(interval, stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
