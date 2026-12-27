# Developing PTMagic 3.0

Use the **.NET 10 SDK** on `phase1/market-data-foundation`. Run these PowerShell commands from the repository root. The solution builds Core, PTMagic and Monitor together.

The release version for PTMagic, Core and Monitor is set in [Directory.Build.props](../Directory.Build.props). The build number comes from the Git commit timestamp in Korea Standard Time.

## Build and test offline

The build copies two local settings files into its output. This example supplies distribution defaults only when a file is missing and preserves existing settings.

```powershell
$ErrorActionPreference = 'Stop'
$defaults = 'PTMagic/_defaults/_default_settings_PT_2.x'
foreach ($file in 'settings.general.json', 'settings.analyzer.json') {
    if (-not (Test-Path -LiteralPath "PTMagic/$file")) {
        Copy-Item -LiteralPath "$defaults/$file" -Destination "PTMagic/$file"
    }
}

dotnet build PTMagic.sln --configuration Release
if ($LASTEXITCODE -ne 0) { throw 'Solution build failed' }

dotnet run --project Tests/ConfigurationLifecycle/ConfigurationLifecycle.csproj --configuration Release
if ($LASTEXITCODE -ne 0) { throw 'Configuration lifecycle checks failed' }
```

The test projects are console applications. Use the same `dotnet run` command with the project for your change.

| Area | Test project |
|---|---|
| Candle data and metrics | [Phase1COhlcv](../Tests/Phase1COhlcv/Phase1COhlcv.csproj) |
| Binance quotas and cooldowns | [Phase2AdaptiveAcquisition](../Tests/Phase2AdaptiveAcquisition/Phase2AdaptiveAcquisition.csproj) |
| Trigger expressions | [Phase1TriggerLogic](../Tests/Phase1TriggerLogic/Phase1TriggerLogic.csproj) |
| Monitor settings | [MonitorSettingsRoundTrip](../Tests/MonitorSettingsRoundTrip/MonitorSettingsRoundTrip.csproj) |

See the [regression workflow](../.github/workflows/metric-warning-regression.yml) for the remaining checks. On Windows, if the build reports a locked `Core.dll`, stop the local process using that output directory and rebuild.

## Check a running instance

Use a separate development instance. Configure ProfitTrailer in `PTMagic/settings.general.json` and keep `GeneralSettings.Application.TestMode` enabled. It simulates configuration delivery and global sell-only commands. **Exchange requests still count toward Binance limits.**

For Monitor, copy [the template](DevSettings/Monitor/appsettings.json) to `Monitor/appsettings.json` if missing. Set `PTMagicBasePath` to the instance directory containing both settings files and `_data`. Keep credentials, settings and runtime data local.

[Architecture](ARCHITECTURE.md) · [Contribution rules](../CONTRIBUTING.md)
