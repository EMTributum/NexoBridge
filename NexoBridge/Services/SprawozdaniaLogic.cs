using System;
using System.Collections.Generic;
using System.Linq;

namespace NexoBridge.Services
{
    /// <summary>
    /// Czysta logika odczytu sprawozdań finansowych (bez SQL): rozpoznanie odmiany definicji, mapowanie pozycji na kody
    /// e-sprawozdania (NazwaPolaWysylki) per odmiana, rola kolumny, wybór pary domyślnej (bilans + RZiS), kontynuacja działalności.
    /// Przeniesione z prototypu NexoBridgeKonsola (Program.SprawozdaniaRaport.cs, --spr-raport) - tam sprawdzone na bazach Nexo_*.
    /// </summary>
    public static class SprawozdaniaLogic
    {
        public const string TypBilans = "bilans";
        public const string TypRzis = "rzis";

        // Odmiany bilansu.
        public const string BilansStandardowy = "standardowy";
        public const string BilansCitEstonski = "cit_estonski";
        public const string BilansMale = "male";
        public const string BilansMikro = "mikro";
        public const string BilansOpp = "opp";

        // Odmiany RZiS.
        public const string RzisPorownawczyStandardowy = "porownawczy_standardowy";
        public const string RzisPorownawczyMale = "porownawczy_male";
        public const string RzisKalkulacyjnyStandardowy = "kalkulacyjny_standardowy";
        public const string RzisMikro = "mikro";
        public const string RzisOpp = "opp";

        /// <summary>Odmiana, której nie rozpoznano po nazwie definicji (nieobsługiwana).</summary>
        public const string Inny = "inny";

        public static readonly string[] BilansKlucze =
        {
            "wnip", "zapasy", "naleznosci_krotkoterminowe", "srodki_pieniezne", "rmk_krotkoterminowe",
            "zobowiazania_i_rezerwy", "zobowiazania_dlugoterminowe", "zobowiazania_krotkoterminowe",
        };

        public static readonly string[] RzisKlucze =
        {
            "przychody_netto_sprzedazy", "pozostale_przychody_operacyjne", "przychody_finansowe", "koszty_dzialalnosci_operacyjnej",
            "pozostale_koszty_operacyjne", "koszty_finansowe", "podatek_dochodowy", "wynik_netto",
        };

        // Funkcja kolumny definicji (DefinicjeKolumnSprawozdanFinansowych2.Funkcja) -> rola. Zweryfikowane kontrolą EMTRIBUTUM 2025.
        public const string RolaBiezacy = "biezacy";
        public const string RolaPoprzedni = "poprzedni";
        public const string RolaNieznana = "nieznana";

        private static readonly Dictionary<Guid, string> RolaKolumny = new()
        {
            [Guid.Parse("03e281bf-5fbd-49df-961c-abe507a752f8")] = RolaBiezacy,   // bilans: stan na koniec okresu
            [Guid.Parse("36823363-9cad-4bf2-b479-64d2f14f14fe")] = RolaPoprzedni, // bilans: stan na koniec poprzedniego okresu
            [Guid.Parse("91328b5c-c477-4f45-91c1-8bdb81e0c708")] = RolaBiezacy,   // RZiS: wartość za okres
            [Guid.Parse("c64b78d8-6cfd-49fc-9c62-6e2c1bf8f9bf")] = RolaPoprzedni, // RZiS: wartość za poprzedni okres
        };

        public static string RolaKolumnyDlaFunkcji(Guid funkcja) => RolaKolumny.TryGetValue(funkcja, out string rola) ? rola : RolaNieznana;

        // Pozycje: klucz -> kody NazwaPolaWysylki (kilka kodów = suma pól, np. RZiS kalkulacyjny B+D+E).
        private static readonly string[] BilansKodyStandardowy =
        {
            "Aktywa_A_I", "Aktywa_B_I", "Aktywa_B_II", "Aktywa_B_III_1_C", "Aktywa_B_IV", "Pasywa_B", "Pasywa_B_II", "Pasywa_B_III",
        };

        private static readonly string[] BilansKodyMale =
        {
            "Aktywa_A_I", "Aktywa_B_I", "Aktywa_B_II", "Aktywa_B_III_A_1", "Aktywa_B_IV", "Pasywa_B", "Pasywa_B_II", "Pasywa_B_III",
        };

        // kolejność jak w RzisKlucze: przychody netto, poz. przychody op., przychody fin., koszty dz. op., poz. koszty op., koszty fin., podatek, wynik
        private static readonly string[][] RzisKodyPorownawczyStandardowy =
        {
            new[] { "A" }, new[] { "D" }, new[] { "G" }, new[] { "B" }, new[] { "E" }, new[] { "H" }, new[] { "J" }, new[] { "L" },
        };

        private static readonly string[][] RzisKodyPorownawczyMale =
        {
            new[] { "A" }, new[] { "D" }, new[] { "F" }, new[] { "B" }, new[] { "E" }, new[] { "G" }, new[] { "I" }, new[] { "J" },
        };

