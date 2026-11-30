using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NexoBridge.Models;
using NexoBridge.Services;
using Serilog;
using System;

namespace NexoBridge.API
{
    /// <summary>
    /// Zbiorcze naliczanie składek ZUS właścicieli i osób współpracujących jednej firmy za miesiąc (reguła nexo "Nalicz składki ZUS zbiorczo") - ZAPIS w bazie klienta:
    ///   POST /api/kadry/rozliczenia-wlascicielskie/nalicz           - {databaseName, username, password, periodYear, periodMonth} -> 202 {jobId}
    ///   GET  /api/kadry/rozliczenia-wlascicielskie/nalicz/{jobId}   - 200 wynik / 202 trwa / 404 nieznane zlecenie
    /// Wymaga skonfigurowanego NEXO_BRIDGE_API_KEY (bez niego 503) - endpoint zapisuje dane, a wynik zawiera nazwiska.
    /// Ta sama firma i ten sam miesiąc nie mają dwóch naliczań naraz (409). Status księgowy naliczeń nie jest zmieniany.
    /// </summary>
    public static class KadryRozliczeniaWlEndpoints
    {
        private const int MinYear = 2000;
        private const int MaxYear = 2100;

        public static IEndpointRouteBuilder MapKadryRozliczeniaWlEndpoints(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/api/kadry/rozliczenia-wlascicielskie/nalicz");

            group.MapPost("", async (KadryRozliczeniaWlJob job, KadryRozliczeniaWlJobQueue queue, KadryRozliczeniaWlResultStore resultStore) =>
            {
                IResult apiKeyError = RequireApiKey();
                if (apiKeyError != null)
                {
                    return apiKeyError;
                }

                if (job == null || !GratyfikantReadOnlyAccess.IsValidDatabaseName(job.DatabaseName))
                {
                    return Results.BadRequest("Niepoprawna nazwa bazy (databaseName) - oczekiwano technicznej nazwy bazy nexo zaczynającej się od 'Nexo_'.");
                }

                if (string.IsNullOrWhiteSpace(job.Username) || string.IsNullOrWhiteSpace(job.Password))
                {
                    Log.Warning("Odrzucono zlecenie naliczania składek ZUS właścicieli - brak danych logowania.");
                    return Results.BadRequest("Brak danych logowania.");
                }

                if (job.PeriodYear < MinYear || job.PeriodYear > MaxYear || job.PeriodMonth is < 1 or > 12)
                {
                    return Results.BadRequest("Niepoprawny rok/miesiąc okresu (periodYear / periodMonth).");
                }

                job.DatabaseName = job.DatabaseName.Trim();
                job.JobId = Guid.NewGuid().ToString("N"); // pełny GUID - identyfikator trafia do adresu odpytywania wyniku

                if (!resultStore.TryMarkPending(job.JobId, job.DatabaseName, job.PeriodYear, job.PeriodMonth))
                {
                    Log.Warning("Odrzucono zlecenie naliczania składek ZUS właścicieli - dla tej bazy i miesiąca trwa już naliczanie ({Database}, {Year}-{Month:00}).",
                        job.DatabaseName, job.PeriodYear, job.PeriodMonth);
                    return Results.Conflict(new { Message = "Dla tej firmy i miesiąca naliczanie już trwa." });
                }

                await queue.QueueJobAsync(job);
                Log.Information("Zlecenie naliczania składek ZUS właścicieli {JobId} dodane do kolejki (baza: {Database}, okres: {Year}-{Month:00})",
                    job.JobId, job.DatabaseName, job.PeriodYear, job.PeriodMonth);

                return Results.Accepted(value: new { JobId = job.JobId, Message = "Zlecenie naliczania składek ZUS właścicieli dodane do kolejki." });
            });

            group.MapGet("/{jobId}", (string jobId, KadryRozliczeniaWlResultStore resultStore) =>
            {
                IResult apiKeyError = RequireApiKey();
                if (apiKeyError != null)
                {
                    return apiKeyError;
                }

                if (resultStore.TryGet(jobId, out KadryRozliczeniaWlResult result))
                {
                    return Results.Ok(result);
                }

                if (resultStore.IsPending(jobId))
                {
                    return Results.Accepted(value: new { JobId = jobId, Message = "Zlecenie jest nadal przetwarzane." });
                }

                return Results.NotFound(new { JobId = jobId, Message = "Nie znaleziono zlecenia." });
            });

            return app;
        }

        private static IResult RequireApiKey()
        {
            if (KadryEzlaEndpoints.IsApiKeyConfigured(Environment.GetEnvironmentVariable(KadryEzlaEndpoints.ApiKeyVariable)))
            {
                return null;
            }

            Log.Error("Naliczanie składek ZUS właścicieli odrzucone: {Variable} nie jest ustawiony - endpoint zapisuje dane w Nexo, więc wymaga klucza API.", KadryEzlaEndpoints.ApiKeyVariable);
            return Results.Problem(
                "Naliczanie składek ZUS właścicieli jest wyłączone: w środowisku NexoBridge nie ustawiono klucza API (NEXO_BRIDGE_API_KEY).",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
