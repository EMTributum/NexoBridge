using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using NexoBridge.Models;
using NexoBridge.Services;
using Serilog;
using System;
using System.Diagnostics;
using System.Threading;

namespace NexoBridge.API
{
    /// <summary>
    /// Pobranie zwolnień lekarskich e-ZLA z ZUS dla jednej bazy Gratyfikanta (TYLKO PODGLĄD, bez Sfery, nic nie jest tworzone w Gratyfikancie):
    ///   POST /api/kadry/ezla/pobierz - {databaseName, dateFrom?, skipLoginHashes?}.
    /// Baza klienta tylko do odczytu (DB_READ_USER). To jest jedna próba logowania do ZUS na wywołanie - wołający (klasyfikator)
    /// iteruje po firmach i pilnuje, żeby nie próbować kolejnych firm z tym samym loginem po błędzie logowania (patrz loginHash).
    /// Wymaga skonfigurowanego NEXO_BRIDGE_API_KEY (bez niego 503) - odpowiedź zawiera PESEL-e.
    /// Do logów nie trafiają dane osobowe ani dane logowania.
    /// </summary>
    public static class KadryEzlaEndpoints
    {
        public const string ApiKeyVariable = "NEXO_BRIDGE_API_KEY";

        /// <summary>Endpoint zwraca pełne PESEL-e, więc - w odróżnieniu od innych endpointów mostu - działa wyłącznie wtedy,
        /// gdy klucz API jest skonfigurowany (wtedy middleware w Program.cs wymaga go w nagłówku X-Nexo-Bridge-Api-Key).</summary>
        public static bool IsApiKeyConfigured(string value) => !string.IsNullOrWhiteSpace(value);

        public static IEndpointRouteBuilder MapKadryEzlaEndpoints(this IEndpointRouteBuilder app)
        {
            app.MapPost("/api/kadry/ezla/pobierz", async (
                KadryEzlaPobierzRequest request,
                KadryEzlaService service,
                CancellationToken cancellationToken) =>
            {
                if (!IsApiKeyConfigured(Environment.GetEnvironmentVariable(ApiKeyVariable)))
                {
                    Log.Error("Pobranie e-ZLA odrzucone: {Variable} nie jest ustawiony - endpoint zwraca dane osobowe (PESEL), więc wymaga klucza API.", ApiKeyVariable);
                    return Results.Problem(
                        "Pobieranie e-ZLA jest wyłączone: w środowisku NexoBridge nie ustawiono klucza API (NEXO_BRIDGE_API_KEY).",
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                if (request == null || !KadryEzlaService.IsValidDatabaseName(request.DatabaseName))
                {
                    return Results.BadRequest("Niepoprawna nazwa bazy (databaseName) - oczekiwano technicznej nazwy bazy nexo zaczynającej się od 'Nexo_'.");
                }

                DateTime? dateFrom = null;
                if (!string.IsNullOrWhiteSpace(request.DateFrom))
                {
                    if (!KadryEzlaMapper.TryParseDate(request.DateFrom, out DateTime parsed))
                    {
                        return Results.BadRequest("Niepoprawna data (dateFrom) - oczekiwano formatu RRRR-MM-DD.");
                    }
                    dateFrom = parsed;
                }

                if (request.SkipLoginHashes != null && request.SkipLoginHashes.Count > 500)
                {
                    return Results.BadRequest("Za dużo pozycji w skipLoginHashes.");
                }

                string context = $"baza: {request.DatabaseName.Trim()}";
                var watch = Stopwatch.StartNew();
                try
                {
                    var response = await service.PobierzAsync(request.DatabaseName, dateFrom, request.SkipLoginHashes, cancellationToken);
                    return Results.Ok(response);
                }
                catch (KadryEzlaNotFoundException ex)
                {
                    Log.Warning("Pobranie e-ZLA: nie znaleziono ({Context}): {Message}", context, ex.Message);
                    return Results.NotFound(new { Message = ex.Message });
                }
                catch (KadryEzlaConfigurationException ex)
                {
                    Log.Error("Pobranie e-ZLA niemożliwe: {Message}", ex.Message);
                    return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                catch (OperationCanceledException)
                {
                    Log.Warning("Pobranie e-ZLA anulowane przez klienta ({Context})", context);
                    return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
                }
                catch (SqlException ex)
                {
                    Log.Error(ex, "Błąd SQL podczas pobierania e-ZLA ({Context}, SQL {Number}, {ElapsedMs} ms).", context, ex.Number, watch.ElapsedMilliseconds);
                    return Results.Problem($"Błąd SQL podczas odczytu danych e-ZLA (SQL {ex.Number}).", statusCode: StatusCodes.Status500InternalServerError);
                }
            });

            return app;
        }
    }
}
