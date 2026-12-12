/**
 * VoidForge interactive export pipeline.
 *
 * Orchestrates the full export workflow:
 *   1. Auto-detects game root and version
 *   2. Runs static extraction
 *   3. Prompts user to run the runtime mod export
 *   4. Merges runtime + static into the final output
 *   5. Optionally uploads via the Uploader project
 */

using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;

var gameRoot = args.Length > 0 && !args[0].StartsWith("--") ? args[0] : null;
string? outputBase = null;
string? versionOverride = null;
var skipUpload = false;

for (var i = 0; i < args.Length; i++)
  switch (args[i]) {
    case "--output" when i + 1 < args.Length:
      outputBase = args[++i];
      break;

    case "--version" when i + 1 < args.Length:
      versionOverride = args[++i];
      break;

    case "--no-upload":
      skipUpload = true;
      break;

    case "--help":
      PrintUsage();
      return 0;
  }

PrintBanner();

// Step 1: Find the game root
gameRoot ??= DetectGameRoot() ?? PromptGameRoot();
var version = versionOverride ?? DetectVersion(gameRoot);
var outputDirectory = ResolveOutputDirectory(version, outputBase);

Console.WriteLine($"  Game root:  {gameRoot}");
Console.WriteLine($"  Version:    {version}");
Console.WriteLine($"  Output:     {outputDirectory}");
Console.WriteLine();

// Move an existing version folder aside before replacing it so older exports remain recoverable.
string? preservedRuntimeDir = null;
if (Directory.Exists(outputDirectory) && Directory.EnumerateFileSystemEntries(outputDirectory).Any()) {
  var backupDirectory = ResolveBackupDirectory(outputDirectory, version);

  Console.WriteLine($"  Existing output will be moved to: {backupDirectory}");
  Console.Write("  Continue? [y/N] ");
  var confirm = Console.ReadLine();

  if (confirm?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) != true) {
    Console.WriteLine("  Cancelled. Existing output was not changed.");

    return 0;
  }

  Directory.CreateDirectory(Path.GetDirectoryName(backupDirectory)!);
  Directory.Move(outputDirectory, backupDirectory);
  Console.WriteLine("  Previous output preserved.");

  if (HasRuntimeData(backupDirectory)) preservedRuntimeDir = backupDirectory;
}

ConfigureExtractorOutputBaseDirectory(Path.GetDirectoryName(outputDirectory)!);

// Step 2: Static extraction
var result = await Step("Static extraction", () => RunDotnet("run", "--project", FindProject("StaticExtractor"),
  "--", gameRoot,
  "--output", Path.GetDirectoryName(outputDirectory)!,
  "--version", version));
if (result != 0) return 1;
var staticExtractTime = DateTime.Now;

// Step 3: Runtime extraction prompt
Console.WriteLine();
Console.WriteLine("=".PadRight(60, '='));
Console.WriteLine("  Launch the game and run the extractor:");
Console.WriteLine();
Console.WriteLine("    1. Launch Warhammer 40,000: Rogue Trader");
Console.WriteLine("    2. Open UMM overlay (Ctrl+F10)");
Console.WriteLine("    3. Click \"Export All\"");
Console.WriteLine("    4. Click \"Export Icons + Portraits\"");
Console.WriteLine();
Console.WriteLine($"  Set UMM Base output directory to: {Path.GetDirectoryName(outputDirectory)}");
Console.WriteLine($"  Expected runtime output: {outputDirectory}");
Console.WriteLine();
Console.Write("  Press Enter when the runtime export is complete... ");
Console.ReadLine();

// Verify the runtime export exists
if (!Directory.Exists(outputDirectory) || !HasRuntimeData(outputDirectory)) {
  Console.WriteLine($"  WARNING: No runtime export found at {outputDirectory}");
  Console.Write("  Continue anyway? [y/N] ");

  var confirm = Console.ReadLine();
  if (confirm?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) != true) return 0;
}

// Step 4: Merge - use runtimeDir if the user ran the game, otherwise the preserved copy
var mergeSource = outputDirectory;
if (preservedRuntimeDir != null) {
  // Check if runtimeDir has NEW runtime data (files written after static extraction finished)
  var hasNewRuntime = HasRuntimeData(outputDirectory) && Directory.GetFiles(outputDirectory, "*.json")
    .Any(file => File.GetLastWriteTimeUtc(file) > staticExtractTime);

  if (!hasNewRuntime) mergeSource = preservedRuntimeDir;
}

