using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class OfficeVatFlagsJobQueue
    {
        private readonly SledzonaKolejka<OfficeVatFlagsJob> _queue = new("OfficeVatFlags");

        public async ValueTask QueueJobAsync(OfficeVatFlagsJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<OfficeVatFlagsJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
