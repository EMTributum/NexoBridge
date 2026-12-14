using System;

namespace NexoBridge.Services
{
    // Bezpiecznik sprawdzania Białej Listy VAT. Gdy serwis MF nie odpowiada (każde zapytanie czeka ~15 s na błąd),
    // audyt 40-120 dokumentów trwał 10-30 min i blokował kolejkę NexoBridge (14.12.2026: lista rozliczeń niedostępna).
    // Po kilku kolejnych wyjątkach połączenia reszta sprawdzeń w tym zadaniu jest pomijana. Wynik jest pamiętany przez
    // CooldownMinutes także dla kolejnych zadań (np. następnej części paczki) - wtedy wystarcza jedna nieudana próba.
    public class VatCheckCircuitBreaker
    {
        public const int FailuresToOpen = 3;
        public const int CooldownMinutes = 15;

        private static readonly object SharedLock = new object();
        private static DateTime _sharedUnavailableUntilUtc = DateTime.MinValue;

        private readonly Func<DateTime> _utcNow;
        private int _consecutiveFailures;

        public VatCheckCircuitBreaker(Func<DateTime> utcNow = null)
        {
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public bool IsOpen { get; private set; }

        private int Threshold
        {
            get
            {
                lock (SharedLock)
                {
                    return _utcNow() < _sharedUnavailableUntilUtc ? 1 : FailuresToOpen;
                }
            }
        }

        public void RecordSuccess()
        {
            _consecutiveFailures = 0;
            lock (SharedLock)
            {
                _sharedUnavailableUntilUtc = DateTime.MinValue;
            }
        }

        public void RecordFailure()
        {
            _consecutiveFailures++;
            if (_consecutiveFailures < Threshold)
            {
                return;
            }

            IsOpen = true;
            lock (SharedLock)
            {
                _sharedUnavailableUntilUtc = _utcNow().AddMinutes(CooldownMinutes);
            }
        }

        // Tylko do testów - stan współdzielony między zadaniami.
        public static void ResetShared()
        {
            lock (SharedLock)
            {
                _sharedUnavailableUntilUtc = DateTime.MinValue;
            }
        }
    }
}
