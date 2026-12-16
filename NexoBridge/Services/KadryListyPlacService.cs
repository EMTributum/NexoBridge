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
    /// Nalicza listy płac i rachunki jednej firmy w OSOBNYM PROCESIE (jak ZusOwnerContributionService - Sfera nie znosi
    /// wielokrotnego logowania w jednym długo żyjącym procesie). Proces potomny to ten sam exe z flagą
    /// "--listy-plac-client-worker"; dane (z hasłem) idą na stdin, wynik wraca jako JSON między znacznikami na stdout.
    /// Do logów nie trafiają hasło ani nazwiska - tylko baza, okres, status i liczby.
    /// </summary>
    public class KadryListyPlacService
    {
        /// <summary>Twardy limit na jedno naliczanie (jedna firma). Po nim proces potomny jest zabijany.</summary>
        public static readonly TimeSpan WorkerTimeout = TimeSpan.FromMinutes(15);

        private readonly ILogger _logger;

        public KadryListyPlacService(ILogger logger)
        {
            _logger = logger;
        }

        public async Task<KadryListyPlacResult> NaliczAsync(KadryListyPlacJob job, CancellationToken cancellationToken)
        {
            KadryListyPlacWorkerRequest request = BuildWorkerRequest(job);

            KadryListyPlacResult result = await RunWorkerAsync(request, cancellationToken);
            result.JobId = job.JobId;
            result.FinishedAt = DateTimeOffset.Now;
            return result;
        }

        internal static KadryListyPlacWorkerRequest BuildWorkerRequest(KadryListyPlacJob job)
        {
            return new KadryListyPlacWorkerRequest
            {
                Username = job.Username,
                Password = job.Password,
                DatabaseName = job.DatabaseName,
                PeriodYear = job.PeriodYear,
                PeriodMonth = job.PeriodMonth,
                IgnoreCalculationSchedule = job.IgnoreCalculationSchedule,
            };
        }

        private static KadryListyPlacResult Failed(string code, string message)
            => new KadryListyPlacResult { Status = KadryListyPlacStatus.Failed, ErrorCode = code, Message = message };

        private async Task<KadryListyPlacResult> RunWorkerAsync(KadryListyPlacWorkerRequest request, CancellationToken cancellationToken)
        {
            string context = $"baza: {request.DatabaseName}, okres: {request.PeriodYear}-{request.PeriodMonth:00}, " +
                $"terminy umów: {(request.IgnoreCalculationSchedule ? "pominięte ręcznie" : "zachowane")}";
            try
            {
                (string fileName, string argsPrefix) = ResolveSelfLaunchCommand();
                var startInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = argsPrefix + "--listy-plac-client-worker",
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
                            _logger.LogError("Naliczanie list płac przerwane po {Minutes} min ({Context}).", WorkerTimeout.TotalMinutes, context);
                            return Failed(KadryListyPlacErrorCode.Timeout,
                                $"Naliczanie trwało dłużej niż {WorkerTimeout.TotalMinutes:0} min i zostało przerwane. Sprawdź w Gratyfikancie, czy listy powstały.");
                        }
                    }

                    string stdout = await stdoutTask;
                    string stderr = await stderrTask;
                    if (!string.IsNullOrWhiteSpace(stderr))
                    {
                        // stderr procesu potomnego zawiera tylko wyjątki techniczne (bez haseł).
                        _logger.LogWarning("Proces naliczający listy płac ({Context}) zgłosił: {Stderr}", context, KadryListyPlacLogic.Truncate(stderr.Trim(), 2000));
                    }

                    if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                    {
                        return Failed(KadryListyPlacErrorCode.WorkerError, $"Proces naliczający zakończył się kodem {process.ExitCode} bez wyniku.");
                    }

                    string resultJson = ExtractBetweenMarkers(stdout, global::NexoBridge.Program.PayrollWorkerResultStartMarker, global::NexoBridge.Program.PayrollWorkerResultEndMarker);
                    if (resultJson == null)
                    {
                        _logger.LogWarning("Naliczanie list płac ({Context}): brak znaczników wyniku w stdout.", context);
                        return Failed(KadryListyPlacErrorCode.WorkerError, "Proces naliczający nie zwrócił rozpoznawalnego wyniku.");
                    }

                    try
                    {
                        KadryListyPlacResult result = JsonSerializer.Deserialize<KadryListyPlacResult>(resultJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        if (result == null || string.IsNullOrEmpty(result.Status))
                        {
                            return Failed(KadryListyPlacErrorCode.WorkerError, "Proces naliczający zwrócił pusty wynik.");
                        }

                        _logger.LogInformation("Naliczanie list płac zakończone ({Context}): {Status}, list: {Lists}, naliczonych: {Succeeded}, błędów: {Failures}.",
                            context, result.Status, result.Lists.Count, result.SucceededCount, result.Failures.Count);
                        return result;
                    }
                    catch (JsonException ex)
                    {
                        _logger.LogWarning(ex, "Naliczanie list płac ({Context}): niepoprawny JSON wyniku.", context);
                        return Failed(KadryListyPlacErrorCode.WorkerError, $"Nie udało się odczytać wyniku procesu naliczającego: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Nie udało się uruchomić procesu naliczającego listy płac ({Context}).", context);
                return Failed(KadryListyPlacErrorCode.WorkerError, $"Nie udało się uruchomić procesu naliczającego: {ex.GetBaseException().Message}");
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
