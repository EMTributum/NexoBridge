using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NexoBridge.Models;
using NexoBridge.Services;
using Serilog;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace NexoBridge.API
{
    /// <summary>
    /// Synchroniczny (bez Sfery, bez kolejki) odczyt stanu deklaracji klientów do "kontroli zamknięcia miesiąca":
    ///   POST /api/kzm/odczyt - {periodYear, periodMonth, clientDatabases: [{nip, databaseName}]}.
    /// Tylko odczyt na koncie DB_READ_USER (ApplicationIntent=ReadOnly) - patrz KzmSqlService. Nic nie jest zapisywane w Nexo.
    /// </summary>
    public static class KzmEndpoints
    {
        private const int MinYear = 2000;
        private const int MaxYear = 2100;

        public static IEndpointRouteBuilder MapKzmEndpoints(this IEndpointRouteBuilder app)
        {
            app.MapPost("/api/kzm/odczyt", async (
                KzmReadRequest request,
                KzmSqlService service,
                CancellationToken cancellationToken) =>
            {
                if (request == null || request.PeriodYear < MinYear || request.PeriodYear > MaxYear || request.PeriodMonth < 1 || request.PeriodMonth > 12)
                {
                    return Results.BadRequest("Niepoprawny rok/miesiąc okresu (periodYear / periodMonth).");
                }

                if (request.ClientDatabases == null || request.ClientDatabases.Count > KzmSqlService.MaxClientDatabases)
                {
                    return Results.BadRequest($"Brak listy baz klientów (clientDatabases) albo więcej niż {KzmSqlService.MaxClientDatabases} pozycji.");
                }

                // Duplikaty nazw baz (bez rozróżniania wielkości liter) odczytujemy raz.
                var databases = request.ClientDatabases
                    .GroupBy(c => c?.DatabaseName?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToList();

                string context = $"okres: {request.PeriodYear}-{request.PeriodMonth:00}, baz: {databases.Count}";
                var watch = Stopwatch.StartNew();
                try
                {
                    var response = await service.ReadAsync(request.PeriodYear, request.PeriodMonth, databases, cancellationToken);
                    Log.Information("Odczyt KZM zakończony ({Context}, nieudanych: {Failed}, {ElapsedMs} ms)",
                        context, response.Items.Count(i => i.Status == KzmStatus.Failed), watch.ElapsedMilliseconds);
                    return Results.Ok(response);
                }
                catch (KzmConfigurationException ex)
                {
                    Log.Error("Odczyt KZM niemożliwy: {Message}", ex.Message);
                    return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                catch (OperationCanceledException)
                {
                    Log.Warning("Odczyt KZM anulowany przez klienta ({Context})", context);
                    return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
                }
                catch (Microsoft.Data.SqlClient.SqlException ex)
                {
                    Log.Error(ex, "Błąd SQL podczas odczytu KZM ({Context}, SQL {Number}).", context, ex.Number);
                    return Results.Problem($"Błąd SQL podczas odczytu KZM (SQL {ex.Number}).", statusCode: StatusCodes.Status500InternalServerError);
                }
            });

            return app;
        }
    }
}
