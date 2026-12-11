namespace TaskEngine.Models
{
    public enum TaskStatus
    {
        Queued,
        Running,
        Completed,
        Failed,
        Stopped
    }

    public class TaskRequest
    {
        public string Runtime { get; set; } = string.Empty; // e.g., pws, powershell, python3, bash, ...
        public string Command { get; set; } = string.Empty; // The Scriptname or the predefined command e.g.: snmp-discover
        public string Arguments { get; set; } = string.Empty;      // e.g., "MyWorkerApp.dll --jobId 42"
        // Overrides the global maximum runtime; measured in seconds.
        public int? MaxRuntime { get; set; }
    }

    public class TaskInfo
    {
        public string JobId { get; set; } = string.Empty; // Unique identifier for the job
        public string Runtime { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public string Arguments { get; set; } = string.Empty;
        // The effective maximum runtime for this task, in seconds.
        public int MaxRuntime { get; set; }
        public TaskStatus Status { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime? StartedAtUtc { get; set; }
        public DateTime? CompletedAtUtc { get; set; }
        public int? ExitCode { get; set; }
        public string? Output { get; set; }
        public string? Error { get; set; }
    }
}
