using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.ApplicationCommon;
using TechnitiumLibrary.Net.Dns;
using TechnitiumLibrary.Net.Dns.ResourceRecords;

namespace DnsMacRecordsApp
{
    public enum LogLevel
    {
        DEBUG = 0,
        INFO = 1,
        NOTICE = 2,
        WARN = 3,
        ERROR = 4
    }

    public sealed partial class App : IDnsApplication, IDnsAppRecordRequestHandler, IDisposable
    {
        private IDnsServer? _dnsServer;
        private MacTrackerConfig _config = new();
        private HttpClient? _httpClient;

        private readonly Dictionary<string, string> _ouiDatabase = new(StringComparer.OrdinalIgnoreCase);

        private readonly Timer _syncTimer;
        private bool _disposed;
        private bool _isLoadingOui;

        private string? _apiUsername;

        // In-Memory Cache for the Dynamic App Record Interceptor
        private List<DhcpLeaseItem> _leases = [];
        private Dictionary<string, string> _scopeNetworkToName = [];

        public string? Description => "Automated background sync mapping DHCP MAC addresses to DNS zones, with dynamic APP record lookup support.";

#pragma warning disable CA1822 // Interface implementations cannot be made static
        public string? ApplicationRecordDataTemplate => null;
#pragma warning restore CA1822

        [GeneratedRegex(@"MAC:\s*([0-9A-Fa-f:-]+)")]
        private static partial Regex MacCommentRegex();

        public App()
        {
            _syncTimer = new Timer(SyncTimerCallback);
        }

        public Task InitializeAsync(IDnsServer dnsServer, string? config)
        {
            _dnsServer = dnsServer;
            _dnsServer.WriteLog("[MacTracker INFO] InitializeAsync() triggered. Booting up plugin...");

            if (string.IsNullOrWhiteSpace(config))
            {
                _config = new MacTrackerConfig { LogLevelString = "INFO" };
                Log(LogLevel.WARN, "No config provided by UI. Loaded defaults with INFO log level forcefully enabled.");
            }
            else
            {
                try { _config = JsonSerializer.Deserialize<MacTrackerConfig>(config) ?? new MacTrackerConfig(); }
                catch (Exception ex) {
                    _config = new MacTrackerConfig { LogLevelString = "INFO" };
                    Log(LogLevel.ERROR, $"Config parsing failed, falling back to defaults. Error: {ex.Message}");
                }
            }

            if (string.IsNullOrWhiteSpace(_config.ApiToken) || _config.ApiToken == "GENERATE_TOKEN_IN_WEB_UI")
            {
                Log(LogLevel.WARN, "API Token is missing or set to default. The sync loop will remain suspended until a valid API Token is provided and saved.");
                _syncTimer.Change(Timeout.Infinite, Timeout.Infinite);
                return Task.CompletedTask;
            }

            Log(LogLevel.DEBUG, $"Initializing HttpClient for API URL: {_config.ApiUrl}");
            _httpClient?.Dispose();
            _httpClient = new HttpClient { BaseAddress = new Uri(_config.ApiUrl) };

            if (!_isLoadingOui && _ouiDatabase.Count == 0)
            {
                Log(LogLevel.DEBUG, "Spawning background task to load OUI Database...");
                _isLoadingOui = true;
                _ = Task.Run(async () => await LoadOuiDatabaseAsync());
            }

            Log(LogLevel.DEBUG, "Starting Sync Timer (Immediate fire first)...");
            _syncTimer.Change(0, Timeout.Infinite);

            Log(LogLevel.INFO, "Plugin initialization complete.");
            return Task.CompletedTask;
        }

        private LogLevel GetCurrentLogLevel()
        {
            if (Enum.TryParse<LogLevel>(_config?.LogLevelString, true, out var level))
                return level;

            return LogLevel.INFO;
        }

        private void Log(LogLevel level, string message)
        {
            if (level >= GetCurrentLogLevel())
            {
                _dnsServer?.WriteLog($"[MacTracker {level.ToString().ToUpper()}] {message}");
            }
        }

