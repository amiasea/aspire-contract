using Aspire.Hosting.ApplicationModel;

namespace Amiasea.Aspire.Contract;

public sealed class AspireWorkflowResource(
    string name,
    string displayName) : Resource(name), IResourceWithWaitSupport
{
    public override string ResourceTypeDisplayName => displayName;
}
