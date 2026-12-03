using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Core.Helper
{
  /// <summary>Shared AnalyzerState protocol for Core and Monitor, independent of OS login sessions.</summary>
  public static class AnalyzerStateFile
  {
    private const string StateName = "AnalyzerState";
    private const string LockName = "AnalyzerState.lock";

    public static void Write(string dataDirectory, int state)
    {
      Directory.CreateDirectory(dataDirectory);
      using (Acquire(dataDirectory, TimeSpan.FromSeconds(10)))
      {
        File.WriteAllText(Path.Combine(dataDirectory, StateName),
          state.ToString(CultureInfo.InvariantCulture));
      }
    }

    // Null means unavailable, not idle. Ticker requests must not wait for
    // the writer's full retry budget.
    public static int? Read(string dataDirectory)
    {
      if (!Directory.Exists(dataDirectory))
        return null;

      try
      {
        using (Acquire(dataDirectory, TimeSpan.FromMilliseconds(250)))
        {
          string value = File.ReadAllText(Path.Combine(dataDirectory, StateName));
          return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int state)
            ? state : (int?)null;
        }
      }
      catch (IOException)
      {
        return null;
      }
      catch (UnauthorizedAccessException)
      {
        return null;
      }
    }

    private static FileStream Acquire(string dataDirectory, TimeSpan timeout)
    {
      string lockPath = Path.Combine(dataDirectory, LockName);
      var elapsed = Stopwatch.StartNew();
      while (true)
      {
        try
        {
          // Both processes acquire the same exclusive lock. Never delete the
          // sentinel: a waiter may already have opened the same inode.
          return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) when (elapsed.Elapsed < timeout)
        {
          Thread.Sleep(50);
        }
      }
    }
  }
}
