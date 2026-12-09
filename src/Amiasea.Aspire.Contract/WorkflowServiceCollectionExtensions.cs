using Amiasea.Aspire.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace Amiasea.Aspire.Contract;

public static class WorkflowServiceCollectionExtensions
{
    public static IServiceCollection AddWorkflow<TWorkflow>(this IServiceCollection services)
        where TWorkflow : AspireBaseWorkflow
    {
        services.AddSingleton<TWorkflow>(sp =>
        {
            var workflow = ActivatorUtilities.CreateInstance<TWorkflow>(sp);
            workflow.Configure();
            return workflow;
        });

        services.AddSingleton<AspireBaseWorkflow>(sp => sp.GetRequiredService<TWorkflow>());

        return services;
    }
}
