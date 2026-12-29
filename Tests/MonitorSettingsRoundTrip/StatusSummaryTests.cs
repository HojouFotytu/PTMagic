using Core.Main.DataObjects.PTMagicData;
using Monitor.Pages;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

internal static class StatusSummaryTests
{
  internal static void Run()
  {
    var now = new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
    var page = new StatusSummaryModel();
    var history = page.Summary.GlobalSettingSummary;
    void Add(string name, int hoursAgo, int hoursActive) => history.Add(new GlobalSettingSummary
    {
      SettingName = name, SwitchDateTime = now.AddHours(-hoursAgo), ActiveSeconds = hoursActive * 3600
    });

    Add("RiseFast", 81, 51);
    Add("Pause", 30, 18);
    Add("Recovery", 12, 6);
    Add("RiseFast", 6, 6);
    string original = JsonConvert.SerializeObject(history);
    for (int refresh = 0; refresh < 2; refresh++)
    {
      page.BuildSettingsDistributionCharts(now);
      Expect(page.SettingsDistribution24hChartDataJSON, ("Recovery", 25), ("Rise Fast", 25), ("Pause", 50));
      Expect(page.SettingsDistribution3dChartDataJSON, ("Pause", 25), ("Recovery", 8.33), ("Rise Fast", 66.67));
      if (JsonConvert.SerializeObject(history) != original)
        throw new InvalidOperationException("Rendering a distribution changed the switch log.");
    }

    history.Clear();
    Add("Expired", 75, 3);
    Add("Earlier", 72, 48);
    Add("AtBoundary", 24, 12);
    Add("Latest", 12, 12);
    page.BuildSettingsDistributionCharts(now);
    Expect(page.SettingsDistribution24hChartDataJSON, ("At Boundary", 50), ("Latest", 50));
    Expect(page.SettingsDistribution3dChartDataJSON, ("Earlier", 66.67), ("At Boundary", 16.67), ("Latest", 16.67));

    history.Clear();
    Add("First", 1, 0);
    page.BuildSettingsDistributionCharts(now);
    if (page.SettingsDistribution24hChartDataJSON != "" || page.SettingsDistribution3dChartDataJSON != "")
      throw new InvalidOperationException("A zero-duration history must not emit a NaN distribution.");
  }

  private static void Expect(string chart, params (string Label, double Percent)[] expected)
  {
    var actual = JArray.Parse(chart).Select(point => ((string)point["label"], (double)point["value"]));
    if (!actual.SequenceEqual(expected))
      throw new InvalidOperationException("Unexpected setting distribution " + chart);
  }
}
