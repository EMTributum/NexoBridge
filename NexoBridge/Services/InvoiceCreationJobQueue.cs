using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class InvoiceCreationJobQueue
    {
        private readonly SledzonaKolejka<InvoiceCreationJob> _queue = new("InvoiceCreation");

        public async ValueTask QueueJobAsync(InvoiceCreationJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<InvoiceCreationJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
