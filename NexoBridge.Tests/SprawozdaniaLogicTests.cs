using System;
using System.Collections.Generic;
using System.Linq;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Logika odczytu sprawozdan finansowych: rozpoznanie odmiany po nazwie definicji, mapowanie pozycji na kody e-sprawozdania
    // per odmiana, wybor pary domyslnej, kontynuacja dzialalnosci. Samo SQL jest sprawdzone na zywych bazach.
    public class SprawozdaniaLogicTests
    {
        // ---- odmiany (nazwy definicji z baz Nexo) ----

        [Theory]
        [InlineData("Bilans standardowy", SprawozdaniaLogic.BilansStandardowy)]
        [InlineData("Bilans - CIT estoński (z kwotą zysków i strat sprzed przystąpienia do ryczałtu)", SprawozdaniaLogic.BilansCitEstonski)]
        [InlineData("Bilans dla małych jednostek", SprawozdaniaLogic.BilansMale)]
        [InlineData("Bilans dla mikrojednostek", SprawozdaniaLogic.BilansMikro)]
        [InlineData("Bilans dla organizacji pożytku publicznego", SprawozdaniaLogic.BilansOpp)]
        [InlineData("Jakiś inny bilans", SprawozdaniaLogic.Inny)]
        [InlineData(null, SprawozdaniaLogic.Inny)]
        public void RozpoznajOdmiane_Bilans(string nazwa, string oczekiwana)
            => Assert.Equal(oczekiwana, SprawozdaniaLogic.RozpoznajOdmiane(true, nazwa));

        [Theory]
        [InlineData("Rachunek zysków i strat (wariant porównawczy) standardowy", SprawozdaniaLogic.RzisPorownawczyStandardowy)]
        [InlineData("Rachunek zysków i strat (wariant porównawczy) dla małych jednostek", SprawozdaniaLogic.RzisPorownawczyMale)]
        [InlineData("Rachunek zysków i strat (wariant kalkulacyjny) standardowy", SprawozdaniaLogic.RzisKalkulacyjnyStandardowy)]
        [InlineData("Rachunek zysków i strat dla mikrojednostek", SprawozdaniaLogic.RzisMikro)]
        [InlineData("Rachunek zysków i strat dla mikrojednostek (do końca 2023)", SprawozdaniaLogic.RzisMikro)]
        [InlineData("Rachunek zysków i strat dla organizacji pożytku publicznego", SprawozdaniaLogic.RzisOpp)]
        [InlineData("Rachunek zysków i strat (wariant kalkulacyjny) dla małych jednostek", SprawozdaniaLogic.Inny)]
        public void RozpoznajOdmiane_Rzis(string nazwa, string oczekiwana)
            => Assert.Equal(oczekiwana, SprawozdaniaLogic.RozpoznajOdmiane(false, nazwa));

        [Theory]
        [InlineData(true, SprawozdaniaLogic.BilansStandardowy, true)]
        [InlineData(true, SprawozdaniaLogic.BilansCitEstonski, true)]
        [InlineData(true, SprawozdaniaLogic.BilansMale, true)]
        [InlineData(true, SprawozdaniaLogic.BilansMikro, false)]
        [InlineData(true, SprawozdaniaLogic.BilansOpp, false)]
        [InlineData(true, SprawozdaniaLogic.Inny, false)]
        [InlineData(false, SprawozdaniaLogic.RzisPorownawczyStandardowy, true)]
        [InlineData(false, SprawozdaniaLogic.RzisPorownawczyMale, true)]
        [InlineData(false, SprawozdaniaLogic.RzisKalkulacyjnyStandardowy, true)]
        [InlineData(false, SprawozdaniaLogic.RzisMikro, false)]
        [InlineData(false, SprawozdaniaLogic.RzisOpp, false)]
        public void CzyObslugiwanaOdmiana(bool bilans, string odmiana, bool oczekiwane)
            => Assert.Equal(oczekiwane, SprawozdaniaLogic.CzyObslugiwanaOdmiana(bilans, odmiana));

        // ---- mapowanie pozycji na kody ----

        [Theory]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyStandardowy, "przychody_finansowe", "G")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyStandardowy, "podatek_dochodowy", "J")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyStandardowy, "wynik_netto", "L")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyMale, "przychody_finansowe", "F")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyMale, "koszty_finansowe", "G")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyMale, "podatek_dochodowy", "I")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyMale, "wynik_netto", "J")]
        [InlineData(SprawozdaniaLogic.RzisKalkulacyjnyStandardowy, "pozostale_przychody_operacyjne", "G")]
        [InlineData(SprawozdaniaLogic.RzisKalkulacyjnyStandardowy, "koszty_dzialalnosci_operacyjnej", "B+D+E")]
        [InlineData(SprawozdaniaLogic.RzisKalkulacyjnyStandardowy, "wynik_netto", "O")]
        public void KodyPozycji_Rzis_LiteryRoznia_SieMiedzyOdmianami(string odmiana, string klucz, string oczekiwane)
            => Assert.Equal(oczekiwane, string.Join("+", SprawozdaniaLogic.KodyPozycji(false, odmiana)[klucz]));

        [Theory]
        [InlineData(SprawozdaniaLogic.BilansStandardowy, "srodki_pieniezne", "Aktywa_B_III_1_C")]
        [InlineData(SprawozdaniaLogic.BilansCitEstonski, "srodki_pieniezne", "Aktywa_B_III_1_C")]
        [InlineData(SprawozdaniaLogic.BilansMale, "srodki_pieniezne", "Aktywa_B_III_A_1")]
        [InlineData(SprawozdaniaLogic.BilansMale, "zobowiazania_i_rezerwy", "Pasywa_B")]
        [InlineData(SprawozdaniaLogic.BilansMale, "zobowiazania_krotkoterminowe", "Pasywa_B_III")]
        [InlineData(SprawozdaniaLogic.BilansMale, "zobowiazania_dlugoterminowe", "Pasywa_B_II")]
        public void KodyPozycji_Bilans(string odmiana, string klucz, string oczekiwane)
            => Assert.Equal(oczekiwane, string.Join("+", SprawozdaniaLogic.KodyPozycji(true, odmiana)[klucz]));

        [Fact]
        public void KodyPozycji_KazdaObslugiwanaOdmianaMaWszystkieKlucze()
        {
            foreach (string o in new[] { SprawozdaniaLogic.BilansStandardowy, SprawozdaniaLogic.BilansCitEstonski, SprawozdaniaLogic.BilansMale })
                Assert.Equal(SprawozdaniaLogic.BilansKlucze.OrderBy(k => k), SprawozdaniaLogic.KodyPozycji(true, o).Keys.OrderBy(k => k));
            foreach (string o in new[] { SprawozdaniaLogic.RzisPorownawczyStandardowy, SprawozdaniaLogic.RzisPorownawczyMale, SprawozdaniaLogic.RzisKalkulacyjnyStandardowy })
                Assert.Equal(SprawozdaniaLogic.RzisKlucze.OrderBy(k => k), SprawozdaniaLogic.KodyPozycji(false, o).Keys.OrderBy(k => k));
            Assert.Null(SprawozdaniaLogic.KodyPozycji(true, SprawozdaniaLogic.BilansMikro));
            Assert.Null(SprawozdaniaLogic.KodyPozycji(false, SprawozdaniaLogic.RzisOpp));
        }

        private static SprawozdaniaLogic.Pole P(int id, string kod, int kolejnosc = 0) => new() { Id = id, Kod = kod, Kolejnosc = kolejnosc };

        private static Dictionary<(int PoleId, string Rola), decimal?> W(params (int Pole, string Rola, decimal? Wartosc)[] v)
            => v.ToDictionary(x => (x.Pole, x.Rola), x => x.Wartosc);

        [Fact]
        public void WyliczKwoty_RzisKalkulacyjny_KosztyToSumaBDE_BrakWartosciToNull()
        {
            var pola = new[] { P(1, "A"), P(2, "B"), P(3, "D"), P(4, "E"), P(5, "G"), P(6, "O") };
            var kwoty = SprawozdaniaLogic.WyliczKwoty(false, SprawozdaniaLogic.RzisKalkulacyjnyStandardowy, pola, W(
                (1, "biezacy", 1000m), (2, "biezacy", 400m), (3, "biezacy", 100m), (4, "biezacy", 50.5m),
                (2, "poprzedni", 300m), (5, "biezacy", 7m), (6, "biezacy", -12m)));

            Assert.Equal(550.5m, kwoty["koszty_dzialalnosci_operacyjnej"].Biezacy);
            Assert.Equal(300m, kwoty["koszty_dzialalnosci_operacyjnej"].Poprzedni);   // tylko jeden składnik ma wartość
            Assert.Equal(7m, kwoty["pozostale_przychody_operacyjne"].Biezacy);
            Assert.Equal(-12m, kwoty["wynik_netto"].Biezacy);
            Assert.Null(kwoty["wynik_netto"].Poprzedni);
            Assert.Null(kwoty["przychody_finansowe"].Biezacy);                          // brak pola J w definicji
        }

        [Fact]
        public void WyliczKwoty_Bilans_BierzeKolumneBiezacaIPoprzedniaIPoleONajnizszejKolejnosci()
        {
            var pola = new[] { P(10, "Aktywa_B_I", 5), P(11, "Aktywa_B_I", 2), P(12, "Pasywa_B", 1) };
            var kwoty = SprawozdaniaLogic.WyliczKwoty(true, SprawozdaniaLogic.BilansStandardowy, pola, W(
                (10, "biezacy", 111m), (11, "biezacy", 0m), (11, "poprzedni", 3m), (12, "biezacy", 207995.07m)));

            Assert.Equal(0m, kwoty["zapasy"].Biezacy);                  // 0 to wartość, nie brak
            Assert.Equal(3m, kwoty["zapasy"].Poprzedni);
            Assert.Equal(207995.07m, kwoty["zobowiazania_i_rezerwy"].Biezacy);
            Assert.Null(kwoty["wnip"].Biezacy);
        }

        [Fact]
        public void WyliczKwoty_OdmianaNieobslugiwana_WszystkoNull()
        {
            var kwoty = SprawozdaniaLogic.WyliczKwoty(true, SprawozdaniaLogic.BilansMikro, new[] { P(1, "Aktywa_B_I") }, W((1, "biezacy", 5m)));
            Assert.Equal(SprawozdaniaLogic.BilansKlucze.Length, kwoty.Count);
            Assert.All(kwoty.Values, k => { Assert.Null(k.Biezacy); Assert.Null(k.Poprzedni); });
        }

        [Fact]
        public void RolaKolumnyDlaFunkcji_ZnaneIInnaFunkcja()
        {
            Assert.Equal("biezacy", SprawozdaniaLogic.RolaKolumnyDlaFunkcji(Guid.Parse("03e281bf-5fbd-49df-961c-abe507a752f8")));
            Assert.Equal("poprzedni", SprawozdaniaLogic.RolaKolumnyDlaFunkcji(Guid.Parse("c64b78d8-6cfd-49fc-9c62-6e2c1bf8f9bf")));
            Assert.Equal("nieznana", SprawozdaniaLogic.RolaKolumnyDlaFunkcji(Guid.NewGuid()));
        }

        // ---- para domyślna ----

        private static SprawozdaniaLogic.Kandydat K(int id, bool bilans, int oo = 1, bool pelny = true, bool flaga = false, int dzien = 1)
            => new() { Id = id, CzyBilans = bilans, OkresObrachunkowyId = oo, PelnyOkres = pelny, Flaga = flaga, DataWyliczenia = new DateTime(2026, 3, dzien, 12, 0, 0) };

        private static SprawozdaniaLogic.Wysylka Wys(int id, int dzien, params int[] sprawozdania)
            => new() { Id = id, DataSporzadzenia = new DateTime(2026, 3, dzien), WyliczoneIds = sprawozdania.ToList() };

        [Fact]
        public void WybierzPare_NajnowszaWysylkaZParaMaPierwszenstwo()
        {
            var sprawozdania = new[] { K(1, true), K(2, false), K(3, true), K(4, false), K(5, true, flaga: true) };
            var para = SprawozdaniaLogic.WybierzPare(sprawozdania, new[] { Wys(10, 5, 1, 2), Wys(11, 9, 3, 4), Wys(12, 20, 5) });

            Assert.Equal(11, para.WysylkaId);          // wysyłka 12 nie ma RZiS, więc odpada
            Assert.Equal(3, para.BilansId);
            Assert.Equal(4, para.RzisId);
        }

        [Fact]
        public void WybierzPare_WWysylceBierzeNajnowszeIdBilansuIRzis()
        {
            var sprawozdania = new[] { K(1, true), K(2, false), K(3, true), K(4, false) };
            var para = SprawozdaniaLogic.WybierzPare(sprawozdania, new[] { Wys(10, 5, 1, 2, 3, 4) });
            Assert.Equal(3, para.BilansId);
            Assert.Equal(4, para.RzisId);
        }

        [Fact]
        public void WybierzPare_BezWysylki_NajnowszyBilansPelnegoOkresuZFlagaIRzisZTegoSamegoOkresu()
        {
            var sprawozdania = new[]
            {
                K(1, true, oo: 1, dzien: 1),
                K(2, true, oo: 1, flaga: true, dzien: 2),
                K(3, true, oo: 1, dzien: 9),                              // nowszy, ale bez flagi
                K(4, true, oo: 1, pelny: false, flaga: true, dzien: 20),  // niepełny okres - odpada
                K(5, false, oo: 2, dzien: 2),                             // inny okres obrachunkowy
                K(6, false, oo: 1, dzien: 2),
                K(7, false, oo: 1, dzien: 15),
            };
            var para = SprawozdaniaLogic.WybierzPare(sprawozdania, Array.Empty<SprawozdaniaLogic.Wysylka>());

            Assert.Null(para.WysylkaId);
            Assert.Equal(2, para.BilansId);
            Assert.Equal(6, para.RzisId);                                 // najbliższa data wyliczenia do bilansu
        }

        [Fact]
        public void WybierzPare_BezBilansu_TylkoRzis()
        {
            var para = SprawozdaniaLogic.WybierzPare(new[] { K(1, false, dzien: 1), K(2, false, dzien: 3) }, Array.Empty<SprawozdaniaLogic.Wysylka>());
            Assert.Null(para.BilansId);
            Assert.Equal(2, para.RzisId);
        }

        [Fact]
        public void WybierzPare_PustaListaDajeParePustaBezWyjatku()
        {
            var para = SprawozdaniaLogic.WybierzPare(Array.Empty<SprawozdaniaLogic.Kandydat>(), Array.Empty<SprawozdaniaLogic.Wysylka>());
            Assert.Null(para.BilansId);
            Assert.Null(para.RzisId);
        }

        // ---- kontynuacja działalności ----

        [Theory]
        [InlineData(true, null, false)]
        [InlineData(false, null, true)]
        [InlineData(null, "Wniosek o upadłość", true)]
        [InlineData(null, "  ", null)]
        [InlineData(null, null, null)]
        public void KontynuacjaZagrozona(bool? brakOkolicznosci, string opis, bool? oczekiwane)
            => Assert.Equal(oczekiwane, SprawozdaniaLogic.KontynuacjaZagrozona(brakOkolicznosci, opis));
    }
}
