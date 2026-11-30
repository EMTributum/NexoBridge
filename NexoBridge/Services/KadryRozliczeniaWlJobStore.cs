using NexoBridge.Models;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace NexoBridge.Services
{
    /// <summary>Kolejka zleceń zbiorczego naliczania składek ZUS właścicieli (jedno zlecenie naraz - naliczanie zapisuje w bazie klienta).</summary>
    public class KadryRozliczeniaWlJobQueue
    {
        private readonly Channel<KadryRozliczeniaWlJob> _queue = Channel.CreateUnbounded<KadryRozliczeniaWlJob>(new UnboundedChannelOptions { SingleReader = true });

        public async ValueTask QueueJobAsync(KadryRozliczeniaWlJob job) => await _queue.Writer.WriteAsync(job);

        public async ValueTask<KadryRozliczeniaWlJob> DequeueAsync(CancellationToken cancellationToken) => await _queue.Reader.ReadAsync(cancellationToken);
    }

    /// <summary>Wyniki zleceń w pamięci (usuwane po <see cref="ResultTtl"/>, bo zawierają nazwiska) + pilnowanie, że ta sama
    /// firma i ten sam miesiąc nie mają dwóch naliczań naraz.</summary>
    public class KadryRozliczeniaWlResultStore
    {
        public static readonly TimeSpan ResultTtl = TimeSpan.FromHours(6);

        private readonly object _lock = new object();
        private readonly Func<DateTimeOffset> _clock;
        private readonly ConcurrentDictionary<string, string> _pendingJobs = new ConcurrentDictionary<string, string>();
        private readonly ConcurrentDictionary<string, (KadryRozliczeniaWlResult Result, DateTimeOffset StoredAt)> _results
            = new ConcurrentDictionary<string, (KadryRozliczeniaWlResult, DateTimeOffset)>();

        public KadryRozliczeniaWlResultStore() : this(() => DateTimeOffset.UtcNow) { }

        internal KadryRozliczeniaWlResultStore(Func<DateTimeOffset> clock)
        {
            _clock = clock;
        }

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

        public void Store(KadryRozliczeniaWlResult result)
        {
            PurgeExpired();
            _results[result.JobId] = (result, _clock());
            _pendingJobs.TryRemove(result.JobId, out _);
        }

        public bool TryGet(string jobId, out KadryRozliczeniaWlResult result)
        {
            PurgeExpired();
            if (_results.TryGetValue(jobId, out var entry))
            {
                result = entry.Result;
                return true;
            }

            result = null;
            return false;
        }

        public bool IsPending(string jobId) => _pendingJobs.ContainsKey(jobId);

        private void PurgeExpired()
        {
            DateTimeOffset cutoff = _clock() - ResultTtl;
            foreach (var pair in _results)
            {
                if (pair.Value.StoredAt <= cutoff)
                {
                    _results.TryRemove(pair.Key, out _);
                }
            }
        }
    }
}
