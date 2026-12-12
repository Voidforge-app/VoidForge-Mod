using System.Reflection;
using System.Text.RegularExpressions;
using UnityEngine;

namespace BlueprintExtractor.Infrastructure;

/**
 * Resolves the game's version and revision strings at runtime via reflection.
 * Uses dynamic type lookup because Owlcat moves/renames the GameVersion class between patches.
 */
public static class GameVersionHelper {
  public static string GetVersion() {
    try {
      var gameVersionType = FindGameVersionType();

      var getVersionMethod = gameVersionType?.GetMethod("GetVersion", BindingFlags.Public | BindingFlags.Static);
      if (getVersionMethod != null) {
        var versionResult = getVersionMethod.Invoke(null, getVersionMethod.GetParameters().Length > 0 ? [0] : null);

        if (versionResult is string versionString
            && !string.IsNullOrEmpty(versionString)
            && !string.Equals(versionString, "unknown", StringComparison.OrdinalIgnoreCase)
           ) {
          return versionString;
        }
      }
    }
    catch {
      // Fall back to the installed game's Version.info below.
    }

    var versionInfo = ReadVersionInfo();
    if (versionInfo.Version != "unknown") return versionInfo.Version;

    return Application.version ?? "unknown";
  }

  public static string GetRevision() {
    try {
      var gameVersionType = FindGameVersionType();

      var revisionProperty = gameVersionType?.GetProperty("Revision", BindingFlags.Public | BindingFlags.Static);
      var revision = revisionProperty?.GetValue(null)?.ToString();

      if (!string.IsNullOrWhiteSpace(revision) && !string.Equals(revision, "unknown", StringComparison.OrdinalIgnoreCase)) {
        return revision;
      }
    }
    catch {
      // Fall back to the installed game's Version.info below.
    }

    return ReadVersionInfo().Revision;
  }

  private static (string Version, string Revision) ReadVersionInfo() {
    try {
      var versionInfoPath = Path.Combine(Application.dataPath, "StreamingAssets", "Version.info");
      var line = File.ReadLines(versionInfoPath).FirstOrDefault();

      if (string.IsNullOrWhiteSpace(line)) return ("unknown", "unknown");

      var versionMatch = Regex.Match(line, @"\d+\.\d+\.\d+\.\d+");
      var version = versionMatch.Success ? versionMatch.Value : "unknown";

      return (version, line.Trim());
    }
    catch {
      return ("unknown", "unknown");
    }
  }

  /**
   * Locates the Kingmaker GameVersion type dynamically.
   * Name and namespace can shift between patches, so we search all loaded assemblies.
   */
  private static Type FindGameVersionType() {
    return AppDomain.CurrentDomain.GetAssemblies()
      .SelectMany(assembly => {
        try {
          return assembly.GetTypes();
        }
        catch {
          return [];
        }
      })
      .FirstOrDefault(type => type.Name == "GameVersion" && type.Namespace?.Contains("Kingmaker") == true);
  }
}