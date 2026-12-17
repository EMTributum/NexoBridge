using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using NexoBridge.Infrastructure;
using System;
using System.IO;
using System.Linq;
using System.Net;

namespace NexoBridge.API
{
    /// <summary>
    /// Bezpieczna aktualizacja (scripts/aktualizuj-nexobridge.ps1 na serwerze): stan pracy mostu, wstrzymanie
    /// przyjmowania nowych zleceń i wznowienie. Tylko z samego serwera (adres pętli zwrotnej) i - jak cała reszta -
    /// z kluczem API, gdy jest ustawiony.
    /// </summary>
    public static class AktualizacjaEndpoints
    {
        public static IEndpointRouteBuilder MapAktualizacjaEndpoints(this IEndpointRouteBuilder app)
        {
            app.MapGet("/api/aktualizacja/stan", (HttpContext context) =>
                ZSerwera(context) ? Results.Ok(StanZWersja(PracaMostu.Biezaca)) : Odmowa());

            app.MapPost("/api/aktualizacja/wstrzymaj", (HttpContext context) =>
            {
                if (!ZSerwera(context)) return Odmowa();
                PracaMostu.Biezaca.Wstrzymaj();
                return Results.Ok(StanZWersja(PracaMostu.Biezaca));
            });

            app.MapPost("/api/aktualizacja/wznow", (HttpContext context) =>
            {
                if (!ZSerwera(context)) return Odmowa();
                PracaMostu.Biezaca.Wznow();
                return Results.Ok(StanZWersja(PracaMostu.Biezaca));
            });

            return app;
        }

        private static IResult Odmowa() =>
            Results.Json(new { message = "Aktualizacją mostu można sterować tylko z samego serwera." }, statusCode: StatusCodes.Status403Forbidden);

        internal static bool ZSerwera(HttpContext context)
        {
            IPAddress adres = context.Connection.RemoteIpAddress;
            return adres != null && IPAddress.IsLoopback(adres);
        }

        private static object StanZWersja(PracaMostu praca)
        {
            StanPracy stan = praca.Stan();
            return new
            {
                stan.Wstrzymany,
                stan.WstrzymanyDoUtc,
                stan.Bezczynny,
                stan.BezczynnyOdSekund,
                stan.Zapytania,
                stan.SesjeSfery,
                stan.Kolejki,
                Commit = CommitPaczki(AppContext.BaseDirectory),
            };
        }

        /// <summary>Commit z WERSJA.txt paczki (linia "Commit: abc1234 ..."); bez pliku - null (np. uruchomienie z IDE).</summary>
        internal static string CommitPaczki(string folder)
        {
            try
            {
                string plik = Path.Combine(folder, "WERSJA.txt");
                if (!File.Exists(plik)) return null;
                string linia = File.ReadLines(plik).FirstOrDefault(l => l.TrimStart().StartsWith("Commit:", StringComparison.OrdinalIgnoreCase));
                return linia?.Split(':', 2)[1].Trim().Split(' ', 2)[0];
            }
            catch (IOException)
            {
                return null;
            }
        }
    }
}
