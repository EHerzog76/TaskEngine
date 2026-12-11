using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Threading.Tasks;
using TaskEngine.Models;
using TaskEngine.Services;

namespace TaskEngine.Controllers
{
    [Authorize]
    [ApiController]
    [Route("api/[controller]")]
    public class TasksController : ControllerBase
    {
        private readonly IBackgroundTaskQueue _jobQueue;
        private readonly ITaskTracker _jobTracker;
        private readonly ITaskProcessController _processController;
        private readonly TaskEngineOptions _options;
        private readonly ILogger<TasksController> _logger;

        public TasksController(
            IBackgroundTaskQueue jobQueue,
            ITaskTracker jobTracker,
            ITaskProcessController processController,
            IOptions<TaskEngineOptions> options,
            ILogger<TasksController> logger)
        {
            _jobQueue = jobQueue;
            _jobTracker = jobTracker;
            _processController = processController;
            _options = options.Value;
            _logger = logger;
        }

        [HttpPost("enqueue")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> EnqueueTask([FromBody] TaskRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Command))
                return BadRequest("Command is required.");

            if (request.MaxRuntime is <= 0)
                request.MaxRuntime = _options.MaxRuntime;
            else if (request.MaxRuntime > _options.MaxAllowedRuntime)
                request.MaxRuntime = _options.MaxAllowedRuntime;

            var job = _jobTracker.CreateTask(request, _options.MaxRuntime);
            await _jobQueue.QueueJobAsync(job.JobId);

            _logger.LogInformation("User {User} queued job [{JobId}]: {Cmd}", User.Identity?.Name, job.JobId, request.Command);

            return AcceptedAtAction(nameof(GetTaskStatus), new { id = job.JobId }, new
            {
                job.JobId,
                Status = job.Status.ToString()
            });
        }

        [HttpPost("{id}/stop")]
        [Authorize(Roles = "Admin")]
        public IActionResult StopTask(string id)
        {
            if (_jobTracker.GetTask(id) is null)
                return NotFound(new { Message = "Task not found." });

            if (!_jobTracker.TryStopTask(id))
                return Conflict(new { Message = "Task is no longer queued or running." });

            _processController.StopTask(id);
            _logger.LogInformation("User {User} stopped task [{JobId}].", User.Identity?.Name, id);

            return Accepted(_jobTracker.GetTask(id));
        }

        [HttpGet("{id}")]
        public IActionResult GetTaskStatus(string id)
        {
            var job = _jobTracker.GetTask(id);
            if (job == null)
                return NotFound(new { Message = "Job not found." });

            return Ok(job);
        }

        [HttpGet]
        public IActionResult GetAllTasks()
        {
            return Ok(_jobTracker.GetAllTasks());
        }
    }
}
