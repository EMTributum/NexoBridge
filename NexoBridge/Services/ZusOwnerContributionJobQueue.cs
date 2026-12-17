using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class ZusOwnerContributionJobQueue
    {
        private readonly SledzonaKolejka<ZusOwnerContributionBatchJob> _queue = new("ZusOwnerContribution");

        public async ValueTask QueueJobAsync(ZusOwnerContributionBatchJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<ZusOwnerContributionBatchJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
