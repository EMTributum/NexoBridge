using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading;
using DotNetEnv;
using InsERT.Moria.OperacjeZewnetrzne;
using InsERT.Mox.Product;
using NexoBridge.API;
using NexoBridge.Infrastructure;
using NexoBridge.Models;
using NexoBridge.Services;
using NexoBridge.Workers;
using NexoBridge.Hubs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;

namespace NexoBridge
{
    public class Program
    {
        private const long DefaultMaxRequestBodySizeMb = 30;
        private const string MaxRequestBodySizeEnvName = "NEXO_BRIDGE_MAX_REQUEST_BODY_MB";
        private const string LogLevelEnvName = "NEXO_LOG_LEVEL";
        private const string BuildMarker = "VAT_STATUS_AUDIT_2026_08_13_1225";

        /// <summary>Znaczniki otaczające JSON zwracany przez "--payroll-client-worker". Sfera nigdy
        /// nie była projektowana do pracy bez konsoli/UI - w praktyce coś wewnątrz jej własnego,
        /// zamkniętego kodu potrafi dopisać do stdout dodatkowy tekst (obserwowane na produkcji:
        /// JSON zwracany przez proces potomny nie parsował się, bo poprzedzał go jakiś obcy fragment).
        /// Zamiast zakładać "cały stdout to czysty JSON", rodzic wycina TYLKO fragment między tymi
        /// znacznikami - odporne na cokolwiek innego, co SDK dorzuci do stdout.</summary>
        internal const string PayrollWorkerResultStartMarker = "###PAYROLL_WORKER_RESULT_START###";
        internal const string PayrollWorkerResultEndMarker = "###PAYROLL_WORKER_RESULT_END###";

        /// <summary>Te same znaczniki, ten sam powód (patrz komentarz nad Payroll*Marker powyżej),
        /// współdzielone przez oba tryby procesu potomnego backfillu (enumeracja i zapis komentarzy) -
        /// nigdy nie działają w tym samym procesie naraz, więc jedna para wystarcza.</summary>
        internal const string BackfillWorkerResultStartMarker = "###BACKFILL_WORKER_RESULT_START###";
        internal const string BackfillWorkerResultEndMarker = "###BACKFILL_WORKER_RESULT_END###";

        /// <summary>Prefiks linii z wynikiem pojedynczego wiersza w "--backfill-write-comments-worker"
        /// (patrz BackfillService.OdtworzZWynikowWierszy).</summary>
        internal const string BackfillWorkerRowMarker = "###BACKFILL_ROW###";

        public static void Main(string[] args)
        {
            // Tryb procesu potomnego dla POJEDYNCZEGO klienta w Payroll Counts - patrz
            // RunPayrollClientWorker i uzasadnienie w PayrollCountsService.PoliczDlaKlientaWProcesie.
            // Musi być SAMOTNĄ, pierwszą gałęzią w Main - żadnego Seriloga na konsolę (zaśmieciłby
            // stdout, na którym oczekujemy WYŁĄCZNIE jednej linii JSON), żadnego Kestrela/SignalR.
            //
            // UWAGA: LoadEnvironment()/RegisterNexoRuntimeResolvers() MUSZĄ się wykonać TUTAJ, w Main,
            // PRZED wywołaniem RunPayrollClientWorker() - a nie jako pierwsze linie WEWNĄTRZ tamtej
            // metody. RunPayrollClientWorker odwołuje się do typów z assembly InsERT.Moria.* (SferaEngine,
            // IFabrykaLicznikowObiektow...), więc .NET JIT-uje CAŁE jej ciało (czyli już próbuje
            // rozwiązać te referencje) w momencie WEJŚCIA do metody - zanim wykona się choćby pierwsza
            // linia jej kodu. Gdyby rejestracja resolverów była pierwszą linią WEWNĄTRZ tej metody,
            // byłoby za późno: JIT rzuca FileNotFoundException, bo próbuje znaleźć np.
            // "InsERT.Moria.API" zanim resolver, który wie jak je znaleźć w folderze NexoDLLs, w ogóle
            // zdążył się zarejestrować. Potwierdzone empirycznie przy pierwszym teście tego trybu.
            if (args.Length > 0 && string.Equals(args[0], "--payroll-client-worker", StringComparison.Ordinal))
            {
                LoadEnvironment();
                RegisterNexoRuntimeResolvers();
                Environment.Exit(RunPayrollClientWorker());
                return;
            }

            // Tryb procesu potomnego dla POJEDYNCZEGO klienta w Raw Payroll Counts - patrz
            // RunRawPayrollClientWorker i uzasadnienie w RawPayrollCountsService.PoliczDlaKlientaWProcesie.
            // Ten sam powód, dla którego to MUSI być osobna, wczesna gałąź w Main (patrz komentarz nad
            // gałęzią --payroll-client-worker powyżej - JIT rozwiązuje referencje InsERT.Moria.* przy
            // wejściu do metody, więc LoadEnvironment/RegisterNexoRuntimeResolvers muszą wykonać się PRZED
            // wywołaniem RunRawPayrollClientWorker(), nie jako pierwsze linie w jej wnętrzu).
            if (args.Length > 0 && string.Equals(args[0], "--raw-payroll-client-worker", StringComparison.Ordinal))
            {
                LoadEnvironment();
                RegisterNexoRuntimeResolvers();
                Environment.Exit(RunRawPayrollClientWorker());
                return;
            }

            // Tryb procesu potomnego dla POJEDYNCZEGO klienta w odczycie ZUS-u właściciela - patrz
            // ZusOwnerContributionService.PoliczDlaKlientaWProcesie. Ten sam powód wczesnej, samotnej
            // gałęzi w Main co --payroll-client-worker/--raw-payroll-client-worker powyżej.
            if (args.Length > 0 && string.Equals(args[0], "--zus-owner-client-worker", StringComparison.Ordinal))
            {
                LoadEnvironment();
                RegisterNexoRuntimeResolvers();
                Environment.Exit(RunZusOwnerClientWorker());
                return;
            }

            // Tryb procesu potomnego zbiorczego naliczania składek ZUS właścicieli JEDNEJ firmy - patrz
            // KadryRozliczeniaWlService i RunKadryRozliczeniaWlWorker. Ten sam powód wczesnej, samotnej gałęzi w Main.
            if (args.Length > 0 && string.Equals(args[0], "--rozliczenia-wl-client-worker", StringComparison.Ordinal))
            {
                LoadEnvironment();
                RegisterNexoRuntimeResolvers();
                Environment.Exit(RunKadryRozliczeniaWlWorker());
                return;
            }

            // Tryb procesu potomnego tworzenia deklaracji ZUS i zaliczki PIT JEDNEJ firmy - patrz
            // KadryDeklaracjeService i RunKadryDeklaracjeWorker. Ten sam powód wczesnej, samotnej gałęzi w Main.
            if (args.Length > 0 && string.Equals(args[0], "--deklaracje-client-worker", StringComparison.Ordinal))
            {
                LoadEnvironment();
                RegisterNexoRuntimeResolvers();
                Environment.Exit(RunKadryDeklaracjeWorker());
                return;
            }

            // Tryb procesu potomnego naliczania list płac i rachunków JEDNEJ firmy - patrz
            // KadryListyPlacService i RunKadryListyPlacWorker. Ten sam powód wczesnej, samotnej gałęzi w Main.
            if (args.Length > 0 && string.Equals(args[0], "--listy-plac-client-worker", StringComparison.Ordinal))
            {
                LoadEnvironment();
                RegisterNexoRuntimeResolvers();
                Environment.Exit(RunKadryListyPlacWorker());
                return;
            }

            // Tryb procesu potomnego doręczenia faktur automatu (KSeF + mail) - patrz InvoiceDeliveryProcess.cs (koordynator
            // wysyłki e-Faktur w nexo psuje się po pierwszej zamkniętej sesji w procesie). Ten sam powód wczesnej, samotnej gałęzi.
            if (args.Length > 0 && string.Equals(args[0], InvoiceDeliveryWorkerProtocol.WorkerFlag, StringComparison.Ordinal))
            {
                LoadEnvironment();
                RegisterNexoRuntimeResolvers();
                Environment.Exit(RunInvoiceDeliveryWorker());
                return;
            }

            // Tryb procesu potomnego dla POJEDYNCZEGO klienta w podglądzie podatków - patrz
            // TaxPreviewService.PoliczDlaKlientaWProcesie. Ten sam powód wczesnej, samotnej gałęzi w Main.
            if (args.Length > 0 && string.Equals(args[0], "--tax-preview-client-worker", StringComparison.Ordinal))
            {
                LoadEnvironment();
                RegisterNexoRuntimeResolvers();
                Environment.Exit(RunTaxPreviewClientWorker());
                return;
            }

            // Tryb procesu potomnego dla POJEDYNCZEGO klienta w backfillu linków do podglądu faktur -
            // patrz BackfillService (EnumerateOneClientInChildProcessAsync) i to samo uzasadnienie co
            // przy --payroll-client-worker powyżej (JIT + świeży, nieskażony stan statyczny Sfery).
            if (args.Length > 0 && string.Equals(args[0], "--backfill-enumerate-client-worker", StringComparison.Ordinal))
            {
                LoadEnvironment();
                RegisterNexoRuntimeResolvers();
                Environment.Exit(RunBackfillEnumerateClientWorker());
                return;
            }

            if (args.Length > 0 && string.Equals(args[0], "--backfill-write-comments-worker", StringComparison.Ordinal))
            {
                LoadEnvironment();
                RegisterNexoRuntimeResolvers();
                Environment.Exit(RunBackfillWriteCommentsWorker());
                return;
            }

            if (args.Length > 0 && string.Equals(args[0], "--backfill-write-ksef-worker", StringComparison.Ordinal))
            {
                LoadEnvironment();
                RegisterNexoRuntimeResolvers();
                Environment.Exit(RunBackfillWriteKsefWorker());
                return;
            }

            // Ręczny test kontekstu okresu obrachunkowego (patrz KontekstOkresuDiagnostyka) - niczego nie
            // zapisuje w bazie. Ta sama zasada wczesnej gałęzi co przy trybach procesów potomnych powyżej.
            if (args.Length > 0 && string.Equals(args[0], "--diag-kontekst-okresu", StringComparison.Ordinal))
            {
                LoadEnvironment();
                RegisterNexoRuntimeResolvers();
                Environment.Exit(KontekstOkresuDiagnostyka.Run(args));
                return;
            }

            LoadEnvironment();
            RegisterNexoRuntimeResolvers();

            // =====================================================================
            // 1. INICJALIZACJA SERILOGA NA SAMYM POCZĄTKU
            // =====================================================================
            LogEventLevel minimumLogLevel = ReadMinimumLogLevel();
            string logDirectory = Path.Combine(AppContext.BaseDirectory, "Logs");
            Directory.CreateDirectory(logDirectory);
            string mainLogPath = Path.Combine(logDirectory, "nexobridge-.log");
            string attachmentDebugLogPath = Path.Combine(logDirectory, "nexobridge-attachments-debug-.log");

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .MinimumLevel.Override("Microsoft", LogEventLevel.Warning) // Wycisza spam z ASP.NET
                .Enrich.FromLogContext()
                // Format dla konsoli (kolorowy, czytelny)
                .WriteTo.Console(
                    restrictedToMinimumLevel: minimumLogLevel,
                    outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
                // Format dla pliku tekstowego (nowy plik codziennie)
                .WriteTo.File(
                    path: mainLogPath,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    restrictedToMinimumLevel: minimumLogLevel,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}"
                )
                .WriteTo.Logger(logger => logger
                    .Filter.ByIncludingOnly(IsAttachmentServiceLog)
                    .WriteTo.File(
                        path: attachmentDebugLogPath,
                        rollingInterval: RollingInterval.Day,
                        retainedFileCountLimit: 14,
                        restrictedToMinimumLevel: LogEventLevel.Debug,
                        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}"
                    ))
                .CreateLogger();

