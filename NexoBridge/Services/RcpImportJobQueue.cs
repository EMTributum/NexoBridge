using NexoBridge.Models;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.Infrastructure;

namespace NexoBridge.Services
{
    public sealed class RcpImportJobQueue
    {
        private readonly SledzonaKolejka<RcpImportJob> _queue = new("RcpImport");

        public async ValueTask QueueJobAsync(RcpImportJob job)
        {
            await _queue.DodajAsync(job);
        }

        public async ValueTask<RcpImportJob> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.PobierzAsync(cancellationToken);
        }
    }
}
