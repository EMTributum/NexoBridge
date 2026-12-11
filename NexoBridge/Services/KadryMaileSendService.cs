using InsERT.Moria.KlientPoczty;
using InsERT.Moria.ModelDanych;
using InsERT.Moria.Sfera;
using Microsoft.Extensions.Logging;
using NexoBridge.Models;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using static NexoBridge.Services.SferaReflectionHelpers;

namespace NexoBridge.Services
{
    /// <summary>
    /// Zapis maili kadr (ZUS i PIT od wypłat) w bazie biura przez Sferę i zaplanowanie wysyłki "teraz, może wysłać inny użytkownik" - jak
    /// InvoiceDeliveryService. Sfera nie wysyła wiadomości sama: wysyła je otwarty program Nexo osoby z dostępem do skrzynki kadry@.
    /// Przeniesione z NexoBridgeKonsola Program.KadryMaileTest.cs (sprawdzone 10.12.2026: mail zapisany, zaplanowany i wysłany).
    /// Pułapka: w zapytaniach Sfery porównania string.Equals(..., StringComparison) tylko po .ToList() (dostawca zapytań ich nie obsługuje).
    ///
    /// Treść i dane składa KadryMaileSqlService (odczyt SQL); ta klasa niczego nie czyta z baz klientów. Przed zapisem sprawdzone jest, czy
    /// mail kadr tego rodzaju już istnieje (także wysłany ręcznie) - wtedy tylko zwracamy jego stan, nowego nie tworzymy.
    /// </summary>
    public class KadryMaileSendService
    {
        private readonly Uchwyt _sfera;
        private readonly ILogger<KadryMaileSendService> _logger;

        public KadryMaileSendService(Uchwyt sfera, ILogger<KadryMaileSendService> logger)
        {
            _sfera = sfera;
            _logger = logger;
        }

        private const string NotSavedText = "Nexo nie zapisało maila – szczegóły w logu mostu";

        /// <summary>Wynik dla jednego maila; nie rzuca wyjątków (błąd trafia do wyniku).</summary>
        public KadryMailResult Send(string nip, KadryMailDraft draft, string senderAddress, CancellationToken token)
        {
            KadryMailPreview p = draft.Preview;
            var result = new KadryMailResult
            {
                Nip = nip, Kind = p.Kind, Payer = p.Payer, Recipient = p.Recipient, Subject = p.Subject, Amount = p.Amount,
            };
            try
            {
                token.ThrowIfCancellationRequested();
                if (p.ExistingMessageId != null)
                {
                    result.AlreadyExisted = true;
                    result.MessageId = p.ExistingMessageId;
                    result.State = p.ExistingState;
                    result.SentAt = p.ExistingState == KadryMailState.Sent ? p.ExistingAt : null;
                    return result;
                }

                if (!KadryMaileLogic.IsSingleEmail(p.Recipient))
                {
                    result.Error = string.IsNullOrWhiteSpace(p.Recipient) ? (p.RecipientNote ?? KadryMaileLogic.NoRecipientNote) : KadryMaileLogic.InvalidRecipientNote;
                    return result;
                }

                if (p.Warnings.Any(w => w.StartsWith("nieuzupełniony znacznik", StringComparison.Ordinal)))
                {
                    result.Error = "Szablon ma nieuzupełniony znacznik – nie wysyłam.";
                    return result;
                }

                CreateAndSchedule(draft, senderAddress, result);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[MAILE KADR] {Kind} {Payer}", p.Kind, p.Payer);
                result.Error = NotSavedText;   // szczegóły wyjątku tylko w logu mostu (nie trafiają na kartę)
            }
            return result;
        }

