// ReSharper disable UnusedType.Global
// ReSharper disable UnusedMember.Global
// ReSharper disable AsyncVoidMethod
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using DnsServerCore.ApplicationCommon;

namespace DnsPtrManagerApp
{
    public enum LogLevel { Debug = 0, Info = 1, Notice = 2, Warn = 3, Error = 4 }

    public sealed class App : IDnsApplication
    {
        private IDnsServer? _dnsServer;
        private PtrManagerConfig _config = new();
        private HttpClient? _httpClient;
        private readonly Timer _syncTimer;
        private bool _disposed;

        private readonly SemaphoreSlim _syncSemaphore = new(1, 1);

        public string Description => "Automates the full lifecycle of reverse DNS (PTR) records, including orphan pruning, zone creation, and structural migration.";

#pragma warning disable CA1822 // Interface implementations cannot be made static
        public string? ApplicationRecordDataTemplate => null;
#pragma warning restore CA1822

        public App()
        {
            _syncTimer = new Timer(SyncTimerCallback);
        }

        public Task InitializeAsync(IDnsServer dnsServer, string? config)
        {
            _dnsServer = dnsServer;
            Log(LogLevel.Info, "InitializeAsync() triggered. Booting up PTR Manager...");

            if (!string.IsNullOrWhiteSpace(config))
            {
                try { _config = JsonSerializer.Deserialize<PtrManagerConfig>(config) ?? new PtrManagerConfig(); }
                catch (Exception ex) { Log(LogLevel.Error, $"Config parse failed: {ex.Message}"); }
            }

            if (string.IsNullOrWhiteSpace(_config.ApiToken) || _config.ApiToken == "GENERATE_TOKEN_IN_WEB_UI")
            {
                Log(LogLevel.Warn, "API Token is missing or placeholder. PTR Manager suspended.");
                _syncTimer.Change(Timeout.Infinite, Timeout.Infinite);
                return Task.CompletedTask;
            }

            _httpClient?.Dispose();
            _httpClient = new HttpClient { BaseAddress = new Uri(_config.ApiUrl) };

            _syncTimer.Change(0, Timeout.Infinite);
            return Task.CompletedTask;
        }

        private void Log(LogLevel level, string message)
        {
            if (level >= (Enum.TryParse<LogLevel>(_config.LogLevelString, true, out var current) ? current : LogLevel.Info))
            {
                _dnsServer?.WriteLog($"[PTR Manager {level.ToString().ToUpperInvariant()}] {message}");
            }
        }

        private async void SyncTimerCallback(object? state)
        {
            if (_disposed) return;

            if (!await _syncSemaphore.WaitAsync(0)) return;

            try
            {
                Log(LogLevel.Debug, "--- PTR SYNC TICK STARTED ---");
                await RunSynchronizationPipelineAsync();
                Log(LogLevel.Debug, "--- PTR SYNC TICK FINISHED ---");
            }
            catch (Exception ex)
            {
                Log(LogLevel.Error, $"Sync pipeline crashed: {ex.Message}\n{ex.StackTrace}");
            }
            finally
            {
                _syncSemaphore.Release();

                if (!_disposed)
                {
                    _syncTimer.Change(TimeSpan.FromSeconds(_config.SyncIntervalSeconds), Timeout.InfiniteTimeSpan);
                }
            }
        }

