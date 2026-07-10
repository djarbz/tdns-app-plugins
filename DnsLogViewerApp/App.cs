// ReSharper disable UnusedType.Global
// ReSharper disable UnusedMember.Global
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DnsServerCore.ApplicationCommon;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsLogViewerApp
{
    public enum LogLevel { Debug = 0, Info = 1, Notice = 2, Warn = 3, Error = 4 }

    public sealed partial class App : IDnsApplication, IDnsAppRecordRequestHandler
    {
        private IDnsServer? _dnsServer;
        private LogViewerConfig _config = new();
        private bool _disposed;

        // Dynamic concurrent map to hold unlimited isolated log category ring buffers
        private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _buffers = new(StringComparer.OrdinalIgnoreCase);

        private CancellationTokenSource? _tailCts;
        private Task? _tailTask;

        public string Description => "Splits and tails live logs dynamically (DNS, DHCP, WEB, Apps) into continuous UI-friendly streams with 2MB clipping guardrails.";

#pragma warning disable CA1822 // Interface implementations cannot be made static
        public string? ApplicationRecordDataTemplate => null;
#pragma warning restore CA1822

        [GeneratedRegex(@"DNS App \[([^\]]+)\]:")]
        private static partial Regex AppLogRegex();

        public Task InitializeAsync(IDnsServer dnsServer, string? config)
        {
            _dnsServer = dnsServer;
            Log(LogLevel.Info, "Initializing Dynamic Log Splitting Engine...");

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

            // Purge old live fragment files to prevent ghost data on restart
            try
            {
                foreach (string file in Directory.GetFiles(_config.LogDirectory, "live_*.log"))
                {
                    File.Delete(file);
                }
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

                        var batchedWrites = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                        while (await reader.ReadLineAsync(token) is { } line)
                        {
                            string categoryKey = RouteLogLine(line);

                            var buffer = _buffers.GetOrAdd(categoryKey, _ => new ConcurrentQueue<string>());
                            buffer.Enqueue(line);

                            while (buffer.Count > _config.MaxBufferLines)
                                buffer.TryDequeue(out _);

                            if (!batchedWrites.TryGetValue(categoryKey, out var list))
                            {
                                list = [];
                                batchedWrites[categoryKey] = list;
                            }
                            list.Add(line);
                        }

                        // Flush dynamically built category batches to parallel disk files
                        foreach (var kvp in batchedWrites)
                        {
                            string path = Path.Combine(_config.LogDirectory, $"live_{kvp.Key}.log");
                            await ProcessFileWritesAsync(path, kvp.Value, _buffers[kvp.Key], token);
                        }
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

        private static string RouteLogLine(string line)
        {
            if (AppLogRegex().Match(line) is { Success: true } match)
            {
                string cleanAppName = match.Groups[1].Value.ToLowerInvariant().Replace(" ", "-").Replace("_", "-");
                return $"app-{cleanAppName}";
            }

            if (line.Contains("DHCP Server", StringComparison.OrdinalIgnoreCase) || line.Contains("BOOTP", StringComparison.OrdinalIgnoreCase))
                return "dhcp";

            if (line.Contains("[HTTP]", StringComparison.OrdinalIgnoreCase) || line.Contains("Web Service", StringComparison.OrdinalIgnoreCase))
                return "web";

            if (line.Contains("[UDP]", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("[TCP]", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("[DoH]", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("[DoT]", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("[DoQ]", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("QNAME:", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("DNS Server", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("zone", StringComparison.OrdinalIgnoreCase))
                return "dns";

            return "misc";
        }

        private static async Task ProcessFileWritesAsync(string filePath, List<string> newLines, ConcurrentQueue<string> buffer, CancellationToken token)
        {
            await File.AppendAllLinesAsync(filePath, newLines, token);

            // 1.5MB hardcoded guardrail (1,572,864 bytes)
            var fileInfo = new FileInfo(filePath);
            if (fileInfo is { Exists: true, Length: > 1572864 })
            {
                await File.WriteAllLinesAsync(filePath, [.. buffer], token);
            }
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

            if (prefix.Contains('.'))
            {
                var cmdParts = prefix.Split('.');
                if (cmdParts[0].StartsWith("lines") && int.TryParse(cmdParts[0][5..], out int parsed))
                    requestedLines = parsed;
                targetQueueSelector = cmdParts[1];
            }
            else
            {
                if (prefix.StartsWith("lines") && int.TryParse(prefix[5..], out int parsed))
                {
                    requestedLines = parsed;
                }
                else if (prefix != "tail")
                {
                    targetQueueSelector = prefix;
                }
            }

            string[] logsSnapshot;
            if (targetQueueSelector == "combined")
            {
                logsSnapshot = [.. _buffers.Values.SelectMany(q => q).OrderBy(l => l)];
            }
            else if (targetQueueSelector == "errors")
            {
                logsSnapshot = [.. _buffers.Values.SelectMany(q => q)
                    .Where(line => line.Contains("[WARN]", StringComparison.OrdinalIgnoreCase) ||
                                   line.Contains("[ERROR]", StringComparison.OrdinalIgnoreCase) ||
                                   line.Contains("exception", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(line => line)];
            }
            else if (_buffers.TryGetValue(targetQueueSelector, out var queue))
            {
                logsSnapshot = [.. queue];
            }
            else
            {
                logsSnapshot = [];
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
