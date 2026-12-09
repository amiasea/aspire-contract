using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Amiasea.Aspire.Contract;

public interface IAspireWorkflow
{
    string Name { get; }

    void Configure();
}