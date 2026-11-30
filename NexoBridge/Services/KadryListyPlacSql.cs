using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using NexoBridge.Models;

namespace NexoBridge.Services
{
    /// <summary>Brak konfiguracji konta tylko do odczytu (DB_READ_*) - przed naliczaniem nie ruszamy wtedy niczego.</summary>
    public class KadryListyPlacConfigurationException : Exception
    {
        public KadryListyPlacConfigurationException(string message) : base(message) { }
    }

    /// <summary>
    /// Stan list płac i rachunków za miesiąc (ListyWynagrodzen + Wynagrodzenia + osoby) - WYŁĄCZNIE SELECT na koncie
    /// DB_READ_USER. Czytany przed naliczaniem (żeby wiedzieć, które listy powstały w tym przebiegu) i po nim.
    /// Bez PESEL-i i adresów: imię i nazwisko, numer listy, nazwa definicji, brutto, do wypłaty, zatwierdzona.
    /// Złączenia jak w KadryPodstawyZusSqlService (UmowyPracownicze.Pracownik_Id -> PracownicyGr -> Pracownicy -> Osoby).
    /// </summary>
    internal static class KadryListyPlacSql
    {
        private const int CommandTimeoutSeconds = 60;

        private const string ListsSql = @"
            SELECT l.Id, l.Numer_PelnaSygnatura, l.Tytul, l.Zatwierdzona, d.Nazwa,
                   SUM(CASE WHEN wy.Id IS NOT NULL THEN 1 ELSE 0 END) AS PayoutCount,
                   SUM(CASE WHEN w.Id IS NOT NULL AND wy.Id IS NULL THEN 1 ELSE 0 END) AS BillCount,
                   ISNULL(SUM(w.Brutto), 0) AS Gross, ISNULL(SUM(w.DoWyplaty), 0) AS NetPay
            FROM ModelDanychContainer.ListyWynagrodzen l
            LEFT JOIN ModelDanychContainer.DefinicjeListPlac d ON d.Id = l.Definicja_Id
            LEFT JOIN ModelDanychContainer.Wynagrodzenia w ON w.ListaWynagrodzen_Id = l.Id
            LEFT JOIN ModelDanychContainer.Wynagrodzenia_Wyplata wy ON wy.Id = w.Id
            WHERE l.Miesiac >= @start AND l.Miesiac < @end
            GROUP BY l.Id, l.Numer_PelnaSygnatura, l.Tytul, l.Zatwierdzona, d.Nazwa
            ORDER BY l.Id";

        private const string PeopleSql = @"
            SELECT w.ListaWynagrodzen_Id AS ListId, o.Nazwisko, o.Imie,
                   ISNULL(SUM(w.Brutto), 0) AS Gross, ISNULL(SUM(w.DoWyplaty), 0) AS NetPay
            FROM ModelDanychContainer.Wynagrodzenia w
            JOIN ModelDanychContainer.ListyWynagrodzen l ON l.Id = w.ListaWynagrodzen_Id
            JOIN ModelDanychContainer.UmowyPracownicze u ON u.Id = w.Umowa_Id
            JOIN ModelDanychContainer.PracownicyGr pg ON pg.Id = u.Pracownik_Id
            JOIN ModelDanychContainer.Pracownicy pr ON pr.Id = pg.Pracownik_Id
            JOIN ModelDanychContainer.Osoby o ON o.Id = pr.Osoba_Id
            WHERE l.Miesiac >= @start AND l.Miesiac < @end
            GROUP BY w.ListaWynagrodzen_Id, o.Nazwisko, o.Imie
            ORDER BY w.ListaWynagrodzen_Id, o.Nazwisko, o.Imie";

        public static List<KadryListyPlacList> ReadLists(string databaseName, int year, int month)
        {
            DateTime start = new DateTime(year, month, 1);
            DateTime end = start.AddMonths(1);

            using SqlConnection connection = GratyfikantReadOnlyAccess.OpenReadOnlyConnection(
                databaseName,
                "NexoBridge-ListyPlac",
                "list płac i rachunków",
                message => new KadryListyPlacConfigurationException(message));

            var lists = new List<KadryListyPlacList>();
            var byId = new Dictionary<int, KadryListyPlacList>();

            using (SqlCommand command = CreateCommand(connection, ListsSql, start, end))
            using (SqlDataReader reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var list = new KadryListyPlacList
                    {
                        Id = reader.GetInt32(0),
                        Number = reader.IsDBNull(1) ? null : reader.GetString(1),
                        Title = reader.IsDBNull(2) ? null : reader.GetString(2),
                        Approved = !reader.IsDBNull(3) && reader.GetBoolean(3),
                        Definition = reader.IsDBNull(4) ? null : reader.GetString(4),
                        PayoutCount = ToInt(reader.GetValue(5)),
                        BillCount = ToInt(reader.GetValue(6)),
                        Gross = ToDecimal(reader.GetValue(7)),
                        NetPay = ToDecimal(reader.GetValue(8)),
                    };
                    lists.Add(list);
                    byId[list.Id] = list;
                }
            }

            using (SqlCommand command = CreateCommand(connection, PeopleSql, start, end))
            using (SqlDataReader reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (!byId.TryGetValue(reader.GetInt32(0), out KadryListyPlacList list))
                    {
                        continue;
                    }

                    string lastName = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    string firstName = reader.IsDBNull(2) ? "" : reader.GetString(2);
                    list.People.Add(new KadryListyPlacPerson
                    {
                        Name = $"{lastName} {firstName}".Trim(),
                        Gross = ToDecimal(reader.GetValue(3)),
                        NetPay = ToDecimal(reader.GetValue(4)),
                    });
                }
            }

            return lists;
        }

        private static SqlCommand CreateCommand(SqlConnection connection, string sql, DateTime start, DateTime end)
        {
            var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            command.Parameters.Add("@start", SqlDbType.DateTime2).Value = start;
            command.Parameters.Add("@end", SqlDbType.DateTime2).Value = end;
            return command;
        }

        private static int ToInt(object value) => value == DBNull.Value ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);

        private static decimal ToDecimal(object value) => value == DBNull.Value ? 0m : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
    }
}
