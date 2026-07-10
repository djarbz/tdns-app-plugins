# Technitium DNS Plugins

This is a collection of plugins that fulfil my needs for functionality not yet included in the core application or to integrate automation so that I do not need a sidecar script.

> **Disclaimer**: The development and structuring of this plugin and its CI/CD pipeline were heavily assisted by Artificial Intelligence (LLM). Please review the codebase and test in a non-production environment before deploying to critical infrastructure.

I am open to new ideas, issues, and pull requests.

## Plugins

- [DNS MAC Records App](./DnsMacRecordsApp/README.md) - This plugin provides 2 functions:
  1) Create MAC based A records for DHCP leases.
  2) Provide a DNS APP record to dynamically resolve MACs
- [DNS Auto Backup App](./DnsAutoBackupApp/README.md) - This plugin backs up specified settings on a schedule with a dynamic retention period.
- [DNS PTR Manager App](./DnsPtrManagerApp/README.md) - This plugin cleans up your PTR records to remove stale records and update/create valid records.
