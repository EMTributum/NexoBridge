using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexoBridge.Models;
using NexoBridge.Services;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Workers
{
    /// <summary>Worker zbiorczego naliczania składek ZUS właścicieli (KadryRozliczeniaWlService). Jedno zlecenie naraz; praca dzieje się
    /// w procesie potomnym. Każde zlecenie kończy się zapisanym wynikiem (także przy awarii).</summary>
    public class KadryRozliczeniaWlBackgroundWorker : BackgroundService
    {
        private readonly KadryRozliczeniaWlJobQueue _jobQueue;
        private readonly KadryRozliczeniaWlResultStore _resultStore;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<KadryRozliczeniaWlBackgroundWorker> _workerLogger;

        public KadryRozliczeniaWlBackgroundWorker(KadryRozliczeniaWlJobQueue jobQueue, KadryRozliczeniaWlResultStore resultStore, ILoggerFactory loggerFactory)
        {
            _jobQueue = jobQueue;
            _resultStore = resultStore;
            _loggerFactory = loggerFactory;
            _workerLogger = loggerFactory.CreateLogger<KadryRozliczeniaWlBackgroundWorker>();
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _workerLogger.LogInformation("[ROZLICZENIA WL WORKER] Gotowy do pracy. Czekam na zlecenia naliczania składek ZUS właścicieli...");

            while (!stoppingToken.IsCancellationRequested)
            {
                KadryRozliczeniaWlJob job = await _jobQueue.DequeueAsync(stoppingToken);
                _workerLogger.LogInformation("Rozpoczynam naliczanie składek ZUS właścicieli {JobId} (baza: {Database}, okres: {Year}-{Month:00})",
                    job.JobId, job.DatabaseName, job.PeriodYear, job.PeriodMonth);

                KadryRozliczeniaWlResult result;
                try
                {
                    var service = new KadryRozliczeniaWlService(_loggerFactory.CreateLogger<KadryRozliczeniaWlService>());
                    result = await service.NaliczAsync(job, stoppingToken);
                }
                catch (Exception ex)
                {
                    _workerLogger.LogError(ex, "[ROZLICZENIA WL WORKER BŁĄD] Naliczanie {JobId} nie powiodło się.", job.JobId);
                    result = new KadryRozliczeniaWlResult
                    {
                        JobId = job.JobId,
                        Status = KadryRozliczeniaWlStatus.Failed,
                        ErrorCode = KadryRozliczeniaWlErrorCode.WorkerError,
                        Message = ex.GetBaseException().Message,
                    };
                }

                _resultStore.Store(result);
            }
        }
    }
}
