using System;
using System.Linq;
using Core.Helper;
using Core.Main.DataObjects.PTMagicData;

namespace Monitor._Internal
{
  public sealed class BuildStatus
  {
    // This assembly belongs to Monitor. Only the raid can identify the running Core.
    private static readonly string MonitorBuild = BuildNumber(BuildIdentity.CommitBuildNumber);
    private static readonly string MonitorRevision = BuildIdentity.SourceRevision;

    public string Tooltip { get; }
    public bool Mismatch { get; }
    public bool BothKnown { get; }

    public BuildStatus(Summary summary)
    {
      string coreBuild = BuildNumber(summary?.BuildNumber);
      BothKnown = coreBuild != null && MonitorBuild != null;
      Tooltip = $"Core build {coreBuild ?? "unavailable"}\nMonitor build {MonitorBuild ?? "unavailable"}";
      if (BothKnown && coreBuild != MonitorBuild)
      {
        Mismatch = true;
        Tooltip += "\nBuilds differ.";
      }
      else if (KnownRevision(summary?.SourceRevision) && KnownRevision(MonitorRevision)
        && !String.Equals(summary.SourceRevision, MonitorRevision, StringComparison.OrdinalIgnoreCase))
      {
        // Older raids only recorded a revision. Two commits can also share a build minute.
        Mismatch = true;
        Tooltip += "\nSource revisions differ.";
      }
    }

    private static string BuildNumber(string value) =>
      value?.Length == 12 && value.All(Char.IsAsciiDigit) ? value : null;

    private static bool KnownRevision(string value) =>
      !String.IsNullOrWhiteSpace(value) && !String.Equals(value, "unknown", StringComparison.OrdinalIgnoreCase);
  }
}