result = await Step("Merging runtime + static", () => RunDotnet("run", "--project", FindProject("StaticExtractor"),
  "--", gameRoot,
  "--output", Path.GetDirectoryName(outputDirectory)!,
  "--version", version,
  "--merge-runtime", mergeSource));
if (result != 0) return 1;

// Step 5: Upload
if (!skipUpload) {
  Console.WriteLine();
  Console.Write("Upload to R2? [y/N] ");
  var upload = Console.ReadLine();

  if (upload?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) == true) {
    result = await Step("Uploading", () => RunDotnet("run", "--project", FindProject("Uploader"),
      "--", "--dev", "--version", version, "--yes"));
    if (result != 0) return 1;
  }
}

Console.WriteLine();
Console.WriteLine("Done! Output is in:");
Console.WriteLine($"  {outputDirectory}");
Console.WriteLine();
return 0;

static void PrintBanner() {
  Console.WriteLine("""
                    VoidForge Pipeline
                    ==================
                    """);
}

static string? DetectGameRoot() {
  var gameInstallDirectory = DetectGameInstallDirectory();
  if (gameInstallDirectory == null) return null;

  var version = TryDetectVersion(gameInstallDirectory);
  var moddingDirectory = Path.Combine(gameInstallDirectory, "Modding");
  var defaultTemplatePath = Path.Combine(moddingDirectory, "WhRtModificationTemplate",
    "WhRtModificationTemplate");

  if (version == null) return IsBlueprintSource(defaultTemplatePath) ? defaultTemplatePath : null;

  var versionedTemplatePath = Path.Combine(moddingDirectory, $"VoidForge-{version}", "WhRtModificationTemplate");
  if (IsBlueprintSource(versionedTemplatePath)) {
    Console.WriteLine($"  Using prepared blueprint source: {versionedTemplatePath}");

    return versionedTemplatePath;
  }

  var templateArchive = Path.Combine(moddingDirectory, "WhRtModificationTemplate.tar");
  if (File.Exists(templateArchive)) return ExtractBlueprintSource(templateArchive, moddingDirectory, version);

  if (!IsBlueprintSource(defaultTemplatePath)) return null;

  Console.WriteLine("  WARNING: Using the installed template because WhRtModificationTemplate.tar was not found.");
  return defaultTemplatePath;

}

static string? DetectGameInstallDirectory() {
  var repositoryRoot = FindRepositoryRoot();
  if (repositoryRoot != null) {
    var gamePathProps = Path.Combine(repositoryRoot, "GamePath.props");

    try {
      var configuredPath = XDocument.Load(gamePathProps)
        .Descendants()
        .FirstOrDefault(element => element.Name.LocalName == "RogueTraderInstallDir")
        ?.Value
        .Trim();

      if (IsGameInstallDirectory(configuredPath)) return Path.GetFullPath(configuredPath!);
    }
    catch {
      // Try the Player.log path if GamePath.props is unavailable or invalid.
    }
  }

  var localLow = Path.GetFullPath(Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "..", "LocalLow", "Owlcat Games", "Warhammer 40000 Rogue Trader")
  );
  var playerLog = Path.Combine(localLow, "Player.log");

  if (!File.Exists(playerLog)) return null;
  var installDirectory = File.ReadLines(playerLog)
    .Select(line => Regex.Match(line, @"([A-Z]:\\.*Warhammer 40,000 Rogue Trader)"))
    .FirstOrDefault(match => match.Success)
    ?.Groups[1].Value;

  return IsGameInstallDirectory(installDirectory) ? Path.GetFullPath(installDirectory!) : null;

}

static bool IsGameInstallDirectory(string? path) {
  return !string.IsNullOrWhiteSpace(path)
         && Directory.Exists(Path.Combine(path, "WH40KRT_Data"));
}

static string? FindRepositoryRoot() {
  var directory = new DirectoryInfo(AppContext.BaseDirectory);

  while (directory != null) {
    if (File.Exists(Path.Combine(directory.FullName, "GamePath.props"))) return directory.FullName;
    directory = directory.Parent;
  }

  return null;
}