        private void CreateAndSchedule(KadryMailDraft draft, string senderAddress, KadryMailResult result)
        {
            IWiadomosciPocztowe wiadomosci = GetRequiredService<IWiadomosciPocztowe>(_sfera, DateTime.Today);
            IKopieWiadomosciPocztowych kopie = GetRequiredService<IKopieWiadomosciPocztowych>(_sfera, DateTime.Today);
            IKontaPocztowe konta = GetRequiredService<IKontaPocztowe>(_sfera, DateTime.Today);
            KontoPocztowe konto = konta.Dane.Wszystkie(new[] { "Podpisy" }).ToList()
                .FirstOrDefault(k => string.Equals(k.Adres, senderAddress, StringComparison.OrdinalIgnoreCase));
            if (konto == null)
            {
                result.Error = $"Brak konta pocztowego {senderAddress} w nexo.";
                return;
            }

            int messageId;
            using (IKopiaWiadomosciPocztowej kopia = wiadomosci.UtworzNowaWiadomosc(konto))
            {
                // null = zalogowany operator nie ma dostępu do konta pocztowego.
                IWiadomoscPocztowa wiadomosc = kopia?.Wiadomosc;
                if (wiadomosc == null)
                {
                    result.Error = $"Konto robota nie ma w nexo dostępu do konta pocztowego {senderAddress}.";
                    return;
                }

                WiadomoscPocztowa dane = wiadomosc.Dane;
                dane.Temat = result.Subject;
                dane.Adresaci.Add(new AdresatWiadomosciPocztowej { Adres = result.Recipient, Rodzaj = (byte)RodzajAdresata.Do });
                wiadomosc.UstawTresc(draft.Html, true);
                PodpisWiadomosci podpis = (konto.Podpisy ?? new List<PodpisWiadomosci>())
                    .OrderByDescending(s => s.DopisujDoNowejWiadomosci).FirstOrDefault();
                if (podpis != null)
                {
                    wiadomosc.WstawPodpis(podpis, true);
                }

                if (dane.Adresaci.Count != 1 || !string.Equals(dane.Adresaci.First().Adres, result.Recipient, StringComparison.OrdinalIgnoreCase))
                {
                    result.Error = "Nieoczekiwani adresaci w wiadomości – nie zapisuję.";
                    return;
                }

                if (!kopia.Zapisz())
                {
                    _logger.LogError("[MAILE KADR] nexo nie zapisało maila {Kind}: {Errors} {Errors2}", result.Kind, Errors(kopia.Bledy), Errors(wiadomosc.Bledy));
                    result.Error = NotSavedText;
                    return;
                }

                messageId = dane.Id;
            }

            result.MessageId = messageId;
            result.State = KadryMailState.Draft;
            var drafts = kopie.Dane.Wszystkie(new[] { "Wiadomosc", "Folder" }).Where(k => k.Wiadomosc != null && k.Wiadomosc.Id == messageId).ToList();
            if (drafts.Count != 1 || !string.Equals(drafts[0].Folder?.Nazwa, "Szkice", StringComparison.OrdinalIgnoreCase))
            {
                result.Error = $"Mail zapisany jako szkic (Id {messageId}), ale nie udało się go znaleźć w Szkicach – sprawdź w nexo.";
                return;
            }

            using IKopiaWiadomosciPocztowej bo = kopie.Znajdz(drafts[0]);
            bo.ZaplanujWyslanieWiadomosci(DateTime.Now, true);
            if (!bo.Zapisz())
            {
                _logger.LogError("[MAILE KADR] mail {Kind} (Id {Id}) zapisany jako szkic, ale nie zaplanowano wysyłki: {Errors}", result.Kind, messageId, Errors(bo.Bledy));
                result.Error = "Mail zapisany jako szkic, ale nie zaplanowano wysyłki – szczegóły w logu mostu";
                return;
            }

            result.State = KadryMailState.Scheduled;
            _logger.LogInformation("[MAILE KADR] Zaplanowano mail {Kind} (Id {Id})", result.Kind, messageId);
        }

        private static string Errors(IEnumerable errors)
        {
            List<string> list = (errors ?? Array.Empty<object>()).Cast<object>().Select(b => b?.ToString()).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
            return list.Count == 0 ? "brak szczegółów" : string.Join(" | ", list);
        }
    }
}
