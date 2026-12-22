using System.Reflection;
using System.Runtime.InteropServices;

namespace SuiteCreator.Tests.Helpers;

/// <summary>Writes a minimal but real MSI (just its product details), using Windows Installer's own automation interface.</summary>
internal static class TestMsi
{
    public static string Create(string path, string productCode)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        object installer = Activator.CreateInstance(Type.GetTypeFromProgID("WindowsInstaller.Installer", throwOnError: true)!)!;
        object? database = null;
        object? summary = null;
        try
        {
            const int createDatabase = 3;
            database = Call(installer, "OpenDatabase", BindingFlags.InvokeMethod, path, createDatabase)!;
            Execute(database, "CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` CHAR(0) NOT NULL LOCALIZABLE PRIMARY KEY `Property`)");
            Execute(database, $"INSERT INTO `Property` (`Property`, `Value`) VALUES ('ProductCode', '{productCode}')");
            Execute(database, $"INSERT INTO `Property` (`Property`, `Value`) VALUES ('UpgradeCode', '{Guid.NewGuid().ToString("B").ToUpperInvariant()}')");

            const int template = 7, revision = 9;
            summary = Call(database, "SummaryInformation", BindingFlags.GetProperty, 5)!;
            Call(summary, "Property", BindingFlags.SetProperty, template, "x64;1033");
            Call(summary, "Property", BindingFlags.SetProperty, revision, Guid.NewGuid().ToString("B").ToUpperInvariant());
            Call(summary, "Persist", BindingFlags.InvokeMethod);
            Call(database, "Commit", BindingFlags.InvokeMethod);
        }
        finally
        {
            // The file stays locked until these are let go
            foreach (object? com in new[] { summary, database, installer })
                if (com != null) Marshal.FinalReleaseComObject(com);
        }
        return path;
    }

    private static void Execute(object database, string sql)
    {
        object view = Call(database, "OpenView", BindingFlags.InvokeMethod, sql)!;
        try
        {
            Call(view, "Execute", BindingFlags.InvokeMethod);
            Call(view, "Close", BindingFlags.InvokeMethod);
        }
        finally
        {
            Marshal.FinalReleaseComObject(view);
        }
    }

    private static object? Call(object target, string name, BindingFlags kind, params object[] args) =>
        target.GetType().InvokeMember(name, kind, null, target, args);
}