static bool IsBlueprintSource(string gameRoot) {
  var blueprintsPath = Path.Combine(gameRoot, "Blueprints");
  var stringsPath = Path.Combine(gameRoot, "Strings", "Mechanics");

  if (!Directory.Exists(blueprintsPath) || !Directory.Exists(stringsPath)) return false;

  try {
    return Directory.EnumerateFiles(blueprintsPath, "*.jbp", SearchOption.AllDirectories).Any();
  }
  catch {
    return false;
  }
}

static string ExtractBlueprintSource(string archivePath, string moddingDirectory, string version) {
  var destinationBase = Path.Combine(moddingDirectory, $"VoidForge-{version}");
  var destinationRoot = Path.Combine(destinationBase, "WhRtModificationTemplate");

  if (Directory.Exists(destinationBase) && Directory.EnumerateFileSystemEntries(destinationBase).Any()) {
    throw new InvalidOperationException(
      $"Blueprint source destination exists but is incomplete: {destinationBase}");
  }

  string stagingDirectory;
  do {
    stagingDirectory = Path.Combine(moddingDirectory, $".vf-{Path.GetRandomFileName()}");
  } while (Directory.Exists(stagingDirectory) || File.Exists(stagingDirectory));

  Directory.CreateDirectory(stagingDirectory);
  Console.WriteLine("  Extracting Blueprints and Mechanics strings from the game template archive...");

  var startInfo = new ProcessStartInfo {
    FileName = "tar",
    UseShellExecute = false,
    RedirectStandardError = true,
  };
  startInfo.ArgumentList.Add("-xf");
  startInfo.ArgumentList.Add(archivePath);
  startInfo.ArgumentList.Add("-C");
  startInfo.ArgumentList.Add(stagingDirectory);
  startInfo.ArgumentList.Add("WhRtModificationTemplate/Blueprints");
  startInfo.ArgumentList.Add("WhRtModificationTemplate/Strings/Mechanics");

  using var process = Process.Start(startInfo)
                      ?? throw new InvalidOperationException("Could not start tar to extract the game template archive.");
  var error = process.StandardError.ReadToEnd();
  process.WaitForExit();

  if (process.ExitCode != 0) {
    throw new InvalidOperationException($"Template archive extraction failed: {error}");
  }

  var stagedRoot = Path.Combine(stagingDirectory, "WhRtModificationTemplate");
  if (!IsBlueprintSource(stagedRoot)) {
    throw new InvalidOperationException($"Extracted template is missing Blueprints or Mechanics strings: {stagedRoot}");
  }

  Directory.CreateDirectory(destinationBase);
  Directory.Move(stagedRoot, destinationRoot);
  Directory.Delete(stagingDirectory);
  Console.WriteLine($"  Prepared blueprint source: {destinationRoot}");

  return destinationRoot;
}

static string PromptGameRoot() {
  while (true) {
    Console.Write("  Game root (WhRtModificationTemplate path): ");
    var path = Console.ReadLine()?.Trim();

    if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) {
      Console.WriteLine("  Directory not found.");
      continue;
    }

    if (Directory.Exists(Path.Combine(path, "Blueprints"))) return path;

    Console.WriteLine("  No Blueprints/ folder found. Expected WhRtModificationTemplate.");
  }
}

static string DetectVersion(string gameRoot) {
  var detectedVersion = TryDetectVersion(gameRoot);
  if (detectedVersion != null) return detectedVersion;

  Console.Write("  Could not auto-detect version. Enter version: ");
  return Console.ReadLine()?.Trim() ?? "unknown";
}

static string? TryDetectVersion(string gameRoot) {
  var searchDir = new DirectoryInfo(gameRoot);

  while (searchDir != null) {
    var versionFile = Path.Combine(searchDir.FullName, "WH40KRT_Data", "StreamingAssets", "Version.info");
    if (File.Exists(versionFile)) {
      var line = File.ReadLines(versionFile).FirstOrDefault();
      if (line != null) {
        var match = Regex.Match(line, @"\d+\.\d+\.\d+\.\d+");
        if (match.Success) return match.Value;
      }
    }

    searchDir = searchDir.Parent;
  }

  return null;
}

static string ResolveOutputDirectory(string version, string? baseOverride) {
  var baseDir = baseOverride ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "VoidForge");

  return Path.GetFullPath(Path.Combine(baseDir, version));
}

