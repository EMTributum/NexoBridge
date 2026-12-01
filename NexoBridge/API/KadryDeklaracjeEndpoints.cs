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
    /// Tworzenie deklaracji rozliczeniowej ZUS i zaliczki od wypłat jednej firmy za miesiąc (krok 3 tablicy kadr) - ZAPIS w bazie klienta:
    ///   POST /api/kadry/deklaracje/utworz           - {databaseName, username, password, periodYear, periodMonth} -> 202 {jobId}
    ///   GET  /api/kadry/deklaracje/utworz/{jobId}   - 200 wynik / 202 trwa / 404 nieznane zlecenie
    /// Wymaga skonfigurowanego NEXO_BRIDGE_API_KEY (bez niego 503) - endpoint zapisuje dane, a wynik zawiera nazwiska.
    /// Ta sama firma i ten sam miesiąc nie mają dwóch zleceń naraz (409).
    /// </summary>
    public static class KadryDeklaracjeEndpoints
    {
        private const int MinYear = 2000;
        private const int MaxYear = 2100;

        public static IEndpointRouteBuilder MapKadryDeklaracjeEndpoints(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/api/kadry/deklaracje/utworz");

            group.MapPost("", async (KadryDeklaracjeJob job, KadryDeklaracjeJobQueue queue, KadryDeklaracjeResultStore resultStore) =>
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
                    Log.Warning("Odrzucono zlecenie tworzenia deklaracji ZUS i zaliczki PIT - brak danych logowania.");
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
                    Log.Warning("Odrzucono zlecenie tworzenia deklaracji ZUS i zaliczki PIT - dla tej bazy i miesiąca trwa już tworzenie deklaracji ({Database}, {Year}-{Month:00}).",
                        job.DatabaseName, job.PeriodYear, job.PeriodMonth);
                    return Results.Conflict(new { Message = "Dla tej firmy i miesiąca tworzenie deklaracji już trwa." });
                }

                await queue.QueueJobAsync(job);
                Log.Information("Zlecenie tworzenia deklaracji ZUS i zaliczki PIT {JobId} dodane do kolejki (baza: {Database}, okres: {Year}-{Month:00})",
                    job.JobId, job.DatabaseName, job.PeriodYear, job.PeriodMonth);

                return Results.Accepted(value: new { JobId = job.JobId, Message = "Zlecenie tworzenia deklaracji ZUS i zaliczki PIT dodane do kolejki." });
            });

            group.MapGet("/{jobId}", (string jobId, KadryDeklaracjeResultStore resultStore) =>
            {
                IResult apiKeyError = RequireApiKey();
                if (apiKeyError != null)
                {
                    return apiKeyError;
                }

                if (resultStore.TryGet(jobId, out KadryDeklaracjeResult result))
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

            Log.Error("Tworzenie deklaracji ZUS i zaliczki PIT odrzucone: {Variable} nie jest ustawiony - endpoint zapisuje dane w Nexo, więc wymaga klucza API.", KadryEzlaEndpoints.ApiKeyVariable);
            return Results.Problem(
                "Tworzenie deklaracji ZUS i zaliczki PIT jest wyłączone: w środowisku NexoBridge nie ustawiono klucza API (NEXO_BRIDGE_API_KEY).",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
