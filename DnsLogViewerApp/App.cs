// ReSharper disable UnusedType.Global
// ReSharper disable UnusedMember.Global
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DnsServerCore.ApplicationCommon;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsLogViewerApp
{
    public enum LogLevel { Debug = 0, Info = 1, Notice = 2, Warn = 3, Error = 4 }

    public sealed class App : IDnsApplication, IDnsAppRecordRequestHandler
    {
        private IDnsServer? _dnsServer;
        private LogViewerConfig _config = new();
        private bool _disposed;

        // Separate ring buffers for clean in-memory isolation
        private readonly ConcurrentQueue<string> _dnsBuffer = new();
        private readonly ConcurrentQueue<string> _miscBuffer = new();

        private CancellationTokenSource? _tailCts;
        private Task? _tailTask;

        public string Description => "Splits and tails live DNS and Misc logs into continuous Web UI-friendly streams with automatic 2MB limit clipping guardrails.";

#pragma warning disable CA1822 // Interface implementations cannot be made static
        public string? ApplicationRecordDataTemplate => null;
#pragma warning restore CA1822

        public Task InitializeAsync(IDnsServer dnsServer, string? config)
        {
            _dnsServer = dnsServer;
            Log(LogLevel.Info, "Initializing Isolated Log Splitting Engine...");

            if (!string.IsNullOrWhiteSpace(config))
            {
                try { _config = JsonSerializer.Deserialize<LogViewerConfig>(config) ?? new LogViewerConfig(); }
                catch (Exception ex) { Log(LogLevel.Error, $"Config parse failed: {ex.Message}"); }
            }

            if (!Directory.Exists(_config.LogDirectory))
            {
                Log(LogLevel.Error, $"Target log directory does not exist: {_config.LogDirectory}. Core loop suspended.");
                return Task.CompletedTask;
            }

            _tailCts = new CancellationTokenSource();
            _tailTask = Task.Run(async () => await StartTailingLogsAsync(_tailCts.Token), _tailCts.Token);

            return Task.CompletedTask;
        }

        private void Log(LogLevel level, string message)
        {
            if (level >= (Enum.TryParse<LogLevel>(_config.LogLevelString, true, out var current) ? current : LogLevel.Info))
            {
                _dnsServer?.WriteLog($"[LogViewer {level.ToString().ToUpperInvariant()}] {message}");
            }
        }

        private async Task StartTailingLogsAsync(CancellationToken token)
        {
            string currentPath = "";
            FileStream? fs = null;
            StreamReader? reader = null;
            DateTime currentTrackingDate = DateTime.Today;

            string liveDnsPath = Path.Combine(_config.LogDirectory, "live_dns.log");
            string liveMiscPath = Path.Combine(_config.LogDirectory, "live_misc.log");

            // Clean up old instances of live files on startup to begin fresh
            try
            {
                if (File.Exists(liveDnsPath)) File.Delete(liveDnsPath);
                if (File.Exists(liveMiscPath)) File.Delete(liveMiscPath);
            }
            catch (Exception ex) { Log(LogLevel.Warn, $"Could not flush stale live logs on initialization: {ex.Message}"); }

            try
            {
                while (!token.IsCancellationRequested)
                {
                    DateTime today = DateTime.Today;

                    if (today != currentTrackingDate || fs == null || currentPath == "")
                    {
                        reader?.Dispose();
                        // ReSharper disable once MethodHasAsyncOverload
                        fs?.Dispose();

                        currentTrackingDate = today;
                        string fileName = $"{currentTrackingDate:yyyy-MM-dd}.log";
                        currentPath = Path.Combine(_config.LogDirectory, fileName);

                        Log(LogLevel.Notice, $"Rolling tracking worker target to fresh active log file: {currentPath}");

                        if (File.Exists(currentPath))
                        {
                            fs = new FileStream(currentPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                            reader = new StreamReader(fs, Encoding.UTF8);
                            fs.Seek(0, SeekOrigin.End);
                        }
                        else
                        {
                            fs = null;
                            reader = null;
                        }
                    }

                    if (reader != null && fs != null)
                    {
                        if (fs.Length < fs.Position)
                        {
                            Log(LogLevel.Warn, "Active log length shrunk unexpectedly. Resetting stream offset pointers.");
                            fs.Seek(0, SeekOrigin.Begin);
                        }

                        var batchedDns = new List<string>();
                        var batchedMisc = new List<string>();

                        while (await reader.ReadLineAsync(token) is { } line)
                        {
                            if (IsDnsEvent(line))
                            {
                                _dnsBuffer.Enqueue(line);
                                while (_dnsBuffer.Count > _config.MaxBufferLines) _dnsBuffer.TryDequeue(out _);
                                batchedDns.Add(line);
                            }
                            else
                            {
                                _miscBuffer.Enqueue(line);
                                while (_miscBuffer.Count > _config.MaxBufferLines) _miscBuffer.TryDequeue(out _);
                                batchedMisc.Add(line);
                            }
                        }

                        // Flush batched calculations to the file system sequentially via async overloads
                        if (batchedDns.Count > 0) await ProcessFileWritesAsync(liveDnsPath, batchedDns, _dnsBuffer, token);
                        if (batchedMisc.Count > 0) await ProcessFileWritesAsync(liveMiscPath, batchedMisc, _miscBuffer, token);
                    }

                    await Task.Delay(500, token);
                }
            }
            catch (OperationCanceledException) { /* Controlled shutdown */ }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Tailing daemon encountered a critical fault loop broken: {ex.Message}");
            }
            finally
            {
                reader?.Dispose();
                // ReSharper disable once MethodHasAsyncOverload
                fs?.Dispose();
            }
        }

        private static async Task ProcessFileWritesAsync(string filePath, List<string> newLines, ConcurrentQueue<string> buffer, CancellationToken token)
        {
            // Append incoming batch asynchronously
            await File.AppendAllLinesAsync(filePath, newLines, token);

            // 1.5MB hardcoded guardrail (1,572,864 bytes)
            var fileInfo = new FileInfo(filePath);
            if (fileInfo is { Exists: true, Length: > 1572864 })
            {
                // Truncate file immediately by overwriting with current trailing memory window
                await File.WriteAllLinesAsync(filePath, [.. buffer], token);
            }
        }

        private static bool IsDnsEvent(string line)
        {
            // Identify standard query logging protocols or query indicators
            return line.Contains("[UDP]", StringComparison.OrdinalIgnoreCase) ||
                   line.Contains("[TCP]", StringComparison.OrdinalIgnoreCase) ||
                   line.Contains("[DoH]", StringComparison.OrdinalIgnoreCase) ||
                   line.Contains("[DoT]", StringComparison.OrdinalIgnoreCase) ||
                   line.Contains("[DoQ]", StringComparison.OrdinalIgnoreCase) ||
                   line.Contains("QNAME:", StringComparison.OrdinalIgnoreCase);
        }

        // --- UPGRADED DNS TERMINAL SELECTOR COMMANDS ---
        public Task<DnsDatagram?> ProcessRequestAsync(DnsDatagram request, IPEndPoint remoteEp, DnsTransportProtocol protocol, bool isRecursionAllowed, string zoneName, string appRecordName, uint appRecordTtl, string appRecordData)
        {
            DnsQuestionRecord question = request.Question[0];
            string qname = question.Name.ToLowerInvariant();
            string appName = appRecordName.ToLowerInvariant();

            if (!qname.EndsWith("." + appName) || question.Type != DnsResourceRecordType.TXT)
                return Task.FromResult<DnsDatagram?>(null);

            string prefix = qname[..(qname.Length - appName.Length - 1)];

            int requestedLines = 10;
            string targetQueueSelector = "combined";

            // Syntax logic evaluator: e.g., "dns", "misc", "lines50.dns", "lines20.misc"
            if (prefix.Contains('.'))
            {
                var cmdParts = prefix.Split('.');
                targetQueueSelector = cmdParts[1];
                if (cmdParts[0].StartsWith("lines"))
                {
                    _ = int.TryParse(cmdParts[0][5..], out requestedLines);
                }
            }
            else
            {
                if (prefix.StartsWith("lines"))
                {
                    if (int.TryParse(prefix[5..], out requestedLines)) targetQueueSelector = "combined";
                }
                else if (prefix == "dns") { targetQueueSelector = "dns"; }
                else if (prefix == "misc") { targetQueueSelector = "misc"; }
                else if (prefix == "errors") { targetQueueSelector = "errors"; }
            }

            // Build out array selection profiles
            string[] logsSnapshot;
            if (targetQueueSelector == "dns")
            {
                logsSnapshot = [.. _dnsBuffer];
            }
            else if (targetQueueSelector == "misc")
            {
                logsSnapshot = [.. _miscBuffer];
            }
            else if (targetQueueSelector == "errors")
            {
                logsSnapshot = [.. _dnsBuffer.Concat(_miscBuffer)
                    .Where(line => line.Contains("[WARN]", StringComparison.OrdinalIgnoreCase) ||
                                   line.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase) ||
                                   line.Contains("exception", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(line => line)];
            }
            else
            {
                // Default fallback: interleaved unified time sort
                logsSnapshot = _dnsServer != null
                    ? [.. _dnsBuffer.Concat(_miscBuffer).OrderBy(l => l)]
                    : [.. _dnsBuffer.Concat(_miscBuffer)];
            }

            var finalLines = logsSnapshot.Skip(Math.Max(0, logsSnapshot.Length - requestedLines)).ToList();
            List<DnsResourceRecord> answers = [];

            if (finalLines.Count == 0)
            {
                answers.Add(new DnsResourceRecord(question.Name, DnsResourceRecordType.TXT, DnsClass.IN, appRecordTtl, new DnsTXTRecordData(["No records matched selector array values."])));
            }
            else
            {
                foreach (string line in finalLines)
                {
                    string sanitizedLine = line.Replace('\t', ' ').Trim();
                    var stringChunks = ChunkStringBytes(sanitizedLine);
                    answers.Add(new DnsResourceRecord(question.Name, DnsResourceRecordType.TXT, DnsClass.IN, appRecordTtl, new DnsTXTRecordData(stringChunks)));
                }
            }

            return Task.FromResult<DnsDatagram?>(new DnsDatagram(request.Identifier, true, request.OPCODE, true, false, request.RecursionDesired, isRecursionAllowed, false, false, DnsResponseCode.NoError, request.Question, [.. answers]));
        }

        private static List<string> ChunkStringBytes(string str)
        {
            List<string> chunks = [];
            int currentIndex = 0;
            while (currentIndex < str.Length)
            {
                int takeChars = Math.Min(250, str.Length - currentIndex);
                chunks.Add(str.Substring(currentIndex, takeChars));
                currentIndex += takeChars;
            }
            return chunks;
        }

        public void Dispose()
        {
            if (_disposed) return;

            Log(LogLevel.Info, "Shutting down log viewer application subsystem hooks...");
            _disposed = true;
            _tailCts?.Cancel();
            try { _tailTask?.GetAwaiter().GetResult(); } catch { /* Suppress cancellation runtime bubbling errors */ }
            _tailCts?.Dispose();
        }
    }

    #region Configuration Blueprint Model Mapping Data
    public class LogViewerConfig
    {
        [JsonPropertyName("log_directory")] public string LogDirectory { get; set; } = "/etc/dns/logs";
        [JsonPropertyName("max_buffer_lines")] public int MaxBufferLines { get; set; } = 500;
        [JsonPropertyName("log_level")] public string LogLevelString { get; set; } = "Info";
    }
    #endregion
}