        private async Task RunSynchronizationPipelineAsync()
        {
            if (_httpClient == null) return;

            // --- PHASE 1: DHCP Scope Sync ---
            if (_config.AutoCreatePtrZonesForScopes)
            {
                var scopesResp = await _httpClient.GetAsync($"/api/dhcp/scopes/list?token={_config.ApiToken}");
                if (scopesResp.IsSuccessStatusCode)
                {
                    var scopesData = await scopesResp.Content.ReadFromJsonAsync<DhcpScopesApiResponse>();
                    if (scopesData?.Response?.Scopes != null)
                    {
                        foreach (var scope in scopesData.Response.Scopes)
                        {
                            if (IPAddress.TryParse(scope.NetworkAddress, out IPAddress? ip))
                            {
                                string zoneName = GetReverseZoneName(ip);
                                await CreateZoneIfNotExistsAsync(zoneName);
                            }
                        }
                    }
                }
            }

            // Fetch all managed zones
            var zonesResp = await _httpClient.GetAsync($"/api/zones/list?token={_config.ApiToken}");
            if (!zonesResp.IsSuccessStatusCode) return;
            var zonesData = await zonesResp.Content.ReadFromJsonAsync<ZoneListApiResponse>();
            if (zonesData?.Response?.Zones == null) return;

            var allPrimaryZones = zonesData.Response.Zones.Where(z => z.Type == "Primary").Select(z => z.Name).ToList();
            var forwardZones = allPrimaryZones.Where(z => !z.EndsWith(".arpa", StringComparison.OrdinalIgnoreCase) && !_config.ExcludedZones.Contains(z.ToLower())).ToList();
            var reverseZones = allPrimaryZones.Where(z => z.EndsWith(".arpa", StringComparison.OrdinalIgnoreCase) && !_config.ExcludedZones.Contains(z.ToLower())).ToList();

            // Hash-set for Orphan Tracking: "NormalizedIP|normalized.fqdn."
            var validForwardMappings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // --- PHASE 2 & 3: Forward Sync and Root Zone Cleanup ---
            foreach (var fZone in forwardZones)
            {
                var recResp = await _httpClient.GetAsync($"/api/zones/records/get?token={_config.ApiToken}&domain={fZone}&listZone=true");
                if (!recResp.IsSuccessStatusCode) continue;
                var recData = await recResp.Content.ReadFromJsonAsync<ZoneRecordsApiResponse>();
                if (recData?.Response?.Records == null) continue;

                foreach (var record in recData.Response.Records)
                {
                    // PHASE 2: Track A/AAAA records and push them to PTR
                    if (record.Type == "A" || record.Type == "AAAA")
                    {
                        if (record.Value == null || !IPAddress.TryParse(record.Value, out IPAddress? ip)) continue;

                        string fqdn = record.Name;
                        validForwardMappings.Add($"{ip}|{fqdn}");

                        string ptrDomain = GetReverseDomainName(ip);
                        string ptrZone = GetReverseZoneName(ip);

                        if (_config.AutoCreatePtrZonesForForwardRecords)
                        {
                            if (!reverseZones.Contains(ptrZone, StringComparer.OrdinalIgnoreCase))
                            {
                                await CreateZoneIfNotExistsAsync(ptrZone);
                                reverseZones.Add(ptrZone); // Cache it so we don't query creation again
                            }
                        }

                        await VerifyOrAddPtrRecordAsync(ptrZone, ptrDomain, fqdn);
                    }
                    // PHASE 3: Migrate structural mistakes (PTRs in forward zones)
                    else if (record.Type == "PTR" && _config.MigrateRootZonePtrs)
                    {
                        if (TryParseReverseName(record.Name, out IPAddress? extractedIp))
                        {
                            Log(LogLevel.Notice, $"[MIGRATE] Found misplaced PTR {record.Name} in forward zone {fZone}. Migrating to correct ARPA zone.");

                            string properZone = GetReverseZoneName(extractedIp!);
                            await CreateZoneIfNotExistsAsync(properZone);

                            // Add to correct zone
                            await VerifyOrAddPtrRecordAsync(properZone, record.Name, record.Value!);

                            // Delete from wrong zone
                            await _httpClient.GetAsync($"/api/zones/records/delete?token={_config.ApiToken}&zone={fZone}&domain={record.Name}&type=PTR&ptrName={record.Value}");
                        }
                    }
                }
            }

            // --- PHASE 4: Orphan Sweep ---
            if (_config.PurgeOrphanedPtrRecords)
            {
                foreach (var rZone in reverseZones)
                {
                    var recResp = await _httpClient.GetAsync($"/api/zones/records/get?token={_config.ApiToken}&domain={rZone}&listZone=true");
                    if (!recResp.IsSuccessStatusCode) continue;
                    var recData = await recResp.Content.ReadFromJsonAsync<ZoneRecordsApiResponse>();
                    if (recData?.Response?.Records == null) continue;

                    foreach (var record in recData.Response.Records.Where(r => r.Type == "PTR"))
                    {
                        if (TryParseReverseName(record.Name, out IPAddress? ptrIp))
                        {
                            string mappingKey = $"{ptrIp}|{record.Value}";
                            if (!validForwardMappings.Contains(mappingKey))
                            {
                                Log(LogLevel.Notice, $"[PURGE] Removing orphaned PTR record: {record.Name} -> {record.Value}");
                                await _httpClient.GetAsync($"/api/zones/records/delete?token={_config.ApiToken}&zone={rZone}&domain={record.Name}&type=PTR&ptrName={record.Value}");
                            }
                        }
                    }
                }
            }
        }

