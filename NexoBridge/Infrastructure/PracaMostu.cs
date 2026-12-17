using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace NexoBridge.Infrastructure
{
    /// <summary>
    /// Co most robi w tej chwili - podstawa bezpiecznej aktualizacji (scripts/aktualizuj-nexobridge.ps1).
    /// Liczy trzy rzeczy: zapytania HTTP w trakcie, zlecenia w kolejkach (czekające i wykonywane) oraz aktywne
    /// i oczekujące sesje Sfery. Skrypt aktualizacji najpierw "wstrzymuje" most (nowe zlecenia dostają 503
    /// z nagłówkiem X-NexoBridge-Aktualizacja i Retry-After), potem czeka, aż wszystko się skończy, i dopiero
    /// wtedy podmienia program. Wstrzymanie jest dzierżawą: wygasa samo po CzasWstrzymania, jeśli skrypt go nie
    /// odnowi - przerwany skrypt nie zostawi mostu zablokowanego. Tylko pamięć procesu (most zostaje bezstanowy):
    /// po restarcie most startuje zawsze niewstrzymany.
    /// </summary>
    public sealed class PracaMostu
    {
        public static PracaMostu Biezaca { get; } = new PracaMostu();

        public static readonly TimeSpan CzasWstrzymania = TimeSpan.FromMinutes(2);

        private readonly Func<DateTime> _teraz;
        private readonly ConcurrentDictionary<string, StanKolejki> _kolejki = new(StringComparer.Ordinal);
        private int _zapytania;
        private int _sesjeSfery;
        private long _wstrzymanyDoTicks;
        private long _ostatniaPracaTicks;

        public PracaMostu(Func<DateTime> teraz = null)
        {
            _teraz = teraz ?? (() => DateTime.UtcNow);
            _ostatniaPracaTicks = _teraz().Ticks;
        }

        public bool Wstrzymany => _teraz().Ticks < Interlocked.Read(ref _wstrzymanyDoTicks);

        /// <summary>Wstrzymuje przyjmowanie nowych zleceń na CzasWstrzymania (kolejne wywołanie przedłuża).</summary>
        public void Wstrzymaj() => Interlocked.Exchange(ref _wstrzymanyDoTicks, (_teraz() + CzasWstrzymania).Ticks);

        public void Wznow() => Interlocked.Exchange(ref _wstrzymanyDoTicks, 0);

        public IDisposable Zapytanie()
        {
            Interlocked.Increment(ref _zapytania);
            return new Zwolnienie(() => { Interlocked.Decrement(ref _zapytania); OdnotujKoniecPracy(); });
        }

        public IDisposable SesjaSfery()
        {
            Interlocked.Increment(ref _sesjeSfery);
            return new Zwolnienie(() => { Interlocked.Decrement(ref _sesjeSfery); OdnotujKoniecPracy(); });
        }

        internal StanKolejki Kolejka(string nazwa) => _kolejki.GetOrAdd(nazwa, _ => new StanKolejki(this));

        internal void OdnotujKoniecPracy() => Interlocked.Exchange(ref _ostatniaPracaTicks, _teraz().Ticks);

        /// <summary>
        /// Czy żądanie trzeba odrzucić, bo most jest wstrzymany: tylko te, które zlecają nową pracę (POST/PUT/PATCH/
        /// DELETE pod /api). Odczyty (GET) przechodzą - klasyfikator musi dokończyć odpytywanie trwających zleceń
        /// i odebrać ich wyniki. /api/aktualizacja (sam skrypt) nigdy nie jest odrzucane.
        /// </summary>
        public bool CzyOdrzucic(string metoda, string sciezka)
        {
            if (!Wstrzymany || string.IsNullOrEmpty(sciezka))
            {
                return false;
            }

            bool zlecenie = !(string.Equals(metoda, "GET", StringComparison.OrdinalIgnoreCase)
                || string.Equals(metoda, "HEAD", StringComparison.OrdinalIgnoreCase)
                || string.Equals(metoda, "OPTIONS", StringComparison.OrdinalIgnoreCase));
            return zlecenie
                && sciezka.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                && !sciezka.StartsWith("/api/aktualizacja", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Czy żądanie liczy się jako praca (bez /ping, huba SignalR - stałe połączenie - i samego skryptu).</summary>
        public static bool CzyLiczycZapytanie(string sciezka) =>
            !string.IsNullOrEmpty(sciezka)
            && !sciezka.StartsWith("/ping", StringComparison.OrdinalIgnoreCase)
            && !sciezka.StartsWith("/progressHub", StringComparison.OrdinalIgnoreCase)
            && !sciezka.StartsWith("/api/aktualizacja", StringComparison.OrdinalIgnoreCase);

        public StanPracy Stan()
        {
            var kolejki = _kolejki
                .Select(k => new StanKolejkiDto(k.Key, Math.Max(0, k.Value.Czeka), k.Value.WTrakcie))
                .Where(k => k.Czeka > 0 || k.WTrakcie)
                .OrderBy(k => k.Nazwa, StringComparer.Ordinal)
                .ToList();
            int zapytania = Math.Max(0, Volatile.Read(ref _zapytania));
            int sesje = Math.Max(0, Volatile.Read(ref _sesjeSfery));
            bool bezczynny = zapytania == 0 && sesje == 0 && kolejki.Count == 0;
            DateTime teraz = _teraz();
            long wstrzymanyDo = Interlocked.Read(ref _wstrzymanyDoTicks);
            double bezczynnyOd = bezczynny
                ? Math.Max(0, (teraz - new DateTime(Interlocked.Read(ref _ostatniaPracaTicks), DateTimeKind.Utc)).TotalSeconds)
                : 0;
            return new StanPracy(
                Wstrzymany: teraz.Ticks < wstrzymanyDo,
                WstrzymanyDoUtc: teraz.Ticks < wstrzymanyDo ? new DateTime(wstrzymanyDo, DateTimeKind.Utc) : null,
                Bezczynny: bezczynny,
                BezczynnyOdSekund: Math.Round(bezczynnyOd, 1),
                Zapytania: zapytania,
                SesjeSfery: sesje,
                Kolejki: kolejki);
        }

        private sealed class Zwolnienie : IDisposable
        {
            private Action _akcja;

            public Zwolnienie(Action akcja) => _akcja = akcja;

            public void Dispose() => Interlocked.Exchange(ref _akcja, null)?.Invoke();
        }
    }

    internal sealed class StanKolejki
    {
        private readonly PracaMostu _praca;
        private int _czeka;
        private int _wTrakcie;

        public StanKolejki(PracaMostu praca) => _praca = praca;

        public int Czeka => Volatile.Read(ref _czeka);

        public bool WTrakcie => Volatile.Read(ref _wTrakcie) > 0;

        public void Dodano() => Interlocked.Increment(ref _czeka);

        public void Rozpoczeto()
        {
            Interlocked.Increment(ref _wTrakcie);
            Interlocked.Decrement(ref _czeka);
        }

        public void Zakonczono()
        {
            if (Interlocked.Exchange(ref _wTrakcie, 0) > 0)
            {
                _praca.OdnotujKoniecPracy();
            }
        }
    }

    /// <summary>
    /// Kolejka zleceń jednego workera z licznikiem pracy. Workery biorą zlecenia po jednym w pętli (SingleReader),
    /// więc zlecenie wzięte z kolejki trwa do chwili, gdy worker sięga po następne - wtedy poprzednie uznajemy
    /// za zakończone (łącznie z wysłaniem raportu po zakończeniu).
    /// </summary>
    public sealed class SledzonaKolejka<T>
    {
        private readonly Channel<T> _kanal = Channel.CreateUnbounded<T>(new UnboundedChannelOptions { SingleReader = true });
        private readonly StanKolejki _stan;

        public SledzonaKolejka(string nazwa, PracaMostu praca = null)
        {
            _stan = (praca ?? PracaMostu.Biezaca).Kolejka(nazwa);
        }

        public async ValueTask DodajAsync(T zlecenie)
        {
            _stan.Dodano();
            await _kanal.Writer.WriteAsync(zlecenie);
        }

        public async ValueTask<T> PobierzAsync(CancellationToken cancellationToken)
        {
            _stan.Zakonczono();
            T zlecenie = await _kanal.Reader.ReadAsync(cancellationToken);
            _stan.Rozpoczeto();
            return zlecenie;
        }
    }

    public sealed record StanKolejkiDto(string Nazwa, int Czeka, bool WTrakcie);

    public sealed record StanPracy(
        bool Wstrzymany,
        DateTime? WstrzymanyDoUtc,
        bool Bezczynny,
        double BezczynnyOdSekund,
        int Zapytania,
        int SesjeSfery,
        IReadOnlyList<StanKolejkiDto> Kolejki);
}
