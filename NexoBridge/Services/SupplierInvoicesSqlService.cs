using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace NexoBridge.Services
{
    public sealed record OpenSupplierInvoice(int Id, string Supplier, string InvoiceNumber, DateOnly? InvoiceDate,
        DateOnly? DueDate, string RemainingAmount, string Currency, string PaymentForm, bool Card);

    public sealed record OpenSupplierInvoices(DateTimeOffset ReadAt, IReadOnlyList<OpenSupplierInvoice> Invoices, bool Truncated);

    public sealed class SupplierInvoicesSqlService
    {
        public const int MaxInvoices = 500;
        private const string AppName = "NexoBridge-SupplierInvoices";
        private const string ReadWhat = "otwartych faktur dostawców";

        // Typ 2 / Rodzaj 2 to zobowiązanie. Spłaty i korekty rozrachunków mają osobne rodzaje.
        // KwotaPozostala jest stanem rozrachunku w nexo, z uwzględnieniem częściowych rozliczeń.
        // Fakturę identyfikujemy po relacji z zakupem w Subiekcie albo fakturą VAT zakupu do księgowania
        // (rodzaj 22). Gdy pozycje księgowe wskazują różne faktury, powiązanie jest niejednoznaczne.
        public const string OpenInvoicesSql = """
            SELECT TOP (@limit) r.Id, supplier.NazwaSkrocona AS Supplier,
                   COALESCE(NULLIF(d.NumerZewnetrzny, N''), NULLIF(r.DokumentZrodlowy, N''), sourceInvoice.InvoiceNumber) AS InvoiceNumber,
                   r.DataDokumentuZrodlowego AS InvoiceDate, r.TerminPlatnosci AS DueDate,
                   r.KwotaPozostala AS RemainingAmount, w.Symbol AS Currency,
                   COALESCE(primaryForm.Nazwa, assignedForm.Nazwa, documentForms.PaymentForm) AS PaymentForm,
                   CONVERT(bit, CASE WHEN d.SumaPlatnosciKarta > 0 OR documentForms.Card = 1
                       OR primaryForm.TypPlatnosci_Id = 6 OR primaryForm.FormaPlatnosciEFaktury = 2
                       OR assignedForm.TypPlatnosci_Id = 6 OR assignedForm.FormaPlatnosciEFaktury = 2
                       THEN 1 ELSE 0 END) AS Card
            FROM ModelDanychContainer.Rozrachunki r
            JOIN ModelDanychContainer.PodtypyRozrachunkow subtype ON subtype.Id = r.Podtyp_Id
            LEFT JOIN ModelDanychContainer.Podmioty supplier ON supplier.Id = r.Podmiot_Id
            LEFT JOIN ModelDanychContainer.Waluty w ON w.Id = r.Waluta_Id
            LEFT JOIN ModelDanychContainer.PlatnosciDokumentow payment ON payment.Id = r.PlatnoscDokumentu_Id
            OUTER APPLY (
                SELECT MIN(src.Nr) AS Id, MIN(src.NumerDokumentu) AS InvoiceNumber
                FROM ModelDanychContainer.PozycjeDokumentowKsiegowych p
                JOIN ModelDanychContainer.GrupyPozycjiDokumentowKsiegowych g ON g.Id = p.Grupa_Id
                JOIN ModelDanychContainer.BazoweDokumentyKsiegowe b ON b.Id = g.DokumentKsiegowy_Id
                JOIN ModelDanychContainer.DokumentyDoKsiegowania src ON src.Nr = b.DokumentDoKsiegowania_Nr
                JOIN ModelDanychContainer.TypyDokumentowDoKsiegowania kind ON kind.Id = src.TypDokumentuDoKsiegowania_Id
                WHERE p.Rozrachunek_Id = r.Id AND kind.RodzajDokumentuDoKsiegowania = 22
                HAVING COUNT(DISTINCT src.Nr) = 1
            ) sourceInvoice
            OUTER APPLY (
                SELECT MIN(e.DokumentPowiazanyId) AS DocumentId
                FROM ModelDanychContainer.DokumentyElektroniczne e
                WHERE e.DokumentDoKsiegowania_Nr = sourceInvoice.Id
                HAVING COUNT(DISTINCT e.DokumentPowiazanyId) = 1
            ) electronic
            OUTER APPLY (
                SELECT MIN(h.Id) AS DocumentId
                FROM ModelDanychContainer.Dokumenty h
                WHERE h.DokumentHandlowy_DokumentDoKsiegowania_Nr = sourceInvoice.Id AND h.KlasaDokumentu = N'DokumentDZ'
                HAVING COUNT(*) = 1
            ) tradeInvoice
            LEFT JOIN ModelDanychContainer.Dokumenty d ON d.Id = COALESCE(r.Dokument_Id, payment.DokumentId, electronic.DocumentId, tradeInvoice.DocumentId)
                AND d.KlasaDokumentu = N'DokumentDZ'
            LEFT JOIN ModelDanychContainer.FormyPlatnosci primaryForm ON primaryForm.Id = d.FormaPlatnosciId
            LEFT JOIN ModelDanychContainer.FormyPlatnosci assignedForm ON assignedForm.Id = payment.FormaPlatnosci_Id AND payment.DokumentId = d.Id
            OUTER APPLY (
                SELECT CASE WHEN COUNT(DISTINCT fp.Id) = 1 THEN MIN(fp.Nazwa)
                            WHEN COUNT(DISTINCT fp.Id) > 1 THEN N'Kilka form płatności' END AS PaymentForm,
                       MAX(CASE WHEN fp.TypPlatnosci_Id = 6 OR fp.FormaPlatnosciEFaktury = 2 THEN 1 ELSE 0 END) AS Card
                FROM ModelDanychContainer.FormyPlatnosciDokumentu f
                JOIN ModelDanychContainer.FormyPlatnosci fp ON fp.Id = f.FormaPlatnosci_Id
                WHERE f.Dokument_Id = d.Id
            ) documentForms
            WHERE r.Typ = 2 AND subtype.Rodzaj = 2 AND subtype.KorektaRozrachunku = 0 AND r.KwotaPozostala > 0
              AND (sourceInvoice.Id IS NOT NULL OR d.Id IS NOT NULL)
            ORDER BY Card DESC, CASE WHEN r.TerminPlatnosci IS NULL THEN 1 ELSE 0 END, r.TerminPlatnosci, r.Id
            """;

        public async Task<OpenSupplierInvoices> ReadAsync(string databaseName, CancellationToken cancellationToken)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(20));
            var ct = budget.Token;
            GratyfikantReadOnlyAccess.GetCredentials(ConfigurationError, out string server, out string user, out string password);
            var masterString = GratyfikantReadOnlyAccess.BuildConnectionString(server, user, password, "master", AppName);
            await using var master = new SqlConnection(masterString);
            await master.OpenAsync(ct);
            await GratyfikantReadOnlyAccess.EnsureReadOnlyLoginAsync(master, user, ReadWhat, ConfigurationError, ct);
            string canonical = await GratyfikantReadOnlyAccess.ResolveDatabaseAsync(master, databaseName.Trim(), ct);
            if (canonical == null) return null;

            await using var db = await GratyfikantReadOnlyAccess.OpenReadOnlyConnectionAsync(canonical, AppName, ReadWhat, ConfigurationError, ct);
            await using var command = new SqlCommand(OpenInvoicesSql, db) { CommandTimeout = 12 };
            command.Parameters.Add("@limit", SqlDbType.Int).Value = MaxInvoices + 1;

            var invoices = new List<OpenSupplierInvoice>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (invoices.Count < MaxInvoices && await reader.ReadAsync(ct))
            {
                invoices.Add(new OpenSupplierInvoice(
                    reader.GetInt32(0), Text(reader, 1), Text(reader, 2), Date(reader, 3), Date(reader, 4),
                    reader.GetDecimal(5).ToString(CultureInfo.InvariantCulture), Text(reader, 6), Text(reader, 7), reader.GetBoolean(8)));
            }
            return new OpenSupplierInvoices(DateTimeOffset.UtcNow, invoices, await reader.ReadAsync(ct));
        }

        private static string Text(SqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal).Trim();

        private static DateOnly? Date(SqlDataReader reader, int ordinal) =>
            reader.IsDBNull(ordinal) ? null : DateOnly.FromDateTime(reader.GetDateTime(ordinal));

        private static Exception ConfigurationError(string message) => new KontrolaFinansowaConfigurationException(message);
    }
}
