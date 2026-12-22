using System.Reflection;

namespace SuiteCreator.Tests.Helpers;

/// <summary>
/// Sets every public settable property of a simple type (string, bool, number, Guid, enum) to a value other than
/// the one it has (so other than its default, for a new model), so a property added to a model later is covered by the round-trip tests without editing them.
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
            if (TryCreateSample(prop.PropertyType, prop.Name, prop.GetMethod?.IsPublic == true ? prop.GetValue(target) : null, out object? value))
                prop.SetValue(target, value);
        }
        return target;
    }

    private static bool TryCreateSample(Type type, string name, object? current, out object? value)
    {
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        value = null;
        if (t == typeof(string)) value = $"{name}-sample";
        else if (t == typeof(bool)) value = current is not true; // Some are on by default
        else if (t == typeof(int)) value = 7;
        else if (t == typeof(long)) value = 7L;
        else if (t == typeof(uint)) value = 7u;
        else if (t == typeof(double)) value = 7.5;
        else if (t == typeof(Guid)) value = Guid.NewGuid();
        else if (t.IsEnum)
        {
            object[] values = Enum.GetValues(t).Cast<object>().ToArray();
            value = values.LastOrDefault(v => !v.Equals(current)) ?? values.LastOrDefault();
        }
        return value != null;
    }
}
