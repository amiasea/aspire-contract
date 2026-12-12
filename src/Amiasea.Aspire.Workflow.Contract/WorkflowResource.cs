using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Microsoft.Extensions.DependencyInjection;

namespace Amiasea.Aspire.Workflow.Contract;

public interface IWorkflowResource<out TOptions>
    where TOptions : WorkflowOptions
{
    TOptions Options { get; }
}

public abstract class WorkflowResource<TOptions> : WorkflowResource
    where TOptions : WorkflowOptions, new()
{
    protected WorkflowResource() : base() { }

    public new TOptions Options => (TOptions)base.Options;
}

public abstract class WorkflowResource : Resource, IResourceWithWaitSupport
{
    private static readonly AsyncLocal<WorkflowInitializationScope?> CurrentScope = new();

    private readonly SemaphoreSlim _stateLock = new(1, 1);

    private readonly List<WorkflowResource> _dependencies = [];
    private readonly IDistributedApplicationBuilder _builder;
    private readonly IReadOnlyDictionary<Type, object> _contexts;
    private IResourceBuilder<WorkflowResource>? _resourceBuilder;
    private IServiceProvider? _services;
    private CancellationTokenSource? _startupCts;
    private Task? _inFlightStartTask;
    private string _currentState = KnownResourceStates.NotStarted;

    internal static IDisposable BeginInitializationScope(WorkflowInitializationScope scope)
    {
        var previous = CurrentScope.Value;
        CurrentScope.Value = scope;
        return new ScopeRestorer(previous);
    }

    private sealed class ScopeRestorer(WorkflowInitializationScope? previous) : IDisposable
    {
        public void Dispose() => CurrentScope.Value = previous;
    }

    private static WorkflowInitializationScope GetRequiredScope() =>
        CurrentScope.Value ?? throw new InvalidOperationException(
            $"{nameof(WorkflowResource)} instances must be created by {nameof(WorkflowEngine)}.");

    protected WorkflowResource()
        : this(GetRequiredScope())
    {
    }

    private WorkflowResource(WorkflowInitializationScope scope)
        : base(scope.Name)
    {
        _builder = scope.Builder;
        _contexts = scope.Contexts;
        ServiceKey = scope.ServiceKey;
        Options = scope.Options;
        DisplayName = scope.DisplayName;
        IsHidden = scope.Options.IsHidden;
        IsInteractive = scope.Options.IsInteractive;
    }

    public override string ResourceTypeDisplayName => DisplayName;

    protected IDistributedApplicationBuilder Builder => _builder;

    protected IServiceProvider Services => _services ?? throw new InvalidOperationException(
        "Services are not available until the DistributedApplication has been built.");

    internal IResourceBuilder<WorkflowResource> ResourceBuilder => _resourceBuilder ?? throw new InvalidOperationException(
        $"Workflow '{GetType().Name}' has not been registered with the application builder.");

    public object? ServiceKey { get; }

    public string DisplayName { get; }

    public bool IsHidden { get; }

    public bool IsInteractive { get; }

    public WorkflowOptions Options { get; }

    public event Func<CancellationToken, Task>? Starting;
    public event Func<CancellationToken, Task>? Started;
    public event Func<CancellationToken, Task>? Stopping;
    public event Func<CancellationToken, Task>? Stopped;

    internal void AddDependency(WorkflowResource dependency) => _dependencies.Add(dependency);

