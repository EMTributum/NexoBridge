using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class DuplicateScanJobQueue
    {
        private readonly SledzonaKolejka<YearlyDuplicateScanJob> _queue = new("DuplicateScan");

        public async ValueTask QueueJobAsync(YearlyDuplicateScanJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<YearlyDuplicateScanJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
