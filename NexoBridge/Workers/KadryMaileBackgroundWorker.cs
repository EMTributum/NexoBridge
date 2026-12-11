using InsERT.Mox.Product;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexoBridge.Infrastructure;
using NexoBridge.Models;
using NexoBridge.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Workers
{
    /// <summary>
    /// Wysyłka maili kadr (ZUS i PIT od wypłat): składanie maili z SQL (jak podgląd), potem zapis i zaplanowanie w bazie biura przez Sferę
    /// (sesja Subiektu pod SferaSessionGate, osobny wątek STA - jak InvoiceDeliveryBackgroundWorker). Maile po kolei, błąd jednego nie zatrzymuje reszty.
    /// </summary>
    public class KadryMaileBackgroundWorker : BackgroundService
    {
        private readonly KadryMaileJobQueue _queue;
        private readonly KadryMaileResultStore _store;
        private readonly KadryMaileSqlService _sql;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<KadryMaileBackgroundWorker> _logger;

        public KadryMaileBackgroundWorker(KadryMaileJobQueue queue, KadryMaileResultStore store, KadryMaileSqlService sql, ILoggerFactory loggerFactory)
        {
            _queue = queue;
            _store = store;
            _sql = sql;
            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<KadryMaileBackgroundWorker>();
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("[KADRY MAILE WORKER] Gotowy do pracy. Czekam na zlecenia wysyłki maili kadr...");
            while (!stoppingToken.IsCancellationRequested)
            {
                KadryMaileJob job = await _queue.DequeueAsync(stoppingToken);
                _logger.LogInformation("Maile kadr {JobId}: okres {Year}-{Month}, baz klientów {Count}", job.JobId, job.PeriodYear, job.PeriodMonth, job.ClientDatabases?.Count ?? 0);
                try
                {
                    _store.UpdateProgress(job.JobId, 2, "Składanie maili...");
                    List<KadryMaileClientDrafts> composed = await _sql.ComposeAsync(job, stoppingToken);
                    KadryMaileLogic.RemoveSkipped(composed, job.SkipMails);
                    bool anyToCreate = composed.Any(c => c.Drafts.Any(d => d.Preview.ExistingMessageId == null && !string.IsNullOrWhiteSpace(d.Preview.Recipient)));
                    KadryMaileReport report;
                    if (!anyToCreate)
                    {
                        // Nic do zapisania w Nexo: sesja Sfery niepotrzebna (np. wszystkie maile już istnieją).
                        report = Collect(job, composed, null, stoppingToken);
                    }
                    else
                    {
                        _store.UpdateProgress(job.JobId, 5, "Czekam na wolną sesję Sfery...");
                        using (await SferaSessionGate.AcquireAsync(stoppingToken))
                        {
                            report = await OnStaThread(() => WithSession(job, composed, stoppingToken));
                        }
                    }
                    _store.Store(report);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[KADRY MAILE WORKER BŁĄD] Zlecenie {JobId}", job.JobId);
                    _store.Store(new KadryMaileReport { JobId = job.JobId, Status = "FAILED", Message = "Zlecenie nie powiodło się – szczegóły w logu mostu." });
                }
            }
        }

        private KadryMaileReport WithSession(KadryMaileJob job, List<KadryMaileClientDrafts> composed, CancellationToken token)
        {
            _store.UpdateProgress(job.JobId, 8, "Budzenie Sfery...");
            using var engine = new SferaEngine();
            engine.Uruchom(job.Username, job.Password, job.OfficeDatabase, ProductId.Subiekt);
            return Collect(job, composed, new KadryMaileSendService(engine.Sfera, _loggerFactory.CreateLogger<KadryMaileSendService>()), token);
        }

        private KadryMaileReport Collect(KadryMaileJob job, List<KadryMaileClientDrafts> composed, KadryMaileSendService sender, CancellationToken token)
        {
            var report = new KadryMaileReport { JobId = job.JobId };
            int total = Math.Max(composed.Sum(c => c.Drafts.Count), 1), done = 0;
            foreach (KadryMaileClientDrafts client in composed)
            {
                if (client.Preview.Status != KadryObecnoscStatus.Ok)
                {
                    report.Items.Add(new KadryMailResult { Nip = client.Preview.Nip, Error = client.Preview.Error ?? "Nie udało się złożyć maili." });
                    continue;
                }

                foreach (KadryMailDraft draft in client.Drafts)
                {
                    token.ThrowIfCancellationRequested();
                    _store.UpdateProgress(job.JobId, 10 + 85 * done++ / total, $"Mail {done}/{total}...");
                    report.Items.Add(sender != null
                        ? sender.Send(client.Preview.Nip, draft, job.MailAccountAddress, token)
                        : KadryMaileLogic.ExistingOnly(client.Preview.Nip, draft.Preview));
                }
            }

            report.Message = KadryMaileLogic.Summary(report.Items);
            _store.UpdateProgress(job.JobId, 100, report.Message);
            return report;
        }

        private static Task<T> OnStaThread<T>(Func<T> work)
        {
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { result.SetResult(work()); }
                catch (Exception ex) { result.SetException(ex); }
            })
            { IsBackground = true, Name = "NexoBridge-KadryMaile-STA" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return result.Task;
        }
    }
}
