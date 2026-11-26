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
using System.Threading.Tasks;

namespace NexoBridge.API
{
    /// <summary>
    /// Synchroniczne (bez Sfery, bez kolejki) odczyty sprawozdań finansowych (bilans, RZiS) z baz Nexo/Rewizor:
    ///   POST /api/sprawozdania/przeglad  - które z podanych baz mają sprawozdania za rok (+ para domyślna, odmiany),
    ///   POST /api/sprawozdania/lista     - wszystkie wyliczone bilanse i RZiS jednej bazy za rok,
    ///   POST /api/sprawozdania/szczegoly - kwoty wybranej pary, obroty konta 010, dane firmy i zasady rachunkowości.
    /// Tylko odczyt na koncie DB_READ_USER (ApplicationIntent=ReadOnly) - patrz SprawozdaniaSqlService.
    /// Do logów nie trafiają kwoty ani treści zasad rachunkowości, tylko baza, id, liczby i czasy.
    /// </summary>
    public static class SprawozdaniaEndpoints
    {
        private const int MinYear = 2000;
        private const int MaxYear = 2100;

        public static IEndpointRouteBuilder MapSprawozdaniaEndpoints(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/api/sprawozdania");

            group.MapPost("/przeglad", async (
                SprawozdaniaPrzegladRequest request,
                SprawozdaniaSqlService service,
                CancellationToken cancellationToken) =>
            {
                if (request == null || !IsValidYear(request.Rok))
                {
                    return Results.BadRequest("Niepoprawny rok (rok) - oczekiwano liczby z zakresu 2000-2100.");
                }

                if (request.Bazy == null || request.Bazy.Count > SprawozdaniaSqlService.MaxBazy)
                {
                    return Results.BadRequest($"Brak listy baz (bazy) albo więcej niż {SprawozdaniaSqlService.MaxBazy} pozycji.");
                }

                return await ExecuteAsync("przeglądu sprawozdań", $"rok: {request.Rok}, baz: {request.Bazy.Count}", async () =>
                    await service.PrzegladAsync(request.Rok, request.Bazy, cancellationToken));
            });

            group.MapPost("/lista", async (
                SprawozdaniaListaRequest request,
                SprawozdaniaSqlService service,
                CancellationToken cancellationToken) =>
            {
                string invalid = ValidateDatabaseAndYear(request?.Baza, request?.Rok ?? 0);
                if (invalid != null) return Results.BadRequest(invalid);

                return await ExecuteAsync("listy sprawozdań", $"baza: {request.Baza.Trim()}, rok: {request.Rok}", async () =>
                    await service.ListaAsync(request.Baza, request.Rok, cancellationToken));
            });

            group.MapPost("/szczegoly", async (
                SprawozdaniaSzczegolyRequest request,
                SprawozdaniaSqlService service,
                CancellationToken cancellationToken) =>
            {
                string invalid = ValidateDatabaseAndYear(request?.Baza, request?.Rok ?? 0);
                if (invalid != null) return Results.BadRequest(invalid);

                if (request.BilansId <= 0 || request.RzisId <= 0)
                {
                    return Results.BadRequest("Niepoprawne id sprawozdań (bilans_id / rzis_id).");
                }

                return await ExecuteAsync("szczegółów sprawozdań",
                    $"baza: {request.Baza.Trim()}, rok: {request.Rok}, bilans: {request.BilansId}, rzis: {request.RzisId}", async () =>
                    await service.SzczegolyAsync(request.Baza, request.Rok, request.BilansId, request.RzisId, cancellationToken));
            });

            return app;
        }

        private static bool IsValidYear(int year) => year >= MinYear && year <= MaxYear;

        private static string ValidateDatabaseAndYear(string baza, int rok)
        {
            if (!SprawozdaniaSqlService.IsValidDatabaseName(baza))
            {
                return "Niepoprawna nazwa bazy (baza) - oczekiwano technicznej nazwy bazy nexo zaczynającej się od 'Nexo_'.";
            }
            return IsValidYear(rok) ? null : "Niepoprawny rok (rok) - oczekiwano liczby z zakresu 2000-2100.";
        }

        private static async Task<IResult> ExecuteAsync<T>(string what, string context, Func<Task<T>> read)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                var response = await read();
                Log.Information("Odczyt {What} zakończony ({Context}, {ElapsedMs} ms)", what, context, watch.ElapsedMilliseconds);
                return Results.Ok(response);
            }
            catch (SprawozdaniaValidationException ex)
            {
                Log.Warning("Odczyt {What}: niepoprawne żądanie ({Context}): {Message}", what, context, ex.Message);
                return Results.BadRequest(ex.Message);
            }
            catch (SprawozdaniaNotFoundException ex)
            {
                Log.Warning("Odczyt {What}: nie znaleziono ({Context}): {Message}", what, context, ex.Message);
                return Results.NotFound(new { Message = ex.Message });
            }
            catch (SprawozdaniaConfigurationException ex)
            {
                Log.Error("Odczyt {What} niemożliwy: {Message}", what, ex.Message);
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (OperationCanceledException)
            {
                Log.Warning("Odczyt {What} anulowany przez klienta ({Context})", what, context);
                return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
            }
            catch (SqlException ex)
            {
                Log.Error(ex, "Błąd SQL podczas odczytu {What} ({Context}, SQL {Number}).", what, context, ex.Number);
                return Results.Problem($"Błąd SQL podczas odczytu {what} (SQL {ex.Number}).", statusCode: StatusCodes.Status500InternalServerError);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Nieoczekiwany błąd podczas odczytu {What} ({Context}).", what, context);
                return Results.Problem($"Nie udało się wykonać odczytu {what} (szczegóły w logu serwera).", statusCode: StatusCodes.Status500InternalServerError);
            }
        }
    }
}
