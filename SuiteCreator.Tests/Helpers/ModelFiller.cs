using System.Reflection;

namespace SuiteCreator.Tests.Helpers;

/// <summary>
/// Sets every public settable property of a simple type (string, bool, number, Guid, enum) to a non-default
/// value, so a property added to a model later is covered by the round-trip tests without editing them.
/// Collections and nested objects are left alone; tests set those explicitly where they matter.
/// </summary>
internal static class ModelFiller
{
    public static T Fill<T>(T target) where T : class
    {
        foreach (PropertyInfo prop in target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.SetMethod?.IsPublic != true || prop.GetIndexParameters().Length > 0)
                continue;
            if (TryCreateSample(prop.PropertyType, prop.Name, out object? value))
                prop.SetValue(target, value);
        }
        return target;
    }

    private static bool TryCreateSample(Type type, string name, out object? value)
    {
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        value = null;
        if (t == typeof(string)) value = $"{name}-sample";
        else if (t == typeof(bool)) value = true;
        else if (t == typeof(int)) value = 7;
        else if (t == typeof(long)) value = 7L;
        else if (t == typeof(uint)) value = 7u;
        else if (t == typeof(double)) value = 7.5;
        else if (t == typeof(Guid)) value = Guid.NewGuid();
        else if (t.IsEnum)
        {
            Array values = Enum.GetValues(t);
            // The last member is rarely the default, so it shows up if a mapping is missing.
            value = values.GetValue(values.Length - 1);
        }
        return value != null;
    }
}