        private async Task CreateZoneIfNotExistsAsync(string zone)
        {
            var createResp = await _httpClient!.GetAsync($"/api/zones/create?token={_config.ApiToken}&zone={zone}&type=Primary");
            if (createResp.IsSuccessStatusCode)
            {
                var createData = await createResp.Content.ReadFromJsonAsync<GenericApiResponse>();
                if (createData?.Status == "ok")
                {
                    Log(LogLevel.Notice, $"Automatically created structural PTR zone: {zone}");
                }
            }
        }

        private async Task VerifyOrAddPtrRecordAsync(string zone, string domain, string targetFqdn)
        {
            var getResp = await _httpClient!.GetAsync($"/api/zones/records/get?token={_config.ApiToken}&domain={domain}&type=PTR");
            if (getResp.IsSuccessStatusCode)
            {
                var getData = await getResp.Content.ReadFromJsonAsync<ZoneRecordsApiResponse>();
                var existingPtr = getData?.Response?.Records?.FirstOrDefault(r => r.Type == "PTR");

                if (existingPtr != null)
                {
                    if (existingPtr.Value?.Equals(targetFqdn, StringComparison.OrdinalIgnoreCase) is true)
                    {
                        return; // Exists and matches perfectly
                    }

                    if (!_config.OverwriteMismatchedPtr)
                    {
                        Log(LogLevel.Debug, $"[SKIP] PTR {domain} exists but points to {existingPtr.Value} instead of {targetFqdn}. Overwrite disabled.");
                        return;
                    }
                }
            }

            Log(LogLevel.Debug, $"[PTR SET] {domain} -> {targetFqdn}");
            await _httpClient.GetAsync($"/api/zones/records/add?token={_config.ApiToken}&zone={zone}&domain={domain}&type=PTR&ptrName={targetFqdn}&overwrite=true");
        }

        private static string GetReverseZoneName(IPAddress ipAddress)
        {
            var bytes = ipAddress.GetAddressBytes();
            if (ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                const int takeOctets = 24 / 8; // Safely defaulting to standard /24 bound
                var zoneOctets = bytes.Take(takeOctets).Reverse().Select(b => b.ToString());
                return string.Join('.', zoneOctets) + ".in-addr.arpa";
            }
            else
            {
                var nibbles = GetIpv6Nibbles(bytes);
                const int takeNibbles = 64 / 4; // Safely defaulting to standard /64 bound
                var zoneNibbles = nibbles.Take(takeNibbles).Reverse();
                return string.Join('.', zoneNibbles) + ".ip6.arpa";
            }
        }

        private static string GetReverseDomainName(IPAddress ipAddress)
        {
            var bytes = ipAddress.GetAddressBytes();
            if (ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return string.Join('.', bytes.Reverse().Select(b => b.ToString())) + ".in-addr.arpa";
            }
            else
            {
                var nibbles = GetIpv6Nibbles(bytes);
                nibbles.Reverse();
                return string.Join('.', nibbles) + ".ip6.arpa";
            }
        }

