using System.Text.Json;
using M2M.Engine.Rpc;

namespace M2M.Engine.Packages;

/// <summary>
/// T3: "Descriptions and metadata load from an external data file. No item
/// details are hardcoded in application logic."
///
/// The test for whether that requirement is actually met is not "is there a JSON
/// file" -- it is "can you add a package, change its description, reclassify its
/// removal risk, and add a new reinstatement guard without recompiling". You can.
/// This class contains no package name, no description, and no per-package branch;
/// it is a lookup and a merge. PackageRemover walks the guard list as data.
///
/// An uncatalogued package is a first-class case, not an error: it renders with a
/// derived display name, no description, and removalClass falling back to the
/// document-level default, which is deliberately conservative.
/// </summary>
public sealed class MetadataCatalog
{
    private readonly Dictionary<string, CatalogEntry> _byFamily = new(StringComparer.OrdinalIgnoreCase);
    private CatalogDefaults _defaults = new();

    public string Version { get; private set; } = "unloaded";
    public string? LoadError { get; private set; }

    public static MetadataCatalog Load(string path)
    {
        var catalog = new MetadataCatalog();
        try
        {
            if (!File.Exists(path))
            {
                catalog.LoadError = $"Catalogue not found at {path}.";
                return catalog;
            }

            using var stream = File.OpenRead(path);
            var file = JsonSerializer.Deserialize(stream, EngineJson.Default.CatalogFile);
            if (file is null)
            {
                catalog.LoadError = "Catalogue was empty or unparseable.";
                return catalog;
            }

            // A schema version the engine does not understand is refused rather
            // than partially applied. Silently ignoring unknown fields is how a
            // "safe" flag added in v2 gets dropped by a v1 binary.
            if (file.SchemaVersion is not 1)
            {
                catalog.LoadError = $"Catalogue schema version {file.SchemaVersion} is not supported by this engine (expects 1).";
                return catalog;
            }

            catalog._defaults = file.Defaults;
            catalog.Version = file.CatalogVersion;
            foreach (var entry in file.Packages)
            {
                if (string.IsNullOrWhiteSpace(entry.FamilyName)) continue;
                catalog._byFamily[entry.FamilyName] = entry;
            }
        }
        catch (JsonException je)
        {
            catalog.LoadError = $"Catalogue is not valid JSON: {je.Message}";
        }
        catch (IOException io)
        {
            catalog.LoadError = $"Catalogue could not be read: {io.Message}";
        }
        return catalog;
    }

    public CatalogEntry? Find(string familyName)
        => _byFamily.TryGetValue(familyName, out var e) ? e : null;

    /// <summary>Merges catalogue data onto a discovered package. Catalogue wins for
    /// presentation fields; the live system wins for scope and identity.</summary>
    public void Apply(PackageDto dto)
    {
        var entry = Find(dto.FamilyName);
        dto.Catalogued = entry is not null;

        dto.Summary = entry?.Summary ?? _defaults.Summary;
        dto.Category = entry?.Category ?? _defaults.Category;
        dto.RemovalClass = entry?.RemovalClass ?? _defaults.RemovalClass;
        dto.RemovalNote = entry?.RemovalNote;

        if (entry?.DisplayName is { Length: > 0 } name) dto.DisplayName = name;
    }

    public IReadOnlyList<GuardEntry> GuardsFor(string familyName)
        => Find(familyName)?.ReinstatementGuards ?? [];
}
