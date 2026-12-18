using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Kontrola RZiS i CIT (POST /api/kzm/finanse) - uzupelnienie KontrolaFinansowaLogicTests: stale z kontraktu,
    // granice walidacji, dopasowanie zapytan do parametrow i kontraktu, skladanie kont/RZiS na przypadkach brzegowych,
    // dokladny ksztalt JSON (nazwy pol, skala decimal, null, niezaleznosc od kultury, polskie znaki). Bez SQL i bez sieci.
    public class KontrolaFinansowaLogicEdgeTests
    {
        private static readonly Guid FnWn = new("0bad447c-121d-482f-9ea1-b24752d009a2");
        private static readonly Guid FnMa = new("7f110f5a-f942-4190-a9b8-8e97deb08c40");
        private static readonly Guid FnOther = new("9aa7d3e5-0000-0000-0000-000000000000");

        private static void WithCulture(string name, Action action)
        {
            var culture = CultureInfo.CurrentCulture;
            var uiCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo(name);
                CultureInfo.CurrentUICulture = new CultureInfo(name);
                action();
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = uiCulture;
            }
        }

        private static string Normalize(string sql) => Regex.Replace(sql, @"\s+", " ").Trim();

        // ---- stale zgodne z kontraktem

        [Fact]
        public void Constants_MatchContractLiterally()
        {
            Assert.Equal(Guid.Parse("0bad447c-121d-482f-9ea1-b24752d009a2"), KontrolaFinansowaLogic.FunctionSaldoWn);
            Assert.Equal(Guid.Parse("7f110f5a-f942-4190-a9b8-8e97deb08c40"), KontrolaFinansowaLogic.FunctionSaldoMa);
            Assert.Equal(Guid.Parse("91328b5c-c477-4f45-91c1-8bdb81e0c708"), KontrolaFinansowaLogic.ColumnCurrent);
            Assert.Equal("SALDO_WN", KontrolaFinansowaLogic.FunctionNameSaldoWn);
            Assert.Equal("SALDO_MA", KontrolaFinansowaLogic.FunctionNameSaldoMa);
            Assert.Equal("OTHER", KontrolaFinansowaLogic.FunctionNameOther);
            Assert.Equal("RZIS", KontrolaFinansowaLogic.KindRzis);
            Assert.Equal("CIT", KontrolaFinansowaLogic.KindCit);
            Assert.Equal(2, KontrolaFinansowaLogic.DefinitionTypeRzis);
            Assert.Equal(3, KontrolaFinansowaLogic.DefinitionTypeDeclaration);
            Assert.Equal("OK", KzfStatus.Ok);
            Assert.Equal("FAILED", KzfStatus.Failed);
            Assert.Equal("NOT_APPLICABLE", KzfStatus.NotApplicable);
        }

        [Fact]
        public void MaxClientDatabases_IsTheSameAsInKzm()
        {
            // Kontrakt: "limit liczby baz jak w KZM".
            Assert.Equal(KzmSqlService.MaxClientDatabases, KontrolaFinansowaLogic.MaxClientDatabases);
            Assert.Equal(KontrolaFinansowaLogic.MaxClientDatabases, KontrolaFinansowaSqlService.MaxClientDatabases);
        }

        // ---- walidacja zadania

        private static KzfReadRequest Req(int year, int month, int databases = 1) => new()
        {
            PeriodYear = year,
            PeriodMonth = month,
            ClientDatabases = Enumerable.Range(0, databases).Select(i => new KadryClientDatabase { Nip = "1", DatabaseName = "Nexo_X" + i }).ToList(),
        };

        [Theory]
        [InlineData(2000, 1)]
        [InlineData(2100, 12)]
        [InlineData(2026, 1)]
        [InlineData(2026, 12)]
        public void ValidateRequest_AcceptsBoundaryPeriods(int year, int month)
        {
            Assert.Null(KontrolaFinansowaLogic.ValidateRequest(Req(year, month)));
        }

        [Theory]
        [InlineData(-2026, 11)]
        [InlineData(2026, -1)]
        [InlineData(int.MinValue, 11)]
        [InlineData(2026, int.MaxValue)]
        [InlineData(int.MaxValue, int.MaxValue)]
        public void ValidateRequest_RejectsNegativeAndExtremePeriods(int year, int month)
        {
            Assert.NotNull(KontrolaFinansowaLogic.ValidateRequest(Req(year, month)));
        }

        [Fact]
        public void ValidateRequest_MessagesNameTheOffendingField()
        {
            string period = KontrolaFinansowaLogic.ValidateRequest(Req(2026, 13));
            string list = KontrolaFinansowaLogic.ValidateRequest(new KzfReadRequest { PeriodYear = 2026, PeriodMonth = 11, ClientDatabases = null });
            string tooMany = KontrolaFinansowaLogic.ValidateRequest(Req(2026, 11, KontrolaFinansowaLogic.MaxClientDatabases + 1));

            Assert.Contains("periodYear", period);
            Assert.Contains("periodMonth", period);
            Assert.Contains("clientDatabases", list);
            Assert.Contains("clientDatabases", tooMany);
            Assert.Contains(KontrolaFinansowaLogic.MaxClientDatabases.ToString(CultureInfo.InvariantCulture), tooMany);
        }

        [Fact]
        public void ValidateRequest_WrongPeriodWinsOverWrongList()
        {
            string message = KontrolaFinansowaLogic.ValidateRequest(new KzfReadRequest { PeriodYear = 1900, PeriodMonth = 1, ClientDatabases = null });

            Assert.Contains("periodYear", message);
        }

        [Fact]
        public void Request_DeserializesContractJsonLikeAspNetDoes()
        {
            const string json = @"{ ""periodYear"": 2026, ""periodMonth"": 11, ""unknown"": 1,
                ""clientDatabases"": [ { ""nip"": ""1234567890"", ""databaseName"": ""Nexo_Firma"" }, { ""nip"": null, ""databaseName"": ""Nexo_B"" } ] }";

            var request = JsonSerializer.Deserialize<KzfReadRequest>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

            Assert.Equal(2026, request.PeriodYear);
            Assert.Equal(11, request.PeriodMonth);
            Assert.Equal(2, request.ClientDatabases.Count);
            Assert.Equal("1234567890", request.ClientDatabases[0].Nip);
            Assert.Equal("Nexo_Firma", request.ClientDatabases[0].DatabaseName);
            Assert.Null(request.ClientDatabases[1].Nip);
            Assert.Null(KontrolaFinansowaLogic.ValidateRequest(request));
        }

        [Fact]
        public void Request_MissingFieldsDeserializeToRejectedRequest()
        {
            var noList = JsonSerializer.Deserialize<KzfReadRequest>(@"{ ""periodYear"": 2026, ""periodMonth"": 11 }", new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var empty = JsonSerializer.Deserialize<KzfReadRequest>("{}", new JsonSerializerOptions(JsonSerializerDefaults.Web));

            Assert.NotNull(KontrolaFinansowaLogic.ValidateRequest(noList));   // brak clientDatabases
            Assert.NotNull(KontrolaFinansowaLogic.ValidateRequest(empty));    // rok 0 / miesiac 0
        }

        [Fact]
        public void PlanEntries_NullEntriesAndBlankNamesStaySeparateFailedEntriesWithoutThrowing()
        {
            var list = new List<KadryClientDatabase>
            {
                null,
                new() { Nip = "2", DatabaseName = "   " },
                new() { Nip = "3", DatabaseName = "Nexo_A" },
                new() { Nip = "4", DatabaseName = null },
            };

            var result = KontrolaFinansowaLogic.PlanEntries(list);

            Assert.Equal(4, result.Count);
            Assert.Null(result[0].Client);                    // wpis null: osobny, bez klucza odczytu (ReadAsync daje FAILED)
            Assert.Null(result[0].ReadKey);
            Assert.Equal("2", result[1].Client.Nip);
            Assert.Null(result[1].ReadKey);
            Assert.Equal("NEXO_A", result[2].ReadKey);
            Assert.Equal("4", result[3].Client.Nip);
            Assert.Null(result[3].ReadKey);
        }

        [Fact]
        public void PlanEntries_SameDatabaseForTwoNipsGivesTwoEntriesWithTheSameReadKey()
        {
            var list = new List<KadryClientDatabase>
            {
                new() { Nip = "1111111111", DatabaseName = "Nexo_Wspolna" },
                new() { Nip = "2222222222", DatabaseName = "Nexo_Wspolna" },
            };

            var result = KontrolaFinansowaLogic.PlanEntries(list);

            Assert.Equal(new[] { "1111111111", "2222222222" }, result.Select(e => e.Client.Nip).ToArray());
            Assert.Single(result.Select(e => e.ReadKey).Distinct());
        }

        [Fact]
        public void PlanEntries_EmptyInputGivesEmptyList()
        {
            Assert.Empty(KontrolaFinansowaLogic.PlanEntries(new List<KadryClientDatabase>()));
        }

        [Theory]
        [InlineData("Nexo_", true)]
        [InlineData("NEXO_Firma", true)]
        [InlineData("  Nexo_Firma  ", true)]
        [InlineData("Nexo", false)]
        [InlineData("Nexo-Firma", false)]
        [InlineData("Firma_Nexo_", false)]
        [InlineData("Nexo_Firma\n", true)]       // koncowy znak sterujacy jest przycinany przez Trim
        [InlineData("Nexo_Fi\nrma", false)]
        [InlineData("   ", false)]
        public void IsValidDatabaseName_PrefixAndWhitespaceVariants(string name, bool expected)
        {
            Assert.Equal(expected, KontrolaFinansowaSqlService.IsValidDatabaseName(name));
        }

        [Fact]
        public void IsValidDatabaseName_LengthLimit128()
        {
            string ok = "Nexo_" + new string('a', 128 - 5);
            string tooLong = ok + "a";

            Assert.Equal(128, ok.Length);
            Assert.True(KontrolaFinansowaSqlService.IsValidDatabaseName(ok));
            Assert.False(KontrolaFinansowaSqlService.IsValidDatabaseName(tooLong));
        }

        [Theory]
        [InlineData("Nexo_x]; DROP DATABASE y;--")]
        [InlineData("Nexo_x'; DROP TABLE y;--")]
        public void IsValidDatabaseName_InjectionLikeNamesPassOnlyBecauseTheyNeverReachSqlText(string name)
        {
            // Nazwa jest przekazywana wylacznie jako parametr (sys.databases) i przez SqlConnectionStringBuilder - patrz ResolveDatabaseAsync.
            // Test dokumentuje, ze o bezpieczenstwie nie decyduje walidacja prefiksu, tylko sposob uzycia nazwy.
            Assert.True(KontrolaFinansowaSqlService.IsValidDatabaseName(name));
            Assert.All(KontrolaFinansowaSqlService.AllQueries, sql => Assert.DoesNotContain(name, sql));
        }

        // ---- mapowania

        [Theory]
        [InlineData("0BAD447C-121D-482F-9EA1-B24752D009A2", "SALDO_WN")]
        [InlineData("7F110F5A-F942-4190-A9B8-8E97DEB08C40", "SALDO_MA")]
        [InlineData("0bad447c-121d-482f-9ea1-b24752d009a3", "OTHER")]      // jedna cyfra roznicy
        [InlineData("91328b5c-c477-4f45-91c1-8bdb81e0c708", "OTHER")]      // funkcja kolumny, nie skladnika
        public void FunctionName_IsExactGuidMatch(string guid, string expected)
        {
            Assert.Equal(expected, KontrolaFinansowaLogic.FunctionName(Guid.Parse(guid)));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(4)]
        [InlineData(-1)]
        public void StatementKind_AnythingButTypeTwoIsCit(int type)
        {
            Assert.Equal("CIT", KontrolaFinansowaLogic.StatementKind(type));
        }

        [Theory]
        [InlineData("Zysk (strata) netto", true)]
        [InlineData("ZYSK (STRATA) NETTO (L-M-N)", true)]
        [InlineData("Zysk (strata) netto (I-J-K)", true)]          // twarda spacja
        [InlineData("Zysk(strata) netto", true)]
        [InlineData("Zysk/strata netto", true)]
        [InlineData("Zysk / strata netto", true)]
        [InlineData("Strata netto", false)]
        [InlineData("Zysk netto", false)]
        [InlineData("Pozostale: Zysk (strata) netto", false)]                  // tylko na poczatku nazwy
        [InlineData("   ", false)]
        public void IsNetProfitName_MoreVariants(string name, bool expected)
        {
            Assert.Equal(expected, KontrolaFinansowaLogic.IsNetProfitName(name));
        }

        // ---- daty

        [Fact]
        public void DateText_NullAndTimeComponent()
        {
            Assert.Null(KontrolaFinansowaLogic.DateText(null));
            Assert.Equal("2026-12-09", KontrolaFinansowaLogic.DateText(new DateTime(2026, 12, 9, 23, 59, 59)));
            Assert.Equal("2026-01-01", KontrolaFinansowaLogic.DateText(new DateTime(2026, 1, 1)));
        }

        [Theory]
        [InlineData("th-TH")]   // kalendarz buddyjski: rok 2569
        [InlineData("ar-SA")]   // kalendarz Umm al-Qura
        [InlineData("pl-PL")]
        public void DateText_AndUtcText_DoNotDependOnCurrentCulture(string culture)
        {
            WithCulture(culture, () =>
            {
                Assert.Equal("2026-11-30", KontrolaFinansowaLogic.DateText(new DateTime(2026, 11, 30)));
                Assert.Equal("2026-12-17T10:05:09Z", KontrolaFinansowaLogic.UtcText(new DateTime(2026, 12, 17, 10, 5, 9, DateTimeKind.Utc)));
            });
        }

        [Fact]
        public void UtcText_DropsFractionOfSecondAndKeepsMidnight()
        {
            Assert.Equal("2026-12-17T10:00:00Z", KontrolaFinansowaLogic.UtcText(new DateTime(2026, 12, 17, 10, 0, 0, 999, DateTimeKind.Utc)));
            Assert.Equal("2026-01-01T00:00:00Z", KontrolaFinansowaLogic.UtcText(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        }

        [Fact]
        public void LastDayOfMonth_AllMonthsMatchCalendarAndCenturyLeapRules()
        {
            for (int month = 1; month <= 12; month++)
            {
                var last = KontrolaFinansowaLogic.LastDayOfMonth(2026, month);
                Assert.Equal(DateTime.DaysInMonth(2026, month), last.Day);
                Assert.Equal(month, last.Month);
            }

            Assert.Equal(new DateTime(2000, 2, 29), KontrolaFinansowaLogic.LastDayOfMonth(2000, 2));   // MinYear, rok podzielny przez 400
            Assert.Equal(new DateTime(2100, 2, 28), KontrolaFinansowaLogic.LastDayOfMonth(2100, 2));   // MaxYear, nieprzestepny
            Assert.Equal(new DateTime(2100, 12, 31), KontrolaFinansowaLogic.LastDayOfMonth(2100, 12)); // grudzien w ostatnim dozwolonym roku
            Assert.Equal(new DateTime(2000, 1, 31), KontrolaFinansowaLogic.LastDayOfMonth(2000, 1));
        }

        // ---- skladanie kont

        private static KontrolaFinansowaLogic.TurnoverRow Turnover(int id, string number, string name, decimal wn, decimal ma, decimal wnMonth = 0m, decimal maMonth = 0m) => new()
        {
            Id = id, Number = number, Name = name, DebitYtd = wn, CreditYtd = ma, DebitMonth = wnMonth, CreditMonth = maMonth,
        };

        private static KontrolaFinansowaLogic.ComponentRow Component(int instance, int field, string symbol, int accountId, string accountNumber, Guid fn, bool plus = true) => new()
        {
            InstanceId = instance, FieldId = field, FieldSymbol = symbol, FieldName = "Pozycja " + symbol, AccountId = accountId, AccountNumber = accountNumber, Function = fn, Plus = plus,
        };

        [Fact]
        public void BuildAccounts_EmptyInputsGiveEmptyNotNullLists()
        {
            Assert.Empty(KontrolaFinansowaLogic.BuildAccounts(Array.Empty<KontrolaFinansowaLogic.TurnoverRow>(), Array.Empty<KontrolaFinansowaLogic.ComponentRow>()));
            Assert.Empty(KontrolaFinansowaLogic.BuildAccounts(
                Array.Empty<KontrolaFinansowaLogic.TurnoverRow>(), new[] { Component(1, 1, "A", 1, "410", FnWn) }));

            var accounts = KontrolaFinansowaLogic.BuildAccounts(new[] { Turnover(1, "410", "Koszty", 10m, 0m) }, Array.Empty<KontrolaFinansowaLogic.ComponentRow>());

            Assert.NotNull(Assert.Single(accounts).Assignments);
            Assert.Empty(accounts[0].Assignments);
        }

        [Fact]
        public void BuildAccounts_PlusFlagIsKeptForMinusComponents()
        {
            var accounts = KontrolaFinansowaLogic.BuildAccounts(
                new[] { Turnover(1, "490", "Wyniki", 0m, 5m) },
                new[] { Component(100035, 67020, "C", 1, "490", FnMa, plus: false), Component(100035, 67021, "D", 1, "490", FnMa, plus: true) });

            Assert.Equal(new[] { false, true }, accounts[0].Assignments.Select(a => a.Plus).ToArray());
        }

        [Fact]
        public void BuildAccounts_BothSidesOnOneAccountStayAsTwoAssignmentsInInputOrder()
        {
            // Konto 700 raz jako SALDO_MA, raz jako SALDO_WN (np. korekta w innej pozycji): Klasyfikator oceni to jako "nieokreslony".
            var accounts = KontrolaFinansowaLogic.BuildAccounts(
                new[] { Turnover(7, "700", "Sprzedaz", 100m, 900m) },
                new[]
                {
                    Component(100035, 67001, "A", 7, "700", FnMa),
                    Component(100035, 67030, "X", 7, "700-02", FnWn),
                    Component(100035, 67099, "Z", 7, "700-03", FnOther),
                });

            Assert.Equal(new[] { "SALDO_MA", "SALDO_WN", "OTHER" }, accounts[0].Assignments.Select(a => a.Function).ToArray());
            Assert.Equal(new[] { "700", "700-02", "700-03" }, accounts[0].Assignments.Select(a => a.ComponentAccountNumber).ToArray());
            Assert.Equal(FnOther.ToString(), accounts[0].Assignments[2].FunctionId);
        }

        [Fact]
        public void BuildAccounts_ComponentsAreMatchedByAccountIdNotByNumberAndKeepInstancesApart()
        {
            // Analityka 410-01 nalezy do syntetyka Id=1 ("410"); konto o numerze "4100" (Id=2) nie dostaje jej skladnikow.
            var accounts = KontrolaFinansowaLogic.BuildAccounts(
                new[] { Turnover(1, "410", "A", 1m, 0m), Turnover(2, "4100", "B", 2m, 0m) },
                new[]
                {
                    Component(100035, 1, "P", 1, "410-01", FnWn),     // RZiS
                    Component(100034, 2, "Q", 1, "410-01", FnWn),     // CIT - ten sam skladnik w innej instancji
                });

            Assert.Equal(new[] { 100035, 100034 }, accounts[0].Assignments.Select(a => a.InstanceId).ToArray());
            Assert.Empty(accounts[1].Assignments);
        }

        [Fact]
        public void BuildAccounts_KeepsInputOrderEvenWhenIdsAreNotAscendingAndPassesNegativeAmountsThrough()
        {
            var accounts = KontrolaFinansowaLogic.BuildAccounts(
                new[]
                {
                    Turnover(9, "401", "B", -120.50m, 0m, -20m, 0m),     // storno: ujemne obroty
                    Turnover(3, "402", "C", 0m, 0.01m, 0m, 0.01m),
                },
                Array.Empty<KontrolaFinansowaLogic.ComponentRow>());

            Assert.Equal(new[] { 9, 3 }, accounts.Select(a => a.Id).ToArray());
            Assert.Equal(-120.50m, accounts[0].DebitYtd);
            Assert.Equal(-20m, accounts[0].DebitMonth);
            Assert.Equal(0.01m, accounts[1].CreditYtd);
        }

        // ---- wyliczone RZiS

        private static KontrolaFinansowaLogic.ComputedRow Computed(int id, int? instance, DateTime? from, DateTime? to, DateTime? on, int definition = 6700) => new()
        {
            Id = id, DefinitionId = definition, InstanceId = instance, DefinitionName = "Definicja " + definition, From = from, To = to, ComputedOn = on,
        };

        private static KontrolaFinansowaLogic.ValueRow Value(int report, int field, string symbol, string name, decimal? value) => new()
        {
            ReportId = report, FieldId = field, Symbol = symbol, Name = name, Value = value,
        };

        [Fact]
        public void BuildComputedRzis_NetProfitZeroIsZeroNotNullEvenThoughPositionIsDropped()
        {
            var computed = new[] { Computed(1, 10, new DateTime(2026, 1, 1), new DateTime(2026, 11, 30), new DateTime(2026, 12, 9)) };
            var values = new[]
            {
                Value(1, 20, "L", "Zysk (strata) netto (I-J-K)", 0m),     // wynik dokladnie 0 i pozycja bez skladnikow
                Value(1, 21, "A", "Przychody", 5m),
            };

            var rzis = Assert.Single(KontrolaFinansowaLogic.BuildComputedRzis(computed, values, Array.Empty<KontrolaFinansowaLogic.ComponentRow>()));

            Assert.Equal(0m, rzis.NetProfit);
            Assert.NotNull(rzis.NetProfit);
            Assert.Equal(new[] { 21 }, rzis.Positions.Select(p => p.FieldId).ToArray());
        }

        [Fact]
        public void BuildComputedRzis_NullValueWithComponentsIsKeptAsZeroPosition()
        {
            var computed = new[] { Computed(1, 10, new DateTime(2026, 1, 1), new DateTime(2026, 11, 30), new DateTime(2026, 12, 9)) };
            var values = new[] { Value(1, 20, "J", "Podatek dochodowy", null) };
            var components = new[] { Component(10, 20, "J", 1, "871", FnWn) };

            var rzis = Assert.Single(KontrolaFinansowaLogic.BuildComputedRzis(computed, values, components));

            var position = Assert.Single(rzis.Positions);
            Assert.Equal(0m, position.Value);
            Assert.Equal("J", position.Symbol);
            Assert.Equal("Podatek dochodowy", position.Name);
        }

        [Fact]
        public void BuildComputedRzis_PositionsSortedByFieldIdAndNetProfitIsTheLowestFieldId()
        {
            var computed = new[] { Computed(1, 10, new DateTime(2026, 1, 1), new DateTime(2026, 11, 30), new DateTime(2026, 12, 9)) };
            var values = new[]       // wejscie celowo nie po FieldId
            {
                Value(1, 30, "Z", "Zysk (strata) netto - pozniejsza pozycja", 999m),
                Value(1, 10, "A", "Przychody", 1m),
                Value(1, 20, "L", "Zysk (strata) netto (I-J-K)", -5m),
            };

            var rzis = Assert.Single(KontrolaFinansowaLogic.BuildComputedRzis(computed, values, Array.Empty<KontrolaFinansowaLogic.ComponentRow>()));

            Assert.Equal(new[] { 10, 20, 30 }, rzis.Positions.Select(p => p.FieldId).ToArray());
            Assert.Equal(-5m, rzis.NetProfit);
        }

        [Fact]
        public void BuildComputedRzis_ValuesAreSeparatedPerReportAndUnknownReportsIgnored()
        {
            var computed = new[]
            {
                Computed(1, 10, new DateTime(2026, 1, 1), new DateTime(2026, 11, 30), new DateTime(2026, 12, 9)),
                Computed(2, 10, new DateTime(2026, 11, 1), new DateTime(2026, 11, 30), new DateTime(2026, 12, 9)),
            };
            var values = new[]
            {
                Value(1, 20, "L", "Zysk (strata) netto (I-J-K)", -100m),
                Value(2, 20, "L", "Zysk (strata) netto (I-J-K)", 25m),
                Value(99, 20, "L", "Zysk (strata) netto (I-J-K)", 7777m),       // raport spoza listy
            };

            var result = KontrolaFinansowaLogic.BuildComputedRzis(computed, values, Array.Empty<KontrolaFinansowaLogic.ComponentRow>());

            Assert.Equal(new decimal?[] { -100m, 25m }, result.Select(r => r.NetProfit).ToArray());
            Assert.Equal(new[] { -100m, 25m }, result.Select(r => Assert.Single(r.Positions).Value).ToArray());
        }

        [Fact]
        public void BuildComputedRzis_EmptyComputedGivesEmptyListAndNoValuesGiveNullProfit()
        {
            Assert.Empty(KontrolaFinansowaLogic.BuildComputedRzis(
                Array.Empty<KontrolaFinansowaLogic.ComputedRow>(), new[] { Value(1, 1, "A", "x", 1m) }, Array.Empty<KontrolaFinansowaLogic.ComponentRow>()));

            var rzis = Assert.Single(KontrolaFinansowaLogic.BuildComputedRzis(
                new[] { Computed(1, 10, new DateTime(2026, 1, 1), new DateTime(2026, 11, 30), new DateTime(2026, 12, 9)) },
                Array.Empty<KontrolaFinansowaLogic.ValueRow>(), Array.Empty<KontrolaFinansowaLogic.ComponentRow>()));
            Assert.Null(rzis.NetProfit);
            Assert.Empty(rzis.Positions);
        }

        [Fact]
        public void BuildComputedRzis_NullDatesStayNullAndDefinitionIsCarriedOver()
        {
            var rzis = Assert.Single(KontrolaFinansowaLogic.BuildComputedRzis(
                new[] { Computed(5, null, null, null, null, definition: 4300) },
                Array.Empty<KontrolaFinansowaLogic.ValueRow>(), Array.Empty<KontrolaFinansowaLogic.ComponentRow>()));

            Assert.Null(rzis.PeriodFrom);
            Assert.Null(rzis.PeriodTo);
            Assert.Null(rzis.ComputedOn);
            Assert.Null(rzis.InstanceId);
            Assert.Equal(4300, rzis.DefinitionId);
            Assert.Equal("Definicja 4300", rzis.DefinitionName);
        }

        [Fact]
        public void BuildComputedRzis_ComponentsOfOtherInstanceDoNotKeepZeroPositions()
        {
            // Pozycja 20 ma skladniki tylko w instancji 99 (inna definicja, np. CIT) - w RZiS (instancja 10) zero ma byc pominiete.
            var computed = new[] { Computed(1, 10, new DateTime(2026, 1, 1), new DateTime(2026, 11, 30), new DateTime(2026, 12, 9)) };
            var values = new[] { Value(1, 20, "J", "Podatek", 0m) };
            var components = new[] { Component(99, 20, "J", 1, "871", FnWn) };

            var rzis = Assert.Single(KontrolaFinansowaLogic.BuildComputedRzis(computed, values, components));

            Assert.Empty(rzis.Positions);
        }

        [Fact]
        public void BuildLatestRzis_NullInstanceAndDatesAreMapped()
        {
            var latest = KontrolaFinansowaLogic.BuildLatestRzis(Computed(7, null, null, null, new DateTime(2026, 12, 9, 15, 30, 0)));

            Assert.Equal(7, latest.Id);
            Assert.Null(latest.InstanceId);
            Assert.Null(latest.PeriodFrom);
            Assert.Null(latest.PeriodTo);
            Assert.Equal("2026-12-09", latest.ComputedOn);
        }

        // ---- NOT_APPLICABLE / FAILED

        [Fact]
        public void MarkEmpty_FailedAfterOkOverwritesStatusAndErrorAndEmptiesData()
        {
            var item = new KzfClientResult { Nip = "5", DatabaseName = "Nexo_Z", Status = KzfStatus.NotApplicable, Error = "stary powod" };
            item.Accounts.Add(new KzfAccount { Number = "410" });

            KontrolaFinansowaLogic.MarkEmpty(item, KzfStatus.Failed, "Baza nie istnieje na serwerze albo nie jest dostępna.");

            Assert.Equal("FAILED", item.Status);
            Assert.Equal("Baza nie istnieje na serwerze albo nie jest dostępna.", item.Error);
            Assert.Empty(item.Accounts);
            Assert.Null(item.ReadAt);
        }

        [Fact]
        public void NotApplicableTexts_AreFixedPolishMessagesWithoutPlaceholders()
        {
            Assert.Contains("Rewizora", KontrolaFinansowaLogic.NotApplicableNoTables);
            Assert.Contains("roku obrachunkowego", KontrolaFinansowaLogic.NotApplicableNoFiscalYear);
            Assert.DoesNotContain("{", KontrolaFinansowaLogic.NotApplicableNoTables);
            Assert.DoesNotContain("{", KontrolaFinansowaLogic.NotApplicableNoFiscalYear);
            Assert.NotEqual(KontrolaFinansowaLogic.NotApplicableNoTables, KontrolaFinansowaLogic.NotApplicableNoFiscalYear);
        }

        // ---- ksztalt JSON

        private static KzfReadResponse FullResponse()
        {
            var response = new KzfReadResponse { PeriodYear = 2026, PeriodMonth = 11 };
            var ok = new KzfClientResult
            {
                Nip = "1234567890", DatabaseName = "Nexo_Firma", Status = KzfStatus.Ok,
                FiscalYear = new KzfFiscalYear { Id = 100003, From = "2026-01-01", To = "2026-12-31" },
                AnalysisFrom = "2026-01-01", AnalysisTo = "2026-11-30", ReadAt = "2026-12-17T10:00:00Z",
            };
            ok.Statements.Add(new KzfStatement { InstanceId = 100035, DefinitionId = 6700, Name = "Rachunek zysków i strat (wariant porównawczy) standardowy", Kind = "RZIS" });
            ok.ComputedRzis.Add(new KzfComputedRzis
            {
                Id = 100074, DefinitionId = 6700, InstanceId = null, DefinitionName = "RZiS", PeriodFrom = "2026-01-01", PeriodTo = "2026-11-30", ComputedOn = "2026-12-09",
                NetProfit = -36510.93m,
                Positions = { new KzfPosition { FieldId = 67049, Symbol = "J", Name = "Podatek dochodowy", Value = 0.00m } },
            });
            ok.LatestComputedRzis = new KzfLatestRzis { Id = 100075, DefinitionId = 6700, InstanceId = null, PeriodFrom = "2026-11-01", PeriodTo = "2026-11-30", ComputedOn = "2026-12-09" };
            ok.Accounts.Add(new KzfAccount
            {
                Id = 100819, Number = "410", Name = "Koszty niepodatkowe – wynagrodzenia ŻÓŁĆ", DebitYtd = 99999999999.99m, CreditYtd = 0m, DebitMonth = 4120.50m, CreditMonth = -0.01m,
                Assignments =
                {
                    new KzfAssignment
                    {
                        InstanceId = 100035, FieldId = 67016, FieldSymbol = "B_VII", FieldName = "Pozostałe koszty rodzajowe", Function = "OTHER",
                        FunctionId = FnOther.ToString(), Plus = false, ComponentAccountNumber = "410-01",
                    },
                },
            });
            ok.TaxDeclarations.Add(new KzfTaxDeclaration { Id = 101211, Name = "Zaliczka miesięczna CIT", PeriodFrom = "2026-04-01", PeriodTo = "2026-04-30", IsDraft = true, IsCorrection = false, Amount = null });
            ok.TaxDeclarations.Add(new KzfTaxDeclaration { Id = 101212, Name = "CIT-8E", PeriodFrom = "2026-01-01", PeriodTo = "2026-12-31", Amount = 5402.00m });
            response.Items.Add(ok);
            return response;
        }

        private static string[] SortedKeys(JsonElement element) => element.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        private static string[] Sorted(params string[] names) => names.OrderBy(n => n, StringComparer.Ordinal).ToArray();

        [Fact]
        public void Response_EveryObjectHasExactlyTheContractFieldNames()
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(FullResponse()));
            var root = doc.RootElement;
            var item = root.GetProperty("items")[0];

            Assert.Equal(Sorted("periodYear", "periodMonth", "items"), SortedKeys(root));
            Assert.Equal(Sorted("nip", "databaseName", "status", "error", "fiscalYear", "analysisFrom", "analysisTo", "statements", "computedRzis",
                "latestComputedRzis", "accounts", "taxDeclarations", "readAt"), SortedKeys(item));
            Assert.Equal(Sorted("id", "from", "to"), SortedKeys(item.GetProperty("fiscalYear")));
            Assert.Equal(Sorted("instanceId", "definitionId", "name", "kind"), SortedKeys(item.GetProperty("statements")[0]));
            var rzis = item.GetProperty("computedRzis")[0];
            Assert.Equal(Sorted("id", "definitionId", "instanceId", "definitionName", "periodFrom", "periodTo", "computedOn", "netProfit", "incomeTaxPosition", "positions"), SortedKeys(rzis));
            Assert.Equal(Sorted("fieldId", "symbol", "name", "value"), SortedKeys(rzis.GetProperty("positions")[0]));
            Assert.Equal(Sorted("id", "definitionId", "instanceId", "periodFrom", "periodTo", "computedOn"), SortedKeys(item.GetProperty("latestComputedRzis")));
            var account = item.GetProperty("accounts")[0];
            Assert.Equal(Sorted("id", "number", "name", "debitYtd", "creditYtd", "debitMonth", "creditMonth", "assignments"), SortedKeys(account));
            Assert.Equal(Sorted("instanceId", "fieldId", "fieldSymbol", "fieldName", "function", "functionId", "plus", "componentAccountNumber"),
                SortedKeys(account.GetProperty("assignments")[0]));
            Assert.Equal(Sorted("id", "name", "periodFrom", "periodTo", "isDraft", "isCorrection", "amount"), SortedKeys(item.GetProperty("taxDeclarations")[0]));
        }

        private static void CollectNames(JsonElement element, List<string> names)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    names.Add(property.Name);
                    CollectNames(property.Value, names);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in element.EnumerateArray())
                {
                    CollectNames(child, names);
                }
            }
        }

        [Fact]
        public void Response_AllFieldNamesAreCamelCase()
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(FullResponse()));
            var names = new List<string>();
            CollectNames(doc.RootElement, names);

            Assert.NotEmpty(names);
            Assert.All(names, n => Assert.True(char.IsLower(n[0]) && !n.Contains('_') && !n.Contains(' '), n));
        }

        [Fact]
        public void Response_DecimalsKeepScaleSignAndLargeValues()
        {
            string json = JsonSerializer.Serialize(FullResponse());

            Assert.Contains("\"netProfit\":-36510.93", json);
            Assert.Contains("\"value\":0.00", json);
            Assert.Contains("\"debitYtd\":99999999999.99", json);
            Assert.Contains("\"debitMonth\":4120.50", json);
            Assert.Contains("\"creditMonth\":-0.01", json);
            Assert.Contains("\"amount\":5402.00", json);
            Assert.DoesNotContain("\"debitYtd\":\"", json);       // liczby, nie napisy
            Assert.DoesNotContain("E+", json);
        }

        [Theory]
        [InlineData("pl-PL")]   // przecinek dziesietny
        [InlineData("de-DE")]
        [InlineData("th-TH")]
        public void Response_JsonDoesNotDependOnCurrentCulture(string culture)
        {
            WithCulture(culture, () =>
            {
                string json = JsonSerializer.Serialize(FullResponse());

                // Porownanie porzadkowe (Ordinal): domyslne Assert.Contains porownuje zgodnie z biezaca kultura (w th-TH "," ~ ".").
                Assert.Contains("\"netProfit\":-36510.93", json, StringComparison.Ordinal);
                Assert.Contains("\"amount\":5402.00", json, StringComparison.Ordinal);
                Assert.Contains("\"readAt\":\"2026-12-17T10:00:00Z\"", json, StringComparison.Ordinal);
                Assert.DoesNotContain("36510,93", json, StringComparison.Ordinal);
            });
        }

        [Fact]
        public void Response_NullsAreWrittenAsExplicitNullsNotOmitted()
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(FullResponse()));
            var item = doc.RootElement.GetProperty("items")[0];

            Assert.Equal(JsonValueKind.Null, item.GetProperty("error").ValueKind);
            Assert.Equal(JsonValueKind.Null, item.GetProperty("computedRzis")[0].GetProperty("instanceId").ValueKind);
            Assert.Equal(JsonValueKind.Null, item.GetProperty("latestComputedRzis").GetProperty("instanceId").ValueKind);
            Assert.Equal(JsonValueKind.Null, item.GetProperty("taxDeclarations")[0].GetProperty("amount").ValueKind);
            Assert.Equal(JsonValueKind.True, item.GetProperty("taxDeclarations")[0].GetProperty("isDraft").ValueKind);
        }

        [Fact]
        public void Response_PolishCharactersSurviveSerializationRoundTrip()
        {
            string json = JsonSerializer.Serialize(FullResponse());

            var back = JsonSerializer.Deserialize<KzfReadResponse>(json);

            var item = back.Items[0];
            Assert.Equal("Koszty niepodatkowe – wynagrodzenia ŻÓŁĆ", item.Accounts[0].Name);
            Assert.Equal("Pozostałe koszty rodzajowe", item.Accounts[0].Assignments[0].FieldName);
            Assert.Equal("Zaliczka miesięczna CIT", item.TaxDeclarations[0].Name);
            Assert.Equal("Rachunek zysków i strat (wariant porównawczy) standardowy", item.Statements[0].Name);
            Assert.Equal(99999999999.99m, item.Accounts[0].DebitYtd);
            Assert.Equal(-36510.93m, item.ComputedRzis[0].NetProfit);
            Assert.Null(item.TaxDeclarations[0].Amount);
            Assert.Equal("OTHER", item.Accounts[0].Assignments[0].Function);
            Assert.False(item.Accounts[0].Assignments[0].Plus);
        }

        [Fact]
        public void Response_NotApplicableItemHasReasonAndEmptyData()
        {
            var response = new KzfReadResponse { PeriodYear = 2026, PeriodMonth = 11 };
            var item = new KzfClientResult { Nip = "123", DatabaseName = "Nexo_Bez_Rewizora" };
            KontrolaFinansowaLogic.MarkEmpty(item, KzfStatus.NotApplicable, KontrolaFinansowaLogic.NotApplicableNoTables);
            item.ReadAt = KontrolaFinansowaLogic.UtcText(new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc));
            response.Items.Add(item);

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(response));
            var json = doc.RootElement.GetProperty("items")[0];

            Assert.Equal("NOT_APPLICABLE", json.GetProperty("status").GetString());
            Assert.Equal(KontrolaFinansowaLogic.NotApplicableNoTables, json.GetProperty("error").GetString());
            Assert.Equal("123", json.GetProperty("nip").GetString());
            Assert.Equal("Nexo_Bez_Rewizora", json.GetProperty("databaseName").GetString());
            Assert.Equal(JsonValueKind.Null, json.GetProperty("fiscalYear").ValueKind);
            Assert.Equal(JsonValueKind.Null, json.GetProperty("analysisFrom").ValueKind);
            Assert.Equal(JsonValueKind.Null, json.GetProperty("analysisTo").ValueKind);
            Assert.Equal(JsonValueKind.Null, json.GetProperty("latestComputedRzis").ValueKind);
            foreach (string list in new[] { "statements", "computedRzis", "accounts", "taxDeclarations" })
            {
                Assert.Equal(JsonValueKind.Array, json.GetProperty(list).ValueKind);
                Assert.Equal(0, json.GetProperty(list).GetArrayLength());
            }
            Assert.Equal("2026-12-17T10:00:00Z", json.GetProperty("readAt").GetString());
        }

        [Fact]
        public void Response_EmptyItemsSerializesAsEmptyArray()
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new KzfReadResponse { PeriodYear = 2026, PeriodMonth = 1 }));

            Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("items").ValueKind);
            Assert.Equal(0, doc.RootElement.GetProperty("items").GetArrayLength());
        }

        [Fact]
        public void Response_NewObjectsStartWithEmptyListsSoSerializationNeverHitsNullCollections()
        {
            var item = new KzfClientResult();
            var account = new KzfAccount();
            var rzis = new KzfComputedRzis();

            Assert.NotNull(item.Statements);
            Assert.NotNull(item.ComputedRzis);
            Assert.NotNull(item.Accounts);
            Assert.NotNull(item.TaxDeclarations);
            Assert.NotNull(account.Assignments);
            Assert.NotNull(rzis.Positions);
            Assert.NotNull(new KzfReadResponse().Items);
        }

        // ---- zapytania SQL: zgodnosc z kontraktem i z parametrami przekazywanymi przez serwis

        [Fact]
        public void Queries_ReferenceOnlyParametersThatTheServiceSupplies()
        {
            var period = new[] { "@oo", "@from", "@to", "@toExcl", "@start" };
            var cases = new (string Name, string Sql, string[] Supplied)[]
            {
                ("ProbeSql", KontrolaFinansowaSqlService.ProbeSql, Array.Empty<string>()),
                ("FiscalYearSql", KontrolaFinansowaSqlService.FiscalYearSql, new[] { "@start", "@last" }),
                ("StatementsSql", KontrolaFinansowaSqlService.StatementsSql, new[] { "@oo" }),
                ("ComputedSql", KontrolaFinansowaSqlService.ComputedSql, period),
                ("LatestComputedSql", KontrolaFinansowaSqlService.LatestComputedSql, new[] { "@oo" }),
                ("ValuesSql", KontrolaFinansowaSqlService.ValuesSql(new[] { 1 }), new[] { "@kolumna" }),
                ("TurnoversSql", KontrolaFinansowaSqlService.TurnoversSql, period),
                ("ComponentsSql", KontrolaFinansowaSqlService.ComponentsSql, new[] { "@oo" }),
                ("DeclarationsSql", KontrolaFinansowaSqlService.DeclarationsSql, period),
            };

            foreach (var c in cases)
            {
                var used = Regex.Matches(c.Sql, @"@\w+").Select(m => m.Value).Distinct().ToList();
                Assert.True(used.All(u => c.Supplied.Contains(u)), $"{c.Name} uzywa parametrow spoza dostarczonych: {string.Join(", ", used.Except(c.Supplied))}");
            }
        }

        [Fact]
        public void AllQueries_CoversEveryQueryOfTheService()
        {
            Assert.Equal(9, KontrolaFinansowaSqlService.AllQueries.Count);
            Assert.Contains(KontrolaFinansowaSqlService.ProbeSql, KontrolaFinansowaSqlService.AllQueries);
            Assert.Contains(KontrolaFinansowaSqlService.FiscalYearSql, KontrolaFinansowaSqlService.AllQueries);
            Assert.Contains(KontrolaFinansowaSqlService.StatementsSql, KontrolaFinansowaSqlService.AllQueries);
            Assert.Contains(KontrolaFinansowaSqlService.ComputedSql, KontrolaFinansowaSqlService.AllQueries);
            Assert.Contains(KontrolaFinansowaSqlService.LatestComputedSql, KontrolaFinansowaSqlService.AllQueries);
            Assert.Contains(KontrolaFinansowaSqlService.TurnoversSql, KontrolaFinansowaSqlService.AllQueries);
            Assert.Contains(KontrolaFinansowaSqlService.ComponentsSql, KontrolaFinansowaSqlService.AllQueries);
            Assert.Contains(KontrolaFinansowaSqlService.DeclarationsSql, KontrolaFinansowaSqlService.AllQueries);
        }

        [Fact]
        public void TurnoversSql_FollowsContractOnScopeAndAmounts()
        {
            string sql = Normalize(KontrolaFinansowaSqlService.TurnoversSql);

            Assert.Contains("b.Typ <> 3", sql);                                              // bez dokumentow BO
            Assert.Contains("b.DataZapisu >= @from AND b.DataZapisu < @toExcl", sql);         // filtr po DataZapisu, narastajaco do konca miesiaca
            Assert.Contains("CASE WHEN b.DataZapisu >= @start", sql);                         // obroty miesiaca od poczatku miesiaca
            Assert.Contains("s.Typ = 3 AND s.Poziom = 1", sql);                               // syntetyczne konta wynikowe
            Assert.Contains("ISNULL(d.KontoSyntetyczne_Id, d.Id)", sql);                      // analityki zwijane do syntetyka
            Assert.Contains("ISNULL(p.KwotaWinienWWalucieBazowej, ISNULL(p.KwotaWinien, 0))", sql);
            Assert.Contains("ISNULL(p.KwotaMaWWalucieBazowej, ISNULL(p.KwotaMa, 0))", sql);
            Assert.Contains("b.OkresObrachunkowy_Id = @oo", sql);
            Assert.DoesNotContain("Status", sql);                                             // wszystkie statusy dokumentow
            Assert.Contains("HAVING", sql);                                                   // tylko konta z obrotami
            Assert.Contains("ORDER BY s.Numer, s.Id", sql);
        }

        [Fact]
        public void DeclarationsAndStatementsSql_FollowContractNamePatterns()
        {
            string declarations = Normalize(KontrolaFinansowaSqlService.DeclarationsSql);
            string statements = Normalize(KontrolaFinansowaSqlService.StatementsSql);
            string components = Normalize(KontrolaFinansowaSqlService.ComponentsSql);

            Assert.Contains("d.Nazwa LIKE N'Zaliczka%CIT%'", declarations);
            Assert.Contains("d.Nazwa LIKE N'%CIT-8E%'", declarations);
            Assert.Contains("d.Okres_DataPoczatkowa AS date) >= @from", declarations);
            Assert.Contains("d.Okres_DataKoncowa AS date) <= @to", declarations);
            Assert.Contains("d.KwotaZobowiazania", declarations);
            Assert.Contains("d.WersjaRobocza", declarations);
            Assert.Contains("d.Korekta", declarations);
            Assert.Contains("d.Typ = 2", statements);
            Assert.Contains("d.Typ = 3 AND d.Nazwa LIKE N'%zaliczki%CIT%'", statements);
            Assert.Contains("dd.Typ = 2 OR (dd.Typ = 3 AND dd.Nazwa LIKE N'%zaliczki%CIT%')", components);   // ta sama regula co instancje
            Assert.Contains("sf.OkresObrachunkowyId = @oo", components);                                    // WSZYSTKIE instancje roku, nie tylko RZiS uzywany
        }

        [Fact]
        public void ComputedAndValuesSql_UseTheCurrentColumnAndNewestFirstOrder()
        {
            string computed = Normalize(KontrolaFinansowaSqlService.ComputedSql);
            string latest = Normalize(KontrolaFinansowaSqlService.LatestComputedSql);
            string values = Normalize(KontrolaFinansowaSqlService.ValuesSql(new[] { 1 }));

            Assert.Contains("d.Typ = 2", computed);
            Assert.Contains("CAST(w.Okres_DataKoncowa AS date) = @to", computed);
            Assert.Contains("ORDER BY w.DataWyliczenia DESC, w.Id DESC", computed);
            Assert.Contains("TOP 1", latest);
            Assert.Contains("ORDER BY w.DataWyliczenia DESC, w.Id DESC", latest);
            Assert.DoesNotContain("@to", latest);                                                // najnowszy w roku, dowolny okres
            Assert.Contains("k.Funkcja = @kolumna", values);
        }

        [Fact]
        public void ValuesSql_DedupesKeepsOrderAndContainsOnlyDigitsAndCommasInTheList()
        {
            string sql = KontrolaFinansowaSqlService.ValuesSql(new[] { 3, 1, 3, 2, 1 });

            Assert.Contains("IN (3,1,2)", sql);

            string many = KontrolaFinansowaSqlService.ValuesSql(Enumerable.Range(100000, 20));
            var match = Regex.Match(many, @"IN \(([^)]*)\)");
            Assert.True(match.Success);
            Assert.Matches(@"^[0-9]+(,[0-9]+)*$", match.Groups[1].Value);
            Assert.Equal(20, match.Groups[1].Value.Split(',').Length);
        }

        [Fact]
        public void ValuesSql_IdListIsCultureIndependent()
        {
            WithCulture("th-TH", () =>
            {
                Assert.Contains("IN (100074,100075)", KontrolaFinansowaSqlService.ValuesSql(new[] { 100074, 100075 }));
            });
        }

        // ---- straznik SQL

        [Theory]
        [InlineData("INSERT")]
        [InlineData("UPDATE")]
        [InlineData("DELETE")]
        [InlineData("MERGE")]
        [InlineData("EXEC")]
        [InlineData("EXECUTE")]
        [InlineData("DROP")]
        [InlineData("ALTER")]
        [InlineData("CREATE")]
        [InlineData("TRUNCATE")]
        [InlineData("GRANT")]
        [InlineData("REVOKE")]
        [InlineData("INTO")]
        [InlineData("DBCC")]
        [InlineData("BACKUP")]
        [InlineData("RESTORE")]
        [InlineData("SHUTDOWN")]
        [InlineData("KILL")]
        public void IsReadOnlySelect_RejectsEachForbiddenKeywordInAnyCase(string keyword)
        {
            Assert.False(KontrolaFinansowaLogic.IsReadOnlySelect($"SELECT 1 FROM t WHERE a = 1 {keyword} x"));
            Assert.False(KontrolaFinansowaLogic.IsReadOnlySelect($"select 1 from t where a = 1 {keyword.ToLowerInvariant()} x"));
            Assert.False(KontrolaFinansowaLogic.IsReadOnlySelect($"SELECT 1\r\n{keyword}\r\n"));
        }

        [Theory]
        [InlineData("SELECT UpdatedAt, Created, Deleted, IntoAccount, Execution, Killer, Dropped FROM ModelDanychContainer.Deklaracje")]
        [InlineData("\r\n\t  SELECT 1 UNION ALL SELECT 2")]
        [InlineData("SELECT 1 -- komentarz bez zakazanych slow")]
        public void IsReadOnlySelect_DoesNotRejectIdentifiersThatMerelyContainKeywords(string sql)
        {
            Assert.True(KontrolaFinansowaLogic.IsReadOnlySelect(sql));
        }

        [Theory]
        [InlineData("SELECT 1;")]
        [InlineData("SELECT ';'")]
        [InlineData("/* x */ SELECT 1")]
        [InlineData("(SELECT 1)")]
        [InlineData("WITH x AS (SELECT 1) SELECT * FROM x")]
        [InlineData("   ")]
        [InlineData("SET NOCOUNT ON")]
        public void IsReadOnlySelect_IsConservative_RejectsAnythingNotStartingWithPlainSelectOrContainingSemicolon(string sql)
        {
            Assert.False(KontrolaFinansowaLogic.IsReadOnlySelect(sql));
        }
    }
}
