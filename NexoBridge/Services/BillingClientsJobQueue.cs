using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class BillingClientsJobQueue
    {
        private readonly SledzonaKolejka<BillingClientsJob> _queue = new("BillingClients");

        public async ValueTask QueueJobAsync(BillingClientsJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<BillingClientsJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
