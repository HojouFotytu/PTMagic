using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Core.Helper;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;

namespace Monitor._Internal
{
  // One per Monitor process. The ticker, pages and live chart share the current
  // raid, but neither the JSON text nor the switch log belongs in the cache.
  public sealed class RuntimeSummaryReader
  {
    private readonly object _gate = new object();
    private Snapshot _current;
    private sealed record Snapshot(string Path, (DateTime Modified, long Length) Stamp, CurrentSummary Data);

    private sealed class CurrentSummary : Summary
    {
      // Keep configuration fallbacks and the Status page's log request-local.
      // Nested market data and strategy lists are read-only to Monitor.
      public Summary ForRequest(List<GlobalSettingSummary> history = null)
      {
        var copy = (Summary)MemberwiseClone();
        copy.GlobalSettingSummary = history ?? new List<GlobalSettingSummary>();
        return copy;
      }
    }

    private sealed class SwitchHistory
    {
      public DateTime LastRuntime { get; set; }
      public List<GlobalSettingSummary> GlobalSettingSummary { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
      var resolver = new DefaultJsonTypeInfoResolver();
      resolver.Modifiers.Add(type =>
      {
        if (type.Type == typeof(CurrentSummary))
          type.Properties.Remove(type.Properties.Single(p => p.Name == nameof(Summary.GlobalSettingSummary)));
      });
      return new JsonSerializerOptions
      {
        TypeInfoResolver = resolver,
        IncludeFields = true, // MarketTrendChange uses public fields.
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals | JsonNumberHandling.AllowReadingFromString
      };
    }

    public Summary GetCurrent(string basePath) => GetSnapshot(basePath)?.Data.ForRequest();

    // Only the authenticated Status & Summary request needs this projection.
    // Don't hold the shared lock while reading the potentially very large log.
    public Summary ReadForStatus(string basePath)
    {
      for (int attempt = 0; attempt < 2; attempt++)
      {
        var snapshot = GetSnapshot(basePath);
        if (snapshot == null || GetStamp(snapshot.Path) != snapshot.Stamp) continue;
        var history = Read<SwitchHistory>(snapshot.Path, snapshot.Stamp);
        if (history?.GlobalSettingSummary != null && history.LastRuntime == snapshot.Data.LastRuntime)
          return snapshot.Data.ForRequest(history.GlobalSettingSummary);
        if (GetStamp(snapshot.Path) == snapshot.Stamp) break;
      }
      return null;
    }

    private Snapshot GetSnapshot(string basePath)
    {
      string path = Path.Combine(basePath, Constants.PTMagicPathData, RuntimeSummaryFile.FileName);
      lock (_gate)
      {
        if (_current?.Path != path) _current = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
          var stamp = GetStamp(path);
          if (stamp == null)
          {
            _current = null;
            break;
          }
          if (_current?.Stamp == stamp) break;
          var summary = Read<CurrentSummary>(path, stamp.Value);
          if (summary != null && summary.LastRuntime > Constants.confMinDate)
          {
            _current = new Snapshot(path, stamp.Value, summary);
            break;
          }
          // Only retry immediately if a publication raced the read. Never mark
          // an incomplete first raid or a failed refresh as successfully read.
          if (GetStamp(path) == stamp) break;
        }
        return _current;
      }
    }

    private static (DateTime Modified, long Length)? GetStamp(string path)
    {
      var file = new FileInfo(path);
      return file.Exists ? (file.LastWriteTimeUtc, file.Length) : null;
    }

    private static T Read<T>(string path, (DateTime Modified, long Length) stamp) where T : class
    {
      try
      {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
          FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
        var data = JsonSerializer.Deserialize<T>(stream, Options);
        return GetStamp(path) == stamp ? data : null;
      }
      catch (IOException) { return null; }
      catch (UnauthorizedAccessException) { return null; }
      catch (JsonException) { return null; }
    }
  }
}