        private async void SyncTimerCallback(object? state)
        {
            if (_disposed) return;
            try
            {
                Log(LogLevel.DEBUG, "--- SYNC TIMER TICK STARTED ---");
                await SyncDhcpDataAsync();
                Log(LogLevel.DEBUG, "--- SYNC TIMER TICK FINISHED ---");
            }
            catch (Exception ex)
            {
                Log(LogLevel.ERROR, $"Synchronization failed on this tick: {ex.Message}\n{ex.StackTrace}");
            }
            finally
            {
                if (!_disposed && _config != null)
                {
                    Log(LogLevel.DEBUG, $"Rescheduling next tick in {_config.SyncIntervalSeconds} seconds.");
                    _syncTimer.Change(TimeSpan.FromSeconds(_config.SyncIntervalSeconds), Timeout.InfiniteTimeSpan);
                }
            }
        }

        private async Task SyncDhcpDataAsync()
        {
            if (_httpClient == null || _dnsServer == null) return;

            if (string.IsNullOrEmpty(_apiUsername))
            {
                var sessionResp = await _httpClient.GetAsync($"/api/user/session/get?token={_config.ApiToken}");
                if (sessionResp.IsSuccessStatusCode)
                {
                    var sessionData = await sessionResp.Content.ReadFromJsonAsync<SessionApiResponse>();
                    _apiUsername = sessionData?.Response?.Username;
                    Log(LogLevel.DEBUG, $"Plugin authenticated as limited user: '{_apiUsername}'");
                }
            }

            Log(LogLevel.DEBUG, "Fetching DHCP Scopes via API...");
            var scopesResp = await _httpClient.GetAsync($"/api/dhcp/scopes/list?token={_config.ApiToken}");
            if (scopesResp.IsSuccessStatusCode)
            {
                var scopesData = await scopesResp.Content.ReadFromJsonAsync<DhcpScopesApiResponse>();
                if (scopesData?.Status == "ok" && scopesData.Response?.Scopes != null)
                {
                    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var scope in scopesData.Response.Scopes)
                    {
                        if (!string.IsNullOrEmpty(scope.NetworkAddress) && !string.IsNullOrEmpty(scope.Name))
                            map[scope.NetworkAddress] = scope.Name;
                    }
                    _scopeNetworkToName = map;
                }
            }

            Log(LogLevel.DEBUG, "Fetching DHCP Leases via API...");
            var leasesResp = await _httpClient.GetAsync($"/api/dhcp/leases/list?token={_config.ApiToken}");
            if (!leasesResp.IsSuccessStatusCode)
            {
                Log(LogLevel.ERROR, $"DHCP Leases API request failed with status: {leasesResp.StatusCode}");
                return;
            }

            var leasesData = await leasesResp.Content.ReadFromJsonAsync<DhcpLeasesApiResponse>();
            if (leasesData?.Status != "ok" || leasesData.Response?.Leases == null)
            {
                Log(LogLevel.WARN, "DHCP API returned OK, but payload was invalid or contained no leases.");
                return;
            }

            _leases = [.. leasesData.Response.Leases.Where(l => !string.IsNullOrEmpty(l.HardwareAddress))];
            Log(LogLevel.INFO, $"Cached {_leases.Count} active leases. Dynamic App Record interceptor is ready.");

            if (_config.EnableZoneSync)
            {
                await ReconcileZonesAsync(_leases);
            }
            else
            {
                Log(LogLevel.DEBUG, "Zone Sync is disabled in config. Skipping physical record reconciliation.");
            }
        }

