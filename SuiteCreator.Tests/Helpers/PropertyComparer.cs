using Newtonsoft.Json;
using SuiteCreatorAvalonia.Converters;
using System.Reflection;

namespace SuiteCreator.Tests.Helpers;

internal static class PropertyComparer
{
    private static readonly JsonSerializerSettings Settings = new()
    {
        TypeNameHandling = TypeNameHandling.Auto,
        Converters = { new ColorToJson(), new BitmapToJson(), new TextDocumentToJson() },
        MaxDepth = null,
    };

    /// <summary>
    /// Compares the serialized value of every public property declared on <paramref name="compareAs"/>
    /// (and its bases), skipping [JsonIgnore] properties and those named in <paramref name="ignore"/>.
    /// </summary>
    public static List<string> Differences(object expected, object actual, Type compareAs, IEnumerable<string> ignore)
    {
        HashSet<string> skip = new(ignore);
        List<string> diffs = new();
        foreach (PropertyInfo prop in compareAs.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (skip.Contains(prop.Name) || prop.GetIndexParameters().Length > 0 || prop.GetMethod?.IsPublic != true)
                continue;
            if (prop.GetCustomAttribute<JsonIgnoreAttribute>() != null)
                continue;

            string e = JsonConvert.SerializeObject(prop.GetValue(expected), Settings);
            string a = JsonConvert.SerializeObject(prop.GetValue(actual), Settings);
            if (e != a)
                diffs.Add($"{prop.Name}: expected {e}, got {a}");
        }
        return diffs;
    }

    /// <summary>The most-derived type that both the project model and its exec counterpart share.</summary>
    public static Type CommonBase(Type a, Type b)
    {
        for (Type? t = a; t != null; t = t.BaseType)
        {
            if (t.IsAssignableFrom(b))
                return t;
        }
        return typeof(object);
    }
}
