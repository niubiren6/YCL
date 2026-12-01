# YCL

A lightweight, self-contained Minecraft: Java Edition launcher for Windows, written in C# + WPF.

YCL is an independent project. It talks to the official Mojang / Microsoft endpoints directly
(version manifest, libraries, assets, Xbox Live and Minecraft Services authentication) and
does not bundle or redistribute any Minecraft files.

> Not affiliated with, endorsed by, or associated with Mojang Studios or Microsoft.

![YCL](docs/screenshot.png)

![Download page](docs/screenshot-download.png)

## Features

- **Version management** — scans local `versions` folders, resolves `inheritsFrom` chains.
- **Mod loaders**
  - **Fabric** — fetched and installed from the official Fabric meta API.
  - **Forge** — installer downloaded from Maven and executed with `--installClient`.
  - **OptiFine** — the official installer is interactive, so YCL runs a locally
    downloaded OptiFine installer jar.
- **Vanilla install** — downloads the client jar, libraries, asset index/objects and log config
  with SHA-1 verification and parallel downloads; supports the BMCLAPI mirror.
- **Accounts**
  - Offline accounts (UUID derived from `OfflinePlayer:<name>`).
  - Microsoft accounts via the OAuth 2.0 **device code** flow:
    `devicecode → token → Xbox Live → XSTS → Minecraft Services → profile`.
    The Microsoft refresh token is stored locally so the session can be renewed.
- **Community resources** — search and download mods, modpacks, resource packs and shaders from the
  public **Modrinth** API. Files are saved to `mods`, `resourcepacks` or `shaderpacks`;
  modpacks are installed as isolated instances (the required Fabric/Forge loader is installed
  automatically and the instance uses its own game directory when it contains `mods`).
- **Launching** — builds the JVM/game command line from the version JSON (`arguments.jvm/game`,
  legacy `minecraftArguments`), handles `rules`/`features`, extracts legacy natives,
  captures the game's stdout/stderr into the launcher log.
- **Java detection** — JAVA_HOME, PATH, common install directories and the official
  `.minecraft/runtime` runtimes; picks a Java that satisfies the version's `javaVersion`.

## Requirements

- Windows 10/11, .NET Framework 4.8 (included with Windows).
- A JDK for the versions you want to play (Minecraft 1.17+ needs Java 17, 1.20.5+ needs Java 21).
- Visual Studio 2022 Build Tools (or any MSBuild 17) + .NET SDK to build from source.

## Build & run

```powershell
dotnet restore YCL.csproj
msbuild YCL.csproj /p:Configuration=Release
.\bin\Release\net48\YCL.exe
```

Or run `build.cmd` / `run.cmd` in the repository root.

## Configuration

Settings are stored in `YCL\config.json` next to the executable:

| Key | Meaning |
| --- | --- |
| `McDir` | `.minecraft` directory (empty = `%APPDATA%\.minecraft`) |
| `JavaPath` | explicit `java.exe` (empty = auto-detect) |
| `MemoryMB` | max heap size |
| `DownloadSource` | `bmclapi` (mirror) or `official` |
| `MsClientId` | Azure application (client) ID used for Microsoft sign-in |

### Microsoft sign-in setup

1. Register an application in Microsoft Entra ID (account type:
   *Accounts in any organizational directory and personal Microsoft accounts*).
2. Enable **Allow public client flows** (device code flow).
3. Put the *Application (client) ID* into `MsClientId`.
4. Access to `api.minecraftservices.com` must be approved by Mojang for new application IDs
   (see <https://aka.ms/mce-reviewappid>); until then Minecraft sign-in fails with
   `Invalid app registration`.

## Project layout

```
App.xaml(.cs)           Application entry, global styles, crash handling
MainWindow.xaml(.cs)    UI: launch / download / settings pages
Core/Paths.cs           Paths (exe, data directory, .minecraft)
Core/Config.cs          config.json model and persistence
Core/Log.cs             File log + UI event
Core/Downloader.cs      HTTP client: mirror rewrite, retries, SHA-1, parallel downloads
Minecraft/McVersion.cs  Version model, library parsing, rule evaluation, inheritance merge
Minecraft/VersionService.cs  Manifest download and local version scanning
Minecraft/Installer.cs  Vanilla installation pipeline
Minecraft/Auth.cs       Offline accounts and Microsoft device-code sign-in
Minecraft/JavaFinder.cs Java discovery and probing
Minecraft/Launcher.cs   Command line assembly and process launch
```

## Credits

- Version / loader icons under `Assets/Blocks` are Minecraft block textures
  (originally exported by Plain Craft Launcher) used to visually identify
  game versions and loaders.
- Community resource data and icons are provided by the public
  [Modrinth](https://modrinth.com) API.

## License

MIT — see [LICENSE](LICENSE).
