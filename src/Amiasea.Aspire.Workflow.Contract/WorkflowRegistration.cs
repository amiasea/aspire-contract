namespace Amiasea.Aspire.Workflow.Contract;

internal sealed class WorkflowRegistration(
    Type workflowType,
    object? serviceKey,
    Func<WorkflowOptions> createOptions)
{
  public Type WorkflowType { get; } = workflowType;
  public object? ServiceKey { get; } = serviceKey;
  public Func<WorkflowOptions> CreateOptions { get; } = createOptions;
  public List<WorkflowEngine.WorkflowKey> Dependencies { get; } = [];
  public List<WorkflowEngine.WorkflowKey> Children { get; } = [];
}