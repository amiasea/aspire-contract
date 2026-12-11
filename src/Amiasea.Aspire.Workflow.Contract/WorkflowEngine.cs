using System.Reflection;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;

namespace Amiasea.Aspire.Workflow.Contract;

public sealed class WorkflowEngine
{
    private readonly IDistributedApplicationBuilder _builder;
    private readonly Dictionary<Type, object> _contexts = new();
    private readonly Dictionary<WorkflowKey, WorkflowRegistration> _registrations = new();
    private readonly Dictionary<WorkflowKey, WorkflowResource> _workflowInstances = new();
    private readonly Dictionary<string, WorkflowKey> _claimedResourceNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _initialized;

    internal readonly record struct WorkflowKey(Type Type, object? ServiceKey);

    public WorkflowEngine(IDistributedApplicationBuilder builder)
    {
        _builder = builder ?? throw new ArgumentNullException(nameof(builder));
        _contexts[typeof(IDistributedApplicationBuilder)] = builder;
    }

    public WorkflowEngine RegisterContext<T>(T instance) where T : notnull
    {
        _contexts[typeof(T)] = instance ?? throw new ArgumentNullException(nameof(instance));
        return this;
    }

    public WorkflowRegistrationBuilder AddWorkflow<TWorkflow>(Action<WorkflowOptions> configure)
        where TWorkflow : WorkflowResource<WorkflowOptions>
        => AddWorkflow<TWorkflow, WorkflowOptions>(configure);

    public WorkflowRegistrationBuilder AddWorkflow<TWorkflow, TOptions>(Action<TOptions> configure)
        where TWorkflow : WorkflowResource<TOptions>
        where TOptions : WorkflowOptions, new()
    {
        ArgumentNullException.ThrowIfNull(configure);
        return RegisterCore<TWorkflow, TOptions>(serviceKey: null, configure);
    }

    public WorkflowRegistrationBuilder AddKeyedWorkflow<TWorkflow>(
        object serviceKey,
        Action<WorkflowOptions> configure)
        where TWorkflow : WorkflowResource<WorkflowOptions>
        => AddKeyedWorkflow<TWorkflow, WorkflowOptions>(serviceKey, configure);

    public WorkflowRegistrationBuilder AddKeyedWorkflow<TWorkflow, TOptions>(
        object serviceKey,
        Action<TOptions> configure)
        where TWorkflow : WorkflowResource<TOptions>
        where TOptions : WorkflowOptions, new()
    {
        ArgumentNullException.ThrowIfNull(serviceKey);
        ArgumentNullException.ThrowIfNull(configure);
        return RegisterCore<TWorkflow, TOptions>(serviceKey, configure);
    }

    private WorkflowRegistrationBuilder RegisterCore<TWorkflow, TOptions>(
        object? serviceKey,
        Action<TOptions> configure)
        where TWorkflow : WorkflowResource<TOptions>
        where TOptions : WorkflowOptions, new()
    {
        var key = new WorkflowKey(typeof(TWorkflow), serviceKey);
        var registration = new WorkflowRegistration(typeof(TWorkflow), serviceKey, () =>
        {
            var opts = new TOptions();
            configure(opts);
            return opts;
        });

        _registrations[key] = registration;
        return new WorkflowRegistrationBuilder(registration);
    }

