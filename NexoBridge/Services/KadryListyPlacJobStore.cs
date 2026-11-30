using NexoBridge.Models;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace NexoBridge.Services
{
    /// <summary>Kolejka zleceń naliczania list płac (jedno zlecenie naraz - naliczanie zapisuje w bazie klienta).</summary>
    public class KadryListyPlacJobQueue
    {
        private readonly Channel<KadryListyPlacJob> _queue = Channel.CreateUnbounded<KadryListyPlacJob>(new UnboundedChannelOptions { SingleReader = true });

        public async ValueTask QueueJobAsync(KadryListyPlacJob job) => await _queue.Writer.WriteAsync(job);

        public async ValueTask<KadryListyPlacJob> DequeueAsync(CancellationToken cancellationToken) => await _queue.Reader.ReadAsync(cancellationToken);
    }

    /// <summary>Wyniki zleceń w pamięci + pilnowanie, że ta sama firma i ten sam miesiąc nie mają dwóch naliczań naraz.</summary>
    public class KadryListyPlacResultStore
    {
        private readonly object _lock = new object();
        private readonly ConcurrentDictionary<string, string> _pendingJobs = new ConcurrentDictionary<string, string>();
        private readonly ConcurrentDictionary<string, KadryListyPlacResult> _results = new ConcurrentDictionary<string, KadryListyPlacResult>();

        public static string KeyOf(string databaseName, int year, int month)
            => $"{databaseName?.Trim().ToUpperInvariant()}|{year:0000}-{month:00}";

        /// <summary>false = dla tej bazy i miesiąca naliczanie już czeka lub trwa.</summary>
        public bool TryMarkPending(string jobId, string databaseName, int year, int month)
        {
            string key = KeyOf(databaseName, year, month);
            lock (_lock)
            {
                if (_pendingJobs.Values.Contains(key))
                {
                    return false;
                }

                _pendingJobs[jobId] = key;
                return true;
            }
        }

        public void Store(KadryListyPlacResult result)
        {
            _results[result.JobId] = result;
            _pendingJobs.TryRemove(result.JobId, out _);
        }

        public bool TryGet(string jobId, out KadryListyPlacResult result) => _results.TryGetValue(jobId, out result);

        public bool IsPending(string jobId) => _pendingJobs.ContainsKey(jobId);
    }
}
