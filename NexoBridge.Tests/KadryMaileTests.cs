using System;
using System.Collections.Generic;
using System.Linq;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Maile kadr do klientow (ZUS i PIT od wyplat): terminy ze swietami, format kwot, wybor adresata, wypelnianie szablonu,
    // rozpoznawanie dubli i stanu maili. Bez SQL i Sfery (zapytania sprawdzone w NexoBridgeKonsola --km-podglad).
    public class KadryMaileTests
    {
        private static readonly DateTime Nov2026 = new DateTime(2026, 11, 1);

        // ---- terminy ----

        [Theory]
        [InlineData(3, "2026-12-15")]   // wtorek
        [InlineData(6, "2026-12-21")]   // 20.12 to niedziela -> poniedzialek
        public void ZusDueDate_UsesParameterCodeAndMovesFromWeekend(int code, string expected)
        {
            Assert.Equal(DateTime.Parse(expected), KadryMaileLogic.ZusDueDate(Nov2026, code));
        }

        [Theory]
        [InlineData(null)]
        [InlineData(0)]
        [InlineData(5)]
        public void ZusDueDate_UnknownCodeIsNull(int? code)
        {
            Assert.Null(KadryMaileLogic.ZusDueDate(Nov2026, code));
        }

        [Fact]
        public void PitDueDate_Is20thMovedFromWeekend()
        {
            Assert.Equal(new DateTime(2026, 12, 21), KadryMaileLogic.PitDueDate(Nov2026));   // plan: "21-12-2026"
            Assert.Equal(new DateTime(2026, 11, 20), KadryMaileLogic.PitDueDate(new DateTime(2026, 10, 1)));
            Assert.Equal("21-12-2026", KadryMaileLogic.DateText(KadryMaileLogic.PitDueDate(Nov2026)));
        }

        [Theory]
        [InlineData("2026-10-15", true, false)]    // czwartek, zwykly dzien -> NextWorkday bez zmian
        [InlineData("2026-11-11", true, true)]     // Swieto Niepodleglosci
        [InlineData("2026-04-06", true, true)]     // Poniedzialek Wielkanocny 2026
        [InlineData("2026-06-04", true, true)]     // Boze Cialo 2026 (Wielkanoc 5.04 + 60 dni)
        [InlineData("2026-12-24", true, true)]     // Wigilia wolna od 2025
        [InlineData("2024-12-24", true, false)]    // przed 2025 Wigilia nie jest wolna
        public void IsHoliday_CoversFixedAndEasterBasedDays(string date, bool _, bool expected)
        {
            Assert.Equal(expected, KadryMaileLogic.IsHoliday(DateTime.Parse(date)));
        }

        [Fact]
        public void NextWorkday_SkipsHolidaysAndWeekendsTogether()
        {
            Assert.Equal(new DateTime(2026, 11, 12), KadryMaileLogic.NextWorkday(new DateTime(2026, 11, 11)));
            Assert.Equal(new DateTime(2026, 12, 28), KadryMaileLogic.NextWorkday(new DateTime(2026, 12, 24)));   // 24 i 25 swieta, 26-27 weekend
            Assert.Equal(new DateTime(2026, 10, 15), KadryMaileLogic.NextWorkday(new DateTime(2026, 10, 15)));
        }

        [Fact]
        public void Easter_MatchesKnownDates()
        {
            Assert.Equal(new DateTime(2026, 4, 5), KadryMaileLogic.Easter(2026));
            Assert.Equal(new DateTime(2027, 3, 28), KadryMaileLogic.Easter(2027));
        }

        // ---- kwoty i kodowanie ----

        [Theory]
        [InlineData(1234.5, "1 234,50 PLN")]
        [InlineData(0.5, "0,50 PLN")]
        [InlineData(1234567.891, "1 234 567,89 PLN")]
        [InlineData(999, "999,00 PLN")]
        public void FormatAmount_UsesSpaceThousandsAndCommaDecimal(double value, string expected)
        {
            Assert.Equal(expected, KadryMaileLogic.FormatAmount((decimal)value));
        }

        [Fact]
        public void Html_EncodesLikeNexoMailsWithNonBreakingSpace()
        {
            Assert.Equal("1&#160;234,50&#160;PLN", KadryMaileLogic.Html("1 234,50 PLN"));
            Assert.Equal("A &amp; B &lt;x&gt; &quot;q&quot; Łódź".Replace(" ", "&#160;"), KadryMaileLogic.Html("A & B <x> \"q\" Łódź"));
        }

        [Fact]
        public void MonthName_IsPolishNominative()
        {
            Assert.Equal("listopad 2026", KadryMaileLogic.MonthName(Nov2026));
            Assert.Equal("styczeń 2027", KadryMaileLogic.MonthName(new DateTime(2027, 1, 1)));
        }

        // ---- szablon ----

        [Fact]
        public void Fill_ReplacesSubjectAndEncodedHtmlMarkers()
        {
            var values = new Dictionary<string, string> { ["okres deklaracji ZUS"] = "listopad 2026", ["wartosc skladek ZUS"] = "1 234,50 PLN" };
            var (subject, html, warning) = KadryMaileLogic.Fill(
                "Informacja za okres <<okres deklaracji ZUS>>", "<p>&lt;&lt;wartosc skladek ZUS&gt;&gt;</p>", values);
            Assert.Equal("Informacja za okres listopad 2026", subject);
            Assert.Equal("<p>1&#160;234,50&#160;PLN</p>", html);
            Assert.Null(warning);
        }

        [Fact]
        public void Fill_WarnsAboutUnfilledMarker()
        {
            var (_, _, warning) = KadryMaileLogic.Fill("T <<brak>>", "<p>&lt;&lt;inny&gt;&gt;</p>", new Dictionary<string, string>());
            Assert.NotNull(warning);
        }

        // ---- adresat ----

        private static Dictionary<string, List<KadryMailContact>> Contacts(params KadryMailContact[] list) =>
            new() { ["1234567890"] = list.ToList() };

        [Fact]
        public void ChooseRecipient_PrimaryWins()
        {
            var contacts = Contacts(
                new KadryMailContact { SubjectId = 1, Active = true, Address = "a@x.pl" },
                new KadryMailContact { SubjectId = 1, Active = true, Address = "b@x.pl", Primary = true });
            Assert.Equal(("b@x.pl", null), KadryMaileLogic.ChooseRecipient(contacts, "1234567890"));
        }

        [Fact]
        public void ChooseRecipient_SingleNonPrimaryAddressIsUsed_ButTwoWithoutPrimaryIsNot()
        {
            var single = Contacts(new KadryMailContact { SubjectId = 1, Active = true, Address = "a@x.pl" });
            Assert.Equal("a@x.pl", KadryMaileLogic.ChooseRecipient(single, "1234567890").Address);

            var two = Contacts(
                new KadryMailContact { SubjectId = 1, Active = true, Address = "a@x.pl" },
                new KadryMailContact { SubjectId = 1, Active = true, Address = "b@x.pl" });
            var (address, note) = KadryMaileLogic.ChooseRecipient(two, "1234567890");
            Assert.Null(address);
            Assert.Contains("ustal adresata", note);
        }

        [Fact]
        public void ChooseRecipient_DifferentAddressesOfSeveralActiveSubjectsIsNotGuessed()
        {
            var contacts = Contacts(
                new KadryMailContact { SubjectId = 1, Active = true, Address = "a@x.pl", Primary = true },
                new KadryMailContact { SubjectId = 2, Active = true, Address = "b@x.pl", Primary = true });
            var (address, note) = KadryMaileLogic.ChooseRecipient(contacts, "1234567890");
            Assert.Null(address);
            Assert.Contains("a@x.pl", note);
            Assert.Contains("b@x.pl", note);
        }

        [Fact]
        public void ChooseRecipient_InactiveDuplicateIsIgnoredWhenActiveExists_AndSameAddressIsNotAmbiguous()
        {
            var contacts = Contacts(
                new KadryMailContact { SubjectId = 1, Active = false, Address = "old@x.pl", Primary = true },
                new KadryMailContact { SubjectId = 2, Active = true, Address = "new@x.pl", Primary = true },
                new KadryMailContact { SubjectId = 3, Active = true, Address = "NEW@x.pl", Primary = true });
            var (address, note) = KadryMaileLogic.ChooseRecipient(contacts, "1234567890");
            Assert.Equal("new@x.pl", address, ignoreCase: true);
            Assert.Contains("podmioty", note);   // uwaga informacyjna, adres jednoznaczny
        }

        [Fact]
        public void ChooseRecipient_NoEmailOrNoNip()
        {
            Assert.Equal((null, KadryMaileLogic.NoRecipientNote), KadryMaileLogic.ChooseRecipient(new Dictionary<string, List<KadryMailContact>>(), "1234567890"));
            Assert.Null(KadryMaileLogic.ChooseRecipient(new Dictionary<string, List<KadryMailContact>>(), "").Address);
        }

        // ---- istniejace maile ----

        private static KadryExistingMail Mail(int id, string subject, string folder, string at, params string[] to) => new()
        {
            Id = id, Subject = subject, Folder = folder, At = DateTime.Parse(at), Recipients = to.ToList(),
        };

        [Fact]
        public void FindExisting_Zus_MatchesBySubjectIgnoringCaseAndSpaces_AndPrefersSentThenNewest()
        {
            string subject = "Informacja o naliczonych składkach ZUS za okres listopad 2026 dla ABC";
            var mails = new[]
            {
                Mail(1, subject, "Szkice", "2026-12-10"),
                Mail(2, "informacja o naliczonych  składkach zus za okres listopad 2026 dla abc", "Wysłane", "2026-12-12", "k@x.pl"),
                Mail(3, "Informacja o naliczonych składkach ZUS za okres listopad 2026 dla INNY", "Wysłane", "2026-12-12"),
            };
            Assert.Equal(2, KadryMaileLogic.FindExisting(mails, KadryMailKind.Zus, subject, "k@x.pl", Nov2026).Id);
            Assert.Null(KadryMaileLogic.FindExisting(mails, KadryMailKind.Zus, "Zupelnie inny temat", "k@x.pl", Nov2026));
        }

        [Fact]
        public void FindExisting_Pit_NeedsSameRecipientAndDateFromStartOfNextMonth()
        {
            string subject = "Wyliczona zaliczka na podatek PIT dla ABC";   // temat PIT nie ma okresu
            var mails = new[]
            {
                Mail(1, subject, "Wysłane", "2026-11-17", "k@x.pl"),   // mail za poprzedni miesiac (przed 1.12) - nie jest dublem
                Mail(2, subject, "Wysłane", "2026-12-15", "inny@x.pl"),  // inny adresat
                Mail(3, subject, "Zaplanowane-nexo", "2026-12-15", "K@x.pl"),
            };
            var found = KadryMaileLogic.FindExisting(mails, KadryMailKind.Pit, subject, "k@x.pl", Nov2026);
            Assert.Equal(3, found.Id);
            Assert.Null(KadryMaileLogic.FindExisting(mails, KadryMailKind.Pit, subject, null, Nov2026));
            Assert.Null(KadryMaileLogic.FindExisting(mails.Take(1), KadryMailKind.Pit, subject, "k@x.pl", Nov2026));
        }

        [Theory]
        [InlineData("Wysłane", KadryMailState.Sent)]
        [InlineData("Zaplanowane-nexo", KadryMailState.Scheduled)]
        [InlineData("Zaplanowane", KadryMailState.Scheduled)]
        [InlineData("Szkice", KadryMailState.Draft)]
        [InlineData("Skrzynka nadawcza", KadryMailState.Other)]
        [InlineData(null, KadryMailState.Other)]
        public void StateFromFolder_MapsMailboxFolders(string folder, string expected)
        {
            Assert.Equal(expected, KadryMaileLogic.StateFromFolder(folder));
        }

        [Fact]
        public void LastTemplateMail_IsLatestSentMailToThatRecipient()
        {
            var mails = new[]
            {
                Mail(1, "a", "Wysłane", "2026-10-15", "k@x.pl"),
                Mail(2, "b", "Wysłane", "2026-11-17", "K@x.pl"),
                Mail(3, "c", "Szkice", "2026-12-01", "k@x.pl"),         // szkic sie nie liczy
                Mail(4, "d", "Wysłane", "2026-12-02", "inny@x.pl"),
            };
            Assert.Equal(new DateTime(2026, 11, 17), KadryMaileLogic.LastTemplateMail(mails, "k@x.pl"));
            Assert.Null(KadryMaileLogic.LastTemplateMail(mails, "nikt@x.pl"));
            Assert.Null(KadryMaileLogic.LastTemplateMail(mails, null));
        }

        // ---- zlecenie i wynik ----

        private static KadryMaileRequest Request(Action<KadryMaileRequest> change = null)
        {
            var request = new KadryMaileRequest
            {
                PeriodYear = 2026, PeriodMonth = 11,
                ClientDatabases = new List<KadryClientDatabase> { new() { Nip = "1234567890", DatabaseName = "Nexo_ABC" } },
            };
            change?.Invoke(request);
            return request;
        }

        [Fact]
        public void ValidateRequest_AcceptsGoodRequestAndRejectsBadOnes()
        {
            Assert.Null(KadryMaileLogic.ValidateRequest(Request()));
            Assert.NotNull(KadryMaileLogic.ValidateRequest(Request(r => r.PeriodMonth = 13)));
            Assert.NotNull(KadryMaileLogic.ValidateRequest(Request(r => r.ClientDatabases = new())));
            Assert.NotNull(KadryMaileLogic.ValidateRequest(Request(r => r.OfficeDatabase = "master")));
            Assert.NotNull(KadryMaileLogic.ValidateRequest(Request(r => r.MailAccountAddress = "brak")));
            Assert.NotNull(KadryMaileLogic.ValidateRequest(null));
        }

        [Fact]
        public void ExistingOnly_ReportsExistingMailStateWithoutCreating()
        {
            var preview = new KadryMailPreview
            {
                Kind = KadryMailKind.Zus, Recipient = "k@x.pl", ExistingMessageId = 77, ExistingState = KadryMailState.Sent, ExistingAt = "2026-12-12T10:00:00",
            };
            var result = KadryMaileLogic.ExistingOnly("1234567890", preview);
            Assert.True(result.AlreadyExisted);
            Assert.Equal(77, result.MessageId);
            Assert.Equal("2026-12-12T10:00:00", result.SentAt);
            Assert.Null(result.Error);

            var noRecipient = KadryMaileLogic.ExistingOnly("1", new KadryMailPreview { Kind = KadryMailKind.Pit, RecipientNote = KadryMaileLogic.NoRecipientNote });
            Assert.False(noRecipient.AlreadyExisted);
            Assert.Equal(KadryMaileLogic.NoRecipientNote, noRecipient.Error);
        }

        [Fact]
        public void Summary_CountsScheduledExistingAndFailed()
        {
            var items = new List<KadryMailResult>
            {
                new() { State = KadryMailState.Scheduled },
                new() { State = KadryMailState.Sent, AlreadyExisted = true },
                new() { Error = "x" },
            };
            Assert.Equal("Maili: 3, zaplanowano: 1, już istniało: 1, błędów: 1.", KadryMaileLogic.Summary(items));
        }
    }
}
