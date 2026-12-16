using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NexoBridge.Models;

namespace NexoBridge.Services
{
    /// <summary>
    /// Doręczenie faktur (KSeF + mail) w OSOBNYM PROCESIE - ten sam exe z flagą "--invoice-delivery-worker".
    ///
    /// Dlaczego: koordynator wysyłki e-Faktur w nexo (InsERT.Moria.Logistyka, KoordynatorWysylaniaEFaktur) trzyma dwa
    /// statyczne SemaphoreSlim tworzone raz na proces, a jego Dispose() przy zamknięciu sesji je niszczy. W jednym długo
    /// żyjącym procesie tylko pierwsza wysyłka po starcie działa, każda następna kończy się "Cannot access a disposed object
    /// ... SemaphoreSlim" (15.12.2026: FS 1584 przeszła, FS 1585 w kolejnej sesji już nie). Proces potomny ma świeży stan
    /// statyczny przy każdym zleceniu. Liczba logowań i licencji bez zmian - wcześniej każde zlecenie też logowało się od nowa.
    ///
    /// Protokół: zlecenie (z hasłem) idzie na stdin jako JSON; na stdout lecą linie postępu i na końcu wynik między
    /// znacznikami; na stderr - wpisy logu procesu potomnego, które rodzic przepisuje do swojego logu. Wszystko jako JSON
    /// z domyślnym escapowaniem (same znaki ASCII), więc strona kodowa konsoli nie psuje polskich znaków.
    /// </summary>
    internal static class InvoiceDeliveryWorkerProtocol
    {
        public const string WorkerFlag = "--invoice-delivery-worker";
        public const string ProgressPrefix = "###DELIVERY_PROGRESS###";
        public const string LogPrefix = "###DELIVERY_LOG###";
        public const string ResultStartMarker = "###DELIVERY_RESULT_START###";
        public const string ResultEndMarker = "###DELIVERY_RESULT_END###";

        /// <summary>Limit na jedno zlecenie: logowanie do Subiekta + do 90 s czekania na numer KSeF, wydruk PDF i mail na fakturę.
        /// Krótszy niż czekanie klasyfikatora (300 s + 150 s na fakturę), żeby most zdążył oddać wynik.</summary>
        public static TimeSpan Timeout(int invoiceCount) => TimeSpan.FromSeconds(240 + Math.Max(invoiceCount, 1) * 150);

        public static string ProgressLine(int percent, string message)
            => ProgressPrefix + percent + "|" + JsonSerializer.Serialize(message ?? string.Empty);

        public static bool TryParseProgress(string line, out int percent, out string message)
            => TryParse(line, ProgressPrefix, out percent, out message);

        public static string LogLine(LogLevel level, string text)
            => LogPrefix + (int)level + "|" + JsonSerializer.Serialize(text ?? string.Empty);

        public static bool TryParseLog(string line, out LogLevel level, out string text)
        {
            bool ok = TryParse(line, LogPrefix, out int number, out text);
            level = ok && Enum.IsDefined(typeof(LogLevel), number) ? (LogLevel)number : LogLevel.Information;
            return ok;
        }

        public static string ResultLine(InvoiceDeliveryReport report)
            => ResultStartMarker + JsonSerializer.Serialize(report) + ResultEndMarker;

