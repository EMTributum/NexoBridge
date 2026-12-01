using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexoBridge.Models;
using NexoBridge.Services;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Workers
{
    public class BackfillWriteKsefBackgroundWorker : BackgroundService
    {
        private readonly BackfillWriteKsefJobQueue _jobQueue;
        private readonly BackfillWriteKsefResultStore _resultStore;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<BackfillWriteKsefBackgroundWorker> _workerLogger;

        public BackfillWriteKsefBackgroundWorker(
            BackfillWriteKsefJobQueue jobQueue,
            BackfillWriteKsefResultStore resultStore,
            ILoggerFactory loggerFactory)
        {
            _jobQueue = jobQueue;
            _resultStore = resultStore;
            _loggerFactory = loggerFactory;
            _workerLogger = loggerFactory.CreateLogger<BackfillWriteKsefBackgroundWorker>();
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _workerLogger.LogInformation("[BACKFILL KSEF WORKER] Gotowy do pracy. Czekam na zlecenia zapisu numerów KSeF.");
            var service = new BackfillService(_loggerFactory);

            while (!stoppingToken.IsCancellationRequested)
            {
                BackfillWriteKsefJob job = await _jobQueue.DequeueAsync(stoppingToken);
                _workerLogger.LogInformation("Rozpoczynam zapis numerów KSeF backfillu {JobId} (wiersze={Count})",
                    job.JobId, job.Rows.Count);

                try
                {
                    BackfillWriteKsefReport report = await service.WriteKsefAsync(
                        job,
                        (procent, wiadomosc) => _resultStore.UpdateProgress(job.JobId, procent, wiadomosc),
                        stoppingToken);

                    _resultStore.Store(report);
                    _workerLogger.LogInformation("[BACKFILL KSEF ZAKOŃCZONE] {JobId}: {Message}", job.JobId, report.Message);
                }
                catch (Exception ex)
                {
                    string message = ex.GetBaseException().Message;
                    _workerLogger.LogError(ex, "[BACKFILL KSEF WORKER BŁĄD] {JobId}: {Message}", job.JobId, message);
                    _resultStore.Store(new BackfillWriteKsefReport
                    {
                        JobId = job.JobId,
                        Status = "FAILED",
                        Message = message
                    });
                }
            }
        }
    }
}
