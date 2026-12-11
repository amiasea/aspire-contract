using System.ComponentModel.DataAnnotations;

namespace Amiasea.Aspire.Workflow.Contract;

public sealed class CapabilityCatalogOptions
{
    public const string SectionName = "Amiasea:Capabilities";

    [Required]
    public required CapabilitySourceKind SourceKind { get; init; }

    [Required(AllowEmptyStrings = false)]
    public required string FilePath { get; init; }

    public string? CapabilityFilterPattern { get; init; }
}
