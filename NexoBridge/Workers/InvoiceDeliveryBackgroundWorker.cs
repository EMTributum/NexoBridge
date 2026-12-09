using InsERT.Mox.Product;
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
    /// Doręczenie faktur automatu (KSeF + mail) - w procesie, w sesji Subiektu, pod tym samym SferaSessionGate co
    /// tworzenie faktur. Sesja i cała praca idą na osobnym wątku STA: wydruk faktury do PDF (Stimulsoft/WPF) był
    /// sprawdzony w NexoBridgeKonsoli, która działa z [STAThread].
    /// </summary>
    public class InvoiceDeliveryBackgroundWorker : BackgroundService
    {
        private readonly InvoiceDeliveryJobQueue _jobQueue;
        private readonly InvoiceDeliveryResultStore _resultStore;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<InvoiceDeliveryBackgroundWorker> _workerLogger;

        public InvoiceDeliveryBackgroundWorker(
            InvoiceDeliveryJobQueue jobQueue,
            InvoiceDeliveryResultStore resultStore,
            ILoggerFactory loggerFactory)
        {
            _jobQueue = jobQueue;
            _resultStore = resultStore;
            _loggerFactory = loggerFactory;
            _workerLogger = _loggerFactory.CreateLogger<InvoiceDeliveryBackgroundWorker>();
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
                        InvoiceDeliveryReport report = await NaWatkuSta(() => Wykonaj(job, stoppingToken));
                        _resultStore.Store(report);
                    }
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

        private InvoiceDeliveryReport Wykonaj(InvoiceDeliveryJob job, CancellationToken token)
        {
            _resultStore.UpdateProgress(job.JobId, 3, "Budzenie Sfery...");
            using var silnik = new SferaEngine();
            silnik.Uruchom(job.Username, job.Password, job.DatabaseName, ProductId.Subiekt);
            var service = new InvoiceDeliveryService(silnik.Sfera, _loggerFactory.CreateLogger<InvoiceDeliveryService>());
            return service.Dorecz(job, (procent, wiadomosc) => _resultStore.UpdateProgress(job.JobId, procent, wiadomosc), token);
        }

        private static Task<T> NaWatkuSta<T>(Func<T> praca)
        {
            var wynik = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var watek = new Thread(() =>
            {
                try
                {
                    wynik.SetResult(praca());
                }
                catch (Exception ex)
                {
                    wynik.SetException(ex);
                }
            })
            {
                IsBackground = true,
                Name = "NexoBridge-InvoiceDelivery-STA",
            };
            watek.SetApartmentState(ApartmentState.STA);
            watek.Start();
            return wynik.Task;
        }
    }
}
