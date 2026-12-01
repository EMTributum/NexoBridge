using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NexoBridge.Models;

namespace NexoBridge.Services
{
    /// <summary>
    /// Tworzy deklaracje ZUS i zaliczkę PIT jednej firmy w OSOBNYM PROCESIE (jak ZusOwnerContributionService - Sfera nie znosi
    /// wielokrotnego logowania w jednym długo żyjącym procesie). Proces potomny to ten sam exe z flagą
    /// "--deklaracje-client-worker"; dane (z hasłem) idą na stdin, wynik wraca jako JSON między znacznikami na stdout.
    /// Do logów nie trafiają hasło ani nazwiska - tylko baza, okres, status i liczby.
    /// </summary>
    public class KadryDeklaracjeService
    {
        /// <summary>Twardy limit na jedno zlecenie (jedna firma). Po nim proces potomny jest zabijany.</summary>
        public static readonly TimeSpan WorkerTimeout = TimeSpan.FromMinutes(15);

        private readonly ILogger _logger;

        public KadryDeklaracjeService(ILogger logger)
        {
            _logger = logger;
        }

        public async Task<KadryDeklaracjeResult> UtworzAsync(KadryDeklaracjeJob job, CancellationToken cancellationToken)
        {
            var request = new KadryDeklaracjeWorkerRequest
            {
                Username = job.Username,
                Password = job.Password,
                DatabaseName = job.DatabaseName,
                PeriodYear = job.PeriodYear,
                PeriodMonth = job.PeriodMonth,
            };

            KadryDeklaracjeResult result = await RunWorkerAsync(request, cancellationToken);
            result.JobId = job.JobId;
            result.FinishedAt = DateTimeOffset.Now;
            return result;
        }

        private static KadryDeklaracjeResult Failed(string code, string message)
            => new KadryDeklaracjeResult { Status = KadryDeklaracjeStatus.Failed, ErrorCode = code, Message = message };

        private async Task<KadryDeklaracjeResult> RunWorkerAsync(KadryDeklaracjeWorkerRequest request, CancellationToken cancellationToken)
        {
            string context = $"baza: {request.DatabaseName}, okres: {request.PeriodYear}-{request.PeriodMonth:00}";
            try
            {
                (string fileName, string argsPrefix) = ResolveSelfLaunchCommand();
                var startInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = argsPrefix + "--deklaracje-client-worker",
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };

                using (var process = new Process { StartInfo = startInfo })
                {
                    process.Start();

                    string requestJson = JsonSerializer.Serialize(request, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                    await process.StandardInput.WriteAsync(requestJson);
                    process.StandardInput.Close();

                    Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
                    Task<string> stderrTask = process.StandardError.ReadToEndAsync();

                    using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        timeoutCts.CancelAfter(WorkerTimeout);
                        try
                        {
                            await process.WaitForExitAsync(timeoutCts.Token);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            TryKill(process);
                            _logger.LogError("Tworzenie deklaracji ZUS i zaliczki PIT przerwane po {Minutes} min ({Context}).", WorkerTimeout.TotalMinutes, context);
                            return Failed(KadryDeklaracjeErrorCode.Timeout,
                                $"Tworzenie deklaracji trwało dłużej niż {WorkerTimeout.TotalMinutes:0} min i zostało przerwane. Sprawdź w Nexo, czy deklaracje powstały.");
                        }
                    }

                    string stdout = await stdoutTask;
                    string stderr = await stderrTask;
                    if (!string.IsNullOrWhiteSpace(stderr))
                    {
                        // stderr procesu potomnego zawiera tylko wyjątki techniczne (bez haseł).
                        _logger.LogWarning("Proces tworzący deklaracje ZUS i zaliczkę PIT ({Context}) zgłosił: {Stderr}", context, KadryDeklaracjeLogic.Truncate(stderr.Trim(), 2000));
                    }

                    if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                    {
                        return Failed(KadryDeklaracjeErrorCode.WorkerError, $"Proces tworzący deklaracje zakończył się kodem {process.ExitCode} bez wyniku.");
                    }

                    string resultJson = ExtractBetweenMarkers(stdout, global::NexoBridge.Program.PayrollWorkerResultStartMarker, global::NexoBridge.Program.PayrollWorkerResultEndMarker);
                    if (resultJson == null)
                    {
                        _logger.LogWarning("Tworzenie deklaracji ZUS i zaliczki PIT ({Context}): brak znaczników wyniku w stdout.", context);
                        return Failed(KadryDeklaracjeErrorCode.WorkerError, "Proces tworzący deklaracje nie zwrócił rozpoznawalnego wyniku.");
                    }

                    try
                    {
                        KadryDeklaracjeResult result = JsonSerializer.Deserialize<KadryDeklaracjeResult>(resultJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        if (result == null || string.IsNullOrEmpty(result.Status))
                        {
                            return Failed(KadryDeklaracjeErrorCode.WorkerError, "Proces tworzący deklaracje zwrócił pusty wynik.");
                        }

                        _logger.LogInformation("Tworzenie deklaracji ZUS i zaliczki PIT zakończone ({Context}): {Status}, utworzonych: {Created}, pominiętych: {Skipped}, błędów: {Failed}.",
                            context, result.Status, result.CreatedCount, result.SkippedCount, result.FailedCount);
                        return result;
                    }
                    catch (JsonException ex)
                    {
                        _logger.LogWarning(ex, "Tworzenie deklaracji ZUS i zaliczki PIT ({Context}): niepoprawny JSON wyniku.", context);
                        return Failed(KadryDeklaracjeErrorCode.WorkerError, $"Nie udało się odczytać wyniku procesu tworzącego deklaracje: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Nie udało się uruchomić procesu tworzącego deklaracje ZUS i zaliczkę PIT ({Context}).", context);
                return Failed(KadryDeklaracjeErrorCode.WorkerError, $"Nie udało się uruchomić procesu tworzącego deklaracje: {ex.GetBaseException().Message}");
            }
        }

        internal static string ExtractBetweenMarkers(string text, string startMarker, string endMarker)
        {
            if (string.IsNullOrEmpty(text)) return null;
            int startIndex = text.IndexOf(startMarker, StringComparison.Ordinal);
            if (startIndex < 0) return null;
            startIndex += startMarker.Length;
            int endIndex = text.IndexOf(endMarker, startIndex, StringComparison.Ordinal);
            if (endIndex < 0) return null;
            return text.Substring(startIndex, endIndex - startIndex);
        }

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
}
