# Technitium Live Log Splitter & Viewer

A utility plugin for Technitium DNS Server that completely bypasses the 2MB Web UI log viewing limit. It automatically separates noisy DNS queries from vital system/misc events and exposes a live DNS Terminal for remote command-line debugging.

---

## Features

* **Log Splitting**: Continuously reads the main active daily log file and splits events into `live_dns.log` and `live_misc.log` right inside the `/etc/dns/logs` folder. This makes it effortless to view system events in the UI without being overwhelmed by DNS query logs.
* **Auto-Truncation Guardrail**: Ensures the `live_dns.log` and `live_misc.log` files never exceed 1.5MB. Once they hit the threshold, they are safely truncated from the back, guaranteeing they will always open instantly in the Technitium dashboard.
* **DNS Terminal (Interactive)**: Serves a dynamic APP record that allows you to query your live server logs directly from any terminal on your network using standard `dig` or `nslookup` commands.
* **Zero Locking Overhead**: Opens files using non-blocking read streams (`FileShare.ReadWrite`), ensuring the core DNS engine is never locked out of writing to its own files.

---

## Usage: DNS Terminal

To use the interactive terminal, create a new **APP Record** in your local domain (e.g., `log.example.com`) and assign it to the `DnsLogViewerApp`.

You can then query your logs remotely via `TXT` requests:

| Command Query | Result |
| :--- | :--- |
| `dig @server tail.log.domain TXT +short` | Returns the last 10 combined log events. |
| `dig @server lines50.log.domain TXT +short` | Returns the last 50 combined log events. |
| `dig @server dns.log.domain TXT +short` | Returns the last 10 isolated DNS query events. |
| `dig @server misc.log.domain TXT +short` | Returns the last 10 isolated system events (DHCP, API, etc). |
| `dig @server lines20.misc.log.domain TXT +short` | Returns the last 20 isolated system events. |
| `dig @server errors.log.domain TXT +short` | Scans both hot queues and returns only the newest warnings/errors. |

---

## Configuration Properties

| Parameter | Type | Default | Description |
| :--- | :---: | :--- | :--- |
| `log_directory` | String | `"/etc/dns/logs"` | The absolute path to the directory where Technitium stores its daily log files. |
| `max_buffer_lines` | Int | `500` | The maximum amount of entries held in hot memory for the DNS Terminal requests. |
| `log_level` | String | `"Info"` | Dictates the verbosity of the log viewer plugin itself. |
