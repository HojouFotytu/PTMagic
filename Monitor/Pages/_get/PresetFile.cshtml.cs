using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Core.Main;
using Core.Helper;
using Core.Main.DataObjects.PTMagicData;
using Core.MarketAnalyzer;
using Core.ProfitTrailer;

namespace Monitor.Pages {
  public class PresetFileModel : _Internal.BasePageModelSecureAJAX {
    public string FileName = "";
    public string SettingName = "";
    public string FileContent = "";

    public void OnGet() {
      base.Init();
      
      BindData();
    }

    private void BindData() {
      FileName = GetStringParameter("f", "");
      SettingName = GetStringParameter("gs", "");

      if (!FileName.Equals("") && !SettingName.Equals("")) {
        if (SettingName.Equals(PresetTemplate.Folder, StringComparison.OrdinalIgnoreCase))
        {
          if (!PresetTemplate.IsFile(FileName)) throw new InvalidOperationException("Unknown TEMPLATE file.");
          if (PresetTemplate.FindFiles(PTMagicBasePath).TryGetValue(FileName, out var path))
            FileContent = System.IO.File.ReadAllText(path);
        }
        else
        {
          List<string> presetFileLines = SettingsFiles.GetPresetFileLinesAsList(PTMagicBasePath, SettingName, FileName, PTMagicConfiguration);
          FileContent = SystemHelper.ConvertListToTokenString(presetFileLines, Environment.NewLine, false);
        }
      }
    }
  }
}
