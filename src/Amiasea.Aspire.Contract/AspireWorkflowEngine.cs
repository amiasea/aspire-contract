using System.Reflection;
using Aspire.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Amiasea.Aspire.Contract;

public sealed class AspireWorkflowEngine
{
    private readonly IDistributedApplicationBuilder _builder;
    private readonly Dictionary<Type, object> _contexts = new();
    private readonly Dictionary<WorkflowKey, WorkflowRegistration> _registrations = new();
    private readonly Dictionary<WorkflowKey, AspireBaseWorkflow> _workflowInstances = new();
    private readonly Dictionary<string, WorkflowKey> _claimedResourceNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _initialized;

    private readonly record struct WorkflowKey(Type Type, object? ServiceKey);

    private sealed record WorkflowRegistration(
        Type WorkflowType,
        object? ServiceKey,
        Action<WorkflowOptions>? ConfigureOptions);

    public AspireWorkflowEngine(IDistributedApplicationBuilder builder)
    {
        _builder = builder ?? throw new ArgumentNullException(nameof(builder));
        _contexts[typeof(IDistributedApplicationBuilder)] = builder;
    }

    public AspireWorkflowEngine RegisterContext<T>(T instance) where T : notnull
    {
        _contexts[typeof(T)] = instance ?? throw new ArgumentNullException(nameof(instance));
        return this;
    }

    public AspireWorkflowEngine AddWorkflow<TWorkflow>(Action<WorkflowOptions>? configure = null)
        where TWorkflow : AspireBaseWorkflow
    {
        var key = new WorkflowKey(typeof(TWorkflow), null);
        _registrations[key] = new WorkflowRegistration(typeof(TWorkflow), null, configure);
        return this;
    }

    public AspireWorkflowEngine AddKeyedWorkflow<TWorkflow>(
        object serviceKey,
        Action<WorkflowOptions>? configure = null)
        where TWorkflow : AspireBaseWorkflow
    {
        ArgumentNullException.ThrowIfNull(serviceKey);

        var key = new WorkflowKey(typeof(TWorkflow), serviceKey);
        _registrations[key] = new WorkflowRegistration(typeof(TWorkflow), serviceKey, configure);
        return this;
    }

    public void Initialize(IServiceCollection services)
    {
        if (_initialized)
        {
            return;
        }

        // 1. Register build-time context objects into DI
        foreach (var (type, instance) in _contexts)
        {
            if (type != typeof(IDistributedApplicationBuilder))
            {
                services.AddSingleton(type, instance);
            }
        }

        // 2. Instantiate and Initialize() all workflows in dependency order
        var visiting = new HashSet<WorkflowKey>();
        var orderedWorkflows = new List<AspireBaseWorkflow>();

        foreach (var key in _registrations.Keys)
        {
            ResolveWorkflow(key, visiting, orderedWorkflows);
        }

        // 3. Configure all workflows and register them into DI
        foreach (var workflow in orderedWorkflows)
        {
            workflow.Configure();

            var workflowType = workflow.GetType();
            if (workflow.ServiceKey is null)
            {
                services.AddSingleton(workflowType, workflow);
                services.AddSingleton<AspireBaseWorkflow>(workflow);
            }
            else
            {
                services.AddKeyedSingleton(workflowType, workflow.ServiceKey, workflow);
                services.AddKeyedSingleton<AspireBaseWorkflow>(workflow.ServiceKey, workflow);
            }
        }

        services.AddSingleton(this);
        _initialized = true;
    }

    private object ResolveDependency(
        Type targetType,
        object? serviceKey,
        HashSet<WorkflowKey> visiting,
        List<AspireBaseWorkflow> orderedWorkflows)
    {
        if (serviceKey is null && _contexts.TryGetValue(targetType, out var context))
        {
            return context;
        }

        return ResolveWorkflow(new WorkflowKey(targetType, serviceKey), visiting, orderedWorkflows);
    }

    private AspireBaseWorkflow ResolveWorkflow(
        WorkflowKey key,
        HashSet<WorkflowKey> visiting,
        List<AspireBaseWorkflow> orderedWorkflows)
    {
        if (_workflowInstances.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (!_registrations.TryGetValue(key, out var registration))
        {
            throw new InvalidOperationException(
                $"Cannot resolve {FormatKey(key)} during workflow initialization. " +
                $"Register it via {nameof(RegisterContext)}<T>(), {nameof(AddWorkflow)}<T>(), or {nameof(AddKeyedWorkflow)}<T>().");
        }

        if (!visiting.Add(key))
        {
            throw new InvalidOperationException(
                $"Circular workflow dependency detected involving {FormatKey(key)}.");
        }

        var ctor = key.Type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault()
            ?? throw new InvalidOperationException(
                $"Workflow '{key.Type.Name}' must have at most one public constructor.");

        var parameters = ctor.GetParameters();
        var args = new object?[parameters.Length];

        for (var i = 0; i < parameters.Length; i++)
        {
            var param = parameters[i];
            var keyedAttr = param.GetCustomAttribute<FromKeyedServicesAttribute>();
            var paramKey = keyedAttr?.Key;
            var depKey = new WorkflowKey(param.ParameterType, paramKey);

            if ((paramKey is null && _contexts.ContainsKey(param.ParameterType)) ||
                _registrations.ContainsKey(depKey))
            {
                args[i] = ResolveDependency(param.ParameterType, paramKey, visiting, orderedWorkflows);
            }
            else if (param.HasDefaultValue)
            {
                args[i] = param.DefaultValue;
            }
            else
            {
                throw new InvalidOperationException(
                    $"Workflow {FormatKey(key)} requires unregistered parameter '{param.Name}' of type '{param.ParameterType.Name}'.");
            }
        }

        var options = new WorkflowOptions();
        registration.ConfigureOptions?.Invoke(options);

        var instance = (AspireBaseWorkflow)ctor.Invoke(args);
        instance.Initialize(_builder, _contexts, key.ServiceKey, options);

        if (!_claimedResourceNames.TryAdd(instance.Name, key))
        {
            var existingKey = _claimedResourceNames[instance.Name];
            throw new InvalidOperationException(
                $"Duplicate workflow resource name '{instance.Name}': {FormatKey(key)} conflicts with already registered {FormatKey(existingKey)}. " +
                $"Set a unique {nameof(WorkflowOptions)}.{nameof(WorkflowOptions.Name)} during registration.");
        }

        visiting.Remove(key);
        _workflowInstances[key] = instance;
        orderedWorkflows.Add(instance);

        return instance;
    }

    private static string FormatKey(WorkflowKey key) =>
        key.ServiceKey is null
            ? $"'{key.Type.Name}' (unkeyed)"
            : $"'{key.Type.Name}' (key: '{key.ServiceKey}')";
}
