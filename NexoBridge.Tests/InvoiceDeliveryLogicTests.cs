using System.Collections.Generic;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Reguły doręczenia faktur automatu (KSeF + mail). Sama Sfera (wysyłka, wydruk, poczta) sprawdzona na żywej bazie
    // biura w NexoBridgeKonsola: FS 1582/2026 i FS 1583/2026 (09.12.2026).
    public class InvoiceDeliveryLogicTests
    {
        [Theory]
        [InlineData(null, InvoiceDeliveryLogic.KrokKsef.Wyslij)]   // brak e-Faktury
        [InlineData((byte)0, InvoiceDeliveryLogic.KrokKsef.Wyslij)] // do wysłania, nie wygenerowano
        [InlineData((byte)1, InvoiceDeliveryLogic.KrokKsef.Wyslij)] // do wysłania
        [InlineData((byte)4, InvoiceDeliveryLogic.KrokKsef.Wyslij)] // błąd wysyłki bez numeru - ponawiamy (FS 1582)
        [InlineData((byte)2, InvoiceDeliveryLogic.KrokKsef.DopytajOWynik)] // w trakcie wysyłania
        [InlineData((byte)3, InvoiceDeliveryLogic.KrokKsef.DopytajOWynik)] // wysłano
        [InlineData((byte)8, InvoiceDeliveryLogic.KrokKsef.Blad)]   // niezgodna ze schematem - do człowieka
        [InlineData((byte)9, InvoiceDeliveryLogic.KrokKsef.Blad)]   // nie dotyczy
        public void UstalKrokKsef_BezNumeru(byte? status, InvoiceDeliveryLogic.KrokKsef oczekiwany)
            => Assert.Equal(oczekiwany, InvoiceDeliveryLogic.UstalKrokKsef(status, null));

        [Theory]
        [InlineData((byte)4)]
        [InlineData((byte)6)]
        [InlineData(null)]
        public void UstalKrokKsef_ZNumeremNigdyNieWysylaDrugiRaz(byte? status)
            => Assert.Equal(InvoiceDeliveryLogic.KrokKsef.Gotowe,
                InvoiceDeliveryLogic.UstalKrokKsef(status, "5783151308-20261209-5C12AE400003-EE"));

        [Fact]
        public void WybierzAdresata_Podstawowy()
            => Assert.Equal("martyna@lekso.pl", InvoiceDeliveryLogic.WybierzAdresata(new List<(string, bool)>
            {
                ("lekso@lekso.pl", false),
                (" martyna@lekso.pl ", true),
            }));

        [Fact]
        public void WybierzAdresata_JedynyBezPodstawowego()
            => Assert.Equal("a@b.pl", InvoiceDeliveryLogic.WybierzAdresata(new List<(string, bool)> { ("a@b.pl", false) }));

        [Fact]
        public void WybierzAdresata_KilkaBezPodstawowego_NieZgaduje()
            => Assert.Null(InvoiceDeliveryLogic.WybierzAdresata(new List<(string, bool)> { ("a@b.pl", false), ("c@d.pl", false) }));

        [Fact]
        public void WybierzAdresata_TenSamAdresDwaRazy_ToJedenAdres()
            => Assert.Equal("a@b.pl", InvoiceDeliveryLogic.WybierzAdresata(new List<(string, bool)> { ("a@b.pl", false), ("A@B.pl", false) }));

        [Fact]
        public void WybierzAdresata_Brak()
        {
            Assert.Null(InvoiceDeliveryLogic.WybierzAdresata(new List<(string, bool)>()));
            Assert.Null(InvoiceDeliveryLogic.WybierzAdresata(new List<(string, bool)> { ("  ", true) }));
            Assert.Null(InvoiceDeliveryLogic.WybierzAdresata(null));
        }

        [Fact]
        public void NazwaPliku_JakWSubiekcie()
            => Assert.Equal("FS 1583_2026", InvoiceDeliveryLogic.NazwaPliku("FS 1583/2026"));

        [Fact]
        public void TrescMaila_JakSzablonWysylkaDokumentow()
            => Assert.Equal("<p>Szanowni Państwo!</p><p>W załączeniu przesyłamy dokument <b>FS 1583/2026</b>.</p>",
                InvoiceDeliveryLogic.TrescMaila("FS 1583/2026"));
    }
}
