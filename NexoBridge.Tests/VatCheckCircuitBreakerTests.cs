using System;
using NexoBridge.Services;
using Xunit;

namespace NexoBridge.Tests
{
    // Bezpiecznik Białej Listy VAT (14.12.2026: serwis MF odpowiadał 503 po 15 s, audyt części paczki trwał 10-30 min).
    [Collection("VatCheckCircuitBreaker")]
    public class VatCheckCircuitBreakerTests
    {
        private DateTime _now = new DateTime(2026, 12, 14, 13, 0, 0, DateTimeKind.Utc);

        public VatCheckCircuitBreakerTests() => VatCheckCircuitBreaker.ResetShared();

        private VatCheckCircuitBreaker Nowy() => new VatCheckCircuitBreaker(() => _now);

        [Fact]
        public void OtwieraSiePoTrzechKolejnychBledach()
        {
            var breaker = Nowy();
            breaker.RecordFailure();
            breaker.RecordFailure();
            Assert.False(breaker.IsOpen);
            breaker.RecordFailure();
            Assert.True(breaker.IsOpen);
        }

        [Fact]
        public void SukcesZerujeLicznikBledow()
        {
            var breaker = Nowy();
            breaker.RecordFailure();
            breaker.RecordFailure();
            breaker.RecordSuccess();
            breaker.RecordFailure();
            breaker.RecordFailure();
            Assert.False(breaker.IsOpen);
        }

        [Fact]
        public void KolejneZadanieWCzasieKarenckiOtwieraSiePoJednymBledzie()
        {
            var pierwsze = Nowy();
            for (int i = 0; i < 3; i++) pierwsze.RecordFailure();

            _now = _now.AddMinutes(5);
            var drugie = Nowy();
            drugie.RecordFailure();
            Assert.True(drugie.IsOpen);
        }

        [Fact]
        public void PoKarencjiZnowuTrzebaTrzechBledow()
        {
            var pierwsze = Nowy();
            for (int i = 0; i < 3; i++) pierwsze.RecordFailure();

            _now = _now.AddMinutes(VatCheckCircuitBreaker.CooldownMinutes + 1);
            var drugie = Nowy();
            drugie.RecordFailure();
            Assert.False(drugie.IsOpen);
        }

        [Fact]
        public void UdaneSprawdzenieKasujeKarencje()
        {
            var pierwsze = Nowy();
            for (int i = 0; i < 3; i++) pierwsze.RecordFailure();

            var drugie = Nowy();
            drugie.RecordSuccess();
            var trzecie = Nowy();
            trzecie.RecordFailure();
            Assert.False(trzecie.IsOpen);
        }
    }
}
