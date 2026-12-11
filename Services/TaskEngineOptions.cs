using System.Collections.Generic;

namespace TaskEngine.Services
{
    public class TaskEngineOptions
    {
        public int MaxConcurrentProcesses { get; set; } = 4;
        // Default process runtime limit, in seconds; task requests may override it.
        public int MaxRuntime { get; set; } = 3600;
        public int MaxAllowedRuntime { get; set; } = 86400; // 24 hours
        public TimeSpan HousekeepingInterval { get; set; } = TimeSpan.FromHours(1);
        public TimeSpan TaskRetentionPeriod { get; set; } = TimeSpan.FromDays(7);
        public string[] BasePaths { get; set; } = new string[] { "/scripts" };
        public Dictionary<string, string> AllowedRuntimes { get; set; } = new Dictionary<string, string>
        {
            { "perl", "/usr/bin/perl" },
            { "python3", "/usr/bin/python3" },
            { "bash", "/bin/bash" },
            { "powershell", "/usr/bin/pwsh" }
        };
        public Dictionary<string, string> PredefinedCommands { get; set; } = new Dictionary<string, string>
        {
            { "snmp-discover", "/scripts/snmp-discover.pl" },
            { "ping-test", "/scripts/ping-test.sh" }
        };
    }
}
