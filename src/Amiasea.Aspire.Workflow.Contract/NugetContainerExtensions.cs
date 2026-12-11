using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Amiasea.Aspire.Workflow.Contract;

public static class NuGetContainerExtensions
{
    public static IResourceBuilder<ContainerResource> WithNuGetConfig(
        this IResourceBuilder<ContainerResource> container,
        string nugetConfigHostPath)
    {
        return container.WithBindMount(
            nugetConfigHostPath,
            "/run/config/NuGet.Config",
            isReadOnly: true);
    }
}