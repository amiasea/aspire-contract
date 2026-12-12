using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Amiasea.Aspire.Workflow.Contract;

internal static class WorkflowCommandMapper
{
    public static IReadOnlyList<InteractionInput> BuildInteractionInputs<TInput>(TInput defaults)
        where TInput : notnull
    {
        var properties = typeof(TInput).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var inputs = new List<InteractionInput>(properties.Length);

        foreach (var prop in properties)
        {
            if (!prop.CanRead)
            {
                continue;
            }

            var argName = prop.Name.ToKebabCase();
            var label = prop.GetCustomAttribute<DisplayNameAttribute>()?.DisplayName ?? prop.Name;
            var rawDefault = prop.GetValue(defaults);
            var (inputType, defaultValue, options) = MapPropertyMetadata(prop.PropertyType, rawDefault);

            inputs.Add(new InteractionInput
            {
                Name = argName,
                Label = label,
                InputType = inputType,
                Value = defaultValue,
                Options = options
            });
        }

        return inputs;
    }

    public static TInput BindInput<TInput>(InteractionInputCollection arguments)
        where TInput : notnull, new()
    {
        var instance = new TInput();
        var properties = typeof(TInput).GetProperties(BindingFlags.Public | BindingFlags.Instance);

        foreach (var prop in properties)
        {
            if (!prop.CanWrite)
            {
                continue;
            }

            var argName = prop.Name.ToKebabCase();
            var raw = arguments.GetString(argName);

            if (raw is null)
            {
                continue;
            }

            var converted = ConvertValue(raw, prop.PropertyType);
            prop.SetValue(instance, converted);
        }

        return instance;
    }

    private static (InputType Type, string? DefaultValue, IReadOnlyList<KeyValuePair<string, string>>? Options)
        MapPropertyMetadata(Type propertyType, object? rawDefault)
    {
        var underlying = Nullable.GetUnderlyingType(propertyType) ?? propertyType;

        if (underlying == typeof(bool))
        {
            var boolVal = rawDefault is bool b && b;
            return (InputType.Boolean, boolVal ? "true" : "false", null);
        }

        if (underlying == typeof(int) ||
            underlying == typeof(long) ||
            underlying == typeof(double) ||
            underlying == typeof(decimal))
        {
            var numStr = rawDefault is not null
                ? Convert.ToString(rawDefault, CultureInfo.InvariantCulture)
                : "0";
            return (InputType.Number, numStr, null);
        }

        if (underlying.IsEnum)
        {
            var choices = Enum.GetNames(underlying)
                .Select(n => new KeyValuePair<string, string>(n, n))
                .ToList();
            return (InputType.Choice, rawDefault?.ToString(), choices);
        }

        return (InputType.Text, rawDefault?.ToString() ?? string.Empty, null);
    }

    private static object? ConvertValue(string raw, Type targetType)
    {
        var underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (underlying == typeof(string))
        {
            return raw;
        }

        if (underlying == typeof(bool))
        {
            return bool.TryParse(raw, out var b) && b;
        }

        if (underlying == typeof(int))
        {
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : 0;
        }

        if (underlying == typeof(long))
        {
            return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0L;
        }

        if (underlying == typeof(double))
        {
            return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0d;
        }

        if (underlying == typeof(decimal))
        {
            return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var m) ? m : 0m;
        }

        if (underlying.IsEnum)
        {
            return Enum.TryParse(underlying, raw, ignoreCase: true, out var enumVal)
                ? enumVal
                : Activator.CreateInstance(underlying);
        }

        return raw;
    }
}