            try
            {
                Log.Information("Uruchamianie mikroserwisu NexoBridge... Marker kompilacji: {BuildMarker}", BuildMarker);
                Log.Information(
                    "Poziom głównego logowania NexoBridge: {LogLevel}. Log główny: {MainLogPath}. Pełna diagnostyka załączników: {AttachmentDebugLogPath}.",
                    minimumLogLevel,
                    mainLogPath,
                    attachmentDebugLogPath);
                Log.ForContext("SourceContext", typeof(AttachmentService).FullName)
                    .Debug(
                        "[ZAŁĄCZNIKI DIAG START] Logger diagnostyczny załączników gotowy. Plik={AttachmentDebugLogPath}; BaseDir={BaseDirectory}; NexoRuntime={NexoRuntimeDirectory}.",
                        attachmentDebugLogPath,
                        AppContext.BaseDirectory,
                        Path.Combine(AppContext.BaseDirectory, "NexoDLLs"));

                long maxRequestBodySizeMb = ReadMaxRequestBodySizeMb();
                long maxRequestBodySizeBytes = maxRequestBodySizeMb * 1024L * 1024L;

                var builder = WebApplication.CreateBuilder(args);

                // =====================================================================
                // 2. PODPIĘCIE SERILOGA DO HOSTA APLIKACJI
                // =====================================================================
                builder.Host.UseSerilog();
                builder.WebHost.ConfigureKestrel(options =>
                {
                    options.Limits.MaxRequestBodySize = maxRequestBodySizeBytes;
                });
                builder.Services.Configure<FormOptions>(options =>
                {
                    options.MultipartBodyLengthLimit = maxRequestBodySizeBytes;
                });

                // 3. Rejestrujemy aplikację jako oficjalną Usługę Windows
                builder.Services.AddWindowsService(options =>
                {
                    options.ServiceName = "NexoBridgeService";
                });

                // 4. Twardy CORS - wpuszczamy TYLKO Twoją aplikację z VM 12
                string allowedOrigin = Environment.GetEnvironmentVariable("ALLOWED_ORIGIN");
                builder.Services.AddCors(options =>
                {
                    options.AddPolicy("StrictPolicy", policy => {
                        policy.WithOrigins(allowedOrigin)
                              .AllowAnyHeader()
                              .AllowAnyMethod()
                              .AllowCredentials(); // Wymagane dla SignalR
                    });
                });

                // 4b. Klucz API do huba SignalR i endpointów REST - dziś jedynymi klientami są
                // nasze własne usługi (backend KlasyfikatorFaktur + nexo_bridge_listener), nie
                // przeglądarka, więc prosty współdzielony sekret w nagłówku wystarczy. Dopóki
                // zmienna nie jest ustawiona, autoryzacja NIE jest wymuszana (żeby wdrożenie tej
                // zmiany nie zablokowało istniejących wywołań, dopóki obie strony nie mają klucza).
                string bridgeApiKey = Environment.GetEnvironmentVariable("NEXO_BRIDGE_API_KEY");
                if (string.IsNullOrWhiteSpace(bridgeApiKey))
                {
                    Log.Warning(
                        "NEXO_BRIDGE_API_KEY nie jest ustawiony - hub SignalR i endpointy REST NexoBridge " +
                        "NIE wymagają dziś autoryzacji. Ustaw tę zmienną (tę samą wartość co w " +
                        "KlasyfikatorFaktur/.env), żeby to zamknąć.");
                }

                Log.Information(
                    "Aktywny limit request body w NexoBridge: {MaxRequestBodySizeMb} MB ({MaxRequestBodySizeBytes} B).",
                    maxRequestBodySizeMb,
                    maxRequestBodySizeBytes
                );

                builder.Services.AddSignalR();
                builder.Services.AddSingleton<JobQueue>();
                builder.Services.AddSingleton<OfficeVatFlagsJobQueue>();
                builder.Services.AddSingleton<OfficeVatFlagsResultStore>();
                builder.Services.AddSingleton<NexoBridgeLogReader>();
                builder.Services.AddSingleton<RcpEmployeeMappingStore>();
                builder.Services.AddSingleton<RcpImportJobQueue>();
                builder.Services.AddSingleton<RcpImportResultStore>();
                builder.Services.AddSingleton<RcpImportStateStore>();
                builder.Services.AddSingleton<PoczekalniaBaselineStore>();
                builder.Services.AddSingleton<RcpRuntimeSettings>();
                builder.Services.AddSingleton<BillingJobQueue>();
                builder.Services.AddSingleton<BillingResultStore>();
                builder.Services.AddSingleton<InvoiceCreationJobQueue>();
                builder.Services.AddSingleton<InvoiceCreationResultStore>();
                builder.Services.AddSingleton<InvoiceDeliveryJobQueue>();
                builder.Services.AddSingleton<InvoiceDeliveryResultStore>();
                builder.Services.AddSingleton<BillingClientsJobQueue>();
                builder.Services.AddSingleton<BillingClientsResultStore>();
                builder.Services.AddSingleton<PayrollCountsJobQueue>();
                builder.Services.AddSingleton<PayrollCountsResultStore>();
                builder.Services.AddSingleton<RawPayrollCountsJobQueue>();
                builder.Services.AddSingleton<RawPayrollCountsResultStore>();
                builder.Services.AddSingleton<ZusOwnerContributionJobQueue>();
                builder.Services.AddSingleton<ZusOwnerContributionResultStore>();
                builder.Services.AddSingleton<TaxPreviewJobQueue>();
                builder.Services.AddSingleton<TaxPreviewResultStore>();
                builder.Services.AddSingleton<DuplicateScanJobQueue>();
                builder.Services.AddSingleton<DuplicateScanResultStore>();
                builder.Services.AddSingleton<BackfillEnumerateJobQueue>();
                builder.Services.AddSingleton<BackfillEnumerateResultStore>();
                builder.Services.AddSingleton<BackfillWriteCommentsJobQueue>();
                builder.Services.AddSingleton<BackfillWriteCommentsResultStore>();
                builder.Services.AddSingleton<BackfillWriteKsefJobQueue>();
                builder.Services.AddSingleton<BackfillWriteKsefResultStore>();
                builder.Services.AddSingleton<OfficeReportsSqlService>();
                builder.Services.AddSingleton<KadryPodstawyZusSqlService>();
                builder.Services.AddSingleton<KadryPotraceniaSqlService>();
                builder.Services.AddSingleton<KzmSqlService>();
                builder.Services.AddSingleton<KontrolaFinansowaSqlService>();
                builder.Services.AddSingleton<SupplierInvoicesSqlService>();
                builder.Services.AddSingleton<KadryObecnoscSqlService>();
                builder.Services.AddSingleton<KadryMaileSqlService>();
                builder.Services.AddSingleton<KadryMaileJobQueue>();
                builder.Services.AddSingleton<KadryMaileResultStore>();
                builder.Services.AddSingleton<KadryFirmaSzczegolySqlService>();
                builder.Services.AddSingleton<SprawozdaniaSqlService>();
                builder.Services.AddSingleton<KadryEzlaService>();
                builder.Services.AddSingleton<KadryListyPlacJobQueue>();
                builder.Services.AddSingleton<KadryListyPlacResultStore>();
                builder.Services.AddSingleton<KadryRozliczeniaWlJobQueue>();
                builder.Services.AddSingleton<KadryRozliczeniaWlResultStore>();
                builder.Services.AddSingleton<KadryDeklaracjeJobQueue>();
                builder.Services.AddSingleton<KadryDeklaracjeResultStore>();
                builder.Services.AddHttpClient<NexoBridgeErrorReporter>();
                builder.Services.AddHttpClient<RcpSourceClient>();
                builder.Services.AddHostedService<NexoBackgroundWorker>();
                builder.Services.AddHostedService<OfficeVatFlagsBackgroundWorker>();
                builder.Services.AddHostedService<RcpImportBackgroundWorker>();
                builder.Services.AddHostedService<RcpPollingBackgroundWorker>();
                builder.Services.AddHostedService<BillingSnapshotBackgroundWorker>();
                builder.Services.AddHostedService<InvoiceCreationBackgroundWorker>();
                builder.Services.AddHostedService<InvoiceDeliveryBackgroundWorker>();
                builder.Services.AddHostedService<KadryMaileBackgroundWorker>();
                builder.Services.AddHostedService<BillingClientsBackgroundWorker>();
                builder.Services.AddHostedService<PayrollCountsBackgroundWorker>();
                builder.Services.AddHostedService<RawPayrollCountsBackgroundWorker>();
                builder.Services.AddHostedService<ZusOwnerContributionBackgroundWorker>();
                builder.Services.AddHostedService<TaxPreviewBackgroundWorker>();
                builder.Services.AddHostedService<DuplicateScanBackgroundWorker>();
                builder.Services.AddHostedService<BackfillEnumerateBackgroundWorker>();
                builder.Services.AddHostedService<BackfillWriteCommentsBackgroundWorker>();
                builder.Services.AddHostedService<BackfillWriteKsefBackgroundWorker>();
                builder.Services.AddHostedService<KadryListyPlacBackgroundWorker>();
                builder.Services.AddHostedService<KadryRozliczeniaWlBackgroundWorker>();
                builder.Services.AddHostedService<KadryDeklaracjeBackgroundWorker>();

                var app = builder.Build();

                // Używamy nowej, rygorystycznej polityki
                app.UseCors("StrictPolicy");

                // Autoryzacja kluczem API - patrz komentarz przy odczycie NEXO_BRIDGE_API_KEY wyżej.
                // /ping zostaje otwarty, żeby monitoring/healthcheck nie potrzebował klucza.
                app.Use(async (context, next) =>
                {
                    if (string.IsNullOrWhiteSpace(bridgeApiKey) || context.Request.Path.StartsWithSegments("/ping"))
                    {
                        await next();
                        return;
                    }

                    string providedKey = context.Request.Headers["X-Nexo-Bridge-Api-Key"].FirstOrDefault();
                    if (!ApiKeyComparer.AreEqual(providedKey, bridgeApiKey))
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        await context.Response.WriteAsync("Brak lub nieprawidłowy klucz API (X-Nexo-Bridge-Api-Key).");
                        return;
                    }

                    await next();
                });

