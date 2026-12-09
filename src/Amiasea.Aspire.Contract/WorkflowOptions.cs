namespace Amiasea.Aspire.Contract;

public sealed class WorkflowOptions
{
    private readonly Dictionary<Type, object> _settings = new();

    /// <summary>
    /// Resource name in Aspire. Must be unique across unkeyed and keyed registrations.
    /// Defaults to kebab-case of the workflow type (suffixed with the key if keyed).
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Display name shown in the Aspire Dashboard.
    /// </summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Hides the workflow resource from the Aspire Dashboard UI when true.
    /// </summary>
    public bool IsHidden { get; set; } = false;

    public bool AutoStart { get; set; } = false;

    /// <summary>
    /// When true (default), exposes Start/Stop commands to the Aspire CLI and Dashboard.
    /// When false, commands are not registered on the resource, though other workflows
    /// can still invoke StartAsync/StopAsync programmatically.
    /// </summary>
    public bool IsInteractive { get; set; } = true;

    /// <summary>
    /// Stores strongly-typed configuration settings for the workflow instance.
    /// </summary>
    public WorkflowOptions Configure<TSettings>(TSettings settings) where TSettings : notnull
    {
        _settings[typeof(TSettings)] = settings ?? throw new ArgumentNullException(nameof(settings));
        return this;
    }

    /// <summary>
    /// Retrieves a configured setting of type <typeparamref name="TSettings"/>, or null if not set.
    /// </summary>
    public TSettings? Get<TSettings>() where TSettings : class =>
        _settings.TryGetValue(typeof(TSettings), out var value) ? (TSettings)value : null;

    /// <summary>
    /// Retrieves a configured value-type setting, or the provided default.
    /// </summary>
    public TSettings GetValue<TSettings>(TSettings defaultValue = default) where TSettings : struct =>
        _settings.TryGetValue(typeof(TSettings), out var value) ? (TSettings)value : defaultValue;
}
