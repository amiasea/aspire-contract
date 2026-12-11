namespace Amiasea.Aspire.Workflow.Contract;

public class WorkflowOptions
{
    public string? Name { get; set; }

    public string? DisplayName { get; set; }

    public bool IsHidden { get; set; }

    public bool AutoStart { get; set; }

    public bool IsInteractive { get; set; } = true;
}
