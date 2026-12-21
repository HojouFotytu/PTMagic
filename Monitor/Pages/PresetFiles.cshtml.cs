using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Core.Main.DataObjects.PTMagicData;
using Core.ProfitTrailer;

namespace Monitor.Pages
{
  public class PresetFilesModel : _Internal.BasePageModelSecure
  {
    public List<GlobalSetting> GlobalSettingsWithPresets = new List<GlobalSetting>();
    public Dictionary<string, string> TemplateFiles = new(StringComparer.OrdinalIgnoreCase);
    public string TemplateError = "";
    public Dictionary<GlobalSetting, List<TemplateSource>> Sources = new();

    public record TemplateSource(string Group, string[] Inherited, string[] Overridden, string[] Adjusted);

    public void OnGet()
    {
      base.Init();
      BindData();
    }

    public void BindData()
    {
      if (GetStringParameter("n", "") == "PresetFileSaved")
      {
        NotifyHeadline = "Preset File Saved!";
        NotifyMessage = "The next analysis will use the updated file for participating Globals.";
        NotifyType = "success";
      }

      var analyzer = PTMagicConfiguration.AnalyzerSettings;
      GlobalSettingsWithPresets = analyzer.GlobalSettings.Where(setting =>
        setting.PairsProperties?.ContainsKey("File") == true || setting.DCAProperties?.ContainsKey("File") == true ||
        setting.IndicatorsProperties?.ContainsKey("File") == true || setting.UsesTemplate(analyzer)).ToList();

      try
      {
        TemplateFiles = PresetTemplate.FindFiles(PTMagicBasePath);
        if (!PresetTemplate.InUse(analyzer)) return;
        var template = PresetTemplate.Load(PTMagicBasePath);
        var fallback = analyzer.GlobalSettings.FirstOrDefault(item => String.Equals(item.SettingName, "default", StringComparison.OrdinalIgnoreCase))
          ?? analyzer.GlobalSettings.FirstOrDefault(item => item.SettingName.Contains("default", StringComparison.OrdinalIgnoreCase));
        foreach (var setting in GlobalSettingsWithPresets.Where(item => item.UsesTemplate(analyzer)))
          Sources[setting] = Describe(PTMagicBasePath, template, setting, fallback);
      }
      catch (Exception error) when (error is InvalidOperationException || error is IOException || error is UnauthorizedAccessException)
      {
        TemplateError = error.Message;
      }
    }

    public static List<TemplateSource> Describe(string basePath, PresetTemplate template, GlobalSetting setting, GlobalSetting fallback)
    {
      var sources = new List<TemplateSource>();
      foreach (string name in PresetTemplate.FileNames)
      {
        string group = Path.GetFileNameWithoutExtension(name);
        var (path, properties) = SettingsHandler.ResolvePreset(basePath, group, setting, fallback);
        template.Merge(group, System.IO.File.ReadAllLines(path).ToList(), path, out var inherited, out var overridden);
        if (inherited.Count + overridden.Count == 0) continue;
        var adjusted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (properties != null)
          foreach (string key in properties.Keys.Where(key => key != "File"))
            adjusted.Add(key.Replace("_OFFSETPERCENT", "").Replace("_OFFSET", ""));
        sources.Add(new TemplateSource(group, inherited.Where(key => !adjusted.Contains(key)).ToArray(),
          overridden.ToArray(), inherited.Concat(overridden).Where(adjusted.Contains).ToArray()));
      }
      return sources;
    }
  }
}
