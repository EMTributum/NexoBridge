using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NexoBridge.API;
using NexoBridge.Infrastructure;
using Xunit;

namespace NexoBridge.Tests
{
    // Licznik pracy mostu i wstrzymanie przed aktualizacją (scripts/aktualizuj-nexobridge.ps1). Każdy test ma własny
    // PracaMostu, żeby nie zależeć od globalnego stanu i równoległych testów.
    public class PracaMostuTests
    {
        private sealed class Zegar
        {
            public DateTime Teraz = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        }

        [Fact]
        public void NowyMostJestBezczynnyINiewstrzymany()
        {
            var praca = new PracaMostu();

            StanPracy stan = praca.Stan();

            Assert.True(stan.Bezczynny);
            Assert.False(stan.Wstrzymany);
            Assert.Empty(stan.Kolejki);
        }

        [Fact]
        public async Task ZlecenieJestPracaOdDodaniaDoChwiliSiegnieciaPoNastepne()
        {
            var zegar = new Zegar();
            var praca = new PracaMostu(() => zegar.Teraz);
            var kolejka = new SledzonaKolejka<string>("Test", praca);

            await kolejka.DodajAsync("a");
            Assert.Equal(new StanKolejkiDto("Test", 1, false), Assert.Single(praca.Stan().Kolejki));

            Assert.Equal("a", await kolejka.PobierzAsync(CancellationToken.None));
            Assert.Equal(new StanKolejkiDto("Test", 0, true), Assert.Single(praca.Stan().Kolejki));
            Assert.False(praca.Stan().Bezczynny);

            // Worker sięga po kolejne zlecenie = poprzednie skończone; kolejka pusta, więc czeka.
            zegar.Teraz = zegar.Teraz.AddSeconds(5);
            using var anuluj = new CancellationTokenSource();
            Task<string> nastepne = kolejka.PobierzAsync(anuluj.Token).AsTask();
            StanPracy stan = praca.Stan();
            Assert.True(stan.Bezczynny);
            Assert.Equal(0, stan.BezczynnyOdSekund);

            zegar.Teraz = zegar.Teraz.AddSeconds(12);
            Assert.Equal(12, praca.Stan().BezczynnyOdSekund);
            anuluj.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => nastepne);
        }

        [Fact]
        public void ZapytanieISesjaSferyTrzymajaMostZajetyDoZwolnienia()
        {
            var praca = new PracaMostu();

            IDisposable zapytanie = praca.Zapytanie();
            IDisposable sesja = praca.SesjaSfery();
            Assert.Equal(1, praca.Stan().Zapytania);
            Assert.Equal(1, praca.Stan().SesjeSfery);

            zapytanie.Dispose();
            zapytanie.Dispose(); // drugie zwolnienie nic nie zmienia
            Assert.False(praca.Stan().Bezczynny);
            sesja.Dispose();
            Assert.True(praca.Stan().Bezczynny);
            Assert.Equal(0, praca.Stan().Zapytania);
        }

        [Fact]
        public void WstrzymanieWygasaSamoBezOdnowienia()
        {
            var zegar = new Zegar();
            var praca = new PracaMostu(() => zegar.Teraz);

            praca.Wstrzymaj();
            Assert.True(praca.Wstrzymany);
            zegar.Teraz = zegar.Teraz.Add(PracaMostu.CzasWstrzymania).AddSeconds(-1);
            Assert.True(praca.Wstrzymany);
            praca.Wstrzymaj(); // odnowienie przez skrypt
            zegar.Teraz = zegar.Teraz.AddSeconds(30);
            Assert.True(praca.Wstrzymany);
            zegar.Teraz = zegar.Teraz.Add(PracaMostu.CzasWstrzymania);
            Assert.False(praca.Wstrzymany);

            praca.Wstrzymaj();
            praca.Wznow();
            Assert.False(praca.Wstrzymany);
        }

        [Theory]
        [InlineData("POST", "/api/jobs/office-vat-flags", true)]
        [InlineData("PUT", "/api/rcp/employee-mappings", true)]
        [InlineData("DELETE", "/api/cos", true)]
        [InlineData("GET", "/api/jobs/office-vat-flags/abc", false)]
        [InlineData("HEAD", "/api/jobs/x", false)]
        [InlineData("POST", "/api/aktualizacja/wznow", false)]
        [InlineData("POST", "/progressHub/negotiate", false)]
        [InlineData("GET", "/ping", false)]
        public void PodczasWstrzymaniaOdrzucaneSaTylkoNoweZlecenia(string metoda, string sciezka, bool odrzucic)
        {
            var praca = new PracaMostu();
            Assert.False(praca.CzyOdrzucic(metoda, sciezka));

            praca.Wstrzymaj();

            Assert.Equal(odrzucic, praca.CzyOdrzucic(metoda, sciezka));
        }

        [Theory]
        [InlineData("/api/jobs/billing", true)]
        [InlineData("/ping", false)]
        [InlineData("/progressHub", false)]
        [InlineData("/api/aktualizacja/stan", false)]
        public void HubPingISkryptNieLiczaSieJakoPraca(string sciezka, bool liczyc)
        {
            Assert.Equal(liczyc, PracaMostu.CzyLiczycZapytanie(sciezka));
        }

        [Fact]
        public void CommitPaczkiJestCzytanyZWersjaTxt()
        {
            string folder = Directory.CreateTempSubdirectory("wersja").FullName;
            try
            {
                Assert.Null(AktualizacjaEndpoints.CommitPaczki(folder));
                File.WriteAllLines(Path.Combine(folder, "WERSJA.txt"), new[]
                {
                    "NexoBridge zbudowany 2026-12-17 10:00 na EMT-APL-RDS",
                    "Commit: e62073f (+ 2 niezacommitowanych zmian w repo)",
                });
                Assert.Equal("e62073f", AktualizacjaEndpoints.CommitPaczki(folder));
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }
    }
}
