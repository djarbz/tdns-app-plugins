# Technitium Automated Config Backup & Retention Plugin

An enterprise-grade backup scheduler plugin for Technitium DNS Server. This application automates configuration backups using standard cron expressions, applies an advanced multi-tier retention pruning policy modeled after Proxmox Backup Server (PBS), and supports passive task monitoring via Healthchecks.io.

---

## Features

* **Event-Driven Sleep Scheduling**: On-start and after every execution, the plugin evaluates your cron expression, calculates the exact millisecond duration to the next boundary, and sleeps.
* **Streamed Local Storage Writes**: Pulls large configurations straight to storage via chunked API memory responses, avoiding RAM garbage collection surges.
* **PBS Grandfather-Father-Son Retention**: Supports deep time-bucket analysis allowing high-frequency schedules to scale gracefully without depleting local hardware arrays.
* **Task Monitoring**: Native integration with Healthchecks.io (Cronitor, Uptime Kuma) for pipeline failure alerting via `/start` and `/fail` telemetry.

---

## Configuration Properties

| Parameter | Type | Default | Description |
| :--- | :---: | :--- | :--- |
| `api_token` | String | `"GENERATE_TOKEN..."` | Token with Settings: Delete global permission map. |
| `api_url` | String | `"http://localhost:5380"` | Internal loopback address of the instance web service engine. |
| `cron_schedule` | String | `"0 * * * *"` | Standard 5-field cron statement definition string. |
| `backup_directory` | String | `"/etc/dns/backups"` | Absolute file destination path on the hosting node layout. |
| `backup_on_start` | Bool | `false` | Immediately execute a background capture on application boot. |
| `backup_on_shutdown` | Bool | `true` | Intercept service closure states to write a final archive right before exiting. |
| `healthchecks_ping_url` | String | `""` | Provide a ping URL (e.g., `https://hc-ping.com/YOUR-UUID`) to alert on failures. |
| `log_level` | String | `"INFO"` | Severity filtering scope: `DEBUG`, `INFO`, `NOTICE`, `WARN`, `ERROR`. |
