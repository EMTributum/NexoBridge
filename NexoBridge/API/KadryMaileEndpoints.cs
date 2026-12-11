using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NexoBridge.Models;
using NexoBridge.Services;
using Serilog;
using System;
using System.Linq;
using System.Threading;

namespace NexoBridge.API
{
    /// <summary>
    /// Maile kadr do klientów (ZUS i PIT od wypłat):
    ///   POST /api/kadry/maile/podglad - synchroniczny podgląd (tylko odczyt SQL, bez Sfery),
    ///   POST /api/kadry/maile/stan    - stan maili po id wiadomości (tylko odczyt SQL),
    ///   POST /api/jobs/kadry-maile    - zlecenie wysyłki (kolejka, zapis w bazie biura przez Sferę), GET /api/jobs/kadry-maile/{jobId} - wynik.
    /// </summary>
    public static class KadryMaileEndpoints
    {
        public static IEndpointRouteBuilder MapKadryMaileEndpoints(this IEndpointRouteBuilder app)
        {
            app.MapPost("/api/kadry/maile/podglad", async (KadryMaileRequest request, KadryMaileSqlService service, CancellationToken ct) =>
            {
                string error = KadryMaileLogic.ValidateRequest(request);
                if (error != null) return Results.BadRequest(error);
                try
                {
                    return Results.Ok(await service.PreviewAsync(request, ct));
                }
                catch (KzmConfigurationException ex)
                {
                    Log.Error("Podgląd maili kadr niemożliwy: {Message}", ex.Message);
                    return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                catch (InvalidOperationException ex)
                {
                    Log.Error("Podgląd maili kadr: {Message}", ex.Message);
                    return Results.Problem(ex.Message, statusCode: StatusCodes.Status500InternalServerError);
                }
                catch (OperationCanceledException)
                {
                    return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
                }
                catch (Microsoft.Data.SqlClient.SqlException ex)
                {
                    Log.Error(ex, "Błąd SQL podczas podglądu maili kadr (SQL {Number}).", ex.Number);
                    return Results.Problem($"Błąd SQL podczas podglądu maili kadr (SQL {ex.Number}).", statusCode: StatusCodes.Status500InternalServerError);
                }
            });

            app.MapPost("/api/kadry/maile/stan", async (KadryMaileStateRequest request, KadryMaileSqlService service, CancellationToken ct) =>
            {
                if (request?.MessageIds == null || request.MessageIds.Count == 0 || request.MessageIds.Count > KadryMaileSqlService.MaxMessageIds)
                    return Results.BadRequest($"Brak listy id wiadomości (messageIds) albo więcej niż {KadryMaileSqlService.MaxMessageIds} pozycji.");
                if (!KadryMaileSqlService.IsValidDatabaseName(request.OfficeDatabase))
                    return Results.BadRequest("Niepoprawna nazwa bazy biura (officeDatabase).");
                try
                {
                    return Results.Ok(new { items = await service.ReadStatesAsync(request.OfficeDatabase, request.MessageIds, ct) });
                }
                catch (KzmConfigurationException ex)
                {
                    Log.Error("Odczyt stanu maili kadr niemożliwy: {Message}", ex.Message);
                    return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                catch (OperationCanceledException)
                {
                    return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
                }
                catch (Microsoft.Data.SqlClient.SqlException ex)
                {
                    Log.Error(ex, "Błąd SQL podczas odczytu stanu maili kadr (SQL {Number}).", ex.Number);
                    return Results.Problem($"Błąd SQL podczas odczytu stanu maili kadr (SQL {ex.Number}).", statusCode: StatusCodes.Status500InternalServerError);
                }
            });

            var group = app.MapGroup("/api/jobs/kadry-maile");

            group.MapPost("", async (KadryMaileJob job, KadryMaileJobQueue queue, KadryMaileResultStore store) =>
            {
                string error = KadryMaileLogic.ValidateRequest(job);
                if (error == null && (string.IsNullOrWhiteSpace(job.Username) || string.IsNullOrWhiteSpace(job.Password)))
                    error = "Brak danych logowania do Nexo.";
                if (error != null)
                {
                    Log.Warning("Odrzucono zlecenie maili kadr: {Error}", error);
                    return Results.BadRequest(error);
                }

                // Id zawsze nadaje serwer - Id przysłane w zleceniu mogłoby nadpisać wynik cudzego zlecenia.
                job.JobId = Guid.NewGuid().ToString("N").Substring(0, 8);
                store.MarkPending(job.JobId);
                await queue.QueueJobAsync(job);
                Log.Information("Zlecenie maili kadr {JobId} dodane do kolejki (okres {Year}-{Month}, baz {Count})", job.JobId, job.PeriodYear, job.PeriodMonth, job.ClientDatabases.Count);
                return Results.Accepted(value: new { JobId = job.JobId, Message = "Zlecenie maili kadr dodane do kolejki." });
            });

            group.MapGet("/{jobId}", (string jobId, KadryMaileResultStore store) =>
            {
                if (store.TryGet(jobId, out var report)) return Results.Ok(report);
                if (store.IsPending(jobId))
                {
                    store.TryGetProgress(jobId, out int percent, out string message);
                    return Results.Accepted(value: new { JobId = jobId, Status = "RUNNING", Percent = percent, Message = message ?? "Zlecenie jest nadal przetwarzane." });
                }
                return Results.NotFound(new { JobId = jobId, Message = "Nie znaleziono zlecenia." });
            });

            return app;
        }
    }
}
