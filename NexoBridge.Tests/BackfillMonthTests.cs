using System;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    public class BackfillMonthTests
    {
        private sealed class FakeVat
        {
            public DateTime DataWystawienia { get; set; }
            public DateTime DataSprzedazyOtrzymania { get; set; }
            public DateTime PreviewMinimalnyMiesiacNaliczenia { get; set; }
        }

        private sealed class FakeKpir
        {
            public DateTime DataZdarzenia { get; set; }
            public DateTime DataZapisu { get; set; }
        }

        private sealed class FakeBezPolaMiesiaca
        {
            public DateTime DataWystawienia { get; set; }
        }

        [Fact]
        public void Vat_UzywaMiesiacaRozliczeniaVat()
        {
            var vat = new FakeVat
            {
                DataWystawienia = new DateTime(2026, 10, 29),
                DataSprzedazyOtrzymania = new DateTime(2026, 11, 30),
                PreviewMinimalnyMiesiacNaliczenia = new DateTime(2026, 11, 1)
            };
            Assert.Equal(new DateTime(2026, 11, 1), BackfillService.ResolveMonth(vat, "VAT"));
        }

        [Fact]
        public void Kpir_UzywaDatyZapisuNieZdarzenia()
        {
            var kpir = new FakeKpir { DataZdarzenia = new DateTime(2026, 9, 29), DataZapisu = new DateTime(2026, 10, 31) };
            Assert.Equal(new DateTime(2026, 10, 1), BackfillService.ResolveMonth(kpir, "KPiR"));
        }

        [Fact]
        public void PustaDataZapisu_RokPierwszy_SpadaNaDateZdarzenia()
        {
            // default(DateTime) to brak daty (kolumna bez wartości), nie miesiąc zapisu.
            var kpir = new FakeKpir { DataZapisu = default, DataZdarzenia = new DateTime(2026, 5, 20) };
            Assert.Equal(new DateTime(2026, 5, 1), BackfillService.ResolveMonth(kpir, "KPiR"));
            var vat = new FakeVat { PreviewMinimalnyMiesiacNaliczenia = default, DataSprzedazyOtrzymania = default, DataWystawienia = new DateTime(2026, 6, 2) };
            Assert.Equal(new DateTime(2026, 6, 1), BackfillService.ResolveMonth(vat, "VAT"));
        }

        [Fact]
        public void BrakPolaMiesiaca_SpadaNaDatyDokumentu()
        {
            var zapis = new FakeBezPolaMiesiaca { DataWystawienia = new DateTime(2026, 3, 17) };
            Assert.Equal(new DateTime(2026, 3, 1), BackfillService.ResolveMonth(zapis, "VAT"));
        }

        [Fact]
        public void BrakJakiejkolwiekDaty_ZwracaNull()
        {
            Assert.Null(BackfillService.ResolveMonth(new object(), "DK"));
        }
    }
}