        private async Task ReconcileZonesAsync(IReadOnlyList<DhcpLeaseItem> activeLeases)
        {
            List<string> managedZones = [_config.BaseDomain];
            if (_config.SeparateRandomZone) managedZones.Add(_config.RandomMacZone);

            if (_config.CreateZones)
            {
                foreach (var zone in managedZones)
                {
                    await CreateZoneWithPermissionsAsync(zone);
                }
            }

            var existingRecords = new List<DnsRecordItem>();
            foreach (var zone in managedZones)
            {
                Log(LogLevel.DEBUG, $"Querying existing DNS records in zone: {zone}");
                var zoneResp = await _httpClient!.GetAsync($"/api/zones/records/get?token={_config.ApiToken}&domain={zone}&listZone=true");
                if (zoneResp.IsSuccessStatusCode)
                {
                    var zoneData = await zoneResp.Content.ReadFromJsonAsync<ZoneRecordsApiResponse>();
                    if (zoneData?.Status == "ok" && zoneData.Response?.Records != null)
                        existingRecords.AddRange(zoneData.Response.Records.Where(r => r.Type == "A" && r.Comments?.Contains("MAC:") is true));
                }
            }

            var processedDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var lease in activeLeases)
            {
                string cleanMac = lease.HardwareAddress!.Replace(":", "").Replace("-", "").ToUpperInvariant();
                if (cleanMac.Length != 12 || string.IsNullOrEmpty(lease.IpAddress)) continue;

                bool isRandom = IsRandomizedMac(cleanMac);
                string oui = cleanMac[..6];
                string nic = cleanMac.Substring(6, 6);
                string vendor = GetVendor(lease.HardwareAddress);

                string timestamp = GetFormattedTimestamp(_config.Timezone);
                string hostName = string.IsNullOrWhiteSpace(lease.Name) ? "NONE" : lease.Name;
                string expectedComment = $"MAC: {lease.HardwareAddress}\nVendor: {vendor}\nHost: {hostName}\nUpdated: {timestamp}";

                // 1. Process Base Domain (Always generated)
                string baseFqdn = $"{oui}.{nic}.{_config.BaseDomain}";
                processedDomains.Add(baseFqdn);
                await ProcessARecordAsync(_config.BaseDomain, baseFqdn, lease, expectedComment, existingRecords);

                // Tie the PTR uniquely to the persistent Base Domain FQDN path
                await ManagePtrRecordAsync(lease.IpAddress, baseFqdn, expectedComment);

                // 2. Process Random Domain (Additionally generated, if enabled)
                if (isRandom && _config.SeparateRandomZone)
                {
                    string randomFqdn = $"{nic}.{_config.RandomMacZone}";
                    processedDomains.Add(randomFqdn);
                    await ProcessARecordAsync(_config.RandomMacZone, randomFqdn, lease, expectedComment, existingRecords);
                }
            }

