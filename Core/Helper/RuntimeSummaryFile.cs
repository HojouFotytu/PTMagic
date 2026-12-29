using System;
using System.IO;

namespace Core.Helper
{
  public static class RuntimeSummaryFile
  {
    public const string FileName = "LastRuntimeSummary.json";

    // Keep the last complete raid readable until the next one is fully written.
    public static void Publish(string dataDirectory, string json)
    {
      Directory.CreateDirectory(dataDirectory);
      string path = Path.Combine(dataDirectory, FileName);
      string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try
      {
        File.WriteAllText(temporary, json);

        // Monitor checks the timestamp and length before opening the file.
        // Two fast publications can have both the same timestamp and size.
        DateTime previous = File.GetLastWriteTimeUtc(path);
        if (File.GetLastWriteTimeUtc(temporary) <= previous)
          File.SetLastWriteTimeUtc(temporary, previous.AddMilliseconds(1));

        File.Move(temporary, path, overwrite: true);
      }
      catch
      {
        try { File.Delete(temporary); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        throw;
      }
    }
  }
}
