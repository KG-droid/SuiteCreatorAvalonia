using System.IO.Compression;

namespace SuiteCreator.Tests.Helpers;

/// <summary>A real MSI and MSIX for the builder to read codes and names from, made once per test run.</summary>
internal static class TestPackageFiles
{
    private static readonly Lazy<TempDir> Dir = new(() =>
    {
        TempDir dir = new();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => dir.Dispose();
        return dir;
    });

    private static readonly Lazy<string> MsiFile = new(() =>
        TestMsi.Create(System.IO.Path.Combine(Dir.Value.Path, "Test.msi"), "{33333333-3333-3333-3333-333333333333}"));

    private static readonly Lazy<string> MsixFile = new(() =>
    {
        string path = System.IO.Path.Combine(Dir.Value.Path, "Test.msix");
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using StreamWriter manifest = new(zip.CreateEntry("AppxManifest.xml").Open());
        manifest.Write("""
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Identity Name="Contoso.Test" Publisher="CN=Contoso" Version="1.0.0.0" ProcessorArchitecture="x64" />
            </Package>
            """);
        return path;
    });

    public static string Msi => MsiFile.Value;
    public static string Msix => MsixFile.Value;
}
