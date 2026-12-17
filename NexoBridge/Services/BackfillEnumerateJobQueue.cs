using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class BackfillEnumerateJobQueue
    {
        private readonly SledzonaKolejka<BackfillEnumerateJob> _queue = new("BackfillEnumerate");

        public async ValueTask QueueJobAsync(BackfillEnumerateJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<BackfillEnumerateJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
