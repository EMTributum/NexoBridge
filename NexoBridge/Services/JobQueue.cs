using NexoBridge.Models;
using System.Threading.Tasks;
using System.Threading;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class JobQueue
    {
        private readonly SledzonaKolejka<ImportJob> _queue = new("ImportNexo");

        public async ValueTask QueueJobAsync(ImportJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<ImportJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}