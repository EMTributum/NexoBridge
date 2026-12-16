using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InsERT.Moria.Dokumenty.Logistyka;
using InsERT.Moria.KlientPoczty;
using InsERT.Moria.ModelDanych;
using InsERT.Moria.Sfera;
using InsERT.Moria.Wydruki;
using InsERT.Moria.Wydruki.Enums;
using Microsoft.Extensions.Logging;
using NexoBridge.Models;
using static NexoBridge.Services.SferaReflectionHelpers;

namespace NexoBridge.Services
{
    /// <summary>
    /// Doręczenie faktur automatu rozliczeń: KSeF (WygenerujEFakture -> PrzekazDoWysylki -> CzyPrzetwarzanieZakonczone)
    /// i mail z PDF jak "Drukuj -> Wyślij e-mail" w Subiekcie. Przeniesione 1:1 z prototypów NexoBridgeKonsola
    /// (Program.KsefWysylka.cs, Program.FakturaMail.cs), sprawdzonych na FS 1582/2026 i FS 1583/2026 (09.12.2026).
    ///
    /// Mail: Sfera nie wysyła wiadomości sama (WyslijWiadomosc nic nie robi, DW/UDW odrzuca: "wymagane uruchomienie
    /// pełnego klienta poczty"). Zapisujemy szkic i planujemy wysyłkę "teraz" z "zezwól na wysłanie przez innego
    /// użytkownika" - wysyła ją otwarty Subiekt osoby z dostępem do konta pocztowego (ok. minuty w godzinach pracy).
    ///
    /// Wołać na wątku STA w procesie potomnym (Program.RunInvoiceDeliveryWorker, patrz InvoiceDeliveryProcess.cs) - wydruk
    /// PDF (Stimulsoft/WPF) sprawdzony był w Konsoli [STAThread], a koordynator KSeF w nexo działa tylko w pierwszej sesji procesu.
    ///
    /// Każda operacja jest bezpieczna do powtórzenia: faktury z numerem KSeF nie wysyłamy drugi raz, a gdy przy fakturze
    /// jest już mail (szkic, zaplanowany, wysłany), nowego nie tworzymy.
    /// </summary>
    public class InvoiceDeliveryService
    {
        private static readonly TimeSpan CzasOczekiwaniaNaKsef = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan OdstepOdpytywaniaKsef = TimeSpan.FromSeconds(5);

        private readonly Uchwyt _sfera;
        private readonly ILogger<InvoiceDeliveryService> _logger;

        public InvoiceDeliveryService(Uchwyt sfera, ILogger<InvoiceDeliveryService> logger)
        {
            _sfera = sfera;
            _logger = logger;
        }

        public InvoiceDeliveryReport Dorecz(InvoiceDeliveryJob job, Action<int, string> raportujPostep, CancellationToken token)
        {
            var report = new InvoiceDeliveryReport { JobId = job.JobId };
            List<int> ids = (job.InvoiceIds ?? new List<int>()).Distinct().ToList();
            string katalogPdf = Path.Combine(Path.GetTempPath(), "NexoBridge-faktury", job.JobId ?? Guid.NewGuid().ToString("N"));

            try
            {
                for (int i = 0; i < ids.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    raportujPostep(5 + 90 * i / Math.Max(ids.Count, 1), $"Faktura {i + 1}/{ids.Count} (Id {ids[i]})...");
                    report.Items.Add(DoreczJedna(job, ids[i], katalogPdf, token));
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(katalogPdf))
                    {
                        Directory.Delete(katalogPdf, true);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[DORĘCZENIE] Nie udało się usunąć katalogu PDF {Katalog}", katalogPdf);
                }
            }

            int wKsef = report.Items.Count(x => x.KsefStatus == "accepted");
            int maile = report.Items.Count(x => x.EmailStatus is "scheduled" or "sent");
            report.Message = $"Faktur: {report.Items.Count}, w KSeF: {wKsef}, mail zaplanowany/wysłany: {maile}.";
            raportujPostep(100, report.Message);
            return report;
        }

