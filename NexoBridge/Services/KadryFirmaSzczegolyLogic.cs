using NexoBridge.Models;
using System.Collections.Generic;
using System.Linq;

namespace NexoBridge.Services
{
    /// <summary>Wiersz listy wynagrodzeń z SQL (sumy kwot z Wynagrodzenia) - wejście do składania sekcji "lists".</summary>
    public class KadryFirmaListRow
    {
        public string Number { get; set; }
        public string Title { get; set; }
        public bool IsBills { get; set; }
        public bool Approved { get; set; }
        public int PayoutCount { get; set; }
        public int BillCount { get; set; }
        public decimal Gross { get; set; }
        public decimal Net { get; set; }
        public decimal ToPay { get; set; }
        public decimal Pit { get; set; }
        public decimal PpkEmployer { get; set; }
        public decimal PpkEmployee { get; set; }
        public decimal ZusEmployee { get; set; }
        public decimal ZusEmployer { get; set; }
        public decimal Funds { get; set; }
        public decimal Health { get; set; }
        public decimal EmployerCost { get; set; }
    }

    /// <summary>Wiersz zestawienia PIT-4 z SQL (Deklaracje).</summary>
    public class KadryFirmaPit4Row
    {
        public int Id { get; set; }
        public bool Draft { get; set; }
        public bool Correction { get; set; }
        public decimal? Amount { get; set; }
    }

    /// <summary>
    /// Czysta logika odczytu szczegółów firmy (bez SQL): mapowanie rodzaju umowy i składanie sekcji odpowiedzi.
    /// Słownik TypyUmowPracowniczychGr (Id stałe we wszystkich bazach): 1 = umowa o pracę, 2/5 = zlecenie,
    /// 3/6 = dzieło, 4/7 = kontrakt (inne), >= 100000 = typy użytkownika (RodzajPrzychodu = 15 -> zlecenie, inaczej inne).
    /// </summary>
    public static class KadryFirmaSzczegolyLogic
    {
        public const string Employment = "employment";
        public const string Mandate = "mandate";
        public const string Work = "work";
        public const string Other = "other";

        public const int MandateIncomeKind = 15;
        public const int UserTypeFrom = 100000;

        /// <param name="contractType">UmowyPracownicze.Typ (1 = umowa o pracę).</param>
        /// <param name="typeGroupId">TypyUmowPracowniczychGr.Id (null, gdy brak typu).</param>
        /// <param name="incomeKind">TypyUmowPracowniczychGr.RodzajPrzychodu (może być null).</param>
        public static string MapContractCategory(int contractType, int? typeGroupId, int? incomeKind)
        {
            if (contractType == 1) return Employment;
            if (typeGroupId == 2 || typeGroupId == 5) return Mandate;
            if (typeGroupId >= UserTypeFrom && incomeKind == MandateIncomeKind) return Mandate;
            if (typeGroupId == 3 || typeGroupId == 6) return Work;
            return Other;
        }

        /// <summary>Osoby liczone osobno w każdej kategorii (distinct), razem - różne osoby łącznie.</summary>
        public static KadryFirmaContractsSection BuildContracts(IEnumerable<(int PersonId, string Category)> rows, int totalPersons)
        {
            var list = rows.ToList();
            int Count(string category) => list.Where(r => r.Category == category).Select(r => r.PersonId).Distinct().Count();
            return new KadryFirmaContractsSection
            {
                Employment = Count(Employment),
                Mandate = Count(Mandate),
                Work = Count(Work),
                Other = Count(Other),
                TotalPersons = totalPersons,
            };
        }

        public static KadryFirmaListsSection BuildLists(IEnumerable<KadryFirmaListRow> rows)
        {
            var list = rows.ToList();
            return new KadryFirmaListsSection
            {
                ListCount = list.Count,
                UnapprovedCount = list.Count(r => !r.Approved),
                PayoutCount = list.Sum(r => r.PayoutCount),
                BillCount = list.Sum(r => r.BillCount),
                Gross = list.Sum(r => r.Gross),
                Net = list.Sum(r => r.Net),
                ToPay = list.Sum(r => r.ToPay),
                Pit = list.Sum(r => r.Pit),
                PpkEmployer = list.Sum(r => r.PpkEmployer),
                PpkEmployee = list.Sum(r => r.PpkEmployee),
                ZusEmployee = list.Sum(r => r.ZusEmployee),
                ZusEmployer = list.Sum(r => r.ZusEmployer),
                Funds = list.Sum(r => r.Funds),
                Health = list.Sum(r => r.Health),
                EmployerCost = list.Sum(r => r.EmployerCost),
                Items = list.Select(r => new KadryFirmaListItem
                {
                    Number = r.Number,
                    Title = r.Title,
                    Kind = r.IsBills ? "bills" : "payroll",
                    Approved = r.Approved,
                    PayoutCount = r.PayoutCount,
                    BillCount = r.BillCount,
                    Gross = r.Gross,
                    ToPay = r.ToPay,
                }).ToList(),
            };
        }

        /// <summary>Najnowsza (największe Id) nierobocza deklaracja; wersje robocze (draft=true) tylko gdy nie ma żadnej nieroboczej.</summary>
        public static KadryFirmaPit4 ChoosePit4(IEnumerable<KadryFirmaPit4Row> rows)
        {
            var list = rows.ToList();
            if (list.Count == 0)
            {
                return new KadryFirmaPit4 { Exists = false, Amount = null, Draft = false, Correction = false };
            }

            var final = list.Where(r => !r.Draft).OrderByDescending(r => r.Id).FirstOrDefault();
            var chosen = final ?? list.OrderByDescending(r => r.Id).First();
            return new KadryFirmaPit4 { Exists = true, Amount = chosen.Amount, Draft = final == null, Correction = chosen.Correction };
        }
    }
}
