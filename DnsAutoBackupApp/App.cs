using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.ApplicationCommon;

namespace DnsAutoBackupApp
{
    public enum LogLevel
    {
        DEBUG = 0,
        INFO = 1,
        NOTICE = 2,
        WARN = 3,
        ERROR = 4
    }

    public sealed partial class App : IDnsApplication, IDisposable
    {
        private IDnsServer? _dnsServer;
        private BackupConfig _config = new();
        private HttpClient? _httpClient;
        private readonly Timer _schedulerTimer;
        private bool _disposed;
        private readonly object _backupLock = new();

        public string? Description => "Automates Technitium configuration backups with cron scheduling, PBS-style retention, and Healthchecks.io monitoring.";

#pragma warning disable CA1822 // Interface implementations cannot be made static
        public string? ApplicationRecordDataTemplate => null;
#pragma warning restore CA1822

        [GeneratedRegex(@"backup_(\d{8}_\d{6})\.zip")]
        private static partial Regex BackupFileRegex();

        public App()
        {
            _schedulerTimer = new Timer(SchedulerTimerCallback);
        }

        public Task InitializeAsync(IDnsServer dnsServer, string? config)
        {
            _dnsServer = dnsServer;
            _dnsServer.WriteLog("[Backup INFO] InitializeAsync() triggered. Starting backup daemon...");

            if (!string.IsNullOrWhiteSpace(config))
            {
                try { _config = JsonSerializer.Deserialize<BackupConfig>(config) ?? new BackupConfig(); }
                catch (Exception ex) { Log(LogLevel.ERROR, $"Config parse failed: {ex.Message}"); }
            }

            if (string.IsNullOrWhiteSpace(_config.ApiToken) || _config.ApiToken == "GENERATE_TOKEN_IN_WEB_UI")
            {
                Log(LogLevel.WARN, "API Token is missing or placeholder. Backup daemon suspended.");
                _schedulerTimer.Change(Timeout.Infinite, Timeout.Infinite);
                return Task.CompletedTask;
            }

            _httpClient?.Dispose();
            // The main client needs an infinite timeout for downloading massive blocklists/zones if configured
            _httpClient = new HttpClient { BaseAddress = new Uri(_config.ApiUrl), Timeout = Timeout.InfiniteTimeSpan };

            if (_config.BackupOnStart)
            {
                Log(LogLevel.NOTICE, "Backup-on-Start option enabled. Triggering initialization backup worker...");
                _ = Task.Run(async () => await RunBackupPipelineAsync());
            }

            ScheduleNextOccurrence();
            return Task.CompletedTask;
        }

        private void Log(LogLevel level, string message)
        {
            if (_config != null && level >= (Enum.TryParse<LogLevel>(_config.LogLevelString, true, out var current) ? current : LogLevel.INFO))
            {
                _dnsServer?.WriteLog($"[Backup {level.ToString().ToUpper()}] {message}");
            }
        }