        private static bool TryParseReverseName(string name, out IPAddress? ipAddress)
        {
            ipAddress = null;
            try
            {
                if (name.EndsWith(".in-addr.arpa", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = name.Replace(".in-addr.arpa", "", StringComparison.OrdinalIgnoreCase).Split('.');
                    if (parts.Length == 4)
                    {
                        Array.Reverse(parts);
                        return IPAddress.TryParse(string.Join('.', parts), out ipAddress);
                    }
                }
                else if (name.EndsWith(".ip6.arpa", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = name.Replace(".ip6.arpa", "", StringComparison.OrdinalIgnoreCase).Split('.');
                    if (parts.Length == 32)
                    {
                        Array.Reverse(parts);
                        var groups = new List<string>();
                        for (int i = 0; i < 32; i += 4)
                        {
                            groups.Add(string.Concat(parts.Skip(i).Take(4)));
                        }
                        return IPAddress.TryParse(string.Join(':', groups), out ipAddress);
                    }
                }
            }
            catch { /* Ignore parsing exceptions and return false */ }
            return false;
        }

        private static List<char> GetIpv6Nibbles(byte[] bytes)
        {
            var nibbles = new List<char>();
            foreach (var b in bytes)
            {
                string hex = b.ToString("x2");
                nibbles.Add(hex[0]);
                nibbles.Add(hex[1]);
            }
            return nibbles;
        }

        public void Dispose()
        {
            if (_disposed) return;

            Log(LogLevel.Info, "Disposing PTR Manager resources...");
            _disposed = true;
            _syncTimer.Dispose();
            _httpClient?.Dispose();
            _syncSemaphore.Dispose();
        }
    }

    #region Config & API Object Models
    public class PtrManagerConfig
    {
        [JsonPropertyName("api_token")] public string ApiToken { get; set; } = "GENERATE_TOKEN_IN_WEB_UI";
        [JsonPropertyName("api_url")] public string ApiUrl { get; set; } = "http://localhost:5380";
        [JsonPropertyName("sync_interval_seconds")] public int SyncIntervalSeconds { get; set; } = 300;
        [JsonPropertyName("auto_create_ptr_zones_for_scopes")] public bool AutoCreatePtrZonesForScopes { get; set; } = true;
        [JsonPropertyName("auto_create_ptr_zones_for_forward_records")] public bool AutoCreatePtrZonesForForwardRecords { get; set; } = true;
        [JsonPropertyName("migrate_root_zone_ptrs")] public bool MigrateRootZonePtrs { get; set; } = true;
        [JsonPropertyName("purge_orphaned_ptr_records")] public bool PurgeOrphanedPtrRecords { get; set; } = true;
        [JsonPropertyName("overwrite_mismatched_ptr")] public bool OverwriteMismatchedPtr { get; set; } = true;
        [JsonPropertyName("ipv4_subnet_mask_block")] public int Ipv4SubnetMaskBlock { get; set; } = 24;
        [JsonPropertyName("ipv6_prefix_block")] public int Ipv6PrefixBlock { get; set; } = 64;
        [JsonPropertyName("excluded_zones")] public List<string> ExcludedZones { get; set; } = ["127.in-addr.arpa", "localhost"];
        [JsonPropertyName("log_level")] public string LogLevelString { get; set; } = "INFO";
    }

    public class GenericApiResponse { [JsonPropertyName("status")] public string? Status { get; set; } }
    public class DhcpScopesApiResponse { [JsonPropertyName("status")] public string? Status { get; set; } [JsonPropertyName("response")] public DhcpScopeResponseData? Response { get; set; } }
    public class DhcpScopeResponseData { [JsonPropertyName("scopes")] public List<DhcpScopeItem>? Scopes { get; set; } }
    public class DhcpScopeItem { [JsonPropertyName("networkAddress")] public string? NetworkAddress { get; set; } }

    public class ZoneListApiResponse { [JsonPropertyName("response")] public ZoneListResponseData? Response { get; set; } }
    public class ZoneListResponseData { [JsonPropertyName("zones")] public List<ZoneItem>? Zones { get; set; } }
    public class ZoneItem { [JsonPropertyName("name")] public string Name { get; set; } = ""; [JsonPropertyName("type")] public string Type { get; set; } = ""; }

    public class ZoneRecordsApiResponse { [JsonPropertyName("status")] public string? Status { get; set; } [JsonPropertyName("response")] public ZoneRecordResponseData? Response { get; set; } }
    public class ZoneRecordResponseData { [JsonPropertyName("records")] public List<DnsRecordItem>? Records { get; set; } }
    public class DnsRecordItem { [JsonPropertyName("name")] public string Name { get; set; } = ""; [JsonPropertyName("type")] public string Type { get; set; } = ""; [JsonPropertyName("rData")] public JsonElement RData { get; set; } [JsonIgnore] public string? Value => RData.TryGetProperty("ipAddress", out var ip) ? ip.GetString() : RData.TryGetProperty("ptrName", out var ptr) ? ptr.GetString() : RData.TryGetProperty("domainName", out var dname) ? dname.GetString() : null; }
    #endregion
}
