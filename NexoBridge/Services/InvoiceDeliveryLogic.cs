using System;
using System.Collections.Generic;
using System.Linq;

namespace NexoBridge.Services
{
    /// <summary>
    /// Czyste reguły doręczenia faktury (bez Sfery) - testowane w NexoBridge.Tests.
    /// Wartości StatusKSeF (InsERT.Moria.Dokumenty.Logistyka): 0 DoWyslaniaNieWygenerowano, 1 DoWyslania,
    /// 2 WTrakcieWysylania, 3 Wyslano, 4 BladWysylki, 5 PrzyjetoWKsef, 6 PobranoUPO, 7 NumerNadanyRecznie,
    /// 8 NiezgodneZeSchematem.
    /// </summary>
    public static class InvoiceDeliveryLogic
    {
        public enum KrokKsef
        {
            /// <summary>Numer KSeF już jest - nic nie wysyłamy.</summary>
            Gotowe,
            /// <summary>Wygeneruj (jeśli trzeba) i przekaż do wysyłki.</summary>
            Wyslij,
            /// <summary>Przekazana wcześniej - tylko dopytaj o wynik.</summary>
            DopytajOWynik,
            /// <summary>Stan, którego automat nie naprawi (np. niezgodna ze schematem) - do człowieka.</summary>
            Blad,
        }

        private const byte DoWyslaniaNieWygenerowano = 0;
        private const byte DoWyslania = 1;
        private const byte WTrakcieWysylania = 2;
        private const byte Wyslano = 3;
        private const byte BladWysylki = 4;
        private const byte NiezgodneZeSchematem = 8;

        /// <summary>
        /// Co zrobić z fakturą w KSeF. <paramref name="eStatus"/> = status jej e-Faktury (null = e-Faktury jeszcze nie ma).
        /// "Błąd wysyłki" bez numeru ponawiamy - 09.12 (FS 1582) przekazanie padło przed kontaktem z KSeF i powtórka przeszła.
        /// </summary>
        public static KrokKsef UstalKrokKsef(byte? eStatus, string numerKsef)
        {
            if (!string.IsNullOrWhiteSpace(numerKsef))
            {
                return KrokKsef.Gotowe;
            }

            return eStatus switch
            {
                null or DoWyslaniaNieWygenerowano or DoWyslania or BladWysylki => KrokKsef.Wyslij,
                WTrakcieWysylania or Wyslano => KrokKsef.DopytajOWynik,
                NiezgodneZeSchematem => KrokKsef.Blad,
                _ => KrokKsef.Blad,
            };
        }

        /// <summary>
        /// Adresat maila z fakturą - jak w Subiekcie przy "Wyślij e-mail" (FS 1581/1582/1583): podstawowy e-mail klienta,
        /// a bez oznaczonego podstawowego - jedyny e-mail. Kilka bez podstawowego = null (nie zgadujemy).
        /// </summary>
        public static string WybierzAdresata(IEnumerable<(string Adres, bool Podstawowy)> emaile)
        {
            var lista = (emaile ?? Enumerable.Empty<(string Adres, bool Podstawowy)>())
                .Where(e => !string.IsNullOrWhiteSpace(e.Adres))
                .Select(e => (Adres: e.Adres.Trim(), e.Podstawowy))
                .ToList();
            string podstawowy = lista.FirstOrDefault(e => e.Podstawowy).Adres;
            if (!string.IsNullOrWhiteSpace(podstawowy))
            {
                return podstawowy;
            }

            var rozne = lista.Select(e => e.Adres).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return rozne.Count == 1 ? rozne[0] : null;
        }

        /// <summary>Nazwa pliku załącznika jak w Subiekcie: "FS 1583/2026" -> "FS 1583_2026".</summary>
        public static string NazwaPliku(string numerFaktury)
        {
            string nazwa = (numerFaktury ?? "faktura").Trim().Replace('/', '_');
            foreach (char znak in System.IO.Path.GetInvalidFileNameChars())
            {
                nazwa = nazwa.Replace(znak, '_');
            }

            return nazwa;
        }

        /// <summary>Treść jak w szablonie Subiekta "Wysyłka dokumentów" (podpis konta dokłada nexo).</summary>
        public static string TrescMaila(string numerFaktury)
        {
            return "<p>Szanowni Państwo!</p><p>W załączeniu przesyłamy dokument <b>"
                   + System.Net.WebUtility.HtmlEncode(numerFaktury) + "</b>.</p>";
        }
    }
}
