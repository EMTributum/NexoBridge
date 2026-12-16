using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexoBridge.Infrastructure;
using NexoBridge.Models;
using NexoBridge.Services;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Workers
{
    /// <summary>
    /// Doręczenie faktur automatu (KSeF + mail) - każde zlecenie w osobnym procesie potomnym (InvoiceDeliveryProcess.cs:
    /// koordynator wysyłki e-Faktur w nexo działa tylko w pierwszej sesji procesu), pod tym samym SferaSessionGate co
    /// tworzenie faktur, więc naraz trwa najwyżej jedna sesja Sfery mostu.
    /// </summary>
    public class InvoiceDeliveryBackgroundWorker : BackgroundService
    {
        private readonly InvoiceDeliveryJobQueue _jobQueue;
        private readonly InvoiceDeliveryResultStore _resultStore;
        private readonly ILogger<InvoiceDeliveryBackgroundWorker> _workerLogger;
        private readonly InvoiceDeliveryProcessRunner _runner;

        public InvoiceDeliveryBackgroundWorker(
            InvoiceDeliveryJobQueue jobQueue,
            InvoiceDeliveryResultStore resultStore,
            ILoggerFactory loggerFactory)
        {
            _jobQueue = jobQueue;
            _resultStore = resultStore;
            _workerLogger = loggerFactory.CreateLogger<InvoiceDeliveryBackgroundWorker>();
            _runner = new InvoiceDeliveryProcessRunner(loggerFactory.CreateLogger<InvoiceDeliveryService>());
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _workerLogger.LogInformation("[INVOICE DELIVERY WORKER] Gotowy do pracy. Czekam na zlecenia doręczenia faktur...");

            while (!stoppingToken.IsCancellationRequested)
            {
                InvoiceDeliveryJob job = await _jobQueue.DequeueAsync(stoppingToken);
                _workerLogger.LogInformation("Doręczenie faktur {JobId}: baza {Database}, faktur {Count}, KSeF={Ksef}, mail={Mail}",
                    job.JobId, job.DatabaseName, job.InvoiceIds?.Count ?? 0, job.SendKsef, job.SendEmail);

                try
                {
                    _resultStore.UpdateProgress(job.JobId, 2, "Czekam na wolną sesję Sfery...");
                    using (await SferaSessionGate.AcquireAsync(stoppingToken))
                    {
                        InvoiceDeliveryReport report = await _runner.RunAsync(
                            job, (procent, wiadomosc) => _resultStore.UpdateProgress(job.JobId, procent, wiadomosc), stoppingToken);
                        _resultStore.Store(report);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _workerLogger.LogError(ex, "[INVOICE DELIVERY WORKER BŁĄD] Zlecenie {JobId}", job.JobId);
                    _resultStore.Store(new InvoiceDeliveryReport
                    {
                        JobId = job.JobId,
                        Status = "FAILED",
                        Message = ex.GetBaseException().Message,
                    });
                }
            }
        }
    }
}
