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

        // Nowe pozycje (etap 2a). Bilans: kapitały, rzeczowe aktywa trwałe, kredyty i pożyczki. RZiS (tylko wariant porównawczy): koszty rodzajowe.
        public static readonly string[] BilansKluczeNowe =
        {
            "kapital_wlasny", "kapital_podstawowy", "kapital_zapasowy", "kapital_z_aktualizacji_wyceny", "pozostale_kapitaly_rezerwowe",
            "wynik_lat_ubieglych", "rzeczowe_aktywa_trwale", "srodki_trwale", "srodki_trwale_w_budowie",
            "kredyty_i_pozyczki_dlugoterminowe", "kredyty_i_pozyczki_krotkoterminowe",
        };

        public static readonly string[] RzisKluczeNowe =
        {
            "amortyzacja", "zuzycie_materialow_i_energii", "uslugi_obce", "podatki_i_oplaty", "wynagrodzenia", "ubezpieczenia_spoleczne",
            "pozostale_koszty_rodzajowe", "wartosc_sprzedanych_towarow", "odsetki_koszty",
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

        // Nowe pozycje: klucz -> kod NazwaPolaWysylki. Brak klucza w mapie = odmiana nie ma takiej pozycji (null).
        // Kody zweryfikowane na bazach: JURKOP/LEKSO/EMTRIBUTUM (standardowy), ROLMAX (małe), FILES (RZiS małe).
        private static readonly Dictionary<string, string> BilansNoweStandardowy = new()
        {
            ["kapital_wlasny"] = "Pasywa_A", ["kapital_podstawowy"] = "Pasywa_A_I", ["kapital_zapasowy"] = "Pasywa_A_II",
            ["kapital_z_aktualizacji_wyceny"] = "Pasywa_A_III", ["pozostale_kapitaly_rezerwowe"] = "Pasywa_A_IV", ["wynik_lat_ubieglych"] = "Pasywa_A_V",
            ["rzeczowe_aktywa_trwale"] = "Aktywa_A_II", ["srodki_trwale"] = "Aktywa_A_II_1", ["srodki_trwale_w_budowie"] = "Aktywa_A_II_2",
            ["kredyty_i_pozyczki_dlugoterminowe"] = "Pasywa_B_II_3_A", ["kredyty_i_pozyczki_krotkoterminowe"] = "Pasywa_B_III_3_A",
        };

        private static readonly Dictionary<string, string> BilansNoweMale = new(BilansNoweStandardowy)
        {
            ["kredyty_i_pozyczki_dlugoterminowe"] = "Pasywa_B_II_1", ["kredyty_i_pozyczki_krotkoterminowe"] = "Pasywa_B_III_A",
        };

        private static readonly Dictionary<string, string> RzisNowePorownawczyStandardowy = new()
        {
            ["amortyzacja"] = "B_I", ["zuzycie_materialow_i_energii"] = "B_II", ["uslugi_obce"] = "B_III", ["podatki_i_oplaty"] = "B_IV",
            ["wynagrodzenia"] = "B_V", ["ubezpieczenia_spoleczne"] = "B_VI", ["pozostale_koszty_rodzajowe"] = "B_VII",
            ["wartosc_sprzedanych_towarow"] = "B_VIII", ["odsetki_koszty"] = "H_I",
        };

        // RZiS małych jednostek: bez podatków i opłat oraz wartości sprzedanych towarów (wchodzą do "Pozostałe koszty").
        private static readonly Dictionary<string, string> RzisNowePorownawczyMale = new()
        {
            ["amortyzacja"] = "B_I", ["zuzycie_materialow_i_energii"] = "B_II", ["uslugi_obce"] = "B_III",
            ["wynagrodzenia"] = "B_IV", ["ubezpieczenia_spoleczne"] = "B_V", ["pozostale_koszty_rodzajowe"] = "B_VI", ["odsetki_koszty"] = "G_I",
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

        /// <summary>Nowe pozycje: klucz -> kod pola (tylko te, które odmiana ma). Pusty słownik dla kalkulacyjnego RZiS; null dla nieobsługiwanej odmiany.</summary>
        public static IReadOnlyDictionary<string, string[]> KodyPozycjiNowe(bool czyBilans, string odmiana)
        {
            Dictionary<string, string> kody;
            if (czyBilans)
            {
                kody = odmiana switch
                {
                    BilansStandardowy or BilansCitEstonski => BilansNoweStandardowy,
                    BilansMale => BilansNoweMale,
                    _ => null,
                };
            }
            else
            {
                kody = odmiana switch
                {
                    RzisPorownawczyStandardowy => RzisNowePorownawczyStandardowy,
                    RzisPorownawczyMale => RzisNowePorownawczyMale,
                    RzisKalkulacyjnyStandardowy => new Dictionary<string, string>(),
                    _ => null,
                };
            }
            return kody?.ToDictionary(k => k.Key, k => new[] { k.Value });
        }

        /// <summary>Wszystkie kody pól potrzebne do odczytu kwot odmiany (stare + nowe pozycje).</summary>
        public static IReadOnlyCollection<string> WszystkieKody(bool czyBilans, string odmiana)
        {
            var kody = new HashSet<string>(StringComparer.Ordinal);
            var stare = KodyPozycji(czyBilans, odmiana);
            if (stare != null) foreach (string k in stare.Values.SelectMany(v => v)) kody.Add(k);
            var nowe = KodyPozycjiNowe(czyBilans, odmiana);
            if (nowe != null) foreach (string k in nowe.Values.SelectMany(v => v)) kody.Add(k);
            return kody;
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
            var kody = KodyPozycji(czyBilans, odmiana)?.ToDictionary(k => k.Key, k => k.Value);
            var nowe = KodyPozycjiNowe(czyBilans, odmiana);
            if (kody != null && nowe != null) foreach (var n in nowe) kody[n.Key] = n.Value;
            foreach (string klucz in czyBilans ? BilansKlucze.Concat(BilansKluczeNowe) : RzisKlucze.Concat(RzisKluczeNowe))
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
        /// Wprowadzenie e-sprawozdania ma dwa znaczniki: "sporządzono przy założeniu kontynuacji" i drugi
        /// (<c>ZalozenieKontynuacji2</c>, <paramref name="znacznikZagrozenia"/>) = "istnieją okoliczności wskazujące na zagrożenie
        /// kontynuowania". Potwierdzone na 205 bazach produkcyjnych: prawie wszędzie 0 bez opisu, a 3 wprowadzenia z 1 mają wypełniony
        /// opis okoliczności (m.in. spółka w likwidacji). Zagrożona = wartość znacznika; gdy znacznika brak - true przy wypełnionym
        /// opisie, inaczej null.
        /// </summary>
        public static bool? KontynuacjaZagrozona(bool? znacznikZagrozenia, string opisZagrozenia)
        {
            if (znacznikZagrozenia != null) return znacznikZagrozenia.Value;
            return string.IsNullOrWhiteSpace(opisZagrozenia) ? null : true;
        }

        // ---- środki trwałe na kontach 010/011 i 070/071 ----

        // Plany kont w bazach Nexo: środki trwałe to 010 albo 011, umorzenie 070 albo 071 (JURKOP: 011/071, LEKSO: 010/071).
        public static readonly string[] KontaSrodkowTrwalych = { "010", "011" };
        public static readonly string[] KontaUmorzenia = { "070", "071" };

        /// <summary>Zagregowane zapisy konta: typ dokumentu (1 dekret, 2 PK, 3 BO, 4 korekta BO), miesiąc 13, czy data zapisu w okresie sprawozdania.</summary>
        public sealed class ZapisKonta
        {
            public int Typ { get; set; }
            public bool TrzynastyMiesiac { get; set; }
            public bool WOkresie { get; set; }
            public decimal Wn { get; set; }
            public decimal Ma { get; set; }
        }

        public sealed class WynikKonta
        {
            /// <summary>Suma Wn dekretów i PK w okresie (bez BO, korekty BO i miesiąca 13).</summary>
            public decimal ObrotyWn { get; set; }
            public decimal ObrotyMa { get; set; }
            /// <summary>Saldo Wn - Ma wszystkich zapisów (z BO) do końca okresu.</summary>
            public decimal Saldo { get; set; }
            public bool SaZapisy { get; set; }
        }

        public static WynikKonta LiczKonto(IEnumerable<ZapisKonta> zapisy)
        {
            var wynik = new WynikKonta();
            foreach (var z in zapisy)
            {
                wynik.SaZapisy = true;
                wynik.Saldo += z.Wn - z.Ma;
                if ((z.Typ == 1 || z.Typ == 2) && !z.TrzynastyMiesiac && z.WOkresie)
                {
                    wynik.ObrotyWn += z.Wn;
                    wynik.ObrotyMa += z.Ma;
                }
            }
            return wynik;
        }

        // ---- zatrudnienie średnioroczne (Gratyfikant) ----

        /// <summary>Umowa o pracę (lub aneks) z Gratyfikanta. <see cref="UmowaGlownaId"/> = null dla umowy głównej.</summary>
        public sealed class UmowaPracy
        {
            public int Id { get; set; }
            public int? UmowaGlownaId { get; set; }
            public DateTime? PierwszyDzien { get; set; }
            public DateTime? OstatniDzien { get; set; }
            public bool Rozwiazana { get; set; }
            public DateTime? DataRozwiazania { get; set; }
        }

        /// <summary>Wiersz kalendarza wymiaru etatu umowy (od daty obowiązuje Licznik/Mianownik).</summary>
        public sealed class EtatUmowy
        {
            public int UmowaId { get; set; }
            public DateTime DataOd { get; set; }
            public int Lp { get; set; }
            public decimal Licznik { get; set; }
            public decimal Mianownik { get; set; }
        }

        /// <summary>
        /// Zatrudnienie średnioroczne w etatach = średnia z wszystkich dni roku sumy wymiarów etatu umów o pracę obowiązujących
        /// w danym dniu. W dniu liczy się z każdego ciągu umowa + aneksy najnowsza obowiązująca (po dacie początku, potem Id); umowa
        /// obowiązuje, gdy dzień mieści się między pierwszym a ostatnim dniem i nie jest po dacie rozwiązania. Etat: najpóźniejszy wiersz
        /// kalendarza z datą od &lt;= dzień (najpierw wiersze samej umowy, potem pozostałych z ciągu). null, gdy brak umów o pracę.
        /// Sprawdzone: LEKSO 2025 = 13,44 (zgodnie z dokumentem biura); JURKOP 2025 = 1,22 (dokument: 1,21).
        /// </summary>
        public static decimal? ZatrudnienieSrednioroczne(int rok, IReadOnlyList<UmowaPracy> umowy, IReadOnlyList<EtatUmowy> etaty)
        {
            if (umowy == null || umowy.Count == 0) return null;

            int Root(UmowaPracy u) => u.UmowaGlownaId ?? u.Id;
            var etatyUmowy = (etaty ?? new List<EtatUmowy>()).GroupBy(e => e.UmowaId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.DataOd).ThenBy(e => e.Lp).ToList());
            var ciagi = umowy.GroupBy(Root).ToDictionary(g => g.Key, g => g.ToList());

            decimal Etat(UmowaPracy u, DateTime dzien)
            {
                EtatUmowy wiersz = null;
                if (etatyUmowy.TryGetValue(u.Id, out var wlasne)) wiersz = wlasne.FirstOrDefault(e => e.DataOd.Date <= dzien);
                if (wiersz == null)
                {
                    wiersz = ciagi[Root(u)].Where(c => etatyUmowy.ContainsKey(c.Id)).SelectMany(c => etatyUmowy[c.Id])
                        .Where(e => e.DataOd.Date <= dzien).OrderByDescending(e => e.DataOd).ThenBy(e => e.Lp).FirstOrDefault();
                }
                return wiersz == null || wiersz.Mianownik == 0m ? 0m : wiersz.Licznik / wiersz.Mianownik;
            }

            bool Obowiazuje(UmowaPracy u, DateTime dzien) =>
                u.PierwszyDzien != null && u.PierwszyDzien.Value.Date <= dzien
                && (u.OstatniDzien == null || u.OstatniDzien.Value.Date >= dzien)
                && (!u.Rozwiazana || u.DataRozwiazania == null || u.DataRozwiazania.Value.Date >= dzien);

            decimal suma = 0m;
            int dni = 0;
            for (DateTime dzien = new(rok, 1, 1); dzien.Year == rok; dzien = dzien.AddDays(1))
            {
                foreach (var ciag in ciagi.Values)
                {
                    var aktualna = ciag.Where(u => Obowiazuje(u, dzien))
                        .OrderByDescending(u => u.PierwszyDzien).ThenByDescending(u => u.Id).FirstOrDefault();
                    if (aktualna != null) suma += Etat(aktualna, dzien);
                }
                dni++;
            }
            return Math.Round(suma / dni, 2, MidpointRounding.AwayFromZero);
        }
    }
}
