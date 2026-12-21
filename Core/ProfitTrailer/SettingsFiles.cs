using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Core.Main;
using Core.Helper;
using Core.Main.DataObjects.PTMagicData;

namespace Core.ProfitTrailer
{
  public static class SettingsFiles
  {
    private static FileSystemWatcher _presetFileWatcher;

    public static FileSystemWatcher PresetFileWatcher
    {
      get
      {
        if (_presetFileWatcher == null)
        {
          _presetFileWatcher = new FileSystemWatcher()
          {
            Path = Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + Constants.PTMagicPathPresets,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
            Filter = "",
            IncludeSubdirectories = true
          };
        }

        return _presetFileWatcher;
      }
    }

    public static string GetActiveSettingFromFile(string filePath, PTMagicConfiguration systemConfiguration, LogHelper log)
    {
      string result = "";

      if (File.Exists(filePath))
      {
        StreamReader sr = new StreamReader(filePath);
        try
        {
          string line = sr.ReadLine();
          while (line != null)
          {
            if (line.IndexOf("PTMagic_ActiveSetting", StringComparison.InvariantCultureIgnoreCase) > -1)
            {
              result = line.Replace("PTMagic_ActiveSetting", "", StringComparison.InvariantCultureIgnoreCase);
              result = result.Replace("#", "");
              result = result.Replace("=", "").Trim();
              result = SystemHelper.StripBadCode(result, Constants.WhiteListProperties);
              break;
            }
            line = sr.ReadLine();
          }
        }
        catch { }
        finally
        {
          sr.Close();
        }
      }

      return result;
    }


    public static List<string> GetPresetFileLinesAsList(string settingName, string fileName, PTMagicConfiguration systemConfiguration)
    {
      return SettingsFiles.GetPresetFileLinesAsList(Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar, settingName, fileName, systemConfiguration);
    }

    public static List<string> GetPresetFileLinesAsList(string baseFolderPath, string settingName, string fileName, PTMagicConfiguration systemConfiguration)
    {
      string path = GetPresetPath(baseFolderPath, settingName, fileName);
      return File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();
    }

    public static string GetPresetPath(string baseFolderPath, string settingName, string fileName)
    {
      string directory = Path.Combine(baseFolderPath, Constants.PTMagicPathPresets);
      string path = directory + Path.DirectorySeparatorChar + settingName + Path.DirectorySeparatorChar +
        fileName.Replace(".PROPERTIES", ".properties");
      // The packaged Default files use .PROPERTIES. A configured .properties file still wins.
      if (!File.Exists(path) && path.EndsWith(".properties", StringComparison.Ordinal))
      {
        string upper = Path.ChangeExtension(path, ".PROPERTIES");
        if (File.Exists(upper)) return upper;
      }
      return path;
    }

