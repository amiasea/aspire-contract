using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Options;

namespace Amiasea.Aspire.Workflow.Contract;

public sealed class CapabilityCatalog
{
  public string CapabilitiesHostRoot { get; }
  public CapabilitySourceKind SourceKind { get; }

  public IReadOnlyList<string> ApiReferences { get; }
  public IReadOnlyList<string> ClientReferences { get; }
  public IReadOnlyList<string> UiReferences { get; }
  public IReadOnlyList<string> MigrationReferences { get; }
  public IReadOnlyList<string> SeedReferences { get; }
  public IReadOnlyDictionary<string, string> ClientProjectDirectoriesByCapability { get; }

  public string ApiReferenceList => string.Join(';', ApiReferences);
  public string ClientReferenceList => string.Join(';', ClientReferences);
  public string UiReferenceList => string.Join(';', UiReferences);
  public string MigrationReferenceList => string.Join(';', MigrationReferences);
  public string SeedReferenceList => string.Join(';', SeedReferences);

  public CapabilityCatalog(IOptions<CapabilityCatalogOptions> options)
  {
    ArgumentNullException.ThrowIfNull(options);
    
    var value = options.Value;

    SourceKind = value.SourceKind;
    var fullFilePath = Path.GetFullPath(value.FilePath);

    CapabilitiesHostRoot = Path.GetDirectoryName(fullFilePath)
        ?? throw new InvalidOperationException($"Could not determine root directory for '{fullFilePath}'.");

    var filter = string.IsNullOrWhiteSpace(value.CapabilityFilterPattern)
        ? null
        : new Regex(value.CapabilityFilterPattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);

    var api = new List<string>();
    var client = new List<string>();
    var ui = new List<string>();
    var migration = new List<string>();
    var seed = new List<string>();
    var clientDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    switch (SourceKind)
    {
        case CapabilitySourceKind.SolutionFile:
            LoadSolutionFile(fullFilePath, CapabilitiesHostRoot, filter, api, client, ui, migration, seed, clientDirs);
            break;

        case CapabilitySourceKind.LockFile:
            LoadLockFile(fullFilePath, filter, api, client, ui, migration, seed);
            break;

        default:
            throw new UnreachableException($"Unsupported source kind: {SourceKind}");
    }

    ApiReferences = api;
    ClientReferences = client;
    UiReferences = ui;
    MigrationReferences = migration;
    SeedReferences = seed;
    ClientProjectDirectoriesByCapability = clientDirs;
  }

  private static void LoadSolutionFile(
      string slnxPath,
      string fullLocalRoot,
      Regex? filter,
      List<string> api,
      List<string> client,
      List<string> ui,
      List<string> migration,
      List<string> seed,
      Dictionary<string, string> clientDirs)
  {
    if (!File.Exists(slnxPath))
    {
      throw new FileNotFoundException($"Could not find capabilities solution file at '{slnxPath}'.", slnxPath);
    }

    var doc = XDocument.Load(slnxPath);

    foreach (var folder in doc.Descendants("Folder"))
    {
      var rawFolderName = folder.Attribute("Name")?.Value?.Trim('/');
      if (string.IsNullOrWhiteSpace(rawFolderName)) continue;

      var roleSegment = rawFolderName
          .Split('/', StringSplitOptions.RemoveEmptyEntries)
          .LastOrDefault();

      if (string.IsNullOrWhiteSpace(roleSegment)) continue;

      foreach (var project in folder.Elements("Project"))
      {
        var relativePath = project.Attribute("Path")?.Value;
        if (string.IsNullOrWhiteSpace(relativePath)) continue;

        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        var capabilityName = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

        if (filter is not null && (capabilityName is null || !filter.IsMatch(capabilityName)))
        {
          continue;
        }

        var containerPath = $"/external/{normalized}";

        switch (roleSegment.ToLowerInvariant())
        {
          case "api":
            api.Add(containerPath);
            break;
          case "client":
            client.Add(containerPath);
            if (capabilityName is not null)
            {
              var localProjectPath = Path.Combine(
                  fullLocalRoot,
                  normalized.Replace('/', Path.DirectorySeparatorChar));

              var projectDir = Path.GetDirectoryName(localProjectPath);
              if (!string.IsNullOrWhiteSpace(projectDir))
              {
                clientDirs[capabilityName] = projectDir;
              }
            }
            break;
          case "ui":
            ui.Add(containerPath);
            break;
          case "migration":
            migration.Add(containerPath);
            break;
          case "seed":
            seed.Add(containerPath);
            break;
        }
      }
    }
  }

  private static void LoadLockFile(
      string lockFilePath,
      Regex? filter,
      List<string> api,
      List<string> client,
      List<string> ui,
      List<string> migration,
      List<string> seed)
  {
    if (!File.Exists(lockFilePath))
    {
      throw new FileNotFoundException($"Could not find capabilities lock file at '{lockFilePath}'.", lockFilePath);
    }

    var manifest = JsonSerializer.Deserialize<CapabilityLockManifest>(
        File.ReadAllText(lockFilePath),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        ?? throw new InvalidOperationException($"Failed to deserialize '{lockFilePath}'.");

    foreach (var (capabilityName, roles) in manifest.Capabilities)
    {
      if (filter is not null && !filter.IsMatch(capabilityName))
      {
        continue;
      }

      AddIfPresent(api, roles.Api);
      AddIfPresent(client, roles.Client);
      AddIfPresent(ui, roles.Ui);
      AddIfPresent(migration, roles.Migration);
      AddIfPresent(seed, roles.Seed);
    }
  }

  private static void AddIfPresent(List<string> target, string? packageSpec)
  {
    if (!string.IsNullOrWhiteSpace(packageSpec))
    {
      target.Add(packageSpec);
    }
  }

  private sealed record CapabilityLockManifest(
      Dictionary<string, CapabilityRolePackages> Capabilities);

  private sealed record CapabilityRolePackages(
      string? Api,
      string? Client,
      string? Ui,
      string? Migration,
      string? Seed);
}