        private InvoiceDeliveryItem DoreczJedna(InvoiceDeliveryJob job, int invoiceId, string katalogPdf, CancellationToken token)
        {
            var item = new InvoiceDeliveryItem { InvoiceId = invoiceId };
            IDokumentySprzedazy dokumenty = GetRequiredService<IDokumentySprzedazy>(_sfera, DateTime.Today);
            DokumentDS faktura = WczytajFakture(dokumenty, invoiceId);
            if (faktura == null)
            {
                item.KsefStatus = "failed";
                item.KsefMessage = $"Nie znaleziono w Subiekcie dokumentu o Id {invoiceId}.";
                item.EmailStatus = "skipped";
                return item;
            }

            item.InvoiceNumber = faktura.NumerWewnetrzny?.PelnaSygnatura;
            if (!string.Equals(faktura.Symbol, "FS", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(faktura.Wystawil?.Trim(), job.RequiredIssuer, StringComparison.OrdinalIgnoreCase))
            {
                item.KsefStatus = "failed";
                item.KsefMessage = $"Dokument {item.InvoiceNumber} nie jest fakturą FS wystawioną przez {job.RequiredIssuer} - nie wysyłam.";
                item.EmailStatus = "skipped";
                return item;
            }

            try
            {
                Ksef(job, dokumenty, faktura, item, token);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[DORĘCZENIE KSeF] Faktura {Numer} (Id {Id})", item.InvoiceNumber, invoiceId);
                item.KsefStatus = "failed";
                item.KsefMessage = "Błąd wysyłki do KSeF: " + ex.GetBaseException().Message;
            }

            try
            {
                Mail(job, dokumenty, invoiceId, item, katalogPdf);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[DORĘCZENIE MAIL] Faktura {Numer} (Id {Id})", item.InvoiceNumber, invoiceId);
                item.EmailStatus = "failed";
                item.EmailMessage = "Błąd przygotowania maila: " + ex.GetBaseException().Message;
            }

            return item;
        }

        private static DokumentDS WczytajFakture(IDokumentySprzedazy dokumenty, int invoiceId)
        {
            return dokumenty.Dane.Wszystkie(new[] { "DokumentyElektroniczne" })
                .Where(d => d.Id == invoiceId)
                .ToList()
                .FirstOrDefault();
        }

        private static DokumentElektroniczny OstatniaEFaktura(DokumentDS faktura)
        {
            return (faktura.DokumentyElektroniczne ?? new List<DokumentElektroniczny>())
                .OrderByDescending(e => e.Id)
                .FirstOrDefault();
        }

        // ---------------------------------------------------------------- KSeF

        private void Ksef(InvoiceDeliveryJob job, IDokumentySprzedazy dokumenty, DokumentDS faktura, InvoiceDeliveryItem item, CancellationToken token)
        {
            DokumentElektroniczny eFaktura = OstatniaEFaktura(faktura);
            string numer = (faktura.DokumentyElektroniczne ?? new List<DokumentElektroniczny>())
                .Select(e => e.NumerKSeF).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
            InvoiceDeliveryLogic.KrokKsef krok = InvoiceDeliveryLogic.UstalKrokKsef(eFaktura?.EStatus, numer);

            if (krok == InvoiceDeliveryLogic.KrokKsef.Gotowe)
            {
                UstawPrzyjeta(item, numer, eFaktura?.DataDostarczeniaDoKsef ?? eFaktura?.DataWysylki);
                return;
            }

            if (!job.SendKsef)
            {
                item.KsefStatus = "not_sent";
                item.KsefMessage = eFaktura == null ? "Nie wysłano do KSeF." : $"Stan e-Faktury: {NazwaStatusu(eFaktura.EStatus)}.";
                return;
            }

            if (krok == InvoiceDeliveryLogic.KrokKsef.Blad)
            {
                item.KsefStatus = "failed";
                item.KsefMessage = $"e-Faktura w stanie {NazwaStatusu(eFaktura?.EStatus)} - wymaga sprawdzenia w Subiekcie.";
                return;
            }

            if (faktura.FormaFaktury != (byte)FormaFaktury.KSEF)
            {
                item.KsefStatus = "failed";
                item.KsefMessage = $"Forma faktury to {faktura.FormaFaktury}, nie KSeF - nie wysyłam.";
                return;
            }

            using IDokumentSprzedazy bo = dokumenty.Znajdz(d => d.Id == faktura.Id);
            if (bo == null)
            {
                item.KsefStatus = "failed";
                item.KsefMessage = "Nie udało się otworzyć faktury w Subiekcie.";
                return;
            }

            IDokumentGenerujacyEFakture ksef = bo.ObslugaKSeF;
            if (krok == InvoiceDeliveryLogic.KrokKsef.Wyslij)
            {
                if (ksef.WygenerowanaEFaktura == null)
                {
                    IWynikGenerowaniaEFaktury wynik = ksef.WygenerujEFakture(new ParametryGenerowaniaEFaktury { Wyslij = false });
                    if (wynik == null || !wynik.Sukces)
                    {
                        item.KsefStatus = "failed";
                        item.KsefMessage = "Nie wygenerowano e-Faktury: " + Bledy(wynik?.Bledy);
                        return;
                    }
                }

                IWynikPrzekazywaniaDokumentuDoWysylki przekazanie = ksef.PrzekazDoWysylki();
                if (przekazanie == null || !przekazanie.Sukces)
                {
                    item.KsefStatus = "failed";
                    item.KsefMessage = "Nie przekazano do KSeF: " + Bledy(przekazanie?.Bledy);
                    return;
                }

                _logger.LogInformation("[DORĘCZENIE KSeF] Przekazano do wysyłki {Numer}", item.InvoiceNumber);
            }

            DateTime koniec = DateTime.Now + CzasOczekiwaniaNaKsef;
            while (true)
            {
                IWynikSprawdzaniaStatusuWysylki status = ksef.CzyPrzetwarzanieZakonczone();
                if (status != null && status.PrzetwarzanieZakonczone)
                {
                    if (status.Sukces && !string.IsNullOrWhiteSpace(status.NumerKsef))
                    {
                        DokumentElektroniczny poWysylce = OstatniaEFaktura(WczytajFakture(dokumenty, faktura.Id) ?? faktura);
                        UstawPrzyjeta(item, status.NumerKsef, poWysylce?.DataDostarczeniaDoKsef ?? DateTime.Now);
                        return;
                    }

                    item.KsefStatus = "failed";
                    item.KsefMessage = "KSeF nie przyjął faktury: " + Bledy(status.Bledy);
                    return;
                }

                if (DateTime.Now >= koniec)
                {
                    item.KsefStatus = "sent";
                    item.KsefMessage = "Przekazano do KSeF, czeka na numer - sprawdzimy ponownie.";
                    return;
                }

                token.WaitHandle.WaitOne(OdstepOdpytywaniaKsef);
            }
        }

        private static void UstawPrzyjeta(InvoiceDeliveryItem item, string numer, DateTime? kiedy)
        {
            item.KsefStatus = "accepted";
            item.KsefNumber = numer;
            item.KsefAcceptedAt = kiedy;
            item.KsefMessage = null;
        }

        private static string NazwaStatusu(byte? status)
        {
            if (!status.HasValue)
            {
                return "brak e-Faktury";
            }

            object wartosc = Enum.ToObject(typeof(StatusKSeF), status.Value);
            return Enum.IsDefined(typeof(StatusKSeF), wartosc) ? wartosc.ToString() : status.Value.ToString();
        }

        // ---------------------------------------------------------------- mail

        private void Mail(InvoiceDeliveryJob job, IDokumentySprzedazy dokumenty, int invoiceId, InvoiceDeliveryItem item, string katalogPdf)
        {
            IWiadomosciPocztowe wiadomosci = GetRequiredService<IWiadomosciPocztowe>(_sfera, DateTime.Today);
            IKopieWiadomosciPocztowych kopie = GetRequiredService<IKopieWiadomosciPocztowych>(_sfera, DateTime.Today);
            IFolderyPocztowe foldery = GetRequiredService<IFolderyPocztowe>(_sfera, DateTime.Today);

            List<KopiaWiadomosciPocztowej> istniejace = kopie.Dane.Wszystkie(new[] { "Wiadomosc", "Wiadomosc.Adresaci" })
                .Where(k => k.Wiadomosc.DokumentId == invoiceId)
                .ToList();
            if (istniejace.Count > 0)
            {
                StanIstniejacegoMaila(job, kopie, foldery, istniejace, item);
                return;
            }

            if (!job.SendEmail)
            {
                item.EmailStatus = "not_sent";
                return;
            }

            if (item.KsefStatus != "accepted")
            {
                item.EmailStatus = "skipped";
                item.EmailMessage = "Mail dopiero po nadaniu numeru KSeF.";
                return;
            }

            DokumentDS faktura = WczytajFakture(dokumenty, invoiceId);
            List<Kontakt> emaile = (faktura?.Podmiot?.Kontakty ?? new List<Kontakt>())
                .Where(k => string.Equals(k.Rodzaj?.Nazwa, "e-mail", StringComparison.OrdinalIgnoreCase))
                .ToList();
            string adresat = InvoiceDeliveryLogic.WybierzAdresata(emaile.Select(k => (k.Wartosc, k.Podstawowy)));
            if (adresat == null)
            {
                item.EmailStatus = "no_recipient";
                item.EmailMessage = emaile.Count == 0
                    ? "Klient nie ma adresu e-mail w Subiekcie."
                    : "Klient ma kilka adresów e-mail i żaden nie jest podstawowy - nie zgaduję.";
                return;
            }

            IKontaPocztowe konta = GetRequiredService<IKontaPocztowe>(_sfera, DateTime.Today);
            KontoPocztowe konto = konta.Dane.Wszystkie(new[] { "Podpisy" })
                .Where(k => k.Adres == job.MailAccountAddress)
                .ToList()
                .FirstOrDefault();
            if (konto == null)
            {
                item.EmailStatus = "failed";
                item.EmailMessage = $"Brak konta pocztowego {job.MailAccountAddress} w nexo.";
                return;
            }

            string pdf = EksportujPdf(faktura, item.InvoiceNumber, katalogPdf);
            int idWiadomosci;
            using (IKopiaWiadomosciPocztowej kopia = wiadomosci.UtworzNowaWiadomosc(konto))
            {
                // null = zalogowany operator nie ma dostępu do konta pocztowego (09.12: robot nie miał dostępu do "Biuro").
                IWiadomoscPocztowa wiadomosc = kopia?.Wiadomosc;
                if (wiadomosc == null)
                {
                    item.EmailStatus = "failed";
                    item.EmailMessage = $"Konto robota nie ma w Subiekcie dostępu do konta pocztowego {job.MailAccountAddress}.";
                    return;
                }

                WiadomoscPocztowa dane = wiadomosc.Dane;
                dane.Temat = item.InvoiceNumber;
                dane.Dokument = faktura;
                dane.Klient = faktura.Podmiot;
                dane.WysylkaDokumentu = true;
                dane.Adresaci.Add(new AdresatWiadomosciPocztowej { Adres = adresat, Rodzaj = (byte)RodzajAdresata.Do });
                wiadomosc.UstawTresc(InvoiceDeliveryLogic.TrescMaila(item.InvoiceNumber), true);
                PodpisWiadomosci podpis = (konto.Podpisy ?? new List<PodpisWiadomosci>())
                    .OrderByDescending(p => p.DopisujDoNowejWiadomosci).FirstOrDefault();
                if (podpis != null)
                {
                    wiadomosc.WstawPodpis(podpis, true);
                }

                wiadomosc.DodajZalacznik(File.ReadAllBytes(pdf), Path.GetFileName(pdf));
                if (!kopia.Zapisz())
                {
                    item.EmailStatus = "failed";
                    item.EmailMessage = "nexo nie zapisało maila: " + Bledy(kopia.Bledy) + " " + Bledy(wiadomosc.Bledy);
                    return;
                }

                idWiadomosci = dane.Id;
            }

            item.EmailTo = adresat;
            KopiaWiadomosciPocztowej szkic = kopie.Dane.Wszystkie(new[] { "Wiadomosc" })
                .Where(k => k.WiadomoscId == idWiadomosci).ToList().FirstOrDefault();
            Zaplanuj(kopie, szkic, item);
        }

        /// <summary>Przy fakturze jest już mail - raportujemy jego stan; szkic (np. po przerwanej próbie) planujemy.</summary>
        private void StanIstniejacegoMaila(InvoiceDeliveryJob job, IKopieWiadomosciPocztowych kopie, IFolderyPocztowe foldery,
            List<KopiaWiadomosciPocztowej> istniejace, InvoiceDeliveryItem item)
        {
            KopiaWiadomosciPocztowej pierwsza = istniejace[0];
            Guid kontoId = pierwsza.Wiadomosc.KontoId;
            int? wyslane = foldery.Dane.Wyslane(kontoId)?.Id;
            int? zaplanowane = foldery.Dane.Zaplanowane(kontoId)?.Id;
            int? szkice = foldery.Dane.Szkice(kontoId)?.Id;

            item.EmailTo = string.Join(", ", (pierwsza.Wiadomosc.Adresaci ?? new List<AdresatWiadomosciPocztowej>())
                .Where(a => a.Rodzaj == (byte)RodzajAdresata.Do).Select(a => a.Adres));

            KopiaWiadomosciPocztowej wyslana = istniejace.FirstOrDefault(k => k.FolderId == wyslane);
            if (wyslana != null)
            {
                item.EmailStatus = "sent";
                item.EmailSentAt = wyslana.Wiadomosc.DataWyslania;
                return;
            }

            KopiaWiadomosciPocztowej zaplanowana = istniejace.FirstOrDefault(k => k.FolderId == zaplanowane);
            if (zaplanowana != null)
            {
                item.EmailStatus = "scheduled";
                item.EmailScheduledAt = zaplanowana.Wiadomosc.DataWyslania;
                item.EmailMessage = "Czeka na wysłanie przez otwarty Subiekt osoby z dostępem do konta pocztowego.";
                return;
            }

            KopiaWiadomosciPocztowej szkic = istniejace.FirstOrDefault(k => k.FolderId == szkice);
            if (szkic != null && job.SendEmail && item.KsefStatus == "accepted")
            {
                Zaplanuj(kopie, szkic, item);
                return;
            }

            item.EmailStatus = szkic != null ? "draft" : "failed";
            item.EmailMessage = szkic != null
                ? "Mail jest szkicem w Subiekcie."
                : "Mail do faktury jest w innym folderze niż Szkice/Zaplanowane/Wysłane - sprawdź w Subiekcie.";
        }

        private void Zaplanuj(IKopieWiadomosciPocztowych kopie, KopiaWiadomosciPocztowej szkic, InvoiceDeliveryItem item)
        {
            if (szkic == null)
            {
                item.EmailStatus = "failed";
                item.EmailMessage = "Nie odnaleziono zapisanego szkicu maila.";
                return;
            }

            using IKopiaWiadomosciPocztowej bo = kopie.Znajdz(szkic);
            // DW/UDW blokują zaplanowaną wysyłkę ("wymagane uruchomienie pełnego klienta poczty") - automat ich nie dodaje,
            // ale szkic mógł poprawić człowiek.
            foreach (AdresatWiadomosciPocztowej kopiaAdresata in bo.Wiadomosc.Dane.Adresaci
                         .Where(a => a.Rodzaj == (byte)RodzajAdresata.Kopia || a.Rodzaj == (byte)RodzajAdresata.UkrytaKopia).ToList())
            {
                bo.Wiadomosc.Dane.Adresaci.Remove(kopiaAdresata);
            }

            DateTime teraz = DateTime.Now;
            bo.ZaplanujWyslanieWiadomosci(teraz, true);
            if (!bo.Zapisz())
            {
                item.EmailStatus = "failed";
                item.EmailMessage = "Nie zaplanowano wysyłki maila: " + Bledy(bo.Bledy);
                return;
            }

            item.EmailStatus = "scheduled";
            item.EmailScheduledAt = teraz;
            item.EmailMessage = "Czeka na wysłanie przez otwarty Subiekt osoby z dostępem do konta pocztowego.";
            _logger.LogInformation("[DORĘCZENIE MAIL] Zaplanowano mail z {Numer}", item.InvoiceNumber);
        }

        /// <summary>PDF wzorcem faktury (FakturaSprzedazy = "FS standard(nowy)" w biurze: numer KSeF, logo), jak w Subiekcie.</summary>
        private string EksportujPdf(DokumentDS faktura, string numer, string katalog)
        {
            Directory.CreateDirectory(katalog);
            string nazwa = InvoiceDeliveryLogic.NazwaPliku(numer);
            foreach (string stary in Directory.GetFiles(katalog, nazwa + ".*"))
            {
                File.Delete(stary);
            }

            using IWydruk wydruk = GetRequiredService<IWydruki>(_sfera, DateTime.Today).Utworz(TypWzorcaWydruku.FakturaSprzedazy);
            wydruk.ObiektDoWydruku = faktura;
            var parametry = wydruk.ParametryDrukowania;
            string format = ((IEnumerable)parametry.DostepneFormatyEksportu ?? Array.Empty<object>()).Cast<object>()
                .Select(f => f?.ToString())
                .FirstOrDefault(f => f != null && f.IndexOf("pdf", StringComparison.OrdinalIgnoreCase) >= 0) ?? "pdf";
            parametry.FormatEksportu = format;
            parametry.SciezkaEksportu = katalog;
            parametry.NazwaDokumentuUzytkownika = nazwa;
            parametry.ZastapPliki = true;
            wydruk.Eksport();

            string plik = Directory.GetFiles(katalog, nazwa + "*.pdf").FirstOrDefault();
            if (plik == null)
            {
                throw new InvalidOperationException("Nie powstał PDF faktury: " + Bledy(wydruk.PobierzListeBledow()));
            }

            return plik;
        }

        private static string Bledy(IEnumerable bledy)
        {
            List<string> lista = (bledy ?? Array.Empty<object>()).Cast<object>()
                .Select(b => b?.ToString()).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
            return lista.Count == 0 ? "brak szczegółów" : string.Join(" | ", lista);
        }
    }
}
