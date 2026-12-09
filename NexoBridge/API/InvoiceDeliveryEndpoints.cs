using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NexoBridge.Models;
using NexoBridge.Services;
using Serilog;
using System;
using System.Linq;

namespace NexoBridge.API
{
    /// <summary>/api/jobs/invoice-delivery - KSeF + mail dla faktur automatu rozliczeń (InvoiceDeliveryService).</summary>
    public static class InvoiceDeliveryEndpoints
    {
        public static IEndpointRouteBuilder MapInvoiceDeliveryEndpoints(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/api/jobs/invoice-delivery");

            group.MapPost("", async (
                InvoiceDeliveryJob job,
                InvoiceDeliveryJobQueue queue,
                InvoiceDeliveryResultStore resultStore) =>
            {
                if (string.IsNullOrWhiteSpace(job.Username) ||
                    string.IsNullOrWhiteSpace(job.Password) ||
                    string.IsNullOrWhiteSpace(job.DatabaseName) ||
                    job.InvoiceIds == null ||
                    job.InvoiceIds.Count == 0 ||
                    job.InvoiceIds.Any(id => id <= 0) ||
                    string.IsNullOrWhiteSpace(job.MailAccountAddress) ||
                    string.IsNullOrWhiteSpace(job.RequiredIssuer))
                {
                    Log.Warning("Odrzucono zlecenie doręczenia faktur - brak danych logowania, bazy, konta pocztowego albo Id faktur.");
                    return Results.BadRequest("Brak danych logowania, bazy, konta pocztowego, wystawcy albo Id faktur.");
                }

                // Id zawsze nadaje serwer - Id przysłane w zleceniu mogłoby nadpisać wynik cudzego zlecenia.
                job.JobId = Guid.NewGuid().ToString("N").Substring(0, 8);
                resultStore.MarkPending(job.JobId);
                await queue.QueueJobAsync(job);

                Log.Information("Zlecenie doręczenia faktur {JobId} dodane do kolejki (faktur={Count}, KSeF={Ksef}, mail={Mail})",
                    job.JobId, job.InvoiceIds.Count, job.SendKsef, job.SendEmail);

                return Results.Accepted(value: new { JobId = job.JobId, Message = "Zlecenie doręczenia faktur dodane do kolejki." });
            });

            group.MapGet("/{jobId}", (string jobId, InvoiceDeliveryResultStore resultStore) =>
            {
                if (resultStore.TryGet(jobId, out var report))
                {
                    return Results.Ok(report);
                }

                if (resultStore.IsPending(jobId))
                {
                    resultStore.TryGetProgress(jobId, out int percent, out string message);
                    return Results.Accepted(value: new
                    {
                        JobId = jobId,
                        Status = "RUNNING",
                        Percent = percent,
                        Message = message ?? "Zlecenie jest nadal przetwarzane."
                    });
                }

                return Results.NotFound(new { JobId = jobId, Message = "Nie znaleziono zlecenia." });
            });

            return app;
        }
    }
}
