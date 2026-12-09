using NexoBridge.Models;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace NexoBridge.Services
{
    public class InvoiceDeliveryJobQueue
    {
        private readonly Channel<InvoiceDeliveryJob> _queue;

        public InvoiceDeliveryJobQueue()
        {
            var options = new UnboundedChannelOptions { SingleReader = true };
            _queue = Channel.CreateUnbounded<InvoiceDeliveryJob>(options);
        }

        public async ValueTask QueueJobAsync(InvoiceDeliveryJob job)
        {
            await _queue.Writer.WriteAsync(job);
        }

        public async ValueTask<InvoiceDeliveryJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.Reader.ReadAsync(cancellationToken);
        }
    }
}
