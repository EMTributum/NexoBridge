using System;
using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace NexoBridge.Services
{
    /// <summary>Brak konfiguracji konta tylko do odczytu (DB_READ_*) - nic nie jest tworzone.</summary>
    public class KadryDeklaracjeConfigurationException : Exception
    {
        public KadryDeklaracjeConfigurationException(string message) : base(message) { }
    }

    /// <summary>Stan list wynagrodzeń za miesiąc potrzebny do kroku "Deklaracje ZUS i zaliczka PIT".</summary>
    internal sealed class KadryDeklaracjeListStats
    {
        public int ListsCount { get; set; }

        /// <summary>Listy z Zatwierdzona = 0.</summary>
        public int UnapprovedCount { get; set; }

        /// <summary>Liczba wypłat i rachunków (Wynagrodzenia) na listach z miesiąca.</summary>
        public int PaymentsCount { get; set; }

        /// <summary>SUM(Wynagrodzenia.ZaliczkaNaPodatek) z list za miesiąc.</summary>
        public decimal WithheldTax { get; set; }
    }

    /// <summary>WYŁĄCZNIE SELECT na koncie DB_READ_USER: ile list za miesiąc, ile niezatwierdzonych, ile wypłat i suma zaliczek.</summary>
    internal static class KadryDeklaracjeSql
    {
        private const int CommandTimeoutSeconds = 60;

        private const string ListsSql = @"
            SELECT COUNT(*) AS ListsCount,
                   ISNULL(SUM(CASE WHEN ISNULL(Zatwierdzona, 0) = 0 THEN 1 ELSE 0 END), 0) AS UnapprovedCount
            FROM ModelDanychContainer.ListyWynagrodzen
            WHERE Miesiac >= @start AND Miesiac < @end";

        private const string PaymentsSql = @"
            SELECT COUNT(w.Id) AS PaymentsCount, ISNULL(SUM(w.ZaliczkaNaPodatek), 0) AS WithheldTax
            FROM ModelDanychContainer.Wynagrodzenia w
            JOIN ModelDanychContainer.ListyWynagrodzen l ON l.Id = w.ListaWynagrodzen_Id
            WHERE l.Miesiac >= @start AND l.Miesiac < @end";

        public static KadryDeklaracjeListStats ReadStats(string databaseName, int year, int month)
        {
            DateTime start = new DateTime(year, month, 1);
            DateTime end = start.AddMonths(1);

            using SqlConnection connection = GratyfikantReadOnlyAccess.OpenReadOnlyConnection(
                databaseName,
                "NexoBridge-Deklaracje",
                "list płac i zaliczek",
                message => new KadryDeklaracjeConfigurationException(message));

            var stats = new KadryDeklaracjeListStats();

            using (SqlCommand command = CreateCommand(connection, ListsSql, start, end))
            using (SqlDataReader reader = command.ExecuteReader())
            {
                if (reader.Read())
                {
                    stats.ListsCount = ToInt(reader.GetValue(0));
                    stats.UnapprovedCount = ToInt(reader.GetValue(1));
                }
            }

            using (SqlCommand command = CreateCommand(connection, PaymentsSql, start, end))
            using (SqlDataReader reader = command.ExecuteReader())
            {
                if (reader.Read())
                {
                    stats.PaymentsCount = ToInt(reader.GetValue(0));
                    stats.WithheldTax = reader.IsDBNull(1) ? 0m : Convert.ToDecimal(reader.GetValue(1), CultureInfo.InvariantCulture);
                }
            }

            return stats;
        }

        private static SqlCommand CreateCommand(SqlConnection connection, string sql, DateTime start, DateTime end)
        {
            var command = new SqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
            command.Parameters.Add("@start", SqlDbType.DateTime2).Value = start;
            command.Parameters.Add("@end", SqlDbType.DateTime2).Value = end;
            return command;
        }

        private static int ToInt(object value) => value == DBNull.Value ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }
}
