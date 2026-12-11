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
    /// Synchroniczny (bez Sfery, bez kolejki) odczyt "czy kadry mają pracę w firmach" na potrzeby listy firm tablicy kadr:
    ///   POST /api/kadry/obecnosc/odczyt - {periodYear, periodMonth, clientDatabases: [{nip, databaseName}]}.
    /// Tylko odczyt na koncie DB_READ_USER (ApplicationIntent=ReadOnly) - patrz KadryObecnoscSqlService. Nic nie jest zapisywane w Nexo.
    /// </summary>
    public static class KadryObecnoscEndpoints
    {
        private const int MinYear = 2000;
        private const int MaxYear = 2100;

        public static IEndpointRouteBuilder MapKadryObecnoscEndpoints(this IEndpointRouteBuilder app)
        {
            app.MapPost("/api/kadry/obecnosc/odczyt", async (
                KadryObecnoscRequest request,
                KadryObecnoscSqlService service,
                CancellationToken cancellationToken) =>
            {
                if (request == null || request.PeriodYear < MinYear || request.PeriodYear > MaxYear || request.PeriodMonth < 1 || request.PeriodMonth > 12)
                {
                    return Results.BadRequest("Niepoprawny rok/miesiąc okresu (periodYear / periodMonth).");
                }

                if (request.ClientDatabases == null || request.ClientDatabases.Count > KadryObecnoscSqlService.MaxClientDatabases)
                {
                    return Results.BadRequest($"Brak listy baz klientów (clientDatabases) albo więcej niż {KadryObecnoscSqlService.MaxClientDatabases} pozycji.");
                }

                string context = $"okres: {request.PeriodYear}-{request.PeriodMonth:00}, baz: {request.ClientDatabases.Count}";
                var watch = Stopwatch.StartNew();
                try
                {
                    var response = await service.ReadAsync(request.PeriodYear, request.PeriodMonth, request.ClientDatabases, cancellationToken);
                    Log.Information("Odczyt obecności kadr zakończony ({Context}, nieudanych: {Failed}, {ElapsedMs} ms)",
                        context, response.Items.Count(i => i.Status == KadryObecnoscStatus.Failed), watch.ElapsedMilliseconds);
                    return Results.Ok(response);
                }
                catch (KzmConfigurationException ex)
                {
                    Log.Error("Odczyt obecności kadr niemożliwy: {Message}", ex.Message);
                    return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                catch (OperationCanceledException)
                {
                    Log.Warning("Odczyt obecności kadr anulowany przez klienta ({Context})", context);
                    return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
                }
                catch (Microsoft.Data.SqlClient.SqlException ex)
                {
                    Log.Error(ex, "Błąd SQL podczas odczytu obecności kadr ({Context}, SQL {Number}).", context, ex.Number);
                    return Results.Problem($"Błąd SQL podczas odczytu obecności kadr (SQL {ex.Number}).", statusCode: StatusCodes.Status500InternalServerError);
                }
            });

            return app;
        }
    }
}
