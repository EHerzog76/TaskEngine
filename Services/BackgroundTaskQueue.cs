using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using TaskEngine.Models;

namespace TaskEngine.Services
{
    public interface IBackgroundTaskQueue
    {
        ValueTask QueueJobAsync(string jobId);
        ValueTask<string> DequeueAsync(CancellationToken cancellationToken);
    }

    public class BackgroundTaskQueue : IBackgroundTaskQueue
    {
        private readonly Channel<string> _queue;

        public BackgroundTaskQueue()
        {
            var capacity = int.TryParse(Environment.GetEnvironmentVariable("JOB_QUEUE_CAPACITY"), out var cap) ? cap : 100;
            // Bounded channel prevents memory exhaustion if too many jobs are queued
            var options = new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait
            };
            _queue = Channel.CreateBounded<string>(options);
        }

        public async ValueTask QueueJobAsync(string jobId)
        {
            await _queue.Writer.WriteAsync(jobId);
        }

        public async ValueTask<string> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.Reader.ReadAsync(cancellationToken);
        }
    }
}
