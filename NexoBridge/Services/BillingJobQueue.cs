using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class BillingJobQueue
    {
        private readonly SledzonaKolejka<BillingSnapshotJob> _queue = new("Billing");

        public async ValueTask QueueJobAsync(BillingSnapshotJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<BillingSnapshotJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
