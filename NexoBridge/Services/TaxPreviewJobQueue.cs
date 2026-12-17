using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public class TaxPreviewJobQueue
    {
        private readonly SledzonaKolejka<TaxPreviewBatchJob> _queue = new("TaxPreview");

        public async ValueTask QueueJobAsync(TaxPreviewBatchJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<TaxPreviewBatchJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