    public void Initialize(IServiceCollection services)
    {
        if (_initialized)
        {
            return;
        }

        // 1. Instantiate all workflows in dependency order.
        //    Constructors are parameterless (or only receive WorkflowInitializationScope).
        //    No service resolution happens here.
        var visiting = new HashSet<WorkflowKey>();
        var orderedWorkflows = new List<WorkflowResource>();

        foreach (var key in _registrations.Keys)
        {
            ResolveWorkflow(key, visiting, orderedWorkflows);
        }

        // 2. Wire Aspire WaitFor edges + parent relationships
        foreach (var (key, registration) in _registrations)
        {
            var workflow = _workflowInstances[key];

            foreach (var depKey in registration.Dependencies.Distinct())
            {
                var upstream = _workflowInstances[depKey];
                workflow.ResourceBuilder.WaitFor(upstream.ResourceBuilder);
                workflow.AddDependency(upstream);
            }

            foreach (var childKey in registration.Children.Distinct())
            {
                var child = _workflowInstances[childKey];
                child.ResourceBuilder.WithParentRelationship(workflow);
            }
        }

        // 3. Structural Configure() – no DI services allowed here
        foreach (var workflow in orderedWorkflows)
        {
            workflow.Configure();

            var workflowType = workflow.GetType();

            if (workflow.ServiceKey is null)
            {
                services.AddSingleton(workflowType, workflow);
                services.AddSingleton<WorkflowResource>(workflow);
            }
            else
            {
                services.AddKeyedSingleton(workflowType, workflow.ServiceKey, workflow);
                services.AddKeyedSingleton<WorkflowResource>(workflow.ServiceKey, workflow);
            }
        }

        services.AddSingleton(this);

        // 4. Call ConfigureResources as early as possible after the real
        //    IServiceProvider exists, but still before containers are created.
        //    BeforeStartEvent is the correct point:
        //    - builder.Build() has completed
        //    - ValidateOnStart has already run
        //    - Resource annotations can still be mutated
        //    - DCP has not yet materialised the container specs
        _builder.Eventing.Subscribe<BeforeStartEvent>((@event, cancellationToken) =>
        {
            foreach (var workflow in orderedWorkflows)
            {
                workflow.InvokeConfigureResources(@event.Services);
            }

            return Task.CompletedTask;
        });

        _initialized = true;
    }

    private object ResolveDependency(
        Type targetType,
        object? serviceKey,
        HashSet<WorkflowKey> visiting,
        List<WorkflowResource> orderedWorkflows)
    {
        if (serviceKey is null && _contexts.TryGetValue(targetType, out var context))
        {
            return context;
        }

        return ResolveWorkflow(new WorkflowKey(targetType, serviceKey), visiting, orderedWorkflows);
    }

    private WorkflowResource ResolveWorkflow(
        WorkflowKey key,
        HashSet<WorkflowKey> visiting,
        List<WorkflowResource> orderedWorkflows)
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

        // Resolve any explicit Dependencies declared via .WaitForWorkflow(...) first so cycle detection covers them
        foreach (var explicitDep in registration.Dependencies)
        {
            ResolveWorkflow(explicitDep, visiting, orderedWorkflows);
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

            if (paramKey is null && _contexts.ContainsKey(param.ParameterType))
            {
                args[i] = _contexts[param.ParameterType];
            }
            else if (_registrations.ContainsKey(depKey))
            {
                args[i] = ResolveDependency(param.ParameterType, paramKey, visiting, orderedWorkflows);
                registration.Dependencies.Add(depKey);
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

        var options = registration.CreateOptions();

        var defaultName = key.Type.Name.ToKebabCase();
        if (key.ServiceKey is not null)
        {
            defaultName = $"{defaultName}-{key.ServiceKey.ToString()?.ToKebabCase() ?? "keyed"}";
        }

        var name = string.IsNullOrWhiteSpace(options.Name) ? defaultName : options.Name;
        var displayName = string.IsNullOrWhiteSpace(options.DisplayName)
            ? (key.ServiceKey is null ? key.Type.Name : $"{key.Type.Name} ({key.ServiceKey})")
            : options.DisplayName;

        if (!_claimedResourceNames.TryAdd(name, key))
        {
            var existingKey = _claimedResourceNames[name];
            throw new InvalidOperationException(
                $"Duplicate workflow resource name '{name}': {FormatKey(key)} conflicts with already registered {FormatKey(existingKey)}. " +
                $"Set a unique {nameof(WorkflowOptions)}.{nameof(WorkflowOptions.Name)} during registration.");
        }

        var scope = new WorkflowInitializationScope(
            Name: name,
            DisplayName: displayName,
            Builder: _builder,
            Contexts: _contexts,
            ServiceKey: key.ServiceKey,
            Options: options);

        WorkflowResource instance;
        using (WorkflowResource.BeginInitializationScope(scope))
        {
            instance = (WorkflowResource)ctor.Invoke(args);
        }

        instance.RegisterWithBuilder();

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