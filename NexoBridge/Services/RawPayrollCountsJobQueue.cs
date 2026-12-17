using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class RawPayrollCountsJobQueue
    {
        private readonly SledzonaKolejka<RawPayrollCountsBatchJob> _queue = new("RawPayrollCounts");

        public async ValueTask QueueJobAsync(RawPayrollCountsBatchJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<RawPayrollCountsBatchJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