                // Bezpieczna aktualizacja (PracaMostu): podczas wstrzymania nowe zlecenia dostają 503 z prośbą o ponowienie
                // za minutę (klasyfikator ponawia sam), a każde liczone żądanie trzyma licznik pracy do swojego końca.
                app.Use(async (context, next) =>
                {
                    string sciezka = context.Request.Path.Value;
                    if (PracaMostu.Biezaca.CzyOdrzucic(context.Request.Method, sciezka))
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        context.Response.Headers["Retry-After"] = "60";
                        context.Response.Headers["X-NexoBridge-Aktualizacja"] = "1";
                        await context.Response.WriteAsJsonAsync(new { message = "Trwa aktualizacja NexoBridge - spróbuj ponownie za minutę." });
                        return;
                    }

                    if (!PracaMostu.CzyLiczycZapytanie(sciezka))
                    {
                        await next();
                        return;
                    }

                    using (PracaMostu.Biezaca.Zapytanie())
                    {
                        await next();
                    }
                });

                // Rejestrujemy trasę dla naszego Huba
                app.MapHub<ProgressHub>("/progressHub");

                app.MapHealthEndpoints();
                app.MapAktualizacjaEndpoints();
                app.MapImportEndpoints();
                app.MapOfficeVatFlagsEndpoints();
                app.MapRcpEmployeeMappingEndpoints();
                app.MapRcpImportEndpoints();
                app.MapLogEndpoints();
                app.MapBillingEndpoints();
                app.MapInvoiceDeliveryEndpoints();
                app.MapPayrollCountsEndpoints();
                app.MapPayrollGroupsEndpoints();
                app.MapRawPayrollCountsEndpoints();
                app.MapZusOwnerContributionEndpoints();
                app.MapTaxPreviewEndpoints();
                app.MapDuplicateScanEndpoints();
                app.MapBackfillEndpoints();
                app.MapOfficeReportsEndpoints();
                app.MapKadryPodstawyZusEndpoints();
                app.MapKadryPotraceniaEndpoints();
                app.MapKzmEndpoints();
                app.MapKontrolaFinansowaEndpoints();
                app.MapSupplierInvoicesEndpoints();
                app.MapKadryObecnoscEndpoints();
                app.MapKadryMaileEndpoints();
                app.MapKadryFirmaSzczegolyEndpoints();
                app.MapSprawozdaniaEndpoints();
                app.MapKadryEzlaEndpoints();
                app.MapKadryListyPlacEndpoints();
                app.MapKadryRozliczeniaWlEndpoints();
                app.MapKadryDeklaracjeEndpoints();

