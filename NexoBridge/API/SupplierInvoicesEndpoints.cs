using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using NexoBridge.Services;
using Serilog;
using System;
using System.Threading;

namespace NexoBridge.API
{
    public static class SupplierInvoicesEndpoints
    {
        public sealed record ReadRequest(string DatabaseName);

        public static IEndpointRouteBuilder MapSupplierInvoicesEndpoints(this IEndpointRouteBuilder app)
        {
            app.MapPost("/api/kzm/rozrachunki-dostawcow", async (ReadRequest request, HttpContext context,
                SupplierInvoicesSqlService service, CancellationToken cancellationToken) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (!GratyfikantReadOnlyAccess.IsValidDatabaseName(request.DatabaseName))
                    return Results.BadRequest("Niepoprawna nazwa bazy Nexo.");

                try
                {
                    var result = await service.ReadAsync(request.DatabaseName, cancellationToken);
                    return result == null ? Results.NotFound() : Results.Ok(result);
                }
                catch (KontrolaFinansowaConfigurationException)
                {
                    Log.Warning("Odczyt otwartych faktur dostawców: konto SQL tylko do odczytu jest niedostępne.");
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return Results.StatusCode(StatusCodes.Status504GatewayTimeout);
                }
                catch (SqlException ex)
                {
                    Log.Warning("Odczyt otwartych faktur dostawców: błąd SQL {Number}.", ex.Number);
                    return Results.StatusCode(ex.Number == -2 ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status503ServiceUnavailable);
                }
            }).WithMetadata(new RequestSizeLimitAttribute(2048));

            return app;
        }
    }
}
