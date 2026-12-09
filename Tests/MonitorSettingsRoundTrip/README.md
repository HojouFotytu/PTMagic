# Monitor settings form acceptance

## December 9 — Candle interval settings acceptance

37/37 checks PASS in [GitHub Actions run #40](https://github.com/HojouFotytu/PTMagic/actions/runs/48231275493) at `f5eff7daafd70b1006d6d2d6de52e8164c821793`. Invalid source choices are rejected; incompatible Exchange trend durations are saved unchanged with warnings, and their dependent trigger conditions remain unavailable. Live browser verification remains separate.

## December 3 — PT Data default period (source regression)

The production PTDataModel initializes HistoryCount to 7 and HistoryUnit to days. A focused acceptance case checks both and the resulting 7d export range. All available remains a selectable alternative. Native harness execution pending.

## December 3 — Linux reboot ticker state regression (source only)

Instantiate the production `TickerWidgetsModel` against two isolated instance directories and the shared `AnalyzerStateFile` protocol. Verify missing directories and state, running and idle states, contention without a request exception, independent instance locks, recovery after release, malformed/unknown integer state, and persistent lock sentinel. The ticker no longer creates `analyzerStateMutex` and does not require `/run/user/<uid>`. Missing or unavailable state does not change the summary-based health rules; Health tooltip identifies unavailable state. Native build, harness and logged-out Linux PM2 reboot acceptance pending.

## November 26 Global Description and ticker metadata — source only

Production `GlobalSetting.Description` is an optional string persisted by `AnalyzerSettingsForm` and edited in the Monitor Global Settings form, including the Default Global. Ticker Global (i) uses the HTML-escaped description, preserves instance/delivery/SOM context, and no longer displays name hover on the text; SMS ticker text hover removed while SMS info icon stays. The Settings strategy repository subsequently advanced both Analyzer metadata versions to 0.10.3 with CONDITION/RESPONSE Description strings (18 LONG, 20 SHORT). The previously reported native **28-check PASS** predates these changes. Additional description roundtrip regression was added in source; the current suite count and new PASS have NOT been confirmed by a user run. Live Monitor behavior/installed schema must be verified after upgrading the application, otherwise old engine/Monitor builds may ignore descriptions.


Status: **all 28 checks passed in the user's .NET 10.0.403 run at source `86c2ea3ff430b62e654f929a222935ec53ea8fa6`.** Native build and harness execution remain user-owned under D-021. Browser acceptance remains separate from the production form round-trip results.

The harness links the production `Monitor/Configuration/AnalyzerSettingsForm.cs` used by `SettingsAnalyzerModel.OnPost`, together with the production `AnalyzerSettingsEditor.cs` row projection used by the AJAX pages and `AnalyzerSettingsStore.cs` file commit. It does not implement an alternate save algorithm. The fixture converts production row values and selected HTML options into posted form fields, then calls the same detached-copy validation and transformation used by the Monitor. Two isolated temporary-file cases cover atomic commit, same-revision rejection and failed replacement without mutation of the source object or original file.

Coverage includes full no-edit equality, multiple Metric/Tag rows sharing one trend, precise threshold edits, row deletion and ordering, multiple additions, interleaved SMS metric/age/volume rows, timed/volume/metric OffTriggers, inactive field preservation, checkbox transitions, unrendered settings, property types/formulas/suffixes, HTML-encoded names, non-English culture, stale revision and incomplete AJAX guards, duplicate/index-alias identities, repeated scalar fields, missing references, malformed expressions and several new settings in one form.

From the PTMagic repository root, on the user's .NET 10 environment:

```powershell
dotnet run --project Tests/MonitorSettingsRoundTrip/MonitorSettingsRoundTrip.csproj
```

Expected final line after a successful run:

```text
Monitor production settings roundtrip checks passed: 28.
```

## Native Monitor smoke test still required

Build the Monitor, open Analyzer Settings and use a configuration with at least two global activation triggers, two SMS activation triggers and two SMS off-triggers referring to the same MarketTrend but different Metric/Tag values. Include tagged age/volume rows and full-precision decimal thresholds. Save without editing and compare the parsed analyzer JSON; formatting/comments are intentionally rewritten by the existing configuration writer. Then edit the second shared-trend row, add two rows, remove one row and save again. Verify each intended row and every unaffected field.

Also verify renaming a referenced trend, adding a trend and selecting it before saving, adding the first SMS to an empty list, adding several settings before saving, removing every off-trigger/property, unchecked checkboxes, custom tagged Boolean expressions and a page loaded before an external analyzer-settings edit. The stale page must refuse to overwrite the newer file. A failed AJAX section must keep saving unavailable. The only default fallback cannot be removed and an unsupported Exchange timeframe cannot be saved. Confirm correlation values display without `%`, history warnings remain visible, and Status Summary distinguishes selected from confirmed applied configuration.

This console harness does not execute Razor rendering, browser JavaScript or the full live Monitor. Those remain explicit native acceptance gates. Atomic-file tests use only newly created temporary fixture directories.
