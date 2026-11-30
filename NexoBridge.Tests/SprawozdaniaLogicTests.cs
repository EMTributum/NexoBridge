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
            Assert.Equal(SprawozdaniaLogic.BilansKlucze.Length + SprawozdaniaLogic.BilansKluczeNowe.Length, kwoty.Count);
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
        [InlineData(true, null, true)]
        [InlineData(true, "Likwidacja spółki", true)]
        [InlineData(false, null, false)]
        [InlineData(false, "Opis przy zerowym znaczniku", false)]
        [InlineData(null, "Wniosek o upadłość", true)]
        [InlineData(null, "  ", null)]
        [InlineData(null, null, null)]
        public void KontynuacjaZagrozona(bool? znacznikZagrozenia, string opis, bool? oczekiwane)
            => Assert.Equal(oczekiwane, SprawozdaniaLogic.KontynuacjaZagrozona(znacznikZagrozenia, opis));

        // ---- nowe pozycje (etap 2a) ----

        [Theory]
        [InlineData(SprawozdaniaLogic.BilansStandardowy, "kapital_wlasny", "Pasywa_A")]
        [InlineData(SprawozdaniaLogic.BilansStandardowy, "kapital_z_aktualizacji_wyceny", "Pasywa_A_III")]
        [InlineData(SprawozdaniaLogic.BilansStandardowy, "srodki_trwale_w_budowie", "Aktywa_A_II_2")]
        [InlineData(SprawozdaniaLogic.BilansStandardowy, "kredyty_i_pozyczki_dlugoterminowe", "Pasywa_B_II_3_A")]
        [InlineData(SprawozdaniaLogic.BilansStandardowy, "kredyty_i_pozyczki_krotkoterminowe", "Pasywa_B_III_3_A")]
        [InlineData(SprawozdaniaLogic.BilansCitEstonski, "kredyty_i_pozyczki_dlugoterminowe", "Pasywa_B_II_3_A")]
        [InlineData(SprawozdaniaLogic.BilansMale, "kapital_zapasowy", "Pasywa_A_II")]
        [InlineData(SprawozdaniaLogic.BilansMale, "srodki_trwale", "Aktywa_A_II_1")]
        [InlineData(SprawozdaniaLogic.BilansMale, "kredyty_i_pozyczki_dlugoterminowe", "Pasywa_B_II_1")]
        [InlineData(SprawozdaniaLogic.BilansMale, "kredyty_i_pozyczki_krotkoterminowe", "Pasywa_B_III_A")]
        public void KodyPozycjiNowe_Bilans(string odmiana, string klucz, string oczekiwany)
            => Assert.Equal(oczekiwany, SprawozdaniaLogic.KodyPozycjiNowe(true, odmiana)[klucz].Single());

        [Theory]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyStandardowy, "amortyzacja", "B_I")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyStandardowy, "podatki_i_oplaty", "B_IV")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyStandardowy, "wynagrodzenia", "B_V")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyStandardowy, "pozostale_koszty_rodzajowe", "B_VII")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyStandardowy, "wartosc_sprzedanych_towarow", "B_VIII")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyStandardowy, "odsetki_koszty", "H_I")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyMale, "wynagrodzenia", "B_IV")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyMale, "ubezpieczenia_spoleczne", "B_V")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyMale, "pozostale_koszty_rodzajowe", "B_VI")]
        [InlineData(SprawozdaniaLogic.RzisPorownawczyMale, "odsetki_koszty", "G_I")]
        public void KodyPozycjiNowe_Rzis(string odmiana, string klucz, string oczekiwany)
            => Assert.Equal(oczekiwany, SprawozdaniaLogic.KodyPozycjiNowe(false, odmiana)[klucz].Single());

        [Fact]
        public void KodyPozycjiNowe_RzisMale_NieMaPodatkowIOplatAniTowarow_KalkulacyjnyPusty_NieobslugiwanaNull()
        {
            var male = SprawozdaniaLogic.KodyPozycjiNowe(false, SprawozdaniaLogic.RzisPorownawczyMale);
            Assert.DoesNotContain("podatki_i_oplaty", male.Keys);
            Assert.DoesNotContain("wartosc_sprzedanych_towarow", male.Keys);
            Assert.Empty(SprawozdaniaLogic.KodyPozycjiNowe(false, SprawozdaniaLogic.RzisKalkulacyjnyStandardowy));
            Assert.Null(SprawozdaniaLogic.KodyPozycjiNowe(true, SprawozdaniaLogic.BilansMikro));
            Assert.Null(SprawozdaniaLogic.KodyPozycjiNowe(false, SprawozdaniaLogic.RzisOpp));
        }

        [Fact]
        public void KodyPozycjiNowe_BilansMaWszystkieNoweKlucze_RzisTylkoZNowychKluczy()
        {
            foreach (string o in new[] { SprawozdaniaLogic.BilansStandardowy, SprawozdaniaLogic.BilansCitEstonski, SprawozdaniaLogic.BilansMale })
                Assert.Equal(SprawozdaniaLogic.BilansKluczeNowe.OrderBy(k => k), SprawozdaniaLogic.KodyPozycjiNowe(true, o).Keys.OrderBy(k => k));
            foreach (string o in new[] { SprawozdaniaLogic.RzisPorownawczyStandardowy, SprawozdaniaLogic.RzisPorownawczyMale })
                Assert.All(SprawozdaniaLogic.KodyPozycjiNowe(false, o).Keys, k => Assert.Contains(k, SprawozdaniaLogic.RzisKluczeNowe));
        }

        [Fact]
        public void WyliczKwoty_Bilans_NowePozycjeJurkop()
        {
            var pola = new[] { P(1, "Pasywa_A"), P(2, "Pasywa_A_I"), P(3, "Pasywa_A_II"), P(4, "Aktywa_A_II_1"), P(5, "Aktywa_A_II_2"), P(6, "Pasywa_B_II_3_A") };
            var kwoty = SprawozdaniaLogic.WyliczKwoty(true, SprawozdaniaLogic.BilansStandardowy, pola, W(
                (1, "biezacy", 1728318.76m), (1, "poprzedni", 1033968.91m), (2, "biezacy", 50000m), (3, "biezacy", 983968.91m),
                (4, "biezacy", 270806.93m), (5, "biezacy", 638239.29m), (6, "biezacy", 85393.54m)));
            Assert.Equal(1728318.76m, kwoty["kapital_wlasny"].Biezacy);
            Assert.Equal(1033968.91m, kwoty["kapital_wlasny"].Poprzedni);
            Assert.Equal(983968.91m, kwoty["kapital_zapasowy"].Biezacy);
            Assert.Equal(638239.29m, kwoty["srodki_trwale_w_budowie"].Biezacy);
            Assert.Equal(85393.54m, kwoty["kredyty_i_pozyczki_dlugoterminowe"].Biezacy);
            Assert.Null(kwoty["kredyty_i_pozyczki_krotkoterminowe"].Biezacy);   // brak pola w definicji
            Assert.Null(kwoty["kapital_z_aktualizacji_wyceny"].Biezacy);
        }

        [Fact]
        public void WyliczKwoty_BilansMale_KredytyZKodowMalychJednostek()
        {
            var pola = new[] { P(1, "Pasywa_B_II_1"), P(2, "Pasywa_B_III_A"), P(3, "Pasywa_B_II_3_A") };
            var kwoty = SprawozdaniaLogic.WyliczKwoty(true, SprawozdaniaLogic.BilansMale, pola, W((1, "biezacy", 2829298.87m), (2, "biezacy", 10m), (3, "biezacy", 99m)));
            Assert.Equal(2829298.87m, kwoty["kredyty_i_pozyczki_dlugoterminowe"].Biezacy);
            Assert.Equal(10m, kwoty["kredyty_i_pozyczki_krotkoterminowe"].Biezacy);
        }

        [Fact]
        public void WyliczKwoty_RzisPorownawczyStandardowy_KosztyRodzajowe()
        {
            var pola = new[] { P(1, "B_I"), P(2, "B_II"), P(3, "B_III"), P(4, "B_IV"), P(5, "B_V"), P(6, "B_VI"), P(7, "B_VII"), P(8, "B_VIII"), P(9, "H_I"), P(10, "B") };
            var kwoty = SprawozdaniaLogic.WyliczKwoty(false, SprawozdaniaLogic.RzisPorownawczyStandardowy, pola, W(
                (1, "biezacy", 48411m), (2, "biezacy", 915615.07m), (3, "biezacy", 1177798.42m), (4, "biezacy", 1169m), (5, "biezacy", 66160.33m),
                (6, "biezacy", 12821.46m), (7, "biezacy", 1733.85m), (8, "biezacy", 0m), (9, "poprzedni", 5m), (10, "biezacy", 2223709.13m)));
            Assert.Equal(48411m, kwoty["amortyzacja"].Biezacy);
            Assert.Equal(1169m, kwoty["podatki_i_oplaty"].Biezacy);
            Assert.Equal(66160.33m, kwoty["wynagrodzenia"].Biezacy);
            Assert.Equal(0m, kwoty["wartosc_sprzedanych_towarow"].Biezacy);
            Assert.Null(kwoty["odsetki_koszty"].Biezacy);
            Assert.Equal(5m, kwoty["odsetki_koszty"].Poprzedni);
            Assert.Equal(2223709.13m, kwoty["koszty_dzialalnosci_operacyjnej"].Biezacy);   // dotychczasowe pozycje bez zmian
        }

        [Fact]
        public void WyliczKwoty_RzisMale_KosztyRodzajoweMajaInneKody_BrakPodatkow()
        {
            var pola = new[] { P(1, "B_IV"), P(2, "G_I"), P(3, "B_VI") };
            var kwoty = SprawozdaniaLogic.WyliczKwoty(false, SprawozdaniaLogic.RzisPorownawczyMale, pola, W((1, "biezacy", 7m), (2, "biezacy", 8m), (3, "biezacy", 9m)));
            Assert.Equal(7m, kwoty["wynagrodzenia"].Biezacy);
            Assert.Equal(8m, kwoty["odsetki_koszty"].Biezacy);
            Assert.Equal(9m, kwoty["pozostale_koszty_rodzajowe"].Biezacy);
            Assert.Null(kwoty["podatki_i_oplaty"].Biezacy);
        }

        [Fact]
        public void WyliczKwoty_RzisKalkulacyjny_PozycjeRodzajoweNull()
        {
            var pola = new[] { P(1, "B_I"), P(2, "H_I"), P(3, "A") };
            var kwoty = SprawozdaniaLogic.WyliczKwoty(false, SprawozdaniaLogic.RzisKalkulacyjnyStandardowy, pola, W((1, "biezacy", 7m), (2, "biezacy", 8m), (3, "biezacy", 9m)));
            Assert.Equal(9m, kwoty["przychody_netto_sprzedazy"].Biezacy);
            Assert.All(SprawozdaniaLogic.RzisKluczeNowe, k => Assert.Null(kwoty[k].Biezacy));
        }

        [Fact]
        public void WszystkieKody_ZawieraStareINowe_NieobslugiwanaPusta()
        {
            var kody = SprawozdaniaLogic.WszystkieKody(true, SprawozdaniaLogic.BilansMale);
            Assert.Contains("Aktywa_B_III_A_1", kody);
            Assert.Contains("Pasywa_B_III_A", kody);
            Assert.Empty(SprawozdaniaLogic.WszystkieKody(true, SprawozdaniaLogic.BilansMikro));
        }

        // ---- konta 010/011, 070/071 ----

        private static SprawozdaniaLogic.ZapisKonta Z(int typ, decimal wn, decimal ma, bool t13 = false, bool wOkresie = true)
            => new() { Typ = typ, Wn = wn, Ma = ma, TrzynastyMiesiac = t13, WOkresie = wOkresie };

        [Fact]
        public void LiczKonto_SaldoZBoObrotyBezBoIMiesiaca13()
        {
            var w = SprawozdaniaLogic.LiczKonto(new[]
            {
                Z(3, 137500m, 0m),                 // BO
                Z(1, 180101.26m, 0m),              // dekrety: zwiększenie
                Z(2, 0m, 50m),                     // PK: zmniejszenie
                Z(1, 999m, 999m, t13: true),       // miesiąc 13 - tylko w saldzie (netto 0)
                Z(4, 10m, 0m),                     // korekta BO - tylko w saldzie
            });
            Assert.True(w.SaZapisy);
            Assert.Equal(180101.26m, w.ObrotyWn);
            Assert.Equal(50m, w.ObrotyMa);
            Assert.Equal(137500m + 180101.26m - 50m + 10m, w.Saldo);
        }

        [Fact]
        public void LiczKonto_ZapisPrzedPoczatkiemOkresuLiczySieDoSaldaNieDoObrotow()
        {
            var w = SprawozdaniaLogic.LiczKonto(new[] { Z(1, 100m, 0m, wOkresie: false), Z(1, 5m, 0m) });
            Assert.Equal(5m, w.ObrotyWn);
            Assert.Equal(105m, w.Saldo);
        }

        [Fact]
        public void LiczKonto_BrakZapisow_SaZapisyFalse()
        {
            var w = SprawozdaniaLogic.LiczKonto(Array.Empty<SprawozdaniaLogic.ZapisKonta>());
            Assert.False(w.SaZapisy);
            Assert.Equal(0m, w.Saldo);
        }

        [Fact]
        public void Konta_ObslugujaObaPlanyKont()
        {
            Assert.Equal(new[] { "010", "011" }, SprawozdaniaLogic.KontaSrodkowTrwalych);
            Assert.Equal(new[] { "070", "071" }, SprawozdaniaLogic.KontaUmorzenia);
        }

        // ---- zatrudnienie średnioroczne ----

        private static SprawozdaniaLogic.UmowaPracy U(int id, int prac, string od, string @do = null, int? glowna = null, bool rozw = false, string dataRozw = null) => new()
        {
            Id = id, UmowaGlownaId = glowna, PierwszyDzien = DateTime.Parse(od),
            OstatniDzien = @do == null ? null : DateTime.Parse(@do), Rozwiazana = rozw, DataRozwiazania = dataRozw == null ? null : DateTime.Parse(dataRozw),
        };

        private static SprawozdaniaLogic.EtatUmowy E(int umowa, string od, decimal licznik, decimal mianownik = 1m, int lp = 1) => new()
        {
            UmowaId = umowa, DataOd = DateTime.Parse(od), Lp = lp, Licznik = licznik, Mianownik = mianownik,
        };

        [Fact]
        public void Zatrudnienie_BrakUmow_Null()
        {
            Assert.Null(SprawozdaniaLogic.ZatrudnienieSrednioroczne(2025, Array.Empty<SprawozdaniaLogic.UmowaPracy>(), Array.Empty<SprawozdaniaLogic.EtatUmowy>()));
            Assert.Null(SprawozdaniaLogic.ZatrudnienieSrednioroczne(2025, null, null));
        }

        [Fact]
        public void Zatrudnienie_PelnyRokJedenEtat_Rowne1()
        {
            var r = SprawozdaniaLogic.ZatrudnienieSrednioroczne(2025, new[] { U(1, 1, "2024-01-01") }, new[] { E(1, "2024-01-01", 1m) });
            Assert.Equal(1m, r);
        }

        [Fact]
        public void Zatrudnienie_PolEtatuPolRoku_LiczoneDniami()
        {
            // 1/2 etatu od 1 lipca: 0,5 * 184 / 365 = 0,252 -> 0,25
            var r = SprawozdaniaLogic.ZatrudnienieSrednioroczne(2025, new[] { U(1, 1, "2025-07-01") }, new[] { E(1, "2025-07-01", 1m, 2m) });
            Assert.Equal(0.25m, r);
        }

        [Fact]
        public void Zatrudnienie_Aneks_NajnowszaUmowaCiaguIEtatZKalendarza()
        {
            // umowa główna 1 (cały etat) i aneks 2 od 1 lipca (pół etatu): (181 + 184 * 0,5) / 365
            var umowy = new[] { U(1, 1, "2025-01-01"), U(2, 1, "2025-07-01", glowna: 1) };
            var etaty = new[] { E(1, "2025-01-01", 1m), E(2, "2025-07-01", 1m, 2m) };
            Assert.Equal(Math.Round((181m + 92m) / 365m, 2, MidpointRounding.AwayFromZero), SprawozdaniaLogic.ZatrudnienieSrednioroczne(2025, umowy, etaty));
        }

        [Fact]
        public void Zatrudnienie_UmowaRozwiazana_KonczyPrzyDacieRozwiazania()
        {
            var umowy = new[] { U(1, 1, "2024-01-01", "2025-12-31", rozw: true, dataRozw: "2025-03-31") };
            // do 31 marca (90 dni) pełny etat
            Assert.Equal(Math.Round(90m / 365m, 2, MidpointRounding.AwayFromZero), SprawozdaniaLogic.ZatrudnienieSrednioroczne(2025, umowy, new[] { E(1, "2024-01-01", 1m) }));
        }

        [Fact]
        public void Zatrudnienie_DwieOsoby_SumaEtatow_RokPrzestepny()
        {
            var umowy = new[] { U(1, 1, "2024-01-01"), U(2, 2, "2024-01-01") };
            var etaty = new[] { E(1, "2024-01-01", 1m), E(2, "2024-01-01", 3m, 4m) };
            Assert.Equal(1.75m, SprawozdaniaLogic.ZatrudnienieSrednioroczne(2024, umowy, etaty));
        }

        [Fact]
        public void Zatrudnienie_BrakWierszaEtatu_LiczyZero()
        {
            Assert.Equal(0m, SprawozdaniaLogic.ZatrudnienieSrednioroczne(2025, new[] { U(1, 1, "2024-01-01") }, Array.Empty<SprawozdaniaLogic.EtatUmowy>()));
        }
    }
}
