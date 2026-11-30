using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexoBridge.Models;
using NexoBridge.Services;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Workers
{
    /// <summary>Worker naliczania list płac i rachunków (KadryListyPlacService). Jedno zlecenie naraz; praca dzieje się
    /// w procesie potomnym. Każde zlecenie kończy się zapisanym wynikiem (także przy awarii).</summary>
    public class KadryListyPlacBackgroundWorker : BackgroundService
    {
        private readonly KadryListyPlacJobQueue _jobQueue;
        private readonly KadryListyPlacResultStore _resultStore;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<KadryListyPlacBackgroundWorker> _workerLogger;

        public KadryListyPlacBackgroundWorker(KadryListyPlacJobQueue jobQueue, KadryListyPlacResultStore resultStore, ILoggerFactory loggerFactory)
        {
            _jobQueue = jobQueue;
            _resultStore = resultStore;
            _loggerFactory = loggerFactory;
            _workerLogger = loggerFactory.CreateLogger<KadryListyPlacBackgroundWorker>();
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _workerLogger.LogInformation("[LISTY PLAC WORKER] Gotowy do pracy. Czekam na zlecenia naliczania list płac...");

            while (!stoppingToken.IsCancellationRequested)
            {
                KadryListyPlacJob job = await _jobQueue.DequeueAsync(stoppingToken);
                _workerLogger.LogInformation("Rozpoczynam naliczanie list płac {JobId} (baza: {Database}, okres: {Year}-{Month:00})",
                    job.JobId, job.DatabaseName, job.PeriodYear, job.PeriodMonth);

                KadryListyPlacResult result;
                try
                {
                    var service = new KadryListyPlacService(_loggerFactory.CreateLogger<KadryListyPlacService>());
                    result = await service.NaliczAsync(job, stoppingToken);
                }
                catch (Exception ex)
                {
                    _workerLogger.LogError(ex, "[LISTY PLAC WORKER BŁĄD] Naliczanie {JobId} nie powiodło się.", job.JobId);
                    result = new KadryListyPlacResult
                    {
                        JobId = job.JobId,
                        Status = KadryListyPlacStatus.Failed,
                        ErrorCode = KadryListyPlacErrorCode.WorkerError,
                        Message = ex.GetBaseException().Message,
                    };
                }

                _resultStore.Store(result);
            }
        }
    }
}