    public static bool CheckPresets(PTMagicConfiguration systemConfiguration, LogHelper log, bool forceCheck)
    {
      if (!forceCheck)
      {

        // If the check is not enforced, check for file changes
        string[] presetFilePaths = Directory.GetFiles(Directory.GetCurrentDirectory() + Path.DirectorySeparatorChar + Constants.PTMagicPathPresets, "*.*", SearchOption.AllDirectories);
        foreach (string presetFilePath in presetFilePaths)
        {
          // TEMPLATE is read on each participating raid and compared in the final payload.
          if (Path.GetFileName(Path.GetDirectoryName(presetFilePath)) == PresetTemplate.Folder) continue;
          if (presetFilePath.IndexOf(".properties", StringComparison.InvariantCultureIgnoreCase) > -1)
          {
            FileInfo presetFile = new FileInfo(presetFilePath);
            if (presetFile.LastWriteTimeUtc > DateTime.UtcNow.AddMinutes(-systemConfiguration.AnalyzerSettings.MarketAnalyzer.IntervalMinutes).AddSeconds(2))
            {

              // File has changed recently, force preparation check
              log.DoLogInfo("Preset files changed, enforcing preparation check...");
              forceCheck = true;
              break;
            }
          }
        }
      }

      if (forceCheck)
      {
        log.DoLogInfo("Checking automated settings for presets...");
        foreach (GlobalSetting setting in systemConfiguration.AnalyzerSettings.GlobalSettings)
        {
          if (setting.PairsProperties != null)
          {
            if (setting.PairsProperties.ContainsKey("File"))
            {
              setting.PairsProperties["File"] = SystemHelper.PropertyToString(setting.PairsProperties["File"]).Replace(".PROPERTIES", ".properties");

              // Check preset PAIRS.PROPERTIES for header lines
              string settingPairsPropertiesPath = GetPresetPath(Directory.GetCurrentDirectory(), setting.SettingName, setting.PairsProperties["File"].ToString());
              string headerPairsSetting = SettingsFiles.GetActiveSettingFromFile(settingPairsPropertiesPath, systemConfiguration, log);
              if (headerPairsSetting.Equals(""))
              {
                if (!File.Exists(settingPairsPropertiesPath))
                {
                  Exception ex = new Exception("Not able to find preset file " + SystemHelper.PropertyToString(setting.PairsProperties["File"]) + " for '" + setting.SettingName + "'");
                  log.DoLogCritical("Not able to find preset file " + SystemHelper.PropertyToString(setting.PairsProperties["File"]) + " for '" + setting.SettingName + "'", ex);
                  throw ex;
                }

              }

              log.DoLogInfo("Prepared " + SystemHelper.PropertyToString(setting.PairsProperties["File"]) + " for '" + setting.SettingName + "'");
            }
          }

          if (setting.DCAProperties != null)
          {
            if (setting.DCAProperties.ContainsKey("File"))
            {
              setting.DCAProperties["File"] = SystemHelper.PropertyToString(setting.DCAProperties["File"]).Replace(".PROPERTIES", ".properties");

              // Check preset DCA.PROPERTIES for header lines
              string settingDCAPropertiesPath = GetPresetPath(Directory.GetCurrentDirectory(), setting.SettingName, setting.DCAProperties["File"].ToString());
              string headerDCASetting = SettingsFiles.GetActiveSettingFromFile(settingDCAPropertiesPath, systemConfiguration, log);
              if (headerDCASetting.Equals(""))
              {
                if (!File.Exists(settingDCAPropertiesPath))
                {
                  Exception ex = new Exception("Not able to find preset file " + SystemHelper.PropertyToString(setting.DCAProperties["File"]) + " for '" + setting.SettingName + "'");
                  log.DoLogCritical("Not able to find preset file " + SystemHelper.PropertyToString(setting.DCAProperties["File"]) + " for '" + setting.SettingName + "'", ex);
                  throw ex;
                }
              }

              log.DoLogInfo("Prepared " + SystemHelper.PropertyToString(setting.DCAProperties["File"]) + " for '" + setting.SettingName + "'");
            }
          }

          if (setting.IndicatorsProperties != null)
          {
            if (setting.IndicatorsProperties.ContainsKey("File"))
            {
              setting.IndicatorsProperties["File"] = SystemHelper.PropertyToString(setting.IndicatorsProperties["File"]).Replace(".PROPERTIES", ".properties");

              // Check preset INDICATORS.PROPERTIES for header lines
              string settingIndicatorsPropertiesPath = GetPresetPath(Directory.GetCurrentDirectory(), setting.SettingName, setting.IndicatorsProperties["File"].ToString());
              string headerIndicatorsSetting = SettingsFiles.GetActiveSettingFromFile(settingIndicatorsPropertiesPath, systemConfiguration, log);
              if (headerIndicatorsSetting.Equals(""))
              {
                if (!File.Exists(settingIndicatorsPropertiesPath))
                {
                  Exception ex = new Exception("Not able to find preset file " + SystemHelper.PropertyToString(setting.IndicatorsProperties["File"]) + " for '" + setting.SettingName + "'");
                  log.DoLogCritical("Not able to find preset file " + SystemHelper.PropertyToString(setting.IndicatorsProperties["File"]) + " for '" + setting.SettingName + "'", ex);
                  throw ex;
                }
              }

              log.DoLogInfo("Prepared " + SystemHelper.PropertyToString(setting.IndicatorsProperties["File"]) + " for '" + setting.SettingName + "'");
            }
          }
        }
      }

      return forceCheck;
    }
  }
}