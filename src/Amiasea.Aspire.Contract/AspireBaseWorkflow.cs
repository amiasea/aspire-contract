using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Microsoft.Extensions.DependencyInjection;

namespace Amiasea.Aspire.Contract;

public abstract class AspireBaseWorkflow
{
    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private IDistributedApplicationBuilder? _builder;
    private IReadOnlyDictionary<Type, object>? _contexts;
    private IResourceBuilder<AspireWorkflowResource>? _resource;
    private IServiceProvider? _services;
    private CancellationTokenSource? _startupCts;
    private Task? _inFlightStartTask;
    private string _currentState = KnownResourceStates.NotStarted;

    protected AspireBaseWorkflow()
    {
    }

    protected IDistributedApplicationBuilder Builder => _builder ?? throw new InvalidOperationException(
        $"Workflow '{GetType().Name}' has not been initialized by {nameof(AspireWorkflowEngine)}.");

    protected CapabilityCatalog Catalog => GetContext<CapabilityCatalog>();

    protected IServiceProvider Services => _services ?? throw new InvalidOperationException(
        "Services are not available until the DistributedApplication has been built.");

    public object? ServiceKey { get; private set; }

    public string Name { get; private set; } = string.Empty;

    public string DisplayName { get; private set; } = string.Empty;

    public bool IsHidden { get; private set; }

    public bool IsInteractive { get; private set; } = true;

    public WorkflowOptions Options { get; private set; } = new();

    public IResourceBuilder<AspireWorkflowResource> Resource => _resource ?? throw new InvalidOperationException(
        $"Workflow '{GetType().Name}' has not been initialized by {nameof(AspireWorkflowEngine)}.");

    public event Func<CancellationToken, Task>? Starting;
    public event Func<CancellationToken, Task>? Started;
    public event Func<CancellationToken, Task>? Stopping;
    public event Func<CancellationToken, Task>? Stopped;

    protected TContext GetContext<TContext>() where TContext : notnull
    {
        if (_contexts is null)
        {
            throw new InvalidOperationException(
                $"Workflow '{GetType().Name}' has not been initialized by {nameof(AspireWorkflowEngine)}.");
        }

        if (_contexts.TryGetValue(typeof(TContext), out var context))
        {
            return (TContext)context;
        }

        throw new InvalidOperationException(
            $"Context '{typeof(TContext).Name}' was not registered on {nameof(AspireWorkflowEngine)}.");
    }

    internal void Initialize(
        IDistributedApplicationBuilder builder,
        IReadOnlyDictionary<Type, object> contexts,
        object? serviceKey,
        WorkflowOptions options)
    {
        if (_builder is not null)
        {
            return;
        }

        _builder = builder ?? throw new ArgumentNullException(nameof(builder));
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        Options = options ?? throw new ArgumentNullException(nameof(options));
        ServiceKey = serviceKey;

        var defaultName = ToKebabCase(GetType().Name);
        if (serviceKey is not null)
        {
            defaultName = $"{defaultName}-{ToKebabCase(serviceKey.ToString() ?? "keyed")}";
        }

        Name = string.IsNullOrWhiteSpace(options.Name) ? defaultName : options.Name;
        DisplayName = string.IsNullOrWhiteSpace(options.DisplayName)
            ? (serviceKey is null ? GetType().Name : $"{GetType().Name} ({serviceKey})")
            : options.DisplayName;

        IsHidden = options.IsHidden;
        IsInteractive = options.IsInteractive;

        _resource = builder
            .AddResource(new AspireWorkflowResource(Name, DisplayName))
            .WithResourceTypeDisplayName(DisplayName)
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = DisplayName,
                State = KnownResourceStates.NotStarted,
                IsHidden = IsHidden,
                Properties = []
            });

        builder.Eventing.Subscribe<AfterResourcesCreatedEvent>((@event, cancellationToken) =>
        {
            _services = @event.Services;

            if (Options.AutoStart)
            {
                // Fire-and-forget onto background so AppHost boot isn't blocked,
                // while StartAsync()'s _stateLock + _inFlightStartTask safely coalesce
                // any concurrent CLI or downstream workflow callers.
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

        // Only expose commands to Aspire CLI / Dashboard when IsInteractive is true.
        // Non-interactive workflows remain callable programmatically via StartAsync/StopAsync.
        if (IsInteractive)
        {
            RegisterCommands();
        }
    }

    public IResourceBuilder<TResource> WithParent<TResource>(
        IResourceBuilder<TResource> resource)
        where TResource : IResource
    {
        return resource.WithParentRelationship(Resource);
    }

    public IResourceBuilder<TResource> WaitForWorkflow<TResource>(
        IResourceBuilder<TResource> resource,
        AspireBaseWorkflow dependency)
        where TResource : IResourceWithWaitSupport
    {
        return resource.WaitFor(dependency.Resource);
    }


    public abstract void Configure();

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
        Resource.WithCommand(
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

    protected void RegisterStopCommand(
        string displayName = "Stop",
        Func<ExecuteCommandContext, Task<ExecuteCommandResult>>? customHandler = null,
        CommandOptions? commandOptions = null)
    {
        Resource.WithCommand(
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
                // Idempotent: already running, safe for multiple callers
                return;
            }

            if (_currentState == KnownResourceStates.Starting && _inFlightStartTask is not null)
            {
                // Coalesce concurrent callers onto the active startup task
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
                _startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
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
            await StartCoreAsync(startupToken);

            await _stateLock.WaitAsync(CancellationToken.None);
            try
            {
                _currentState = KnownResourceStates.Running;
                _inFlightStartTask = null;
            }
            finally
            {
                _stateLock.Release();
            }

            await OnStartedAsync(startupToken);
        }
        catch (OperationCanceledException)
        {
            var publishExited = false;
            await _stateLock.WaitAsync(CancellationToken.None);
            try
            {
                _inFlightStartTask = null;
                // Only reset if StopAsync didn't already transition us to Stopping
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
                // Already stopped or never started
                return;
            }

            if (_currentState == KnownResourceStates.Stopping)
            {
                throw new InvalidOperationException(
                    $"Workflow '{Name}' is already stopping.");
            }

            // If mid-startup, cancel the active startup pipeline first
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

    /// <summary>
    /// Subclasses implement their actual startup steps here, honoring the cancellationToken.
    /// </summary>
    protected abstract Task StartCoreAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Subclasses implement their actual shutdown steps here (must safely handle partial startups).
    /// </summary>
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
            await notifications.PublishUpdateAsync(Resource.Resource, snapshot => snapshot with
            {
                State = new ResourceStateSnapshot(state, style)
            });
        }
        catch (ObjectDisposedException)
        {
            // Ignore during AppHost teardown
        }
    }

    private static string ToKebabCase(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;

        var chars = new List<char>(value.Length + 8);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && chars[^1] != '-') chars.Add('-');
                chars.Add(char.ToLowerInvariant(c));
            }
            else if (char.IsWhiteSpace(c) || c == '_')
            {
                if (chars.Count > 0 && chars[^1] != '-') chars.Add('-');
            }
            else
            {
                chars.Add(char.ToLowerInvariant(c));
            }
        }
        return new string(chars.ToArray());
    }
}