using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class BackfillWriteCommentsJobQueue
    {
        private readonly SledzonaKolejka<BackfillWriteCommentsJob> _queue = new("BackfillWriteComments");

        public async ValueTask QueueJobAsync(BackfillWriteCommentsJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<BackfillWriteCommentsJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
