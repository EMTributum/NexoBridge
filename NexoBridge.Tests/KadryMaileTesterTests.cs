using System;
using System.Collections.Generic;
using System.Linq;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Testy testera: granice rozpoznawania dubli (ZUS s.c., PIT bez okresu w temacie, mail reczny). Opisuja OBECNE zachowanie.
    public class KadryMaileTesterTests
    {
        private static readonly DateTime Nov2026 = new DateTime(2026, 11, 1);
        private static readonly DateTime Oct2026 = new DateTime(2026, 10, 1);

        private static KadryExistingMail Mail(int id, string subject, string folder, string at, params string[] to) => new()
        {
            Id = id, Subject = subject, Folder = folder, At = DateTime.Parse(at), Recipients = to.ToList(),
        };

        [Fact]
        public void FindExisting_Zus_TwoPayersOfScHaveSeparateExistingMails()
        {
            string a = "Informacja o naliczonych składkach ZUS za okres listopad 2026 dla JAN KOWALSKI";
            string b = "Informacja o naliczonych składkach ZUS za okres listopad 2026 dla ANNA NOWAK";
            var mails = new[] { Mail(1, a, "Wysłane", "2026-12-05", "k@x.pl") };
            Assert.Equal(1, KadryMaileLogic.FindExisting(mails, KadryMailKind.Zus, a, "k@x.pl", Nov2026).Id);
            Assert.Null(KadryMaileLogic.FindExisting(mails, KadryMailKind.Zus, b, "k@x.pl", Nov2026));
        }

        [Fact]
        public void FindExisting_Zus_ManualMailToAnotherAddressStillCountsAsExisting()
        {
            string s = "Informacja o naliczonych składkach ZUS za okres listopad 2026 dla ABC";
            var mails = new[] { Mail(7, s, "Wysłane", "2026-12-05", "ksiegowa@klient.pl") };
            Assert.Equal(7, KadryMaileLogic.FindExisting(mails, KadryMailKind.Zus, s, "biuro@klient.pl", Nov2026).Id);
        }

        [Fact]
        public void FindExisting_Pit_ManualMailToAnotherAddressIsNotRecognized_KnownLimit()
        {
            // FYI: temat PIT nie ma okresu, wiec dubel rozpoznajemy po adresacie. Kadry wyslaly recznie na inny adres - robot wysle drugi.
            string s = "Wyliczona zaliczka na podatek PIT dla ABC";
            var mails = new[] { Mail(7, s, "Wysłane", "2026-12-05", "ksiegowa@klient.pl") };
            Assert.Null(KadryMaileLogic.FindExisting(mails, KadryMailKind.Pit, s, "biuro@klient.pl", Nov2026));
        }

        [Fact]
        public void FindExisting_Pit_WindowHasUpperBound()
        {
            // Mail PIT za listopad wyslany w grudniu NIE jest dublem PIT za pazdziernik (okno [1. dzien M+1, 1. dzien M+2)).
            string s = "Wyliczona zaliczka na podatek PIT dla ABC";
            var mails = new[] { Mail(9, s, "Wysłane", "2026-12-05", "k@x.pl") };
            Assert.Null(KadryMaileLogic.FindExisting(mails, KadryMailKind.Pit, s, "k@x.pl", Oct2026));
            Assert.NotNull(KadryMaileLogic.FindExisting(mails, KadryMailKind.Pit, s, "k@x.pl", Nov2026));
        }

        [Fact]
        public void FindExisting_Pit_MailWithoutDateIsNotSeenByBothSides()
        {
            var m = Mail(3, "Wyliczona zaliczka na podatek PIT dla ABC", "Szkice", "2026-12-05", "k@x.pl");
            m.At = DateTime.MinValue;   // szkic bez daty (COALESCE(DataWyslania, DataOdebrania) = NULL)
            Assert.Null(KadryMaileLogic.FindExisting(new[] { m }, KadryMailKind.Pit, m.Subject, "k@x.pl", Nov2026));
        }

        [Fact]
        public void ExistingOnly_DraftAndOtherFolderStatesAreReturnedWithoutError()
        {
            var p = new KadryMailPreview { Kind = KadryMailKind.Zus, Payer = "A", Recipient = "k@x.pl", ExistingMessageId = 4, ExistingState = KadryMailState.Other };
            var r = KadryMaileLogic.ExistingOnly("1234567890", p);
            Assert.True(r.AlreadyExisted);
            Assert.Null(r.Error);
            Assert.Equal(KadryMailState.Other, r.State);
        }
    }
}
