<p align="center"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/readme/hero-dark.svg"><img src="docs/readme/hero-light.svg" alt="XrayUI, the native Xray client for Windows. Fast, lightweight, and built with WinUI." width="100%"></picture></p>

<p align="center">
  <a href="https://github.com/PhoenixNil/XrayUI-dev/releases/latest"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/readme/button-download-dark.svg"><img src="docs/readme/button-download-light.svg" alt="Download" height="46"></picture></a>&nbsp;
  <a href="https://www.xrayui.site"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/readme/button-website-dark.svg"><img src="docs/readme/button-website-light.svg" alt="Website" height="46"></picture></a>
</p>

<p align="center"><sub>Windows 10 version 1809 or later, x64 and ARM64.</sub></p>

<p align="center"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/readme/app-dark.png"><img src="docs/readme/app-light.png" alt="XrayUI main window with a server list on the left and the connected server, AI unlock status and latency on the right" width="100%"></picture></p>

XrayUI is a native Windows GUI client for [Xray-core](https://github.com/XTLS/Xray-core), built with [WinUI](https://learn.microsoft.com/windows/apps/winui/) and compiled ahead of time to native code.

<br>

<p align="center"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/readme/routing-dark.svg"><img src="docs/readme/routing-light.svg" alt="Smart routing. Local goes direct. The rest goes through the proxy." width="100%"></picture></p>

<br>

<p align="center"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/readme/ai-dark.svg"><img src="docs/readme/ai-light.svg" alt="AI unlock status. See which AI services your node unlocks." width="100%"></picture></p>

<br>

<p align="center"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/readme/tray-dark.svg"><img src="docs/readme/tray-light.svg" alt="Quick access. Switch nodes right from the tray." width="100%"></picture></p>

<br>

## Features

- **Protocols**: Shadowsocks, VMess, VLESS, Trojan, AnyTLS, Hysteria2, WireGuard and proxy chains
- **Custom routing rules** with geoip and geosite
- **TUN mode** for apps that ignore the system proxy
- **Subscriptions** with import and automatic updates
- **Auto-start and auto-connect**
- **Theme and protocol colors** you can customize

## Build from source

<details>
<summary>Requirements and commands</summary>
<br>

> [!NOTE]
> Building XrayUI requires the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0), WinUI build prerequisites, and Windows 10 version 1809 or later. Command-line builds use the installed `dotnet` SDK. For building and debugging inside [Visual Studio](https://visualstudio.microsoft.com/vs/), check the supported Visual Studio version on the SDK download page. Publishing the application also requires the Rust toolchain. If this is your first time building a WinUI application with the Windows App SDK, follow the [installation instructions](https://learn.microsoft.com/windows/apps/get-started/start-here).

Choose either Visual Studio or PowerShell to build the project.

### Option 1: Visual Studio

1. Open `XrayUI-dev.slnx` in Visual Studio.
2. Select the target platform, such as `x64` or `ARM64`.
3. Build the solution.

### Option 2: PowerShell

#### x64

```powershell
dotnet build -c Release -p:Platform=x64
dotnet publish -c Release -r win-x64 -p:Platform=x64
```

#### ARM64

```powershell
dotnet build -c Release -p:Platform=ARM64
dotnet publish -c Release -r win-arm64 -p:Platform=ARM64
```

</details>

## Thanks

<p>
  <a href="https://linux.do"><img src="https://img.shields.io/badge/LinuxDo-community-1f6feb" alt="LinuxDo"></a>
</p>

<a href="https://signpath.io"><img src="https://github.com/user-attachments/assets/1c7544dc-f76b-40db-b686-0357152dc90c" alt="SignPath" width="260"></a>

## Code signing policy

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- **Committers and reviewers**: [@PhoenixNil](https://github.com/PhoenixNil)
- **Approvers**: [@PhoenixNil](https://github.com/PhoenixNil)

### Third-party services

The features below contact services that are not operated by the developer. Each request reveals the IP address of the connection (the proxy server's address when routed through the proxy) and standard HTTP request metadata to that service. XrayUI sends no account credentials or personal data with them. Their handling of this data is governed by their own privacy policies.

- **Google** — latency tests request `www.gstatic.com/generate_204`, and the AI unlock check contacts `gemini.google.com`. [Privacy policy](https://policies.google.com/privacy)
- **OpenAI** — the AI unlock check contacts `api.openai.com`. [Privacy policy](https://openai.com/policies/privacy-policy/)
- **Anthropic** — the AI unlock check contacts `api.anthropic.com`. [Privacy policy](https://www.anthropic.com/legal/privacy)

## License

Apache License 2.0.