static string ResolveBackupDirectory(string outputDirectory, string version) {
  var outputBase = Path.GetDirectoryName(outputDirectory)!;
  var backupBase = Path.Combine(outputBase, "_backups");
  var backupName = $"{version}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";

  return Path.Combine(backupBase, backupName);
}

static void ConfigureExtractorOutputBaseDirectory(string outputBaseDirectory) {
  var localLow = Path.GetFullPath(Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "..", "LocalLow"));
  var settingsPath = Path.Combine(localLow, "Owlcat Games", "Warhammer 40000 Rogue Trader",
    "UnityModManager", "BlueprintExtractor", "Settings.xml");

  if (!File.Exists(settingsPath)) {
    throw new FileNotFoundException(
      $"BlueprintExtractor settings were not found, so its output cannot be aligned with Pipeline: {settingsPath}");
  }

  var settings = XDocument.Load(settingsPath);
  var root = settings.Root
             ?? throw new InvalidDataException($"BlueprintExtractor settings have no root element: {settingsPath}");
  var outputSetting = root.Elements()
    .FirstOrDefault(element => element.Name.LocalName == "BaseOutputDirectory");

  if (outputSetting == null) {
    outputSetting = new XElement(root.Name.Namespace + "BaseOutputDirectory");
    root.Add(outputSetting);
  }

  var normalizedOutputBase = Path.GetFullPath(outputBaseDirectory);
  if (string.Equals(outputSetting.Value, normalizedOutputBase, StringComparison.OrdinalIgnoreCase)) return;

  outputSetting.Value = normalizedOutputBase;
  settings.Save(settingsPath);
  Console.WriteLine($"  Updated BlueprintExtractor output base: {normalizedOutputBase}");
}

// Checks if a directory contains runtime export data (resolved HTML descriptions, not {g|key} markup).
static bool HasRuntimeData(string directory) {
  var featuresFile = Path.Combine(directory, "features.json");
  if (!File.Exists(featuresFile)) return false;

  var json = File.ReadAllText(featuresFile);
  // Runtime descriptions have resolved HTML like <b><color>; static has {g|key}
  return json.Contains("<b><color") || json.Contains("</color></b>");
}

static string FindProject(string projectName) {
  var dir = new DirectoryInfo(AppContext.BaseDirectory);

  while (dir != null) {
    var candidate = Path.Combine(dir.FullName, projectName, $"{projectName}.csproj");
    if (File.Exists(candidate)) return candidate;

    dir = dir.Parent;
  }

  return projectName;
}

static async Task<int> Step(string name, Func<Task<int>> action) {
  Console.Write($"  {name}... ");
  var result = await action();
  Console.WriteLine(result == 0 ? "done" : $"FAILED (exit {result})");
  return result;
}

static Task<int> RunDotnet(params string[] args) {
  var arguments = string.Join(" ", args.Select(arg => arg.Contains(' ') ? $"\"{arg}\"" : arg));

  var process = Process.Start(new ProcessStartInfo {
    FileName = "dotnet",
    Arguments = arguments,
    RedirectStandardOutput = false,
    RedirectStandardError = false,
    UseShellExecute = false,
  });

  if (process == null) return Task.FromResult(1);

  process.WaitForExit();
  return Task.FromResult(process.ExitCode);
}

static void CopyDirectory(string source, string target) {
  Directory.CreateDirectory(target);
  foreach (var file in Directory.EnumerateFiles(source))
    File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
  foreach (var dir in Directory.EnumerateDirectories(source))
    CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
}

static void PrintUsage() {
  Console.WriteLine("Usage: VoidForge [gameRoot] [options]");
  Console.WriteLine();
  Console.WriteLine("Arguments:");
  Console.WriteLine("  gameRoot    Path to the WhRtModificationTemplate folder (auto-detected by default)");
  Console.WriteLine();
  Console.WriteLine("Options:");
  Console.WriteLine("  --output <path>     Output base for static and runtime exports (default: Documents\\VoidForge)");
  Console.WriteLine("  --version <ver>     Override game version (auto-detected from Version.info)");
  Console.WriteLine("  --no-upload         Skip the upload prompt at the end");
  Console.WriteLine("  --help              Show this help");
}