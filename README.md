# Technitium DNS Server Plugins Suite

Welcome to the central repository for my collection of custom plugins for the Technitium DNS Server. This monorepo workspace is designed to fulfill specific networking, automation, and lifecycle-management needs natively inside the DNS engine, completely eliminating the need for fragile sidecar scripts or cron-dependent external triggers.

> **Disclaimer**: The development and structuring of these plugins, as well as their underlying CI/CD build pipelines, were heavily assisted by Artificial Intelligence (LLM). Please thoroughly review the codebase and test extensively in a staging or non-production environment before deploying them to critical production infrastructure.

I am completely open to new architectural ideas, feature requests, bug reports, and pull requests!

---

## Monorepo Project Structure

This repository uses a modern, lightweight Visual Studio Solution layout (`tdns-app-plugins.slnx`) to manage multiple independent plugin assemblies within a single branch. Each Dns***App directory is its own plugin project.

---

## Available Plugins

### 1. [Automated Config Backup](./DnsAutoBackupApp/README.md)
An enterprise-grade backup daemon that uses an event-driven scheduler to track custom cron expressions. It securely streams configuration files, application metrics, and active zones into local zip archives, applying a cascading mark-and-sweep retention filter modeled after Proxmox Backup Server (PBS).

### 2. [Live Log Splitter & Viewer](./DnsLogViewerApp/README.md)
Bypasses the 2MB Technitium Web UI file viewing limit by tailing the active daily log. It seamlessly isolates DNS query noise from vital system events (DHCP, APP, WEB), piping them into distinct `live_dns.log` and `live_misc.log` files with a 1.5MB auto-truncation guardrail. It also exposes a remote **DNS Terminal**, allowing administrators to fetch live logs dynamically using standard `dig` or `nslookup` commands.

### 3. [Automated MAC Records](./DnsMacRecordsApp/README.md)
Provides automated synchronization, mapping DHCP leases directly to physical forward DNS zones (`A`/`AAAA`) and corresponding pointer zones. Additionally, it exposes an ultra-fast, in-memory DNS Request Interceptor allowing users to query live network states, text lease tables, or custom JSON Line arrays directly via client-side utilities like `nslookup` or `dig`.

### 4. [Automated PTR Manager](./DnsPtrManagerApp/README.md)
A dedicated reverse DNS lifecycle optimizer. It maps existing forward records to matching reverse records, monitors active DHCP scopes to dynamically stand up missing structural `.arpa` zones, relocates misplaced root-level records, and continuously sweeps out dead pointer entries when forward mappings expire.

---

## Local Development Setup

To initialize your development container or local Linux environment for building these plugins:

1. **Bootstrap Dependencies**: Run the automated environment setup script located in the `.coder` directory: `.coder/bootstrap.sh`
   This script will automatically refresh your local package manager, verify or install vital utilities (`git`, `zip`, `unzip`, `curl`), register the official Microsoft package repositories, and provision the required **.NET 10 SDK**.

2. **Open the Solution**: If you are using an IDE like Visual Studio 2022, JetBrains Rider, or VS Code (with the C# Dev Kit extension), simply open the **`tdns-app-plugins.slnx`** file at the root of the repository.

3. **Compilation**: Dependencies (such as core Technitium library DLLs) are omitted from version control to prevent repository bloat. When compiled via the pipeline, they are pulled from the official upstream container. For local development, you can place the required DLLs in the `./lib/` directory and can compile any specific project using the standard .NET CLI: `dotnet build DnsMacRecordsApp/DnsMacRecordsApp.csproj -c Release`

---

## CI/CD Pipeline & Independent Versioning

This repository implements a highly automated DevOps cycle driven by GitHub Actions:

### Continuous Integration (`dev-build.yaml`)

* **Dynamic Project Discovery**: Pushing changes to the repository fires a build workflow that parses the `tdns-app-plugins.slnx` file using an active regex. It dynamically detects exactly which plugin folders contain changes and maps them into a parallel compilation matrix. Built plugins are available as compiled ZIP files as a workflow artifact.

* **Automated Dispatch Dropdown Syncing**: The CI worker reads the list of workspace projects and uses an inline Python script to rewrite the dropdown choices inside `release.yaml`. It pushes the change back to the repository using a dedicated Personal Access Token (PAT) with a `[skip ci]` flag to prevent build loops.

* **Dynamic Dependency Extraction**: The underlying composite action reads the project's `.csproj` file, checks what Technitium binaries are required via its `<HintPath>` tags, and extracts *only* those required files directly from the latest official `technitium/dns-server:latest` Docker image. It leverages a lightning-fast remote image digest check to reuse cached libraries if the upstream container hasn't changed.

### Continuous Deployment (`release.yaml`)

* **Independent Versioning Model**: To support independent release cycles across separate plugins, versions are tracked on a per-app basis using prefixed Git tags (e.g., `DnsMacRecordsApp-v1.2.0`).

* **Automated SemVer Math**: When cutting a release, select the targeted plugin via the dynamically maintained dropdown list and select your desired version bump type: **`patch`**, **`minor`**, or **`major`**. The workflow will automatically look up the latest tag for that specific app, parse the digits, compute the mathematical increment, bundle a structured `manifest.json`, compress the plugin zip file, and publish a formal GitHub Release.
