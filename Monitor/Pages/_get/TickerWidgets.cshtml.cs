using System;
using System.Collections.Generic;
using System.Linq;
using Core.Main.DataObjects;
using Core.Main.DataObjects.PTMagicData;
using System.IO; 
using Microsoft.AspNetCore.Hosting; 
using Core.Helper;
using Core.Main;

namespace Monitor.Pages {
  public class TickerWidgetsModel : _Internal.BasePageModelSecureAJAX {
    public ProfitTrailerData PTData = null;
    public List<string> MarketsWithSingleSettings = new List<string>();
    private readonly IWebHostEnvironment _hostingEnvironment; 

    public TickerWidgetsModel(IWebHostEnvironment hostingEnvironment)
    {
        _hostingEnvironment = hostingEnvironment;
    }

    public void OnGet() {
      // Initialize Config
      base.Init();
      
      BindData();
    }
    public bool? IsAnalyzerRunning()
    {
      if (String.IsNullOrEmpty(_hostingEnvironment.WebRootPath))
        return null;
      string ptMagicRoot = Directory.GetParent(_hostingEnvironment.WebRootPath)?.Parent?.FullName;
      if (ptMagicRoot == null)
        return null;

      int? state = AnalyzerStateFile.Read(Path.Combine(ptMagicRoot, Constants.PTMagicPathData));
      if (state == Constants.PTMagicBotState_Running)
        return true;
      if (state == Constants.PTMagicBotState_Idle)
        return false;
      return null;
    }

    private void BindData() {
      PTData = this.PtDataObject;
      // Provisional deliveries are compiled without SMS overrides. Do not
      // display historical raid SMS as currently active in ProfitTrailer.
      if (Summary.ConfirmedIncompleteData) return;
      // Get markets with active single settings
      var MarketsWithSingleSettingsData = from x in Summary.MarketSummary
                                          where x.Value.ActiveSingleSettings != null
                                          && x.Value.ActiveSingleSettings.Count > 0
                                          orderby x.Key ascending
                                          select x;

      foreach (var market in MarketsWithSingleSettingsData) {
        // Get the name of all active single market settings
        string activeSettings = string.Empty;
        foreach (var singleSetting in market.Value.ActiveSingleSettings)
        {
            activeSettings += (", " + singleSetting.SettingName);
        }
        activeSettings = activeSettings.Substring(2); // Chop the unrequired comma

        MarketsWithSingleSettings.Add(String.Format("{0} : {1}", market.Key, activeSettings));        
      }
    }
  }
}
