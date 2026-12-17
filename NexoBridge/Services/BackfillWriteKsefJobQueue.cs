using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class BackfillWriteKsefJobQueue
    {
        private readonly SledzonaKolejka<BackfillWriteKsefJob> _queue = new("BackfillWriteKsef");

        public async ValueTask QueueJobAsync(BackfillWriteKsefJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<BackfillWriteKsefJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
