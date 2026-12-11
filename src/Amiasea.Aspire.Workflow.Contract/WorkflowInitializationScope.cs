using Aspire.Hosting;

namespace Amiasea.Aspire.Workflow.Contract;

internal sealed record WorkflowInitializationScope(
    string Name,
    string DisplayName,
    IDistributedApplicationBuilder Builder,
    IReadOnlyDictionary<Type, object> Contexts,
    object? ServiceKey,
    WorkflowOptions Options);