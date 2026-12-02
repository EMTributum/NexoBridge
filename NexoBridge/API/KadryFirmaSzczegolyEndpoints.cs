using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using NexoBridge.Models;
using NexoBridge.Services;
using Serilog;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace NexoBridge.API
{
    /// <summary>
    /// Synchroniczny (bez Sfery, bez kolejki) odczyt szczegółów kadrowych jednej firmy za miesiąc:
    ///   POST /api/kadry/szczegoly-firmy - {databaseName, periodYear, periodMonth, endingFrom, endingDays}.
    /// Tylko odczyt na koncie DB_READ_USER (ApplicationIntent=ReadOnly) - patrz KadryFirmaSzczegolySqlService.
    /// Błędy zwracają ciało {status:"ERROR", errorCode, message} z kodem HTTP 400/404/500/503.
    /// Do logów nie trafiają dane osobowe, tylko baza, liczby i czasy.
    /// </summary>
    public static class KadryFirmaSzczegolyEndpoints
    {
        private const int MinYear = 2000;
        private const int MaxYear = 2100;

        public static IEndpointRouteBuilder MapKadryFirmaSzczegolyEndpoints(this IEndpointRouteBuilder app)
        {
            app.MapPost("/api/kadry/szczegoly-firmy", async (
                KadryFirmaSzczegolyRequest request,
                KadryFirmaSzczegolySqlService service,
                CancellationToken cancellationToken) =>
            {
                if (request == null || !KadryFirmaSzczegolySqlService.IsValidDatabaseName(request.DatabaseName))
                {
                    return Error(StatusCodes.Status400BadRequest, "INVALID_DATABASE",
                        "Niepoprawna nazwa bazy (databaseName) - oczekiwano technicznej nazwy bazy nexo zaczynającej się od 'Nexo_'.");
                }

                if (request.PeriodYear < MinYear || request.PeriodYear > MaxYear || request.PeriodMonth < 1 || request.PeriodMonth > 12)
                {
                    return Error(StatusCodes.Status400BadRequest, "INVALID_PERIOD", "Niepoprawny rok/miesiąc okresu (periodYear / periodMonth).");
                }

                if (!TryParseDate(request.EndingFrom, out DateTime endingFrom))
                {
                    return Error(StatusCodes.Status400BadRequest, "INVALID_ENDING_FROM", "Niepoprawna data początku okna umów (endingFrom) - oczekiwano RRRR-MM-DD.");
                }

                int endingDays = request.EndingDays ?? KadryFirmaSzczegolySqlService.DefaultEndingDays;
                if (endingDays < 1 || endingDays > KadryFirmaSzczegolySqlService.MaxEndingDays)
                {
                    return Error(StatusCodes.Status400BadRequest, "INVALID_ENDING_DAYS",
                        $"Niepoprawna długość okna umów (endingDays) - oczekiwano 1-{KadryFirmaSzczegolySqlService.MaxEndingDays}.");
                }

                string context = $"baza: {request.DatabaseName.Trim()}, okres: {request.PeriodYear}-{request.PeriodMonth:00}";
                var watch = Stopwatch.StartNew();
                try
                {
                    var response = await service.ReadAsync(request.DatabaseName, request.PeriodYear, request.PeriodMonth, endingFrom, endingDays, cancellationToken);
                    Log.Information("Odczyt szczegółów firmy zakończony ({Context}): błędnych sekcji {Failed}, {ElapsedMs} ms",
                        context, response.SectionErrors.Count, watch.ElapsedMilliseconds);
                    return Results.Ok(response);
                }
                catch (KadryFirmaSzczegolyNotFoundException ex)
                {
                    Log.Warning("Odczyt szczegółów firmy: nie znaleziono ({Context}): {Message}", context, ex.Message);
                    return Error(StatusCodes.Status404NotFound, "DATABASE_NOT_FOUND", ex.Message);
                }
                catch (KadryFirmaSzczegolyConfigurationException ex)
                {
                    Log.Error("Odczyt szczegółów firmy niemożliwy: {Message}", ex.Message);
                    return Error(StatusCodes.Status503ServiceUnavailable, "CONFIGURATION", ex.Message);
                }
                catch (OperationCanceledException)
                {
                    Log.Warning("Odczyt szczegółów firmy anulowany przez klienta ({Context})", context);
                    return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
                }
                catch (SqlException ex)
                {
                    Log.Error(ex, "Błąd SQL podczas odczytu szczegółów firmy ({Context}, SQL {Number}).", context, ex.Number);
                    return Error(StatusCodes.Status500InternalServerError, "SQL_ERROR", $"Błąd SQL podczas odczytu szczegółów firmy (SQL {ex.Number}).");
                }
            });

            return app;
        }

        private static bool TryParseDate(string value, out DateTime date)
        {
            return DateTime.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)
                && date.Year >= MinYear && date.Year <= MaxYear;
        }

        private static IResult Error(int statusCode, string errorCode, string message)
        {
            return Results.Json(new KadryFirmaSzczegolyResponse { Status = "ERROR", ErrorCode = errorCode, Message = message }, statusCode: statusCode);
        }
    }
}