                Log.Information("NexoBridge nasłuchuje na porcie 5000...");
                app.Run("http://0.0.0.0:5000");
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Aplikacja zakończyła działanie z powodu krytycznego błędu");
            }
            finally
            {
                // Zapewnia zrzucenie ostatnich logów z pamięci do pliku przed zamknięciem
                Log.CloseAndFlush();
            }
        }

        /// <summary>
        /// Liczy pozycje kadrowo-płacowe DOKŁADNIE JEDNEGO klienta, w kompletnie IZOLOWANYM procesie
        /// systemowym - patrz pełne uzasadnienie w PayrollCountsService.PoliczDlaKlientaWProcesie.
        /// Wejście: JSON (PayrollClientWorkerRequest) na stdin. Wyjście: JSON (PayrollClientWorkerResponse)
        /// na stdout, otoczony PayrollWorkerResultStartMarker/EndMarker - rodzic wycina TYLKO ten
        /// fragment (patrz uzasadnienie przy definicji znaczników), bo Sfera potrafi dopisać do stdout
        /// coś od siebie. Diagnostyka poza kontraktem idzie na stderr.
        /// </summary>
        private static int RunPayrollClientWorker()
        {
            var response = new PayrollClientWorkerResponse { Status = "SUCCESS" };

            try
            {
                string inputJson = Console.In.ReadToEnd();
                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                PayrollClientWorkerRequest request = JsonSerializer.Deserialize<PayrollClientWorkerRequest>(inputJson, jsonOptions);

                List<PayrollClientWorkerLineSpec> counterLines = request.Lines.Where(l => !l.IsPpk).ToList();
                List<PayrollClientWorkerLineSpec> ppkLines = request.Lines.Where(l => l.IsPpk).ToList();
                bool filterByGroups = request.IncludedGroups?.Any(value => !string.IsNullOrWhiteSpace(value)) == true;

                try
                {
                    // Pozycje z licznikiem nexo liczymy SQL-em wg miesiąca listy (PayrollListMonthCounter) - bez Sfery,
                    // tak jak PPK. Błąd (także nieznany licznik) = FAILED całego klienta, żeby pozycja nie znikała po
                    // cichu z faktury; wynik częściowy nie jest zwracany.
                    foreach (PayrollClientWorkerLineSpec lineSpec in counterLines)
                    {
                        try
                        {
                            PayrollFeeLineDto line = filterByGroups
                                ? PayrollLineSpecExtractor.ComputeFilteredLine(
                                    ToPendingSpec(lineSpec),
                                    request.DatabaseName,
                                    request.IncludedGroups,
                                    request.PeriodStart,
                                    request.PeriodEnd)
                                : PayrollLineSpecExtractor.ComputeLine(
                                    ToPendingSpec(lineSpec), request.DatabaseName, request.PeriodStart, request.PeriodEnd);
                            if (line != null)
                            {
                                response.Lines.Add(line);
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"[payroll-client-worker] Błąd pozycji '{lineSpec.Label}': {ex.GetBaseException().Message}");
                            throw new InvalidOperationException(
                                $"Nie udało się policzyć pozycji '{lineSpec.Label}': {ex.GetBaseException().Message}", ex);
                        }
                    }

                    // Pozycje PPK bez licznika: ilość z SQL w bazie klienta. Błąd zapytania = FAILED (nie pomijamy po cichu).
                    foreach (PayrollClientWorkerLineSpec lineSpec in ppkLines)
                    {
                        PayrollFeeLineDto line = PayrollLineSpecExtractor.ComputePpkLine(
                            ToPendingSpec(lineSpec), request.DatabaseName, request.PeriodStart, request.PeriodEnd);
                        if (line != null)
                        {
                            response.Lines.Add(line);
                        }
                    }
                }
                catch (Exception ex)
                {
                    response.Status = "FAILED";
                    response.Error = ex.GetBaseException().Message;
                    // Błąd klienta = brak pozycji (jak dotąd), nie wynik częściowy.
                    response.Lines.Clear();
                    // Pełny wyjątek ze stosem na stderr (rodzic loguje go do pliku) - w polu Error zostaje tylko komunikat.
                    Console.Error.WriteLine($"[payroll-client-worker] Wyjątek przy liczeniu bazy '{request.DatabaseName}': {ex}");
                }

                string outputJson = JsonSerializer.Serialize(response, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                Console.Out.Write(PayrollWorkerResultStartMarker);
                Console.Out.Write(outputJson);
                Console.Out.Write(PayrollWorkerResultEndMarker);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[payroll-client-worker] Krytyczny błąd: {ex}");
                return 1;
            }
        }

        private static PendingPayrollLineSpec ToPendingSpec(PayrollClientWorkerLineSpec lineSpec)
        {
            return new PendingPayrollLineSpec(
                lineSpec.Label,
                lineSpec.CounterGuid,
                lineSpec.Tiers
                    .Select(t => new PayrollTierSpec(t.From, t.To, t.UnitNet, t.UnitGross, t.CollectiveNet, t.CollectiveGross))
                    .ToList(),
                lineSpec.IsPpk);
        }

        /// <summary>Analogiczne do RunPayrollClientWorker, ale liczy SUROWE rachunki do umów
        /// pracowniczych i wypłaty bezpośrednio z bazy klienta (RawPayrollExtractor), BEZ pośrednictwa
        /// licznika obiektów cennika - patrz RawPayrollCountsService i RawPayrollExtractor.</summary>
        private static int RunRawPayrollClientWorker()
        {
            var response = new RawPayrollClientWorkerResponse { Status = "SUCCESS" };

            try
            {
                string inputJson = Console.In.ReadToEnd();
                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                RawPayrollClientWorkerRequest request = JsonSerializer.Deserialize<RawPayrollClientWorkerRequest>(inputJson, jsonOptions);

                try
                {
                    using (var silnik = new SferaEngine())
                    {
                        silnik.Uruchom(request.Username, request.Password, request.DatabaseName, ProductId.Gratyfikant);

                        response.RachunekCount = RawPayrollExtractor.CountRachunkiDoUmowPracowniczych(silnik.Sfera, request.PeriodStart, request.PeriodEnd);
                        response.WyplataCount = RawPayrollExtractor.CountWyplaty(silnik.Sfera, request.PeriodStart, request.PeriodEnd);
                    }
                }
                catch (Exception ex)
                {
                    response.Status = "FAILED";
                    response.Error = ex.GetBaseException().Message;
                    Console.Error.WriteLine($"[raw-payroll-client-worker] Wyjątek przy liczeniu bazy '{request.DatabaseName}': {ex}");
                }

                string outputJson = JsonSerializer.Serialize(response, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                Console.Out.Write(PayrollWorkerResultStartMarker);
                Console.Out.Write(outputJson);
                Console.Out.Write(PayrollWorkerResultEndMarker);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[raw-payroll-client-worker] Krytyczny błąd: {ex}");
                return 1;
            }
        }

        /// <summary>Analogiczne do RunRawPayrollClientWorker, ale odczytuje (BEZ przeliczania) już
        /// policzone w Nexo naliczenia ZUS właściciela bezpośrednio z bazy klienta
        /// (ZusOwnerContributionExtractor) - patrz ZusOwnerContributionService i
        /// ZusOwnerContributionExtractor co do uzasadnienia, dlaczego to WYŁĄCZNIE odczyt.</summary>
        private static int RunZusOwnerClientWorker()
        {
            var response = new ZusOwnerContributionWorkerResponse { Status = "SUCCESS" };

            try
            {
                string inputJson = Console.In.ReadToEnd();
                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                ZusOwnerContributionWorkerRequest request = JsonSerializer.Deserialize<ZusOwnerContributionWorkerRequest>(inputJson, jsonOptions);

                var silnik = new SferaEngine();
                try
                {
                    // Rachmistrz, nie Gratyfikant - rozliczenia właścicielskie (ZUS właściciela) to moduł Rachmistrza.
                    silnik.Uruchom(request.Username, request.Password, request.DatabaseName, ProductId.Rachmistrz);

                    response.Entries = ZusOwnerContributionExtractor.GetOwnerContributionsForPeriod(
                        silnik.Sfera, request.PeriodYear, request.PeriodMonth);
                }
                catch (Exception ex)
                {
                    response.Status = "FAILED";
                    response.Error = ex.GetBaseException().Message;
                }
                finally
                {
                    ZwolnijSesjeProcesuPotomnego(silnik, "zus-owner-client-worker");
                }

                string outputJson = JsonSerializer.Serialize(response, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                Console.Out.Write(PayrollWorkerResultStartMarker);
                Console.Out.Write(outputJson);
                Console.Out.Write(PayrollWorkerResultEndMarker);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[zus-owner-client-worker] Krytyczny błąd: {ex}");
                return 1;
            }
        }

        /// <summary>Podgląd podatków JEDNEGO klienta (TaxPreviewCalculator) w izolowanym procesie -
        /// wszystkie okresy w jednej sesji Rachmistrza, WYŁĄCZNIE odczyt. Patrz TaxPreviewService.</summary>
        private static int RunTaxPreviewClientWorker()
        {
            var response = new TaxPreviewWorkerResponse { Status = "SUCCESS" };

            try
            {
                string inputJson = Console.In.ReadToEnd();
                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                TaxPreviewWorkerRequest request = JsonSerializer.Deserialize<TaxPreviewWorkerRequest>(inputJson, jsonOptions);

                // Podgląd niezaksięgowanych rat (NaliczAmortyzacje bez Zapisz) - domyślnie wyłączony,
                // dopóki ścieżka z ratą > 0 nie zostanie sprawdzona w Konsoli na WARSZTATOWNI.
                bool podgladAmortyzacji = string.Equals(Environment.GetEnvironmentVariable("TAX_PREVIEW_PENDING_AMORTIZATION"), "true", StringComparison.OrdinalIgnoreCase);

                var silnik = new SferaEngine();
                try
                {
                    silnik.Uruchom(request.Username, request.Password, request.DatabaseName, ProductId.Rachmistrz);
                    response.Periods = TaxPreviewCalculator.Compute(silnik.Sfera, request, podgladAmortyzacji);

                    int nieudane = response.Periods.Count(p => p.Status is "FAILED" or "SKIPPED_DEADLINE");
                    int czesciowe = response.Periods.Count(p => p.Status == "PARTIAL_SUCCESS");
                    response.Status = nieudane == 0 && czesciowe == 0
                        ? "SUCCESS"
                        : nieudane == response.Periods.Count ? "FAILED" : "PARTIAL_SUCCESS";
                }
                catch (Exception ex)
                {
                    response.Status = "FAILED";
                    response.Error = ex.GetBaseException().Message;
                }
                finally
                {
                    ZwolnijSesjeProcesuPotomnego(silnik, "tax-preview-client-worker");
                }

                string outputJson = JsonSerializer.Serialize(response, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                Console.Out.Write(PayrollWorkerResultStartMarker);
                Console.Out.Write(outputJson);
                Console.Out.Write(PayrollWorkerResultEndMarker);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[tax-preview-client-worker] Krytyczny błąd: {ex}");
                return 1;
            }
        }

        /// <summary>Proces potomny naliczania list płac i rachunków jednej firmy (ZAPIS w bazie klienta): sesja Gratyfikanta,
        /// IMenadzerNaliczaniaWynagrodzen (KadryListyPlacExtractor), a stan list za miesiąc czytany SQL-em przed i po.
        /// Przed zapisem sprawdza plik Schemas\Sledz.xsd i czyta stan bazy - gdy się nie da, nic nie jest naliczane.
        /// Wynik (KadryListyPlacResult) wraca jako JSON między znacznikami na stdout.</summary>
        private static int RunKadryListyPlacWorker()
        {
            try
            {
                string inputJson = Console.In.ReadToEnd();
                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                KadryListyPlacWorkerRequest request = JsonSerializer.Deserialize<KadryListyPlacWorkerRequest>(inputJson, jsonOptions);

                KadryListyPlacResult result = RunKadryListyPlac(request);

                string outputJson = JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                Console.Out.Write(PayrollWorkerResultStartMarker);
                Console.Out.Write(outputJson);
                Console.Out.Write(PayrollWorkerResultEndMarker);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[listy-plac-client-worker] Krytyczny błąd: {ex}");
                return 1;
            }
        }

        /// <summary>Proces potomny doręczenia faktur automatu (KSeF + mail) - jedno zlecenie, jedna sesja Subiekta. Praca idzie
        /// na wątku STA (wydruk PDF przez Stimulsoft/WPF). Postęp i wynik na stdout, logi na stderr (InvoiceDeliveryWorkerProtocol).</summary>
        private static int RunInvoiceDeliveryWorker()
        {
            try
            {
                string inputJson = Console.In.ReadToEnd();
                InvoiceDeliveryJob job = JsonSerializer.Deserialize<InvoiceDeliveryJob>(inputJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                InvoiceDeliveryReport report = null;
                Exception error = null;
                var watek = new Thread(() =>
                {
                    try
                    {
                        report = RunInvoiceDelivery(job);
                    }
                    catch (Exception ex)
                    {
                        error = ex;
                    }
                })
                {
                    Name = "NexoBridge-InvoiceDelivery-STA",
                };
                watek.SetApartmentState(ApartmentState.STA);
                watek.Start();
                watek.Join();

                if (error != null)
                {
                    Console.Error.WriteLine(InvoiceDeliveryWorkerProtocol.LogLine(LogLevel.Error, $"[DORĘCZENIE] Zlecenie {job?.JobId} nie powiodło się: {error}"));
                    return 1;
                }

                Console.Out.WriteLine(InvoiceDeliveryWorkerProtocol.ResultLine(report));
                Console.Out.Flush();
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[invoice-delivery-worker] Krytyczny błąd: {ex}");
                return 1;
            }
        }

        private static InvoiceDeliveryReport RunInvoiceDelivery(InvoiceDeliveryJob job)
        {
            void Postep(int procent, string wiadomosc) => Console.Out.WriteLine(InvoiceDeliveryWorkerProtocol.ProgressLine(procent, wiadomosc));

            Postep(3, "Logowanie do Subiekta...");
            using var silnik = new SferaEngine();
            silnik.Uruchom(job.Username, job.Password, job.DatabaseName, ProductId.Subiekt);
            var service = new InvoiceDeliveryService(silnik.Sfera, new InvoiceDeliveryWorkerLogger<InvoiceDeliveryService>());
            return service.Dorecz(job, Postep, CancellationToken.None);
        }

        private static KadryListyPlacResult RunKadryListyPlac(KadryListyPlacWorkerRequest request)
        {
            var collector = new KadryListyPlacCollector();
            var warnings = new List<string>();
            var outcome = new KadryListyPlacOutcome();

            KadryListyPlacResult Early(string code, string message) => new KadryListyPlacResult
            {
                Status = KadryListyPlacStatus.Failed,
                ErrorCode = code,
                Message = message,
            };

            // 1) Plik Sledz.xsd (wzorzec w NexoDLLs\Schemas, kopia obok exe) - bez niego silnik kończy każdą wypłatę błędem,
            //    a Zakoncz() kasuje puste listy.
            string schemaError = KadryListyPlacLogic.EnsureSledzSchema(AppContext.BaseDirectory);
            if (schemaError != null)
            {
                return Early(KadryListyPlacErrorCode.MissingSchema, schemaError);
            }

            // 2) Stan list PRZED naliczaniem (SELECT) - bez niego nie wiemy, co powstało w tym przebiegu, więc nie zapisujemy.
            List<KadryListyPlacList> before;
            try
            {
                before = KadryListyPlacSql.ReadLists(request.DatabaseName, request.PeriodYear, request.PeriodMonth);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[listy-plac-client-worker] Odczyt stanu list przed naliczaniem: {ex}");
                return Early(KadryListyPlacErrorCode.ReadFailed,
                    $"Nie udało się odczytać list płac z bazy przed naliczaniem (nic nie zostało naliczone): {ex.GetBaseException().Message}");
            }

            var idsBefore = new HashSet<int>(before.Select(l => l.Id));

            // 3) Sesja Gratyfikanta i naliczanie.
            var silnik = new SferaEngine();
            try
            {
                try
                {
                    silnik.Uruchom(request.Username, request.Password, request.DatabaseName, ProductId.Gratyfikant);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[listy-plac-client-worker] Logowanie do Sfery: {ex}");
                    return Early(KadryListyPlacErrorCode.LoginFailed,
                        $"Nie udało się zalogować do Sfery nexo (Gratyfikant): {KadryListyPlacLogic.Truncate(ex.GetBaseException().Message, 300)}");
                }

                outcome = KadryListyPlacExtractor.Run(
                    silnik.Sfera, request.PeriodYear, request.PeriodMonth, request.IgnoreCalculationSchedule, collector, warnings);
            }
            finally
            {
                ZwolnijSesjeProcesuPotomnego(silnik, "listy-plac-client-worker");
            }

            // 4) Stan list PO naliczaniu (po Zakoncz - dane są już zapisane).
            List<KadryListyPlacList> after = null;
            try
            {
                after = KadryListyPlacSql.ReadLists(request.DatabaseName, request.PeriodYear, request.PeriodMonth);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[listy-plac-client-worker] Odczyt stanu list po naliczaniu: {ex}");
                warnings.Add("Nie udało się odczytać list z bazy po naliczaniu - sprawdź je w Gratyfikancie.");
            }

            return KadryListyPlacLogic.BuildResult(outcome, idsBefore, after, collector, warnings);
        }

        /// <summary>Proces potomny zbiorczego naliczania składek ZUS właścicieli jednej firmy (ZAPIS w bazie klienta): sesja Rachmistrza
        /// i KadryRozliczeniaWlExtractor. Wynik (KadryRozliczeniaWlResult) wraca jako JSON między znacznikami na stdout.</summary>
        private static int RunKadryRozliczeniaWlWorker()
        {
            try
            {
                string inputJson = Console.In.ReadToEnd();
                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                KadryRozliczeniaWlWorkerRequest request = JsonSerializer.Deserialize<KadryRozliczeniaWlWorkerRequest>(inputJson, jsonOptions);

                KadryRozliczeniaWlResult result = RunKadryRozliczeniaWl(request);

                string outputJson = JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                Console.Out.Write(PayrollWorkerResultStartMarker);
                Console.Out.Write(outputJson);
                Console.Out.Write(PayrollWorkerResultEndMarker);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[rozliczenia-wl-client-worker] Krytyczny błąd: {ex}");
                return 1;
            }
        }

        private static KadryRozliczeniaWlResult RunKadryRozliczeniaWl(KadryRozliczeniaWlWorkerRequest request)
        {
            var warnings = new List<string>();
            KadryRozliczeniaWlOutcome outcome;

            var silnik = new SferaEngine();
            try
            {
                try
                {
                    // Rachmistrz, nie Gratyfikant - rozliczenia właścicielskie (ZUS właściciela) to moduł Rachmistrza.
                    silnik.Uruchom(request.Username, request.Password, request.DatabaseName, ProductId.Rachmistrz);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[rozliczenia-wl-client-worker] Logowanie do Sfery: {ex}");
                    return KadryRozliczeniaWlLogic.BuildResult(new KadryRozliczeniaWlOutcome
                    {
                        ErrorCode = KadryRozliczeniaWlErrorCode.LoginFailed,
                        ErrorMessage = $"Nie udało się zalogować do Sfery nexo (Rachmistrz): {KadryRozliczeniaWlLogic.Truncate(ex.GetBaseException().Message, 300)}",
                    }, warnings);
                }

                outcome = KadryRozliczeniaWlExtractor.Run(silnik.Sfera, request.PeriodYear, request.PeriodMonth, DateTime.Today, warnings);
            }
            finally
            {
                ZwolnijSesjeProcesuPotomnego(silnik, "rozliczenia-wl-client-worker");
            }

            return KadryRozliczeniaWlLogic.BuildResult(outcome, warnings);
        }

        /// <summary>Proces potomny tworzenia deklaracji ZUS i zaliczki PIT jednej firmy (ZAPIS w bazie klienta): najpierw odczyt SQL
        /// (listy za miesiąc: zatwierdzone? ile wypłat? suma zaliczek), potem - tylko gdy wszystkie listy są zatwierdzone - sesja
        /// Gratyfikanta i KadryDeklaracjeExtractor. Wynik (KadryDeklaracjeResult) wraca jako JSON między znacznikami na stdout.</summary>
        private static int RunKadryDeklaracjeWorker()
        {
            try
            {
                string inputJson = Console.In.ReadToEnd();
                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                KadryDeklaracjeWorkerRequest request = JsonSerializer.Deserialize<KadryDeklaracjeWorkerRequest>(inputJson, jsonOptions);

                KadryDeklaracjeResult result = RunKadryDeklaracje(request);

                string outputJson = JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                Console.Out.Write(PayrollWorkerResultStartMarker);
                Console.Out.Write(outputJson);
                Console.Out.Write(PayrollWorkerResultEndMarker);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[deklaracje-client-worker] Krytyczny błąd: {ex}");
                return 1;
            }
        }

        private static KadryDeklaracjeResult RunKadryDeklaracje(KadryDeklaracjeWorkerRequest request)
        {
            var warnings = new List<string>();

            // 1) Listy za miesiąc (SELECT na koncie tylko do odczytu) - bez tego nie wiemy, czy wolno tworzyć deklaracje.
            KadryDeklaracjeListStats stats;
            try
            {
                stats = KadryDeklaracjeSql.ReadStats(request.DatabaseName, request.PeriodYear, request.PeriodMonth);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[deklaracje-client-worker] Odczyt list za miesiąc: {ex}");
                return KadryDeklaracjeLogic.BuildResult(new KadryDeklaracjeOutcome
                {
                    ErrorCode = KadryDeklaracjeErrorCode.ReadFailed,
                    ErrorMessage = $"Nie udało się odczytać list płac z bazy (nic nie zostało utworzone): {KadryDeklaracjeLogic.Truncate(ex.GetBaseException().Message, 300)}",
                }, warnings);
            }

            // 2) Niezatwierdzone listy -> nic nie tworzymy (nasza zasada; samo Nexo wzięłoby do deklaracji także niezatwierdzone).
            if (KadryDeklaracjeLogic.TryBlockForUnapprovedLists(stats, out KadryDeklaracjeOutcome blocked))
            {
                return KadryDeklaracjeLogic.BuildResult(blocked, warnings);
            }

            // 3) Sesja Gratyfikanta i tworzenie deklaracji.
            KadryDeklaracjeOutcome outcome;
            var silnik = new SferaEngine();
            try
            {
                try
                {
                    silnik.Uruchom(request.Username, request.Password, request.DatabaseName, ProductId.Gratyfikant);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[deklaracje-client-worker] Logowanie do Sfery: {ex}");
                    return KadryDeklaracjeLogic.BuildResult(new KadryDeklaracjeOutcome
                    {
                        ListsCount = stats.ListsCount,
                        ErrorCode = KadryDeklaracjeErrorCode.LoginFailed,
                        ErrorMessage = $"Nie udało się zalogować do Sfery nexo (Gratyfikant): {KadryDeklaracjeLogic.Truncate(ex.GetBaseException().Message, 300)}",
                    }, warnings);
                }

                outcome = KadryDeklaracjeExtractor.Run(silnik.Sfera, request.PeriodYear, request.PeriodMonth, stats, warnings);
            }
            finally
            {
                ZwolnijSesjeProcesuPotomnego(silnik, "deklaracje-client-worker");
            }

            return KadryDeklaracjeLogic.BuildResult(outcome, warnings);
        }

        /// <summary>Dispose sesji Sfery w procesie potomnym POZA blokiem liczenia - wyjątek z Dispose
        /// (np. NullReferenceException w DataRightsProvider.Dispose, patrz ZusOwnerContributionExtractor)
        /// nie może zamieniać już policzonego wyniku w FAILED. Trafia na stderr, który rodzic loguje
        /// jako ostrzeżenie.</summary>
        private static void ZwolnijSesjeProcesuPotomnego(SferaEngine silnik, string tryb)
        {
            try
            {
                silnik.Dispose();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[{tryb}] Ostrzeżenie: zamknięcie sesji Sfery rzuciło {ex.GetBaseException().GetType().Name}: {ex.GetBaseException().Message}");
            }
        }

        /// <summary>
        /// Enumeruje/wyciąga załączniki DOKŁADNIE JEDNEGO klienta backfillu, w kompletnie IZOLOWANYM
        /// procesie systemowym - patrz pełne uzasadnienie w PayrollCountsService (ten sam mechanizm,
        /// ten sam powód: powtarzane logowania Sfery w jednym procesie psują jej stan statyczny nawet
        /// przy pełnej serializacji). Wejście: JSON (BackfillEnumerateClientWorkerRequest) na stdin.
        /// Wyjście: JSON (BackfillEnumerateClientWorkerResponse) na stdout, otoczony
        /// BackfillWorkerResultStartMarker/EndMarker. Diagnostyka poza kontraktem idzie na stderr.
        /// </summary>
        private static int RunBackfillEnumerateClientWorker()
        {
            var response = new BackfillEnumerateClientWorkerResponse { Status = "SUCCESS" };

            try
            {
                string inputJson = Console.In.ReadToEnd();
                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                BackfillEnumerateClientWorkerRequest request = JsonSerializer.Deserialize<BackfillEnumerateClientWorkerRequest>(inputJson, jsonOptions);
                var loggerFactory = ChildProcessLogging.Utworz("backfill-enumerate", ReadMinimumLogLevel());
                var workerLogger = loggerFactory.CreateLogger("BackfillEnumerateWorker");

                try
                {
                    using (var silnik = new SferaEngine())
                    {
                        ProductId produkt = BackfillService.ResolveProduct(request.Product);
                        silnik.Uruchom(request.Username, request.Password, request.DatabaseName, produkt);

                        var service = new BackfillService(loggerFactory);
                        var client = new BackfillClientRef
                        {
                            Nip = request.ClientNip,
                            ClientName = request.ClientName,
                            DatabaseName = request.DatabaseName,
                            Product = request.Product
                        };

                        response.Rows = service.EnumerateOneClient(silnik.Sfera, client, produkt, request.Year, request.IncludeLinked, out int skippedAlreadyLinked, request.IncludeKsef, request.Month);
                        response.SkippedAlreadyLinked = skippedAlreadyLinked;
                    }
                }
                catch (Exception ex)
                {
                    response.Status = "FAILED";
                    response.Error = ex.GetBaseException().Message;
                    workerLogger.LogError(ex, "[BACKFILL ENUMERATE] {Database}: enumeracja nieudana.", request.DatabaseName);
                }
                finally
                {
                    Log.CloseAndFlush();
                }

                string outputJson = JsonSerializer.Serialize(response, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                Console.Out.Write(BackfillWorkerResultStartMarker);
                Console.Out.Write(outputJson);
                Console.Out.Write(BackfillWorkerResultEndMarker);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[backfill-enumerate-client-worker] Krytyczny błąd: {ex}");
                return 1;
            }
        }

        /// <summary>Analogiczne do RunBackfillEnumerateClientWorker, ale dopisuje komentarze z linkiem
        /// dla WSZYSTKICH wierszy JEDNEJ bazy (DatabaseName) w jednym, izolowanym procesie.</summary>
        private static int RunBackfillWriteCommentsWorker()
        {
            var response = new BackfillWriteCommentsClientWorkerResponse { Status = "SUCCESS" };

            try
            {
                string inputJson = Console.In.ReadToEnd();
                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                BackfillWriteCommentsClientWorkerRequest request = JsonSerializer.Deserialize<BackfillWriteCommentsClientWorkerRequest>(inputJson, jsonOptions);
                var loggerFactory = ChildProcessLogging.Utworz("backfill-write-comments", ReadMinimumLogLevel());
                var workerLogger = loggerFactory.CreateLogger("BackfillWriteCommentsWorker");
                var rowJsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

                try
                {
                    using (var silnik = new SferaEngine())
                    {
                        silnik.Uruchom(request.Username, request.Password, request.DatabaseName, BackfillService.ResolveProduct(request.Product));

                        var service = new BackfillService(loggerFactory);
                        // Wynik każdego wiersza od razu na stdout - po zabiciu procesu (limit czasu) rodzic wie,
                        // które wiersze już zapisano.
                        BackfillService.WriteCommentsResult result = service.WriteCommentsForDatabase(silnik.Sfera, request.Rows, rowResult =>
                        {
                            Console.Out.Write(BackfillWorkerRowMarker + JsonSerializer.Serialize(rowResult, rowJsonOptions) + "\n");
                            Console.Out.Flush();
                        });

                        response.Written = result.Written;
                        response.Replaced = result.Replaced;
                        response.SkippedAlreadyLinked = result.SkippedAlreadyLinked;
                        response.Failed = result.Failed;
                        response.Verified = result.Verified;
                        response.Unverified = result.Unverified;
                        response.Errors = result.Errors;
                    }
                }
                catch (Exception ex)
                {
                    response.Status = "FAILED";
                    response.Error = ex.GetBaseException().Message;
                    workerLogger.LogError(ex, "[BACKFILL KOMENTARZE] {Database}: zapis nieudany.", request.DatabaseName);
                }
                finally
                {
                    Log.CloseAndFlush();
                }

                string outputJson = JsonSerializer.Serialize(response, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                Console.Out.Write(BackfillWorkerResultStartMarker);
                Console.Out.Write(outputJson);
                Console.Out.Write(BackfillWorkerResultEndMarker);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[backfill-write-comments-worker] Krytyczny błąd: {ex}");
                return 1;
            }
        }

        /// <summary>Analogiczne do RunBackfillWriteCommentsWorker, ale wpisuje numery KSeF na zapisach księgowych JEDNEJ bazy.</summary>
        private static int RunBackfillWriteKsefWorker()
        {
            var response = new BackfillWriteKsefClientWorkerResponse { Status = "SUCCESS" };

            try
            {
                string inputJson = Console.In.ReadToEnd();
                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                BackfillWriteKsefClientWorkerRequest request = JsonSerializer.Deserialize<BackfillWriteKsefClientWorkerRequest>(inputJson, jsonOptions);
                var loggerFactory = ChildProcessLogging.Utworz("backfill-write-ksef", ReadMinimumLogLevel());
                var workerLogger = loggerFactory.CreateLogger("BackfillWriteKsefWorker");
                var rowJsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

                try
                {
                    using (var silnik = new SferaEngine())
                    {
                        silnik.Uruchom(request.Username, request.Password, request.DatabaseName, BackfillService.ResolveProduct(request.Product));

                        var service = new BackfillService(loggerFactory);
                        // Wynik każdego wiersza od razu na stdout - po zabiciu procesu (limit czasu) rodzic wie, co już zapisano.
                        BackfillService.WriteKsefResult result = service.WriteKsefForDatabase(silnik.Sfera, request.Rows, rowResult =>
                        {
                            Console.Out.Write(BackfillWorkerRowMarker + JsonSerializer.Serialize(rowResult, rowJsonOptions) + "\n");
                            Console.Out.Flush();
                        });

                        response.Written = result.Written;
                        response.AlreadyPresent = result.AlreadyPresent;
                        response.Conflicts = result.Conflicts;
                        response.Failed = result.Failed;
                        response.Verified = result.Verified;
                        response.Unverified = result.Unverified;
                        response.Problems = result.Problems;
                    }
                }
                catch (Exception ex)
                {
                    response.Status = "FAILED";
                    response.Error = ex.GetBaseException().Message;
                    workerLogger.LogError(ex, "[BACKFILL KSEF] {Database}: zapis nieudany.", request.DatabaseName);
                }
                finally
                {
                    Log.CloseAndFlush();
                }

                string outputJson = JsonSerializer.Serialize(response, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                Console.Out.Write(BackfillWorkerResultStartMarker);
                Console.Out.Write(outputJson);
                Console.Out.Write(BackfillWorkerResultEndMarker);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[backfill-write-ksef-worker] Krytyczny błąd: {ex}");
                return 1;
            }
        }

        private static long ReadMaxRequestBodySizeMb()
        {
            string rawValue = Environment.GetEnvironmentVariable(MaxRequestBodySizeEnvName);
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                return DefaultMaxRequestBodySizeMb;
            }

            if (long.TryParse(rawValue, out long parsedValue) && parsedValue > 0)
            {
                return parsedValue;
            }

            Log.Warning(
                "Nieprawidłowa wartość zmiennej {EnvName}='{EnvValue}'. Używam domyślnego limitu {DefaultMaxRequestBodySizeMb} MB.",
                MaxRequestBodySizeEnvName,
                rawValue,
                DefaultMaxRequestBodySizeMb
            );
            return DefaultMaxRequestBodySizeMb;
        }

        private static void LoadEnvironment()
        {
            string envPath = Path.Combine(AppContext.BaseDirectory, ".env");
            if (File.Exists(envPath))
            {
                Env.Load(envPath);
                return;
            }

            Env.Load();
        }

        private static LogEventLevel ReadMinimumLogLevel()
        {
            string rawValue = Environment.GetEnvironmentVariable(LogLevelEnvName);
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                return LogEventLevel.Information;
            }

            return Enum.TryParse(rawValue.Trim(), ignoreCase: true, out LogEventLevel parsedLevel)
                ? parsedLevel
                : LogEventLevel.Information;
        }

        private static void RegisterNexoRuntimeResolvers()
        {
            string nexoRuntimeDirectory = Path.Combine(AppContext.BaseDirectory, "NexoDLLs");
            if (!Directory.Exists(nexoRuntimeDirectory))
            {
                return;
            }

            AddNexoRuntimeDirectoriesToPath(nexoRuntimeDirectory);

            AssemblyLoadContext.Default.Resolving += ResolveNexoManagedAssembly;
            AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolveNexoNativeLibrary;
            AppDomain.CurrentDomain.AssemblyResolve += ResolveNexoManagedAssemblyLegacy;
        }

        private static void AddNexoRuntimeDirectoriesToPath(string nexoRuntimeDirectory)
        {
            try
            {
                List<string> nexoDirectories = Directory
                    .EnumerateDirectories(nexoRuntimeDirectory, "*", SearchOption.AllDirectories)
                    .Prepend(nexoRuntimeDirectory)
                    .ToList();

                string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                HashSet<string> existingPathEntries = currentPath
                    .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                List<string> missingDirectories = nexoDirectories
                    .Where(directory => !existingPathEntries.Contains(directory))
                    .ToList();

                if (missingDirectories.Count > 0)
                {
                    string newPathPrefix = string.Join(Path.PathSeparator, missingDirectories);
                    Environment.SetEnvironmentVariable("PATH", $"{newPathPrefix}{Path.PathSeparator}{currentPath}");
                }
            }
            catch
            {
                // Resolver dalej sprobuje ladowac biblioteki po sciezce bezposredniej.
            }
        }

        private static Assembly ResolveNexoManagedAssembly(AssemblyLoadContext context, AssemblyName assemblyName)
        {
            string candidatePath = FindNexoRuntimeFile($"{assemblyName.Name}.dll");
            return string.IsNullOrWhiteSpace(candidatePath)
                ? null
                : context.LoadFromAssemblyPath(candidatePath);
        }

        private static Assembly ResolveNexoManagedAssemblyLegacy(object sender, ResolveEventArgs args)
        {
            string assemblyName = new AssemblyName(args.Name).Name;
            string candidatePath = FindNexoRuntimeFile($"{assemblyName}.dll");
            return string.IsNullOrWhiteSpace(candidatePath)
                ? null
                : Assembly.LoadFrom(candidatePath);
        }

        private static IntPtr ResolveNexoNativeLibrary(Assembly assembly, string libraryName)
        {
            string fileName = libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? libraryName
                : $"{libraryName}.dll";

            string candidatePath = FindNexoRuntimeFile(fileName);
            return string.IsNullOrWhiteSpace(candidatePath)
                ? IntPtr.Zero
                : NativeLibrary.Load(candidatePath);
        }

        private static string FindNexoRuntimeFile(string fileName)
        {
            string nexoRuntimeDirectory = Path.Combine(AppContext.BaseDirectory, "NexoDLLs");
            string directPath = Path.Combine(nexoRuntimeDirectory, fileName);
            if (File.Exists(directPath))
            {
                return directPath;
            }

            try
            {
                return Directory
                    .EnumerateFiles(nexoRuntimeDirectory, fileName, SearchOption.AllDirectories)
                    .FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        private static bool IsAttachmentServiceLog(LogEvent logEvent)
        {
            if (logEvent == null || !logEvent.Properties.TryGetValue("SourceContext", out LogEventPropertyValue sourceContext))
            {
                return false;
            }

            string value = sourceContext.ToString().Trim('"');
            return string.Equals(value, typeof(AttachmentService).FullName, StringComparison.Ordinal);
        }
    }
}
