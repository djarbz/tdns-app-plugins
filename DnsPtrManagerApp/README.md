# Technitium PTR Record Manager

An infrastructure utility plugin for Technitium DNS Server that automates the full lifecycle of reverse DNS records (IPv4 and IPv6).

---

## Features

* **Forward-to-Reverse Reconciliation**: Continuously scans all primary forward zones (`A`/`AAAA`) and automatically generates or updates the corresponding `PTR` record in the correct `.arpa` zone.
* **Orphan Pruning**: Analyzes all `.arpa` reverse zones and instantly deletes `PTR` records that no longer have a valid forward `A` or `AAAA` record pointing back to them.
* **DHCP Scope Integration**: Automatically creates foundational subnet `.arpa` zones matching your active DHCP scopes.
* **Structural Migration**: Detects human or script errors where a `.arpa` record was accidentally created inside a standard forward domain (e.g. `mac.lan` or `.`), generates the appropriate structural reverse zone, migrates the record, and cleans up the misplaced entry.
* **Advanced IPv6 Nibble Support**: Features a built-in IPv6 32-nibble un-compression engine to automatically formulate standard `/64` boundaries and endpoints dynamically.

---

## Configuration Properties

| Parameter | Type | Default | Description |
| :--- | :---: | :--- | :--- |
| `api_token` | String | `"GENERATE_TOKEN..."` | Token with `Zones: Modify`, `Zone: Modify / Delete`, and `DhcpServer: View` permissions. |
| `api_url` | String | `"http://localhost:5380"` | Internal loopback address of the instance web service engine. |
| `sync_interval_seconds` | Int | `300` | How often the synchronization loop executes (default: 5 minutes). |
| `auto_create_ptr_zones_for_scopes` | Bool | `true` | Automatically provisions reverse zones based on detected DHCP boundaries. |
| `auto_create_ptr_zones_for_forward_records` | Bool | `true` | If an `A`/`AAAA` record requires a `PTR`, this allows the plugin to create the parent reverse zone if it doesn't already exist. |
| `migrate_root_zone_ptrs` | Bool | `true` | Enables the sweep that corrects structural `.arpa` placement errors in forward zones. |
| `purge_orphaned_ptr_records` | Bool | `true` | Enables the deletion of `PTR` records that lack a matching forward record. |
| `overwrite_mismatched_ptr` | Bool | `true` | If a `PTR` already exists for an IP but points to an outdated Hostname, this allows the plugin to overwrite it. |
| `ipv4_subnet_mask_block` | Int | `24` | Defines the default CIDR boundary for IPv4 reverse zones (e.g., `24` maps to `1.168.192.in-addr.arpa`). |
| `ipv6_prefix_block` | Int | `64` | Defines the default Nibble boundary for IPv6 reverse zones. |
| `excluded_zones` | Array | `["127.in-addr.arpa", "localhost"]` | Comma-separated list of system zones the plugin is not allowed to scan or alter. |