        private static readonly string[][] RzisKodyKalkulacyjny =
        {
            new[] { "A" }, new[] { "G" }, new[] { "J" }, new[] { "B", "D", "E" }, new[] { "H" }, new[] { "K" }, new[] { "M" }, new[] { "O" },
        };

        /// <summary>Pole definicji sprawozdania (DefinicjePolSprawozdanFinansowych2).</summary>
        public sealed class Pole
        {
            public int Id { get; set; }
            public string Kod { get; set; }
            public int Kolejnosc { get; set; }
        }

        /// <summary>Wyliczone sprawozdanie do wyboru pary.</summary>
        public sealed class Kandydat
        {
            public int Id { get; set; }
            public bool CzyBilans { get; set; }
            public int OkresObrachunkowyId { get; set; }
            public bool PelnyOkres { get; set; }
            public bool Flaga { get; set; }
            public DateTime DataWyliczenia { get; set; }
        }

        /// <summary>Wysyłka e-sprawozdania z podpiętymi wyliczonymi sprawozdaniami (z danego roku).</summary>
        public sealed class Wysylka
        {
            public int Id { get; set; }
            public DateTime DataSporzadzenia { get; set; }
            public List<int> WyliczoneIds { get; set; } = new();
        }

        public sealed class Para
        {
            public int? BilansId { get; set; }
            public int? RzisId { get; set; }
            public int? WysylkaId { get; set; }
        }

        // ---- odmiany ----

        private static bool Zawiera(string tekst, string fragment) =>
            tekst != null && tekst.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>Odmiana wg nazwy definicji sprawozdania (nazwy systemowe Nexo/Rewizor).</summary>
        public static string RozpoznajOdmiane(bool czyBilans, string nazwaDefinicji)
        {
            if (Zawiera(nazwaDefinicji, "mikrojednostek")) return czyBilans ? BilansMikro : RzisMikro;
            if (Zawiera(nazwaDefinicji, "pożytku publicznego")) return czyBilans ? BilansOpp : RzisOpp;

            if (czyBilans)
            {
                if (Zawiera(nazwaDefinicji, "estoński")) return BilansCitEstonski;
                if (Zawiera(nazwaDefinicji, "małych jednostek")) return BilansMale;
                if (Zawiera(nazwaDefinicji, "standardowy")) return BilansStandardowy;
                return Inny;
            }

            if (Zawiera(nazwaDefinicji, "kalkulacyjny") && Zawiera(nazwaDefinicji, "standardowy")) return RzisKalkulacyjnyStandardowy;
            if (Zawiera(nazwaDefinicji, "porównawczy") && Zawiera(nazwaDefinicji, "małych jednostek")) return RzisPorownawczyMale;
            if (Zawiera(nazwaDefinicji, "porównawczy") && Zawiera(nazwaDefinicji, "standardowy")) return RzisPorownawczyStandardowy;
            return Inny;
        }

        public static bool CzyObslugiwanaOdmiana(bool czyBilans, string odmiana) =>
            KodyPozycji(czyBilans, odmiana) != null;

        /// <summary>Klucz pozycji -> kody pól (jeden kod lub kilka do zsumowania). null, gdy odmiana nieobsługiwana.</summary>
        public static IReadOnlyDictionary<string, string[]> KodyPozycji(bool czyBilans, string odmiana)
        {
            if (czyBilans)
            {
                string[] kody = odmiana switch
                {
                    BilansStandardowy or BilansCitEstonski => BilansKodyStandardowy,
                    BilansMale => BilansKodyMale,
                    _ => null,
                };
                return kody == null ? null : Zip(BilansKlucze, kody.Select(k => new[] { k }).ToArray());
            }

            string[][] rzis = odmiana switch
            {
                RzisPorownawczyStandardowy => RzisKodyPorownawczyStandardowy,
                RzisPorownawczyMale => RzisKodyPorownawczyMale,
                RzisKalkulacyjnyStandardowy => RzisKodyKalkulacyjny,
                _ => null,
            };
            return rzis == null ? null : Zip(RzisKlucze, rzis);
        }

        private static Dictionary<string, string[]> Zip(string[] klucze, string[][] kody)
        {
            var map = new Dictionary<string, string[]>();
            for (int i = 0; i < klucze.Length; i++) map[klucze[i]] = kody[i];
            return map;
        }

