using NexoBridge.Models;
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace NexoBridge.Services
{
    /// <summary>Kolejka zleceń wysyłki maili kadr (jeden czytelnik - worker w sesji Sfery, jak InvoiceDelivery).</summary>
    public class KadryMaileJobQueue
    {
        private readonly Channel<KadryMaileJob> _queue = Channel.CreateUnbounded<KadryMaileJob>(new UnboundedChannelOptions { SingleReader = true });

        public async ValueTask QueueJobAsync(KadryMaileJob job) => await _queue.Writer.WriteAsync(job);

        public async ValueTask<KadryMaileJob> DequeueAsync(CancellationToken cancellationToken) => await _queue.Reader.ReadAsync(cancellationToken);
    }

    /// <summary>Wyniki zleceń wysyłki maili kadr (w pamięci, 24 h) i ich postęp.</summary>
    public class KadryMaileResultStore
    {
        private readonly ConcurrentDictionary<string, bool> _pending = new();
        private readonly ConcurrentDictionary<string, (int Percent, string Message)> _progress = new();
        private readonly WygasajaceRaporty<KadryMaileReport> _reports = new(TimeSpan.FromHours(24));

        public void MarkPending(string jobId) => _pending[jobId] = true;

        public void UpdateProgress(string jobId, int percent, string message) => _progress[jobId] = (percent, message);

        public void Store(KadryMaileReport report)
        {
            _reports.Store(report.JobId, report);
            _pending.TryRemove(report.JobId, out _);
            _progress.TryRemove(report.JobId, out _);
        }

        public bool TryGet(string jobId, out KadryMaileReport report) => _reports.TryGet(jobId, out report);

        public bool IsPending(string jobId) => _pending.ContainsKey(jobId);

        public bool TryGetProgress(string jobId, out int percent, out string message)
        {
            if (_progress.TryGetValue(jobId, out var value))
            {
                percent = value.Percent;
                message = value.Message;
                return true;
            }

            percent = 0;
            message = null;
            return false;
        }
    }
}