            foreach (var oldRecord in existingRecords)
            {
                if (!processedDomains.Contains(oldRecord.Name))
                {
                    var macMatch = MacCommentRegex().Match(oldRecord.Comments ?? "");
                    if (macMatch.Success)
                    {
                        Log(LogLevel.NOTICE, $"[DELETE] Removing stale A record: {oldRecord.Name}");
                        string targetZone = managedZones.FirstOrDefault(z => oldRecord.Name.EndsWith(z, StringComparison.OrdinalIgnoreCase)) ?? _config.BaseDomain;

                        await DeleteDnsRecordAsync(targetZone, oldRecord.Name, "A", oldRecord.Value!);

                        if (_config.CreatePtr && oldRecord.Value != null)
                        {
                            await DeleteDnsRecordAsync(GetReverseZoneName(oldRecord.Value), GetReverseDomainName(oldRecord.Value), "PTR", oldRecord.Name);
                        }
                    }
                }
            }
        }

        private async Task ProcessARecordAsync(string targetZone, string fqdn, DhcpLeaseItem lease, string comment, List<DnsRecordItem> existingRecords)
        {
            var match = existingRecords.FirstOrDefault(r => r.Name.Equals(fqdn, StringComparison.OrdinalIgnoreCase));

            if (match == null)
            {
                Log(LogLevel.NOTICE, $"[INSERT] Creating new 'A' record for {fqdn} -> {lease.IpAddress}");
                await AddDnsRecordAsync(targetZone, fqdn, "A", lease.IpAddress!, comment);
            }
            else if (match.Value != lease.IpAddress || match.Comments?.StartsWith($"MAC: {lease.HardwareAddress}") is not true)
            {
                Log(LogLevel.NOTICE, $"[UPDATE] Modifying record for {fqdn} -> {lease.IpAddress}");
                await AddDnsRecordAsync(targetZone, fqdn, "A", lease.IpAddress!, comment);
            }
        }

        private async Task CreateZoneWithPermissionsAsync(string zone)
        {
            var createResp = await _httpClient!.GetAsync($"/api/zones/create?token={_config.ApiToken}&zone={zone}&type=Primary");
            if (createResp.IsSuccessStatusCode)
            {
                var createData = await createResp.Content.ReadFromJsonAsync<GenericApiResponse>();
                if (createData?.Status == "ok")
                {
                    Log(LogLevel.NOTICE, $"Automatically created zone: {zone}");

                    if (!string.IsNullOrEmpty(_apiUsername))
                    {
                        var permResp = await _httpClient.GetAsync($"/api/zones/permissions/set?token={_config.ApiToken}&zone={zone}&userPermissions={_apiUsername}|true|true|true");
                        if (permResp.IsSuccessStatusCode)
                        {
                            Log(LogLevel.DEBUG, $"Self-granted View/Modify/Delete permissions for new zone '{zone}'.");
                        }
                    }
                }
            }
        }

        // --- THE DNS REQUEST INTERCEPTOR ---
        public Task<DnsDatagram?> ProcessRequestAsync(DnsDatagram request, IPEndPoint remoteEP, DnsTransportProtocol protocol, bool isRecursionAllowed, string zoneName, string appRecordName, uint appRecordTtl, string appRecordData)
        {
            DnsQuestionRecord question = request.Question[0];
            string qname = question.Name.ToLowerInvariant();
            string appName = appRecordName.ToLowerInvariant();

            if (qname.Length <= appName.Length || !qname.EndsWith("." + appName))
                return Task.FromResult<DnsDatagram?>(null);

            string prefix = qname[..(qname.Length - appName.Length - 1)];
            List<DnsResourceRecord> answers = [];
            bool handled = false;

            if (question.Type == DnsResourceRecordType.TXT)
            {
                if (prefix == "all")
                {
                    handled = true;
                    foreach (var lease in _leases)
                    {
                        string host = string.IsNullOrWhiteSpace(lease.Name) ? "NONE" : lease.Name;
                        string vendor = GetVendor(lease.HardwareAddress);
                        string txtLine = $"{lease.HardwareAddress} {lease.IpAddress} {host} {vendor}";
                        answers.Add(new DnsResourceRecord(question.Name, DnsResourceRecordType.TXT, DnsClass.IN, appRecordTtl, new DnsTXTRecordData(txtLine)));
                    }
                }
                else if (prefix == "alljson")
                {
                    handled = true;
                    foreach (var lease in _leases)
                    {
                        string jsonLine = JsonSerializer.Serialize(new {
                            mac = lease.HardwareAddress,
                            ip = lease.IpAddress,
                            host = string.IsNullOrWhiteSpace(lease.Name) ? "NONE" : lease.Name,
                            vendor = GetVendor(lease.HardwareAddress),
                            scope = lease.Scope
                        });
                        answers.Add(new DnsResourceRecord(question.Name, DnsResourceRecordType.TXT, DnsClass.IN, appRecordTtl, new DnsTXTRecordData(jsonLine)));
                    }
                }
                else if (prefix.EndsWith(".json"))
                {
                    string network = prefix[..^5];
                    if (_scopeNetworkToName.TryGetValue(network, out string? scopeName))
                    {
                        handled = true;
                        foreach (var lease in _leases.Where(l => l.Scope == scopeName))
                        {
                            string jsonLine = JsonSerializer.Serialize(new {
                                mac = lease.HardwareAddress,
                                ip = lease.IpAddress,
                                host = string.IsNullOrWhiteSpace(lease.Name) ? "NONE" : lease.Name,
                                vendor = GetVendor(lease.HardwareAddress),
                                scope = lease.Scope
                            });
                            answers.Add(new DnsResourceRecord(question.Name, DnsResourceRecordType.TXT, DnsClass.IN, appRecordTtl, new DnsTXTRecordData(jsonLine)));
                        }
                    }
                }
                else if (_scopeNetworkToName.TryGetValue(prefix, out string? scopeName))
                {
                    handled = true;
                    foreach (var lease in _leases.Where(l => l.Scope == scopeName))
                    {
                        string host = string.IsNullOrWhiteSpace(lease.Name) ? "NONE" : lease.Name;
                        string vendor = GetVendor(lease.HardwareAddress);
                        string txtLine = $"{lease.HardwareAddress} {lease.IpAddress} {host} {vendor}";
                        answers.Add(new DnsResourceRecord(question.Name, DnsResourceRecordType.TXT, DnsClass.IN, appRecordTtl, new DnsTXTRecordData(txtLine)));
                    }
                }

                if (handled && answers.Count == 0)
                {
                    answers.Add(new DnsResourceRecord(question.Name, DnsResourceRecordType.TXT, DnsClass.IN, appRecordTtl, new DnsTXTRecordData("No records found")));
                }
            }
            else if (question.Type == DnsResourceRecordType.A || question.Type == DnsResourceRecordType.AAAA)
            {
                string cleanMac = prefix.Replace(":", "").Replace("-", "").ToUpperInvariant();
                var lease = _leases.FirstOrDefault(l => l.HardwareAddress?.Replace(":", "").Replace("-", "").ToUpperInvariant() == cleanMac);

                if (lease != null && IPAddress.TryParse(lease.IpAddress, out IPAddress? ip))
                {
                    if (question.Type == DnsResourceRecordType.A && ip.AddressFamily == AddressFamily.InterNetwork)
                    {
                        answers.Add(new DnsResourceRecord(question.Name, DnsResourceRecordType.A, DnsClass.IN, appRecordTtl, new DnsARecordData(ip)));
                        handled = true;
                    }
                    else if (question.Type == DnsResourceRecordType.AAAA && ip.AddressFamily == AddressFamily.InterNetworkV6)
                    {
                        answers.Add(new DnsResourceRecord(question.Name, DnsResourceRecordType.AAAA, DnsClass.IN, appRecordTtl, new DnsAAAARecordData(ip)));
                        handled = true;
                    }
                }
            }

            if (answers.Count > 0)
            {
                Log(LogLevel.DEBUG, $"Intercepted query for {qname}. Returning {answers.Count} dynamically generated responses.");
                return Task.FromResult<DnsDatagram?>(new DnsDatagram(request.Identifier, true, request.OPCODE, true, false, request.RecursionDesired, isRecursionAllowed, false, false, DnsResponseCode.NoError, request.Question, [.. answers]));
            }

            if (handled)
            {
                return Task.FromResult<DnsDatagram?>(new DnsDatagram(request.Identifier, true, request.OPCODE, true, false, request.RecursionDesired, isRecursionAllowed, false, false, DnsResponseCode.NoError, request.Question, []));
            }

            Log(LogLevel.DEBUG, $"Intercepted query for {qname} but found no mapping. Returning NXDOMAIN.");
            return Task.FromResult<DnsDatagram?>(new DnsDatagram(request.Identifier, true, request.OPCODE, true, false, request.RecursionDesired, isRecursionAllowed, false, false, DnsResponseCode.NxDomain, request.Question));
        }

        private async Task ManagePtrRecordAsync(string ipAddress, string fqdn, string comment)
        {
            if (!_config.CreatePtr) return;
            string ptrZone = GetReverseZoneName(ipAddress);
            string ptrDomain = GetReverseDomainName(ipAddress);

            // Explicitly verify the existing PTR to prevent unneeded overwrites
            var getResp = await _httpClient!.GetAsync($"/api/zones/records/get?token={_config.ApiToken}&domain={ptrDomain}&type=PTR");
            if (getResp.IsSuccessStatusCode)
            {
                var getData = await getResp.Content.ReadFromJsonAsync<ZoneRecordsApiResponse>();
                var existingPtr = getData?.Response?.Records?.FirstOrDefault(r => r.Type == "PTR");

                if (existingPtr?.Value?.Equals(fqdn, StringComparison.OrdinalIgnoreCase) is true)
                {
                    Log(LogLevel.DEBUG, $"PTR for {ipAddress} already correctly points to {fqdn}. Skipping.");
                    return;
                }
            }

            if (_config.CreateZones)
            {
                await CreateZoneWithPermissionsAsync(ptrZone);
            }

            Log(LogLevel.NOTICE, $"[PTR UPDATE] Setting PTR for {ipAddress} -> {fqdn}");
            await AddDnsRecordAsync(ptrZone, ptrDomain, "PTR", fqdn, comment);
        }

        private async Task AddDnsRecordAsync(string zone, string domain, string type, string value, string comment)
        {
            string valueParam = type == "A" ? "ipAddress" : "ptrName";
            var url = $"/api/zones/records/add?token={_config.ApiToken}&zone={zone}&domain={domain}&type={type}&{valueParam}={value}&comments={Uri.EscapeDataString(comment)}&ttl=3600&overwrite=true";
            var response = await _httpClient!.GetAsync(url);
            if (!response.IsSuccessStatusCode) Log(LogLevel.WARN, $"API POST Failed ({response.StatusCode}) for [ADD] {domain} -> {value}");
        }

        private async Task DeleteDnsRecordAsync(string zone, string domain, string type, string value)
        {
            string valueParam = type == "A" ? "ipAddress" : "ptrName";
            var url = $"/api/zones/records/delete?token={_config.ApiToken}&zone={zone}&domain={domain}&type={type}&{valueParam}={value}";
            var response = await _httpClient!.GetAsync(url);
            if (!response.IsSuccessStatusCode) Log(LogLevel.WARN, $"API POST Failed ({response.StatusCode}) for [DELETE] {domain} -> {value}");
        }

        private string GetVendor(string? macAddress)
        {
            if (string.IsNullOrWhiteSpace(macAddress)) return "UNKNOWN";
            string cleanMac = macAddress.Replace(":", "").Replace("-", "").ToUpperInvariant();
            if (cleanMac.Length < 12) return "UNKNOWN";

            if (IsRandomizedMac(cleanMac)) return "PRIVATE";

            string oui = cleanMac[..6];
            return _ouiDatabase.TryGetValue(oui, out var vendor) ? vendor : "UNKNOWN";
        }

        private static bool IsRandomizedMac(string cleanMac)
        {
            if (cleanMac.Length < 2) return false;
            char secondChar = cleanMac[1];
            return secondChar == '2' || secondChar == '6' || secondChar == 'A' || secondChar == 'E';
        }

        private static string GetFormattedTimestamp(string configTimeZoneId)
        {
            try { return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(configTimeZoneId)).ToString("yyyy-MM-dd HH:mm:ss zzz"); }
            catch { return DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss zzz"); }
        }

        private static string GetReverseZoneName(string ipAddress)
        {
            var bytes = IPAddress.Parse(ipAddress).GetAddressBytes();
            return $"{bytes[2]}.{bytes[1]}.{bytes[0]}.in-addr.arpa";
        }

        private static string GetReverseDomainName(string ipAddress)
        {
            var bytes = IPAddress.Parse(ipAddress).GetAddressBytes();
            return $"{bytes[3]}.{bytes[2]}.{bytes[1]}.{bytes[0]}.in-addr.arpa";
        }

        private async Task LoadOuiDatabaseAsync()
        {
            try
            {
                Log(LogLevel.DEBUG, $"Downloading IEEE OUI file from: {_config.OuiDatabaseUrl}");
                using var client = new HttpClient();
                using var reader = new StringReader(await client.GetStringAsync(_config.OuiDatabaseUrl));
                string? line;
                int count = 0;
                while ((line = await reader.ReadLineAsync()) != null)
                {
                    if (line.Contains("(hex)"))
                    {
                        var parts = line.Split("(hex)", StringSplitOptions.TrimEntries);
                        if (parts.Length == 2)
                        {
                            _ouiDatabase[parts[0].Replace("-", "").Replace(":", "").ToUpperInvariant()] = parts[1];
                            count++;
                        }
                    }
                }
                Log(LogLevel.INFO, $"Successfully parsed {count} IEEE OUI mappings.");
            }
            catch (Exception ex) { Log(LogLevel.ERROR, $"Failed loading OUI Data: {ex.Message}"); }
            finally { _isLoadingOui = false; }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                Log(LogLevel.INFO, "Disposing MacTrackerApp resources...");
                _disposed = true;
                _syncTimer?.Dispose();
                _httpClient?.Dispose();
            }
        }
    }

    #region Config & API Object Models
    public class MacTrackerConfig
    {
        [JsonPropertyName("api_token")] public string ApiToken { get; set; } = "GENERATE_TOKEN_IN_WEB_UI";
        [JsonPropertyName("api_url")] public string ApiUrl { get; set; } = "http://localhost:5380";
        [JsonPropertyName("enable_zone_sync")] public bool EnableZoneSync { get; set; } = true;
        [JsonPropertyName("create_zones")] public bool CreateZones { get; set; } = true;
        [JsonPropertyName("base_domain")] public string BaseDomain { get; set; } = "mac.lan";
        [JsonPropertyName("separate_random_zone")] public bool SeparateRandomZone { get; set; } = true;
        [JsonPropertyName("random_mac_zone")] public string RandomMacZone { get; set; } = "random.mac.lan";
        [JsonPropertyName("create_ptr")] public bool CreatePtr { get; set; } = true;
        [JsonPropertyName("timezone")] public string Timezone { get; set; } = "UTC";
        [JsonPropertyName("sync_interval_seconds")] public int SyncIntervalSeconds { get; set; } = 60;
        [JsonPropertyName("oui_datasource")] public string OuiDatabaseUrl { get; set; } = "https://standards-oui.ieee.org/oui/oui.txt";
        [JsonPropertyName("log_level")] public string LogLevelString { get; set; } = "INFO";
    }

    public class SessionApiResponse { [JsonPropertyName("status")] public string? Status { get; set; } [JsonPropertyName("response")] public SessionResponseData? Response { get; set; } }
    public class SessionResponseData { [JsonPropertyName("username")] public string? Username { get; set; } }

    public class GenericApiResponse { [JsonPropertyName("status")] public string? Status { get; set; } }
    public class DhcpScopesApiResponse { [JsonPropertyName("status")] public string? Status { get; set; } [JsonPropertyName("response")] public DhcpScopeResponseData? Response { get; set; } }
    public class DhcpScopeResponseData { [JsonPropertyName("scopes")] public List<DhcpScopeItem>? Scopes { get; set; } }
    public class DhcpScopeItem { [JsonPropertyName("name")] public string? Name { get; set; } [JsonPropertyName("networkAddress")] public string? NetworkAddress { get; set; } }

    public class DhcpLeasesApiResponse { [JsonPropertyName("status")] public string? Status { get; set; } [JsonPropertyName("response")] public DhcpLeaseResponseData? Response { get; set; } }
    public class DhcpLeaseResponseData { [JsonPropertyName("leases")] public List<DhcpLeaseItem>? Leases { get; set; } }
    public class DhcpLeaseItem { [JsonPropertyName("scope")] public string? Scope { get; set; } [JsonPropertyName("hardwareAddress")] public string? HardwareAddress { get; set; } [JsonPropertyName("address")] public string? IpAddress { get; set; } [JsonPropertyName("hostName")] public string? Name { get; set; } }

    public class ZoneRecordsApiResponse { [JsonPropertyName("status")] public string? Status { get; set; } [JsonPropertyName("response")] public ZoneRecordResponseData? Response { get; set; } }
    public class ZoneRecordResponseData { [JsonPropertyName("records")] public List<DnsRecordItem>? Records { get; set; } }
    public class DnsRecordItem { [JsonPropertyName("name")] public string Name { get; set; } = ""; [JsonPropertyName("type")] public string Type { get; set; } = ""; [JsonPropertyName("comments")] public string? Comments { get; set; } [JsonPropertyName("rData")] public JsonElement RData { get; set; } [JsonIgnore] public string? Value => RData.TryGetProperty("ipAddress", out var ip) ? ip.GetString() : RData.TryGetProperty("ptrName", out var ptr) ? ptr.GetString() : null; }
    #endregion
}
