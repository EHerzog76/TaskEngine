using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TaskEngine.Services
{
    public class TaskHousekeepingService : BackgroundService
    {
        private readonly ITaskTracker _taskTracker;
        private readonly ILogger<TaskHousekeepingService> _logger;
        private readonly TaskEngineOptions _options;

        public TaskHousekeepingService(
            ITaskTracker taskTracker,
            IOptions<TaskEngineOptions> options,
            ILogger<TaskHousekeepingService> logger)
        {
            _taskTracker = taskTracker;
            _logger = logger;
            _options = options.Value;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation(
                "Task housekeeping started. Interval: {Interval}; retention: {RetentionPeriod}.",
                _options.HousekeepingInterval,
                _options.TaskRetentionPeriod);

            using var timer = new PeriodicTimer(_options.HousekeepingInterval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var cutoffUtc = DateTime.UtcNow - _options.TaskRetentionPeriod;
                    var removedCount = _taskTracker.RemoveTasksOlderThan(cutoffUtc);
                    _logger.LogInformation(
                        "Task housekeeping removed {RemovedCount} completed or failed tasks older than {CutoffUtc}.",
                        removedCount,
                        cutoffUtc);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Task housekeeping run failed.");
                }
            }
        }
    }
}
