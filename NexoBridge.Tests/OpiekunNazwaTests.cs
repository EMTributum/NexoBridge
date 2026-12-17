using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Nazwa opiekuna klienta Biura (OpiekunPodmiotu -> Uzytkownik -> Osoba). Uzytkownik bez przypisanej osoby
    // (np. login "Szef") ma dawac nazwe uzytkownika z Nexo zamiast znikac (sprawdzone w NexoBridgeKonsola --opiekunowie-test).
    public class OpiekunNazwaTests
    {
        private sealed class Osoba { public string Imie { get; set; } public string Nazwisko { get; set; } }
        private sealed class Uzytkownik { public string Nazwa { get; set; } public Osoba Osoba { get; set; } }
        private sealed class OpiekunPodmiotu { public Uzytkownik Uzytkownik { get; set; } }

        private static OpiekunPodmiotu Opiekun(string nazwa, Osoba osoba) =>
            new OpiekunPodmiotu { Uzytkownik = new Uzytkownik { Nazwa = nazwa, Osoba = osoba } };

        [Fact]
        public void ImieINazwiskoOsobyMajaPierwszenstwoPrzedNazwaUzytkownika()
        {
            var opiekun = Opiekun("Oliwia Parcheta_1", new Osoba { Imie = " Oliwia ", Nazwisko = "Parcheta" });

            Assert.Equal("Oliwia Parcheta", OfficeVatFlagsService.NazwaOpiekuna(opiekun));
        }

        [Fact]
        public void UzytkownikBezOsobyDajeNazweUzytkownika()
        {
            Assert.Equal("EMILIA KOSIOREK", OfficeVatFlagsService.NazwaOpiekuna(Opiekun(" EMILIA KOSIOREK ", null)));
        }

        [Fact]
        public void BrakNazwyIBrakUzytkownikaDajaNull()
        {
            Assert.Null(OfficeVatFlagsService.NazwaOpiekuna(Opiekun("  ", null)));
            Assert.Null(OfficeVatFlagsService.NazwaOpiekuna(new OpiekunPodmiotu()));
            Assert.Null(OfficeVatFlagsService.NazwaOpiekuna(null));
        }
    }
}