    internal IResourceBuilder<WorkflowResource> RegisterWithBuilder()
    {
        if (_resourceBuilder is not null)
        {
            return _resourceBuilder;
        }

        _resourceBuilder = _builder
            .AddResource(this)
            .WithResourceTypeDisplayName(DisplayName)
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = nameof(WorkflowResource),
                State = KnownResourceStates.NotStarted,
                IsHidden = IsHidden,
                Properties = []
            });

        _builder.Eventing.Subscribe<AfterResourcesCreatedEvent>((@event, cancellationToken) =>
        {
            _services = @event.Services;

            if (Options.AutoStart)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await StartAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected during AppHost shutdown
                    }
                    catch
                    {
                        // State is already transitioned to FailedToStart and published by RunStartPipelineAsync
                    }
                }, cancellationToken);
            }

            return Task.CompletedTask;
        });

        if (IsInteractive)
        {
            RegisterCommands();
        }

        return _resourceBuilder;
    }

    public abstract void Configure();

    /// <summary>
    /// Called once after the DistributedApplication has been built and
    /// an IServiceProvider is available. Safe place to resolve
    /// CapabilityCatalog, IOptions<>, ILogger, etc. and finish
    /// configuring child resources (env vars, bind mounts, …).
    /// </summary>
    protected virtual void ConfigureResources(IServiceProvider services) { }

    // Internal hook used by the engine
    internal void InvokeConfigureResources(IServiceProvider services)
    {
        ConfigureResources(services);
    }

    protected virtual void RegisterCommands()
    {
        RegisterStartCommand();
        RegisterStopCommand();
    }

    protected void RegisterStartCommand(
        string displayName = "Start",
        Func<ExecuteCommandContext, Task<ExecuteCommandResult>>? customHandler = null,
        CommandOptions? commandOptions = null)
    {
        ResourceBuilder.WithCommand(
            name: KnownResourceCommands.StartCommand,
            displayName: displayName,
            executeCommand: customHandler ?? (async context =>
            {
                await StartAsync(context.CancellationToken);
                return CommandResults.Success();
            }),
            commandOptions: commandOptions ?? new CommandOptions
            {
                UpdateState = context => CanStart(context.ResourceSnapshot.State?.Text)
                    ? ResourceCommandState.Enabled
                    : ResourceCommandState.Hidden
            });
    }

    protected void RegisterStartCommand<TOutput>(
        string displayName,
        Func<CancellationToken, Task<TOutput>> handler,
        string? successMessage = null,
        CommandOptions? commandOptions = null)
    {
        RegisterStartCommand(
            displayName: displayName,
            customHandler: async context =>
            {
                var output = await handler(context.CancellationToken);

                return CommandResults.Success(
                    message: successMessage ?? $"{DisplayName} is ready.",
                    result: System.Text.Json.JsonSerializer.Serialize(output),
                    resultFormat: CommandResultFormat.Json);
            },
            commandOptions: commandOptions);
    }

    protected void RegisterStartCommand<TInput, TOutput>(
        string displayName,
        Func<TInput, CancellationToken, Task<TOutput>> handler,
        Func<TInput>? defaultInput = null,
        string? successMessage = null,
        CommandOptions? commandOptions = null)
        where TInput : notnull, new()
    {
        var defaults = defaultInput is not null ? defaultInput() : new TInput();
        var inputs = WorkflowCommandMapper.BuildInteractionInputs(defaults);

        var options = commandOptions ?? new CommandOptions
        {
            UpdateState = context => CanStart(context.ResourceSnapshot.State?.Text)
                ? ResourceCommandState.Enabled
                : ResourceCommandState.Hidden
        };

        options.Arguments = inputs;

        RegisterStartCommand(
            displayName: displayName,
            customHandler: async context =>
            {
                var input = WorkflowCommandMapper.BindInput<TInput>(context.Arguments);
                var output = await handler(input, context.CancellationToken);

                return CommandResults.Success(
                    message: successMessage ?? $"{DisplayName} is ready.",
                    result: System.Text.Json.JsonSerializer.Serialize(output),
                    resultFormat: CommandResultFormat.Json);
            },
            commandOptions: options);
    }

    protected void RegisterStartCommand<TInput>(
        string displayName,
        Func<TInput, CancellationToken, Task> handler,
        Func<TInput>? defaultInput = null,
        string? successMessage = null,
        CommandOptions? commandOptions = null)
        where TInput : notnull, new()
    {
        var defaults = defaultInput is not null ? defaultInput() : new TInput();
        var inputs = WorkflowCommandMapper.BuildInteractionInputs(defaults);

        var options = commandOptions ?? new CommandOptions
        {
            UpdateState = context => CanStart(context.ResourceSnapshot.State?.Text)
                ? ResourceCommandState.Enabled
                : ResourceCommandState.Hidden
        };

        options.Arguments = inputs;

        RegisterStartCommand(
            displayName: displayName,
            customHandler: async context =>
            {
                var input = WorkflowCommandMapper.BindInput<TInput>(context.Arguments);
                await handler(input, context.CancellationToken);

                return CommandResults.Success(
                    message: successMessage ?? $"{DisplayName} is ready.");
            },
            commandOptions: options);
    }

    protected void RegisterStopCommand(
        string displayName = "Stop",
        Func<ExecuteCommandContext, Task<ExecuteCommandResult>>? customHandler = null,
        CommandOptions? commandOptions = null)
    {
        ResourceBuilder.WithCommand(
            name: KnownResourceCommands.StopCommand,
            displayName: displayName,
            executeCommand: customHandler ?? (async context =>
            {
                await StopAsync(context.CancellationToken);
                return CommandResults.Success();
            }),
            commandOptions: commandOptions ?? new CommandOptions
            {
                UpdateState = context => CanStop(context.ResourceSnapshot.State?.Text)
                    ? ResourceCommandState.Enabled
                    : ResourceCommandState.Hidden
            });
    }

    protected void RegisterStopCommand<TOutput>(
        string displayName,
        Func<CancellationToken, Task<TOutput>> handler,
        string? successMessage = null,
        CommandOptions? commandOptions = null)
    {
        RegisterStopCommand(
            displayName: displayName,
            customHandler: async context =>
            {
                var output = await handler(context.CancellationToken);

                return CommandResults.Success(
                    message: successMessage ?? $"{DisplayName} stopped.",
                    result: System.Text.Json.JsonSerializer.Serialize(output),
                    resultFormat: CommandResultFormat.Json);
            },
            commandOptions: commandOptions);
    }

    protected void RegisterStopCommand<TInput>(
        string displayName,
        Func<TInput, CancellationToken, Task> handler,
        Func<TInput>? defaultInput = null,
        string? successMessage = null,
        CommandOptions? commandOptions = null)
        where TInput : notnull, new()
    {
        var defaults = defaultInput is not null ? defaultInput() : new TInput();
        var inputs = WorkflowCommandMapper.BuildInteractionInputs(defaults);

        var options = commandOptions ?? new CommandOptions
        {
            UpdateState = context => CanStop(context.ResourceSnapshot.State?.Text)
                ? ResourceCommandState.Enabled
                : ResourceCommandState.Hidden
        };

        options.Arguments = inputs;

        RegisterStopCommand(
            displayName: displayName,
            customHandler: async context =>
            {
                var input = WorkflowCommandMapper.BindInput<TInput>(context.Arguments);
                await handler(input, context.CancellationToken);

                return CommandResults.Success(
                    message: successMessage ?? $"{DisplayName} stopped.");
            },
            commandOptions: options);
    }

    protected void RegisterStopCommand<TInput, TOutput>(
        string displayName,
        Func<TInput, CancellationToken, Task<TOutput>> handler,
        Func<TInput>? defaultInput = null,
        string? successMessage = null,
        CommandOptions? commandOptions = null)
        where TInput : notnull, new()
    {
        var defaults = defaultInput is not null ? defaultInput() : new TInput();
        var inputs = WorkflowCommandMapper.BuildInteractionInputs(defaults);

        var options = commandOptions ?? new CommandOptions
        {
            UpdateState = context => CanStop(context.ResourceSnapshot.State?.Text)
                ? ResourceCommandState.Enabled
                : ResourceCommandState.Hidden
        };

        options.Arguments = inputs;

        RegisterStopCommand(
            displayName: displayName,
            customHandler: async context =>
            {
                var input = WorkflowCommandMapper.BindInput<TInput>(context.Arguments);
                var output = await handler(input, context.CancellationToken);

                return CommandResults.Success(
                    message: successMessage ?? $"{DisplayName} stopped.",
                    result: System.Text.Json.JsonSerializer.Serialize(output),
                    resultFormat: CommandResultFormat.Json);
            },
            commandOptions: options);
    }

    protected static bool CanStart(string? state) =>
        state is null ||
        state == KnownResourceStates.NotStarted ||
        state == KnownResourceStates.Exited ||
        state == KnownResourceStates.Finished ||
        state == KnownResourceStates.FailedToStart;

    protected static bool CanStop(string? state) =>
        state == KnownResourceStates.Starting ||
        state == KnownResourceStates.Running;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        Task startTask;

        await _stateLock.WaitAsync(cancellationToken);
        try
        {
            if (_currentState == KnownResourceStates.Running)
            {
                return;
            }

            if (_currentState == KnownResourceStates.Starting && _inFlightStartTask is not null)
            {
                startTask = _inFlightStartTask;
            }
            else if (_currentState == KnownResourceStates.Stopping)
            {
                throw new InvalidOperationException(
                    $"Cannot start workflow '{Name}' while it is stopping.");
            }
            else
            {
                _startupCts?.Dispose();
                _startupCts = new CancellationTokenSource();
                _currentState = KnownResourceStates.Starting;
                _inFlightStartTask = RunStartPipelineAsync(_startupCts.Token);
                startTask = _inFlightStartTask;
            }
        }
        finally
        {
            _stateLock.Release();
        }

        await startTask.WaitAsync(cancellationToken);
    }

    private async Task RunStartPipelineAsync(CancellationToken startupToken)
    {
        try
        {
            await OnStartingAsync(startupToken);

            if (_dependencies.Count > 0)
            {
                await Task.WhenAll(_dependencies.Select(d => d.StartAsync(startupToken)));
            }

            await StartCoreAsync(startupToken);

            var shouldNotifyStarted = false;
            await _stateLock.WaitAsync(CancellationToken.None);
            try
            {
                if (_currentState == KnownResourceStates.Starting)
                {
                    _currentState = KnownResourceStates.Running;
                    shouldNotifyStarted = true;
                }
                _inFlightStartTask = null;
            }
            finally
            {
                _stateLock.Release();
            }

            if (shouldNotifyStarted)
            {
                await OnStartedAsync(CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
            var publishExited = false;
            await _stateLock.WaitAsync(CancellationToken.None);
            try
            {
                _inFlightStartTask = null;
                if (_currentState == KnownResourceStates.Starting)
                {
                    _currentState = KnownResourceStates.Exited;
                    publishExited = true;
                }
            }
            finally
            {
                _stateLock.Release();
            }

            if (publishExited)
            {
                await PublishStateAsync(KnownResourceStates.Exited);
            }
            throw;
        }
        catch
        {
            await _stateLock.WaitAsync(CancellationToken.None);
            try
            {
                _currentState = KnownResourceStates.FailedToStart;
                _inFlightStartTask = null;
            }
            finally
            {
                _stateLock.Release();
            }
            await PublishStateAsync(KnownResourceStates.FailedToStart);
            throw;
        }
    }
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task? pendingStart = null;
        await _stateLock.WaitAsync(cancellationToken);
        try
        {
            if (CanStart(_currentState))
            {
                return;
            }
            if (_currentState == KnownResourceStates.Stopping)
            {
                throw new InvalidOperationException(
                $"Workflow '{Name}' is already stopping.");
            }
            if (_currentState == KnownResourceStates.Starting)
            {
                _startupCts?.Cancel();
                pendingStart = _inFlightStartTask;
            }
            _currentState = KnownResourceStates.Stopping;
        }
        finally
        {
            _stateLock.Release();
        }
        if (pendingStart is not null)
        {
            try
            {
                await pendingStart;
            }
            catch (OperationCanceledException)
            {
                // Expected when aborting mid-startup
            }
        }
        await OnStoppingAsync(cancellationToken);
        await StopCoreAsync(cancellationToken);
        await _stateLock.WaitAsync(CancellationToken.None);
        try
        {
            _currentState = KnownResourceStates.Exited;
            _startupCts?.Dispose();
            _startupCts = null;
        }
        finally
        {
            _stateLock.Release();
        }
        await OnStoppedAsync(cancellationToken);
    }

    /// 
    /// Subclasses implement their actual startup steps here, honoring the cancellationToken.
    /// 
    protected abstract Task StartCoreAsync(CancellationToken cancellationToken);
    /// 
    /// Subclasses implement their actual shutdown steps here (must safely handle partial startups).
    /// 
    protected abstract Task StopCoreAsync(CancellationToken cancellationToken);
    protected virtual async Task OnStartingAsync(CancellationToken cancellationToken = default)
    {
        await PublishStateAsync(KnownResourceStates.Starting);
        if (Starting is not null) await Starting.Invoke(cancellationToken);
    }
    protected virtual async Task OnStartedAsync(CancellationToken cancellationToken = default)
    {
        await PublishStateAsync(KnownResourceStates.Running);
        if (Started is not null) await Started.Invoke(cancellationToken);
    }
    protected virtual async Task OnStoppingAsync(CancellationToken cancellationToken = default)
    {
        await PublishStateAsync(KnownResourceStates.Stopping);
        if (Stopping is not null) await Stopping.Invoke(cancellationToken);
    }
    protected virtual async Task OnStoppedAsync(CancellationToken cancellationToken = default)
    {
        await PublishStateAsync(KnownResourceStates.Exited);
        if (Stopped is not null) await Stopped.Invoke(cancellationToken);
    }
    protected async Task PublishStateAsync(string state)
    {
        if (_services is null) return;
        var style = state switch
        {
            var s when s == KnownResourceStates.Running => KnownResourceStateStyles.Success,
            var s when s == KnownResourceStates.FailedToStart => KnownResourceStateStyles.Error,
            var s when s == KnownResourceStates.Starting || s == KnownResourceStates.Stopping => KnownResourceStateStyles.Info,
            _ => null
        };
        try
        {
            var notifications = Services.GetRequiredService<ResourceNotificationService>();
            await notifications.PublishUpdateAsync(this, snapshot => snapshot with
            {
                State = new ResourceStateSnapshot(state, style)
            });
        }
        catch (ObjectDisposedException)
        {
            // Ignore during AppHost teardown
        }
    }
}