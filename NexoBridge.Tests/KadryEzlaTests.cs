using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using InsERT.Moria.Kadry.Duze.Ked_zla.Schemas;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Pobieranie e-ZLA: okno dat, mapowanie statusow ZUS, parsowanie odpowiedzi na model, brak kodow chorob i danych logowania.
    // Bez prawdziwego ZUS i bez SQL (SQL i usluga ZUS sprawdzane na zywo w NexoBridgeKonsola i na firmie testowej).
    public class KadryEzlaTests
    {
        private static readonly DateTime Today = new DateTime(2026, 11, 23);
        private const string SecretDiseaseCode = "J11.1-SEKRET";

        private static EzlaZusRaportPaczka Paczka(string date, int size = 10)
            => new EzlaZusRaportPaczka { DataWygenerowania = DateTime.Parse(date), Zawartosc = new byte[size] };

        private static raportEzla Raport(IEnumerable<raportEzlaDokumentyEzla> leaves = null, IEnumerable<raportEzlaDokumentyEzlaK> cancellations = null)
            => new raportEzla
            {
                dokumentyEzla = (leaves ?? Enumerable.Empty<raportEzlaDokumentyEzla>()).ToList(),
                dokumentyEzlaK = (cancellations ?? Enumerable.Empty<raportEzlaDokumentyEzlaK>()).ToList(),
            };

        private static raportEzlaDokumentyEzla Leave(string pesel = "90010112345", string czyAnulowane = "N", string hospitalFrom = null, string hospitalTo = null)
            => new raportEzlaDokumentyEzla
            {
                daneUbezpieczonego = new raportEzlaDokumentyEzlaDaneUbezpieczonego
                {
                    imie = "Jan",
                    nazwisko = "Kowalski",
                    identyfikator = new raportEzlaDokumentyEzlaDaneUbezpieczonegoIdentyfikator { typ = "P", wartosc = pesel },
                },
                daneDokumentu = new raportEzlaDokumentyEzlaDaneDokumentu
                {
                    seria = "AB",
                    numer = "1234567",
                    status = "1",
                    dataWystawienia = new DateTime(2026, 11, 20),
                    okresZwolnienia = new raportEzlaDokumentyEzlaDaneDokumentuOkresZwolnienia { dataOd = new DateTime(2026, 11, 20), dataDo = new DateTime(2026, 11, 27) },
                    okresWSzpitalu = new raportEzlaDokumentyEzlaDaneDokumentuOkresWSzpitalu { dataOd = hospitalFrom, dataDo = hospitalTo },
                    kodChorobyA = SecretDiseaseCode,
                    kodChorobyB = SecretDiseaseCode,
                    czyAnulowane = czyAnulowane,
                    wskazaniaLekarskie = "O",
                    kodPokrewienstwa = "",
                },
            };

        private static EzlaZusOdpowiedz Sukces(params EzlaZusRaportPaczka[] paczki)
            => new EzlaZusOdpowiedz { Kod = "0", Opis = "SUKCES", Raporty = paczki.ToList() };

        private static KadryEzlaPobierzResponse Build(EzlaZusOdpowiedz zus, Func<byte[], raportEzla> parse = null)
            => KadryEzlaMapper.BuildResponse("Nexo_X", "1234567890", "abc", new DateTime(2026, 10, 25), zus, parse ?? (_ => Raport()));

        // ---- okno dat ----

        [Fact]
        public void ResolveDateFrom_BrakDaty_DzisMinus29()
            => Assert.Equal(new DateTime(2026, 10, 25), KadryEzlaMapper.ResolveDateFrom(null, Today));

        [Fact]
        public void ResolveDateFrom_ZaStaraData_PrzycinanaDoDzisMinus29()
            => Assert.Equal(new DateTime(2026, 10, 25), KadryEzlaMapper.ResolveDateFrom(new DateTime(2026, 1, 1), Today));

        [Fact]
        public void ResolveDateFrom_DataZOkna_BezZmian()
            => Assert.Equal(new DateTime(2026, 11, 10), KadryEzlaMapper.ResolveDateFrom(new DateTime(2026, 11, 10, 13, 0, 0), Today));

        [Fact]
        public void ResolveDateFrom_DataZPrzyszlosci_PrzycinanaDoDzis()
            => Assert.Equal(Today, KadryEzlaMapper.ResolveDateFrom(new DateTime(2027, 1, 1), Today));

        [Theory]
        [InlineData("2026-11-05", true)]
        [InlineData("05.11.2026", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void TryParseDate_TylkoRRRRMMDD(string text, bool ok)
            => Assert.Equal(ok, KadryEzlaMapper.TryParseDate(text, out _));

        // ---- mapowanie statusow ----

        [Fact]
        public void MapLoginStatus_Kod0_Ok()
            => Assert.Equal(KadryEzlaLoginStatus.Ok, KadryEzlaMapper.MapLoginStatus(new EzlaZusOdpowiedz { Kod = "0" }));

        [Theory]
        [InlineData("101")]
        [InlineData("100")]
        [InlineData("500")]
        public void MapLoginStatus_InnyKod_BladZus(string kod)
            => Assert.Equal(KadryEzlaLoginStatus.ZusError, KadryEzlaMapper.MapLoginStatus(new EzlaZusOdpowiedz { Kod = kod, Opis = "x" }));

        [Fact]
        public void MapLoginStatus_BrakOdpowiedziLubWyjatek_Blad()
        {
            Assert.Equal(KadryEzlaLoginStatus.Error, KadryEzlaMapper.MapLoginStatus(null));
            Assert.Equal(KadryEzlaLoginStatus.Error, KadryEzlaMapper.MapLoginStatus(new EzlaZusOdpowiedz()));
            Assert.Equal(KadryEzlaLoginStatus.Error, KadryEzlaMapper.MapLoginStatus(new EzlaZusOdpowiedz { Kod = "0", WyjatekTyp = "WebException" }));
        }

        [Fact]
        public void BuildResponse_BladZus_ZwracaKodIOpisBezRaportow()
        {
            var zus = new EzlaZusOdpowiedz { Kod = "101", Opis = "Niepoprawny login", Raporty = { Paczka("2026-11-23") } };
            var r = Build(zus);
            Assert.Equal(KadryEzlaLoginStatus.ZusError, r.LoginStatus);
            Assert.Equal("101", r.ZusCode);
            Assert.Equal("Niepoprawny login", r.ZusDescription);
            Assert.Empty(r.Reports);
        }

        [Fact]
        public void BuildResponse_Wyjatek_StatusErrorZKomunikatemBezTresciWyjatku()
        {
            var r = Build(new EzlaZusOdpowiedz { WyjatekTyp = "WebException" });
            Assert.Equal(KadryEzlaLoginStatus.Error, r.LoginStatus);
            Assert.Contains("WebException", r.Message);
            Assert.Null(r.ZusCode);
        }

        [Fact]
        public void BuildResponse_DlugiOpisZus_JestObcinany()
        {
            var r = Build(new EzlaZusOdpowiedz { Kod = "999", Opis = new string('x', 5000) });
            Assert.Equal(KadryEzlaMapper.MaxDescriptionLength, r.ZusDescription.Length);
        }

        // ---- parsowanie odpowiedzi ----

        [Fact]
        public void BuildResponse_PustyRaport_SukcesBezZwolnien()
        {
            var r = Build(Sukces(Paczka("2026-11-23")));
            Assert.Equal(KadryEzlaLoginStatus.Ok, r.LoginStatus);
            Assert.Single(r.Reports);
            Assert.True(r.Reports[0].Parsed);
            Assert.Equal("2026-11-23T00:00:00", r.Reports[0].GeneratedAt);
            Assert.Empty(r.Leaves);
        }

        [Fact]
        public void BuildResponse_BrakRaportow_SukcesZPustaListA()
        {
            var r = Build(Sukces());
            Assert.Equal(KadryEzlaLoginStatus.Ok, r.LoginStatus);
            Assert.Empty(r.Reports);
        }

        [Fact]
        public void BuildResponse_Zwolnienie_MapujePolaIFlagi()
        {
            var r = Build(Sukces(Paczka("2026-11-23")), _ => Raport(new[] { Leave(hospitalFrom: "2026-11-21", hospitalTo: "2026-11-23") }));
            var l = Assert.Single(r.Leaves);
            Assert.Equal("AB", l.Series);
            Assert.Equal("1234567", l.Number);
            Assert.Equal("2026-11-20", l.IssueDate);
            Assert.Equal("2026-11-20", l.DateFrom);
            Assert.Equal("2026-11-27", l.DateTo);
            Assert.True(l.InHospital);
            Assert.Equal("2026-11-21", l.HospitalFrom);
            Assert.Equal("2026-11-23", l.HospitalTo);
            Assert.False(l.Cancelled);
            Assert.Equal("90010112345", l.Pesel);
            Assert.Equal("Kowalski", l.LastName);
            Assert.Null(l.RelationshipCode);
            Assert.Null(l.EmployeeId);
            Assert.Equal(1, r.Reports[0].LeavesCount);
        }

        [Fact]
        public void BuildResponse_BezSzpitala_FlagaFalse()
        {
            var r = Build(Sukces(Paczka("2026-11-23")), _ => Raport(new[] { Leave(hospitalFrom: "", hospitalTo: null) }));
            Assert.False(r.Leaves[0].InHospital);
            Assert.Null(r.Leaves[0].HospitalFrom);
        }

        [Theory]
        [InlineData("T", true)]
        [InlineData("tak", true)]
        [InlineData("1", true)]
        [InlineData("true", true)]
        [InlineData("N", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsTrue_RozpoznajeFlagiZus(string value, bool expected)
            => Assert.Equal(expected, KadryEzlaMapper.IsTrue(value));

        [Fact]
        public void BuildResponse_ZwolnienieAnulowane_FlagaCancelled()
        {
            var r = Build(Sukces(Paczka("2026-11-23")), _ => Raport(new[] { Leave(czyAnulowane: "T") }));
            Assert.True(r.Leaves[0].Cancelled);
        }

        [Fact]
        public void BuildResponse_AnulowanieISkrocenie_TrafiaDoListyAnulowan()
        {
            var k = new raportEzlaDokumentyEzlaK
            {
                daneDokumentu = new raportEzlaDokumentyEzlaKDaneDokumentu { seria = "AB", numer = "1234567", dataZwolnieniaDo = new DateTime(2026, 11, 24) },
            };
            var r = Build(Sukces(Paczka("2026-11-23")), _ => Raport(cancellations: new[] { k }));
            var c = Assert.Single(r.Cancellations);
            Assert.Equal("AB", c.Series);
            Assert.Equal("1234567", c.Number);
            Assert.Equal("2026-11-24", c.LeaveTo);
            Assert.Equal(1, r.Reports[0].CancellationsCount);
        }

        [Fact]
        public void BuildResponse_IdentyfikatorInnyNizPesel_NieJestPeselem()
        {
            var leave = Leave();
            leave.daneUbezpieczonego.identyfikator.typ = "1"; // np. dowod/paszport
            var r = Build(Sukces(Paczka("2026-11-23")), _ => Raport(new[] { leave }));
            Assert.Null(r.Leaves[0].Pesel);
        }

        [Fact]
        public void BuildResponse_BladJednejPaczki_OznaczaRaportIKontynuuje()
        {
            int call = 0;
            var r = Build(Sukces(Paczka("2026-11-22"), Paczka("2026-11-23")), _ =>
            {
                if (call++ == 0) throw new InvalidOperationException("zle haslo do paczki SEKRET-HASLO");
                return Raport(new[] { Leave() });
            });
            Assert.Equal(2, r.Reports.Count);
            Assert.False(r.Reports[0].Parsed);
            Assert.True(r.Reports[1].Parsed);
            Assert.Single(r.Leaves);
            Assert.Single(r.Warnings);
            Assert.DoesNotContain("SEKRET-HASLO", JsonSerializer.Serialize(r)); // tresc wyjatku nie wycieka
        }

        // ---- brak kodow chorob i danych logowania ----

        [Fact]
        public void Odpowiedz_NieZawieraKoduChoroby()
        {
            var r = Build(Sukces(Paczka("2026-11-23")), _ => Raport(new[] { Leave() }));
            Assert.DoesNotContain(SecretDiseaseCode, JsonSerializer.Serialize(r));
        }

        [Fact]
        public void ModeleOdpowiedzi_NieMajaPolaNaKodChorobyLoginIHaslo()
        {
            var types = new[]
            {
                typeof(KadryEzlaPobierzResponse), typeof(KadryEzlaReport), typeof(KadryEzlaLeave), typeof(KadryEzlaCancellation),
            };
            var names = types.SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)).Select(p => p.Name.ToLowerInvariant()).ToList();
            Assert.DoesNotContain(names, n => n.Contains("choroby") || n.Contains("disease") || n.Contains("diagnos"));
            Assert.DoesNotContain(names, n => n.Contains("haslo") || n.Contains("password"));
            Assert.DoesNotContain(names, n => n.Contains("login") && n != "loginstatus" && n != "loginhash"); // sam login nigdy nie wychodzi
        }

        // ---- skrot loginu ----

        [Fact]
        public void HashLogin_Stabilny_BezRozroznianiaWielkosciLiter_IBezLoginu()
        {
            string h1 = KadryEzlaMapper.HashLogin("BiuroLogin");
            Assert.Equal(h1, KadryEzlaMapper.HashLogin("  biurologin "));
            Assert.NotEqual(h1, KadryEzlaMapper.HashLogin("inny"));
            Assert.Equal(16, h1.Length);
            Assert.DoesNotContain("biurologin", h1, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void HashLogin_BrakLoginu_Null(string login)
            => Assert.Null(KadryEzlaMapper.HashLogin(login));

        // ---- pomijanie loginu po bledzie ----

        [Fact]
        public void ShouldSkipLogin_TylkoGdySkrotNaLiscie()
        {
            Assert.True(KadryEzlaMapper.ShouldSkipLogin("abc123", new[] { "ZZZ", "ABC123" }));
            Assert.False(KadryEzlaMapper.ShouldSkipLogin("abc123", new[] { "zzz" }));
            Assert.False(KadryEzlaMapper.ShouldSkipLogin("abc123", null));
            Assert.False(KadryEzlaMapper.ShouldSkipLogin(null, new[] { "abc123" }));
        }

        // ---- dopasowanie PESEL -> pracownik ----

        [Fact]
        public void ApplyMatches_UzupelniaPracownikaTylkoPrzyTrafieniu()
        {
            var leaves = new List<KadryEzlaLeave>
            {
                new KadryEzlaLeave { Pesel = "11111111111" },
                new KadryEzlaLeave { Pesel = "22222222222" },
                new KadryEzlaLeave { Pesel = null },
            };
            var found = new Dictionary<string, (int, string, string)> { ["11111111111"] = (42, "Anna", "Nowak") };
            KadryEzlaService.ApplyMatches(leaves, found);
            Assert.Equal(42, leaves[0].EmployeeId);
            Assert.Equal("Nowak", leaves[0].EmployeeLastName);
            Assert.Null(leaves[1].EmployeeId);
            Assert.Null(leaves[2].EmployeeId);
        }

        // ---- klucz API wymagany (odpowiedz zawiera PESEL-e) ----

        [Theory]
        [InlineData(null, false)]
        [InlineData("", false)]
        [InlineData("   ", false)]
        [InlineData("klucz", true)]
        public void IsApiKeyConfigured_WymagaNiepustegoKlucza(string value, bool expected)
            => Assert.Equal(expected, NexoBridge.API.KadryEzlaEndpoints.IsApiKeyConfigured(value));

        // ---- walidacja nazwy bazy ----

        [Theory]
        [InlineData("Nexo_EMTRIBUTUM SP. Z O.O", true)]
        [InlineData("master", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsValidDatabaseName_TylkoBazyNexo(string name, bool ok)
            => Assert.Equal(ok, KadryEzlaService.IsValidDatabaseName(name));
    }
}
