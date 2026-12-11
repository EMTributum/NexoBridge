using System;
using System.Collections.Generic;
using System.Linq;
using NexoBridge.Models;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Zabezpieczenia maili kadr: adres odbiorcy, znaki sterujace, nadawca, pomijanie maili juz zlecanych.
    public class KadryMaileHardeningTests
    {
        [Theory]
        [InlineData("k@x.pl", true)]
        [InlineData("jan.kowalski+biuro@firma.com.pl", true)]
        [InlineData("a@x.pl;b@y.pl", false)]
        [InlineData("a@x.pl,b@y.pl", false)]
        [InlineData("a@x.pl b@y.pl", false)]
        [InlineData("a@x.pl\r\nBcc: z@z.pl", false)]
        [InlineData("a@@x.pl", false)]
        [InlineData("@x.pl", false)]
        [InlineData("a@x", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsSingleEmail(string address, bool expected) => Assert.Equal(expected, KadryMaileLogic.IsSingleEmail(address));

        [Fact]
        public void ChooseRecipient_InvalidAddressMeansNoRecipient()
        {
            var contacts = new Dictionary<string, List<KadryMailContact>>
            {
                ["1234567890"] = new() { new KadryMailContact { SubjectId = 1, Active = true, Primary = true, Address = "a@x.pl;b@y.pl" } },
            };
            var (address, note) = KadryMaileLogic.ChooseRecipient(contacts, "1234567890");
            Assert.Null(address);
            Assert.Contains("ustal adresata w Nexo", note);
        }

        [Fact]
        public void Fill_StripsControlCharactersFromValues()
        {
            var values = new Dictionary<string, string> { ["platnik"] = "ABC\r\nBcc: x@y.pl\t" };
            var (subject, html, _) = KadryMaileLogic.Fill("Temat <<platnik>>", "<p>&lt;&lt;platnik&gt;&gt;</p>", values);
            Assert.DoesNotContain('\r', subject);
            Assert.DoesNotContain('\n', subject);
            Assert.DoesNotContain('\n', html);
            Assert.Equal("Temat ABCBcc: x@y.pl", subject);
        }

        private static KadryMaileRequest Request(string sender) => new()
        {
            PeriodYear = 2026, PeriodMonth = 11, MailAccountAddress = sender,
            ClientDatabases = new List<KadryClientDatabase> { new() { Nip = "1234567890", DatabaseName = "Nexo_A" } },
        };

        [Fact]
        public void ValidateRequest_OnlyConfiguredSenderIsAccepted()
        {
            Assert.Null(KadryMaileLogic.ValidateRequest(Request("kadry@emtributum.pl")));
            Assert.Null(KadryMaileLogic.ValidateRequest(Request(" KADRY@emtributum.pl ")));
            Assert.NotNull(KadryMaileLogic.ValidateRequest(Request("inny@emtributum.pl")));
        }

        [Fact]
        public void RemoveSkipped_DropsOnlyMailsAlreadyOrderedByClassifier()
        {
            KadryMaileClientDrafts Client() => new()
            {
                Preview = new KadryMaileClientPreview { Nip = "123-456-78-90" },
                Drafts = new List<KadryMailDraft>
                {
                    new() { Preview = new KadryMailPreview { Kind = KadryMailKind.Zus, Payer = "Jan  Kowalski" } },
                    new() { Preview = new KadryMailPreview { Kind = KadryMailKind.Zus, Payer = "Anna Nowak" } },
                    new() { Preview = new KadryMailPreview { Kind = KadryMailKind.Pit, Payer = "Firma" } },
                },
            };
            var composed = new List<KadryMaileClientDrafts> { Client() };
            KadryMaileLogic.RemoveSkipped(composed, new[] { new KadryMailKey { Nip = "1234567890", Kind = "ZUS", Payer = "jan kowalski" } });
            Assert.Equal(new[] { "Anna Nowak", "Firma" }, composed[0].Drafts.Select(d => d.Preview.Payer).ToArray());
            Assert.Equal(2, composed[0].Preview.Mails.Count);
        }
    }
}
