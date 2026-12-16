using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Protokół procesu potomnego doręczenia faktur (stdin/stdout/stderr). Sama wysyłka w procesie potomnym działa jak
    // wcześniej w procesie mostu - zmieniło się tylko to, że każde zlecenie ma świeży stan statyczny nexo.
    public class InvoiceDeliveryWorkerProtocolTests
    {
        [Fact]
        public void Postep_PolskieZnakiIPionowaKreskaPrzechodzaBezZmian()
        {
            string linia = InvoiceDeliveryWorkerProtocol.ProgressLine(45, "Faktura 1/2 | Błąd wysyłki: żółć");

            Assert.True(linia.All(c => c < 128)); // same znaki ASCII - strona kodowa konsoli nic nie zepsuje
            Assert.True(InvoiceDeliveryWorkerProtocol.TryParseProgress(linia, out int procent, out string wiadomosc));
            Assert.Equal(45, procent);
            Assert.Equal("Faktura 1/2 | Błąd wysyłki: żółć", wiadomosc);
        }

        [Fact]
        public void Log_ZachowujePoziomIWieleLinii()
        {
            string tekst = "[DORĘCZENIE KSeF] Faktura FS 1585/2026\nSystem.ObjectDisposedException: ...\n   at X";
            string linia = InvoiceDeliveryWorkerProtocol.LogLine(LogLevel.Error, tekst);

            Assert.DoesNotContain('\n', linia);
            Assert.True(InvoiceDeliveryWorkerProtocol.TryParseLog(linia, out LogLevel poziom, out string odczytany));
            Assert.Equal(LogLevel.Error, poziom);
            Assert.Equal(tekst, odczytany);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("Ładowanie bibliotek nexo...")]          // obcy tekst Sfery na stdout
        [InlineData("###DELIVERY_PROGRESS###abc|\"x\"")]   // zepsuty procent
        [InlineData("###DELIVERY_PROGRESS###10|nie-json")]
        public void Postep_ObceLinieSaIgnorowane(string linia)
            => Assert.False(InvoiceDeliveryWorkerProtocol.TryParseProgress(linia, out _, out _));

        [Fact]
        public void Wynik_DajeSieWyciacSposrodObcegoTekstu()
        {
            var report = new InvoiceDeliveryReport
            {
                JobId = "job-1",
                Items = new List<InvoiceDeliveryItem>
                {
                    new() { InvoiceId = 104846, InvoiceNumber = "FS 1585/2026", KsefStatus = "failed", KsefMessage = "Błąd wysyłki do KSeF" },
                },
            };
            string stdout = "śmieci Sfery\n" + InvoiceDeliveryWorkerProtocol.ResultLine(report) + "\nkoniec\n";

            string json = KadryListyPlacService.ExtractBetweenMarkers(
                stdout, InvoiceDeliveryWorkerProtocol.ResultStartMarker, InvoiceDeliveryWorkerProtocol.ResultEndMarker);
            var odczytany = System.Text.Json.JsonSerializer.Deserialize<InvoiceDeliveryReport>(json);

            Assert.Equal("FS 1585/2026", odczytany.Items.Single().InvoiceNumber);
            Assert.Equal("Błąd wysyłki do KSeF", odczytany.Items.Single().KsefMessage);
        }

        [Fact]
        public void Limit_RosnieZLiczbaFakturIJestKrotszyNizCzekanieKlasyfikatora()
        {
            // Klasyfikator (nexo_billing_client.invoice_delivery_timeout_seconds) czeka 300 s + 150 s na fakturę.
            foreach (int faktur in new[] { 0, 1, 5 })
            {
                double klasyfikator = 300 + System.Math.Max(faktur, 1) * 150;
                Assert.True(InvoiceDeliveryWorkerProtocol.Timeout(faktur).TotalSeconds < klasyfikator);
            }

            Assert.True(InvoiceDeliveryWorkerProtocol.Timeout(5) > InvoiceDeliveryWorkerProtocol.Timeout(1));
        }
    }
}
