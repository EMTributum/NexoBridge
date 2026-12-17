using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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
    /// Synchroniczny (bez Sfery, bez kolejki) odczyt faktów do "kontroli RZiS i CIT" klientów:
    ///   POST /api/kzm/finanse - {periodYear, periodMonth, clientDatabases: [{nip, databaseName}]}.
    /// Osobny od /api/kzm/odczyt (cięższe zapytania o księgi i sprawozdania nie obciążają nocnej kontroli deklaracji).
    /// Tylko odczyt na koncie DB_READ_USER (ApplicationIntent=ReadOnly) - patrz KontrolaFinansowaSqlService. Nic nie jest zapisywane w Nexo.
    /// Limit treści żądania 256 KB (413). Odpowiedź ma jedną pozycję na każdy żądany NIP (z pominięciem powtórzonej pary NIP + baza);
    /// 503 także wtedy, gdy trwa inny odczyt dłużej niż 60 s (bez nagłówka aktualizacji mostu - klient tego nie ponawia automatycznie).
    /// Do logów nie trafiają kwoty ani nazwy kont, tylko baza, okres, liczby i czasy.
    /// </summary>
    public static class KontrolaFinansowaEndpoints
    {
        public static IEndpointRouteBuilder MapKontrolaFinansowaEndpoints(this IEndpointRouteBuilder app)
        {
            app.MapPost("/api/kzm/finanse", async (
                KzfReadRequest request,
                KontrolaFinansowaSqlService service,
                CancellationToken cancellationToken) =>
            {
                string invalid = KontrolaFinansowaLogic.ValidateRequest(request);
                if (invalid != null)
                {
                    return Results.BadRequest(invalid);
                }

                string context = $"okres: {request.PeriodYear}-{request.PeriodMonth:00}, wpisów w żądaniu: {request.ClientDatabases.Count}";
                var watch = Stopwatch.StartNew();
                try
                {
                    var response = await service.ReadAsync(request.PeriodYear, request.PeriodMonth, request.ClientDatabases, cancellationToken);
                    Log.Information("Odczyt KZF zakończony ({Context}, w odpowiedzi: {Items}, OK: {Ok}, nie dotyczy: {NotApplicable}, nieudanych: {Failed}, {ElapsedMs} ms)",
                        context,
                        response.Items.Count,
                        response.Items.Count(i => i.Status == KzfStatus.Ok),
                        response.Items.Count(i => i.Status == KzfStatus.NotApplicable),
                        response.Items.Count(i => i.Status == KzfStatus.Failed),
                        watch.ElapsedMilliseconds);
                    return Results.Ok(response);
                }
                catch (KontrolaFinansowaConfigurationException ex)
                {
                    Log.Error("Odczyt KZF niemożliwy: {Message}", ex.Message);
                    return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                catch (KontrolaFinansowaBusyException ex)
                {
                    Log.Warning("Odczyt KZF odrzucony ({Context}): {Message}", context, ex.Message);
                    return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                catch (Exception ex) when (ex is OperationCanceledException || cancellationToken.IsCancellationRequested)
                {
                    // Także błąd SQL wywołany przerwaniem zapytania przez klienta.
                    Log.Warning("Odczyt KZF anulowany przez klienta ({Context})", context);
                    return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
                }
                catch (Microsoft.Data.SqlClient.SqlException ex)
                {
                    Log.Error(ex, "Błąd SQL podczas odczytu KZF ({Context}, SQL {Number}).", context, ex.Number);
                    return Results.Problem($"Błąd SQL podczas odczytu kontroli RZiS i CIT (SQL {ex.Number}).", statusCode: StatusCodes.Status500InternalServerError);
                }
            })
            .WithMetadata(new RequestSizeLimitAttribute(KontrolaFinansowaLogic.MaxRequestBodyBytes));

            return app;
        }
    }
}
