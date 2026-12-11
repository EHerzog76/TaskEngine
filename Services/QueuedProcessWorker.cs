using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace TaskEngine.Services
{
    public interface ITaskProcessController
    {
        void StopTask(string taskId);
    }

    public class QueuedProcessWorker : BackgroundService, ITaskProcessController
    {
        private readonly IBackgroundTaskQueue _jobQueue;
        private readonly ITaskTracker _jobTracker;
        private readonly ILogger<QueuedProcessWorker> _logger;
        private readonly TaskEngineOptions _options;
        private readonly SemaphoreSlim _concurrencySemaphore;
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeTasks = new();

        public QueuedProcessWorker(
            IBackgroundTaskQueue jobQueue,
            ITaskTracker jobTracker,
            ILogger<QueuedProcessWorker> logger,
            IOptions<TaskEngineOptions> options)
        {
            _jobQueue = jobQueue;
            _jobTracker = jobTracker;
            _logger = logger;
            _options = options.Value;

            var maxConcurrent = _options.MaxConcurrentProcesses;
            _concurrencySemaphore = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        }

        public void StopTask(string taskId)
        {
            if (_activeTasks.TryGetValue(taskId, out var cancellation))
            {
                try
                {
                    cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The task finished and removed its cancellation source concurrently.
                }
            }
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("Queued Process Worker started.");

            while (!stoppingToken.IsCancellationRequested)
            {
                var job = await _jobQueue.DequeueAsync(stoppingToken);
                await _concurrencySemaphore.WaitAsync(stoppingToken);

                _ = System.Threading.Tasks.Task.Run(async () =>
                {
                    try
                    {
                        await RunExternalProcessAsync(job, stoppingToken);
                    }
                    finally
                    {
                        _concurrencySemaphore.Release();
                    }
                }, stoppingToken);
            }
        }

        private async Task RunExternalProcessAsync(string jobId, CancellationToken token)
        {
            var Cmd = "";
            var Args = "";
            var WorkingDir = "";
            var job = _jobTracker.GetTask(jobId);
            if (job == null) return;

            using var stopCancellation = new CancellationTokenSource();
            if (!_activeTasks.TryAdd(jobId, stopCancellation))
            {
                _logger.LogError("Task [{JobId}] is already registered as running.", jobId);
                return;
            }

            try
            {
                if (!_jobTracker.TryMarkRunning(jobId))
                    return;

                _logger.LogInformation("Starting process [{JobId}] with maximum runtime {MaxRuntime} seconds.", jobId, job.MaxRuntime);

                if (_options.PredefinedCommands.ContainsKey(job.Command))
                {
                    Cmd = _options.PredefinedCommands[job.Command];
                    WorkingDir = Cmd.Contains(System.IO.Path.DirectorySeparatorChar) ? System.IO.Path.GetDirectoryName(Cmd) : _options.BasePaths[0];
                } else if(!string.IsNullOrWhiteSpace(job.Command))
                {
                    bool cmdFound = false;
                    // job.Command.Contains(".." + System.IO.Path.DirectorySeparatorChar))
                    if(job.Command.Contains(".."))
                    {
                        _logger.LogError("Job [{JobId}] has an invalid command path: {Command}", jobId, job.Command);
                        _jobTracker.MarkFailed(jobId, "Invalid command path.");
                        return;
                    }
                    foreach (var basePath in _options.BasePaths)
                    {
                        var fullPath = System.IO.Path.Combine(basePath, job.Command);
                        if (System.IO.File.Exists(fullPath))
                        {
                            Args = fullPath;
                            WorkingDir = fullPath.Contains(System.IO.Path.DirectorySeparatorChar) ? System.IO.Path.GetDirectoryName(fullPath) : basePath;
                            cmdFound = true;
                            break;
                        }
                    }
                    if (!cmdFound)
                    {
                        _logger.LogError("Job [{JobId}] has an invalid command: {Command}", jobId, job.Command);
                        _jobTracker.MarkFailed(jobId, "Invalid command.");
                        return;
                    }
                } else
                {
                    _logger.LogError("Job [{JobId}] has an invalid runtime or command: {Runtime}/{Command}", jobId, job.Runtime, job.Command);
                    _jobTracker.MarkFailed(jobId, "Invalid runtime or command.");
                    return;
                }

                if (string.IsNullOrWhiteSpace(job.Runtime))
                {
                    if (string.IsNullOrWhiteSpace(job.Command))
                    {
                        _logger.LogError("Job [{JobId}] has neither a runtime nor a command specified.", jobId);
                        _jobTracker.MarkFailed(jobId, "Neither runtime nor command specified.");
                        return;
                    } else if(job.Command.EndsWith(".pl"))
                    {
                        job.Runtime = "perl";
                        if(!_options.AllowedRuntimes.ContainsKey(job.Runtime))
                        {
                            _logger.LogError("Job [{JobId}] has an invalid runtime: {Runtime}", jobId, job.Runtime);
                            _jobTracker.MarkFailed(jobId, "Invalid runtime.");
                            return;
                        } else 
                        {
                            Cmd = _options.AllowedRuntimes[job.Runtime];
                        }
                    } else if(job.Command.EndsWith(".ps1"))
                    {
                        job.Runtime = "powershell";
                        if(!_options.AllowedRuntimes.ContainsKey(job.Runtime))
                        {
                            _logger.LogError("Job [{JobId}] has an invalid runtime: {Runtime}", jobId, job.Runtime);
                            _jobTracker.MarkFailed(jobId, "Invalid runtime.");
                            return;
                        } else 
                        {
                            Cmd = _options.AllowedRuntimes[job.Runtime];
                        }
                    } else if(job.Command.EndsWith(".py"))
                    {
                        job.Runtime = "python3";
                        if(!_options.AllowedRuntimes.ContainsKey(job.Runtime))
                        {
                            _logger.LogError("Job [{JobId}] has an invalid runtime: {Runtime}", jobId, job.Runtime);
                            _jobTracker.MarkFailed(jobId, "Invalid runtime.");
                            return;
                        } else 
                        {
                            Cmd = _options.AllowedRuntimes[job.Runtime];
                        }
                    } else if(job.Command.EndsWith(".sh"))
                    {
                        job.Runtime = "bash";
                        if(!_options.AllowedRuntimes.ContainsKey(job.Runtime))
                        {
                            _logger.LogError("Job [{JobId}] has an invalid runtime: {Runtime}", jobId, job.Runtime);
                            _jobTracker.MarkFailed(jobId, "Invalid runtime.");
                            return;
                        } else 
                        {
                            Cmd = _options.AllowedRuntimes[job.Runtime];
                        }
                    } else
                    {
                        _logger.LogError("Job [{JobId}] has an invalid runtime or command: {Runtime}/{Command}", jobId, job.Runtime, job.Command);
                        _jobTracker.MarkFailed(jobId, "Invalid runtime or command.");
                        return;
                    }
                } else if (_options.AllowedRuntimes.ContainsKey(job.Runtime))
                {
                    Cmd = _options.AllowedRuntimes[job.Runtime];
                } else
                {
                    _logger.LogError("Job [{JobId}] has an invalid runtime: {Runtime}", jobId, job.Runtime);
                    _jobTracker.MarkFailed(jobId, "Invalid runtime.");
                    return;
                } 

                var startInfo = new ProcessStartInfo
                {
                    FileName = Cmd,
                    Arguments = Args + " " + job.Arguments,
                    WorkingDirectory = WorkingDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var process = new Process { StartInfo = startInfo };
                using var timeoutCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(job.MaxRuntime));
                using var processCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                    token,
                    stopCancellation.Token,
                    timeoutCancellation.Token);

                processCancellation.Token.ThrowIfCancellationRequested();
                process.Start();

                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var stderrTask = process.StandardError.ReadToEndAsync();

                try
                {
                    await process.WaitForExitAsync(processCancellation.Token);
                }
                catch (OperationCanceledException) when (processCancellation.IsCancellationRequested)
                {
                    if (!process.HasExited)
                    {
                        try
                        {
                            process.Kill(entireProcessTree: true);
                        }
                        catch (InvalidOperationException) when (process.HasExited)
                        {
                        }
                    }

                    await process.WaitForExitAsync(CancellationToken.None);
                    var cancelledStderr = await stderrTask;

                    if (timeoutCancellation.IsCancellationRequested &&
                        !stopCancellation.IsCancellationRequested &&
                        !token.IsCancellationRequested)
                    {
                        _jobTracker.MarkFailed(
                            jobId,
                            $"Task exceeded its maximum runtime of {job.MaxRuntime} seconds. {cancelledStderr}");
                        _logger.LogWarning(
                            "Process [{JobId}] exceeded its maximum runtime of {MaxRuntime} seconds and was terminated.",
                            jobId,
                            job.MaxRuntime);
                    }
                    else if (token.IsCancellationRequested)
                    {
                        _jobTracker.MarkFailed(jobId, "Application is shutting down.");
                        _logger.LogInformation("Process [{JobId}] was terminated during application shutdown.", jobId);
                    }

                    return;
                }

                var stdout = await stdoutTask;
                var stderr = await stderrTask;

                _jobTracker.MarkCompleted(jobId, process.ExitCode, stdout, stderr);

                if (process.ExitCode == 0)
                    _logger.LogInformation("Process [{JobId}] completed successfully.", jobId);
                else
                    _logger.LogError("Process [{JobId}] failed with exit code {ExitCode}: {Error}", jobId, process.ExitCode, stderr);
            }
            catch (OperationCanceledException) when (stopCancellation.IsCancellationRequested)
            {
                    _logger.LogInformation("Process [{JobId}] stopped by request.", jobId);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                    _jobTracker.MarkFailed(jobId, "Application is shutting down.");
                    _logger.LogInformation("Process [{JobId}] cancelled during application shutdown.", jobId);
            }
            catch (Exception ex)
            {
                _jobTracker.MarkFailed(jobId, ex.Message);
                _logger.LogError(ex, "Exception while running process [{JobId}]", jobId);
            }
            finally
            {
                _activeTasks.TryRemove(jobId, out _);
            }
        }
    }
}
