using System.Collections.Concurrent;
using TaskEngine.Models;

namespace TaskEngine.Services
{
    public interface ITaskTracker
    {
        TaskInfo CreateTask(TaskRequest request, int defaultMaxRuntime);
        TaskInfo? GetTask(string taskId);
        IEnumerable<TaskInfo> GetAllTasks();
        int RemoveTasksOlderThan(DateTime cutoffUtc);
        bool TryMarkRunning(string taskId);
        bool TryStopTask(string taskId);
        void MarkCompleted(string taskId, int exitCode, string output, string error);
        void MarkFailed(string taskId, string error);
    }

    public class InMemoryTaskTracker : ITaskTracker
    {
        private readonly ConcurrentDictionary<string, TaskInfo> _tasks = new();

        public TaskInfo CreateTask(TaskRequest request, int defaultMaxRuntime)
        {
            var MName = Environment.GetEnvironmentVariable("MachineName") ?? "";
            var task = new TaskInfo
            {
                JobId = MName + "-" + Guid.NewGuid().ToString(),
                Runtime = request.Runtime,
                Command = request.Command,
                Arguments = request.Arguments,
                MaxRuntime = request.MaxRuntime ?? defaultMaxRuntime,
                Status = TaskEngine.Models.TaskStatus.Queued,
                CreatedAtUtc = DateTime.UtcNow
            };
            _tasks[task.JobId] = task;
            return task;
        }

        public TaskInfo? GetTask(string taskId) =>
            _tasks.TryGetValue(taskId, out var task) ? task : null;

        public IEnumerable<TaskInfo> GetAllTasks() =>
            _tasks.Values.OrderByDescending(t => t.CreatedAtUtc);

        public int RemoveTasksOlderThan(DateTime cutoffUtc)
        {
            var removedCount = 0;
            foreach (var task in _tasks.Values)
            {
                if ((task.Status != TaskEngine.Models.TaskStatus.Completed &&
                     task.Status != TaskEngine.Models.TaskStatus.Failed &&
                     task.Status != TaskEngine.Models.TaskStatus.Stopped) ||
                    task.CompletedAtUtc is not DateTime completedAtUtc ||
                    completedAtUtc >= cutoffUtc)
                {
                    continue;
                }

                if (_tasks.TryRemove(task.JobId, out _))
                {
                    removedCount++;
                }
            }

            return removedCount;
        }

        public bool TryMarkRunning(string taskId)
        {
            if (!_tasks.TryGetValue(taskId, out var task))
            {
                return false;
            }

            lock (task)
            {
                if (task.Status != TaskEngine.Models.TaskStatus.Queued)
                {
                    return false;
                }

                task.Status = TaskEngine.Models.TaskStatus.Running;
                task.StartedAtUtc = DateTime.UtcNow;
                return true;
            }
        }

        public bool TryStopTask(string taskId)
        {
            if (!_tasks.TryGetValue(taskId, out var task))
            {
                return false;
            }

            lock (task)
            {
                if (task.Status != TaskEngine.Models.TaskStatus.Queued &&
                    task.Status != TaskEngine.Models.TaskStatus.Running)
                {
                    return false;
                }

                task.Status = TaskEngine.Models.TaskStatus.Stopped;
                task.Error = "Task stopped by request.";
                task.CompletedAtUtc = DateTime.UtcNow;
                return true;
            }
        }

        public void MarkCompleted(string taskId, int exitCode, string output, string error)
        {
            if (_tasks.TryGetValue(taskId, out var task))
            {
                lock (task)
                {
                    if (task.Status != TaskEngine.Models.TaskStatus.Running)
                    {
                        return;
                    }

                    task.Status = exitCode == 0 ? TaskEngine.Models.TaskStatus.Completed : TaskEngine.Models.TaskStatus.Failed;
                    task.ExitCode = exitCode;
                    task.Output = output;
                    task.Error = error;
                    task.CompletedAtUtc = DateTime.UtcNow;
                }
            }
        }

        public void MarkFailed(string taskId, string error)
        {
            if (_tasks.TryGetValue(taskId, out var task))
            {
                lock (task)
                {
                    if (task.Status != TaskEngine.Models.TaskStatus.Queued &&
                        task.Status != TaskEngine.Models.TaskStatus.Running)
                    {
                        return;
                    }

                    task.Status = TaskEngine.Models.TaskStatus.Failed;
                    task.Error = error;
                    task.CompletedAtUtc = DateTime.UtcNow;
                }
            }
        }
    }
}
