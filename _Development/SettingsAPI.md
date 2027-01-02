# ProfitTrailer settings authentication

For ProfitTrailer 2.6.4, create a dedicated key in **Settings → Security → API Keys**. Select only **Configuration**. In PTMagic Monitor, open **General Settings**, paste the key into **ProfitTrailer Configuration API key**, and save. Leave the field empty on later edits to keep that key. You can also set `GeneralSettings.Application.ProfitTrailerAPIKey` in `settings.general.json` before starting PTMagic.

The Analyzer sends the key as a Bearer token to `/settingsapi/v2/settings/saveAll`. It omits the license even when one is saved. A rejected key never triggers a license retry. After verifying delivery, you can remove the corresponding license from PTMagic. Keep the settings file and its backups private. Use a trusted HTTPS endpoint for remote connections and point directly at the bot without redirects.

For ProfitTrailer 2.6.3, leave the key empty and keep `ProfitTrailerLicense`. This uses `/settingsapi/settings/saveAll`. [ProfitTrailer 2.6.4](https://github.com/taniman/profit-trailer/releases/tag/2.6.4) retires this route 30 days after the first upgraded startup. HTTP 410 means this window has closed. For HTTP 401 or 403 with a key, check the key and its Configuration permission.

`ProfitTrailerServerAPIToken` is separate. Monitor uses it to read bot data. Changing the Configuration key does not migrate that connection.

## More than one bot

Set the extra fields in `settings.general.json`. Match each comma-separated position to the same position in `ProfitTrailerMonitorURLXtra`. Keep empty positions when mixing versions. Leave an entire credential list empty when no extra bot uses it. The primary key is never reused for additional bots.

In this example the first extra bot uses a key and the second uses a license.

```json
{
  "ProfitTrailerMonitorURLXtra": "http://localhost:8082/,http://localhost:8083/",
  "ProfitTrailerAPIKeyXtra": "first-bot-key,",
  "ProfitTrailerLicenseXtra": ",second-bot-license"
}
```

Check the Analyzer log for each target after a settings change. Target 1 is the primary bot. TestMode does not send any updates.

## Local checks

Run `dotnet run --project Tests/SettingsAPI` from the repository root with the .NET 10 SDK. The checks send requests to a temporary loopback server using dummy credentials.