        /// <summary>
        /// Kwoty pozycji jednego sprawozdania: dla każdego klucza odmiany pole szukane po kodzie (przy powtórzeniu kodu bierze
        /// pole o najniższej kolejności), wartość = suma pól z danej kolumny (bieżąca/poprzednia); brak wartości = null.
        /// <paramref name="wartosci"/>: (id pola, rola kolumny) -> wartość. Gdy odmiana nieobsługiwana - wszystkie klucze z null.
        /// </summary>
        public static Dictionary<string, (decimal? Biezacy, decimal? Poprzedni)> WyliczKwoty(
            bool czyBilans, string odmiana, IReadOnlyList<Pole> pola, IReadOnlyDictionary<(int PoleId, string Rola), decimal?> wartosci)
        {
            var wynik = new Dictionary<string, (decimal?, decimal?)>();
            var kody = KodyPozycji(czyBilans, odmiana);
            foreach (string klucz in czyBilans ? BilansKlucze : RzisKlucze)
            {
                if (kody == null || !kody.TryGetValue(klucz, out string[] kodyPozycji))
                {
                    wynik[klucz] = (null, null);
                    continue;
                }

                decimal? biezacy = null, poprzedni = null;
                bool komplet = true;
                var znalezione = new List<Pole>();
                foreach (string kod in kodyPozycji)
                {
                    var pole = pola.Where(p => string.Equals(p.Kod, kod, StringComparison.Ordinal)).OrderBy(p => p.Kolejnosc).FirstOrDefault();
                    if (pole == null) { komplet = false; break; }
                    znalezione.Add(pole);
                }

                if (komplet)
                {
                    biezacy = Suma(znalezione, wartosci, RolaBiezacy);
                    poprzedni = Suma(znalezione, wartosci, RolaPoprzedni);
                }
                wynik[klucz] = (biezacy, poprzedni);
            }
            return wynik;
        }

        private static decimal? Suma(List<Pole> pola, IReadOnlyDictionary<(int PoleId, string Rola), decimal?> wartosci, string rola)
        {
            decimal? suma = null;
            foreach (var pole in pola)
            {
                if (wartosci.TryGetValue((pole.Id, rola), out decimal? v) && v != null) suma = (suma ?? 0m) + v.Value;
            }
            return suma;
        }

        // ---- para domyślna ----

        /// <summary>
        /// Para domyślna: (a) najnowsza wysyłka e-sprawozdania (wg daty sporządzenia, potem Id) mająca i bilans, i RZiS - z niej
        /// najnowsze Id; (b) gdy żadna wysyłka nie ma pary: najnowszy bilans pełnego okresu (z flagą ważniejszy, potem data wyliczenia,
        /// potem Id) i RZiS z tego samego okresu obrachunkowego (flaga, najbliższa data wyliczenia, Id); bez bilansu - sam RZiS.
        /// </summary>
        public static Para WybierzPare(IReadOnlyList<Kandydat> sprawozdania, IReadOnlyList<Wysylka> wysylki)
        {
            var byId = sprawozdania.ToDictionary(s => s.Id);

            foreach (var w in wysylki.OrderByDescending(w => w.DataSporzadzenia).ThenByDescending(w => w.Id))
            {
                var powiazane = w.WyliczoneIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
                var bilanse = powiazane.Where(s => s.CzyBilans).OrderByDescending(s => s.Id).ToList();
                var rzisy = powiazane.Where(s => !s.CzyBilans).OrderByDescending(s => s.Id).ToList();
                if (bilanse.Count > 0 && rzisy.Count > 0)
                {
                    return new Para { BilansId = bilanse[0].Id, RzisId = rzisy[0].Id, WysylkaId = w.Id };
                }
            }

            var pelne = sprawozdania.Where(s => s.PelnyOkres).ToList();
            var bilans = pelne.Where(s => s.CzyBilans)
                .OrderByDescending(s => s.Flaga).ThenByDescending(s => s.DataWyliczenia).ThenByDescending(s => s.Id).FirstOrDefault();
            Kandydat rzis;
            if (bilans != null)
            {
                rzis = pelne.Where(s => !s.CzyBilans && s.OkresObrachunkowyId == bilans.OkresObrachunkowyId)
                    .OrderByDescending(s => s.Flaga)
                    .ThenBy(s => Math.Abs((s.DataWyliczenia - bilans.DataWyliczenia).TotalSeconds))
                    .ThenByDescending(s => s.Id).FirstOrDefault();
            }
            else
            {
                rzis = pelne.Where(s => !s.CzyBilans)
                    .OrderByDescending(s => s.Flaga).ThenByDescending(s => s.DataWyliczenia).ThenByDescending(s => s.Id).FirstOrDefault();
            }
            return new Para { BilansId = bilans?.Id, RzisId = rzis?.Id };
        }

        // ---- kontynuacja działalności ----

        /// <summary>
        /// Wprowadzenie e-sprawozdania ma dwa znaczniki: "sporządzono przy założeniu kontynuacji" i "nie istnieją okoliczności
        /// wskazujące na zagrożenie kontynuowania" (drugi, <paramref name="brakOkolicznosci"/>). Zagrożona = NIE (brak okoliczności)
        /// albo wypełniony opis okoliczności; brak obu danych = null.
        /// </summary>
        public static bool? KontynuacjaZagrozona(bool? brakOkolicznosci, string opisZagrozenia)
        {
            if (brakOkolicznosci != null) return !brakOkolicznosci.Value;
            return string.IsNullOrWhiteSpace(opisZagrozenia) ? null : true;
        }
    }
}
