# DNS MAC Records & DHCP Lookup Plugin for Technitium DNS

This plugin unifies two powerful features for network administrators managing DHCP and DNS via Technitium DNS Server. It merges automated physical zone synchronization with dynamic on-the-fly DNS lookups into a single, highly-optimized application.

> **Disclaimer**: The development and structuring of this plugin and its CI/CD pipeline were heavily assisted by Artificial Intelligence (LLM). Please review the codebase and test in a non-production environment before deploying to critical infrastructure.

---

## Core Capabilities

### 1. Background Zone Synchronization
When enabled, the plugin operates a stateless background timer that fetches all active DHCP leases via the Technitium API. It automatically generates and maintains physical `A` and `PTR` records.

* **Dual-Zone Mapping**: All hardware gets mapped to the primary base domain. Additionally, devices utilizing MAC address randomization (e.g., modern iOS/Android features) can optionally be pushed into an isolated zone (like `random.mac.lan`) to keep your primary device list clean.
* **Intelligent Comments**: Records are annotated with their raw MAC address, resolved IEEE hardware vendor (or `PRIVATE` for randomized MACs), hostname, and an update timestamp.
* **Safe PTR Management**: PTR records are generated automatically alongside their forward entries. They are only created/updated if they do not already exist or if they are pointing to an outdated FQDN.
* **Auto-Cleanup**: When a DHCP lease expires, the stale DNS mappings are cleanly removed.

### 2. Dynamic DNS App Record Lookup
By assigning this app to an **APP Record** in the Technitium Web Console (e.g., `mac.internal`), you unlock instant, in-memory lookups directly from the DNS client without generating unnecessary zone files:

* **Query a Specific MAC**: `nslookup 001122334455.mac.internal` -> Resolves the `A`/`AAAA` record instantly.
* **List All Leases**: `nslookup -q=TXT all.mac.internal` -> Returns multiple, separate `TXT` records (one per active lease) formatted as `[MAC] [IP] [Hostname] [Vendor]`. Missing hostnames default to `NONE`.
* **List All Leases (JSONL)**: `nslookup -q=TXT alljson.mac.internal` -> Returns multiple, separate `TXT` records, where each record contains a valid JSON object string for an individual lease (JSON Lines format). *(Note: If you have many leases, fetching the entire list may exceed standard UDP limits. Your DNS client must support TCP failover to fetch the complete set of records without timing out).*
* **List Leases by Subnet**: `nslookup -q=TXT 192.168.1.0.mac.internal` -> Returns multiple, separate `TXT` records specifically for leases active within that subnet's DHCP scope.
* **List Leases by Subnet (JSONL)**: `nslookup -q=TXT 192.168.1.0.json.mac.internal` -> Returns the JSON Lines format specifically for leases within that subnet's DHCP scope.

---

## Installation & Setup

1. Open your Technitium Web Console and navigate to the **Apps** section.
2. Click **Install App** and upload the `.zip` file from the latest GitHub Release.
3. **Create a Limited User Account & Token**:
   To comply with the principle of least privilege, create a dedicated user account (e.g., `dnsmacrecordsapp`) under **Administration -> Users**, generate an API token for it, and assign the following permissions:

   * **Global Section Permissions** (Set via *Administration -> Permissions*):
     * `DhcpServer`: **View** *(Required to fetch live lease data)*
     * `Zones`: **View** & **Modify** *(Required to list existing zones and create missing primary/PTR zones)*
     * `Logs`: **View** *(Optional, helpful if troubleshooting via Web UI)*

   * **Granular Zone-Specific Permissions** (Set via the **Padlock/Key icon** inside specific zone views):
     * If your `base_domain` (e.g., `mac.lan`) or reverse lookup pointer zones already exist, you **must** manually open that zone's page, click the **Permissions padlock icon**, and grant your limited API user explicit **View**, **Modify**, and **Delete** rights.
     * *Note: For any new forward or reverse PTR zones created automatically by the plugin, the plugin will automatically self-grant these permissions to its user account immediately after creation to prevent lock-outs.*

4. Copy the newly generated token into the plugin's configuration text box in the Apps section and click **Save**.
5. *(Optional)* To use the Dynamic Lookup feature, go to the **Zones** section, select or create your internal zone (e.g., `internal`), and create an **APP Record** named `mac` pointing to `DnsMacRecordsApp.App`.

---

## Configuration Options

Below is a breakdown of the `dnsApp.config` options and their behaviors:

| Parameter | Type | Default | Description |
| :--- | :---: | :--- | :--- |
| `api_token` | String | `"GENERATE_TOKEN..."` | The API token generated in the Technitium Web Console. |
| `api_url` | String | `"http://localhost:5380"` | The local loopback URL to the Technitium API. |
| `enable_zone_sync` | Bool | `true` | When `false`, physical Zone synchronization is disabled, but Dynamic App Record Lookups remain active. |
| `create_zones` | Bool | `true` | Allows the plugin to automatically create the missing primary and reverse pointer zones if they do not exist. |
| `base_domain` | String | `"mac.lan"` | The primary DNS zone to populate hardware mappings into. |
| `separate_random_zone`| Bool | `true` | If `true`, additionally places randomized MAC addresses into the `random_mac_zone`. |
| `random_mac_zone` | String | `"random.mac.lan"`| The zone name to duplicate randomized MAC addresses into. |
| `create_ptr` | Bool | `true` | Whether to automatically generate and clean up Reverse Pointer (`PTR`) records. |
| `timezone` | String | `"UTC"` | The system timezone (e.g. `America/Chicago`) used to format the `Updated:` timestamp in the record comments. |
| `sync_interval_seconds`| Int | `60` | How often the background worker fetches DHCP leases and reconciles the cache/zones. |
| `oui_datasource` | String | `"https://..."` | The URL to download the IEEE OUI hardware vendor mappings from on startup. |
| `log_level` | String | `"INFO"` | The logging verbosity. Valid values: `DEBUG`, `INFO`, `NOTICE`, `WARN`, `ERROR` (Case-insensitive). |
