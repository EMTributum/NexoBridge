using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class InvoiceDeliveryJobQueue
    {
        private readonly SledzonaKolejka<InvoiceDeliveryJob> _queue = new("InvoiceDelivery");

        public async ValueTask QueueJobAsync(InvoiceDeliveryJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<InvoiceDeliveryJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