        private static bool TryParse(string line, string prefix, out int number, out string text)
        {
            number = 0;
            text = null;
            if (line == null || !line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            int separator = line.IndexOf('|', prefix.Length);
            if (separator < 0 || !int.TryParse(line.AsSpan(prefix.Length, separator - prefix.Length), out number))
            {
                return false;
            }

            try
            {
                text = JsonSerializer.Deserialize<string>(line.Substring(separator + 1));
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    /// <summary>Strona rodzica: uruchamia proces potomny dla jednego zlecenia doręczenia i odbiera postęp, logi i wynik.</summary>
    public class InvoiceDeliveryProcessRunner
    {
        private readonly ILogger _logger;

        public InvoiceDeliveryProcessRunner(ILogger logger)
        {
            _logger = logger;
        }

        public async Task<InvoiceDeliveryReport> RunAsync(InvoiceDeliveryJob job, Action<int, string> raportujPostep, CancellationToken cancellationToken)
        {
            TimeSpan timeout = InvoiceDeliveryWorkerProtocol.Timeout(job.InvoiceIds?.Count ?? 0);
            (string fileName, string argsPrefix) = ResolveSelfLaunchCommand();
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = argsPrefix + InvoiceDeliveryWorkerProtocol.WorkerFlag,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            var stdout = new StringBuilder();
            using var process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null)
                {
                    return;
                }

                if (InvoiceDeliveryWorkerProtocol.TryParseProgress(e.Data, out int procent, out string wiadomosc))
                {
                    raportujPostep(procent, wiadomosc);
                    return;
                }

                lock (stdout)
                {
                    stdout.AppendLine(e.Data);
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null)
                {
                    return;
                }

                if (InvoiceDeliveryWorkerProtocol.TryParseLog(e.Data, out LogLevel poziom, out string tekst))
                {
                    _logger.Log(poziom, "[PROCES DORĘCZENIA] {Tekst}", tekst);
                }
                else if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    _logger.LogWarning("[PROCES DORĘCZENIA] {Linia}", e.Data);
                }
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            string zlecenieJson = JsonSerializer.Serialize(job, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            await process.StandardInput.WriteAsync(zlecenieJson);
            process.StandardInput.Close();

            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeoutCts.CancelAfter(timeout);
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException)
                {
                    TryKill(process);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }

                    _logger.LogError("[DORĘCZENIE] Zlecenie {JobId} przerwane po {Minuty:0} min.", job.JobId, timeout.TotalMinutes);
                    return Failed(job, $"Doręczenie trwało dłużej niż {timeout.TotalMinutes:0} min i zostało przerwane - stan faktur sprawdzi kolejny przebieg.");
                }
            }

            // Bez argumentu czeka też na dokończenie asynchronicznego czytania stdout/stderr.
            process.WaitForExit();

            string wynikJson = KadryListyPlacService.ExtractBetweenMarkers(
                stdout.ToString(), InvoiceDeliveryWorkerProtocol.ResultStartMarker, InvoiceDeliveryWorkerProtocol.ResultEndMarker);
            if (process.ExitCode != 0 || wynikJson == null)
            {
                return Failed(job, $"Proces doręczenia zakończył się kodem {process.ExitCode} bez wyniku - szczegóły w logu NexoBridge.");
            }

            try
            {
                InvoiceDeliveryReport report = JsonSerializer.Deserialize<InvoiceDeliveryReport>(wynikJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (report == null)
                {
                    return Failed(job, "Proces doręczenia zwrócił pusty wynik.");
                }

                report.JobId = job.JobId;
                return report;
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "[DORĘCZENIE] Zlecenie {JobId}: niepoprawny JSON wyniku procesu potomnego.", job.JobId);
                return Failed(job, $"Nie udało się odczytać wyniku procesu doręczenia: {ex.Message}");
            }
        }

        private static InvoiceDeliveryReport Failed(InvoiceDeliveryJob job, string message)
            => new InvoiceDeliveryReport { JobId = job.JobId, Status = "FAILED", Message = message };

        private static void TryKill(Process process)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* proces mógł już się zakończyć */ }
        }

        private static (string FileName, string ArgsPrefix) ResolveSelfLaunchCommand()
        {
            string processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath))
            {
                processPath = Process.GetCurrentProcess().MainModule?.FileName;
            }

            string fileNameOnly = Path.GetFileNameWithoutExtension(processPath ?? string.Empty);
            if (string.Equals(fileNameOnly, "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                string dllPath = Assembly.GetExecutingAssembly().Location;
                return (processPath, $"\"{dllPath}\" ");
            }

            return (processPath, string.Empty);
        }
    }

    /// <summary>Logger procesu potomnego: każdy wpis jako jedna linia protokołu na stderr (rodzic przepisuje ją do logu).</summary>
    internal sealed class InvoiceDeliveryWorkerLogger<T> : ILogger<T>
    {
        IDisposable ILogger.BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            string tekst = formatter(state, exception);
            if (exception != null)
            {
                tekst += Environment.NewLine + exception;
            }

            Console.Error.WriteLine(InvoiceDeliveryWorkerProtocol.LogLine(logLevel, tekst));
        }
    }
}
