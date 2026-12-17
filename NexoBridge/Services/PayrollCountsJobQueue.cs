using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class PayrollCountsJobQueue
    {
        private readonly SledzonaKolejka<PayrollCountsBatchJob> _queue = new("PayrollCounts");

        public async ValueTask QueueJobAsync(PayrollCountsBatchJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<PayrollCountsBatchJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
