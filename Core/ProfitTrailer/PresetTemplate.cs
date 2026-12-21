using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Core.Main;
using Core.Main.DataObjects.PTMagicData;

namespace Core.ProfitTrailer
{
  /// <summary>One instance's shared sources for a single raid. Never a selectable Global.</summary>
  public sealed class PresetTemplate
  {
    public const string Folder = "TEMPLATE";
    public static readonly IReadOnlyList<string> FileNames = Array.AsReadOnly(new[]
      { "PAIRS.properties", "DCA.properties", "INDICATORS.properties" });

    private readonly Dictionary<string, List<string>> _sections = new(StringComparer.OrdinalIgnoreCase);

    private PresetTemplate() { }

    public static bool IsFile(string name) => FileNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    public static bool InUse(AnalyzerSettings analyzer) =>
      analyzer.GlobalSettings.Any(setting => setting.UsesTemplate(analyzer));

    // Keep the actual casing for Linux. Two spellings of the same file are ambiguous.
    public static Dictionary<string, string> FindFiles(string basePath)
    {
      string directory = Path.Combine(basePath, Constants.PTMagicPathPresets, Folder);
      var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      if (!Directory.Exists(directory)) return files;
      foreach (string path in Directory.EnumerateFiles(directory))
      {
        string name = Path.GetFileName(path);
        if (IsFile(name) && !files.TryAdd(name, path))
          throw new InvalidOperationException("Duplicate TEMPLATE files in " + directory + " for " + name + ". Keep one spelling.");
      }
      return files;
    }

    public static PresetTemplate Load(string basePath, PresetTemplate previous = null)
    {
      var files = FindFiles(basePath);
      if (files.Count == 0)
        throw new InvalidOperationException("UseTemplate is enabled. Supply at least one of PAIRS.properties, DCA.properties or INDICATORS.properties in _presets/TEMPLATE.");
      var template = new PresetTemplate();
      foreach (var file in files)
        template._sections.Add(Path.GetFileNameWithoutExtension(file.Key),
          Parse(file.Key, File.ReadAllLines(file.Value)));
      // A section may be absent from the outset. Losing a file that supplied
      // active settings must not silently drop those properties on the next raid.
      if (previous != null)
        foreach (var section in previous._sections)
          if (!template._sections.ContainsKey(section.Key) && section.Value.Any(line => Key(line) != null))
            throw new InvalidOperationException($"TEMPLATE/{section.Key}.properties disappeared. Restore it or leave a comment to clear its shared settings.");
      return template;
    }

    // Generated headers belong to the selected Global. Never import its old SMS section.
    internal static bool IsMarker(string line, string marker)
    {
      string text = line.TrimStart();
      return text.StartsWith('#') && text.Substring(1).TrimStart().StartsWith(marker, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsSmsBoundary(string line) => IsMarker(line, "PTMagic_SingleMarketSettings");

    internal static string Key(string line)
    {
      string text = line?.TrimStart();
      if (String.IsNullOrEmpty(text) || text[0] == '#' || text[0] == '!') return null;
      int separator = text.IndexOf('=');
      return separator > 0 ? text.Substring(0, separator).TrimEnd() : null;
    }

    private static List<string> Parse(string name, IEnumerable<string> lines)
    {
      var result = new List<string>();
      var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      int number = 0;
      foreach (string line in lines)
      {
        number++;
        string text = line.TrimStart();
        if (IsSmsBoundary(text)) break;
        if (IsMarker(text, "PTMagic_ActiveSetting") || IsMarker(text, "PTMagic_LastChanged")) continue;
        if (text.Length > 0 && text[0] != '#' && text[0] != '!')
        {
          string key = Key(text);
          if (String.IsNullOrWhiteSpace(key) || key.Any(Char.IsWhiteSpace) || text.IndexOf('\0') >= 0)
            throw new InvalidOperationException($"TEMPLATE/{name} line {number} requires a property name followed by '=' and its value.");
          if (!keys.Add(key))
            throw new InvalidOperationException($"TEMPLATE/{name} line {number} repeats '{key}'. Keep one assignment per key.");
        }
        result.Add(line);
      }
      if (result.Count == 0)
        throw new InvalidOperationException($"TEMPLATE/{name} is empty. Supply properties or a comment for an unused section.");
      return result;
    }

    // Preserve text (including '=' inside a formula) and the order of both sources.
    // Only assignments before the preset's SMS delimiter can shadow shared keys.
    public List<string> Merge(string fileType, List<string> preset, string source,
      out List<string> inherited, out List<string> overridden)
    {
      inherited = new List<string>();
      overridden = new List<string>();
      _sections.TryGetValue(fileType, out var shared);
      var local = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (string line in preset)
      {
        if (IsSmsBoundary(line)) break;
        string key = Key(line);
        if (key != null && !local.Add(key))
          throw new InvalidOperationException($"{source} repeats '{key}'. Keep one assignment per key when using TEMPLATE.");
      }
      if (shared == null) return preset;
      var merged = new List<string>(shared.Count + preset.Count);
      foreach (string line in shared)
      {
        string key = Key(line);
        if (key != null && local.Contains(key))
        {
          overridden.Add(key);
          continue;
        }
        if (key != null) inherited.Add(key);
        merged.Add(line);
      }
      merged.AddRange(preset);
      return merged;
    }

    // Validate the editor's text before an atomic replacement. Readers see a complete file.
    public static void Save(string basePath, string name, string content)
    {
      if (!IsFile(name)) throw new InvalidOperationException("Unknown TEMPLATE file.");
      var lines = new List<string>();
      using (var reader = new StringReader(content ?? ""))
        while (reader.ReadLine() is string line) lines.Add(line);
      Parse(name, lines);
      if (!FindFiles(basePath).TryGetValue(name, out string path))
      {
        string directory = Path.Combine(basePath, Constants.PTMagicPathPresets, Folder);
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, FileNames.Single(item => item.Equals(name, StringComparison.OrdinalIgnoreCase)));
      }
      string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try
      {
        File.WriteAllText(temporary, content);
        File.Move(temporary, path, true);
      }
      finally
      {
        if (File.Exists(temporary)) File.Delete(temporary);
      }
    }
  }
}