        private void ScheduleNextOccurrence()
        {
            if (_disposed) return;

            try
            {
                DateTime now = DateTime.Now;
                DateTime nextRun = CronEngine.GetNextOccurrence(_config.CronSchedule, now);
                TimeSpan delay = nextRun - now;

                Log(LogLevel.INFO, $"Next scheduled backup calculated for: {nextRun:yyyy-MM-dd HH:mm:ss} (Sleeping for {delay.TotalHours:F2} hours)");
                _schedulerTimer.Change(delay, Timeout.InfiniteTimeSpan);
            }
            catch (Exception ex)
            {
                Log(LogLevel.ERROR, $"Failed to calculate next cron boundary scheduling loop killed: {ex.Message}");
                _schedulerTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        private async void SchedulerTimerCallback(object? state)
        {
            if (_disposed) return;
            try
            {
                Log(LogLevel.INFO, "Cron boundary hit. Executing scheduled backup...");
                await RunBackupPipelineAsync();
            }
            catch (Exception ex)
            {
                Log(LogLevel.ERROR, $"Error processing scheduled backup execution loop: {ex.Message}");
            }
            finally
            {
                ScheduleNextOccurrence();
            }
        }

        private async Task PingHealthchecksAsync(string status = "")
        {
            if (string.IsNullOrWhiteSpace(_config.HealthchecksPingUrl) || _httpClient == null) return;

            try
            {
                string targetUrl = _config.HealthchecksPingUrl.TrimEnd('/');
                if (status == "start") targetUrl += "/start";
                else if (status == "fail") targetUrl += "/fail";

                // Enforce a strict 10 second timeout for pinging external monitors
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var response = await _httpClient.GetAsync(targetUrl, cts.Token);

                if (response.IsSuccessStatusCode)
                    Log(LogLevel.DEBUG, $"Healthchecks.io ping successful: {targetUrl}");
                else
                    Log(LogLevel.WARN, $"Healthchecks.io ping returned unexpected status code: {response.StatusCode}");
            }
            catch (Exception ex)
            {
                Log(LogLevel.WARN, $"Failed to ping Healthchecks.io endpoint (Task continues): {ex.Message}");
            }
        }

        private async Task RunBackupPipelineAsync()
        {
            if (!Monitor.TryEnter(_backupLock))
            {
                Log(LogLevel.WARN, "A backup process is already running. Overlapping execution dropped.");
                return;
            }

            try
            {
                await PingHealthchecksAsync("start");

                if (!Directory.Exists(_config.BackupDirectory))
                {
                    Log(LogLevel.NOTICE, $"Configured directory missing. Creating filesystem tree: {_config.BackupDirectory}");
                    Directory.CreateDirectory(_config.BackupDirectory);
                }

                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string fileName = $"backup_{timestamp}.zip";
                string fullPath = Path.Combine(_config.BackupDirectory, fileName);

                string apiPath = BuildBackupQueryString();
                Log(LogLevel.DEBUG, $"Requesting download stream endpoint from: {apiPath}");

                using var response = await _httpClient!.GetAsync(apiPath, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode)
                {
                    Log(LogLevel.ERROR, $"Upstream backup engine rejected the download. Status: {response.StatusCode}");
                    await PingHealthchecksAsync("fail");
                    return;
                }

                // CA1261: Use 'await using' for asynchronous disposal
                await using var contentStream = await response.Content.ReadAsStreamAsync();
                await using var fileStream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true);

                await contentStream.CopyToAsync(fileStream);

                Log(LogLevel.NOTICE, $"Backup archive successfully written to disk: {fullPath} ({new FileInfo(fullPath).Length / 1024} KB)");

                PruneOldBackups();

                await PingHealthchecksAsync(); // Success ping
            }
            catch (Exception ex)
            {
                Log(LogLevel.ERROR, $"Backup pipeline crash: {ex.Message}");
                await PingHealthchecksAsync("fail");
            }
            finally
            {
                Monitor.Exit(_backupLock);
            }
        }

        private string BuildBackupQueryString()
        {
            var t = _config.Targets;
            return $"/api/settings/backup?token={_config.ApiToken}" +
                   $"&authConfig={(t.AuthConfig ? "true" : "false")}" +
                   $"&clusterConfig={(t.ClusterConfig ? "true" : "false")}" +
                   $"&webServiceSettings={(t.WebServiceSettings ? "true" : "false")}" +
                   $"&dnsSettings={(t.DnsSettings ? "true" : "false")}" +
                   $"&logSettings={(t.LogSettings ? "true" : "false")}" +
                   $"&zones={(t.Zones ? "true" : "false")}" +
                   $"&allowedZones={(t.AllowedZones ? "true" : "false")}" +
                   $"&blockedZones={(t.BlockedZones ? "true" : "false")}" +
                   $"&blockLists={(t.BlockLists ? "true" : "false")}" +
                   $"&apps={(t.Apps ? "true" : "false")}" +
                   $"&scopes={(t.Scopes ? "true" : "false")}" +
                   $"&stats={(t.Stats ? "true" : "false")}" +
                   $"&logs={(t.Logs ? "true" : "false")}";
        }

        private void PruneOldBackups()
        {
            try
            {
                var dirInfo = new DirectoryInfo(_config.BackupDirectory);
                var files = dirInfo.GetFiles("backup_*.zip")
                                   .Select(f => {
                                       var match = BackupFileRegex().Match(f.Name);
                                       if (match.Success && DateTime.TryParseExact(match.Groups[1].Value, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                                           return new { File = f, Time = dt };
                                       return null;
                                   })
                                   .Where(f => f != null)
                                   .OrderByDescending(f => f!.Time)
                                   .ToList();

                var keepList = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var r = _config.Retention;

                for (int i = 0; i < Math.Min(r.KeepLast, files.Count); i++)
                    keepList.Add(files[i]!.File.FullName);

                var hourlySeen = new Dictionary<string, int>();
                var dailySeen = new Dictionary<string, int>();
                var weeklySeen = new Dictionary<string, int>();
                var monthlySeen = new Dictionary<string, int>();
                var yearlySeen = new Dictionary<string, int>();

                var cal = CultureInfo.InvariantCulture.Calendar;

                foreach (var item in files)
                {
                    var dt = item!.Time;
                    string path = item.File.FullName;

                    string hourKey = dt.ToString("yyyy-MM-dd-HH");
                    if (!hourlySeen.ContainsKey(hourKey) && hourlySeen.Count < r.KeepHourly) { hourlySeen[hourKey] = 1; keepList.Add(path); }

                    string dayKey = dt.ToString("yyyy-MM-dd");
                    if (!dailySeen.ContainsKey(dayKey) && dailySeen.Count < r.KeepDaily) { dailySeen[dayKey] = 1; keepList.Add(path); }

                    int week = cal.GetWeekOfYear(dt, CalendarWeekRule.FirstFourDayWeek, DayOfWeek.Monday);
                    string weekKey = $"{dt.Year}-W{week}";
                    if (!weeklySeen.ContainsKey(weekKey) && weeklySeen.Count < r.KeepWeekly) { weeklySeen[weekKey] = 1; keepList.Add(path); }

                    string monthKey = dt.ToString("yyyy-MM");
                    if (!monthlySeen.ContainsKey(monthKey) && monthlySeen.Count < r.KeepMonthly) { monthlySeen[monthKey] = 1; keepList.Add(path); }

                    string yearKey = dt.ToString("yyyy");
                    if (!yearlySeen.ContainsKey(yearKey) && yearlySeen.Count < r.KeepYearly) { yearlySeen[yearKey] = 1; keepList.Add(path); }
                }

                int pruneCount = 0;
                foreach (var item in files)
                {
                    if (!keepList.Contains(item!.File.FullName))
                    {
                        Log(LogLevel.DEBUG, $"[PRUNE] Purging old file out of retention assignment context: {item.File.Name}");
                        item.File.Delete();
                        pruneCount++;
                    }
                }

                if (pruneCount > 0)
                    Log(LogLevel.NOTICE, $"Retention cleaner pass finished. Successfully purged {pruneCount} old archives.");
            }
            catch (Exception ex)
            {
                Log(LogLevel.ERROR, $"Retention cleaner sweep exception: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;

            if (_config?.BackupOnShutdown is true && _httpClient != null)
            {
                _dnsServer?.WriteLog("[Backup INFO] Backup-on-Shutdown triggered. Flushing final system state synchronously...");
                RunBackupPipelineAsync().GetAwaiter().GetResult();
            }

            _disposed = true;
            _schedulerTimer.Dispose();
            _httpClient?.Dispose();
        }
    }

    #region Self-Contained Lightweight Cron Processing Subsystem
    public static class CronEngine
    {
        public static DateTime GetNextOccurrence(string cronExpression, DateTime baseTime)
        {
            var fields = cronExpression.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 5) throw new ArgumentException("Invalid 5-field cron notation pattern.");

            DateTime check = baseTime.AddSeconds(-baseTime.Second).AddMilliseconds(-baseTime.Millisecond).AddMinutes(1);
            DateTime limit = check.AddYears(1);

            while (check < limit)
            {
                if (IsFieldMatch(fields[0], check.Minute, 0, 59) &&
                    MakeFieldMatchHour(fields[1], check.Hour) &&
                    IsFieldMatch(fields[2], check.Day, 1, 31) &&
                    IsFieldMatch(fields[3], check.Month, 1, 12) &&
                    IsFieldMatch(fields[4], (int)check.DayOfWeek, 0, 6))
                {
                    return check;
                }
                check = check.AddMinutes(1);
            }
            throw new InvalidOperationException("No execution boundary matched within a 1-year forward lookup limit window.");
        }

        private static bool MakeFieldMatchHour(string field, int hour) => IsFieldMatch(field, hour, 0, 23);

        private static bool IsFieldMatch(string field, int value, int min, int max)
        {
            if (field == "*") return true;

            var parts = field.Split(',');
            foreach (var part in parts)
            {
                if (part.Contains('/'))
                {
                    var steps = part.Split('/');
                    int step = int.Parse(steps[1]);
                    string rangeStr = steps[0];
                    int start = min, end = max;

                    if (rangeStr != "*")
                    {
                        if (rangeStr.Contains('-'))
                        {
                            var r = rangeStr.Split('-');
                            start = int.Parse(r[0]); end = int.Parse(r[1]);
                        }
                        else
                        {
                            start = int.Parse(rangeStr);
                        }
                    }
                    if (value >= start && value <= end && (value - start) % step == 0) return true;
                }
                else if (part.Contains('-'))
                {
                    var r = part.Split('-');
                    if (value >= int.Parse(r[0]) && value <= int.Parse(r[1])) return true;
                }
                else
                {
                    if (int.TryParse(part, out int exact) && exact == value) return true;
                }
            }
            return false;
        }
    }
    #endregion

    #region Data Transformation Models
    public class BackupConfig
    {
        [JsonPropertyName("api_token")] public string ApiToken { get; set; } = "GENERATE_TOKEN_IN_WEB_UI";
        [JsonPropertyName("api_url")] public string ApiUrl { get; set; } = "http://localhost:5380";
        [JsonPropertyName("cron_schedule")] public string CronSchedule { get; set; } = "0 * * * *";
        [JsonPropertyName("backup_directory")] public string BackupDirectory { get; set; } = "/var/backups";
        [JsonPropertyName("backup_on_start")] public bool BackupOnStart { get; set; } = true;
        [JsonPropertyName("backup_on_shutdown")] public bool BackupOnShutdown { get; set; } = true;
        [JsonPropertyName("healthchecks_ping_url")] public string HealthchecksPingUrl { get; set; } = "";
        [JsonPropertyName("log_level")] public string LogLevelString { get; set; } = "INFO";
        [JsonPropertyName("retention")] public RetentionConfig Retention { get; set; } = new();
        [JsonPropertyName("backup_targets")] public TargetConfig Targets { get; set; } = new();
    }

    public class RetentionConfig
    {
        [JsonPropertyName("keep_last")] public int KeepLast { get; set; } = 5;
        [JsonPropertyName("keep_hourly")] public int KeepHourly { get; set; } = 24;
        [JsonPropertyName("keep_daily")] public int KeepDaily { get; set; } = 7;
        [JsonPropertyName("keep_weekly")] public int KeepWeekly { get; set; } = 4;
        [JsonPropertyName("keep_monthly")] public int KeepMonthly { get; set; } = 12;
        [JsonPropertyName("keep_yearly")] public int KeepYearly { get; set; } = 1;
    }

    public class TargetConfig
    {
        [JsonPropertyName("auth_config")] public bool AuthConfig { get; set; } = true;
        [JsonPropertyName("cluster_config")] public bool ClusterConfig { get; set; } = false;
        [JsonPropertyName("web_service_settings")] public bool WebServiceSettings { get; set; } = true;
        [JsonPropertyName("dns_settings")] public bool DnsSettings { get; set; } = true;
        [JsonPropertyName("log_settings")] public bool LogSettings { get; set; } = true;
        [JsonPropertyName("zones")] public bool Zones { get; set; } = true;
        [JsonPropertyName("allowed_zones")] public bool AllowedZones { get; set; } = true;
        [JsonPropertyName("blocked_zones")] public bool BlockedZones { get; set; } = true;
        [JsonPropertyName("block_lists")] public bool BlockLists { get; set; } = false;
        [JsonPropertyName("apps")] public bool Apps { get; set; } = true;
        [JsonPropertyName("scopes")] public bool Scopes { get; set; } = true;
        [JsonPropertyName("stats")] public bool Stats { get; set; } = false;
        [JsonPropertyName("logs")] public bool Logs { get; set; } = false;
    }
    #endregion
}
