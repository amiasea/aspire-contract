using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Amiasea.Aspire.Contract;

public interface IAspireWorkflow
{
    string Name { get; }

    IReadOnlyDictionary<string, IResourceBuilder<IResource>> Resources { get; }

    void Configure(IDistributedApplicationBuilder builder);
}