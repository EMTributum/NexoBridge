using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexoBridge.Models;
using NexoBridge.Services;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Workers
{
    /// <summary>Worker tworzenia deklaracji ZUS i zaliczki PIT (KadryDeklaracjeService). Jedno zlecenie naraz; praca dzieje się
    /// w procesie potomnym. Każde zlecenie kończy się zapisanym wynikiem (także przy awarii).</summary>
    public class KadryDeklaracjeBackgroundWorker : BackgroundService
    {
        private readonly KadryDeklaracjeJobQueue _jobQueue;
        private readonly KadryDeklaracjeResultStore _resultStore;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<KadryDeklaracjeBackgroundWorker> _workerLogger;

        public KadryDeklaracjeBackgroundWorker(KadryDeklaracjeJobQueue jobQueue, KadryDeklaracjeResultStore resultStore, ILoggerFactory loggerFactory)
        {
            _jobQueue = jobQueue;
            _resultStore = resultStore;
            _loggerFactory = loggerFactory;
            _workerLogger = loggerFactory.CreateLogger<KadryDeklaracjeBackgroundWorker>();
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _workerLogger.LogInformation("[DEKLARACJE WORKER] Gotowy do pracy. Czekam na zlecenia tworzenia deklaracji ZUS i zaliczki PIT...");

            while (!stoppingToken.IsCancellationRequested)
            {
                KadryDeklaracjeJob job = await _jobQueue.DequeueAsync(stoppingToken);
                _workerLogger.LogInformation("Rozpoczynam tworzenie deklaracji ZUS i zaliczki PIT {JobId} (baza: {Database}, okres: {Year}-{Month:00})",
                    job.JobId, job.DatabaseName, job.PeriodYear, job.PeriodMonth);

                KadryDeklaracjeResult result;
                try
                {
                    var service = new KadryDeklaracjeService(_loggerFactory.CreateLogger<KadryDeklaracjeService>());
                    result = await service.UtworzAsync(job, stoppingToken);
                }
                catch (Exception ex)
                {
                    _workerLogger.LogError(ex, "[DEKLARACJE WORKER BŁĄD] Tworzenie deklaracji {JobId} nie powiodło się.", job.JobId);
                    result = new KadryDeklaracjeResult
                    {
                        JobId = job.JobId,
                        Status = KadryDeklaracjeStatus.Failed,
                        ErrorCode = KadryDeklaracjeErrorCode.WorkerError,
                        Message = ex.GetBaseException().Message,
                    };
                }

                _resultStore.Store(result);
            }
        }
    }
}
